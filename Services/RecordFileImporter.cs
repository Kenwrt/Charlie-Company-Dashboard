using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

// Copy only. Provider delivery, withdrawals and local retention stay under the original workflows.
public sealed class RecordFileImporter(IDbContextFactory<ApplicationDbContext> factory, RecordFileStore files,
    DocumentObjectStore objects,EstimateMediaStorage media,IConfiguration settings,IHostEnvironment environment,
    ILogger<RecordFileImporter> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if(!objects.IsConfigured || !settings.GetValue("RecordFiles:ImportExisting",environment.IsProduction())) return;
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(2));
        do
        {
            try { await Import(ct); }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            { log.LogWarning("Record file import deferred ({Failure})",ex.GetType().Name); }
        } while(await timer.WaitForNextTickAsync(ct));
    }

    internal async Task Import(CancellationToken ct)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        var personnel=await db.Database.SqlQuery<FileObject>($"""
            SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",'' AS "Name",'' AS "Mime"
            FROM workforce_files WHERE verified IS NULL AND created<now()-interval '3 minutes'
              AND created>now()-interval '1 day'
            ORDER BY created DESC LIMIT 20
            """).ToListAsync(ct);
        foreach(var file in personnel)
        {
            try { if(await objects.ExistsAsync(file.Key,ct))await WorkerVault.Verify(db,objects,file,ct); }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            { log.LogWarning("Personnel verification deferred {FileId} ({Failure})",file.Id,ex.GetType().Name); }
        }
        var pending=await db.Database.SqlQuery<FileObject>($"""
            SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",filename AS "Name",mime AS "Mime"
            FROM record_files WHERE origin='upload' AND verified IS NULL AND created<now()-interval '3 minutes'
            ORDER BY created DESC LIMIT 20
            """).ToListAsync(ct);
        foreach(var file in pending)
        {
            try { if(await objects.ExistsAsync(file.Key,ct)) await files.Verify(db,file,"recovery",ct); }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            { log.LogWarning("Record file verification deferred {FileId} ({Failure})",file.Id,ex.GetType().Name); }
        }
        var rows=await db.Database.SqlQuery<ArchiveSource>($"""
            SELECT s.origin AS "Origin",s.source_id AS "Source",s.op AS "Operation",s.customer AS "Customer",
                s.quote AS "Quote",s.captured AS "Captured"
            FROM record_file_sources s JOIN "LocalOperations" o ON o."Id"=s.op AND o."IsActive"
            LEFT JOIN record_files f ON f.origin=s.origin AND f.source_id=s.source_id
            WHERE f.verified IS NULL ORDER BY f.created NULLS FIRST,s.captured LIMIT 100
            """).ToListAsync(ct);
        foreach(var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var target=new FileTarget(row.Operation,row.Customer,"quote",row.Quote,"");
                if(row.Origin=="gallery")
                {
                    var item=await db.Set<EstimateMediaItem>().AsNoTracking().SingleAsync(x=>x.Id==row.Source &&
                        x.Link.QuoteId==row.Quote && x.RemovedAt==null,ct);
                    var bytes=await media.ReadAsync(item,ct);
                    if(bytes==null) continue;
                    using var content=new MemoryStream(bytes.Bytes,false);
                    await files.Save(db,target,"import",item.Kind,$"gallery-{item.Id}.{bytes.Extension}",bytes.ContentType,content,row,ct);
                }
                else
                {
                    var photo=await db.Set<QuoteProjectTaskPhoto>().AsNoTracking().SingleAsync(x=>x.Id==row.Source &&
                        x.QuoteProjectTask.QuoteCaseId==row.Quote && x.RemovedAt==null,ct);
                    var path=Path.GetFullPath(photo.StoragePath);
                    var root=settings["EstimatePictures:StoragePath"];
                    if(string.IsNullOrWhiteSpace(root)) root=Path.Combine(environment.ContentRootPath,"EstimatePictures");
                    bool Allowed(string dir)=>Path.GetDirectoryName(path)==Path.GetFullPath(
                        Path.Combine(dir,$"estimate-{row.Quote}",$"task-{photo.QuoteProjectTaskId}"));
                    if(!(Allowed(root)||Allowed(media.DesignRoot)) || new FileInfo(path).LinkTarget!=null)
                        throw new InvalidDataException();
                    await using var content=File.OpenRead(path);
                    if(content.Length!=photo.FileSize) throw new InvalidDataException();
                    await files.Save(db,target,"import","Task photo",Path.GetFileName(photo.OriginalFileName),
                        photo.ContentType,content,row,ct);
                }
            }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            { log.LogWarning("Record file import deferred {Source} {SourceId} ({Failure})",row.Origin,row.Source,ex.GetType().Name); }
        }
    }
}
