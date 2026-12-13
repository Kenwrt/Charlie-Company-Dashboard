using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class CompanyCamFridayEvidenceService(
    HttpClient client,
    IOptions<CompanyCamOptions> options,
    OperationsReportingService reports,
    HousecallProDataService housecallPro,
    IDbContextFactory<ApplicationDbContext> database,
    ILogger<CompanyCamFridayEvidenceService> logger,
    CompanyCamConnectionService? connections = null)
{
    private const int MaxJobs = 15;
    private const int MaxPages = 20;
    private bool HasNashvilleFallback(LocalOperation operation) =>
        operation.Slug.Equals("nashville", StringComparison.OrdinalIgnoreCase) &&
        options.Value.Enabled && !string.IsNullOrWhiteSpace(options.Value.ApplicationKey);

    public async Task<bool> IsConfiguredAsync(int operationId)
    {
        var access = await reports.GetAccessAsync(operationId);
        return access is not null && (connections is null ? HasNashvilleFallback(access.Operation)
            : await connections.IsConfiguredAsync(access.Operation));
    }

    public async Task<CompanyCamFridaySnapshot> ReadAsync(DateOnly friday, string jobNumbers, int? operationId = null)
    {
        var access = await reports.GetAccessAsync(operationId);
        if (access is null)
            throw new ReportingException("You do not have access to CompanyCam evidence for this local operation.");

        var credential = connections is null
            ? HasNashvilleFallback(access.Operation) ? new CompanyCamCredential(null, options.Value.ApplicationKey) : null
            : await connections.ResolveAsync(access.Operation);
        if (credential is null)
            throw new ReportingException("CompanyCam evidence is unavailable until this operation has a connection.");
        if (friday.DayOfWeek != DayOfWeek.Friday || friday.Year is < 2026 or > 9998 || jobNumbers.Length > 1600)
            throw new ReportingException("Enter a valid reporting Friday and Housecall Pro job numbers.");

        var numbers = jobNumbers.Split([',', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (numbers.Length is < 1 or > MaxJobs || numbers.Any(number => number.Length > 100))
            throw new ReportingException($"Enter 1 to {MaxJobs} Housecall Pro job numbers.");

        var zone = TimeZoneInfo.FindSystemTimeZoneById(access.Operation.TimeZone);
        DateTimeOffset UtcMidnight(DateOnly day) =>
            new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);

        var now = DateTimeOffset.UtcNow;
        var weekStart = UtcMidnight(friday.AddDays(-6));
        var weekEnd = UtcMidnight(friday.AddDays(1));
        var evidenceEnd = weekEnd < now ? weekEnd : now;
        if (evidenceEnd <= weekStart)
            throw new ReportingException("This reporting week has not started.");

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var db = await database.CreateDbContextAsync(ct);
        var scopedJobs = db.HousecallProJobs.AsNoTracking().Where(job => job.LocalOperationId == access.Operation.Id);
        var jobs = await scopedJobs.Where(job => job.JobNumber != null && numbers.Contains(job.JobNumber))
            .ToListAsync(ct);
        var addresses = jobs.Select(job => job.Address).OfType<string>()
            .Where(address => !string.IsNullOrWhiteSpace(address)).Distinct().ToArray();
        var nearbyJobs = await scopedJobs.Where(job => job.Address != null && addresses.Contains(job.Address)
                && (job.ScheduledStart == null || job.ScheduledEnd == null ||
                    job.ScheduledStart < weekEnd && job.ScheduledEnd > weekStart))
            .Select(job => new { job.Id, job.Address, job.ScheduledStart, job.ScheduledEnd }).ToListAsync(ct);

        var templates = (access.Operation.Slug == "nashville" ? options.Value.ChecklistTemplateIds : Array.Empty<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim()).ToHashSet(StringComparer.Ordinal);
        var results = new List<CompanyCamJobEvidence>(numbers.Length);
        foreach (var number in numbers)
        {
            var matches = jobs.Where(job => job.JobNumber == number).Take(2).ToArray();
            if (matches.Length != 1)
            {
                results.Add(new(number, null, null, null, $"No unique {access.Operation.EffectiveDisplayName} job matches this number."));
                continue;
            }

            var job = matches[0];
            if (string.IsNullOrWhiteSpace(job.Address) || job.ScheduledStart is not { } start ||
                job.ScheduledEnd is not { } end || end <= start || start >= evidenceEnd || end <= weekStart)
            {
                results.Add(new(number, null, null, null, "The job needs an address and a scheduled window in this reporting week."));
                continue;
            }

            var from = start > weekStart ? start : weekStart;
            var until = end < evidenceEnd ? end : evidenceEnd;
            if (nearbyJobs.Any(other => other.Id != job.Id && other.Address == job.Address &&
                (other.ScheduledStart == null || other.ScheduledEnd == null ||
                    other.ScheduledStart < until && other.ScheduledEnd > from)))
            {
                results.Add(new(number, null, null, null, "Another job at this address could share this evidence window."));
                continue;
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                var projectIds = await housecallPro.GetCompanyCamProjectIdsAsync(access.Operation.Slug, job.ExternalId, ct);
                if (projectIds.Count != 1)
                {
                    results.Add(new(number, null, null, null, projectIds.Count == 0
                        ? "The Housecall Pro job response did not expose a CompanyCam project link."
                        : "The Housecall Pro job has multiple CompanyCam project links."));
                    continue;
                }

                var projectId = projectIds[0];
                if (credential.AccountId is not null)
                    await VerifyProjectAsync(projectId, credential, ct);
                bool InWindow(JsonElement item, string field) =>
                    DateTimeOffset.TryParse(String(item, field), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var time) && time >= from && time < until;
                bool ChecklistComplete(JsonElement item, string templateField) =>
                    !IsTrue(item, "is_populating") && InWindow(item, "completed_at") &&
                    (templates.Count == 0 || templates.Contains(String(item, templateField) ?? ""));

                var photos = await CountAsync(projectId, credential, "photos", item => InWindow(item, "captured_at"),
                    ct, $"start_date={Uri.EscapeDataString(from.ToString("O"))}&end_date={Uri.EscapeDataString(until.ToString("O"))}");
                var checklists = await CountAsync(projectId, credential, "legacy_checklists",
                    item => IsTrue(item, "completed") && ChecklistComplete(item, "template_id"), ct);
                checklists += await CountAsync(projectId, credential, "conditional_checklists",
                    item => ChecklistComplete(item, "instantiated_from_id"), ct);
                results.Add(new(number, projectId, photos, checklists, null));
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidDataException
                or InvalidOperationException or OperationCanceledException)
            {
                // Provider bodies, URLs, credentials and customer fields are deliberately omitted.
                logger.LogWarning("CompanyCam evidence lookup failed for operation {OperationId} ({FailureType}, HTTP {StatusCode}).",
                    access.Operation.Id, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                results.Add(new(number, null, null, null, "Evidence could not be read from Housecall Pro or CompanyCam."));
            }
        }

        // Refuse to return results if the session lost its assignment while waiting on providers.
        if ((await reports.GetAccessAsync(access.Operation.Id))?.Operation.Id != access.Operation.Id)
            throw new ReportingException("Your local-operation reporting access has changed.");

        return new(friday, now, templates.OrderBy(id => id, StringComparer.Ordinal).ToArray(), results.ToArray(), access.Operation.Id);
    }

    private async Task VerifyProjectAsync(string projectId, CompanyCamCredential credential, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"projects/{projectId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Key);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (!document.RootElement.TryGetProperty("data", out var project) || String(project, "id") != projectId ||
            String(project, "company_id") != credential.AccountId)
            throw new InvalidDataException("CompanyCam project does not belong to the mapped account.");
    }

    private async Task<int> CountAsync(string projectId, CompanyCamCredential credential, string resource, Func<JsonElement, bool> counts,
        CancellationToken ct, string? filters = null)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? after = null;
        var count = 0;
        for (var page = 0; page < MaxPages; page++)
        {
            var path = $"projects/{projectId}/{resource}?limit=50" + (filters is null ? "" : $"&{filters}") +
                (after is null ? "" : $"&after={Uri.EscapeDataString(after)}");
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Key);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = document.RootElement;

            if (!root.TryGetProperty("data", out var items) || items.ValueKind != JsonValueKind.Array ||
                !root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array ||
                errors.GetArrayLength() != 0 ||
                !root.TryGetProperty("meta", out var meta) || meta.ValueKind != JsonValueKind.Object ||
                !meta.TryGetProperty("has_next", out var hasNext) || hasNext.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Unexpected CompanyCam response envelope.");

            foreach (var item in items.EnumerateArray())
            {
                if (String(item, "id") is not { Length: > 0 } id ||
                    (item.TryGetProperty("project_id", out _) && String(item, "project_id") != projectId))
                    throw new InvalidDataException("CompanyCam returned an invalid item or a different project.");

                if (seen.Add(id) && counts(item))
                    count++;
            }

            if (!hasNext.GetBoolean())
                return count;
            after = String(meta, "next_cursor");
            if (string.IsNullOrWhiteSpace(after) || !cursors.Add(after))
                throw new InvalidDataException("CompanyCam returned an invalid pagination cursor.");
        }

        throw new InvalidDataException("CompanyCam evidence exceeded the pagination limit.");
    }

    private static string? String(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsTrue(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}

public sealed record CompanyCamFridaySnapshot(DateOnly Friday, DateTimeOffset ReadAt, string[] ChecklistTemplateIds,
    CompanyCamJobEvidence[] Jobs, int? LocalOperationId = null);

public sealed record CompanyCamJobEvidence(string JobNumber, string? ProjectId, int? Photos, int? CompletedChecklists,
    string? UnavailableReason);
