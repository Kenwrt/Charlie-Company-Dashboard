using System.Security.Claims;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record VendorBill(int Id,string Vendor,string Number,DateOnly Day,decimal Total,decimal Used);
internal sealed record BillSplit(int Bill,string Kind,long Job,decimal Amount,string? Reason);
internal sealed record BillingContract(decimal Total,string Snapshot,bool Linked);
internal sealed record Invoice(long Id,long Work,string Description,DateOnly Due,decimal Amount,decimal Contract,
    DateOnly? Issued,DateOnly? Delivered,string? Method,string? Reason,decimal Paid,string Key)
{
    public decimal Balance=>Issued==null || Reason!=null ? 0 : Amount-Paid;
    public string Status=>Reason!=null ? "Void" : Issued==null ? "Draft" : Balance==0 ? "Paid" : Paid>0 ? "Partial" : "Issued";
}
internal sealed record BillingReceipt(long Id,long Invoice,DateOnly Received,string Reference,decimal Amount,string? Reason);
internal sealed record BillingBook(LocalOperation Operation,DateOnly Today,List<FileTarget> Jobs,List<VendorBill> Bills,
    List<Invoice> Invoices,List<BillingReceipt> Receipts,List<BillSplit> Splits,BillingContract? Contract,decimal? ProviderBalance)
{
    public decimal Reserved=>Invoices.Where(i=>i.Reason==null).Sum(i=>i.Amount);
}

