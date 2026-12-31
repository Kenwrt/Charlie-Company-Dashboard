using System.Globalization;
using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record Engagement(long Id,string? Account,string Title,string Basis,string? Compensation,string? Payroll);
internal sealed record AccountChoice(string Id,string Name);
internal sealed record Employment(Worker Worker,Engagement Current,List<AccountChoice> Accounts,bool HasTaxFile);

internal sealed class EngagementService(IDbContextFactory<ApplicationDbContext> factory,WorkforceService staff,
    IDataProtectionProvider keys)
{
    internal static readonly string[] Bases=["Hourly","Salary","Per job","Other"];

    private static IQueryable<AccountChoice> Choices(ApplicationDbContext db,int op)=>
        db.Users.AsNoTracking().Where(u=>u.LocalOperationMemberships.Any(m=>m.LocalOperationId==op)
            || db.UserRoles.Any(ur=>ur.UserId==u.Id && db.Roles.Any(r=>r.Id==ur.RoleId && r.Name==ApplicationRoles.Administrator)
                && !db.UserRoles.Any(x=>x.UserId==u.Id && db.Roles.Any(r=>r.Id==x.RoleId && r.Name==ApplicationRoles.OperationsManager))))
            .OrderBy(u=>u.UserName).Select(u=>new AccountChoice(u.Id,u.UserName??"Unspecified"));

    private static IQueryable<Engagement> Current(ApplicationDbContext db,Worker w)=>
        db.Database.SqlQuery<Engagement>($"""
            SELECT id AS "Id",account AS "Account",title AS "Title",basis AS "Basis",
                compensation AS "Compensation",payroll_ref AS "Payroll"
            FROM workforce_engagements WHERE op={w.Operation} AND worker={w.Id} AND replaced IS NULL
            """);

    internal async Task<Employment> Read(ClaimsPrincipal user,long id)
    {
        var w=await staff.Require(user,id);
        await using var db=await factory.CreateDbContextAsync();
        var row=await Current(db,w).SingleOrDefaultAsync()??new Engagement(0,null,"","Hourly",null,null);
        var accounts=await Choices(db,w.Operation).ToListAsync();
        var tax=await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM workforce_files WHERE worker={id} AND op={w.Operation}
                AND category='Tax form' AND verified IS NOT NULL
            """).AnyAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_events(worker,actor,action) VALUES({id},{WorkforceService.Actor(user)},'Viewed employment details')
            """);
        var protector=keys.CreateProtector($"CentCom.Employment.v1.{id}");
        return new(w,row with {
            Compensation=row.Compensation==null?null:protector.Unprotect(row.Compensation),
            Payroll=row.Payroll==null?null:protector.Unprotect(row.Payroll)
        },accounts,tax);
    }

    internal async Task Save(ClaimsPrincipal user,Worker expected,long previous,string? account,string title,
        string basis,decimal? amount,string payroll)
    {
        var w=await staff.Require(user,expected.Id);
        if(string.IsNullOrWhiteSpace(account))account=null;
        if(w!=expected || !Bases.Contains(basis) || string.IsNullOrWhiteSpace(title) || title.Length>100 ||
            title.Any(char.IsControl) || title.Count(char.IsDigit)>=9 || payroll.Length>60 ||
            payroll.Any(char.IsControl) || payroll.Count(char.IsDigit)==9 ||
            amount is <=0 or >99999999 || amount.HasValue && decimal.Round(amount.Value,2)!=amount)
            throw new WorkforceError("Review job title, pay basis, positive rate and payroll reference. Keep tax IDs in the private profile.");
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var locked=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM workforce_people WHERE id={w.Id} AND op={w.Operation} AND revision={w.Revision} FOR UPDATE
            """).ToListAsync();
        if(locked.Count!=1 || ((await Current(db,w).SingleOrDefaultAsync())?.Id??0)!=previous)
            throw new WorkforceError("Record changed. Reload before saving.");
        if(account!=null && !(await Choices(db,w.Operation).ToListAsync()).Any(c=>c.Id==account))
            throw new WorkforceError("Choose a login authorized for this operation.");
        if(previous!=0)await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE workforce_engagements SET replaced=now() WHERE worker={w.Id} AND id={previous} AND replaced IS NULL
            """);
        var protector=keys.CreateProtector($"CentCom.Employment.v1.{w.Id}");
        var rate=amount.HasValue?protector.Protect(amount.Value.ToString("0.00",CultureInfo.InvariantCulture)):null;
        var reference=string.IsNullOrWhiteSpace(payroll)?null:protector.Protect(payroll.Trim());
        var actor=WorkforceService.Actor(user);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_engagements(op,worker,account,title,basis,compensation,payroll_ref,actor)
            VALUES({w.Operation},{w.Id},{account},{title.Trim()},{basis},{rate},{reference},{actor})
            ON CONFLICT DO NOTHING
            """)!=1)throw new WorkforceError("Login already linked in this operation or record changed.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_events(worker,actor,action) VALUES({w.Id},{actor},'Updated employment and login link')
            """);
        await tx.CommitAsync();
    }
}
