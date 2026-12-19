using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed partial class EstimateMediaPilot
{
    internal async Task<string> RecoverAsync(MissionBinding binding,IServiceProvider services,CancellationToken ct)
    {
        await exclusive.WaitAsync(ct);
        try
        {
            await using var db=await database.CreateDbContextAsync(ct);
            var op=await db.LocalOperations.SingleAsync(o=>o.Id==binding.LocalId && o.IsActive,ct);
            var company=op.Slug==NashvilleSlug ? options.Value.NashvilleCompanyId : op.HousecallProLocationId;
            if (!options.Value.Enabled || company!=binding.Account) throw new InvalidOperationException();
            var account=await provider.VerifyCompanyCamAccountAsync(ct);
            var source=services.GetRequiredService<DashboardPhotoSource>();
            var location=op.Slug switch { NashvilleSlug=>"Nashville", OperationSlug=>"Murfreesboro", _=>op.EffectiveDisplayName };
            var review=0;
            var processed=0;
            var restored=0;
            // Only enrol estimates with a dashboard workspace. Never adopt a native or unknown project.
            var candidates=await db.HousecallProEstimates.AsNoTracking().Where(e=>e.LocalOperationId==op.Id &&
                db.Set<QuoteCase>().Any(q=>q.LocalOperationId==op.Id && q.HousecallProQuoteId==e.ExternalId &&
                    (q.CompanyCamProjectId==null || q.CompanyCamProjectId=="")) &&
                !db.Set<EstimateMediaLink>().Any(l=>l.LocalOperationId==op.Id && l.EstimateId==e.ExternalId)).ToListAsync(ct);
            foreach (var candidate in candidates) await RegisterAsync(op,company,candidate,ct);
            var links=await db.Set<EstimateMediaLink>().AsNoTracking().Where(l=>l.LocalOperationId==op.Id &&
                l.CompanyId==company).OrderBy(l=>l.Id).ToArrayAsync(ct);
            var quoteIds=links.Select(l=>l.QuoteId).ToArray();
            review+=await db.Set<QuoteProjectTaskPhoto>().CountAsync(p=>p.RemovedAt==null &&
                p.QuoteProjectTask.QuoteCase.LocalOperationId==op.Id && !quoteIds.Contains(p.QuoteProjectTask.QuoteCaseId),ct);
            foreach (var link in links)
            {
                try
                {
                    if (link.ProjectId==null || link.State=="Unlabeled")
                    {
                        await SyncAsync(link.Id,account,null,null,new ConvertedEstimateMediaPilot(provider,storage),location,ct);
                        var updated=await db.Set<EstimateMediaLink>().AsNoTracking().SingleAsync(l=>l.Id==link.Id,ct);
                        link.ProjectId=updated.ProjectId;
                    }
                    if (link.ProjectId is not {Length:>0} project || !await db.Set<QuoteCase>().AnyAsync(q=>
                        q.LocalOperationId==op.Id && q.Id==link.QuoteId && q.CompanyCamProjectId==project &&
                        q.HousecallProQuoteId==link.EstimateId,ct)) { review++; continue; }
                    var remote=await provider.ProjectAsync(project,ct);
                    var marker=$"CCD source record | Housecall Pro location: {location} | Location ID: {company} | Estimate ID: {link.EstimateId}";
                    if (Text(remote,"company_id")!=account || Text(remote,"id")!=project ||
                        Text(remote,"description")?.Split('\n')[0].TrimEnd('\r')!=marker ||
                        Property(remote,"integrations").ValueKind!=JsonValueKind.Array || Array(remote,"integrations").Length!=0)
                    { review++; continue; }
                    var known=(await provider.ReadMediaAsync(project,"photos",ct)).Select(x=>x.Id).ToHashSet();
                    var originals=await db.Set<EstimateMediaItem>().Where(i=>i.LinkId==link.Id && i.Kind=="photo" &&
                        i.RemovedAt==null).Select(i=>new {i.Id,i.CapturedAt,i.SourceId}).ToArrayAsync(ct);
                    var local=await db.Set<QuoteProjectTaskPhoto>().Where(p=>p.QuoteProjectTask.QuoteCaseId==link.QuoteId &&
                        p.RemovedAt==null && !p.RequirementKey.StartsWith("companycam-")).Select(p=>new {p.Id,p.CapturedAt}).ToArrayAsync(ct);
                    var missing=originals.Where(i=>!known.Contains(i.SourceId)).Select(i=>(Id:i.Id*2,i.CapturedAt))
                        .Concat(local.Select(i=>(Id:i.Id*2+1,i.CapturedAt)));
                    foreach (var photo in missing)
                    {
                        var previous=await db.Database.SqlQuery<string>($"""
                            SELECT coalesce(remote_id,'') AS "Value" FROM cam_recovery_photo
                            WHERE local_id={op.Id} AND project={project} AND source={photo.Id}
                            """).SingleOrDefaultAsync(ct);
                        if (previous!=null) { if (!known.Contains(previous)) review++; continue; }
                        var file=await source.Read(db,binding,photo.Id,ct);
                        if (file==null) { review++; continue; }
                        // Persist the intent before POST. A lost response needs reconciliation, never a blind duplicate.
                        if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                            INSERT INTO cam_recovery_photo(local_id,project,source) VALUES ({op.Id},{project},{photo.Id})
                            ON CONFLICT DO NOTHING
                            """,ct)!=1) continue;
                        var photoId=await provider.RestorePhotoAsync(project,file,photo.CapturedAt,ct);
                        await db.Database.ExecuteSqlInterpolatedAsync($"""
                            UPDATE cam_recovery_photo SET remote_id={photoId} WHERE local_id={op.Id} AND project={project} AND source={photo.Id}
                            """,ct);
                        restored++;
                    }
                    processed++;
                }
                catch (Exception error) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning("CompanyCam recovery deferred for link {Id} ({Reason})",link.Id,error.GetType().Name);
                    review++;
                }
            }
            return $"{processed} dashboard projects checked, {restored} photos restored, {review} items need review.";
        }
        finally { exclusive.Release(); }
    }
}
