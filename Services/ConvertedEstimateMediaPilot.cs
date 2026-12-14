using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Options;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed class ConvertedEstimateMediaPilot(EstimateMediaProvider provider, EstimateMediaStorage storage)
{
    internal async Task SyncAsync(ConvertedEstimateMediaOptions target, string account, CancellationToken ct)
    {
        if (target.ProgressAfterUtc is not { } cutoff || string.IsNullOrWhiteSpace(target.CompanyId) ||
            string.IsNullOrWhiteSpace(target.EstimateId) || string.IsNullOrWhiteSpace(target.JobId) ||
            string.IsNullOrWhiteSpace(target.ProjectId))
            throw new PilotMediaException("The converted estimate pilot needs exact provider IDs and a progress cutoff.");

        var estimate = await provider.EstimateAsync(target.CompanyId, target.EstimateId, ct);
        var job = await provider.JobAsync(target.CompanyId, target.JobId, ct);
        var copiedOptions = Array(job, "original_estimate_uuids").Select(id =>
            id.ValueKind == JsonValueKind.String ? id.GetString() : null).ToArray();
        var optionIds = Array(estimate, "options").Select(option => Text(option, "id"))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);
        var original = Text(job, "original_estimate_id");
        var customer = Property(estimate, "customer");
        var customerId = Text(customer, "id");
        var name = Text(customer, "display_name") ?? string.Join(" ", new[] { Text(customer, "first_name"),
            Text(customer, "last_name") }.OfType<string>());
        var estimateNumber = Text(estimate, "estimate_number");
        var jobNumber = Text(job, "invoice_number");
        if (original is null || !optionIds.Contains(original) || copiedOptions.Length == 0 ||
            !copiedOptions.Contains(original) || copiedOptions.Any(id => id is null || !optionIds.Contains(id)) ||
            customerId is null || customerId != Text(Property(job, "customer"), "id") ||
            string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(estimateNumber) || string.IsNullOrWhiteSpace(jobNumber))
            throw new PilotMediaException("Housecall Pro did not confirm the exact estimate options copied to this job.");

        var project = await provider.ProjectAsync(target.ProjectId, ct);
        var source = $"CCD source record | Housecall Pro location: Murfreesboro | Location ID: {target.CompanyId} | Estimate ID: {target.EstimateId}";
        if (Text(project, "id") != target.ProjectId || Text(project, "company_id") != account ||
            Text(project, "description")?.Split('\n')[0].TrimEnd('\r') != source ||
            Property(project, "integrations").ValueKind != JsonValueKind.Array || Array(project, "integrations").Length != 0)
            throw new PilotMediaException("The CompanyCam project link or integration ownership needs review.");

        var title = $"{name} · Murfreesboro · Job #{jobNumber} · Estimate #{estimateNumber}";
        var existingTitle = Text(project, "name");
        if (existingTitle != title)
        {
            if (existingTitle != $"{name} · Estimate #{estimateNumber}")
                throw new PilotMediaException("The CompanyCam project name differs from the expected estimate title.");
            await provider.RenameProjectAsync(target.ProjectId, title, ct);
            if (Text(await provider.ProjectAsync(target.ProjectId, ct), "name") != title)
                throw new PilotMediaException("The CompanyCam project rename could not be verified.");
        }

        var photos = await provider.ReadMediaAsync(target.ProjectId, "photos", ct);
        foreach (var photo in photos.Where(item => item.CreatedAt >= cutoff).DistinctBy(item => item.Id))
        {
            var media = await provider.DownloadAsync(photo, ct);
            var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new[] { target.CompanyId, target.EstimateId, target.JobId, target.ProjectId, photo.Id })));
            var filename = $"ccd-progress-{digest[..32]}.{media.Extension}";
            if (EstimateMediaPilot.FindAttachment(job, filename) is not null) continue;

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
        }
    }
}
