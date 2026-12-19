using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record MissionPicture(Guid EntryId,string ExternalTicketId,int Revision,int WorkKind,DateTimeOffset CapturedAt,byte[] Jpeg);
internal static class EstimatorGallery
{
    internal static async Task<EstimateMediaLink> Link(ApplicationDbContext db,int op,string account,
        string estimateId,string number,string customer,string address,string? managedProject,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
        var link=await db.Set<EstimateMediaLink>().SingleOrDefaultAsync(l=>l.LocalOperationId==op && l.EstimateId==estimateId,ct);
        var quote=await db.Set<QuoteCase>().SingleOrDefaultAsync(q=>q.LocalOperationId==op && q.HousecallProQuoteId==estimateId,ct);
        if (link!=null && (link.CompanyId!=account || quote?.Id!=link.QuoteId)) throw new InvalidDataException();
        if (quote==null)
        {
            quote=new QuoteCase {LocalOperationId=op,HousecallProQuoteId=estimateId,HousecallProEstimateNumber=number,
                CustomerName=customer,CustomerAddress=address,WorkDescription="Estimate workspace created from Housecall Pro."};
            quote.Versions.Add(new QuoteVersion {OptionsJson=new EstimateOptions().Write()});
            db.Add(quote);
            await db.SaveChangesAsync(ct);
        }
        if (link==null)
        {
            link=new EstimateMediaLink {LocalOperationId=op,CompanyId=account,QuoteId=quote.Id,EstimateId=estimateId,State="Gallery"};
            db.Add(link);
        }
        if (managedProject!=null)
        {
            if ((link.ProjectId!=null && link.ProjectId!=managedProject) ||
                (quote.CompanyCamProjectId!=null && quote.CompanyCamProjectId!=managedProject)) throw new InvalidDataException();
            link.ProjectId=quote.CompanyCamProjectId=managedProject;
            link.State="Ready";
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return link;
    }

    internal static async Task<EstimateMediaItem> Save(ApplicationDbContext db,EstimateMediaStorage storage,int linkId,
        string source,DateTimeOffset captured,MediaBytes media,string state,CancellationToken ct)
    {
        var row=await db.Set<EstimateMediaItem>().SingleOrDefaultAsync(x=>x.LinkId==linkId && x.Kind=="photo" && x.SourceId==source,ct);
        if (row==null)
        {
            row=new EstimateMediaItem {LinkId=linkId,Kind="photo",SourceId=source,CapturedAt=captured.ToUniversalTime(),State="Storing"};
            db.Add(row);
            await db.SaveChangesAsync(ct);
        }
        if (row.RemovedAt!=null) return row;
        if (!storage.Contains(row)) await storage.SaveAsync(row,media,ct);
        if (row.State=="Storing" || state=="JobPosted" || row.State=="Pending") row.State=state;
        await db.SaveChangesAsync(ct);
        return row;
    }

    internal static async Task<IResult> Receive(ApplicationDbContext db,MissionBinding binding,
        EstimateMediaProvider provider,EstimateMediaStorage storage,MissionPicture pic,CancellationToken ct)
    {
        if (!binding.Publish || pic.EntryId==Guid.Empty || pic.Revision<0 || pic.WorkKind is not (0 or 1) ||
            pic.CapturedAt==default || pic.CapturedAt>DateTimeOffset.UtcNow.AddMinutes(10) ||
            pic.Jpeg is not {Length:>=4 and <=16777216} || pic.Jpeg[0]!=255 || pic.Jpeg[1]!=216 ||
            pic.Jpeg[2]!=255 || pic.Jpeg[^2]!=255 || pic.Jpeg[^1]!=217) return Results.BadRequest();
        var source=await db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch WHERE operation={binding.Operation} AND
            local_id={binding.LocalId} AND account={binding.Account} AND external_id={pic.ExternalTicketId}
            AND kind={pic.WorkKind} AND payload->>'Deleted'='false'
            """).SingleOrDefaultAsync(ct);
        if (source==null) return Results.Conflict();
        var item=JsonSerializer.Deserialize<MissionDispatch>(source)!;
        var bytes=new MediaBytes(pic.Jpeg,"image/jpeg","jpg");
        MissionDispatch? estimate=item;
        string? jobId=null;
        JsonElement job=default;
        if (item.Kind==1)
        {
            jobId=item.ExternalId;
            job=await provider.JobAsync(binding.Account,jobId,ct);
            var parent=Text(job,"original_estimate_id");
            if (parent!=null)
            {
                var json=await db.Database.SqlQuery<string>($"""
                   SELECT payload::text AS "Value" FROM mission_dispatch WHERE operation={binding.Operation}
                   AND local_id={binding.LocalId} AND account={binding.Account} AND kind=0 AND payload->>'Deleted'='false'
                   AND payload->>'CustomerId'={item.CustomerId} AND (external_id={parent} OR (payload->'OptionIds') ? {parent})
                   """).SingleOrDefaultAsync(ct);
                if (json==null) return Results.Conflict();
                estimate=JsonSerializer.Deserialize<MissionDispatch>(json);
            }
            else estimate=null;
        }
        else
        {
            var parents=(item.OptionIds ?? []).Append(item.ExternalId).ToArray();
            var jobs=await db.Database.SqlQuery<string>($"""
                SELECT external_id AS "Value" FROM mission_dispatch WHERE operation={binding.Operation}
                AND local_id={binding.LocalId} AND account={binding.Account} AND kind=1 AND payload->>'Deleted'='false'
                AND lower(coalesce(payload->>'Status','')) NOT LIKE '%cancel%'
                AND payload->>'CustomerId'={item.CustomerId} AND payload->>'OriginalEstimateId'=ANY({parents})
                """).Take(2).ToArrayAsync(ct);
            // With multiple jobs an estimate photo belongs in the gallery only.
            if (jobs.Length==1)
            {
                jobId=jobs[0];
                job=await provider.JobAsync(binding.Account,jobId,ct);
                if (!parents.Contains(Text(job,"original_estimate_id"))) return Results.Conflict();
            }
        }
        var deliver=false;
        if (jobId!=null)
        {
            if (Text(Property(job,"customer"),"id")!=item.CustomerId ||
                !DateTimeOffset.TryParse(Text(job,"created_at"),CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var created))
                return Results.Conflict();
            deliver=pic.CapturedAt>=created && Text(job,"work_status")?.Contains("cancel",StringComparison.OrdinalIgnoreCase)!=true && Property(job,"canceled_at").ValueKind==JsonValueKind.Null &&
                Property(job,"deleted_at").ValueKind==JsonValueKind.Null;
        }
        EstimateMediaItem? row=null;
        if (estimate!=null)
        {
            var link=await Link(db,binding.LocalId,binding.Account,estimate.ExternalId,estimate.Number,estimate.CustomerName,estimate.Address,null,ct);
            row=await Save(db,storage,link.Id,"mission-"+pic.EntryId.ToString("N"),pic.CapturedAt,bytes,deliver?"JobPending":"Gallery",ct);
            if (row.RemovedAt!=null || row.State=="JobPosted") return Results.Ok();
        }
        if (deliver && jobId!=null)
        {
            var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"mission/{binding.Operation:D}/{jobId}/{pic.EntryId:D}")));
            var filename=$"ccd-mission-{digest[..32]}.jpg";
            if (EstimateMediaPilot.FindAttachment(job,filename)==null)
            {
                var path=Path.Combine(storage.Root,"job-progress-claims");
                Directory.CreateDirectory(path);
                try { using var claim=File.Open(Path.Combine(path,digest),FileMode.CreateNew,FileAccess.Write,FileShare.None); }
                catch (IOException) { return Results.Conflict(); }
                await provider.UploadJobAsync(binding.Account,jobId,filename,bytes,ct);
                job=await provider.JobAsync(binding.Account,jobId,ct);
                if (EstimateMediaPilot.FindAttachment(job,filename)==null) return Results.Conflict();
            }
            if (row!=null)
            {
                row.State="JobPosted";
                row.Filename=filename;
                await db.SaveChangesAsync(ct);
            }
        }
        return Results.Ok();
    }
}
