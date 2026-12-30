using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;
using static CharleyCompany.Dashboard.Web.Services.MissionFiles;

namespace CharleyCompany.Dashboard.Web.Services;

// Only indexed, non-financial files enter this queue. Never repeat a POST after an ambiguous response.
internal sealed class MissionDelivery(IServiceScopeFactory scopes,IConfiguration configuration,
    ILogger<MissionDelivery> log):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!configuration.GetValue<bool>("Mission:Enabled")) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var bindings=configuration.GetSection("Mission:Bindings").Get<MissionBinding[]>() ?? [];
                foreach (var binding in bindings.Where(x=>x.Publish))
                {
                    using var scope=scopes.CreateScope();
                    var bridge=scope.ServiceProvider.GetRequiredService<MissionBridge>();
                    if (await bridge.Active(binding.Operation,ct) is not {Publish:true} b) continue;
                    var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                    var pending=await db.Database.SqlQuery<Guid>($"""
                        SELECT entry AS "Value" FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId}
                        AND account={b.Account} AND kind='estimator-copy' AND NOT withdrawn
                        AND CASE WHEN kind='estimator-copy' THEN event_key::jsonb->>'State' END IN ('Pending','Sending')
                        AND received<now()-interval '10 seconds' ORDER BY received LIMIT 12
                        """).ToListAsync(ct);
                    foreach (var id in pending)
                    {
                        try
                        {
                            using var attempt=scopes.CreateScope();
                            var services=attempt.ServiceProvider;
                            await Process(services.GetRequiredService<ApplicationDbContext>(),b,id,
                                services.GetRequiredService<EstimateMediaProvider>(),services.GetRequiredService<DocumentObjectStore>(),ct);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        { log.LogWarning("Mission attachment deferred {Id} {Failure}",id,ex.GetType().Name); }
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { log.LogWarning("Mission delivery deferred {Failure}",ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(30),ct);
        }
    }

    async Task Process(ApplicationDbContext db,MissionBinding b,Guid id,EstimateMediaProvider provider,
        DocumentObjectStore archive,CancellationToken ct)
    {
        var row=await Rows(db,b).SingleOrDefaultAsync(x=>x.Id==id,ct);
        if (row==null) return;
        var copy=Parse(row);
        if (copy.State is not ("Pending" or "Sending") || copy.Kind is not ("photo" or "video" or "design" or "document")) return;
        // Rotate deferred rows to the back without allowing two workers to claim the same revision.
        var rev=row.Revision;
        async Task<bool> Update(Copy next)
        {
            var body=JsonSerializer.Serialize(next);
            var changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE mission_reference SET event_key={body},revision=revision+1,received=now()
                WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
                AND entry={id} AND kind='estimator-copy' AND revision={rev} AND NOT withdrawn
                """,ct);
            rev++;
            return changed==1;
        }
        if (!await Update(copy)) return;
        var work=await Project(db,b,row.External,copy.WorkKind,ct);
        if (work==null || string.IsNullOrWhiteSpace(work.CustomerId)) return;
        EstimateMediaItem? gallery=null;
        if (copy.Gallery is int mediaId)
        {
            gallery=await db.Set<EstimateMediaItem>().Include(x=>x.Link).SingleOrDefaultAsync(x=>x.Id==mediaId &&
                x.Link.LocalOperationId==b.LocalId && x.Link.CompanyId==b.Account && x.RemovedAt==null,ct);
            if (gallery==null) { await Update(copy with {State="Removed"}); return; }
        }
        string? job=copy.Job;
        string? option=copy.Option;
        if (copy.State=="Pending")
        {
            if (work.Kind==1) job=work.ExternalId;
            else
            {
                var parents=(work.OptionIds ?? []).Append(work.ExternalId).ToArray();
                var jobs=await db.Database.SqlQuery<string>($"""
                    SELECT external_id AS "Value" FROM mission_dispatch WHERE operation={b.Operation} AND local_id={b.LocalId}
                    AND account={b.Account} AND kind=1 AND payload->>'Deleted'='false' AND payload->>'CustomerId'={work.CustomerId}
                    AND lower(coalesce(payload->>'Status','')) NOT LIKE '%cancel%' AND payload->>'OriginalEstimateId'=ANY({parents})
                    """).Take(2).ToListAsync(ct);
                if (jobs.Count==1)
                {
                    var candidate=await provider.JobAsync(b.Account,jobs[0],ct);
                    if (!parents.Contains(Text(candidate,"original_estimate_id"))) return;
                    if (DateTimeOffset.TryParse(Text(candidate,"created_at"),out var created) && copy.Captured>=created) job=jobs[0];
                }
            }
        }
        JsonElement target;
        if (job!=null)
        {
            target=await provider.JobAsync(b.Account,job,ct);
            if (Text(Property(target,"customer"),"id")!=work.CustomerId ||
                Text(target,"work_status")?.Contains("cancel",StringComparison.OrdinalIgnoreCase)==true ||
                Property(target,"canceled_at").ValueKind!=JsonValueKind.Null ||
                Property(target,"deleted_at").ValueKind!=JsonValueKind.Null ||
                !DateTimeOffset.TryParse(Text(target,"created_at"),out var created) || copy.Captured<created) return;
            if (work.Kind==0 && !(work.OptionIds ?? []).Append(work.ExternalId).Contains(Text(target,"original_estimate_id"))) return;
        }
        else
        {
            if (work.Kind!=0 || gallery==null || gallery.Link.EstimateId!=work.ExternalId) return;
            var estimate=await provider.EstimateAsync(b.Account,work.ExternalId,ct);
            if (Text(Property(estimate,"customer"),"id")!=work.CustomerId ||
                Text(estimate,"work_status")?.Contains("cancel",StringComparison.OrdinalIgnoreCase)==true ||
                Text(estimate,"deleted_at")!=null || Text(estimate,"canceled_at")!=null) return;
            var chosen=EstimateMediaPilot.PickOption(estimate,option ?? gallery.TargetOptionId);
            if (chosen==null) return;
            target=chosen.Value;
            option=Text(target,"id");
        }
        var identity=copy.Kind=="photo" && job!=null ? $"mission/{b.Operation:D}/{job}/{copy.Source:D}" :
            $"mission/{b.Operation:D}/{row.External}/{id:D}";
        var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        var name=copy.Filename ?? $"ccd-mission-{digest[..32]}.{copy.Extension}";
        var confirmed=EstimateMediaPilot.FindAttachment(target,name);
        if (confirmed==null)
        {
            if (copy.State=="Sending") return;
            if (job!=null && copy.Kind=="photo" && configuration["EstimateMediaPilot:StoragePath"] is {Length:>0} root &&
                File.Exists(Path.Combine(root,"job-progress-claims",digest))) return;
            using var file=await archive.GetAsync(copy.Key,ct);
            if (file.ContentLength is <=0 or >67108864 || file.Headers.ContentType!=copy.Mime) return;
            using var output=new MemoryStream();
            await file.ResponseStream.CopyToAsync(output,ct);
            if (output.Length!=file.ContentLength) return;
            var media=new MediaBytes(output.ToArray(),copy.Mime,copy.Extension);
            copy=copy with {State="Sending",Job=job,Option=option,Filename=name};
            await using (var tx=await db.Database.BeginTransactionAsync(ct))
            {
                if (!await Update(copy)) return;
                if (gallery!=null)
                {
                    if (await db.Set<EstimateMediaItem>().Where(x=>x.Id==gallery.Id && x.RemovedAt==null &&
                        x.TargetOptionId==gallery.TargetOptionId).ExecuteUpdateAsync(q=>q.SetProperty(x=>x.State,"Sending")
                            .SetProperty(x=>x.TargetOptionId,option).SetProperty(x=>x.Filename,name),ct)!=1) return;
                }
                await tx.CommitAsync(ct);
            }
            if (job!=null) await provider.UploadJobAsync(b.Account,job,name,media,ct);
            else await provider.UploadAsync(gallery!.Link,option!,name,media,ct);
            // The next sweep reads back the exact target, even if the upload response was lost.
            return;
        }
        await using var completed=await db.Database.BeginTransactionAsync(ct);
        if (!await Update(copy with {State="Sent",Job=job,Option=option,Filename=name,Attachment=confirmed})) return;
        if (gallery!=null)
            await db.Set<EstimateMediaItem>().Where(x=>x.Id==gallery.Id).ExecuteUpdateAsync(q=>q
                .SetProperty(x=>x.State,job==null ? "Posted" : "JobPosted").SetProperty(x=>x.Filename,name)
                .SetProperty(x=>x.AttachmentId,confirmed).SetProperty(x=>x.TargetOptionId,option),ct);
        await completed.CommitAsync(ct);
    }
}
