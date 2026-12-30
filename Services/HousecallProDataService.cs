using System.Net.Http.Headers;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed record HcpSupplierJob(string ExternalId, string JobNumber, string CustomerName, string Address, string Description, DateTimeOffset LastSyncedAt, string CustomerId = "");

public sealed record HcpImportedCommunication(string Type, string Notes, string EnteredBy, DateTimeOffset? EnteredAt);
public sealed record HcpJobPayment(
    string InvoiceNumber,
    string Type,
    string Status,
    string Method,
    decimal Amount,
    string? Note,
    string? Category,
    DateTimeOffset? PaidAt);
public sealed record HcpJobPaymentHistory(IReadOnlyList<HcpJobPayment> Transactions);
public sealed record HcpRecordDetail(
    string Kind,
    string ExternalId,
    IReadOnlyList<KeyValuePair<string, string>> Fields,
    IReadOnlyList<HcpImportedCommunication> Communications,
    string Json);
public sealed record HcpEstimateStartRecord(
    string ExternalId,
    string EstimateNumber,
    string CustomerName,
    string? CustomerEmail,
    string? CustomerPhone,
    string CustomerAddress,
    DateTimeOffset? EstimateDate);

public sealed record HcpCloseRateSummary(int Estimates, int ClosedJobs, int RevenueJobs, decimal Revenue, DateTimeOffset RetrievedAt);

