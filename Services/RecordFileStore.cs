using System.Security.Cryptography;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed record FileTarget(int Operation, long Customer, string Kind, long Target, string Label);
public sealed record FileCustomer(long Id, int Operation, string Name, bool Review);
public sealed record FileEntry(Guid Id,string Name,string Category,string Label,string Kind,long Target,
    string Origin,long Size,DateTimeOffset Captured);
internal sealed record ArchiveSource(string Origin,int Source,int Operation,long Customer,int Quote,DateTimeOffset Captured);
internal sealed record FileObject(Guid Id,string Key,long Size,string Digest,string Name,string Mime);

public sealed class RecordFileStore(DocumentObjectStore objects)
{
    public const long Limit = 64L * 1024 * 1024;
    internal static Task Audit(ApplicationDbContext db,Guid id,string actor,string action,CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO record_file_events(file_id,actor,action) VALUES ({id},{actor},{action})
            """,ct);

    internal static async Task<Stream> OpenVerified(DocumentObjectStore store,FileObject file,CancellationToken ct)
    {
        using var response=await store.GetAsync(file.Key,ct);
        if(response.ContentLength!=file.Size || file.Size is <=0 or >Limit) throw new InvalidDataException();
        var memory=new MemoryStream((int)file.Size);
        await response.ResponseStream.CopyToAsync(memory,ct);
        if(memory.Length!=file.Size || Convert.ToHexString(SHA256.HashData(memory.GetBuffer().AsSpan(0,(int)memory.Length)))!=file.Digest)
            throw new InvalidDataException("Archive integrity check failed.");
        memory.Position=0;
        return memory;
    }

    internal async Task<Guid> Save(ApplicationDbContext db,FileTarget target,string actor,string category,string name,
        string mime,Stream data,ArchiveSource? source,CancellationToken ct)
    {
        if(!objects.IsConfigured || data.Length is <=0 or >Limit) throw new InvalidDataException();
        var id=Guid.NewGuid();
        var origin=source?.Origin ?? "upload";
        var key=$"centcom/v1/{target.Operation}/{target.Customer}/{id:N}";
        var captured=source?.Captured ?? DateTimeOffset.UtcNow;
        var digest=Convert.ToHexString(await SHA256.HashDataAsync(data,ct));
        data.Position=0;
        // Record intent before object I/O, including when the client later disconnects.
        var created=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO record_files(id,op,customer,estimate,job,quote,work,origin,source_id,object_key,
                filename,mime,size_bytes,digest,category,actor,captured)
            SELECT {id},op,customer,CASE WHEN kind='estimate' THEN target::integer END,
                CASE WHEN kind='job' THEN target::integer END,CASE WHEN kind='quote' THEN target::integer END,
                CASE WHEN kind='work' THEN target END,{origin},{source?.Source},{key},{name},{mime},{data.Length},{digest},{category},{actor},{captured}
            FROM record_file_targets WHERE op={target.Operation} AND customer={target.Customer}
                AND kind={target.Kind} AND target={target.Target}
            ON CONFLICT(origin,source_id) DO NOTHING
            """,ct);
        if(created==0)
        {
            if(source==null) throw new InvalidDataException();
            var pending=await db.Database.SqlQuery<FileObject>($"""
                SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",filename AS "Name",mime AS "Mime"
                FROM record_files WHERE origin={origin} AND source_id={source.Source} AND quote={source.Quote}
                  AND op={target.Operation} AND customer={target.Customer} AND verified IS NULL
                """).SingleOrDefaultAsync(ct);
            if(pending==null || pending.Digest!=digest) throw new InvalidDataException();
            key=pending.Key;
            id=pending.Id;
        }
        if(created!=0 || !await objects.ExistsAsync(key,ct))
            await objects.PutAsync(key,data,mime,ct);
        await Verify(db,new FileObject(id,key,data.Length,digest,name,mime),actor,ct);
        return id;
    }

    internal async Task Verify(ApplicationDbContext db,FileObject file,string actor,CancellationToken ct)
    {
        using var read=await OpenVerified(objects,file,ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE record_files SET verified=now() WHERE id={file.Id} AND verified IS NULL
            """,ct)==1)
            await Audit(db,file.Id,actor,"verified",ct);
        await tx.CommitAsync(ct);
    }
}
