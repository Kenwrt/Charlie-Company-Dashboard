using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed record TrenchSyncStatus(Guid Operation,string State,DateTimeOffset? LastSuccess,
    int? Customers,int? Estimates,int? Jobs,int? Photos,string[] Errors);

public sealed class RecoveryQueue(AuthenticationStateProvider auth,IDbContextFactory<ApplicationDbContext> factory,MissionBridge bridge)
{
    async Task<string> Admin()
    {
        var principal=(await auth.GetAuthenticationStateAsync()).User;
        if (!principal.IsInRole(ApplicationRoles.Administrator)) throw new UnauthorizedAccessException();
        return principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new UnauthorizedAccessException();
    }
    public async Task<bool> Queue(int operation,string destination)
    {
        var actor=await Admin();
        if (destination is not ("Mission" or "CompanyCam") || bridge.Binding(operation) is not {} binding ||
            await bridge.Active(binding.Operation,default)==null) throw new InvalidOperationException();
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration_recovery(local_id,destination,actor)
            VALUES ({operation},{destination},{actor}) ON CONFLICT DO NOTHING
            """)==1;
    }
    public async Task<TrenchSyncStatus> SyncStatus(int localId,CancellationToken ct)
    {
        await Admin();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var token=timeout.Token;
        TrenchSyncStatus status;
        try
        {
            if (bridge.Binding(localId) is not { } binding || binding.WebhookSecret.Length<32 ||
                await bridge.Active(binding.Operation,token)==null)
                return new(Guid.Empty,"Not configured",null,null,null,null,null,[]);

            status=await bridge.StatusAsync(binding,token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var error=ex switch
            {
                HttpRequestException { StatusCode: { } code } => $"Status request failed (HTTP {(int)code}).",
                OperationCanceledException => "Trench status request timed out.",
                _ => "Unable to read Trench status. Check the operation connection."
            };
            status=new(Guid.Empty,"Unavailable",null,null,null,null,null,[error]);
        }
        try
        {
            await using var db=await factory.CreateDbContextAsync(ct);
            var latest=await db.Database.SqlQuery<Request>($"""
                SELECT id AS "Id",local_id AS "LocalId",destination AS "Destination",result AS "Result",requested AS "Requested"
                FROM integration_recovery WHERE local_id={localId} AND destination='Mission' ORDER BY id DESC LIMIT 1
                """).FirstOrDefaultAsync(ct);
            if (latest?.Result is "Queued" or "Running")
                status=status with { State=$"{status.State} (re-sync {latest.Result.ToLowerInvariant()})" };
            else if (latest!=null && (latest.Result.Contains("failed",StringComparison.OrdinalIgnoreCase) ||
                latest.Result.StartsWith("Recovery interrupted",StringComparison.Ordinal)))
                status=status with { Errors=[..status.Errors,$"Last re-sync request ({latest.Requested:u}) {latest.Result}"] };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            status=status with { Errors=[..status.Errors,"Re-sync history unavailable."] };
        }
        return status;
    }

    public sealed record Request(long Id,int LocalId,string Destination,string Result,DateTimeOffset Requested);
    public async Task<List<Request>> Recent(int operation)
    {
        await Admin();
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<Request>($"""
            SELECT id AS "Id",local_id AS "LocalId",destination AS "Destination",result AS "Result",requested AS "Requested"
            FROM integration_recovery WHERE local_id={operation} ORDER BY id DESC LIMIT 6
            """).ToListAsync();
    }
}

public sealed class RecoveryWorker(IServiceScopeFactory scopes,IConfiguration config,ILogger<RecoveryWorker> log):BackgroundService
{
    static int refresh=1;
    public static void Notify()=>Interlocked.Exchange(ref refresh,1);
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!config.GetValue<bool>("Mission:Enabled")) return;
        var next=DateTimeOffset.MinValue;
        var bootstrap=true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope=scopes.CreateAsyncScope();
                var services=scope.ServiceProvider;
                var bridge=services.GetRequiredService<MissionBridge>();
                var db=services.GetRequiredService<ApplicationDbContext>();
                var records=services.GetRequiredService<HousecallProDataService>();
                var pilot=services.GetRequiredService<EstimateMediaPilot>();
                if (bootstrap)
                {
                    foreach (var id in await db.LocalOperations.Where(x=>x.IsActive).Select(x=>x.Id).ToListAsync(ct))
                        if (bridge.Binding(id) is { } binding)
                            await db.Database.ExecuteSqlInterpolatedAsync($"""
                                INSERT INTO integration_recovery(local_id,destination,actor)
                                SELECT {id},'Mission','Initial operation connection'
                                WHERE NOT EXISTS(SELECT 1 FROM integration_recovery WHERE local_id={id} AND destination='Mission')
                                ON CONFLICT DO NOTHING
                                """,ct);
                    bootstrap=false;
                }
                var work=await db.Database.SqlQueryRaw<RecoveryQueue.Request>("""
                    UPDATE integration_recovery SET started=now(),result='Running'
                    WHERE id=(SELECT id FROM integration_recovery WHERE finished IS NULL AND
                      (started IS NULL OR started<now()-interval '2 hours') ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED)
                    RETURNING id AS "Id",local_id AS "LocalId",destination AS "Destination",result AS "Result",requested AS "Requested"
                    """).ToListAsync(ct);
                foreach (var task in work)
                {
                    string status;
                    try
                    {
                        var b=bridge.Binding(task.LocalId) ?? throw new InvalidOperationException();
                        if (await bridge.Active(b.Operation,ct)==null) throw new InvalidOperationException();
                        if (task.Destination=="Mission")
                        {
                            await records.RecoverMissionAsync(b,bridge,ct);
                            status="Trench accepted the re-sync. See Trench sync status for completion.";
                        }
                        else status=await pilot.RecoverAsync(b,services,ct);
                    }
                    catch (HttpRequestException e) when (task.Destination=="Mission" && !ct.IsCancellationRequested)
                    {
                        var stage=e is TrenchSignalException ? "Trench notification" : "Housecall Pro import";
                        var failure=e.StatusCode is { } code ? $"HTTP {(int)code}" : "connection error";
                        log.LogWarning("Recovery {Id} failed during {Stage} ({Failure})",task.Id,stage,failure);
                        status=$"{stage} failed ({failure}). Check the operation connection and retry.";
                    }
                    catch (Exception e) when (!ct.IsCancellationRequested)
                    {
                        log.LogWarning("Recovery {Id} requires attention ({Reason})",task.Id,e.GetType().Name);
                        status="Recovery interrupted. Review the operation connection and retry.";
                    }
                    await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE integration_recovery SET finished=now(), result={status} WHERE id={task.Id}",ct);
                }

                if (DateTimeOffset.UtcNow>=next && Interlocked.Exchange(ref refresh,0)==1)
                {
                    next=DateTimeOffset.UtcNow.AddMinutes(2);
                    foreach (var op in await db.LocalOperations.Where(x=>x.IsActive).Select(x=>x.Id).ToArrayAsync(ct))
                    {
                        if (bridge.Binding(op) is not {} b) continue;
                        try { await records.RecentMissionAsync(b,bridge,ct); }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        { log.LogWarning("Mission event deferred for {Id} ({Reason})",op,e.GetType().Name); }
                    }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            { log.LogWarning("Integration queue deferred ({Reason})",e.GetType().Name); }
            await Task.Delay(TimeSpan.FromSeconds(12),ct);
        }
    }
}
