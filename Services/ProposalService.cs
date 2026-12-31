using System.Net.Mail;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record ProposalPanel(QuoteVersion? Latest,List<ProposalRow> History);
internal sealed class ProposalError(string message):Exception(message);

internal sealed class ProposalService(IDbContextFactory<ApplicationDbContext> factory, RecordFileLibrary files,
    ProposalArchive archive,IHttpClientFactory clients,IOptions<EmailOptions> email,IHostEnvironment environment,
    IConfiguration config)
{
    internal static async Task<QuoteVersion?> Latest(ApplicationDbContext db,int quote,int[] ops) =>
        await db.QuoteVersions.AsNoTracking().Include(v=>v.Lines).Include(v=>v.QuoteCase).ThenInclude(q=>q.LocalOperation)
            .Where(v=>v.QuoteCaseId==quote && ops.Contains(v.QuoteCase.LocalOperationId) && v.QuoteCase.LocalOperation.IsActive)
            .OrderByDescending(v=>v.VersionNumber).ThenByDescending(v=>v.Id).FirstOrDefaultAsync();

    internal static bool Eligible(QuoteVersion v) =>
        v.Status=="Approved" && v.ApprovedAt!=null && v.Total>0 && v.DiscountAmount>=0 && v.TaxRate>=0 &&
        v.QuoteCase.Status is not (QuoteStatuses.Cancelled or QuoteStatuses.Rejected or QuoteStatuses.RevisionRequested) &&
        !string.IsNullOrWhiteSpace(v.QuoteCase.CustomerName) && !string.IsNullOrWhiteSpace(v.QuoteCase.CustomerAddress) &&
        v.Lines.Count>0 && v.Lines.Sum(x=>x.CustomerPrice)==v.Subtotal &&
        (v.OptionsJson==null || (EstimateOptions.Read(v.OptionsJson) is { IsComplete:true } options &&
            !options.Selected.Any(o=>o.IsProvisionalPrice || o.HasUnpricedMaterials)));

    private static string Snapshot(QuoteVersion v,string scope,string terms)
    {
        var q=v.QuoteCase;
        var op=q.LocalOperation;
        return JsonSerializer.Serialize(new ProposalSnapshot(
            string.IsNullOrWhiteSpace(op.LegalName)?op.EffectiveDisplayName:op.LegalName,
            q.CustomerName!,q.CustomerAddress!,q.HousecallProEstimateNumber??q.Id.ToString(),v.VersionNumber,scope,terms,
            v.Lines.OrderBy(l=>l.SortOrder).ThenBy(l=>l.Id)
                .Select(l=>new ProposalLine(FormattableString.Invariant($"{l.Quantity:0.####} {l.Unit} · {l.Description}"),l.CustomerPrice)).ToList(),
            v.Subtotal,v.DiscountAmount,v.TaxRate,v.TaxAmount,v.Total));
    }

    internal static bool Current(QuoteVersion? v,ProposalRow p) =>
        v!=null && v.Id==p.Version && v.QuoteCase.CustomerId==p.Customer && Eligible(v) &&
        p.Snapshot==Snapshot(v,p.Details().Scope,p.Details().Terms);

    internal async Task<ProposalPanel> Panel(ClaimsPrincipal user,int quote)
    {
        await using var db=await factory.CreateDbContextAsync();
        var v=await Latest(db,quote,await files.Operations(user,default));
        if(v==null)return new(null,[]);
        return new(v,await ProposalArchive.Rows(db).Where(p=>p.JobId==null && p.Quote==quote && p.Operation==v.QuoteCase.LocalOperationId &&
            p.Customer==v.QuoteCase.CustomerId).OrderByDescending(p=>p.PreparedAt).ToListAsync());
    }

    internal async Task Prepare(ClaimsPrincipal user,int quote,int version,string recipient,string scope,string terms)
    {
        recipient=recipient.Trim();
        if(recipient.Length>254 || !MailAddress.TryCreate(recipient,out var address) || address.Address!=recipient ||
            recipient.Any(char.IsControl) || string.IsNullOrWhiteSpace(scope) || string.IsNullOrWhiteSpace(terms) ||
            scope.Length>12000 || terms.Length>24000)
            throw new ProposalError("Enter one valid email address, a scope of work and complete terms.");
        await using var db=await factory.CreateDbContextAsync();
        var v=await Latest(db,quote,await files.Operations(user,default));
        if(v==null || v.Id!=version || !Eligible(v))throw new ProposalError("Refresh the estimate and check its locked prices and customer details.");
        var id=Guid.NewGuid();
        var now=DateTimeOffset.UtcNow;
        var expires=now.AddDays(Math.Clamp(config.GetValue("Proposals:ValidDays",14),1,90));
        var snapshot=Snapshot(v,scope.Trim(),terms.Trim());
        if(snapshot.Length>150000)throw new ProposalError("Shorten the proposal before issuing.");
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO centcom_proposals("Id","Operation","Customer","Quote","Version","PreparedBy","PreparedAt",
                "Snapshot","Recipient","State","Original","Executed","Evidence","Expires")
            VALUES({id},{v.QuoteCase.LocalOperationId},{v.QuoteCase.CustomerId},{quote},{version},
                {user.FindFirstValue(ClaimTypes.NameIdentifier)},{now},{snapshot},{recipient},'Preparing',
                {Guid.NewGuid()},{Guid.NewGuid()},{Guid.NewGuid()},{expires}) ON CONFLICT DO NOTHING
            """);
        if(count!=1)throw new ProposalError("A proposal already exists for this version.");
        await archive.Finish(id,default);
    }

    internal async Task Revoke(ClaimsPrincipal user,Guid id)
    {
        var ops=await files.Operations(user,default);
        await using var db=await factory.CreateDbContextAsync();
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE centcom_proposals SET "State"='Revoked',"RevokedAt"=now(),"RevokedBy"={user.FindFirstValue(ClaimTypes.NameIdentifier)},"AccessHash"=NULL
            WHERE "Id"={id} AND "Operation"=ANY({ops}) AND "State" IN ('Preparing','Ready','Sending','Sent','Failed')
            """)!=1)throw new ProposalError("Proposal unavailable or already accepted.");
    }

    internal async Task Send(ClaimsPrincipal user,Guid id)
    {
        var settings=email.Value;
        if(!environment.IsProduction() || !string.Equals(settings.Provider,"Resend",StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(settings.ResendApiKey) || !MailAddress.TryCreate(settings.FromAddress,out _))
            throw new ProposalError("Proposal delivery is unavailable. Check the production email configuration.");
        var ops=await files.Operations(user,default);
        var actor=user.FindFirstValue(ClaimTypes.NameIdentifier);
        await using var db=await factory.CreateDbContextAsync();
        var p=await ProposalArchive.Rows(db).SingleOrDefaultAsync(x=>x.Id==id && ops.Contains(x.Operation));
        if(p==null || p.State!="Ready" || !await ChangeOrders.Current(db,p))
            throw new ProposalError("This proposal is unavailable or out of date.");
        var original=await archive.Read(db,p,p.Original,default);
        var secret=RandomNumberGenerator.GetBytes(32);
        var url="https://centcom.trenchmadesociety.com/proposal#"+Convert.ToHexString(secret);
        var count=await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE centcom_proposals SET "State"='Sending',"SentBy"={actor},"AccessHash"={ProposalDocument.Hash(secret)}
            WHERE "Id"={id} AND "State"='Ready' AND "Expires">now()
            AND EXISTS(SELECT 1 FROM record_file_events WHERE file_id={p.Original} AND action='download' AND actor={actor})
            """);
        if(count!=1)throw new ProposalError("Download and review the current PDF before sending. Check the expiration date.");
        string? providerId=null;
        try
        {
            using var client=clients.CreateClient("CentComProposals");
            using var request=new HttpRequestMessage(HttpMethod.Post,"emails");
            request.Headers.Authorization=new("Bearer",settings.ResendApiKey);
            request.Headers.Add("Idempotency-Key","centcom-proposal-"+id.ToString("N"));
            request.Content=JsonContent.Create(new {
                from=new MailAddress(settings.FromAddress,settings.FromName).ToString(),
                to=new[]{p.Recipient},reply_to=string.IsNullOrWhiteSpace(settings.ReplyToAddress)?settings.FromAddress:settings.ReplyToAddress,
                subject=$"Your CentCom {p.Label} for review and signature",
                text=$"Please review the attached {p.Label} from {p.Details().Company}. To review and sign by {p.Expires:yyyy-MM-dd HH:mm} UTC, open this private link:\n\n{url}\n\nDo not forward this email. The link also provides your signed copy for 30 days after signing. Reply with questions or to request a paper copy.",
                attachments=new[]{new {filename=p.JobId==null?"CentCom-proposal.pdf":$"CC-{p.JobId}-CO-{p.ChangeNo}.pdf",content=Convert.ToBase64String(original.Bytes)}}
            });
            using var response=await client.SendAsync(request);
            if(response.IsSuccessStatusCode)
            {
                using var result=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                providerId=result.RootElement.GetProperty("id").GetString();
            }
        }
        catch(Exception e) when(e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { /* A provider timeout has an unknown outcome. Never retry automatically. */ }
        if(string.IsNullOrWhiteSpace(providerId))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE centcom_proposals SET "State"='Failed',"AccessHash"=NULL WHERE "Id"={id} AND "State"='Sending'
                """);
            throw new ProposalError("Email acceptance was not confirmed. The link is disabled. Revoke before preparing another copy.");
        }
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE centcom_proposals SET "State"='Sent',"SentAt"=now(),"ProviderId"={providerId}
            WHERE "Id"={id} AND "State"='Sending'
            """)!=1)throw new ProposalError("Provider accepted the email but the link was revoked.");
    }
}
