using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class MissionStudio
{
    sealed record Movie(Guid Id,string ExternalId,int WorkKind,DateTimeOffset Created,int Revision,string Format);
    sealed record Brief(Guid Key,Guid SourceId,string ExternalId,int WorkKind,DateTimeOffset Created,
        bool Revision,int Number,string Notes,bool Consent);
    sealed record Session(Brief Brief,string Asset,string? Job=null,string? Output=null,bool Failed=false);

    static bool Unpack<T>(HttpContext http,out T? item,out byte[] data) where T:class
    {
        var body=(byte[])http.Items[typeof(MissionWindow)]!;
        item=null;
        data=[];
        var length=BinaryPrimitives.ReadInt32BigEndian(body);
        if (length is <1 or >32768 || length+4>body.Length) return false;
        try { item=JsonSerializer.Deserialize<T>(body.AsSpan(4,length),JsonSerializerOptions.Web); }
        catch (JsonException) { return false; }
        data=body[(length+4)..];
        return item!=null;
    }

    public static async Task<IResult> Video(HttpContext http,ApplicationDbContext db,EstimateMediaStorage storage,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        if (!Unpack<Movie>(http,out var movie,out var data) || movie==null || movie.Revision<0 ||
            data.Length is <32 or >67108864 || !(movie.Format=="mp4" && data.AsSpan(4,4).SequenceEqual("ftyp"u8) ||
            movie.Format=="webm" && data.AsSpan(0,4).SequenceEqual(new byte[]{26,69,223,163}))) return Results.BadRequest();
        var media=new MediaBytes(data,"video/"+movie.Format,movie.Format);
        return await MissionFiles.Store(db,b,storage,movie.Id,movie.ExternalId,movie.WorkKind,movie.Created,"video",media,ct)
            ? Results.Ok() : Results.Conflict();
    }

    public static async Task<IResult> Advance(HttpContext http,ApplicationDbContext db,EstimateMediaStorage storage,
        DeckPreviewGateway gateway,IDataProtectionProvider protection,DocumentObjectStore archive,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        if (!b.Publish || !gateway.Enabled || !archive.IsConfigured) return Results.StatusCode(503);
        if (!Unpack<Brief>(http,out var input,out var data) || input==null || input.Key==Guid.Empty ||
            input.SourceId==Guid.Empty || input.WorkKind is not (0 or 1) || input.Number<1 || !input.Consent ||
            input.Notes?.Trim() is not {Length:>=10 and <=4000} || data.Length>8388608) return Results.BadRequest();
        if (await MissionFiles.Project(db,b,input.ExternalId,input.WorkKind,ct)==null) return Results.Conflict();
        var key=input.Key;
        var protector=protection.CreateProtector("MissionStudio.v1",b.Operation.ToString("N"),b.Account,key.ToString("N"));
        var serialized=await db.Database.SqlQuery<string>($"""
            SELECT event_key AS "Value" FROM mission_reference WHERE operation={b.Operation} AND local_id={b.LocalId}
            AND account={b.Account} AND entry={key} AND kind='studio' AND external_id={input.ExternalId} AND NOT withdrawn
            """).SingleOrDefaultAsync(ct);
        if (serialized==null)
        {
            if (data.Length<4 || data[0]!=255 || data[1]!=216 || data[^2]!=255 || data[^1]!=217) return Results.BadRequest();
            if (!input.Revision)
            {
                if (!await MissionFiles.Store(db,b,storage,input.SourceId,input.ExternalId,input.WorkKind,input.Created,
                    "photo",new MediaBytes(data,"image/jpeg","jpg"),ct)) return Results.Conflict();
            }
            else
            {
                var prior=MissionFiles.IndexId($"file/design/{input.SourceId:N}/");
                var row=await MissionFiles.Rows(db,b).SingleOrDefaultAsync(x=>x.Id==prior && x.External==input.ExternalId,ct);
                if (row==null || MissionFiles.Parse(row).WorkKind!=input.WorkKind) return Results.Conflict();
            }
            using var stream=new MemoryStream(data,false);
            var asset=await gateway.UploadAsync(stream,"image/jpeg");
            var body=protector.Protect(JsonSerializer.Serialize(new Session(input,asset)));
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mission_reference(operation,local_id,account,entry,external_id,kind,revision,withdrawn,event_key)
                VALUES ({b.Operation},{b.LocalId},{b.Account},{key},{input.ExternalId},'studio',1,false,{body})
                ON CONFLICT DO NOTHING
                """,ct);
            return Results.Accepted();
        }
        var state=JsonSerializer.Deserialize<Session>(protector.Unprotect(serialized))!;
        if (state.Brief!=input) return Results.Conflict();
        if (state.Failed) return Results.UnprocessableEntity();
        if (state.Output==null)
        {
            try
            {
                var job=state.Job==null
                    ? await gateway.SubmitAsync(key,JsonSerializer.Serialize(new DeckPreviewGateway.Submission(
                        state.Asset,input.Notes,true,$"Mission consent {key:N}"),JsonSerializerOptions.Web))
                    : await gateway.PollAsync(state.Job,false);
                if (state.Job!=null && state.Job!=job.Id) return Results.Conflict();
                state=state with {Job=job.Id,Failed=job.State is "Failed" or "Cancelled" or "NeedsReview",
                    Output=job.State=="Succeeded" ? job.OutputObjectId : null};
            }
            catch (DeckPreviewGateway.Rejection ex) when (ex.Definite) { state=state with {Failed=true}; }
            var updated=protector.Protect(JsonSerializer.Serialize(state));
            if (await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE mission_reference SET event_key={updated},revision=revision+1,received=now()
                WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account} AND entry={key}
                AND kind='studio' AND event_key={serialized} AND NOT withdrawn
                """,ct)!=1) return Results.Accepted();
            if (state.Failed) return Results.UnprocessableEntity();
            if (state.Output==null) return Results.Accepted();
        }
        var outputId=MissionFiles.IndexId($"file/design/{key:N}/");
        var priorResult=await MissionFiles.Rows(db,b).SingleOrDefaultAsync(x=>x.Id==outputId && x.External==input.ExternalId,ct);
        if (priorResult!=null)
        {
            var saved=MissionFiles.Parse(priorResult);
            if (saved.WorkKind!=input.WorkKind || saved.Kind!="design" || saved.State=="Removed") return Results.Conflict();
            var file=await archive.GetAsync(saved.Key,ct);
            http.Response.RegisterForDispose(file);
            return Results.Stream(file.ResponseStream,"image/png");
        }
        var result=await gateway.OutputAsync(state.Output);
        if (!await MissionFiles.Store(db,b,storage,key,input.ExternalId,input.WorkKind,DateTimeOffset.UtcNow,
            "design",new MediaBytes(result,"image/png","png"),ct)) return Results.Conflict();
        return Results.File(result,"image/png");
    }
}
