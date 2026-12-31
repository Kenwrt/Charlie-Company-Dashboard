using System.Security.Claims;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record JobOrigin(long Id,int Quote,int Operation,long Customer,Guid Proposal,DateTimeOffset Created,
    DateTimeOffset Accepted,string Snapshot,Guid Original,Guid Executed,Guid Evidence,decimal RevisedTotal)
{
    internal ProposalSnapshot Contract => JsonSerializer.Deserialize<ProposalSnapshot>(Snapshot)!;
}

internal sealed class CentComJobs(IDbContextFactory<ApplicationDbContext> factory,RecordFileLibrary files,ProposalArchive archive)
{
    internal async Task<List<JobOrigin>> Find(ClaimsPrincipal user,int? quote=null,long? id=null)
    {
        var ops=await files.Operations(user,default);
        await using var db=await factory.CreateDbContextAsync();
        var query=db.Database.SqlQuery<JobOrigin>($"""
            SELECT j.id AS "Id",j.quote AS "Quote",j.op AS "Operation",j.customer AS "Customer",
                j.proposal AS "Proposal",j.created AS "Created",p."AcceptedAt" AS "Accepted",
                p."Snapshot",p."Original",p."Executed",p."Evidence",c.current_total AS "RevisedTotal"
            FROM centcom_jobs j JOIN centcom_proposals p ON p."Id"=j.proposal
            JOIN centcom_contracts c ON c.id=j.id
            JOIN centcom_job_sources s ON s.id=j.id AND s.kind='quote'
            WHERE j.op=ANY({ops})
            """);
        if(quote.HasValue)query=query.Where(x=>x.Quote==quote.Value);
        if(id.HasValue)query=query.Where(x=>x.Id==id.Value);
        return await query.OrderByDescending(x=>x.Created).ToListAsync();
    }

    internal async Task<long> ConvertSigned(ClaimsPrincipal user,Guid proposal)
    {
        var ops=await files.Operations(user,default);
        var actor=user.FindFirstValue(ClaimTypes.NameIdentifier);
        await using var db=await factory.CreateDbContextAsync();
        var p=await ProposalArchive.Rows(db).SingleOrDefaultAsync(x=>x.JobId==null && x.Id==proposal &&
            ops.Contains(x.Operation) && x.State=="Signed" && x.AcceptedAt!=null);
        if(p==null)throw new ProposalError("A completed, accessible signature is required.");
        var existing=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM centcom_jobs WHERE proposal={proposal}
            """).SingleOrDefaultAsync();
        if(existing!=0)return existing;

        // Verify all three archived objects before taking a database lock. No R2 copies or moves.
        var original=await archive.Read(db,p,p.Original,default);
        var signed=await archive.Read(db,p,p.Executed,default);
        var evidence=await archive.Read(db,p,p.Evidence,default);
        using var document=JsonDocument.Parse(evidence.Bytes);
        var proof=document.RootElement;
        if(proof.GetProperty("Id").GetGuid()!=p.Id || proof.GetProperty("Customer").GetInt64()!=p.Customer ||
            proof.GetProperty("Quote").GetInt32()!=p.Quote || proof.GetProperty("Version").GetInt32()!=p.Version ||
            proof.GetProperty("OriginalSha256").GetString()!=original.Digest ||
            proof.GetProperty("SignedSha256").GetString()!=signed.Digest)
            throw new ProposalError("Signature evidence did not match the selected estimate.");

        await using var tx=await db.Database.BeginTransactionAsync();
        var q=await db.QuoteCases.FromSqlInterpolated($"""
            SELECT * FROM "QuoteCases" WHERE "Id"={p.Quote} AND "CustomerId"={p.Customer}
                AND "LocalOperationId"={p.Operation} FOR UPDATE
            """).SingleOrDefaultAsync();
        if(q?.Status!=QuoteStatuses.Approved ||
            !ProposalService.Current(await ProposalService.Latest(db,p.Quote,[p.Operation]),p))
            throw new ProposalError("Only the latest unchanged, signed and approved estimate can become a job.");

        var created=await db.Database.SqlQuery<long>($"""
            INSERT INTO centcom_jobs(op,customer,quote,version,proposal,created_by,provider_estimate,provider_job)
            VALUES({p.Operation},{p.Customer},{p.Quote},{p.Version},{p.Id},{actor},
                NULLIF(trim({q.HousecallProQuoteId}),''),NULLIF(trim({q.HousecallProJobId}),''))
            ON CONFLICT DO NOTHING RETURNING id AS "Value"
            """).ToListAsync();
        if(created.Count==0)
        {
            var other=await db.Database.SqlQuery<long>($"""
                SELECT id AS "Value" FROM centcom_jobs WHERE proposal={proposal}
                """).SingleOrDefaultAsync();
            if(other==0)throw new ProposalError("This estimate or linked provider record already has a CentCom job.");
            return other;
        }
        var id=created.Single();
        db.QuoteAuditEvents.Add(new QuoteAuditEvent {
            QuoteCaseId=p.Quote,UserId=actor,PreviousStatus=q.Status,NewStatus=q.Status,
            Explanation=$"Created CentCom job CC-{id} from signed proposal {proposal:D}, version {p.Details().Revision}."
        });
        await db.SaveChangesAsync();
        await RecordFileStore.Audit(db,p.Executed,actor!,"job-created",default);
        await tx.CommitAsync();
        return id;
    }
}
