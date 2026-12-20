using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

// Database IDs are immutable. Only private, server-generated keys are used.
// Keep the local working files. A failed upload remains eligible on the next pass.
internal sealed class ProjectPhotoArchive(IDbContextFactory<ApplicationDbContext> factory,
    EstimateMediaStorage storage,DocumentObjectStore archive,IConfiguration config,IWebHostEnvironment host,
    ILogger<ProjectPhotoArchive> log) : BackgroundService
{
    readonly HashSet<string> copied=[];
    internal static string TaskKey(QuoteProjectTaskPhoto photo) =>
        $"project-photos/v1/tasks/{photo.QuoteProjectTaskId}/{photo.Id}";

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!host.IsProduction() || !archive.IsConfigured || !config.GetValue<bool>("Mission:Enabled")) return;
        var refresh=DateTime.UtcNow.AddDays(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (DateTime.UtcNow>=refresh) { copied.Clear(); refresh=DateTime.UtcNow.AddDays(1); }
                await using var db=await factory.CreateDbContextAsync(ct);
                var gallery=await db.Set<EstimateMediaItem>().AsNoTracking()
                    .Where(x=>x.Kind=="photo" && x.RemovedAt==null && x.State!="Storing").ToListAsync(ct);
                foreach (var item in gallery)
                {
                    var key=EstimateMediaStorage.ArchiveKey(item);
                    await Copy(key,async ()=>{
                        var photo=await storage.ReadAsync(item,ct) ?? throw new FileNotFoundException();
                        await archive.PutAsync(key,new MemoryStream(photo.Bytes,false),photo.ContentType,ct);
                    },ct);
                }
                var tasks=await db.QuoteProjectTaskPhotos.AsNoTracking().Where(x=>x.RemovedAt==null)
                    .Select(x=>new {Photo=x,Quote=x.QuoteProjectTask.QuoteCaseId}).ToListAsync(ct);
                foreach (var entry in tasks)
                {
                    var photo=entry.Photo;
                    var key=TaskKey(photo);
                    await Copy(key,async ()=>{
                        var root=photo.RequirementKey.StartsWith("companycam-",StringComparison.Ordinal)
                            ? storage.DesignRoot : config["EstimatePictures:StoragePath"] ?? Path.Combine(host.ContentRootPath,"EstimatePictures");
                        var expected=Path.GetFullPath(Path.Combine(root,$"estimate-{entry.Quote}",$"task-{photo.QuoteProjectTaskId}"));
                        var path=Path.GetFullPath(photo.StoragePath);
                        if (Path.GetDirectoryName(path)!=expected) throw new InvalidDataException();
                        for (string? part=path;part!=null;part=Path.GetDirectoryName(part))
                            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException();
                        await using var stream=File.OpenRead(path);
                        if (stream.Length!=photo.FileSize || stream.Length is <=0 or >20971520) throw new InvalidDataException();
                        await archive.PutAsync(key,stream,"application/octet-stream",ct);
                    },ct);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            { log.LogWarning("Project photo archive pass deferred ({Type})",ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromMinutes(1),ct);
        }
    }

    async Task Copy(string key,Func<Task> upload,CancellationToken ct)
    {
        if (copied.Contains(key)) return;
        try
        {
            if (!await archive.ExistsAsync(key,ct)) await upload();
            copied.Add(key);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { log.LogWarning("Project photo archive deferred for {Key} ({Type})",key,ex.GetType().Name); }
    }
}
