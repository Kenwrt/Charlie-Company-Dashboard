using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record Worker(long Id,int Operation,string Name,string Kind,string Trade,bool Active,int Revision);
internal sealed record WorkerEvent(string Action,DateTimeOffset Recorded);
internal sealed record CrewMember(long Id,long Worker,string Name,string Duty,DateTimeOffset Assigned,DateTimeOffset? Ended);
internal sealed record Crew(FileTarget Job,List<Worker> Available,List<CrewMember> Members);
internal sealed class WorkforceError(string message):Exception(message);

internal sealed class WorkforceService(IDbContextFactory<ApplicationDbContext> factory)
{
    internal static string Actor(ClaimsPrincipal user)=>user.FindFirstValue(ClaimTypes.NameIdentifier)??throw new UnauthorizedAccessException();

    // Recheck current roles and lockout even for long-lived Blazor circuits.
    internal async Task<LocalOperation[]> Operations(ClaimsPrincipal user,bool personnel=true)
    {
        if(user.Identity?.IsAuthenticated!=true)return [];
        var actor=Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        var roles=await (from u in db.Users join ur in db.UserRoles on u.Id equals ur.UserId
            join role in db.Roles on ur.RoleId equals role.Id
            where u.Id==actor && !u.MustChangePassword && (u.LockoutEnd==null || u.LockoutEnd<=DateTimeOffset.UtcNow)
            select role.Name).ToListAsync();
        bool Has(string role)=>user.IsInRole(role)&&roles.Contains(role);
        var admin=Has(ApplicationRoles.Administrator);
        if(!admin && (personnel || !Has(ApplicationRoles.LocalOperator)))return [];
        var all=admin && !roles.Contains(ApplicationRoles.OperationsManager) && !user.IsInRole(ApplicationRoles.OperationsManager);
        return await db.LocalOperations.AsNoTracking().Where(o=>o.IsActive &&
            (all || o.UserMemberships.Any(m=>m.UserId==actor))).OrderBy(o=>o.Name).ToArrayAsync();
    }

    private static IQueryable<Worker> People(ApplicationDbContext db,int[] ops) =>
        db.Database.SqlQuery<Worker>($"""
            SELECT id AS "Id",op AS "Operation",display_name AS "Name",kind AS "Kind",trade AS "Trade",
                active AS "Active",revision AS "Revision" FROM workforce_people WHERE op=ANY({ops})
            """);

    internal async Task<List<Worker>> Directory(ClaimsPrincipal user,int op)
    {
        if(!(await Operations(user)).Any(o=>o.Id==op))return [];
        await using var db=await factory.CreateDbContextAsync();
        return await People(db,[op]).OrderByDescending(w=>w.Active).ThenBy(w=>w.Name).ToListAsync();
    }

    internal async Task<Worker> Require(ClaimsPrincipal user,long id)
    {
        var ops=(await Operations(user)).Select(o=>o.Id).ToArray();
        await using var db=await factory.CreateDbContextAsync();
        return await People(db,ops).SingleOrDefaultAsync(w=>w.Id==id)??throw new UnauthorizedAccessException();
    }

    internal async Task<List<WorkerEvent>> History(ClaimsPrincipal user,long id)
    {
        await Require(user,id);
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<WorkerEvent>($"""
            SELECT action AS "Action",recorded AS "Recorded" FROM workforce_events
            WHERE worker={id} ORDER BY recorded DESC,id DESC LIMIT 30
            """).ToListAsync();
    }

    private static bool Valid(string value,int limit)=>!string.IsNullOrWhiteSpace(value) &&
        value.Length<=limit && !value.Any(char.IsControl) && value.Count(char.IsDigit)<9;

