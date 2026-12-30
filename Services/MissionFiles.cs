using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

// One durable, operation-bound index per independent copy. The index also owns the HCP delivery claim.
internal static class MissionFiles
{
    internal sealed record FileRow(Guid Id,string External,string Body,int Revision,DateTimeOffset Received);
    internal sealed record Copy(Guid Source,int WorkKind,string Kind,string Key,string Mime,string Extension,
        DateTimeOffset Captured,int? Gallery,string State="Pending",string? Job=null,string? Option=null,
        string? Filename=null,string? Attachment=null,string? Version=null);

    internal static Guid IndexId(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0,16));
    internal static IQueryable<FileRow> Rows(ApplicationDbContext db,MissionBinding b) =>
        db.Database.SqlQuery<FileRow>($"""
            SELECT entry AS "Id",external_id AS "External",event_key AS "Body",revision AS "Revision",received AS "Received"
            FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND kind='estimator-copy' AND NOT withdrawn
            """);
    internal static Copy Parse(FileRow row)=>JsonSerializer.Deserialize<Copy>(row.Body)!;
    internal static async Task<MissionDispatch?> Project(ApplicationDbContext db,MissionBinding b,string external,int kind,CancellationToken ct)
    {
        var json=await db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch
            WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND external_id={external} AND kind={kind} AND payload->>'Deleted'='false'
            """).SingleOrDefaultAsync(ct);
        return json==null ? null : JsonSerializer.Deserialize<MissionDispatch>(json);
    }

    static async Task<MissionDispatch?> Estimate(ApplicationDbContext db,MissionBinding b,MissionDispatch work,CancellationToken ct)
    {
        if (work.Kind==0) return work;
        if (work.OriginalEstimateId is not string parent) return null;
        var json=await db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch
            WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND kind=0 AND payload->>'Deleted'='false' AND payload->>'CustomerId'={work.CustomerId}
            AND (external_id={parent} OR (payload->'OptionIds') ? {parent})
            """).SingleOrDefaultAsync(ct);
        return json==null ? null : JsonSerializer.Deserialize<MissionDispatch>(json);
    }

    internal static async Task<bool> Store(ApplicationDbContext db,MissionBinding b,EstimateMediaStorage storage,
        Guid id,string external,int kind,DateTimeOffset at,string type,MediaBytes bytes,CancellationToken ct,string? version=null)
    {
        if (!b.Publish || id==Guid.Empty || kind is not (0 or 1) || at==default || at>DateTimeOffset.UtcNow.AddMinutes(10)) return false;
        var work=await Project(db,b,external,kind,ct);
        if (work==null) return false;
        var estimate=await Estimate(db,b,work,ct);
        if (work.Kind==1 && work.OriginalEstimateId!=null && estimate==null) return false;
        var index=IndexId($"file/{type}/{id:N}/{version}");
        var existing=await Rows(db,b).SingleOrDefaultAsync(x=>x.Id==index,ct);
        if (existing!=null) return existing.External==external && Parse(existing).WorkKind==kind;
        EstimateMediaLink? link=null;
        if (estimate!=null)
            link=await EstimatorGallery.Link(db,b.LocalId,b.Account,estimate.ExternalId,estimate.Number,
                estimate.CustomerName,estimate.Address,null,ct);
        await using var tx=db.Database.CurrentTransaction==null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(index.ToByteArray())})",ct);
        if (await MissionRemoval.Deleted(db,b,id,ct)) return false;
        existing=await Rows(db,b).SingleOrDefaultAsync(x=>x.Id==index,ct);
        if (existing!=null) return existing.External==external && Parse(existing).WorkKind==kind;
        var key=$"trench/estimator/{b.Operation:N}/{b.LocalId}/{index:N}.{bytes.Extension}";
        EstimateMediaItem? item=null;
        if (link!=null)
        {
            var source="mission-"+id.ToString("N")+(version==null ? "" : "-"+version);
            item=await EstimatorGallery.Save(db,storage,link.Id,source,at,bytes,"Pending",ct,type);
            if (item.RemovedAt!=null) return false;
            key=EstimateMediaStorage.ArchiveKey(item);
        }
        else await storage.PutMission(key,bytes,ct);
        var state=item?.State is "JobPosted" or "Posted" ? "Sent" : "Pending";
        var body=JsonSerializer.Serialize(new Copy(id,kind,type,key,bytes.ContentType,bytes.Extension,at,item?.Id,state,Version:version));
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mission_reference(operation,local_id,account,entry,external_id,kind,revision,withdrawn,event_key)
            VALUES ({b.Operation},{b.LocalId},{b.Account},{index},{external},'estimator-copy',1,false,{body})
            """,ct);
        if (tx!=null) await tx.CommitAsync(ct);
        return true;
    }

    internal static async Task<bool> Document(ApplicationDbContext db,MissionBinding b,EstimateMediaStorage storage,
        Guid id,string external,int kind,string version,byte[]? pdf,CancellationToken ct)
    {
        var prefix="mission-"+id.ToString("N")+"-";
        await db.Set<EstimateMediaItem>().Where(x=>x.Link.LocalOperationId==b.LocalId && x.Link.CompanyId==b.Account &&
            x.Kind=="document" && x.SourceId.StartsWith(prefix) && x.RemovedAt==null)
            .ExecuteUpdateAsync(q=>q.SetProperty(x=>x.RemovedAt,DateTimeOffset.UtcNow),ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE mission_reference SET withdrawn=true,revision=revision+1 WHERE operation={b.Operation}
            AND local_id={b.LocalId} AND account={b.Account} AND kind='estimator-copy' AND external_id={external}
            AND (CASE WHEN kind='estimator-copy' THEN event_key::jsonb->>'Kind' END)='document'
            AND (CASE WHEN kind='estimator-copy' THEN event_key::jsonb->>'Source' END)={id.ToString()}
            """,ct);
        return pdf==null || await Store(db,b,storage,id,external,kind,DateTimeOffset.UtcNow,"document",
            new MediaBytes(pdf,"application/pdf","pdf"),ct,version);
    }

    internal static async Task<IResult> Download(int localId,Guid id,HttpContext http,ApplicationDbContext db,
        MissionBridge bridge,OperationAccessService access,DocumentObjectStore archive,CancellationToken ct)
    {
        if (!(await access.GetAccessibleOperationsAsync(http.User,ct)).Any(x=>x.Id==localId) ||
            bridge.Binding(localId) is not {Publish:true} b) return Results.NotFound();
        var row=await Rows(db,b).SingleOrDefaultAsync(x=>x.Id==id,ct);
        if (row==null) return Results.NotFound();
        var copy=Parse(row);
        if (copy.Kind is not ("photo" or "video" or "design" or "document") ||
            await Project(db,b,row.External,copy.WorkKind,ct)==null) return Results.NotFound();
        if (copy.Gallery is int media && !await db.Set<EstimateMediaItem>().AnyAsync(x=>x.Id==media &&
            x.Link.LocalOperationId==localId && x.Link.CompanyId==b.Account && x.RemovedAt==null,ct)) return Results.NotFound();
        http.Response.Headers.CacheControl="private, no-store";
        http.Response.Headers["X-Content-Type-Options"]="nosniff";
        var file=await archive.GetAsync(copy.Key,ct);
        http.Response.RegisterForDispose(file);
        return Results.Stream(file.ResponseStream,copy.Mime,$"mission-{copy.Kind}-{id:N}.{copy.Extension}");
    }
}
