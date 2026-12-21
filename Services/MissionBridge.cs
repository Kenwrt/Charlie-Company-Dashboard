using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed record MissionDispatch(string EventId,string ExternalId,string CustomerId,string CustomerName,
    string Address,int Kind,string Number,DateTimeOffset? Appointment,string? OriginalEstimateId,string Status,
    DateTimeOffset SourceUpdated,string[]? OptionIds,string? AssignedEmployeeId,DateTimeOffset[]? AdditionalVisits,
    string[]? CrewIds,bool Deleted,string? CustomerPhone,string? CustomerEmail,DateTimeOffset? CreatedAt=null);

public sealed class MissionBinding
{
    public Guid Operation {get;set;}
    public Guid Organization {get;set;}
    public int LocalId {get;set;}
    public string Account {get;set;}="";
    public string Credential {get;set;}="";
    public string WebhookSecret {get;set;}="";
    public DateTimeOffset? CameraStart {get;set;}
    public bool ProjectsOnly {get;set;}
    public bool ImportPhotos {get;set;}
    public bool Publish {get;set;}
    public bool Viewing {get;set;}
    public bool Extended {get;set;}
    public Dictionary<string,string> Employees {get;set;}=[];
    public Dictionary<string,string> Viewers {get;set;}=[];
}

internal sealed class TrenchSignalException(System.Net.HttpStatusCode status)
    : HttpRequestException("Trench did not accept the notification.", null, status);

