using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Authorization;
using CharleyCompany.Dashboard.Web.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class RecordFileLibrary(IDbContextFactory<ApplicationDbContext> factory,OperationAccessService access,
    IOptions<EstimateMediaPilotOptions> pilot,MissionBridge bridge,DocumentObjectStore objects,IAuthorizationService authorization)
{
    public const string Roles=ApplicationRoles.Administrator+","+ApplicationRoles.LocalOperator;
    public static readonly string[] Categories=["Photo","Video","Scan","Proposal","Contract","Permit","Waiver","Receipt","Other"];
    public bool Available=>objects.IsConfigured;
    public Task<bool> Receipts(ClaimsPrincipal user)=>MissionScans.Receipts(user,authorization);
    internal async Task<int[]> Operations(ClaimsPrincipal user,CancellationToken ct)
    {
        if(user.Identity?.IsAuthenticated!=true || (!user.IsInRole(ApplicationRoles.Administrator) &&
            !user.IsInRole(ApplicationRoles.LocalOperator)) || string.IsNullOrEmpty(user.FindFirstValue(ClaimTypes.NameIdentifier))) return [];
        return (await access.GetAccessibleOperationsAsync(user,ct)).Select(x=>x.Id).ToArray();
    }

    public async Task<List<FileCustomer>> Search(ClaimsPrincipal user,int op,string term,CancellationToken ct)
    {
        if(!(await Operations(user,ct)).Contains(op)) return [];
        await using var db=await factory.CreateDbContextAsync(ct);
        term=term.Trim();
        var query=db.Customers.AsNoTracking().Where(c=>c.LocalOperationId==op);
        if(term.Length>0)
        {
            var pattern="%"+term.Replace("\\","\\\\").Replace("%","\\%").Replace("_","\\_")+"%";
            query=query.Where(c=>EF.Functions.ILike(c.DisplayName??"",pattern) ||
                c.Contacts.Any(x=>EF.Functions.ILike(x.Value,pattern)) ||
                c.Properties.Any(x=>EF.Functions.ILike(x.Address,pattern)) ||
                c.Estimates.Any(x=>EF.Functions.ILike(x.EstimateNumber??"",pattern)) ||
                c.Jobs.Any(x=>EF.Functions.ILike(x.JobNumber??"",pattern)));
        }
        return await query.OrderBy(x=>x.DisplayName).ThenBy(x=>x.Id).Take(51)
            .Select(x=>new FileCustomer(x.Id,op,x.DisplayName??"Unnamed customer",x.NeedsReview)).ToListAsync(ct);
    }

    public async Task<FileCustomer?> Customer(ClaimsPrincipal user,long id,CancellationToken ct)
    {
        var allowed=await Operations(user,ct);
        await using var db=await factory.CreateDbContextAsync(ct);
        return await db.Customers.Where(x=>x.Id==id && allowed.Contains(x.LocalOperationId))
            .Select(x=>new FileCustomer(x.Id,x.LocalOperationId,x.DisplayName??"Unnamed customer",x.NeedsReview))
            .SingleOrDefaultAsync(ct);
    }

    public async Task<List<FileTarget>> Targets(ClaimsPrincipal user,long customer,CancellationToken ct)
    {
        var allowed=await Operations(user,ct);
        await using var db=await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<FileTarget>($"""
            SELECT op AS "Operation",customer AS "Customer",kind AS "Kind",target AS "Target",label AS "Label"
            FROM record_file_targets WHERE customer={customer} AND op=ANY({allowed}) ORDER BY kind,label,target
            """).ToListAsync(ct);
    }

    private async Task<int[]> Galleries(ClaimsPrincipal user,CancellationToken ct) =>
        (await access.GetAccessibleOperationsAsync(user,ct)).Where(o=>pilot.Value.IncludesOperation(o.Slug) ||
            bridge.Binding(o.Id) is {Publish:true}).Select(o=>o.Id).ToArray();

    public async Task<List<FileEntry>> List(ClaimsPrincipal user,FileTarget target,CancellationToken ct)
    {
        if(!(await Operations(user,ct)).Contains(target.Operation)) return [];
        await using var db=await factory.CreateDbContextAsync(ct);
        var gallery=(await Galleries(user,ct)).Contains(target.Operation);
        var receipts=await Receipts(user);
        var entries=await db.Database.SqlQuery<FileEntry>($"""
            SELECT f.id AS "Id",f.filename AS "Name",f.category AS "Category",f.label AS "Label",
                f.kind AS "Kind",f.target AS "Target",f.origin AS "Origin",f.size_bytes AS "Size",f.captured AS "Captured"
            FROM record_file_library f
            LEFT JOIN "QuoteCases" q ON q."Id"=f.quote
            LEFT JOIN "HousecallProEstimates" e ON e."LocalOperationId"=f.op AND e."CustomerId"=f.customer
                AND e."ExternalId"=q."HousecallProQuoteId"
            WHERE f.customer={target.Customer} AND f.op={target.Operation} AND (f.origin<>'gallery' OR {gallery})
            AND (f.category<>'Receipt' OR {receipts})
            AND ({target.Kind}='customer' OR (f.kind={target.Kind} AND f.target={target.Target})
              OR ({target.Kind}='estimate' AND e."Id"={target.Target})
              OR ({target.Kind}='quote' AND EXISTS (
                  SELECT 1 FROM "QuoteCases" w JOIN "HousecallProEstimates" h ON h."ExternalId"=w."HousecallProQuoteId"
                   AND h."LocalOperationId"=w."LocalOperationId" AND h."CustomerId"=w."CustomerId"
                  WHERE w."Id"={target.Target} AND h."Id"=f.estimate))
              OR ({target.Kind}='work' AND EXISTS (
                  SELECT 1 FROM centcom_job_sources s WHERE s.id={target.Target} AND s.op=f.op
                    AND s.customer=f.customer AND s.kind=f.kind AND s.target=f.target))
              OR ({target.Kind}='job' AND EXISTS (
                  SELECT 1 FROM "CustomerEstimateJobs" j WHERE j."CustomerId"=f.customer AND j."LocalOperationId"=f.op
                  AND j."JobId"={target.Target} AND j."EstimateId"=coalesce(f.estimate,e."Id"))))
            ORDER BY f.captured DESC,f.id
            """).ToListAsync(ct);
        // Keep Mission-owned documents and receipts on their original authorization
        // and revision paths. Do not resurrect removed copies or expose withdrawn scans.
        if(bridge.Binding(target.Operation) is not {Publish:true} b) return entries;
        var mission=await db.Database.SqlQuery<FileEntry>($"""
            WITH copies AS (
                SELECT r.entry,r.kind,r.external_id,r.received,
                    CASE WHEN r.kind='estimator-copy' THEN r.event_key::jsonb END body
                FROM mission_reference r WHERE r.local_id={b.LocalId} AND r.operation={b.Operation}
                    AND r.account={b.Account} AND NOT r.withdrawn
                    AND (r.kind IN ('scan-0-document','scan-1-document','estimator-copy')
                        OR (r.kind='scan-1-receipt' AND {receipts}))
            )
            SELECT r.entry AS "Id",CASE WHEN r.kind='scan-1-receipt' THEN 'Receipt.pdf'
                    WHEN r.kind='estimator-copy' THEN 'Mission '||(r.body->>'Kind')||'.'||(r.body->>'Extension')
                    ELSE 'Scanned document.pdf' END AS "Name",
                CASE WHEN r.kind='scan-1-receipt' THEN 'Receipt' ELSE 'Mission' END AS "Category",
                t.label AS "Label",t.kind AS "Kind",t.target AS "Target",
                CASE WHEN r.kind='estimator-copy' THEN 'files' ELSE 'scans' END AS "Origin",
                0::bigint AS "Size",r.received AS "Captured"
            FROM copies r
            JOIN mission_dispatch d ON d.operation={b.Operation} AND d.local_id={b.LocalId} AND d.account={b.Account}
                AND d.external_id=r.external_id AND d.payload->>'Deleted'='false'
                AND d.kind=CASE WHEN r.kind='estimator-copy' THEN (r.body->>'WorkKind')::int
                                WHEN r.kind='scan-0-document' THEN 0 ELSE 1 END
            LEFT JOIN "HousecallProJobs" j ON d.kind=1 AND j."LocalOperationId"=d.local_id AND j."ExternalId"=d.external_id
            LEFT JOIN "HousecallProEstimates" e ON d.kind=0 AND e."LocalOperationId"=d.local_id AND e."ExternalId"=d.external_id
            JOIN record_file_targets t ON t.op=d.local_id AND t.customer={target.Customer}
                AND t.kind=CASE WHEN d.kind=1 THEN 'job' ELSE 'estimate' END
                AND t.target=coalesce(j."Id",e."Id")
            WHERE ({target.Kind}='customer' OR (t.kind={target.Kind} AND t.target={target.Target})
                OR ({target.Kind}='work' AND EXISTS (
                    SELECT 1 FROM centcom_job_sources s WHERE s.id={target.Target} AND s.op=t.op
                      AND s.customer=t.customer AND s.kind=t.kind AND s.target=t.target)))
                AND ((r.kind='estimator-copy' AND r.body->>'Gallery' IS NULL AND r.body->>'Kind' IN ('video','photo','design'))
                    OR (r.kind<>'estimator-copy' AND NOT EXISTS(
                        SELECT 1 FROM copies c WHERE c.body->>'Source'=r.entry::text AND c.body->>'Gallery' IS NOT NULL
                        AND c.body->>'Kind'='document')))
            """).ToListAsync(ct);
        return entries.Concat(mission).OrderByDescending(x=>x.Captured).ToList();
    }

    internal async Task<IResult> Download(ClaimsPrincipal user,Guid id,CancellationToken ct)
    {
        var allowed=await Operations(user,ct);
        var gallery=await Galleries(user,ct);
        var receipts=await Receipts(user);
        await using var db=await factory.CreateDbContextAsync(ct);
        var file=await db.Database.SqlQuery<FileObject>($"""
            SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",filename AS "Name",mime AS "Mime"
            FROM record_file_library WHERE id={id} AND op=ANY({allowed}) AND (origin<>'gallery' OR op=ANY({gallery}))
                AND (category<>'Receipt' OR {receipts})
            """).SingleOrDefaultAsync(ct);
        if(file==null) return Results.NotFound();
        var data=await RecordFileStore.OpenVerified(objects,file,ct);
        await RecordFileStore.Audit(db,id,user.FindFirstValue(ClaimTypes.NameIdentifier)!,"download",ct);
        return Results.File(data,"application/octet-stream",file.Name);
    }

    public async Task<bool> Archive(ClaimsPrincipal user,Guid id,CancellationToken ct)
    {
        var allowed=await Operations(user,ct);
        var actor=user.FindFirstValue(ClaimTypes.NameIdentifier);
        var receipts=await Receipts(user);
        await using var db=await factory.CreateDbContextAsync(ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE record_files SET archived=now(),archived_by={actor}
            WHERE id={id} AND op=ANY({allowed}) AND origin='upload' AND archived IS NULL
              AND category NOT IN ('Official proposal','Signed proposal','Signature evidence','Change order','Signed change order')
              AND (category<>'Receipt' OR {receipts})
              AND (actor={actor} OR {user.IsInRole(ApplicationRoles.Administrator)})
              AND EXISTS(SELECT 1 FROM record_file_library WHERE id={id})
            """,ct)!=1) return false;
        await RecordFileStore.Audit(db,id,actor!,"archive",ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