public sealed class HousecallProDataService(
    HttpClient httpClient,
    IHttpClientFactory clients,
    HousecallProConnectionResolver connections,
    IServiceScopeFactory scopeFactory,
    IOptions<HousecallProOptions> options,
    IMemoryCache cache,
    HousecallProCloseRateCache closeRateCache,
    ILogger<HousecallProDataService> logger)
{
    private readonly HousecallProOptions settings = options.Value;

    public async Task<List<HcpSupplierJob>> GetSupplierJobsAsync(string operationSlug, CancellationToken ct)
    {
        var key = await connections.ResolveAsync(operationSlug, ct);
        if (key is null) throw new ArgumentException("Housecall Pro job lookup is unavailable for this location; no empty search was assumed.");
        return (await cache.GetOrCreateAsync("supplier-job-lookup:" + operationSlug, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var result = new List<HcpSupplierJob>();
            var seen = new HashSet<string>();
            int? expectedPages = null;
            for (var page = 1; page <= 100; page++)
            {
                using var doc = await GetDocumentAsync($"{settings.JobsEndpoint}?page={page}&page_size=100", key, ct);
                var root = doc.RootElement;
                if (!root.TryGetProperty("total_pages", out var pages) || !pages.TryGetInt32(out var total)
                    || total < 0 || total > 100 || expectedPages is not null && expectedPages != total
                    || !root.TryGetProperty("jobs", out var jobs) || jobs.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("Housecall Pro job lookup was incomplete. Retry after refreshing; no empty search was assumed.");
                expectedPages = total;
                foreach (var job in jobs.EnumerateArray())
                {
                    var id = Text(job, "id");
                    if (id is null || !seen.Add(id)) throw new ArgumentException("Housecall Pro returned inconsistent job pages. Retry lookup.");
                    var number = Text(job, "invoice_number") ?? Text(job, "job_number");
                    if (string.IsNullOrWhiteSpace(number)) continue;
                    var description = Text(job, "description") ?? Text(job, "name") ?? Text(job, "summary") ?? "Description unavailable";
                    var customerId = job.TryGetProperty("customer", out var customer) && customer.ValueKind == JsonValueKind.Object ? Text(customer, "id") : null;
                    result.Add(new(id, number, CustomerName(job) ?? "", Address(job) ?? CustomerAddress(job) ?? "", description, DateTimeOffset.UtcNow, customerId ?? ""));
                }
                if (page >= total) return result;
            }
            throw new ArgumentException("Housecall Pro job lookup exceeded its page limit.");
        }))!;
    }

    public async Task<HcpCloseRateSummary?> GetCloseRateSummaryAsync(
        LocalOperation operation, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (settings.GetApiKey(operation.Slug) is null) return null;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(operation.TimeZone);
        var year = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).Year;
        var snapshot = await closeRateCache.ReadAsync(operation.Slug, cancellationToken);
        if (snapshot is null) return null;
        bool InYear(HcpCloseRateEntry item) => item.CreatedAt is { } date && date <= snapshot.UpdatedThrough &&
            TimeZoneInfo.ConvertTime(date, zone).Year == year;
        var jobs = snapshot.Jobs.Values.Where(InYear).ToList();
        bool HasRevenue(HcpCloseRateEntry item) => item.Status?.ToLowerInvariant() is
            "complete rated" or "complete unrated" or "completed" or "complete" or "in progress";
        var revenueJobs = jobs.Where(HasRevenue).ToList();
        return new HcpCloseRateSummary(snapshot.Estimates.Values.Count(InYear),
            jobs.Count(item => HasRevenue(item) || string.Equals(item.Status, "scheduled", StringComparison.OrdinalIgnoreCase)),
            revenueJobs.Count, revenueJobs.Sum(item => item.Amount), snapshot.UpdatedThrough);
    }

    private async Task<HcpConnection?> ResolveRecordReadAsync(string slug,CancellationToken cancellationToken)
    {
        var key=settings.GetApiKey(slug);
        if (key==null) return null;
        await using var scope=scopeFactory.CreateAsyncScope();
        var db=scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var operation=await db.LocalOperations.AsNoTracking().SingleOrDefaultAsync(x=>x.IsActive && x.Slug==slug,cancellationToken);
        if (operation==null) return null;
        var binding=scope.ServiceProvider.GetService<MissionBridge>()?.Binding(operation.Id);
        return await ResolveRecordReadAsync(operation,key,db,binding,cancellationToken);
    }

    private async Task<HcpConnection> ResolveRecordReadAsync(LocalOperation operation,string apiKey,
        ApplicationDbContext dbContext,MissionBinding? binding,CancellationToken cancellationToken)
    {
        HcpConnection connection;
        if (settings.Ccvg.UsesOperation(operation.Slug))
        {
            connection=await connections.ResolveAsync(operation.Slug,cancellationToken)
                ?? throw new InvalidOperationException("CCVG connection is disabled or missing its credential.");
            if (binding!=null && connection.CompanyId!=binding.Account)
                throw new InvalidDataException("Operation and Trench mappings disagree.");
        }
        else if (binding!=null && settings.Ccvg.Enabled && !string.IsNullOrWhiteSpace(settings.Ccvg.ApiKey))
        {
            // The Trench feed and dashboard cache must read the same company. For legacy
            // operations without a location ID require a previously linked estimate.
            var current=await dbContext.LocalOperations.AsNoTracking().SingleAsync(x=>
                x.Id==operation.Id && x.Slug==operation.Slug && x.IsActive,cancellationToken);
            var mapped=current.HousecallProLocationId;
            if (string.IsNullOrWhiteSpace(mapped))
            {
                var known=await dbContext.Database.SqlQuery<bool>($"""
                    SELECT EXISTS (SELECT 1 FROM mission_dispatch m
                      JOIN "HousecallProEstimates" e ON e."LocalOperationId"=m.local_id AND e."ExternalId"=m.external_id
                      WHERE m.local_id={binding.LocalId} AND m.operation={binding.Operation}
                        AND m.account={binding.Account} AND m.kind=0) AS "Value"
                    """).SingleAsync(cancellationToken);
                if (!known) throw new InvalidOperationException("Confirm the operation mapping before synchronizing.");
            }
            else if (mapped!=binding.Account) throw new InvalidDataException("Operation and Trench mappings disagree.");
            connection=new HcpConnection(settings.Ccvg.ApiKey,binding.Account);
        }
        else connection=new HcpConnection(apiKey,null);
        return connection;
    }

    public async Task RefreshCloseRateAsync(LocalOperation operation, CancellationToken cancellationToken)
    {
        var apiKey = await ResolveRecordReadAsync(operation.Slug, cancellationToken);
        if (apiKey is null) return;
        var gate = closeRateCache.Gate(operation.Slug);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var previous = await closeRateCache.ReadAsync(operation.Slug, cancellationToken);
            var through = DateTimeOffset.UtcNow;
            // Overlap the checkpoint to catch records changed while the prior pages were being read.
            var since = previous?.UpdatedThrough.AddMinutes(-10);
            var estimates = await GetCloseRateChangesAsync(settings.EstimatesEndpoint, "estimates", apiKey, since, cancellationToken);
            var jobs = await GetCloseRateChangesAsync(settings.JobsEndpoint, "jobs", apiKey, since, cancellationToken);
            var estimateEntries = previous is null ? new Dictionary<string, HcpCloseRateEntry>() : new Dictionary<string, HcpCloseRateEntry>(previous.Estimates);
            var jobEntries = previous is null ? new Dictionary<string, HcpCloseRateEntry>() : new Dictionary<string, HcpCloseRateEntry>(previous.Jobs);
            void Merge(IEnumerable<JsonElement> changes, Dictionary<string, HcpCloseRateEntry> target, bool isJob)
            {
                foreach (var item in changes)
                {
                    var id = Text(item, "id") ?? throw new InvalidDataException("Housecall Pro record is missing its identifier.");
                    var hash = HousecallProCloseRateCache.Hash(id);
                    target[hash] = new HcpCloseRateEntry(hash,
                        Date(item, "created_at") ?? (isJob ? null : FirstOptionDate(item, "created_at")),
                        isJob ? Text(item, "work_status") : null, isJob ? Money(item, "total_amount") : 0);
                }
            }
            Merge(estimates, estimateEntries, false);
            Merge(jobs, jobEntries, true);
            await closeRateCache.SaveAsync(operation.Slug, new HcpCloseRateState(through, estimateEntries, jobEntries), cancellationToken);
        }
        finally { gate.Release(); }
    }

    private async Task<List<JsonElement>> GetCloseRateChangesAsync(string endpoint, string collection,
        HcpConnection apiKey, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        var result = new List<JsonElement>();
        var page = 1;
        DateTimeOffset? preceding = null;
        while (true)
        {
            var query = $"{endpoint}{(endpoint.Contains('?') ? '&' : '?')}sort_by=updated_at&sort_direction=desc&page={page}&page_size=100";
            using var document = await GetDocumentAsync(query, apiKey, cancellationToken);
            if (!document.RootElement.TryGetProperty(collection, out var items) || items.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Housecall Pro response is missing its record collection.");
            var reachedCheckpoint = false;
            foreach (var item in items.EnumerateArray())
            {
                var updated = Date(item, "updated_at") ?? throw new InvalidDataException("Housecall Pro record is missing its update timestamp.");
                if (preceding is { } prior && updated > prior)
                    throw new InvalidDataException("Housecall Pro did not return records ordered by update time; saved totals were retained.");
                preceding = updated;
                if (since is { } checkpoint && updated < checkpoint) reachedCheckpoint = true;
                else result.Add(item.Clone());
            }
            if (reachedCheckpoint) return result;
            if (!document.RootElement.TryGetProperty("total_pages", out var pages) || !pages.TryGetInt32(out var totalPages))
                throw new InvalidDataException("Housecall Pro response is missing its pagination metadata.");
            if (page >= totalPages) return result;
            page++;
        }
    }

    public async Task SyncAllConfiguredOperationsAsync(CancellationToken cancellationToken = default)
    {
        await using var readScope = scopeFactory.CreateAsyncScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var operations = await readDb.LocalOperations.AsNoTracking().Where(x => x.IsActive).ToListAsync(cancellationToken);
        foreach (var operation in operations)
        {
            var apiKey = settings.GetApiKey(operation.Slug);
            if (apiKey is null) continue;
            try { await SyncOperationAsync(operation, apiKey, cancellationToken); }
            catch (Exception ex) { logger.LogError(ex, "Housecall Pro record sync failed for {OperationSlug}.", operation.Slug); }
        }
    }

    public async Task SyncOperationAsync(LocalOperation operation, string apiKey, CancellationToken cancellationToken = default)
    {
        await using var dataScope = scopeFactory.CreateAsyncScope();
        var dbContext = dataScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var bridge=dataScope.ServiceProvider.GetService<MissionBridge>();
        var binding=bridge?.Binding(operation.Id);
        var connection=await ResolveRecordReadAsync(operation,apiKey,dbContext,binding,cancellationToken);
        // The Jobs page is the operational system of record, so its synchronized cache must
        // include older unscheduled work as well as the most recent scheduled jobs.
        var jobs = await GetPagesAsync(
            settings.JobsEndpoint,
            "jobs",
            connection,
            cancellationToken,
            maxPages: int.MaxValue);
        var estimates = await GetPagesAsync(
            settings.EstimatesEndpoint,
            "estimates",
            connection,
            cancellationToken,
            maxPages: int.MaxValue);
        var syncedAt = DateTimeOffset.UtcNow;
        var existingJobs = await dbContext.HousecallProJobs
            .Where(x => x.LocalOperationId == operation.Id)
            .ToDictionaryAsync(x => x.ExternalId, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var existingEstimates = await dbContext.HousecallProEstimates
            .Where(x => x.LocalOperationId == operation.Id)
            .ToDictionaryAsync(x => x.ExternalId, StringComparer.OrdinalIgnoreCase, cancellationToken);

        foreach (var item in jobs)
        {
            var externalId = Text(item, "id");
            if (externalId is null) continue;
            if (!existingJobs.TryGetValue(externalId, out var record))
            {
                record = new HousecallProJob { LocalOperationId = operation.Id, ExternalId = externalId };
                dbContext.HousecallProJobs.Add(record);
                existingJobs[externalId] = record;
            }
            record.JobNumber = Text(item, "invoice_number") ?? Text(item, "job_number");
            record.HousecallProCustomerId = CustomerValue(item, "id") ?? Text(item, "customer_id") ?? record.HousecallProCustomerId;
            record.OriginalEstimateExternalId = Text(item, "original_estimate_id") ?? record.OriginalEstimateExternalId;
            if (item.TryGetProperty("original_estimate_uuids", out var origins) && origins.ValueKind == JsonValueKind.Array)
                record.ProviderOriginIds = origins.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()).OfType<string>().Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToArray();
            record.CustomerName = CustomerName(item);
            record.CreatedByName = CreatorName(item) ?? record.CreatedByName;
            record.CustomerEmail = CustomerValue(item, "email");
            record.CustomerPhone = FirstNonEmpty(
                CustomerValue(item, "mobile_number"),
                CustomerValue(item, "phone_number"),
                CustomerValue(item, "home_number"),
                CustomerValue(item, "work_number"));
            record.WorkStatus = Text(item, "work_status");
            record.Address = CustomerAddress(item);
            record.ScheduledStart = NestedDate(item, "schedule", "scheduled_start");
            record.ScheduledEnd = NestedDate(item, "schedule", "scheduled_end");
            record.JobPrice = Money(item, "total_amount");
            record.TotalAmount = Money(item, "total_amount");
            record.OutstandingBalance = Money(item, "outstanding_balance");
            record.SourceUpdatedAt = Date(item, "updated_at");
            record.LastSyncedAt = syncedAt;
        }

        foreach (var item in estimates)
        {
            var externalId = Text(item, "id");
            if (externalId is null) continue;
            if (!existingEstimates.TryGetValue(externalId, out var record))
            {
                record = new HousecallProEstimate { LocalOperationId = operation.Id, ExternalId = externalId };
                dbContext.HousecallProEstimates.Add(record);
                existingEstimates[externalId] = record;
            }
            record.EstimateNumber = Text(item, "estimate_number") ?? Text(item, "number");
            if (item.TryGetProperty("options", out var estimateOptions) && estimateOptions.ValueKind == JsonValueKind.Array)
                record.ProviderOptionIds = estimateOptions.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
                    .Select(x => Text(x, "id")).OfType<string>().Distinct().ToArray();
            record.HousecallProCustomerId = CustomerValue(item, "id") ?? Text(item, "customer_id") ?? record.HousecallProCustomerId;
            record.CustomerName = CustomerName(item);
            record.CreatedByName = CreatorName(item) ?? record.CreatedByName;
            record.CustomerEmail = CustomerValue(item, "email");
            record.CustomerPhone = FirstNonEmpty(
                CustomerValue(item, "mobile_number"),
                CustomerValue(item, "phone_number"),
                CustomerValue(item, "home_number"),
                CustomerValue(item, "work_number"));
            record.CustomerAddress = CustomerAddress(item);
            record.Status = Text(item, "status") ?? FirstOptionText(item, "status");
            record.ApprovalStatus = FirstOptionText(item, "approval_status");
            record.EstimateDate = Date(item, "created_at") ?? FirstOptionDate(item, "created_at");
            record.ExpiresAt = FirstDate(
                Date(item, "expiration_date"),
                Date(item, "expires_at"),
                FirstOptionDate(item, "expiration_date"),
                FirstOptionDate(item, "expires_at"));
            record.TotalAmount = EstimateTotal(item);
            record.SourceUpdatedAt = Date(item, "updated_at");
            record.LastSyncedAt = syncedAt;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
        // Run after the Dashboard commit. A disabled or unavailable companion never blocks native synchronization.
        try
        {
            if (bridge!=null && binding!=null)
            {
                if (connection.CompanyId!=null && connection.CompanyId!=binding.Account) throw new InvalidDataException();
                var rows=estimates.Where(x=>Text(x,"company_id")==binding.Account).Select(x=>Dispatch(x,false,binding))
                    .Concat(jobs.Where(x=>Text(x,"company_id")==binding.Account).Select(x=>Dispatch(x,true,binding)));
                await bridge.StoreAsync(binding,rows,cancellationToken);
            }
        }
        catch (Exception failure) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Mission schedule deferred for operation {OperationId} ({Failure})",operation.Id,failure.GetType().Name);
        }
        logger.LogInformation("Housecall Pro sync stored {JobCount} jobs and {EstimateCount} estimates for {Operation}.", jobs.Count, estimates.Count, operation.EffectiveDisplayName);
    }

    public async Task<HcpRecordDetail?> GetDetailAsync(string operationSlug, string kind, string externalId, CancellationToken cancellationToken = default)
    {
        var key = $"hcp-detail:{operationSlug}:{kind}:{externalId}";
        return await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var apiKey = await ResolveRecordReadAsync(operationSlug, cancellationToken);
            if (apiKey is null) return null;
            var baseEndpoint = kind.Equals("job", StringComparison.OrdinalIgnoreCase) ? settings.JobsEndpoint : settings.EstimatesEndpoint;
            using var document = await GetDocumentAsync($"{baseEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(externalId)}", apiKey, cancellationToken);
            var root = document.RootElement.Clone();
            var fields = new List<KeyValuePair<string, string>>
            {
                new("ID", externalId),
                new("Customer", CustomerName(root) ?? "Not provided"),
                new("Status", Text(root, "work_status") ?? Text(root, "status") ?? FirstOptionText(root, "status") ?? "Not provided"),
                new("Amount", Money(root, "total_amount").ToString("C2")),
                new("Updated", Date(root, "updated_at")?.ToLocalTime().ToString("g") ?? "Not provided")
            };
            var communications = ExtractCommunications(root);
            var json = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true });
            return new HcpRecordDetail(kind, externalId, fields, communications, json);
        });
    }

    public async Task<HcpEstimateStartRecord?> FindEstimateByNumberAsync(
        string operationSlug,
        string estimateNumber,
        CancellationToken cancellationToken = default)
    {
        estimateNumber = estimateNumber.Trim();
        if (string.IsNullOrWhiteSpace(estimateNumber)) return null;
        var parentEstimateNumber = ParentEstimateNumber(estimateNumber);

        var apiKey = await connections.ResolveAsync(operationSlug, cancellationToken);
        if (apiKey is null) return null;

        string? externalId;
        await using (var dataScope = scopeFactory.CreateAsyncScope())
        {
            var db = dataScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            externalId = await db.HousecallProEstimates
                .AsNoTracking()
                .Where(x =>
                    x.LocalOperation.Slug == operationSlug &&
                    (x.EstimateNumber == estimateNumber || x.EstimateNumber == parentEstimateNumber))
                .Select(x => x.ExternalId)
                .FirstOrDefaultAsync(cancellationToken);
        }

        JsonElement estimate;
        if (externalId is not null)
        {
            using var detail = await GetDocumentAsync(
                $"{settings.EstimatesEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(externalId)}",
                apiKey,
                cancellationToken);
            estimate = detail.RootElement.Clone();
        }
        else
        {
            var estimates = await GetPagesAsync(
                settings.EstimatesEndpoint,
                "estimates",
                apiKey,
                cancellationToken,
                maxPages: int.MaxValue);
            estimate = estimates.FirstOrDefault(item =>
            {
                var number = Text(item, "estimate_number") ?? Text(item, "number");
                return string.Equals(number, estimateNumber, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(number, parentEstimateNumber, StringComparison.OrdinalIgnoreCase);
            });
            if (estimate.ValueKind == JsonValueKind.Undefined) return null;
            externalId = Text(estimate, "id");
            if (externalId is null) return null;
        }

        var customerName = CustomerName(estimate);
        var customerAddress = CustomerAddress(estimate);
        if (string.IsNullOrWhiteSpace(customerName) || string.IsNullOrWhiteSpace(customerAddress))
        {
            return null;
        }

        return new HcpEstimateStartRecord(
            externalId,
            Text(estimate, "estimate_number") ?? Text(estimate, "number") ?? estimateNumber,
            customerName,
            CustomerValue(estimate, "email"),
            FirstNonEmpty(
                CustomerValue(estimate, "mobile_number"),
                CustomerValue(estimate, "phone_number"),
                CustomerValue(estimate, "home_number"),
                CustomerValue(estimate, "work_number")),
            customerAddress,
            Date(estimate, "created_at") ?? FirstOptionDate(estimate, "created_at"));
    }

    public async Task<IReadOnlyList<HcpEstimateStartRecord>> SearchEstimateStartsAsync(
        string operationSlug,
        string search,
        CancellationToken cancellationToken = default)
    {
        search = search.Trim();
        if (string.IsNullOrWhiteSpace(search)) return [];

        var parentEstimateNumber = ParentEstimateNumber(search);
        var term = $"%{search}%";
        await using var dataScope = scopeFactory.CreateAsyncScope();
        var db = dataScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        return await db.HousecallProEstimates.AsNoTracking()
            .Where(x => x.LocalOperation.Slug == operationSlug)
            .Where(x =>
                x.EstimateNumber == search ||
                x.EstimateNumber == parentEstimateNumber ||
                EF.Functions.ILike(x.CustomerName ?? "", term) ||
                EF.Functions.ILike(x.CustomerAddress ?? "", term) ||
                EF.Functions.ILike(x.CustomerEmail ?? "", term) ||
                EF.Functions.ILike(x.CustomerPhone ?? "", term))
            .OrderByDescending(x => x.EstimateNumber == search || x.EstimateNumber == parentEstimateNumber)
            .ThenByDescending(x => x.EstimateDate)
            .Take(25)
            .Select(x => new HcpEstimateStartRecord(
                x.ExternalId,
                x.EstimateNumber ?? x.ExternalId,
                x.CustomerName ?? "Not provided",
                x.CustomerEmail,
                x.CustomerPhone,
                x.CustomerAddress ?? "Not provided",
                x.EstimateDate))
            .ToListAsync(cancellationToken);
    }

    private static string ParentEstimateNumber(string value)
    {
        var separator = value.LastIndexOf('-');
        return separator > 0 && int.TryParse(value[(separator + 1)..], out _)
            ? value[..separator]
            : value;
    }

    // Callers must resolve the job from their authorized local operation first.
    internal async Task<IReadOnlyList<string>> GetCompanyCamProjectIdsAsync(
        string operationSlug, string externalId, CancellationToken cancellationToken)
    {
        var connection = await connections.ResolveAsync(operationSlug, cancellationToken);
        if (connection is null)
            throw new InvalidOperationException("Housecall Pro is not configured for this operation.");

        using var document = await GetDocumentAsync(
            $"{settings.JobsEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(externalId)}?expand%5B%5D=attachments",
            connection, cancellationToken);
        var job = document.RootElement;
        if (Text(job, "id") != externalId)
            throw new InvalidDataException("Housecall Pro returned a different job.");

        var ids = new HashSet<string>(StringComparer.Ordinal);
        AddProjectLink(Text(job, "companycam_project_url"));
        foreach (var collection in new[] { "attachments", "links" })
        {
            if (!job.TryGetProperty(collection, out var links) || links.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var link in links.EnumerateArray())
            {
                if (link.ValueKind == JsonValueKind.String)
                    AddProjectLink(link.GetString());
                else
                    foreach (var field in new[] { "url", "href", "link", "web_url", "download_url", "file_url" })
                        AddProjectLink(Text(link, field));
            }
        }

        return ids.ToArray();

        void AddProjectLink(string? value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                url.Host != "app.companycam.com" || !url.IsDefaultPort || url.UserInfo.Length != 0)
                return;

            var segments = url.AbsolutePath.Trim('/').Split('/');
            if (segments.Length == 2 && segments[0] == "projects" &&
                segments[1] is { Length: > 0 and <= 24 } id && id.All(char.IsAsciiDigit))
                ids.Add(id);
        }
    }

    public async Task<HcpJobPaymentHistory?> GetJobPaymentHistoryAsync(
        string operationSlug,
        string externalId,
        CancellationToken cancellationToken = default)
    {
        var key = $"hcp-job-payments:{operationSlug}:{externalId}";
        return await cache.GetOrCreateAsync(key, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            var apiKey = await connections.ResolveAsync(operationSlug, cancellationToken);
            if (apiKey is null) return null;

            if (apiKey.CompanyId is not null)
            {
                using var owningJob = await GetDocumentAsync(
                    $"{settings.JobsEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(externalId)}", apiKey, cancellationToken);
                if (Text(owningJob.RootElement, "id") != externalId)
                    throw new InvalidDataException("HCP returned a different owning job.");
            }
            using var document = await GetDocumentAsync(
                $"{settings.JobsEndpoint.TrimEnd('/')}/{Uri.EscapeDataString(externalId)}/invoices",
                apiKey,
                cancellationToken, verifiedInvoiceJobId: externalId);
            var transactions = new List<HcpJobPayment>();
            if (!document.RootElement.TryGetProperty("invoices", out var invoices) ||
                invoices.ValueKind != JsonValueKind.Array)
            {
                return new HcpJobPaymentHistory(transactions);
            }

            foreach (var invoice in invoices.EnumerateArray())
            {
                var invoiceNumber = Text(invoice, "invoice_number") ?? "Not provided";
                if (invoice.TryGetProperty("payments", out var payments) && payments.ValueKind == JsonValueKind.Array)
                {
                    foreach (var payment in payments.EnumerateArray())
                    {
                        transactions.Add(new(
                            invoiceNumber,
                            "Payment",
                            Text(payment, "status") ?? "Not provided",
                            Text(payment, "payment_method") ?? "Not provided",
                            Money(payment, "amount"),
                            Text(payment, "note"),
                            Text(payment, "category"),
                            Date(payment, "paid_at") ?? Date(payment, "created_at")));
                    }
                }

                if (invoice.TryGetProperty("refunds", out var refunds) && refunds.ValueKind == JsonValueKind.Array)
                {
                    foreach (var refund in refunds.EnumerateArray())
                    {
                        transactions.Add(new(
                            invoiceNumber,
                            "Refund",
                            Text(refund, "status") ?? "Not provided",
                            Text(refund, "payment_method") ?? "Not provided",
                            -Math.Abs(Money(refund, "amount")),
                            Text(refund, "note"),
                            Text(refund, "category"),
                            Date(refund, "refunded_at") ?? Date(refund, "created_at")));
                    }
                }
            }

            return new HcpJobPaymentHistory(
                transactions.OrderByDescending(x => x.PaidAt).ToList());
        });
    }

    private static IReadOnlyList<HcpImportedCommunication> ExtractCommunications(JsonElement item)
    {
        var result = new List<HcpImportedCommunication>();
        if (item.TryGetProperty("customer", out var customer))
        {
            var customerNotes = Text(customer, "notes");
            if (customerNotes is not null)
                result.Add(new("Customer note", customerNotes, "Housecall Pro (author not supplied)", null));
        }
        if (item.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            foreach (var option in options.EnumerateArray())
            {
                if (!option.TryGetProperty("notes", out var notes) || notes.ValueKind != JsonValueKind.Array) continue;
                foreach (var note in notes.EnumerateArray())
                {
                    var content = Text(note, "content");
                    if (content is not null)
                        result.Add(new("Estimate note", content, CreatorName(note) ?? "Housecall Pro (author not supplied)", Date(note, "created_at")));
                }
            }
        }
        return result;
    }

    private async Task<List<JsonElement>> GetPagesAsync(
        string endpoint,
        string collection,
        HcpConnection apiKey,
        CancellationToken cancellationToken,
        int? maxPages = null)
    {
        var result = new List<JsonElement>();
        var page = 1;
        var totalPages = 1;
        do
        {
            using var document = await GetDocumentAsync($"{endpoint}{(endpoint.Contains('?') ? '&' : '?')}page={page}&page_size=100", apiKey, cancellationToken);
            if (document.RootElement.TryGetProperty(collection, out var array) && array.ValueKind == JsonValueKind.Array)
                result.AddRange(array.EnumerateArray().Select(x => x.Clone()));
            if (document.RootElement.TryGetProperty("total_pages", out var pages) && pages.TryGetInt32(out var count)) totalPages = count;
            page++;
        } while (page <= Math.Min(totalPages, Math.Max(1, maxPages ?? settings.RecordSyncMaxPages)));
        return result;
    }

    private async Task<JsonDocument> GetDocumentAsync(string endpoint, HcpConnection apiKey, CancellationToken cancellationToken, string? verifiedInvoiceJobId = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(settings.BaseUrl), endpoint));
        if (apiKey.CompanyId is not null && (request.RequestUri!.Scheme != "https" || request.RequestUri.Host != "api.housecallpro.com" || !request.RequestUri.IsDefaultPort))
            throw new InvalidOperationException("CCVG requests require the official HCP API host.");
        apiKey.Apply(request);
        var client = apiKey.CompanyId is null ? httpClient : clients.CreateClient("HcpCcvg");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        try
        {
            if (verifiedInvoiceJobId is null) apiKey.ValidateCompany(document.RootElement);
            else apiKey.ValidateInvoicesForVerifiedJob(document.RootElement, verifiedInvoiceJobId);
            return document;
        }
        catch { document.Dispose(); throw; }
    }

    private static string? Text(JsonElement item, string name)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(name, out var value)) return null;
        var text = value.ToString().Trim();
        return string.IsNullOrWhiteSpace(text)
            || text.Equals("undefined", StringComparison.OrdinalIgnoreCase)
            || text.Equals("null", StringComparison.OrdinalIgnoreCase)
            ? null
            : text;
    }
    private static DateTimeOffset? Date(JsonElement item, string name) => DateTimeOffset.TryParse(Text(item, name), out var value) ? value : null;
    private static DateTimeOffset? NestedDate(JsonElement item, string parent, string name) => item.TryGetProperty(parent, out var nested) ? Date(nested, name) : null;
    private static decimal Money(JsonElement item, string name) => decimal.TryParse(Text(item, name), out var cents) ? cents / 100m : 0;
    private static string? CustomerName(JsonElement item)
    {
        if (!item.TryGetProperty("customer", out var customer)) return null;
        return string.Join(' ', new[] { Text(customer, "first_name"), Text(customer, "last_name") }.Where(x => !string.IsNullOrWhiteSpace(x)));
    }
    private static string? CreatorName(JsonElement item)
    {
        foreach (var propertyName in new[] { "created_by", "created_by_employee", "creator" })
        {
            if (!item.TryGetProperty(propertyName, out var creator) || creator.ValueKind != JsonValueKind.Object) continue;
            var name = string.Join(' ', new[] { Text(creator, "first_name"), Text(creator, "last_name") }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (!string.IsNullOrWhiteSpace(name)) return name;
            var displayName = Text(creator, "name");
            if (!string.IsNullOrWhiteSpace(displayName)) return displayName;
        }
        var explicitName = Text(item, "created_by_name");
        if (!string.IsNullOrWhiteSpace(explicitName)) return explicitName;

        if (item.TryGetProperty("assigned_employees", out var employees) && employees.ValueKind == JsonValueKind.Array)
        {
            foreach (var employee in employees.EnumerateArray())
            {
                var assignedName = string.Join(' ', new[] { Text(employee, "first_name"), Text(employee, "last_name") }.Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrWhiteSpace(assignedName)) return assignedName;
                var assignedDisplayName = Text(employee, "name");
                if (!string.IsNullOrWhiteSpace(assignedDisplayName)) return assignedDisplayName;
            }
        }

        return null;
    }
    private static string? CustomerValue(JsonElement item, string name) =>
        item.TryGetProperty("customer", out var customer) ? Text(customer, name) : null;
    internal async Task RecentMissionAsync(MissionBinding binding,MissionBridge bridge,CancellationToken ct)
    {
        if (!settings.Ccvg.Enabled || string.IsNullOrWhiteSpace(settings.Ccvg.ApiKey)) return;
        var estimates=await GetPagesAsync(settings.EstimatesEndpoint+"?sort_by=created_at&sort_direction=desc",
            "estimates",new HcpConnection(settings.Ccvg.ApiKey,binding.Account),ct,1);
        await bridge.StoreAsync(binding,estimates.Select(x=>Dispatch(x,false,binding)),ct);
    }

    internal async Task RecoverMissionAsync(MissionBinding binding,MissionBridge bridge,CancellationToken ct)
    {
        var connection=new HcpConnection(settings.Ccvg.ApiKey,binding.Account);
        if (!settings.Ccvg.Enabled || string.IsNullOrWhiteSpace(settings.Ccvg.ApiKey)) throw new InvalidOperationException();
        var estimates=await GetPagesAsync(settings.EstimatesEndpoint,"estimates",connection,ct,int.MaxValue);
        var jobs=await GetPagesAsync(settings.JobsEndpoint,"jobs",connection,ct,int.MaxValue);
        await bridge.StoreAsync(binding,estimates.Select(x=>Dispatch(x,false,binding)).Concat(jobs.Select(x=>Dispatch(x,true,binding))),ct,false);
        await bridge.SignalAsync(binding,"resync",ct);
    }

    private static MissionDispatch? Dispatch(JsonElement row,bool job,MissionBinding binding)
    {
        static JsonElement[]? List(JsonElement obj,string key) =>
            obj.TryGetProperty(key,out var value) && value.ValueKind==JsonValueKind.Array ? value.EnumerateArray().ToArray() : null;
        static string? Id(JsonElement value)=>value.ValueKind==JsonValueKind.String ? value.GetString() :
            value.ValueKind==JsonValueKind.Object ? Text(value,"id") : null;
        var id=Text(row,"id");
        if (Text(row,"company_id") is string company && company!=binding.Account)
            throw new InvalidDataException("Mission source account mismatch.");
        var version=Date(row,"deleted_at") ?? Date(row,"updated_at") ?? Date(row,"created_at");
        if (string.IsNullOrWhiteSpace(id) || version==null) return null;
        var customer=CustomerValue(row,"id") ?? Text(row,"customer_id") ?? "";
        var options=List(row,job ? "original_estimate_uuids" : "options")?.Select(Id).OfType<string>().Distinct().ToArray();
        var employees=List(row,"assigned_employees")?.Select(Id).Select(x=>x ?? "").Distinct().ToArray();
        var visits=List(row,"appointments")?.Select(x=>Date(x,"scheduled_start") ?? Date(x,"start_time"))
            .OfType<DateTimeOffset>().Distinct().Order().ToArray();
        var appointment=NestedDate(row,"schedule","scheduled_start") ?? (visits is {Length:>0} ? visits[0] : null);
        var number=job ? Text(row,"invoice_number") ?? Text(row,"job_number") : Text(row,"estimate_number") ?? Text(row,"number");
        var status=(job ? Text(row,"work_status") : Text(row,"status") ?? FirstOptionText(row,"status")) ?? "Open";
        var primary=Text(row,"assigned_employee_id") ?? employees switch { {Length:0}=>"", {Length:1}=>employees[0], _=>null };
        var name=FirstNonEmpty(CustomerValue(row,"display_name"),CustomerName(row),CustomerValue(row,"company"));
        var phone=FirstNonEmpty(CustomerValue(row,"mobile_number"),CustomerValue(row,"phone_number"),CustomerValue(row,"home_number"));
        var site=Address(row) ?? CustomerAddress(row) ?? "";
        if (row.TryGetProperty("address",out var address) && address.ValueKind==JsonValueKind.Object &&
            Text(address,"city") is string city && Text(address,"state") is string state &&
            (Text(address,"street") ?? Text(address,"street_line_1") ?? Text(address,"address_line_1")) is string street)
        {
            var street2=Text(address,"street_line_2") ?? Text(address,"address_line_2");
            var postal=Text(address,"zip") ?? Text(address,"postal_code");
            site=string.Join(", ",new[]{street,street2,city,(state+" "+postal).Trim()}.OfType<string>());
        }
        return new($"{id}:{version:O}",id,customer,name ?? "",site,
            job ? 1 : 0,number ?? "",appointment,Text(row,"original_estimate_id"),status ?? "",version.Value,
            options,binding.ProjectsOnly ? null : primary,visits,binding.ProjectsOnly ? null : employees,Date(row,"deleted_at")!=null,phone,CustomerValue(row,"email"),Date(row,"created_at") ?? FirstOptionDate(row,"created_at"));
    }

    private static string? CustomerAddress(JsonElement item)
    {
        if (!item.TryGetProperty("customer", out var customer)) return Address(item);
        if (customer.TryGetProperty("addresses", out var addresses) && addresses.ValueKind == JsonValueKind.Array)
        {
            foreach (var address in addresses.EnumerateArray())
            {
                var formatted = FormatAddress(address);
                if (!string.IsNullOrWhiteSpace(formatted)) return formatted;
            }
        }
        if (customer.TryGetProperty("address", out var nestedAddress))
        {
            var formatted = FormatAddress(nestedAddress);
            if (!string.IsNullOrWhiteSpace(formatted)) return formatted;
        }
        return Address(item);
    }
    private static string? Address(JsonElement item)
    {
        if (!item.TryGetProperty("address", out var address)) return null;
        return FormatAddress(address);
    }
    private static string? FormatAddress(JsonElement address)
    {
        var street = FirstNonEmpty(Text(address, "street"), Text(address, "street_line_1"), Text(address, "address_line_1"));
        var street2 = FirstNonEmpty(Text(address, "street_line_2"), Text(address, "address_line_2"));
        var cityStateZip = string.Join(" ", new[] { Text(address, "city"), Text(address, "state"), Text(address, "zip") ?? Text(address, "postal_code") }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var value = string.Join(", ", new[] { street, street2, cityStateZip }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
    private static string? FirstOptionText(JsonElement item, string name) =>
        item.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().Select(x => Text(x, name)).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
            : null;
    private static DateTimeOffset? FirstOptionDate(JsonElement item, string name) =>
        item.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array
            ? options.EnumerateArray().Select(x => Date(x, name)).FirstOrDefault(x => x.HasValue)
            : null;
    private static T? FirstNonEmpty<T>(params T?[] values) where T : class => values.FirstOrDefault(x => x is not null);
    private static DateTimeOffset? FirstDate(params DateTimeOffset?[] values) => values.FirstOrDefault(x => x.HasValue);
    private static decimal EstimateTotal(JsonElement item)
    {
        if (!item.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array) return Money(item, "total_amount");
        return options.EnumerateArray().Sum(x => Money(x, "total_amount"));
    }
}
