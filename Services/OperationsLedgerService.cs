using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record LedgerEntry(string Category,long Id,DateOnly Day,decimal Amount,long? Customer,
    string? Kind,long? Target,string Label,DateOnly? Due,decimal? Balance,int Minutes)
{
    public bool Posted=>Category is "Invoice" or "Receipt" or "Bill" or "Credit" or "Direct" or "Labor";
    public string Key=>$"{Category}-{Id}";
    public string Link(int op)=>Category switch{
        "Bill" or "Credit"=>$"/admin/vendors/{Target}/invoices",
        "Invoice" or "Receipt"=>$"/billing/{op}/work/{Target}",
        "Planned"=>"/finance",
        _=>$"/job-time/{Kind}/{Target}"
    };
}
internal sealed record JobResult(long Customer,string Kind,long Id,string Name,decimal Value,decimal Labor,decimal Direct,decimal? ProviderDue);
internal sealed record LedgerGap(string Key,DateOnly? LocalDate,decimal? LocalAmount,DateOnly? ExternalDate,decimal? ExternalAmount);
internal sealed record LedgerReview(DateTimeOffset Recorded,int Matched,string Exceptions,string Digest);
internal sealed record Statement(LocalOperation Operation,DateOnly Start,DateOnly End,DateOnly Today,List<LedgerEntry> Entries,
    List<JobResult> Jobs,int Estimates,int Converted,List<LedgerReview> Reviews)
{
    public IEnumerable<LedgerEntry> Period=>Entries.Where(e=>e.Day>=Start && e.Day<=End);
    public decimal Sum(string category)=>Period.Where(x=>x.Category==category).Sum(x=>x.Amount);
    public string Csv()=> "Operation,Reference,Date,Amount\n"+string.Concat(Period.Where(e=>e.Posted)
        .OrderBy(e=>e.Key,StringComparer.Ordinal).Select(e=>FormattableString.Invariant($"{Operation.Id},{e.Key},{e.Day:yyyy-MM-dd},{e.Amount:0.00}\n")));
}

internal sealed class OperationsLedgerService(IDbContextFactory<ApplicationDbContext> factory,WorkforceService staff,TimeProvider clock)
{
    internal async Task<LocalOperation[]> Allowed(ClaimsPrincipal user)
    {
        if(user.IsInRole(ApplicationRoles.OperationsManager))return [];
        var ops=await staff.Operations(user);
        var id=WorkforceService.Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        if(await db.UserRoles.AnyAsync(x=>x.UserId==id && db.Roles.Any(r=>r.Id==x.RoleId && r.Name==ApplicationRoles.OperationsManager)))return [];
        return ops;
    }

