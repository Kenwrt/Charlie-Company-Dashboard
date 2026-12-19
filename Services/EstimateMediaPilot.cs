using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed partial class EstimateMediaPilot(
    IDbContextFactory<ApplicationDbContext> database,
    EstimateMediaProvider provider,
    EstimateMediaStorage storage,
    IOptions<EstimateMediaPilotOptions> options,
    ILogger<EstimateMediaPilot> logger, IConfiguration? configuration=null) : BackgroundService
{
    public const string OperationSlug = "murfreesboro";
    public const string NashvilleSlug = "nashville";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled || options.Value.StartAfterUtc is not { } start ||
            string.IsNullOrWhiteSpace(options.Value.SharedCompanyCamAccountId))
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        do
        {
            try { await RunAsync(start, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning("Estimate media pilot cycle failed ({FailureType}).", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    readonly SemaphoreSlim exclusive=new(1);
    internal async Task RunAsync(DateTimeOffset start, CancellationToken ct)
    {
        await exclusive.WaitAsync(ct);
        try { await ScheduledAsync(start,ct); }
        finally { exclusive.Release(); }
    }

    async Task ScheduledAsync(DateTimeOffset start, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var nashvilleEnabled = options.Value.NashvilleEnabled;
        var additional=configuration?.GetValue<bool>("Mission:Enabled")==true
            ? (configuration.GetSection("Mission:Bindings").Get<MissionBinding[]>() ?? [])
                .Where(x=>x.CameraStart!=null).ToDictionary(x=>x.LocalId)
            : new Dictionary<int,MissionBinding>();
        var enabledIds=additional.Keys.ToArray();
        var operations = await db.LocalOperations.AsNoTracking().Where(row => row.IsActive &&
            (enabledIds.Contains(row.Id) || row.Slug == OperationSlug || (nashvilleEnabled && row.Slug == NashvilleSlug))).ToListAsync(ct);
        if (operations.Count == 0) return;
        var account = await provider.VerifyCompanyCamAccountAsync(ct);
        foreach (var operation in operations)
        {
            var nashville = operation.Slug == NashvilleSlug;
            var company = nashville ? options.Value.NashvilleCompanyId : operation.HousecallProLocationId;
            if (string.IsNullOrWhiteSpace(company)) continue;
            try
            {
                if (nashville && !string.IsNullOrWhiteSpace(operation.HousecallProLocationId) &&
                    !string.Equals(operation.HousecallProLocationId, company, StringComparison.OrdinalIgnoreCase))
                    throw new PilotMediaException("The Nashville pilot location conflicts with the operation mapping.");
                additional.TryGetValue(operation.Id,out var route);
                if (route!=null && route.Account!=company) continue;
                await RunOperationAsync(db,operation,company,account,route?.CameraStart ?? start,ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Estimate media pilot operation {OperationSlug} failed ({FailureType}): {Issue}",
                    operation.Slug, ex.GetType().Name,
                    ex is PilotMediaException ? ex.Message : "The operation will be checked again.");
            }
        }
    }

    private async Task RunOperationAsync(ApplicationDbContext db, LocalOperation operation, string company,
        string account, DateTimeOffset start, CancellationToken ct)
    {
        var nashville = operation.Slug == NashvilleSlug;
        var eligibleAfter=nashville ? options.Value.NashvilleStartAfterUtc ?? start : start;
        await db.Set<EstimateMediaLink>().Where(l=>l.LocalOperationId==operation.Id && l.CompanyId==company &&
            l.State=="Gallery" && l.ProjectId==null && db.HousecallProEstimates.Any(e=>e.LocalOperationId==operation.Id &&
                e.ExternalId==l.EstimateId && e.EstimateDate>=eligibleAfter) && db.Set<QuoteCase>().Any(q=>
                q.Id==l.QuoteId && q.LocalOperationId==operation.Id && q.CompanyCamProjectId==null))
            .ExecuteUpdateAsync(update=>update.SetProperty(x=>x.State,"Pending"),ct);
        var locationName = nashville ? "Nashville" : operation.Slug==OperationSlug ? "Murfreesboro" : operation.EffectiveDisplayName;
        var conversion = options.Value.ConvertedEstimate;
        var handoff = new ConvertedEstimateMediaPilot(provider, storage,database,operation.Id);
        var progressAfter = nashville ? options.Value.NashvilleStartAfterUtc : options.Value.DiscoverConversions
            ? options.Value.ConversionProgressAfterUtc ?? throw new PilotMediaException("Configure the conversion progress cutoff.")
            : (DateTimeOffset?)null;
        IReadOnlyList<HousecallProEstimate>? nashvilleCandidates = null;
        if (nashville)
        {
            var linked = (await db.Set<EstimateMediaLink>().AsNoTracking().Where(row =>
                    row.LocalOperationId == operation.Id && row.CompanyId == company)
                .Select(row => row.EstimateId).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
            nashvilleCandidates = (await provider.ListRecentEstimatesAsync(company, progressAfter!.Value, ct))
                .Where(row => !linked.Contains(row.ExternalId)).OrderBy(row => row.EstimateDate).Take(25).ToArray();
            logger.LogInformation("Nashville estimate media check found {NewEstimates} new candidates and {LinkedEstimates} linked estimates.",
                nashvilleCandidates.Count, linked.Count);
            if (nashvilleCandidates.Count == 0 && linked.Count == 0) return;
        }

        var jobs = progressAfter.HasValue ? await provider.ListConvertedJobsAsync(company, ct) : null;
        if (conversion?.CompanyId == company)
        {
            try
            {
                if (jobs is not null)
                {
                    var source = await provider.EstimateAsync(company, conversion.EstimateId, ct);
                    if (ConvertedEstimateMediaPilot.FindJob(source, jobs) != conversion.JobId)
                        throw new PilotMediaException("The configured conversion did not match the current Housecall Pro job list.");
                    await handoff.SyncAsync(conversion, account, ct, source);
                }
                else
                    await handoff.SyncAsync(conversion, account, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Converted estimate media sync failed ({FailureType}): {Issue}", ex.GetType().Name,
                    ex is PilotMediaException ? ex.Message : "The handoff will be checked again.");
            }
        }
        var convertedEstimateId = conversion?.CompanyId == company ? conversion.EstimateId : null;
        var candidates = nashvilleCandidates ?? await db.HousecallProEstimates.AsNoTracking().Where(row =>
                row.LocalOperationId == operation.Id && row.EstimateDate >= start && row.EstimateNumber != null &&
                row.ExternalId != convertedEstimateId &&
                !db.Set<EstimateMediaLink>().Any(link => link.LocalOperationId == operation.Id && link.EstimateId == row.ExternalId))
            .OrderBy(row => row.EstimateDate).Take(25).ToListAsync(ct);
        foreach (var candidate in candidates)
            await RegisterAsync(operation, company, candidate, ct);

        var ids = await db.Set<EstimateMediaLink>().AsNoTracking()
            .Where(row => row.LocalOperationId == operation.Id && row.CompanyId == company &&
                row.EstimateId != convertedEstimateId && row.State!="Gallery")
            .OrderBy(row => row.Id).Select(row => row.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { await SyncAsync(id, account, jobs, progressAfter, handoff, locationName, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Estimate media pilot link {LinkId} could not sync ({FailureType}).", id, ex.GetType().Name);
                await db.Set<EstimateMediaLink>().Where(row => row.Id == id)
                    .ExecuteUpdateAsync(update => update.SetProperty(row => row.Issue,
                        ex is PilotMediaException ? ex.Message : "Provider response unavailable. CCD will check again."), ct);
            }
        }
    }

    private async Task RegisterAsync(LocalOperation operation, string company, HousecallProEstimate candidate, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        if (await db.Set<EstimateMediaLink>().AnyAsync(row => row.LocalOperationId == operation.Id &&
            row.EstimateId == candidate.ExternalId, ct))
            return;
        var quotes = await db.Set<QuoteCase>().Where(row => row.LocalOperationId == operation.Id &&
            row.HousecallProQuoteId == candidate.ExternalId).OrderBy(row => row.Id).Take(2).ToListAsync(ct);
        if (quotes.Count > 1 || quotes.Any(q=>!string.IsNullOrWhiteSpace(q.CompanyCamProjectId)))
        {
            logger.LogWarning("Estimate media pilot found duplicate CCD workspaces in operation {OperationId}.", operation.Id);
            return;
        }
        var quote = quotes.SingleOrDefault();
        if (quote is null)
        {
            quote = new QuoteCase
            {
                LocalOperationId = operation.Id, HousecallProQuoteId = candidate.ExternalId,
                HousecallProEstimateNumber = candidate.EstimateNumber, CustomerName = candidate.CustomerName,
                CustomerAddress = candidate.CustomerAddress, WorkDescription = "Estimate workspace created from Housecall Pro."
            };
            quote.Versions.Add(new QuoteVersion { OptionsJson = new EstimateOptions().Write() });
            db.Add(quote);
            await db.SaveChangesAsync(ct);
        }

        db.Add(new EstimateMediaLink { LocalOperationId = operation.Id, CompanyId = company,
            QuoteId = quote.Id, EstimateId = candidate.ExternalId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task SyncAsync(int id, string account, IReadOnlyList<JsonElement>? jobs, DateTimeOffset? progressAfter,
        ConvertedEstimateMediaPilot handoff, string locationName, CancellationToken ct)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var link = await db.Set<EstimateMediaLink>().AsNoTracking().SingleAsync(row => row.Id == id, ct);
        var quote = await db.Set<QuoteCase>().AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == link.QuoteId && row.LocalOperationId == link.LocalOperationId && row.HousecallProQuoteId == link.EstimateId, ct);
        if (quote is null) return;

        var estimate = await provider.EstimateAsync(link.CompanyId, link.EstimateId, ct);
        var convertedJobId = jobs is null ? null : ConvertedEstimateMediaPilot.FindJob(estimate, jobs);
        if (jobs is not null && convertedJobId is null && handoff.HasJobBinding(link.CompanyId, link.EstimateId))
            throw new PilotMediaException("A previously linked job is missing from the Housecall Pro job list.");
        if (link.ProjectId is null)
        {
            if (link.State == "Creating")
                throw new PilotMediaException("Project creation needs review before another attempt can be made.");
            var customer = Text(Property(estimate, "customer"), "display_name") ??
                string.Join(" ", new[] { Text(Property(estimate, "customer"), "first_name"),
                    Text(Property(estimate, "customer"), "last_name") }.Where(value => value is not null));
            var number = Text(estimate, "estimate_number");
            var address = Property(estimate, "address");
            if (string.IsNullOrWhiteSpace(customer) || string.IsNullOrWhiteSpace(number) ||
                string.IsNullOrWhiteSpace(Text(address, "street") ?? Text(address, "street_line_1")) ||
                string.IsNullOrWhiteSpace(Text(address, "city")) || string.IsNullOrWhiteSpace(Text(address, "state")))
                throw new PilotMediaException("Housecall Pro must supply a customer, estimate number, and complete service address.");

            if (await db.Set<EstimateMediaLink>().Where(row => row.Id == id && row.State == "Pending")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.State, "Creating"), ct) != 1) return;

            link.ProjectId = await provider.CreateProjectAsync(estimate, $"{customer} · Estimate #{number}", ct);
            await db.Set<EstimateMediaLink>().Where(row => row.Id == id).ExecuteUpdateAsync(update =>
                update.SetProperty(row => row.ProjectId, link.ProjectId).SetProperty(row => row.State, "Unlabeled"), ct);
        }

        if (link.State != "Ready")
        {
            await provider.SaveSourceAsync(link, locationName, ct);
            await db.Set<EstimateMediaLink>().Where(row => row.Id == id)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.State, "Ready").SetProperty(row => row.Issue, (string?)null), ct);
            await db.Set<QuoteCase>().Where(row => row.Id == quote.Id && row.LocalOperationId == link.LocalOperationId)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.CompanyCamProjectId, link.ProjectId), ct);
        }

        var restored=await db.Database.SqlQuery<string>($"""
            SELECT remote_id AS "Value" FROM cam_recovery_photo WHERE local_id={link.LocalOperationId}
            AND project={link.ProjectId} AND remote_id IS NOT NULL
            """).ToArrayAsync(ct);
        if (convertedJobId is not null)
        {
            var sent = await db.Set<EstimateMediaItem>().AsNoTracking().Where(row => row.LinkId == id &&
                row.Kind == "photo" && (row.State == "Sending" || row.State == "Posted"))
                .Select(row => row.SourceId).ToListAsync(ct);
            await handoff.SyncAsync(new ConvertedEstimateMediaOptions
            {
                CompanyId = link.CompanyId, EstimateId = link.EstimateId, JobId = convertedJobId,
                ProjectId = link.ProjectId!, ProgressAfterUtc = progressAfter
            }, account, ct, estimate, sent.Concat(restored).ToHashSet(StringComparer.Ordinal), locationName);
            await db.Set<EstimateMediaLink>().Where(row => row.Id == id && row.Issue != null)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.Issue, (string?)null), ct);
            return;
        }

        var sources = (await provider.ReadMediaAsync(link.ProjectId, "photos", ct))
            .Concat(await provider.ReadMediaAsync(link.ProjectId, "videos", ct))
            .Where(row=>row.Kind!="photo" || !restored.Contains(row.Id)).DistinctBy(row => (row.Kind, row.Id)).ToArray();
        var existing = await db.Set<EstimateMediaItem>().AsNoTracking().Where(row => row.LinkId == id).ToListAsync(ct);
        var known = existing.Select(row => (row.Kind, row.SourceId)).ToHashSet();
        foreach (var source in sources.Where(row => !known.Contains((row.Kind, row.Id))))
            db.Add(new EstimateMediaItem { LinkId = id, Kind = source.Kind, SourceId = source.Id, CapturedAt = source.CapturedAt });
        await db.SaveChangesAsync(ct);

        var rows = await db.Set<EstimateMediaItem>().AsNoTracking().Where(row => row.LinkId == id && !row.SourceId.StartsWith("mission-") && row.RemovedAt == null).ToListAsync(ct);
        var lookup = sources.ToDictionary(row => (row.Kind, row.Id));
        string? issue = null;
        foreach (var row in rows)
        {
            try
            {
                if (row.State == "Posted" && storage.Contains(row)) continue;
                var media = await storage.ReadAsync(row, ct);
                if (media is null && lookup.TryGetValue((row.Kind, row.SourceId), out var source))
                {
                    media = await provider.DownloadAsync(source, ct);
                    await storage.SaveAsync(row, media, ct);
                }
                if (row.State != "Posted")
                    await DeliverAsync(db, link, estimate, row, media, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is (IOException or UnauthorizedAccessException or PilotMediaException or HttpRequestException))
            {
                logger.LogWarning("Estimate media item {ItemId} could not sync ({FailureType}).", row.Id, ex.GetType().Name);
                issue ??= ex is PilotMediaException ? ex.Message :
                    "A media item could not be copied or delivered. CCD will check again.";
            }
        }
        await db.Set<EstimateMediaLink>().Where(row => row.Id == id && row.Issue != issue)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.Issue, issue), ct);
    }

    private async Task DeliverAsync(ApplicationDbContext db, EstimateMediaLink link, JsonElement estimate,
        EstimateMediaItem row, MediaBytes? media, CancellationToken ct)
    {
        var selected = PickOption(estimate, row.TargetOptionId);
        if (selected is null) return;
        var optionId = Text(selected.Value, "id")!;
        var entry = db.Set<EstimateMediaItem>().Where(item => item.Id == row.Id);
        if (row.State == "Sending")
        {
            await ReconcileAsync(db, link, row.Id, row.TargetOptionId!, row.Filename!, ct);
            return;
        }
        if (media is null || row.State != "Pending") return;
        var fileName = Filename(link, optionId, row.Kind, row.SourceId, media.Extension);
        var current = await provider.EstimateAsync(link.CompanyId, link.EstimateId, ct);
        var currentOption = PickOption(current, row.TargetOptionId);
        if (currentOption is null || Text(currentOption.Value, "id") != optionId) return;
        var prior = FindAttachment(currentOption.Value, fileName);
        if (prior is not null)
        {
            await entry.Where(item => item.State == "Pending" && item.RemovedAt == null && item.TargetOptionId == row.TargetOptionId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, "Posted")
                    .SetProperty(item => item.TargetOptionId, optionId).SetProperty(item => item.Filename, fileName)
                    .SetProperty(item => item.AttachmentId, prior), ct);
            return;
        }

        // Commit the target and deterministic filename before the external request.
        // After an ambiguous failure, read back this target without issuing a second POST.
        if (await entry.Where(item => item.State == "Pending" && item.RemovedAt == null && item.TargetOptionId == row.TargetOptionId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.State, "Sending")
                .SetProperty(item => item.TargetOptionId, optionId).SetProperty(item => item.Filename, fileName), ct) != 1) return;
        await provider.UploadAsync(link, optionId, fileName, media, ct);
        await ReconcileAsync(db, link, row.Id, optionId, fileName, ct);
    }

    private async Task ReconcileAsync(ApplicationDbContext db, EstimateMediaLink link, int itemId, string option,
        string filename, CancellationToken ct)
    {
        var readBack = await provider.EstimateAsync(link.CompanyId, link.EstimateId, ct);
        var target = PickOption(readBack, option);
        var attachment = target.HasValue ? FindAttachment(target.Value, filename) : null;
        if (attachment is not null)
            await db.Set<EstimateMediaItem>().Where(row => row.Id == itemId && row.State == "Sending")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.State, "Posted")
                    .SetProperty(row => row.AttachmentId, attachment), ct);
    }

    internal static JsonElement? PickOption(JsonElement estimate, string? selected)
    {
        var options = Array(estimate, "options");
        var matching = selected is null ? options : options.Where(row => Text(row, "id") == selected).ToArray();
        return matching.Length == 1 && !string.IsNullOrWhiteSpace(Text(matching[0], "id")) &&
            Property(matching[0], "attachments").ValueKind == JsonValueKind.Array ? matching[0] : null;
    }

    internal static string? FindAttachment(JsonElement option, string filename)
    {
        var matches = Array(option, "attachments").Where(row => Text(row, "file_name") == filename).ToArray();
        if (matches.Length > 1) throw new PilotMediaException("Multiple copies of a pilot attachment need review.");
        return matches.Length == 1 ? Text(matches[0], "id") : null;
    }
}
