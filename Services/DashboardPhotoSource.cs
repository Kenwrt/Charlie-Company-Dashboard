using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed class ExportPhoto
{
    public int Id {get;init;}
    public int Kind {get;init;}
    public string ExternalId {get;init;}="";
    public DateTimeOffset CapturedAt {get;init;}
}
public sealed class DashboardPhotoSource(EstimateMediaStorage storage,IConfiguration config,IWebHostEnvironment host)
{
    // Even numbers identify archived CompanyCam originals, odd numbers identify dashboard task photos.
    static IQueryable<ExportPhoto> Query(ApplicationDbContext db,MissionBinding b)
    {
        var media=from item in db.Set<EstimateMediaItem>().AsNoTracking()
            join workspace in db.Set<QuoteCase>() on item.Link.QuoteId equals workspace.Id
            where workspace.LocalOperationId==b.LocalId && workspace.HousecallProQuoteId==item.Link.EstimateId &&
                item.Link.LocalOperationId==b.LocalId && item.Link.CompanyId==b.Account &&
                item.Kind=="photo" && !item.SourceId.StartsWith("mission-") && item.State!="Storing" && item.RemovedAt==null
            let job=item.State=="JobPosted" && !string.IsNullOrEmpty(workspace.HousecallProJobId)
            select new ExportPhoto{Id=item.Id*2,Kind=job?1:0,ExternalId=job?workspace.HousecallProJobId!:item.Link.EstimateId,CapturedAt=item.CapturedAt};
        var tasks=from photo in db.Set<QuoteProjectTaskPhoto>().AsNoTracking()
            let quote=photo.QuoteProjectTask.QuoteCase
            where quote.LocalOperationId==b.LocalId && photo.RemovedAt==null &&
                !photo.RequirementKey.StartsWith("companycam-") &&
                (!string.IsNullOrEmpty(quote.HousecallProQuoteId) || !string.IsNullOrEmpty(quote.HousecallProJobId))
            select new ExportPhoto{Id=photo.Id*2+1,Kind=string.IsNullOrEmpty(quote.HousecallProQuoteId)?1:0,
                ExternalId=string.IsNullOrEmpty(quote.HousecallProQuoteId)?quote.HousecallProJobId!:quote.HousecallProQuoteId!,CapturedAt=photo.CapturedAt};
        var recent=MissionWindow.Rows(db,b).Where(r=>!r.Deleted);
        return media.Concat(tasks).Where(photo=>recent.Any(r=>r.Kind==photo.Kind && r.ExternalId==photo.ExternalId));
    }

    internal static async Task<IResult> Page(ApplicationDbContext db,MissionBinding b,int after,CancellationToken ct)
    {
        var rows=await Query(db,b).Where(x=>x.Id>after).OrderBy(x=>x.Id).Take(26).ToArrayAsync(ct);
        return Results.Ok(new {Items=Array.Empty<MissionDispatch>(),Photos=rows.Take(25),
            Next=rows.Length>25 ? $"photos:{rows[24].Id}" : null});
    }

    internal async Task<MediaBytes?> Read(ApplicationDbContext db,MissionBinding b,int id,CancellationToken ct)
    {
        if (id<=0 || !b.ImportPhotos || !await Query(db,b).AnyAsync(x=>x.Id==id,ct)) return null;
        if (id%2==0)
        {
            var item=await db.Set<EstimateMediaItem>().AsNoTracking().SingleOrDefaultAsync(x=>
                x.Id==id/2 && x.Kind=="photo" && !x.SourceId.StartsWith("mission-") && x.RemovedAt==null && x.Link.LocalOperationId==b.LocalId &&
                x.Link.CompanyId==b.Account,ct);
            return item==null ? null : await storage.ReadAsync(item,ct);
        }
        var row=await db.Set<QuoteProjectTaskPhoto>().AsNoTracking().SingleOrDefaultAsync(x=>x.Id==id/2 &&
            x.RemovedAt==null && x.QuoteProjectTask.QuoteCase.LocalOperationId==b.LocalId,ct);
        if (row==null) return null;
        var root=Path.GetFullPath(config["EstimatePictures:StoragePath"] ?? Path.Combine(host.ContentRootPath,"EstimatePictures"));
        var path=Path.GetFullPath(row.StoragePath);
        if (!path.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.Ordinal) || !File.Exists(path) ||
            new FileInfo(path).Length is <=0 or >16777216) return null;
        for (string? part=path;part!=null && part!=root;part=Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) return null;
        var bytes=await File.ReadAllBytesAsync(path,ct);
        if (bytes.AsSpan().StartsWith(new byte[]{255,216,255})) return new(bytes,"image/jpeg","jpg");
        if (bytes.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10})) return new(bytes,"image/png","png");
        if (bytes.Length>=12 && bytes.AsSpan(0,4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8,4).SequenceEqual("WEBP"u8))
            return new(bytes,"image/webp","webp");
        return null;
    }
}
