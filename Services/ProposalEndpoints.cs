using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class ProposalEndpoints
{
    internal sealed record SigningInput(string? Name,string? Email,string? Digest,bool Consent,bool Intent);

    internal static void MapProposals(this WebApplication app)
    {
        app.MapGet("/proposal",(HttpContext context)=>{
            Protect(context);
            context.Response.Headers.ContentSecurityPolicy="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; frame-src blob:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            return Results.Content(Page,"text/html; charset=utf-8");
        }).AllowAnonymous();
        app.MapPost("/proposal-api/{action}",Handle).AllowAnonymous()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096));
    }

    private static void Protect(HttpContext context)
    {
        context.Response.Headers.CacheControl="no-store, private";
        context.Response.Headers["Referrer-Policy"]="no-referrer";
        context.Response.Headers["X-Robots-Tag"]="noindex, nofollow, noarchive";
        context.Response.Headers["X-Content-Type-Options"]="nosniff";
    }

    private static async Task<IResult> Handle(string action,HttpContext context,IDbContextFactory<ApplicationDbContext> factory,
        ProposalArchive archive,CancellationToken ct)
    {
        Protect(context);
        var token=context.Request.Headers["X-Proposal-Access"].ToString();
        if(token.Length!=64 || !token.All(char.IsAsciiHexDigit))return Results.NotFound();
        var hash=ProposalDocument.Hash(Convert.FromHexString(token));
        await using var db=await factory.CreateDbContextAsync(ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var p=(await db.Database.SqlQuery<ProposalRow>($"""
            SELECT * FROM centcom_proposals WHERE "AccessHash"={hash} AND
            (("State"='Sent' AND "Expires">now()) OR ("State" IN ('Signed','Signing') AND "AcceptedAt">now()-interval '30 days'))
            FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
        if(p==null)return Results.NotFound();
        if(p.State=="Sent" && !ProposalService.Current(await ProposalService.Latest(db,p.Quote,[p.Operation]),p))
            return Results.NotFound();
        if(action=="view")return Results.Ok(new {p.State,p.Expires,ProposalDocument.Consent,ProposalDocument.Intent});
        if((action=="original" && p.State=="Sent") || (action=="signed" && p.State=="Signed"))
        {
            var id=action=="original"?p.Original:p.Executed;
            var file=await archive.Read(db,p,id,ct);
            if(p.OpenedAt==null && p.State=="Sent")
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE centcom_proposals SET "OpenedAt"=now() WHERE "Id"={p.Id}
                    """,ct);
            await RecordFileStore.Audit(db,id,"proposal-recipient","download",ct);
            await tx.CommitAsync(ct);
            context.Response.Headers["X-Proposal-Digest"]=file.Digest;
            return Results.File(file.Bytes,"application/pdf","CentCom-"+action+".pdf");
        }
        if(action!="sign" || p.State!="Sent" || p.OpenedAt==null)return Results.Conflict();
        if(!context.Request.HasJsonContentType() || context.Request.ContentLength is 0 or >4096)
            return Results.BadRequest();
        SigningInput? input;
        var buffer=new byte[4097];
        var length=await context.Request.Body.ReadAtLeastAsync(buffer,buffer.Length,false,ct);
        if(length>4096)return Results.BadRequest();
        try { input=JsonSerializer.Deserialize<SigningInput>(buffer.AsSpan(0,length),JsonSerializerOptions.Web); }
        catch(JsonException){return Results.BadRequest();}
        var name=input?.Name?.Trim();
        if(input is not {Consent:true,Intent:true} || name is not {Length:>=2 and <=120} ||
            name.Any(char.IsControl) || !name.Any(char.IsLetter) ||
            !p.Recipient.Equals(input.Email?.Trim(),StringComparison.OrdinalIgnoreCase))return Results.BadRequest();
        var original=await archive.Read(db,p,p.Original,ct);
        if(input.Digest!=original.Digest)return Results.Conflict();
        var acceptance=new Acceptance(name,ProposalDocument.Consent,ProposalDocument.Intent,
            "Private email link, matching recipient email and typed signature.",context.TraceIdentifier,
            DateTimeOffset.UtcNow,original.Digest);
        if(await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE centcom_proposals SET "Signature"={JsonSerializer.Serialize(acceptance)},"AcceptedAt"={acceptance.AcceptedUtc},
              "State"='Signing' WHERE "Id"={p.Id} AND "Expires">clock_timestamp()
              AND NOT EXISTS(SELECT FROM "QuoteVersions" v WHERE v."QuoteCaseId"={p.Quote} AND v."VersionNumber">{p.Details().Revision})
              AND EXISTS(SELECT FROM "QuoteCases" q WHERE q."Id"={p.Quote} AND q."CustomerId"={p.Customer}
                AND q."LocalOperationId"={p.Operation} AND q."Status" NOT IN ('Rejected','Cancelled','Revision Requested'))
            """,ct)!=1)return Results.Conflict();
        var quote=await db.QuoteCases.FromSqlInterpolated($"""
            SELECT * FROM "QuoteCases" WHERE "Id"={p.Quote} FOR UPDATE
            """).SingleAsync(ct);
        if(!ProposalService.Current(await ProposalService.Latest(db,p.Quote,[p.Operation]),p))return Results.Conflict();
        db.QuoteAuditEvents.Add(new QuoteAuditEvent {
            QuoteCaseId=p.Quote, PreviousStatus=quote.Status, NewStatus=QuoteStatuses.Approved,
            Explanation=$"Electronic signature recorded for proposal {p.Id:D}, version {p.Details().Revision}."
        });
        quote.Status=QuoteStatuses.Approved;
        quote.UpdatedAt=acceptance.AcceptedUtc;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await archive.Finish(p.Id,CancellationToken.None);
        return Results.Ok();
    }

    private const string Page="""
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Review proposal | CentCom</title>
        <link rel="stylesheet" href="/proposal.css"><script src="/proposal.js" defer></script></head>
        <body><main><header>CENTCOM</header><h1>Review your proposal</h1>
        <p id="status" role="status">Opening secure invitation…</p>
        <a hidden id="save">Download proposal PDF</a>
        <iframe hidden title="Proposal PDF"></iframe>
        <form hidden><h2>Electronic signature</h2>
        <p>Read all pages before signing. To keep a copy, use the PDF download above. You need a PDF reader and storage for the file.</p>
        <label>Full legal name<input type="text" required autocomplete="name" minlength="2" maxlength="120" id="name"></label>
        <label>Email address that received this proposal<input type="email" required autocomplete="email" maxlength="254" id="email"></label>
        <label><input type="checkbox" required id="consent"><span id="consentText"></span></label>
        <label><input type="checkbox" required id="intent"><span id="intentText"></span></label>
        <p role="alert" id="error"></p><button>Sign and accept proposal</button>
        </form></main></body></html>
        """;
}
