using System.Buffers.Binary;
using System.Security.Claims;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using PdfSharp.Pdf.IO;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class MissionScans
{
    internal sealed record Scan(Guid Id,string ExternalId,string Kind,int Revision,string Version,bool Withdrawn,DateTimeOffset Received);
    sealed record Upload(Guid Id,string ExternalId,int WorkKind,bool Receipt,int Revision,string Version,int Pages);
    static string Type(int kind,bool receipt) => $"scan-{kind}-{(receipt ? "receipt" : "document")}";
    internal static string Key(MissionBinding b,Guid id,string version) => $"trench/scans/{b.Operation:N}/{b.LocalId}/{id:N}/{version}.pdf";

    static IQueryable<Scan> References(ApplicationDbContext db,MissionBinding b) => db.Database.SqlQuery<Scan>($"""
        SELECT entry AS "Id",external_id AS "ExternalId",kind AS "Kind",revision AS "Revision",
               event_key AS "Version",withdrawn AS "Withdrawn",received AS "Received"
        FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND kind IN ('scan-0-document','scan-1-document','scan-1-receipt')
        """);

    public static async Task<IResult> Index(HttpContext http,ApplicationDbContext db,DocumentObjectStore store,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        if (!b.Publish || !store.IsConfigured) return Results.NotFound();
        return Results.Ok(await References(db,b).Select(x=>new {x.Id,x.Revision,x.Version,x.Withdrawn}).ToArrayAsync(ct));
    }

    static async Task<bool> ActiveWork(ApplicationDbContext db,MissionBinding b,string externalId,int kind,CancellationToken ct) =>
        await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM mission_dispatch
            WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account} AND
                external_id={externalId} AND kind={kind} AND payload->>'Deleted'='false'
            """).AnyAsync(ct);

    public static async Task<IResult> Receive(ApplicationDbContext db,MissionBinding b,DocumentObjectStore store,EstimateMediaStorage storage,byte[] body,CancellationToken ct)
    {
        if (!b.Publish || !store.IsConfigured) return Results.NotFound();
        if (body.Length<5) return Results.BadRequest();
        var length=BinaryPrimitives.ReadInt32BigEndian(body);
        if (length is <1 or >8192 || body.Length<4+length) return Results.BadRequest();
        Upload? item;
        try { item=JsonSerializer.Deserialize<Upload>(body.AsSpan(4,length),JsonSerializerOptions.Web); }
        catch (JsonException) { return Results.BadRequest(); }
        if (item==null || item.Id==Guid.Empty || item.Revision<1 || item.WorkKind is not (0 or 1) ||
            item.Receipt && item.WorkKind!=1 || string.IsNullOrWhiteSpace(item.ExternalId) || item.ExternalId.Length>500 ||
            item.Version is not {Length:64} || !item.Version.All(Uri.IsHexDigit) || item.Pages<0) return Results.BadRequest();
        var offset=4+length;
        var withdrawn=item.Pages==0;
        if (withdrawn!=(body.Length==offset)) return Results.BadRequest();
        var kind=Type(item.WorkKind,item.Receipt);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({BitConverter.ToInt64(item.Id.ToByteArray())})",ct);
        if (await MissionRemoval.Deleted(db,b,item.Id,ct)) return Results.Conflict();
        var prior=await References(db,b).SingleOrDefaultAsync(x=>x.Id==item.Id,ct);
        if (prior!=null && (prior.ExternalId!=item.ExternalId || prior.Kind!=kind)) return Results.Conflict();
        if (prior!=null && prior.Revision==item.Revision && prior.Version==item.Version && prior.Withdrawn==withdrawn)
            return Results.Ok();
        if (item.Revision!=(prior?.Revision ?? 0)+1 || withdrawn && prior==null) return Results.Conflict();
        if (!withdrawn)
        {
            if (!await ActiveWork(db,b,item.ExternalId,item.WorkKind,ct)) return Results.Conflict();
            if (!body.AsSpan(offset).StartsWith("%PDF-"u8)) return Results.BadRequest();
            using var input=new MemoryStream(body,offset,body.Length-offset,false);
            try
            {
                using var pdf=PdfReader.Open(input,PdfDocumentOpenMode.Import);
                if (pdf.PageCount!=item.Pages) return Results.BadRequest();
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Results.BadRequest(); }
            using var content=new MemoryStream(body,offset,body.Length-offset,false);
            await store.PutAsync(Key(b,item.Id,item.Version),content,"application/pdf",ct);
        }
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mission_reference(operation,local_id,account,entry,external_id,kind,revision,withdrawn,event_key)
            VALUES ({b.Operation},{b.LocalId},{b.Account},{item.Id},{item.ExternalId},{kind},{item.Revision},{withdrawn},{item.Version})
            ON CONFLICT(operation,local_id,account,entry) DO UPDATE SET revision=excluded.revision,
                event_key=excluded.event_key,withdrawn=excluded.withdrawn,received=now()
            WHERE mission_reference.external_id=excluded.external_id AND mission_reference.kind=excluded.kind
              AND excluded.revision=mission_reference.revision+1
            """,ct);
        if (count!=1) return Results.Conflict();
        if (!item.Receipt && !await MissionFiles.Document(db,b,storage,item.Id,item.ExternalId,item.WorkKind,
            item.Version,withdrawn ? null : body[offset..],ct)) return Results.Conflict();
        await tx.CommitAsync(ct);
        return Results.Ok();
    }

    internal static async Task<bool> Receipts(ClaimsPrincipal user,IAuthorizationService auth) =>
        (user.IsInRole(ApplicationRoles.Administrator) || user.IsInRole(ApplicationRoles.LocalOperator)) &&
        (await auth.AuthorizeAsync(user,null,ApplicationRoles.FinanceDashboardPolicy)).Succeeded;

    internal static async Task<Scan[]> List(ApplicationDbContext db,MissionBinding b,string externalId,int kind,bool receipts,CancellationToken ct)
    {
        if (!b.Publish || !await ActiveWork(db,b,externalId,kind,ct)) return [];
        var document=Type(kind,false);
        var receipt=Type(kind,true);
        return await References(db,b).Where(x=>!x.Withdrawn && x.ExternalId==externalId &&
            (x.Kind==document || receipts && x.Kind==receipt)).OrderByDescending(x=>x.Received).ToArrayAsync(ct);
    }

    public static async Task<IResult> Download(int localId,Guid id,HttpContext http,ApplicationDbContext db,
        MissionBridge bridge,OperationAccessService access,IAuthorizationService auth,DocumentObjectStore store,CancellationToken ct)
    {
        http.Response.Headers.CacheControl="private, no-store";
        http.Response.Headers["X-Content-Type-Options"]="nosniff";
        if (!(await access.GetAccessibleOperationsAsync(http.User,ct)).Any(x=>x.Id==localId) ||
            bridge.Binding(localId) is not {Publish:true} b) return Results.NotFound();
        var row=await References(db,b).SingleOrDefaultAsync(x=>x.Id==id && !x.Withdrawn,ct);
        if (row==null || !await ActiveWork(db,b,row.ExternalId,row.Kind.StartsWith("scan-1-") ? 1 : 0,ct))
            return Results.NotFound();
        var receipt=row.Kind==Type(1,true);
        if (receipt && !await Receipts(http.User,auth)) return Results.NotFound();
        var file=await store.GetAsync(Key(b,id,row.Version),ct);
        http.Response.RegisterForDispose(file);
        return Results.Stream(file.ResponseStream,"application/pdf",receipt ? "receipt.pdf" : "document.pdf");
    }
}