    internal async Task<Statement> Read(ClaimsPrincipal user,int op,DateOnly start,DateOnly end)
    {
        var operation=(await Allowed(user)).SingleOrDefault(o=>o.Id==op)??throw new UnauthorizedAccessException();
        if(start.Year<1900 || end<start || end.Year>9998 || end.DayNumber-start.DayNumber>366)
            throw new WorkforceError("Choose a reporting period of up to 367 days.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        var entries=await db.Database.SqlQuery<LedgerEntry>($"""
            SELECT category AS "Category",id AS "Id",posted_day AS "Day",amount AS "Amount",customer AS "Customer",
                kind AS "Kind",target AS "Target",label AS "Label",due AS "Due",balance AS "Balance",minutes AS "Minutes"
            FROM operation_entries WHERE op={op} AND (posted_day BETWEEN {start} AND {end} OR balance<>0)
            ORDER BY posted_day DESC,category,id
            """).ToListAsync();
        var jobs=await db.Database.SqlQuery<JobResult>($"""
            WITH costs AS (
                SELECT customer,kind,target,sum(amount) FILTER(WHERE category='Labor') labor,
                    sum(amount) FILTER(WHERE category IN ('Direct','Allocation')) direct
                FROM operation_entries WHERE op={op} AND kind IS NOT NULL GROUP BY customer,kind,target
            )
            SELECT t.customer AS "Customer",t.kind AS "Kind",t.target AS "Id",concat_ws(' · ',t.label,c."DisplayName") AS "Name",
                coalesce(w.current_total,h."JobPrice",0) AS "Value",coalesce(x.labor,0) AS "Labor",
                coalesce(x.direct,0) AS "Direct",h."OutstandingBalance" AS "ProviderDue"
            FROM record_file_targets t JOIN "Customers" c ON c."Id"=t.customer AND c."LocalOperationId"=t.op
            LEFT JOIN costs x USING(customer,kind,target)
            LEFT JOIN centcom_contracts w ON t.kind='work' AND w.id=t.target AND w.op=t.op AND w.customer=t.customer
            LEFT JOIN "HousecallProJobs" h ON t.kind='job' AND h."Id"=t.target AND h."CustomerId"=t.customer AND h."LocalOperationId"=t.op
            WHERE t.op={op} AND t.kind IN ('work','job') ORDER BY t.kind DESC,t.target DESC
            """).ToListAsync();
        var estimates=await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS(SELECT FROM "CustomerEstimateJobs" x WHERE x."EstimateId"=e."Id" AND x."LocalOperationId"={op}
                AND x."CustomerId"=e."CustomerId") AS "Value" FROM "HousecallProEstimates" e
            WHERE e."LocalOperationId"={op} AND (e."EstimateDate" AT TIME ZONE {operation.TimeZone})::date BETWEEN {start} AND {end}
            """).ToListAsync();
        var reviews=await db.Database.SqlQuery<LedgerReview>($"""
            SELECT recorded AS "Recorded",matched AS "Matched",exceptions::text AS "Exceptions",ledger_hash AS "Digest"
            FROM ledger_reviews WHERE op={op} AND start_day={start} AND end_day={end} ORDER BY id DESC LIMIT 10
            """).ToListAsync();
        await tx.CommitAsync();
        return new(operation,start,end,JobTimeService.Day(clock.GetUtcNow(),TimeZoneInfo.FindSystemTimeZoneById(operation.TimeZone)),
            entries,jobs,estimates.Count,estimates.Count(x=>x),reviews);
    }

    internal static string Hash(string input)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    internal async Task Reconcile(ClaimsPrincipal user,Statement displayed,string csv)
    {
        var op=displayed.Operation.Id;
        var live=await Read(user,op,displayed.Start,displayed.End);
        var ledger=live.Csv();
        if(ledger!=displayed.Csv())throw new WorkforceError("Ledger changed. Reload before comparing.");
        var lines=csv.TrimStart('\uFEFF').Replace("\r\n","\n").TrimEnd().Split('\n');
        if(csv.Length>2000000 || lines.Length<2 || lines[0]!="Operation,Reference,Date,Amount")
            throw new WorkforceError("Use the exported CSV header and at least one transaction.");
        var external=new Dictionary<string,(DateOnly Day,decimal Amount)>();
        foreach(var line in lines.Skip(1))
        {
            var p=line.Split(',');
            if(p.Length!=4 || p[0]!=op.ToString(CultureInfo.InvariantCulture) ||
                !System.Text.RegularExpressions.Regex.IsMatch(p[1],@"\A(Invoice|Receipt|Bill|Credit|Direct|Labor)-[1-9][0-9]{0,18}\z") ||
                !DateOnly.TryParseExact(p[2],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date) ||
                date<live.Start || date>live.End ||
                !decimal.TryParse(p[3],NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var amount)
                || decimal.Round(amount,2)!=amount || !external.TryAdd(p[1],(date,amount)))
                throw new WorkforceError($"Check operation, reference, date, amount or duplicate on row {external.Count+2}.");
        }
        var gaps=new List<LedgerGap>();
        int matched=0;
        foreach(var local in live.Period.Where(x=>x.Posted))
        {
            if(!external.Remove(local.Key,out var other))gaps.Add(new(local.Key,local.Day,local.Amount,null,null));
            else if(other.Day!=local.Day || other.Amount!=local.Amount)gaps.Add(new(local.Key,local.Day,local.Amount,other.Day,other.Amount));
            else matched++;
        }
        gaps.AddRange(external.Select(p=>new LedgerGap(p.Key,null,null,p.Value.Day,p.Value.Amount)));
        await using var db=await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO ledger_reviews(op,start_day,end_day,actor,matched,exceptions,source_hash,ledger_hash)
            VALUES({op},{live.Start},{live.End},{WorkforceService.Actor(user)},{matched},
                CAST({JsonSerializer.Serialize(gaps)} AS jsonb),{Hash(csv)},{Hash(ledger)})
            """);
    }
}
