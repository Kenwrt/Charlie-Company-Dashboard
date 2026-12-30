using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Endpoints;

public static class MissionEndpoints
{
    sealed record Reference(Guid EntryId,string ExternalTicketId,string IdempotencyKey,string Kind,int Revision,bool Withdrawn);
    public static void MapMissionEndpoints(this WebApplication app)
    {
        if (!app.Configuration.GetValue<bool>("Mission:Enabled")) return;
        var group=app.MapGroup("/api/v1/mission/operations");
        group.AddEndpointFilter(async (context,next)=>
        {
            var http=context.HttpContext;
            var req=http.Request;
            var ct=http.RequestAborted;
            http.Response.Headers.CacheControl="private, no-store";
            var bridge=http.RequestServices.GetRequiredService<MissionBridge>();
            var db=http.RequestServices.GetRequiredService<ApplicationDbContext>();
            if (!Guid.TryParse(req.RouteValues["operation"]?.ToString() ?? req.Headers["X-Mission-Operation"].ToString(),out var operation)) return Results.NotFound();
            if (!req.IsHttps || await bridge.Active(operation,ct) is not { } b) return Results.NotFound();
            var stamp=req.Headers["X-Mission-Time"].ToString();
            var nonce=req.Headers["X-Mission-Nonce"].ToString();
            var auth=req.Headers.Authorization.ToString();
            if (!Guid.TryParseExact(nonce,"D",out var id) || !long.TryParse(stamp,out var time) ||
                Math.Abs((decimal)time-DateTimeOffset.UtcNow.ToUnixTimeSeconds())>300 ||
                !auth.StartsWith("Bearer ",StringComparison.Ordinal) || auth.Length!=71 || !auth[7..].All(Uri.IsHexDigit))
                return Results.Unauthorized();
            byte[] body=[];
            var scan=HttpMethods.IsPost(req.Method) && req.Path.Value!.TrimEnd('/').EndsWith("/scan-pdfs",StringComparison.OrdinalIgnoreCase);
            var binary=HttpMethods.IsPost(req.Method) && (req.Path.Value!.EndsWith("/estimator-video",StringComparison.OrdinalIgnoreCase) ||
                req.Path.Value!.EndsWith("/studio",StringComparison.OrdinalIgnoreCase));
            if (binary && (!b.Publish || req.ContentLength is not (>=5 and <=67141636) ||
                req.ContentType!="application/octet-stream")) return Results.BadRequest();
            if ((scan || binary) && http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly:false } limit)
                limit.MaxRequestBodySize=binary ? 67141636 : 67108864;
            if (scan && (!b.Publish || req.ContentLength is not (>=5 and <=67108864) ||
                req.ContentType!="application/octet-stream")) return Results.BadRequest();
            var image=HttpMethods.IsPost(req.Method) && req.Path.Value!.EndsWith("/estimator-photo",StringComparison.OrdinalIgnoreCase);
            if (image && (!b.Publish || req.ContentLength is not (>=1 and <=23000000) || !req.HasJsonContentType()))
                return Results.BadRequest();
            if (!scan && !binary && !image && HttpMethods.IsPost(req.Method))
            {
                if (req.ContentLength is not (>=1 and <=4096) || !req.HasJsonContentType()) return Results.BadRequest();
                body=new byte[(int)req.ContentLength.Value];
                await req.Body.ReadExactlyAsync(body,ct);
            }
            var digest=image || scan || binary ? req.Headers["X-Mission-Digest"].ToString() : Convert.ToHexString(SHA256.HashData(body));
            if (digest.Length!=64 || !digest.All(Uri.IsHexDigit)) return Results.BadRequest();
            var message=$"{req.Method}\n{req.PathBase}{req.Path}{req.QueryString}\n{b.Organization:D}\n{b.Account}\n{stamp}\n{nonce}\n{digest}";
            var signature=HMACSHA256.HashData(Encoding.UTF8.GetBytes(b.Credential),Encoding.UTF8.GetBytes(message));
            if (!CryptographicOperations.FixedTimeEquals(signature,Convert.FromHexString(auth[7..]))) return Results.Unauthorized();
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mission_nonce(operation,nonce) VALUES ({operation},{id}) ON CONFLICT DO NOTHING
                """,ct)!=1) return Results.Conflict();
            await db.Database.ExecuteSqlRawAsync("DELETE FROM mission_nonce WHERE received < now() - interval '15 minutes'",ct);
            if (image || scan || binary)
            {
                body=new byte[(int)req.ContentLength!.Value];
                await req.Body.ReadExactlyAsync(body,ct);
                if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(body),Convert.FromHexString(digest)))
                    return Results.Unauthorized();
            }
            http.Items[typeof(MissionBinding)]=b;
            http.Items[typeof(Reference)]=body;
            http.Items[typeof(MissionWindow)]=body;
            var result=await next(context);
            app.Logger.LogInformation("Mission service {Route} operation {Operation} request {Nonce} status {Status}",
                (http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText,operation,id,(result as IStatusCodeHttpResult)?.StatusCode ?? 200);
            return result;
        });
        group.MapGet("",async (HttpContext http,MissionBridge bridge,CancellationToken ct)=>
        {
            var b=Bound(http);
            return Results.Ok(new[]{new {b.Operation,b.Organization,b.Account,Employees=await bridge.Employees(b,ct)}});
        });
        group.MapGet("/{operation:guid}/employees",async (HttpContext http,MissionBridge bridge,CancellationToken ct)=>
            Results.Ok(await bridge.Employees(Bound(http),ct)));
        group.MapGet("/{operation:guid}/recent",async (HttpContext http,ApplicationDbContext db,CancellationToken ct)=>
            Results.Ok(await MissionWindow.Keys(db,Bound(http),ct)));
        group.MapPost("/{operation:guid}/project-photos",DashboardPhotoSource.Project);
        group.MapPost("/{operation:guid}/customer-projects",MissionWindow.Projects);
        group.MapPost("/{operation:guid}/customer-search",MissionWindow.Search);
        group.MapGet("/{operation:guid}/changes",async (HttpContext http,string? cursor,ApplicationDbContext db,CancellationToken ct)=>
        {
            var b=Bound(http);
            if (b.ImportPhotos && cursor?.StartsWith("photos:",StringComparison.Ordinal)==true &&
                int.TryParse(cursor[7..],out var photoId) && photoId>=0)
                return await DashboardPhotoSource.Page(db,b,photoId,ct);
            long after=0;
            if (!string.IsNullOrEmpty(cursor) && (!long.TryParse(cursor,out after) || after<0)) return Results.BadRequest();
            var rows=await MissionWindow.Rows(db,b).Where(r=>r.Seq>after)
                .OrderBy(r=>r.Seq).Take(101).ToListAsync(ct);
            return Results.Ok(new {Items=rows.Take(100).Select(x=>JsonSerializer.Deserialize<MissionDispatch>(x.Payload)),
                Next=rows.Count>100 ? rows[99].Seq.ToString(System.Globalization.CultureInfo.InvariantCulture) : b.ImportPhotos ? "photos:0" : null});
        });
        group.MapGet("/{operation:guid}/photos/{id:int}",async (HttpContext http,int id,ApplicationDbContext db,DashboardPhotoSource source,CancellationToken ct)=>
        {
            var file=await source.Read(db,Bound(http),id,ct);
            if (file==null) return Results.NotFound();
            http.Response.Headers["X-Content-Type-Options"]="nosniff";
            return Results.Bytes(file.Bytes,file.ContentType);
        });
        group.MapPost("/{operation:guid}/remove-series-file",MissionRemoval.Receive);
        group.MapPost("/{operation:guid}/estimator-photo",async (HttpContext http,ApplicationDbContext db,
            EstimateMediaProvider provider,EstimateMediaStorage storage,CancellationToken ct)=>
        {
            MissionPicture? picture;
            try { picture=JsonSerializer.Deserialize<MissionPicture>((byte[])http.Items[typeof(Reference)]!,JsonSerializerOptions.Web); }
            catch (JsonException) { return Results.BadRequest(); }
            if (picture==null) return Results.BadRequest();
            return await EstimatorGallery.Receive(db,Bound(http),provider,storage,picture,ct);
        });
        group.MapGet("/{operation:guid}/studio",(HttpContext http,DeckPreviewGateway gateway,DocumentObjectStore store)=>
            Results.Ok(Bound(http).Publish && gateway.Enabled && store.IsConfigured));
        group.MapPost("/{operation:guid}/studio",MissionStudio.Advance);
        group.MapPost("/{operation:guid}/estimator-video",MissionStudio.Video)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(67141636));
        group.MapGet("/{operation:guid}/scan-pdfs",MissionScans.Index);
        group.MapPost("/{operation:guid}/scan-pdfs", (HttpContext http,ApplicationDbContext db,
            DocumentObjectStore store,EstimateMediaStorage storage,CancellationToken ct) =>
            MissionScans.Receive(db,Bound(http),store,storage,(byte[])http.Items[typeof(Reference)]!,ct))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(67108864));
        app.MapGet("/trench/files/{localId:int}/{id:guid}",MissionFiles.Download)
            .RequireAuthorization(policy=>policy.RequireRole(ApplicationRoles.Administrator,ApplicationRoles.OperationsManager,ApplicationRoles.LocalOperator));
        app.MapGet("/trench/scans/{localId:int}/{id:guid}",MissionScans.Download)
            .RequireAuthorization(policy=>policy.RequireRole(ApplicationRoles.Administrator,ApplicationRoles.OperationsManager,ApplicationRoles.LocalOperator));
        group.MapPost("/{operation:guid}/documentation",Publish);
    }

    static MissionBinding Bound(HttpContext http)=>(MissionBinding)http.Items[typeof(MissionBinding)]!;
    static async Task<IResult> Publish(HttpContext http,ApplicationDbContext db,CancellationToken ct)
    {
        var b=Bound(http);
        if (!b.Publish) return Results.NotFound();
        Reference? r;
        try { r=JsonSerializer.Deserialize<Reference>((byte[])http.Items[typeof(Reference)]!,JsonSerializerOptions.Web); }
        catch (JsonException) { return Results.BadRequest(); }
        if (r==null || r.EntryId==Guid.Empty || r.Revision<0 || string.IsNullOrWhiteSpace(r.ExternalTicketId) ||
            r.ExternalTicketId.Length>160 || r.Kind is not ("photo" or "video" or "note" or "withdraw") ||
            r.Withdrawn!=(r.Kind=="withdraw") || r.Kind is "video" or "note" && !b.Extended ||
            r.IdempotencyKey!=http.Request.Headers["Idempotency-Key"].ToString() ||
            !(r.IdempotencyKey==$"{r.EntryId:N}-{r.Revision}-{r.Kind}" ||
              r is {Revision:0,Withdrawn:false} && r.IdempotencyKey==r.EntryId.ToString("N"))) return Results.BadRequest();
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mission_reference(operation,local_id,account,entry,external_id,kind,revision,withdrawn,event_key)
            SELECT {b.Operation},{b.LocalId},{b.Account},{r.EntryId},{r.ExternalTicketId},{r.Kind},{r.Revision},{r.Withdrawn},{r.IdempotencyKey}
            WHERE EXISTS (SELECT 1 FROM mission_dispatch WHERE operation={b.Operation} AND local_id={b.LocalId}
                AND account={b.Account} AND external_id={r.ExternalTicketId} AND ({r.Withdrawn} OR payload->>'Deleted'='false'))
            ON CONFLICT(operation,local_id,account,entry) DO UPDATE SET revision=excluded.revision,
                kind=excluded.kind,withdrawn=excluded.withdrawn,event_key=excluded.event_key,received=now()
            WHERE mission_reference.kind IN ('photo','video','note','withdraw') AND mission_reference.external_id=excluded.external_id AND
                (excluded.revision>mission_reference.revision OR (excluded.revision=mission_reference.revision
                AND (excluded.withdrawn OR mission_reference.event_key=excluded.event_key)))
            """,ct);
        return count==1 ? Results.Accepted() : Results.Conflict();
    }
}
