using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class EstimateMediaWorkspaceService(
    IDbContextFactory<ApplicationDbContext> database,
    OperationAccessService access,
    EstimateMediaProvider provider,
    EstimateMediaStorage storage,
    IOptions<EstimateMediaPilotOptions> pilot, MissionBridge? bridge=null)
{
    public async Task<EstimateMediaView?> ReadAsync(ClaimsPrincipal user, int quoteId, CancellationToken ct = default)
    {
        await using var db = await database.CreateDbContextAsync(ct);
        var link = await ScopedLinkAsync(db, user, quoteId, ct);
        if (link is null) return null;
        var media = await db.Set<EstimateMediaItem>().AsNoTracking().Where(row => row.LinkId == link.Id && row.State!="Storing" && row.RemovedAt == null)
            .OrderByDescending(row => row.CapturedAt)
            .Select(row => new EstimateMediaViewItem(row.Id, row.Kind, row.CapturedAt, row.State, row.TargetOptionId,row.SourceId.StartsWith("mission-")))
            .ToListAsync(ct);
        var choices = new List<EstimateMediaOption>();
        string? issue = link.Issue;
        if (pilot.Value.Enabled && media.Any(row => row.State == "Pending"))
        {
            try
            {
                var estimate = await provider.EstimateAsync(link.CompanyId, link.EstimateId, ct);
                choices.AddRange(Array(estimate, "options").Select((row, index) =>
                    new EstimateMediaOption(Text(row, "id") ?? "", Text(row, "name") ?? $"Option #{index + 1}"))
                    .Where(row => row.Id.Length > 0));
            }
            catch (Exception ex) when (ex is PilotMediaException or HttpRequestException or System.Text.Json.JsonException)
            {
                issue ??= "Housecall Pro options are currently unavailable.";
            }
        }
        return new(link.ProjectId, link.State, issue, media, choices, pilot.Value.Enabled);
    }

    public async Task SelectOptionAsync(ClaimsPrincipal user, int quoteId, int mediaId, string optionId)
    {
        if (!pilot.Value.Enabled) throw Unavailable();
        await using var db = await database.CreateDbContextAsync();
        var link = await ScopedLinkAsync(db, user, quoteId, CancellationToken.None) ?? throw Unavailable();
        var estimate = await provider.EstimateAsync(link.CompanyId, link.EstimateId, CancellationToken.None);
        if (EstimateMediaPilot.PickOption(estimate, optionId) is null)
            throw new PilotMediaException("Select an available option on this Housecall Pro estimate.");
        if (await db.Set<EstimateMediaItem>().Where(row => row.Id == mediaId && row.LinkId == link.Id && row.RemovedAt == null && row.State == "Pending")
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.TargetOptionId, optionId)) != 1)
            throw new PilotMediaException("The media changed or is already being sent. Refresh the panel.");
    }

    public async Task RemoveGalleryPhotoAsync(ClaimsPrincipal user, int quoteId, int photoId)
    {
        await using var db = await database.CreateDbContextAsync();
        var link = await ScopedLinkAsync(db, user, quoteId, CancellationToken.None) ?? throw Unavailable();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var removedAt = DateTimeOffset.UtcNow;
        if (await db.Set<EstimateMediaItem>().Where(row => row.Id == photoId && (row.Kind == "photo" || row.Kind == "design") &&
                row.LinkId == link.Id && row.State!="Storing" && row.RemovedAt == null)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.RemovedAt, removedAt)) == 0) return;
        var status = await db.Set<QuoteCase>().Where(row => row.Id == quoteId).Select(row => row.Status).SingleAsync();
        db.QuoteAuditEvents.Add(new QuoteAuditEvent
        {
            QuoteCaseId = quoteId,
            PreviousStatus = status,
            NewStatus = status,
            UserId = user.FindFirstValue(ClaimTypes.NameIdentifier),
            Explanation = $"Removed photo {photoId} from the CCD estimate gallery."
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task<IResult> FileAsync(ClaimsPrincipal user, int quoteId, int mediaId, CancellationToken ct)
    {
        try
        {
            await using var db = await database.CreateDbContextAsync(ct);
            var link = await ScopedLinkAsync(db, user, quoteId, ct);
            if (link is null) return Results.NotFound();
            var file = await DownloadAsync(db, link, mediaId, ct);
            return Results.File(file.Bytes, file.ContentType, enableRangeProcessing: true);
        }
        catch (Exception ex) when (ex is PilotMediaException or HttpRequestException or System.Text.Json.JsonException)
        {
            return Results.NotFound();
        }
    }

    public async Task<int> ImportDesignPhotosAsync(ClaimsPrincipal user, int quoteId, int versionId, int taskId, int[] selected)
    {
        var ids = selected.Distinct().ToArray();
        if (ids.Length is < 1 or > 2) throw new PilotMediaException("Choose one or two project photos.");
        await using var db = await database.CreateDbContextAsync();
        var link = await ScopedLinkAsync(db, user, quoteId, CancellationToken.None) ?? throw Unavailable();
        var task = await db.Set<QuoteProjectTask>().SingleOrDefaultAsync(row => row.Id == taskId &&
            row.QuoteCaseId == quoteId && !row.IsDeleted);
        if (task is null || !DeckPreviewService.IsDeck(task.TaskType) || !await db.Set<QuoteVersion>().AnyAsync(row =>
            row.Id == versionId && row.QuoteCaseId == quoteId && row.Status == "Draft" && row.ApprovedAt == null))
            throw new PilotMediaException("Select a current draft deck design.");

        var root = storage.DesignRoot;
        var directory = Path.Combine(root, $"estimate-{quoteId}", $"task-{taskId}");
        var created = new List<string>();
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            foreach (var id in ids)
            {
                var reference = $"companycam-{id}";
                if (await db.Set<QuoteProjectTaskPhoto>().AnyAsync(photo =>
                    photo.QuoteProjectTaskId == taskId && photo.RequirementKey == reference))
                    continue;

                var file = await DownloadAsync(db, link, id, CancellationToken.None, photoOnly: true);
                if (file.Bytes.Length > 8 * 1024 * 1024)
                    throw new PilotMediaException("Choose project photos within the design gateway's 8 MiB limit.");
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, $"{Guid.NewGuid():N}.{file.Extension}");
                created.Add(path);
                await File.WriteAllBytesAsync(path, file.Bytes);
                db.Add(new QuoteProjectTaskPhoto
                {
                    QuoteProjectTaskId = taskId, RequirementKey = reference, RequirementLabel = "Project photo",
                    OriginalFileName = $"{reference}.{file.Extension}", StoragePath = path,
                    ContentType = file.ContentType, FileSize = file.Bytes.Length
                });
            }
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return created.Count;
        }
        catch
        {
            foreach (var path in created) File.Delete(path);
            throw;
        }
    }

    private async Task<EstimateMediaLink?> ScopedLinkAsync(ApplicationDbContext db, ClaimsPrincipal user, int quoteId, CancellationToken ct)
    {
        if (!user.IsInRole(ApplicationRoles.Administrator) && !user.IsInRole(ApplicationRoles.LocalOperator))
            return null;
        var ids = (await access.GetAccessibleOperationsAsync(user)).Where(row => pilot.Value.IncludesOperation(row.Slug) || bridge?.Binding(row.Id) is {Publish:true})
            .Select(row => row.Id).ToArray();
        return await db.Set<EstimateMediaLink>().AsNoTracking().SingleOrDefaultAsync(row => row.QuoteId == quoteId &&
            ids.Contains(row.LocalOperationId) && db.Set<QuoteCase>().Any(quote => quote.Id == quoteId
                && quote.LocalOperationId == row.LocalOperationId && quote.HousecallProQuoteId == row.EstimateId), ct);
    }

    private async Task<MediaBytes> DownloadAsync(ApplicationDbContext db, EstimateMediaLink link, int mediaId,
        CancellationToken ct, bool photoOnly = false)
    {
        var row = await db.Set<EstimateMediaItem>().AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == mediaId && item.LinkId == link.Id && item.RemovedAt == null && (!photoOnly || item.Kind == "photo" || item.Kind=="design"), ct);
        if (row is null) throw Unavailable();
        return await storage.ReadAsync(row, ct) ?? throw Unavailable();
    }

    private static PilotMediaException Unavailable() => new("This estimate media is unavailable.");
}

public sealed record EstimateMediaView(string? ProjectId, string State, string? Issue,
    IReadOnlyList<EstimateMediaViewItem> Media, IReadOnlyList<EstimateMediaOption> Options, bool CanSend);
public sealed record EstimateMediaViewItem(int Id, string Kind, DateTimeOffset CapturedAt, string State, string? OptionId,bool Mission=false);
public sealed record EstimateMediaOption(string Id, string Name);
