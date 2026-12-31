using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record MessageContent(string Contact,string Subject,string Body);
internal sealed record Correspondence(long Customer,string Id,string At,string Channel,string Direction,
    string Contact,string Subject,string Body);
internal sealed record HistoryItem(string Kind,long Target,string Channel,string Direction,DateTimeOffset Occurred,
    string Source,MessageContent Content);
internal sealed record StoredCorrespondence(Guid? Id,string Kind,long Target,string Channel,string Direction,
    DateTimeOffset Occurred,string Source,string? Payload,string? Contact,string? Subject,string? Body);

internal sealed class CustomerMessageService(IDbContextFactory<ApplicationDbContext> factory,WorkforceService staff,
    IDataProtectionProvider keys,TimeProvider clock)
{
    internal static readonly string[] Sources=["Housecall Pro","Mailbox","SMS provider"];
    internal static readonly string[] Channels=["Email","SMS"];
    internal static readonly string[] Directions=["Inbound","Outbound"];

    private IDataProtector Protector(int op,long customer,Guid id)=>
        keys.CreateProtector("CentCom.Message.v1",op.ToString(CultureInfo.InvariantCulture),
            customer.ToString(CultureInfo.InvariantCulture),id.ToString("N"));

    private async Task Authorize(ClaimsPrincipal user,FileTarget t,bool admin=false)
    {
        if(!(await staff.Operations(user,admin)).Any(x=>x.Id==t.Operation))
            throw new UnauthorizedAccessException();
    }

    private static async Task Current(ApplicationDbContext db,FileTarget t)
    {
        if(!await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM record_file_targets
            WHERE op={t.Operation} AND customer={t.Customer} AND kind={t.Kind} AND target={t.Target}
            """).AnyAsync())throw new UnauthorizedAccessException();
    }

    internal async Task<List<HistoryItem>> Read(ClaimsPrincipal user,FileTarget t,string channel,string direction,int page)
    {
        await Authorize(user,t);
        var admin=(await staff.Operations(user)).Any(o=>o.Id==t.Operation);
        await using var db=await factory.CreateDbContextAsync();
        await Current(db,t);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO customer_message_access(op,customer,kind,target,actor)
            VALUES({t.Operation},{t.Customer},{t.Kind},{t.Target},{WorkforceService.Actor(user)})
            """);
        var rows=await db.Database.SqlQuery<StoredCorrespondence>($"""
            WITH related AS (
                SELECT origin,origin_id,kind,target FROM message_relationships
                WHERE op={t.Operation} AND customer={t.Customer}
            )
            SELECT h.id AS "Id",h.kind AS "Kind",h.target AS "Target",h.channel AS "Channel",
                h.direction AS "Direction",h.occurred AS "Occurred",h.source AS "Source",
                h.payload AS "Payload",h.contact AS "Contact",h.subject AS "Subject",h.body AS "Body"
            FROM customer_message_history h
            WHERE h.op={t.Operation} AND h.customer={t.Customer} AND ({admin} OR NOT h.admin_only)
                AND ({channel}='' OR channel={channel}) AND ({direction}='' OR direction={direction})
                AND ({t.Kind}='customer' OR (h.kind={t.Kind} AND h.target={t.Target}) OR EXISTS (
                    SELECT FROM related r WHERE
                    (r.origin={t.Kind} AND r.origin_id={t.Target} AND r.kind=h.kind AND r.target=h.target)
                    OR (r.kind={t.Kind} AND r.target={t.Target} AND r.origin=h.kind AND r.origin_id=h.target)))
            ORDER BY h.occurred DESC,h.id,h.source,h.kind,h.target,h.subject,h.contact,h.body
            LIMIT 26 OFFSET {checked(page*25)}
            """).ToListAsync();
        return rows.Select(r=>new HistoryItem(r.Kind,r.Target,r.Channel,r.Direction,r.Occurred,r.Source,
            r.Id is Guid id ? JsonSerializer.Deserialize<MessageContent>(Protector(t.Operation,t.Customer,id)
                .Unprotect(r.Payload!))! : new(r.Contact??"",r.Subject??"",r.Body??""))).ToList();
    }

    private static string Clean(string? value,int max,bool optional=false)
    {
        if((!optional && string.IsNullOrWhiteSpace(value)) || value?.Length>max ||
            value?.Any(c=>char.IsControl(c) && c is not ('\r' or '\n' or '\t'))==true)
            throw new WorkforceError("Check the contact, message, subject and reference lengths.");
        return value?.Trim()??"";
    }

    internal static Correspondence[] Parse(string json)
    {
        if(json.Length>20000)throw new WorkforceError("Limit imports to 20,000 characters per batch.");
        try{return JsonSerializer.Deserialize<Correspondence[]>(json)??[];}
        catch(JsonException){throw new WorkforceError("Check the JSON format against the example.");}
    }

    internal async Task<int> Save(ClaimsPrincipal user,FileTarget t,string source,Correspondence[] messages)
    {
        var manual=source=="Manual";
        await Authorize(user,t,!manual);
        if(manual ? messages.Length!=1 : !Sources.Contains(source) || messages.Length is <1 or >100)
            throw new WorkforceError("Choose the source and include 1 to 100 messages.");
        var actor=WorkforceService.Actor(user);
        await using var db=await factory.CreateDbContextAsync();
        await using var tx=await db.Database.BeginTransactionAsync();
        await Current(db,t);
        int count=0;
        foreach(var m in messages)
        {
            if(m==null || m.Customer!=t.Customer || !Channels.Contains(m.Channel) || !Directions.Contains(m.Direction)
                || !DateTimeOffset.TryParseExact(m.At,["yyyy-MM-dd'T'HH:mmK","yyyy-MM-dd'T'HH:mm:ssK","yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"],
                    CultureInfo.InvariantCulture,DateTimeStyles.None,out var at)
                || !(m.At.EndsWith('Z') || m.At.Length>=22 && m.At[^6] is '+' or '-')
                || at>clock.GetUtcNow() || at.Year<1900)
                throw new WorkforceError("Check the customer ID, channel, direction and past timestamp with UTC offset.");
            var content=new MessageContent(Clean(m.Contact,320),Clean(m.Subject,300,true),Clean(m.Body,12000));
            var reference=Clean(m.Id,256);
            var fingerprint=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(reference)));
            var id=Guid.NewGuid();
            var payload=Protector(t.Operation,t.Customer,id).Protect(JsonSerializer.Serialize(content));
            var inserted=await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO customer_messages(id,op,customer,kind,target,channel,direction,occurred,source,fingerprint,payload,actor)
                SELECT {id},op,customer,kind,target,{m.Channel},{m.Direction},{at.ToUniversalTime()},{source},{fingerprint},{payload},{actor}
                FROM record_file_targets WHERE op={t.Operation} AND customer={t.Customer} AND kind={t.Kind} AND target={t.Target}
                ON CONFLICT(op,source,fingerprint) DO NOTHING
                """);
            if(inserted==0)
            {
                var prior=await db.Database.SqlQuery<StoredCorrespondence>($"""
                    SELECT id AS "Id",kind AS "Kind",target AS "Target",channel AS "Channel",direction AS "Direction",
                        occurred AS "Occurred",source AS "Source",payload AS "Payload",NULL::text AS "Contact",
                        NULL::text AS "Subject",NULL::text AS "Body"
                    FROM customer_messages WHERE op={t.Operation} AND customer={t.Customer}
                        AND source={source} AND fingerprint={fingerprint}
                    """).SingleOrDefaultAsync();
                if(prior?.Id is not Guid existing || prior.Kind!=t.Kind || prior.Target!=t.Target ||
                    prior.Channel!=m.Channel || prior.Direction!=m.Direction || prior.Occurred.UtcTicks/10!=at.UtcTicks/10 ||
                    Protector(t.Operation,t.Customer,existing).Unprotect(prior.Payload!)!=JsonSerializer.Serialize(content))
                    throw new WorkforceError("Source ID conflict or record changed. No messages added.");
            }
            count+=inserted;
        }
        await tx.CommitAsync();
        return count;
    }
}
