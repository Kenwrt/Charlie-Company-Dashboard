using System.Security.Claims;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record ContractState(long Id,int Operation,long Customer,int Quote,int Version,Guid Proposal,
    string Recipient,string Snapshot,int LastNumber,Guid LastSigned,decimal Total);
internal sealed record ChangeHistory(ContractState Contract,List<ProposalRow> Orders);

internal sealed class ChangeOrders(IDbContextFactory<ApplicationDbContext> factory,RecordFileLibrary files,
    ProposalArchive archive,IConfiguration config)
{
    private static IQueryable<ContractState> Contracts(ApplicationDbContext db,long job) =>
        db.Database.SqlQuery<ContractState>($"""
            SELECT c.id AS "Id",c.op AS "Operation",c.customer AS "Customer",c.quote AS "Quote",
                c.version AS "Version",c.proposal AS "Proposal",c.recipient AS "Recipient",c.snapshot AS "Snapshot",
                c.last_number AS "LastNumber",c.last_signed AS "LastSigned",c.current_total AS "Total"
            FROM centcom_contracts c JOIN centcom_job_sources s ON s.id=c.id AND s.kind='quote'
            JOIN "LocalOperations" o ON o."Id"=c.op AND o."IsActive"
            WHERE c.id={job}
            """);

    internal static async Task<bool> Current(ApplicationDbContext db,ProposalRow p)
    {
        if(p.JobId is not long job)
            return ProposalService.Current(await ProposalService.Latest(db,p.Quote,[p.Operation]),p);
        return await Contracts(db,job).AnyAsync(c=>c.Proposal==p.ContractId && c.LastSigned==p.PreviousId
            && c.Total==p.PriorTotal && c.LastNumber==p.ChangeNo && c.Recipient==p.Recipient);
    }

    internal async Task<ChangeHistory?> History(ClaimsPrincipal user,long job)
    {
        var ops=await files.Operations(user,default);
        await using var db=await factory.CreateDbContextAsync();
        var state=await Contracts(db,job).SingleOrDefaultAsync(c=>ops.Contains(c.Operation));
        if(state==null)return null;
        var rows=await ProposalArchive.Rows(db).Where(p=>p.JobId==job).OrderByDescending(p=>p.ChangeNo).ToListAsync();
        return new(state,rows);
    }

    internal async Task Prepare(ClaimsPrincipal user,long job,int lastNumber,string scope,string terms,
        IReadOnlyList<ProposalLine> lines)
    {
        if(string.IsNullOrWhiteSpace(scope) || scope.Length>12000 || string.IsNullOrWhiteSpace(terms) ||
            terms.Length>12000 || lines.Count is <1 or >50 || lines.Any(l=>string.IsNullOrWhiteSpace(l.Description) ||
            l.Description.Length>500 || l.Description.Any(char.IsControl) || l.Amount!=decimal.Round(l.Amount,2) ||
            l.Amount is < -999999999m or >999999999m))
            throw new ProposalError("Describe the scope, terms and each adjustment. Use dollars and cents for each amount.");

        var ops=await files.Operations(user,default);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        var locked=await db.Database.SqlQuery<long>($"""
            SELECT id AS "Value" FROM centcom_jobs WHERE id={job} AND op=ANY({ops}) FOR UPDATE
            """).ToListAsync();
        if(locked.Count!=1)throw new ProposalError("Job unavailable.");
        var c=await Contracts(db,job).SingleOrDefaultAsync();
        if(c==null || c.LastNumber!=lastNumber)throw new ProposalError("The contract changed. Refresh and review the current value.");
        var delta=lines.Sum(l=>l.Amount);
        if(c.Total+delta<0)throw new ProposalError("Credits cannot exceed the current contract value.");
        var contract=JsonSerializer.Deserialize<ProposalSnapshot>(c.Snapshot)!;
        var change=contract with { Scope=scope.Trim(),Terms=terms.Trim(),Items=lines.ToList(),
            Subtotal=delta,Discount=0,TaxRate=0,Tax=0,Total=c.Total+delta };
        var now=DateTimeOffset.UtcNow;
        var expires=now.AddDays(Math.Clamp(config.GetValue("Proposals:ValidDays",14),1,90));
        var id=Guid.NewGuid();
        var actor=user.FindFirstValue(ClaimTypes.NameIdentifier);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO centcom_proposals("Id","Operation","Customer","Quote","Version","PreparedBy","PreparedAt",
                "Snapshot","Recipient","State","Original","Executed","Evidence","Expires",
                "JobId","ChangeNo","ContractId","PreviousId","PriorTotal","Adjustment")
            VALUES({id},{c.Operation},{c.Customer},{c.Quote},{c.Version},{actor},{now},
                {JsonSerializer.Serialize(change)},{c.Recipient},'Preparing',{Guid.NewGuid()},{Guid.NewGuid()},
                {Guid.NewGuid()},{expires},{job},{lastNumber+1},{c.Proposal},{c.LastSigned},{c.Total},{delta})
            ON CONFLICT DO NOTHING
            """)!=1)throw new ProposalError("Complete or revoke the open change order before preparing another.");
        await tx.CommitAsync();
        await archive.Finish(id,default);
    }
}
