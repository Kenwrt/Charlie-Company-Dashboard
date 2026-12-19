using System.Globalization;
using Microsoft.EntityFrameworkCore;
using CharleyCompany.Dashboard.Web.Data;
using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Options;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed class ConvertedEstimateMediaPilot(EstimateMediaProvider provider, EstimateMediaStorage storage, IDbContextFactory<ApplicationDbContext>? factory=null,int operation=0)
{
    internal static bool Owns(JsonElement project,string account,string projectId,string marker)
    {
        var first=Text(project,"description")?.Split('\n')[0].Trim();
        // CompanyCam returns the original one-line marker as a rich-text paragraph.
        return Text(project,"id")==projectId && Text(project,"company_id")==account &&
            (first==marker || first=="<p>"+marker+"</p>") &&
            Property(project,"integrations").ValueKind==JsonValueKind.Array && Array(project,"integrations").Length==0;
    }

    internal static string? FindJob(JsonElement estimate, IReadOnlyList<JsonElement> jobs)
    {
        var options = OptionIds(estimate);
        var matches = jobs.Where(job => CopiedOptions(job).Any(options.Contains)
            || Text(job, "original_estimate_id") is { } original && options.Contains(original)).ToArray();
        // A canceled copy must not block its active replacement. Keep a sole inactive
        // match for archiving photos without renaming or posting to that job.
        var active = matches.Where(j => Text(j,"deleted_at")==null && Text(j,"canceled_at")==null &&
            Text(j,"work_status")?.Contains("cancel",StringComparison.OrdinalIgnoreCase)!=true).ToArray();
        if (active.Length>0) matches=active;
        return matches.Length switch
        {
            0 => null,
            1 => Text(matches[0], "id") ?? throw new PilotMediaException("The converted job needs an exact ID."),
            _ => throw new PilotMediaException("More than one Housecall Pro job copied options from this estimate.")
        };
    }

    private static string[] CopiedOptions(JsonElement job) => Array(job, "original_estimate_uuids")
        .Select(id => id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "").ToArray();

    private static HashSet<string> OptionIds(JsonElement estimate) => Array(estimate, "options")
        .Select(option => Text(option, "id")).OfType<string>().ToHashSet(StringComparer.Ordinal);

    internal bool HasJobBinding(string company, string estimateId) => File.Exists(BindingPath(company, estimateId));

    private string BindingPath(string company, string estimateId)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { company, estimateId })));
        return Path.Combine(storage.Root, "job-handoffs", digest);
    }

    internal async Task SyncAsync(ConvertedEstimateMediaOptions target, string account, CancellationToken ct,
        JsonElement? confirmedEstimate = null, IReadOnlySet<string>? sentEstimatePhotos = null,
        string locationName = "Murfreesboro")
    {
        if (target.ProgressAfterUtc is not { } cutoff || string.IsNullOrWhiteSpace(target.CompanyId) ||
            string.IsNullOrWhiteSpace(target.EstimateId) || string.IsNullOrWhiteSpace(target.JobId) ||
            string.IsNullOrWhiteSpace(target.ProjectId))
            throw new PilotMediaException("The converted estimate pilot needs exact provider IDs and a progress cutoff.");

        var estimate = confirmedEstimate ?? await provider.EstimateAsync(target.CompanyId, target.EstimateId, ct);
        var job = await provider.JobAsync(target.CompanyId, target.JobId, ct);
        var copiedOptions = CopiedOptions(job);
        var optionIds = OptionIds(estimate);
        var original = Text(job, "original_estimate_id");
        var customer = Property(estimate, "customer");
        var customerId = Text(customer, "id");
        var name = Text(customer, "display_name") ?? string.Join(" ", new[] { Text(customer, "first_name"),
            Text(customer, "last_name") }.OfType<string>());
        var estimateNumber = Text(estimate, "estimate_number");
        var jobNumber = Text(job, "invoice_number");
        if (original is null || !optionIds.Contains(original) || copiedOptions.Length == 0 ||
            !copiedOptions.Contains(original) || copiedOptions.Any(id => !optionIds.Contains(id)) ||
            customerId is null || customerId != Text(Property(job, "customer"), "id") ||
            string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(estimateNumber) || string.IsNullOrWhiteSpace(jobNumber))
            throw new PilotMediaException("Housecall Pro did not confirm the exact estimate options copied to this job.");

        var project = await provider.ProjectAsync(target.ProjectId, ct);
        var source = $"CCD source record | Housecall Pro location: {locationName} | Location ID: {target.CompanyId} | Estimate ID: {target.EstimateId}";
        if (!Owns(project,account,target.ProjectId,source))
            throw new PilotMediaException("The CompanyCam project link or integration ownership needs review.");
        var inactive=Text(job,"deleted_at")!=null || Text(job,"canceled_at")!=null ||
            Text(job,"work_status")?.Contains("cancel",StringComparison.OrdinalIgnoreCase)==true;
        var photos = await provider.ReadMediaAsync(target.ProjectId, "photos", ct);
        await using var gallery=factory==null ? null : await factory.CreateDbContextAsync(ct);
        EstimateMediaLink? link=null;
        if (gallery!=null && operation>0)
        {
            var address=Property(estimate,"address");
            var site=string.Join(", ",new[]{Text(address,"street") ?? Text(address,"street_line_1"),
                Text(address,"city"),Text(address,"state"),Text(address,"zip")}.OfType<string>());
            link=await EstimatorGallery.Link(gallery,operation,target.CompanyId,target.EstimateId,estimateNumber,name,site,target.ProjectId,ct);
            var quote=await gallery.Set<QuoteCase>().SingleAsync(q=>q.Id==link.QuoteId && q.LocalOperationId==operation,ct);
            if (!inactive && !string.IsNullOrWhiteSpace(quote.HousecallProJobId) && quote.HousecallProJobId!=target.JobId)
                throw new PilotMediaException("The estimate links to another job.");
            if (!inactive) quote.HousecallProJobId=target.JobId;
            else if (quote.HousecallProJobId==target.JobId && !HasJobBinding(target.CompanyId,target.EstimateId))
                quote.HousecallProJobId=null;
            await gallery.SaveChangesAsync(ct);
            var existing=await gallery.Set<EstimateMediaItem>().Where(x=>x.LinkId==link.Id && x.Kind=="photo").ToListAsync(ct);
            var restored=await gallery.Database.SqlQuery<string>($"""
                SELECT remote_id AS "Value" FROM cam_recovery_photo WHERE local_id={operation}
                AND project={target.ProjectId} AND remote_id IS NOT NULL
                """).ToArrayAsync(ct);
            photos=photos.Where(x=>!restored.Contains(x.Id)).DistinctBy(x=>x.Id).ToArray();
            foreach (var file in photos)
            {
                var previous=existing.FirstOrDefault(x=>x.SourceId==file.Id);
                if (previous!=null && (previous.RemovedAt!=null || storage.Contains(previous) && previous.State!="Storing")) continue;
                var media=await provider.DownloadAsync(file,ct);
                await EstimatorGallery.Save(gallery,storage,link.Id,file.Id,file.CapturedAt,media,"Gallery",ct);
            }
        }
        if (inactive) return;
        if (Property(job, "canceled_at").ValueKind != JsonValueKind.Null ||
            Property(job, "deleted_at").ValueKind != JsonValueKind.Null ||
            !DateTimeOffset.TryParse(Text(job, "created_at"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var jobCreated))
            throw new PilotMediaException("The converted job must be active and have a verified creation time.");
        if (jobCreated > cutoff) cutoff = jobCreated;

        var binding = BindingPath(target.CompanyId, target.EstimateId);
        Directory.CreateDirectory(Path.GetDirectoryName(binding)!);
        var expectedBinding = JsonSerializer.Serialize(new[] { target.JobId, target.ProjectId });
        var temporary = binding + "." + Guid.NewGuid().ToString("N") + ".tmp";
        if (!File.Exists(binding))
        {
            try
            {
                await File.WriteAllTextAsync(temporary, expectedBinding, ct);
                try { File.Move(temporary, binding); }
                catch (IOException) when (File.Exists(binding)) { }
            }
            finally { File.Delete(temporary); }
        }
        if (await File.ReadAllTextAsync(binding, ct) != expectedBinding)
            throw new PilotMediaException("The converted estimate was previously bound to a different job or project.");

        var title = $"{name} · {locationName} · Job #{jobNumber} · Estimate #{estimateNumber}";
        var existingTitle = Text(project, "name");
        if (existingTitle != title)
        {
            var legacyTitle = locationName == "Nashville"
                ? $"{name} · Murfreesboro · Job #{jobNumber} · Estimate #{estimateNumber}"
                : null;
            if (existingTitle != $"{name} · Estimate #{estimateNumber}" &&
                (legacyTitle is null || existingTitle != legacyTitle))
                throw new PilotMediaException("The CompanyCam project name differs from the expected estimate title.");
            await provider.RenameProjectAsync(target.ProjectId, title, ct);
            if (Text(await provider.ProjectAsync(target.ProjectId, ct), "name") != title)
                throw new PilotMediaException("The CompanyCam project rename could not be verified.");
        }

        foreach (var photo in photos.Where(item => (item.CreatedAt ?? item.CapturedAt) >= cutoff && item.CapturedAt>=jobCreated && sentEstimatePhotos?.Contains(item.Id) != true).DistinctBy(item => item.Id))
        {
            var stored=gallery==null || link==null ? null : await gallery.Set<EstimateMediaItem>()
                .SingleOrDefaultAsync(x=>x.LinkId==link.Id && x.Kind=="photo" && x.SourceId==photo.Id,ct);
            if (stored?.RemovedAt!=null) continue;
            var media = (stored==null ? null : await storage.ReadAsync(stored,ct)) ?? await provider.DownloadAsync(photo,ct);
            var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { target.CompanyId, target.EstimateId, target.JobId, target.ProjectId, photo.Id })));
            var filename = $"ccd-progress-{digest[..32]}.{media.Extension}";
            if (EstimateMediaPilot.FindAttachment(job, filename) is string confirmed)
            {
                if (stored!=null && stored.State!="JobPosted")
                {
                    stored.State="JobPosted"; stored.Filename=filename; stored.AttachmentId=confirmed;
                    await gallery!.SaveChangesAsync(ct);
                }
                continue;
            }

            var claims = Path.Combine(storage.Root, "job-progress-claims");
            Directory.CreateDirectory(claims);
            var claim = Path.Combine(claims, digest);
            try
            {
                using var handle = new FileStream(claim, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(claim))
            {
                throw new PilotMediaException("A progress upload needs Housecall Pro read-back before another attempt.");
            }

            await provider.UploadJobAsync(target.CompanyId, target.JobId, filename, media, ct);
            job = await provider.JobAsync(target.CompanyId, target.JobId, ct);
            if (EstimateMediaPilot.FindAttachment(job, filename) is null)
                throw new PilotMediaException("The job upload is awaiting Housecall Pro read-back.");
            if (stored!=null)
            {
                stored.State="JobPosted"; stored.Filename=filename; stored.AttachmentId=EstimateMediaPilot.FindAttachment(job,filename);
                await gallery!.SaveChangesAsync(ct);
            }
        }
    }
}