internal sealed class JobBillingService(IDbContextFactory<ApplicationDbContext> factory,WorkforceService staff,
    DocumentObjectStore store,TimeProvider clock)
{
    internal static readonly string[] Methods=["Email","Mail","Hand delivery","Customer portal"];
    private DateOnly Today(LocalOperation op)=>JobTimeService.Day(clock.GetUtcNow(),TimeZoneInfo.FindSystemTimeZoneById(op.TimeZone));

    private async Task<LocalOperation> Access(ClaimsPrincipal user,int op)=>
        (await staff.Operations(user)).SingleOrDefault(x=>x.Id==op)??throw new UnauthorizedAccessException();

    private static IQueryable<FileTarget> Targets(ApplicationDbContext db,int op)=>
        db.Database.SqlQuery<FileTarget>($"""
            SELECT op AS "Operation",customer AS "Customer",kind AS "Kind",target AS "Target",
                concat_ws(' · ',label,c."DisplayName") AS "Label"
            FROM record_file_targets t JOIN "Customers" c ON c."Id"=t.customer AND c."LocalOperationId"=t.op
            WHERE op={op} AND kind IN ('work','job')
            """);

    private static IQueryable<VendorBill> Bills(ApplicationDbContext db,int op)=>
        db.Database.SqlQuery<VendorBill>($"""
            SELECT p."Id" AS "Id",v."Name" AS "Vendor",p."InvoiceNumber" AS "Number",p."InvoiceDate" AS "Day",
                p."OriginalAmount" AS "Total",coalesce((SELECT sum(amount) FROM workforce_expenses
                WHERE bill=p."Id" AND voided_at IS NULL),0) AS "Used"
            FROM "PayableInvoices" p JOIN "SupplyVendors" v ON v."Id"=p."SupplyVendorId"
            WHERE p."LocalOperationId"={op} AND p."Status" IN ('Open','Paid','Partially Paid') AND p."OriginalAmount">0
            """);

    private static IQueryable<Invoice> Invoices(ApplicationDbContext db,int op)=>
        db.Database.SqlQuery<Invoice>($"""
            SELECT id AS "Id",work AS "Work",description AS "Description",due AS "Due",amount AS "Amount",
                contract AS "Contract",issued AS "Issued",delivered AS "Delivered",method AS "Method",reason AS "Reason",
                coalesce((SELECT sum(amount) FROM billing_receipts WHERE invoice=i.id AND voided_at IS NULL),0) AS "Paid",
                object_key AS "Key" FROM billing_invoices i WHERE op={op}
            """);

    private static Task<BillingContract> Contract(ApplicationDbContext db,int op,long work)=>
        db.Database.SqlQuery<BillingContract>($"""
            SELECT current_total AS "Total",snapshot AS "Snapshot",EXISTS(SELECT FROM centcom_job_sources
                WHERE id={work} AND kind='job') AS "Linked" FROM centcom_contracts WHERE op={op} AND id={work}
            """).SingleAsync();

    internal async Task<FileTarget> Resolve(ClaimsPrincipal user,int op,string kind,long id)
    {
        await Access(user,op);
        await using var db=await factory.CreateDbContextAsync();
        return await Targets(db,op).SingleOrDefaultAsync(j=>j.Kind==kind && j.Target==id)
            ??throw new UnauthorizedAccessException();
    }

    internal async Task<BillingBook> Read(ClaimsPrincipal user,int op,FileTarget? target)
    {
        var operation=await Access(user,op);
        await using var db=await factory.CreateDbContextAsync();
        var jobs=await Targets(db,op).OrderByDescending(x=>x.Kind).ThenByDescending(x=>x.Target).ToListAsync();
        if(target!=null && !jobs.Contains(target))throw new UnauthorizedAccessException();
        var work=target?.Kind=="work" ? target.Target : 0;
        var invoices=Invoices(db,op);
        if(target!=null)invoices=invoices.Where(i=>i.Work==work);
        var receipts=work==0 ? new List<BillingReceipt>() : await db.Database.SqlQuery<BillingReceipt>($"""
            SELECT r.id AS "Id",invoice AS "Invoice",received AS "Received",reference AS "Reference",
                r.amount AS "Amount",r.reason AS "Reason" FROM billing_receipts r JOIN billing_invoices i
                ON i.id=r.invoice WHERE i.op={op} AND i.work={work} ORDER BY r.id
            """).ToListAsync();
        var splits=await db.Database.SqlQuery<BillSplit>($"""
            SELECT bill AS "Bill",CASE WHEN work IS NULL THEN 'job' ELSE 'work' END AS "Kind",
                coalesce(work,job) AS "Job",amount AS "Amount",reason AS "Reason"
            FROM workforce_expenses WHERE op={op} AND bill IS NOT NULL ORDER BY id
            """).ToListAsync();
        return new(operation,Today(operation),jobs,await Bills(db,op).OrderByDescending(b=>b.Day).ToListAsync(),
            await invoices.OrderByDescending(i=>i.Id).ToListAsync(),receipts,splits,work==0?null:await Contract(db,op,work),
            target?.Kind=="job" ? await db.HousecallProJobs.Where(j=>j.LocalOperationId==op && j.Id==target.Target &&
                j.CustomerId==target.Customer).Select(j=>j.OutstandingBalance).SingleAsync() : null);
    }

    private static void Amount(decimal amount,decimal available)
    {
        if(amount<=0 || amount>available || amount>999999999999.99m || decimal.Round(amount,2)!=amount)
            throw new WorkforceError("Enter a positive amount in cents within the remaining balance.");
    }
    private static string Required(string value,int max)
    {
        if(value.Trim().Length<3 || value.Length>max || value.Any(char.IsControl))
            throw new WorkforceError($"Enter 3 to {max} characters on one line.");
        return value.Trim();
    }

    internal async Task Allocate(ClaimsPrincipal user,FileTarget job,VendorBill bill,decimal amount,string category)
    {
        var op=await Access(user,job.Operation);
        if(!JobTimeService.Categories.Contains(category) || bill.Day>Today(op))
            throw new WorkforceError("Choose a valid category and a bill dated today or earlier.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await db.Database.SqlQuery<int>($"""
            SELECT "Id" AS "Value" FROM "PayableInvoices" WHERE "Id"={bill.Id} AND "LocalOperationId"={op.Id} FOR UPDATE
            """).ToListAsync();
        if(await Bills(db,op.Id).SingleOrDefaultAsync(b=>b.Id==bill.Id)!=bill ||
            await Targets(db,op.Id).SingleOrDefaultAsync(j=>j.Kind==job.Kind && j.Target==job.Target)!=job)
            throw new WorkforceError("Bill or job changed. Refresh and review.");
        Amount(amount,bill.Total-bill.Used);
        var reference=$"AP {bill.Id} · {bill.Vendor} · {bill.Number}";
        var actor=WorkforceService.Actor(user);
        var rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_expenses(op,customer,work,job,incurred,category,reference,amount,actor,bill)
            SELECT op,customer,CASE WHEN kind='work' THEN target END,CASE WHEN kind='job' THEN target::integer END,
                {bill.Day},{category},{reference[..Math.Min(reference.Length,120)]},{amount},{actor},{bill.Id}
            FROM record_file_targets WHERE op={op.Id} AND customer={job.Customer} AND kind={job.Kind} AND target={job.Target}
                AND NOT EXISTS(SELECT FROM workforce_expenses e WHERE e.voided_at IS NULL
                    AND ((kind='work' AND e.work=target) OR (kind='job' AND e.job=target))
                    AND lower(e.reference)=lower({bill.Number}))
            ON CONFLICT DO NOTHING
            """);
        if(rows!=1)throw new WorkforceError("Check for an existing allocation or matching receipt in actual costs.");
        await tx.CommitAsync();
    }

    // Serialize drafts, issuance, corrections and receipts on the same job lock as change orders.
    internal async Task Save(ClaimsPrincipal user,FileTarget job,string action,long invoice=0,decimal amount=0,
        string note="",DateOnly date=default,long receipt=0,Guid request=default)
    {
        var op=await Access(user,job.Operation);
        if(job.Kind!="work")throw new UnauthorizedAccessException();
        var actor=WorkforceService.Actor(user);
        var today=Today(op);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var locked=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM centcom_jobs WHERE id={job.Target} AND op={op.Id} AND customer={job.Customer} FOR UPDATE
            """).ToListAsync();
        if(locked.Count!=1)throw new UnauthorizedAccessException();
        var contract=await Contract(db,op.Id,job.Target);
        var entries=await Invoices(db,op.Id).Where(x=>x.Work==job.Target).ToListAsync();
        var used=entries.Where(x=>x.Reason==null).Sum(x=>x.Amount);
        var i=entries.SingleOrDefault(x=>x.Id==invoice && x.Reason==null);
        if(action is "draft" or "issue" && (contract.Linked || used>contract.Total))
            throw new WorkforceError("Check linked HCP billing or revised contract value before invoicing.");
        int rows;
        switch(action)
        {
            case "draft" when date>=today && request!=Guid.Empty:
                Amount(amount,contract.Total-used);
                var key=$"billing/{op.Id}/{job.Customer}/{job.Target}/{Guid.NewGuid():N}.pdf";
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO billing_invoices(op,customer,work,request_id,description,amount,due,contract,created_by,object_key)
                    VALUES({op.Id},{job.Customer},{job.Target},{request},{Required(note,200)},{amount},{date},
                        {contract.Total},{actor},{key}) ON CONFLICT DO NOTHING
                    """);
                break;
            case "issue" when i!=null && i.Issued==null && i.Due>=today && i.Contract==contract.Total:
                var pdf=InvoiceDocument.Render(JsonSerializer.Deserialize<ProposalSnapshot>(contract.Snapshot)!,i,today);
                var file=new FileObject(Guid.Empty,i.Key,pdf.Length,ProposalDocument.Hash(pdf),$"CC-INV-{i.Id}.pdf","application/pdf");
                using(var data=new MemoryStream(pdf))await store.PutAsync(i.Key,data,file.Mime,default);
                using(await RecordFileStore.OpenVerified(store,file,default)){}
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE billing_invoices SET issued={today},issued_by={actor},issued_at=now(),digest={file.Digest},
                        bytes={file.Size} WHERE id={invoice} AND issued IS NULL
                    """);
                break;
            case "delivery" when i?.Issued<=date && date<=today && i.Delivered==null && Methods.Contains(note):
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE billing_invoices SET delivered={date},method={note},delivered_by={actor},delivered_at=now()
                    WHERE id={invoice} AND delivered IS NULL
                    """);
                break;
            case "payment" when i?.Issued<=date && date<=today:
                Amount(amount,i.Balance);
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO billing_receipts(invoice,received,reference,amount,actor)
                    VALUES({invoice},{date},{Required(note,100)},{amount},{actor}) ON CONFLICT DO NOTHING
                    """);
                break;
            case "reverse" when i!=null:
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE billing_receipts SET voided_by={actor},voided_at=now(),reason={Required(note,240)}
                    WHERE id={receipt} AND invoice={invoice} AND voided_at IS NULL
                    """);
                break;
            case "void" when i?.Paid==0:
                rows=await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE billing_invoices SET voided_by={actor},voided_at=now(),reason={Required(note,240)}
                    WHERE id={invoice} AND voided_at IS NULL
                    """);
                break;
            default: throw new WorkforceError("Check dates, payments and contract changes. Void outdated drafts before replacing them.");
        }
        if(rows!=1)throw new WorkforceError("Duplicate reference or stale entry. Refresh and review.");
        await tx.CommitAsync();
    }

    internal async Task<Stream> Download(ClaimsPrincipal user,long id,CancellationToken ct)
    {
        var ops=(await staff.Operations(user)).Select(o=>o.Id).ToArray();
        await using var db=await factory.CreateDbContextAsync(ct);
        var file=await db.Database.SqlQuery<FileObject>($"""
            SELECT request_id AS "Id",object_key AS "Key",bytes AS "Size",digest AS "Digest",
                'CC-INV-'||id||'.pdf' AS "Name",'application/pdf' AS "Mime"
            FROM billing_invoices WHERE id={id} AND op=ANY({ops}) AND issued IS NOT NULL
            """).SingleOrDefaultAsync(ct)??throw new UnauthorizedAccessException();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO billing_downloads(invoice,actor) VALUES({id},{WorkforceService.Actor(user)})
            """,ct);
        return await RecordFileStore.OpenVerified(store,file,ct);
    }
}