public sealed class MissionBridge(IConfiguration config,IDbContextFactory<ApplicationDbContext> factory,
    IHttpClientFactory clients,ILogger<MissionBridge> log)
{
    public MissionBinding? Binding(int localId)
    {
        if (!config.GetValue<bool>("Mission:Enabled")) return null;
        var all=config.GetSection("Mission:Bindings").Get<MissionBinding[]>() ?? [];
        if (all.Count(x=>x.LocalId==localId)!=1) return null;
        var b=all.Single(x=>x.LocalId==localId);
        return b.LocalId>0 && b.Operation!=Guid.Empty && b.Organization!=Guid.Empty &&
            !string.IsNullOrWhiteSpace(b.Account) && b.Credential.Length>=32 &&
            all.Count(x=>x.Operation==b.Operation || x.Credential==b.Credential || x.Account==b.Account || (b.WebhookSecret.Length>0 && x.WebhookSecret==b.WebhookSecret))==1 ? b : null;
    }

    public async Task<MissionBinding?> Active(Guid operation,CancellationToken ct)
    {
        if (!config.GetValue<bool>("Mission:Enabled")) return null;
        var selected=config.GetSection("Mission:Bindings").Get<MissionBinding[]>()?.FirstOrDefault(x=>x.Operation==operation);
        if (selected==null || Binding(selected.LocalId) is not { } b || b.Operation!=operation) return null;
        await using var db=await factory.CreateDbContextAsync(ct);
        return await db.LocalOperations.AnyAsync(x=>x.Id==b.LocalId && x.IsActive,ct) ? b : null;
    }

    public async Task<(MissionBinding Binding,string User)> ViewerAsync(int localId,ClaimsPrincipal principal,CancellationToken ct)
    {
        if (principal.Identity?.IsAuthenticated!=true) throw new UnauthorizedAccessException();
        var id=principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
        if (Binding(localId) is not {Viewing:true,Publish:true} b ||
            !b.Viewers.TryGetValue(id,out var user) || string.IsNullOrWhiteSpace(user) ||
            await Active(b.Operation,ct)==null)
            throw new UnauthorizedAccessException();
        await using var db=await factory.CreateDbContextAsync(ct);
        var roles=await (from r in db.Roles join u in db.UserRoles on r.Id equals u.RoleId
            where u.UserId==id select r.Name).ToArrayAsync(ct);
        if (!roles.Any(r=>r!=null && ApplicationRoles.All.Contains(r)) ||
            ((!roles.Contains(ApplicationRoles.Administrator) || roles.Contains(ApplicationRoles.OperationsManager)) &&
             !await db.UserLocalOperations.AnyAsync(x=>x.LocalOperationId==localId && x.UserId==id,ct)) ||
            !await db.Users.AnyAsync(x=>x.Id==id && x.EmailConfirmed && !x.MustChangePassword &&
                (x.LockoutEnd==null || x.LockoutEnd<=DateTimeOffset.UtcNow),ct)) throw new UnauthorizedAccessException();
        return (b,user);
    }

    public async Task<string> ExchangeAsync(MissionBinding b,string user,string oneTime,CancellationToken ct)
    {
        var proof=Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(b.Credential),
            Encoding.UTF8.GetBytes($"pair.{b.Operation:D}.{user}.{oneTime}")));
        using var client=Client();
        using var response=await client.PostAsJsonAsync($"api/v1/mission/operations/{b.Operation:D}/pair",new {Code=oneTime,User=user,Proof=proof},ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<string>(ct) ?? throw new InvalidDataException();
    }

    public HttpClient Client()
    {
        if (!Uri.TryCreate(config["Mission:Origin"],UriKind.Absolute,out var uri) || uri.Scheme!="https" ||
            uri.AbsolutePath!="/" || uri.UserInfo!="" || uri.Query!="" || uri.Fragment!="") throw new InvalidOperationException();
        var client=clients.CreateClient("MissionViewer");
        client.BaseAddress=uri;
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CharlieCompanyDashboard/1.0 (Trench integration)");
        return client;
    }

    public async Task StoreAsync(MissionBinding b,IEnumerable<MissionDispatch?> rows,CancellationToken ct,bool notify=true)
    {
        if (await Active(b.Operation,ct)==null) return;
        await using var db=await factory.CreateDbContextAsync(ct);
        int changed=0;
        // Deduplicate before batching. Absence never means removal.
        var snapshot=rows.OfType<MissionDispatch>().GroupBy(x=>(x.Kind,x.ExternalId))
            .Select(group=>group.OrderByDescending(x=>x.SourceUpdated).First()).OrderBy(x=>x.Kind);
        foreach (var batch in snapshot.Chunk(250))
        {
            var json=JsonSerializer.Serialize(batch);
            changed+=await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mission_dispatch(operation,local_id,account,kind,external_id,version,payload)
                SELECT {b.Operation},{b.LocalId},{b.Account},(r->>'Kind')::int,r->>'ExternalId',(r->>'SourceUpdated')::timestamptz,r
                FROM jsonb_array_elements({json}::jsonb) r
                ON CONFLICT(operation,local_id,account,kind,external_id) DO UPDATE
                SET version=excluded.version,payload=excluded.payload
                WHERE excluded.version>mission_dispatch.version OR
                    (excluded.version=mission_dispatch.version AND mission_dispatch.payload->>'CreatedAt' IS NULL
                     AND excluded.payload->>'CreatedAt' IS NOT NULL)
                """,ct);
        }
        if (changed==0) return;
        log.LogInformation("Mission schedule updated {Count} records for {Operation}",changed,b.Operation);
        if (notify) await SignalAsync(b,"refresh",ct);
    }

    static HttpRequestMessage SignedRequest(MissionBinding b,string action,Guid id,HttpMethod method)
    {
        var stamp=DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        var request=new HttpRequestMessage(method,$"api/v1/mission/operations/{b.Operation:D}/{action}/{id:D}");
        request.Headers.Add("X-Mission-Time",stamp);
        request.Headers.Add("X-Mission-Signature",Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(b.WebhookSecret),
            Encoding.UTF8.GetBytes($"{action}.{b.Operation:D}.{id:D}.{stamp}"))));
        return request;
    }

    internal async Task<TrenchSyncStatus> StatusAsync(MissionBinding b,CancellationToken ct)
    {
        using var client=Client();
        using var request=SignedRequest(b,"status",Guid.NewGuid(),HttpMethod.Get);
        using var response=await client.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        var status=await response.Content.ReadFromJsonAsync<TrenchSyncStatus>(ct);
        if (status==null || status.Operation!=b.Operation || status.Errors==null || string.IsNullOrWhiteSpace(status.State))
            throw new InvalidDataException();
        return status;
    }

    public async Task SignalAsync(MissionBinding b,string action,CancellationToken ct)
    {
        if (action is not ("resync" or "refresh")) throw new InvalidOperationException();
        if (b.WebhookSecret.Length<32)
        {
            if (action=="resync") throw new InvalidOperationException();
            return;
        }
        var id=Guid.NewGuid();
        using var client=Client();
        // Reuse the event ID so a busy operation can accept the same request exactly once.
        for (var attempt=0; ; attempt++)
        {
            using var request=SignedRequest(b,action,id,HttpMethod.Post);
            using var response=await client.SendAsync(request,ct);
            if (response.StatusCode==System.Net.HttpStatusCode.Accepted) return;
            if (response.StatusCode!=System.Net.HttpStatusCode.TooManyRequests || attempt>=3)
                throw new TrenchSignalException(response.StatusCode);
            var delay=response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 << attempt);
            if (delay>TimeSpan.FromSeconds(30)) throw new TrenchSignalException(response.StatusCode);
            await Task.Delay(delay,ct);
        }
    }

    public async Task<string[]> Employees(MissionBinding b,CancellationToken ct)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        var now=DateTimeOffset.UtcNow;
        var users=await db.UserLocalOperations.Where(m=>m.LocalOperationId==b.LocalId && m.LocalOperation.IsActive &&
            m.User.EmailConfirmed && !m.User.MustChangePassword && (m.User.LockoutEnd==null || m.User.LockoutEnd<=now))
            .Select(m=>m.UserId).ToListAsync(ct);
        return b.Employees.Where(pair=>users.Contains(pair.Value) && !string.IsNullOrWhiteSpace(pair.Key))
            .Select(pair=>pair.Key).Order(StringComparer.Ordinal).ToArray();
    }
}