    internal async Task<long> Save(ClaimsPrincipal user,int op,long id,int revision,string name,string kind,string trade,bool active)
    {
        if(!(await Operations(user)).Any(o=>o.Id==op))throw new UnauthorizedAccessException();
        if(!Valid(name,120)||!Valid(trade,100)||kind is not ("Employee" or "Contractor"))
            throw new WorkforceError("Enter a display name, worker type and trade. Keep private identifiers in the protected profile.");
        var actor=Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        if(id==0)
        {
            var created=await db.Database.SqlQuery<long>($"""
                INSERT INTO workforce_people(op,display_name,kind,trade,changed_by)
                VALUES({op},{name.Trim()},{kind},{trade.Trim()},{actor}) RETURNING id AS "Value"
                """).ToListAsync();
            return created.Single();
        }
        await using var tx=await db.Database.BeginTransactionAsync();
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workforce_people SET display_name={name.Trim()},kind={kind},trade={trade.Trim()},active={active},
                changed_by={actor},changed_at=clock_timestamp(),revision=revision+1
            WHERE id={id} AND op={op} AND revision={revision}
            """)!=1)throw new WorkforceError("Worker unavailable or changed. Reload before saving.");
        if(!active && await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM workforce_assignments WHERE worker={id} AND ended IS NULL
            """).AnyAsync())throw new WorkforceError("End active job assignments before deactivating this worker.");
        await tx.CommitAsync();
        return id;
    }

    internal async Task<List<FileTarget>> Assignments(ClaimsPrincipal user,long worker)
    {
        await Require(user,worker);
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<FileTarget>($"""
            SELECT t.op AS "Operation",t.customer AS "Customer",t.kind AS "Kind",t.target AS "Target",t.label AS "Label"
            FROM workforce_assignments a JOIN record_file_targets t ON t.op=a.op AND t.customer=a.customer
                AND t.kind=CASE WHEN a.work IS NULL THEN 'job' ELSE 'work' END AND t.target=coalesce(a.work,a.job)
            WHERE a.worker={worker} AND a.ended IS NULL ORDER BY a.assigned DESC
            """).ToListAsync();
    }

    private async Task<FileTarget> Target(ClaimsPrincipal user,string kind,long id)
    {
        if(kind is not ("job" or "work"))throw new UnauthorizedAccessException();
        var ops=(await Operations(user,false)).Select(o=>o.Id).ToArray();
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<FileTarget>($"""
            SELECT op AS "Operation",customer AS "Customer",kind AS "Kind",target AS "Target",label AS "Label"
            FROM record_file_targets WHERE kind={kind} AND target={id} AND op=ANY({ops})
            """).SingleOrDefaultAsync()??throw new UnauthorizedAccessException();
    }

    internal async Task<Crew> Roster(ClaimsPrincipal user,string kind,long id)
    {
        var job=await Target(user,kind,id);
        await using var db=await factory.CreateDbContextAsync();
        var members=await db.Database.SqlQuery<CrewMember>($"""
            SELECT a.id AS "Id",a.worker AS "Worker",w.display_name AS "Name",a.duty AS "Duty",
                a.assigned AS "Assigned",a.ended AS "Ended"
            FROM workforce_assignments a JOIN workforce_people w ON w.id=a.worker AND w.op=a.op
            WHERE a.op={job.Operation} AND a.customer={job.Customer}
              AND (({kind}='work' AND a.work={id}) OR ({kind}='job' AND a.job={id}))
            ORDER BY a.ended NULLS FIRST,a.assigned DESC
            """).ToListAsync();
        var available=await People(db,[job.Operation]).Where(w=>w.Active).OrderBy(w=>w.Name).ToListAsync();
        available.RemoveAll(w=>members.Any(m=>m.Worker==w.Id && m.Ended==null));
        return new(job,available,members);
    }

    internal async Task Assign(ClaimsPrincipal user,string kind,long id,long worker,string duty)
    {
        var job=await Target(user,kind,id);
        if(!Valid(duty,100))throw new WorkforceError("Enter a job duty without private identifiers.");
        var actor=Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var locked=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM workforce_people WHERE op={job.Operation} AND id={worker} AND active FOR UPDATE
            """).ToListAsync();
        if(locked.Count!=1)throw new WorkforceError("Select an active worker in this operation.");
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH added AS (
                INSERT INTO workforce_assignments(op,worker,customer,work,job,duty,assigned_by)
                SELECT op,{worker},customer,CASE WHEN kind='work' THEN target END,
                    CASE WHEN kind='job' THEN target::integer END,{duty.Trim()},{actor}
                FROM record_file_targets WHERE kind={kind} AND target={id} AND op={job.Operation} AND customer={job.Customer}
                ON CONFLICT DO NOTHING RETURNING id)
            INSERT INTO workforce_events(worker,actor,action,assignment)
            SELECT {worker},{actor},'Assigned to job',id FROM added
            """)!=1)throw new WorkforceError("Job changed or worker already assigned. Refresh the roster.");
        await tx.CommitAsync();
    }

    internal async Task End(ClaimsPrincipal user,string kind,long id,long assignment)
    {
        var job=await Target(user,kind,id);
        var actor=Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var locked=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM workforce_assignments WHERE id={assignment} AND op={job.Operation}
                AND customer={job.Customer} AND (({kind}='work' AND work={id}) OR ({kind}='job' AND job={id})) FOR UPDATE
            """).ToListAsync();
        if(locked.Count!=1)throw new WorkforceError("Assignment unavailable.");
        if(await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM workforce_time WHERE assignment={assignment} AND voided_at IS NULL
                AND started IS NOT NULL AND finished IS NULL
            """).AnyAsync())throw new WorkforceError("Clock out before ending this assignment.");
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH closed AS (
                UPDATE workforce_assignments SET ended=clock_timestamp(),ended_by={actor}
                WHERE id={assignment} AND op={job.Operation} AND customer={job.Customer} AND ended IS NULL
                    AND (({kind}='work' AND work={id}) OR ({kind}='job' AND job={id}))
                RETURNING id,worker)
            INSERT INTO workforce_events(worker,actor,action,assignment)
            SELECT worker,{actor},'Ended assignment',id FROM closed
            """)!=1)throw new WorkforceError("Assignment is no longer available.");
        await tx.CommitAsync();
    }
}
