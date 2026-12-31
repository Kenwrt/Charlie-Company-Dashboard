using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record WorkerDay(DateOnly Day,string Kind,long Target,string Label,string Attendance,
    long Minutes,long Approved,long Pending,decimal Cost);
internal sealed record LaborRate(long Id,DateOnly Effective,decimal Hourly);
internal sealed record TimeRow(long Id,long Assignment,long Worker,string Name,string Kind,DateOnly Day,string Zone,
    string Attendance,DateTimeOffset? Start,DateTimeOffset? Finish,int Break,int? Minutes,
    long? RateId,decimal? Hourly,decimal? Cost,bool Approved,bool Void,string? Reason)
{
    public bool Open=>!Void && Start!=null && Finish==null;
    public decimal? Estimate=>Hourly.HasValue && Minutes.HasValue
        ? JobTimeService.Calculate(Minutes.Value,Hourly.Value):null;
}
internal sealed record DirectCost(long Id,DateOnly Day,string Category,string Reference,decimal Amount,bool Void,string? Reason);
internal sealed record TimeSheet(Crew Crew,TimeZoneInfo Zone,DateOnly Today,bool Admin,List<TimeRow> Rows,
    List<DirectCost> Expenses,decimal? Value)
{
    public IEnumerable<TimeRow> Live=>Rows.Where(r=>!r.Void);
    public decimal Labor=>Live.Sum(r=>r.Cost??0);
    public decimal Direct=>Expenses.Where(x=>!x.Void).Sum(x=>x.Amount);
    public decimal Total=>Labor+Direct;
    public int Pending=>Live.Count(r=>r.Start!=null&&!r.Approved);
}

