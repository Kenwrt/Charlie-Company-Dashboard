using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

// Only signed, explicit removals retire storage. Ordinary archive/withdraw events remain reversible.
internal static class MissionRemoval
{
    sealed record Request(Guid Source,string ExternalId,string Kind);
    static Guid Marker(Guid source)=>MissionFiles.IndexId($"removed/{source:N}");

    internal static Task<bool> Deleted(ApplicationDbContext db,MissionBinding b,Guid source,CancellationToken ct) =>
        db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId}
            AND account={b.Account} AND entry={Marker(source)} AND kind='series-removed'
            """).AnyAsync(ct);

    internal static async Task<IResult> Receive(HttpContext http,ApplicationDbContext db,
        DocumentObjectStore store,EstimateMediaStorage storage,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        if (!b.Publish || !store.IsConfigured) return Results.NotFound();
        Request? request;
        try { request=JsonSerializer.Deserialize<Request>((byte[])http.Items[typeof(MissionWindow)]!,JsonSerializerOptions.Web); }
        catch (JsonException) { return Results.BadRequest(); }
        if (request==null || request.Source==Guid.Empty || string.IsNullOrWhiteSpace(request.ExternalId) ||
            request.Kind is not ("photo" or "video" or "design" or "document" or "receipt")) return Results.BadRequest();
        var (source,external,kind)=request;
        var scan=kind is "document" or "receipt";
        var lockKey=scan ? source : MissionFiles.IndexId($"file/{kind}/{source:N}/");
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(lockKey.ToByteArray())})",ct);
        // Include withdrawn revisions so retrying after a storage interruption finds the same objects.
        var rows=await db.Database.SqlQuery<MissionFiles.FileRow>($"""
            SELECT entry AS "Id",external_id AS "External",event_key AS "Body",revision AS "Revision",received AS "Received"
            FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND kind='estimator-copy' AND CASE WHEN kind='estimator-copy' THEN event_key::jsonb->>'Source' END={source.ToString()}
            """).ToListAsync(ct);
        var files=new List<(string Key,EstimateMediaItem? Item)>();
        foreach (var row in rows)
        {
            var copy=MissionFiles.Parse(row);
            if (row.External!=external || copy.Kind!=kind || copy.Source!=source) return Results.Conflict();
            EstimateMediaItem? item=null;
            if (copy.Gallery is int gallery)
            {
                var expected="mission-"+source.ToString("N")+(copy.Version==null ? "" : "-"+copy.Version);
                item=await db.Set<EstimateMediaItem>().SingleOrDefaultAsync(x=>x.Id==gallery && x.Kind==kind &&
                    x.Link.LocalOperationId==b.LocalId && x.Link.CompanyId==b.Account && x.SourceId==expected,ct);
                if (item==null || copy.Key!=EstimateMediaStorage.ArchiveKey(item)) return Results.Conflict();
                item.RemovedAt ??= DateTimeOffset.UtcNow;
            }
            else if (copy.Key!=$"trench/estimator/{b.Operation:N}/{b.LocalId}/{row.Id:N}.{copy.Extension}") return Results.Conflict();
            files.Add((copy.Key,item));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE mission_reference SET withdrawn=true, revision=revision+1 WHERE operation={b.Operation}
                AND local_id={b.LocalId} AND account={b.Account} AND external_id={external} AND entry={row.Id}
                AND kind='estimator-copy' AND NOT withdrawn
                """,ct);
        }
        if (scan)
        {
            var expected=kind=="receipt" ? "scan-1-receipt" : "scan-0-document";
            var alternate=kind=="receipt" ? expected : "scan-1-document";
            var reference=await db.Database.SqlQuery<string>($"""
                SELECT external_id AS "Value" FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId}
                AND account={b.Account} AND entry={source} AND kind IN ({expected},{alternate})
                """).SingleOrDefaultAsync(ct);
            if (reference!=null && reference!=external) return Results.Conflict();
            if (reference!=null) await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE mission_reference SET withdrawn=true,revision=revision+1 WHERE operation={b.Operation}
                AND local_id={b.LocalId} AND account={b.Account} AND entry={source} AND NOT withdrawn
                """,ct);
        }
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mission_reference(operation,local_id,account,entry,external_id,kind,revision,withdrawn,event_key)
            VALUES ({b.Operation},{b.LocalId},{b.Account},{Marker(source)},{external},'series-removed',1,true,{source.ToString()})
            ON CONFLICT DO NOTHING
            """,ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        foreach (var file in files)
        {
            await store.RemoveMissionFile(file.Key,ct);
            if (file.Item!=null) storage.RemoveMissionOriginal(file.Item);
        }
        if (scan) await store.RemoveMissionScans(b,source,ct);
        return Results.NoContent();
    }
}