internal sealed class JobTimeService(IDbContextFactory<ApplicationDbContext> factory,WorkforceService staff,TimeProvider clock)
{
    internal static readonly string[] Categories=["Materials","Equipment","Permit","Other"];
    internal static decimal Calculate(int minutes,decimal hourly)=>decimal.Round(minutes*hourly/60m,2,MidpointRounding.AwayFromZero);
    internal static DateOnly Day(DateTimeOffset at,TimeZoneInfo zone)=>DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at,zone).DateTime);
    private static DateTimeOffset Instant(DateOnly day,TimeOnly time,TimeZoneInfo zone)
    {
        var local=day.ToDateTime(new TimeOnly(time.Hour,time.Minute));
        if(zone.IsInvalidTime(local)||zone.IsAmbiguousTime(local))
            throw new WorkforceError("This local time is skipped or repeated by daylight saving. Choose an unambiguous time.");
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(local,zone));
    }
    private DateTimeOffset Now()=>DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds()/60*60);
    private static void RequireAdmin(TimeSheet sheet)
    {
        if(!sheet.Admin)throw new UnauthorizedAccessException();
    }
    private static void Money(decimal value)
    {
        if(value==0 || value is < -999999999m or >999999999m || value!=decimal.Round(value,2))
            throw new WorkforceError("Enter a nonzero amount in dollars and cents.");
    }

    internal async Task<List<WorkerDay>> Month(ClaimsPrincipal user,long worker,DateOnly month)
    {
        var person=await staff.Require(user,worker);
        var first=new DateOnly(month.Year,month.Month,1);
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<WorkerDay>($"""
            SELECT t.workday AS "Day",j.kind AS "Kind",j.target AS "Target",j.label AS "Label",
                t.attendance AS "Attendance",coalesce(sum(t.minutes),0) AS "Minutes",
                coalesce(sum(t.minutes) FILTER (WHERE t.approved_at IS NOT NULL),0) AS "Approved",
                count(*) FILTER (WHERE t.started IS NOT NULL AND t.approved_at IS NULL) AS "Pending",
                coalesce(sum(t.cost),0) AS "Cost"
            FROM workforce_time t JOIN workforce_assignments a ON a.id=t.assignment
            JOIN record_file_targets j ON j.op=a.op AND j.customer=a.customer
                AND j.kind=CASE WHEN a.work IS NULL THEN 'job' ELSE 'work' END AND j.target=coalesce(a.work,a.job)
            WHERE t.worker={worker} AND a.op={person.Operation} AND t.voided_at IS NULL
                AND t.workday>={first} AND t.workday<{first.AddMonths(1)}
            GROUP BY t.workday,j.kind,j.target,j.label,t.attendance
            ORDER BY t.workday DESC,j.label
            """).ToListAsync();
    }

    internal async Task<List<LaborRate>> Rates(ClaimsPrincipal user,long worker)
    {
        await staff.Require(user,worker);
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<LaborRate>($"""
            SELECT id AS "Id",effective AS "Effective",hourly AS "Hourly"
            FROM workforce_rates WHERE worker={worker} ORDER BY effective DESC,id DESC
            """).ToListAsync();
    }

    internal async Task SetRate(ClaimsPrincipal user,long worker,DateOnly day,decimal hourly)
    {
        var w=await staff.Require(user,worker);
        Money(hourly);
        if(hourly<0 || day==default)throw new WorkforceError("Enter an effective date and positive hourly cost.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await LockWorker(db,w.Id);
        var actor=WorkforceService.Actor(user);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH saved AS (
                INSERT INTO workforce_rates(worker,effective,hourly,actor) VALUES({worker},{day},{hourly},{actor}) RETURNING id)
            INSERT INTO workforce_events(worker,actor,action)
            SELECT {worker},{actor},'Recorded cost rate #'||id FROM saved
            """);
        await tx.CommitAsync();
    }

    private static async Task LockWorker(ApplicationDbContext db,long worker)
    {
        await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM workforce_people WHERE id={worker} FOR UPDATE
            """).ToListAsync();
    }

    internal async Task<TimeSheet> Sheet(ClaimsPrincipal user,string kind,long id)
    {
        var crew=await staff.Roster(user,kind,id);
        var job=crew.Job;
        var op=(await staff.Operations(user,false)).Single(o=>o.Id==job.Operation);
        var admin=(await staff.Operations(user)).Any(o=>o.Id==op.Id);
        var zone=TimeZoneInfo.FindSystemTimeZoneById(op.TimeZone);
        await using var db=await factory.CreateDbContextAsync();
        var rows=await db.Database.SqlQuery<TimeRow>($"""
            SELECT t.id AS "Id",t.assignment AS "Assignment",t.worker AS "Worker",w.display_name AS "Name",
                t.worker_kind AS "Kind",t.workday AS "Day",t.zone AS "Zone",t.attendance AS "Attendance",
                t.started AS "Start",t.finished AS "Finish",t.break_minutes AS "Break",t.minutes AS "Minutes",
                r.id AS "RateId",r.hourly AS "Hourly",CASE WHEN {admin} THEN t.cost END AS "Cost",
                t.approved_at IS NOT NULL AS "Approved",t.voided_at IS NOT NULL AS "Void",CASE WHEN {admin} THEN t.reason END AS "Reason"
            FROM workforce_time t JOIN workforce_assignments a ON a.id=t.assignment
            JOIN workforce_people w ON w.id=t.worker
            LEFT JOIN LATERAL (
                SELECT id,hourly FROM workforce_rates WHERE worker=t.worker AND {admin}
                 AND ((t.approved_at IS NULL AND effective<=t.workday) OR id=t.rate_id)
                ORDER BY effective DESC,id DESC LIMIT 1
            ) r ON true
            WHERE a.op={op.Id} AND a.customer={job.Customer}
              AND (({kind}='work' AND a.work={id}) OR ({kind}='job' AND a.job={id}))
            ORDER BY t.workday DESC,t.started,t.id
            """).ToListAsync();
        List<DirectCost> expenses=[];
        decimal? value=null;
        if(admin)
        {
            expenses=await db.Database.SqlQuery<DirectCost>($"""
                SELECT id AS "Id",incurred AS "Day",category AS "Category",reference AS "Reference",
                    amount AS "Amount",voided_at IS NOT NULL AS "Void",reason AS "Reason"
                FROM workforce_expenses WHERE op={op.Id} AND customer={job.Customer}
                    AND (({kind}='work' AND work={id}) OR ({kind}='job' AND job={id}))
                ORDER BY incurred DESC,id DESC
                """).ToListAsync();
            value=kind=="work" ? await db.Database.SqlQuery<decimal>($"""
                SELECT current_total AS "Value" FROM centcom_contracts WHERE id={id} AND op={op.Id} AND customer={job.Customer}
                """).SingleAsync() : await db.HousecallProJobs.Where(x=>x.Id==id && x.LocalOperationId==op.Id &&
                    x.CustomerId==job.Customer).Select(x=>x.JobPrice).SingleAsync();
        }
        return new(crew,zone,Day(Now(),zone),admin,rows,expenses,value);
    }

    internal async Task Record(ClaimsPrincipal user,string kind,long id,long assignment,DateOnly date,
        string status,TimeOnly? start=null,TimeOnly? finish=null,int unpaid=0)
    {
        var sheet=await Sheet(user,kind,id);
        var member=sheet.Crew.Members.SingleOrDefault(m=>m.Id==assignment)??throw new WorkforceError("Select an assigned worker.");
        var zone=sheet.Zone;
        var now=Now();
        var punch=status=="Clock";
        if(punch)date=Day(now,zone);
        if(status is not ("Clock" or "Present" or "Absent" or "Excused") || date>sheet.Today ||
            date<Day(member.Assigned,zone) || (member.Ended.HasValue && (punch || date>Day(member.Ended.Value,zone))))
            throw new WorkforceError("Choose a date within this assignment through today.");
        DateTimeOffset? from=null,to=null;
        if(punch)from=now;
        if(status=="Present")
        {
            if(!start.HasValue || !finish.HasValue)throw new WorkforceError("Enter both start and finish times.");
            from=Instant(date,start.Value,zone);
            to=Instant(finish.Value==TimeOnly.MinValue?date.AddDays(1):date,finish.Value,zone);
            if(to>now || unpaid<0 || (to-from)!.Value.TotalMinutes<=unpaid)
                throw new WorkforceError("Finish must be after start, no later than now, with positive time after breaks.");
        }
        else if(unpaid!=0)throw new WorkforceError("Only completed shifts can include unpaid breaks.");

        var actor=WorkforceService.Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await LockWorker(db,member.Worker);
        var selected=await db.Database.SqlQuery<string>($"""
            SELECT w.kind AS "Value" FROM workforce_assignments a JOIN workforce_people w ON w.id=a.worker
            WHERE a.id={assignment} AND a.worker={member.Worker} AND a.customer={sheet.Crew.Job.Customer}
              AND (a.ended IS NULL OR ({!punch} AND (a.ended AT TIME ZONE {zone.Id})::date>={date}))
              AND (w.active OR a.ended IS NOT NULL) FOR UPDATE OF a
            """).ToListAsync();
        if(selected.Count!=1)throw new WorkforceError("Assignment changed. Refresh attendance.");
        var actual=punch?"Present":status;
        var conflicts=await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM workforce_time WHERE worker={member.Worker} AND voided_at IS NULL AND (
                (assignment={assignment} AND (attendance<>'Present' OR {actual}<>'Present')
                 AND (workday={date} OR (workday<{date} AND started IS NOT NULL AND finished IS NULL)))
                OR (attendance='Present' AND {actual}='Present' AND
                    tstzrange(started,finished,'[)') && tstzrange({from},{to},'[)')))
            """).AnyAsync();
        if(conflicts)throw new WorkforceError("This conflicts with attendance or an existing shift, possibly on another job.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_time(assignment,worker,worker_kind,workday,zone,attendance,started,finished,break_minutes,actor)
            VALUES({assignment},{member.Worker},{selected[0]},{date},{zone.Id},{actual},{from},{to},{unpaid},{actor})
            """);
        await tx.CommitAsync();
    }

    internal async Task ClockOut(ClaimsPrincipal user,string kind,long id,long entry,int unpaid)
    {
        var sheet=await Sheet(user,kind,id);
        var row=sheet.Rows.SingleOrDefault(t=>t.Id==entry&&t.Open)??throw new WorkforceError("Clock already closed.");
        var zone=TimeZoneInfo.FindSystemTimeZoneById(row.Zone);
        var now=Now();
        var today=Day(now,zone);
        var end=today==row.Day?now:Instant(row.Day.AddDays(1),TimeOnly.MinValue,zone);
        if(unpaid<0 || now<=row.Start || (end-row.Start!.Value).TotalMinutes<=unpaid || today>row.Day.AddDays(1) ||
            now-row.Start.Value>TimeSpan.FromHours(24))
            throw new WorkforceError("Allow at least one worked minute before clocking out. Longer than 24 hours requires an administrator correction.");
        var actor=WorkforceService.Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await LockWorker(db,row.Worker);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workforce_time SET finished={end},break_minutes={unpaid},closed_by={actor},closed_at=now()
            WHERE id={entry} AND finished IS NULL AND voided_at IS NULL
            """)!=1)throw new WorkforceError("Clock changed. Refresh attendance.");
        if(end<now)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO workforce_time(assignment,worker,worker_kind,workday,zone,attendance,started,finished,actor,closed_by,closed_at)
                VALUES({row.Assignment},{row.Worker},{row.Kind},{today},{row.Zone},'Present',{end},{now},{actor},{actor},now())
                """);
        }
        await tx.CommitAsync();
    }

    internal async Task Approve(ClaimsPrincipal user,string kind,long id,long entry,long? expectedRate,decimal? flat=null)
    {
        var sheet=await Sheet(user,kind,id);
        RequireAdmin(sheet);
        var row=sheet.Rows.SingleOrDefault(t=>t.Id==entry && !t.Void && !t.Approved && t.Finish!=null)
            ??throw new WorkforceError("Choose an unapproved completed shift.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await LockWorker(db,row.Worker);
        decimal amount;
        long? rate=null;
        if(flat.HasValue)
        {
            Money(flat.Value);
            if(row.Kind!="Contractor" || flat.Value<=0)throw new WorkforceError("Flat amounts require a contractor.");
            amount=flat.Value;
        }
        else
        {
            var rates=await Rates(user,row.Worker);
            var current=rates.FirstOrDefault(r=>r.Effective<=row.Day);
            if(current==null || current.Id!=expectedRate)throw new WorkforceError("Set or confirm the effective rate, then refresh this job.");
            rate=current.Id;
            amount=Calculate(row.Minutes!.Value,current.Hourly);
        }
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workforce_time SET approved_by={WorkforceService.Actor(user)},approved_at=now(),rate_id={rate},cost={amount}
            WHERE id={entry} AND approved_at IS NULL AND voided_at IS NULL
            """)!=1)throw new WorkforceError("Shift already changed. Refresh attendance.");
        await tx.CommitAsync();
    }

    internal async Task Expense(ClaimsPrincipal user,string kind,long id,DateOnly day,string category,string reference,decimal amount)
    {
        var sheet=await Sheet(user,kind,id);
        RequireAdmin(sheet);
        Money(amount);
        if(day==default || day>sheet.Today || !Categories.Contains(category) || string.IsNullOrWhiteSpace(reference)
            || reference.Length>120 || reference.Any(char.IsControl))throw new WorkforceError("Check the cost date, category and receipt reference.");
        var job=sheet.Crew.Job;
        await using var db=await factory.CreateDbContextAsync();
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_expenses(op,customer,work,job,incurred,category,reference,amount,actor)
            SELECT op,customer,CASE WHEN kind='work' THEN target END,CASE WHEN kind='job' THEN target::integer END,
                {day},{category},{reference.Trim()},{amount},{WorkforceService.Actor(user)}
            FROM record_file_targets WHERE kind={kind} AND target={id} AND op={job.Operation} AND customer={job.Customer}
            ON CONFLICT DO NOTHING
            """)!=1)throw new WorkforceError("Reference already used or job changed.");
    }

    internal async Task Void(ClaimsPrincipal user,string kind,long id,long entry,bool expense,string reason,bool expectedApproved)
    {
        var sheet=await Sheet(user,kind,id);
        RequireAdmin(sheet);
        if(reason.Trim().Length<5 || reason.Length>240 || reason.Any(char.IsControl))
            throw new WorkforceError("Enter a correction reason of 5 to 240 characters.");
        var actor=WorkforceService.Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        var changed=0;
        if(expense && sheet.Expenses.Any(e=>e.Id==entry&&!e.Void))
            changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE workforce_expenses SET voided_by={actor},voided_at=now(),reason={reason.Trim()}
                WHERE id={entry} AND voided_at IS NULL
                """);
        if(!expense && sheet.Rows.Any(t=>t.Id==entry&&!t.Void))
            changed=await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE workforce_time SET voided_by={actor},voided_at=now(),reason={reason.Trim()}
                WHERE id={entry} AND voided_at IS NULL AND (approved_at IS NOT NULL)={expectedApproved}
                """);
        if(changed!=1)throw new WorkforceError("Record changed. Refresh and review before correcting.");
    }
}
