using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal static class MissionWindow
{
    internal sealed record Row(long Seq,string Payload,int Kind,string ExternalId,bool Deleted);
    internal static IQueryable<Row> Rows(ApplicationDbContext db,MissionBinding b)
    {
        var now=DateTimeOffset.UtcNow;
        var start=now.AddDays(-60);
        // Job versions use the HCP update time, never the local import time. Keep deletion
        // notices for both kinds so Trench can archive them without showing them as projects.
        // Older dispatch snapshots predate CreatedAt. Use the dashboard estimate date
        // or job schedule until the next ordinary refresh supplies creation dates.
        return db.Database.SqlQuery<Row>($"""
            SELECT m.seq AS "Seq",m.payload::text AS "Payload",m.kind AS "Kind",m.external_id AS "ExternalId",
                   (m.payload->>'Deleted')::boolean AS "Deleted"
            FROM mission_dispatch m
            WHERE m.operation={b.Operation} AND m.local_id={b.LocalId} AND m.account={b.Account}
            AND ( (m.kind=1 OR (m.payload->>'Deleted')::boolean) AND m.version BETWEEN {start} AND {now}
                OR coalesce((m.payload->>'CreatedAt')::timestamptz,
                    (SELECT e."EstimateDate" FROM "HousecallProEstimates" e WHERE m.kind=0 AND
                        e."LocalOperationId"=m.local_id AND e."ExternalId"=m.external_id LIMIT 1),
                    (m.payload->>'Appointment')::timestamptz,m.version) BETWEEN {start} AND {now}
                OR (m.payload->>'Appointment')::timestamptz BETWEEN {start} AND {now}
                OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(nullif(m.payload->'AdditionalVisits','null'::jsonb)) v(dt)
                           WHERE dt::timestamptz BETWEEN {start} AND {now}))
            """);
    }

    internal static async Task<object> Keys(ApplicationDbContext db,MissionBinding b,CancellationToken ct)
    {
        var rows=await Rows(db,b).Where(r=>!r.Deleted).ToArrayAsync(ct);
        var parents=await db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch WHERE operation={b.Operation}
              AND local_id={b.LocalId} AND account={b.Account} AND kind=0 AND payload->>'Deleted'='false'
            """).ToListAsync(ct);
        var options=parents.Select(x=>JsonSerializer.Deserialize<MissionDispatch>(x)!)
            .SelectMany(e=>(e.OptionIds??[]).Append(e.ExternalId).Distinct().Select(id=>(id,e)))
            .ToLookup(x=>(x.e.CustomerId,x.id),x=>x.e.Number);
        return rows.Select(r=>{
            var job=JsonSerializer.Deserialize<MissionDispatch>(r.Payload)!;
            var names=job.Kind==1 && job.OriginalEstimateId is string original
                ? options[(job.CustomerId,original)].Take(2).ToArray() : [];
            return new {r.Kind,r.ExternalId,EstimateNumber=names.Length==1 ? names[0] : null};
        }).ToArray();
    }

    sealed record Lookup(string Text,int Skip);
    sealed record Contact(string Name,string Address,string Phone,string Email,bool Imported,string? CustomerKey);

    internal static async Task<IResult> Projects(HttpContext http,ApplicationDbContext db,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        string? key;
        try { key=JsonSerializer.Deserialize<string>((byte[])http.Items[typeof(MissionWindow)]!); }
        catch(JsonException) { return Results.BadRequest(); }
        if (string.IsNullOrWhiteSpace(key) || key.Length>500) return Results.BadRequest();
        var history=await db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch
            WHERE operation={b.Operation} AND local_id={b.LocalId} AND account={b.Account}
            AND payload->>'CustomerId'={key} AND payload->>'Deleted'='false'
            ORDER BY version DESC,kind,external_id
            """).ToArrayAsync(ct);
        return Results.Ok(history.Select(x=>JsonSerializer.Deserialize<MissionDispatch>(x)!).ToArray());
    }
    internal static async Task<IResult> Search(HttpContext http,ApplicationDbContext db,CancellationToken ct)
    {
        var b=(MissionBinding)http.Items[typeof(MissionBinding)]!;
        Lookup? request;
        try { request=JsonSerializer.Deserialize<Lookup>((byte[])http.Items[typeof(MissionWindow)]!,JsonSerializerOptions.Web); }
        catch(JsonException) { return Results.BadRequest(); }
        if (request?.Text is not {Length:>0 and <=160} || string.IsNullOrWhiteSpace(request.Text) || request.Skip<0)
            return Results.BadRequest();
        var terms=request.Text.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        var history=db.Database.SqlQuery<string>($"""
            SELECT payload::text AS "Value" FROM mission_dispatch WHERE operation={b.Operation}
              AND local_id={b.LocalId} AND account={b.Account} AND payload->>'Deleted'='false'
            """);
        var saved=(await history.ToArrayAsync(ct)).Select(x=>JsonSerializer.Deserialize<MissionDispatch>(x)!).ToArray();
        var known=saved.ToDictionary(x=>(x.Kind,x.ExternalId));
        // Match historical spellings too, but return the same contact for the
        // dashboard cache, estimate workspace and dispatch of a single project.
        Contact Resolve(int kind,string? id,string? name,string? address,string? phone,string? email,bool imported)
        {
            string? customerKey=null;
            if (id!=null && known.TryGetValue((kind,id),out var source))
            {
                if (!string.IsNullOrWhiteSpace(source.CustomerName)) name=source.CustomerName;
                if (!string.IsNullOrWhiteSpace(source.Address)) address=source.Address;
                phone=source.CustomerPhone??phone;
                email=source.CustomerEmail??email;
                imported=true;
                customerKey=source.CustomerId;
            }
            return new Contact(name??"",address??"",phone??"",email??"",imported,customerKey);
        }
        var jobs=db.HousecallProJobs.AsNoTracking().Where(x=>x.LocalOperationId==b.LocalId);
        var estimates=db.HousecallProEstimates.AsNoTracking().Where(x=>x.LocalOperationId==b.LocalId);
        var quotes=db.QuoteCases.AsNoTracking().Where(x=>x.LocalOperationId==b.LocalId);
        foreach(var term in terms)
        {
            var key=term.ToLowerInvariant();
            jobs=jobs.Where(x=>((x.CustomerName??"")+" "+(x.Address??"")).ToLower().Contains(key));
            estimates=estimates.Where(x=>((x.CustomerName??"")+" "+(x.CustomerAddress??"")).ToLower().Contains(key));
            quotes=quotes.Where(x=>((x.CustomerName??"")+" "+(x.CustomerAddress??"")).ToLower().Contains(key));
        }
        var contacts=saved.Where(x=>terms.All(term=>(x.CustomerName+" "+x.Address).Contains(term,StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(x=>x.SourceUpdated)
            .Select(x=>new Contact(x.CustomerName,x.Address,x.CustomerPhone??"",x.CustomerEmail??"",true,x.CustomerId)).ToList();
        var jobMatches=await jobs.Select(x=>new {x.ExternalId,x.CustomerName,x.Address,x.CustomerPhone,x.CustomerEmail}).ToListAsync(ct);
        contacts.AddRange(jobMatches.Select(x=>Resolve(1,x.ExternalId,x.CustomerName,x.Address,x.CustomerPhone,x.CustomerEmail,true)));
        var estimateMatches=await estimates.Select(x=>new {x.ExternalId,x.CustomerName,x.CustomerAddress,x.CustomerPhone,x.CustomerEmail}).ToListAsync(ct);
        contacts.AddRange(estimateMatches.Select(x=>Resolve(0,x.ExternalId,x.CustomerName,x.CustomerAddress,x.CustomerPhone,x.CustomerEmail,true)));
        var quoteMatches=await quotes.Select(x=>new {x.HousecallProQuoteId,x.HousecallProJobId,x.CustomerName,x.CustomerAddress,x.CustomerEmail,x.HousecallProCustomerId}).ToListAsync(ct);
        contacts.AddRange(quoteMatches.Select(x=>Resolve(x.HousecallProQuoteId!=null ? 0 : 1,
            x.HousecallProQuoteId??x.HousecallProJobId,x.CustomerName,x.CustomerAddress,null,x.CustomerEmail,
            x.HousecallProQuoteId!=null || x.HousecallProJobId!=null || x.HousecallProCustomerId!=null)));
        var matches=contacts.GroupBy(x=>(x.CustomerKey,x.Name.Trim().ToUpperInvariant(),x.Address.Trim().ToUpperInvariant()))
            .Select(g=>g.OrderByDescending(x=>x.Imported).ThenByDescending(x=>x.Phone.Length+x.Email.Length).First())
            .OrderBy(x=>x.Name,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Address,StringComparer.OrdinalIgnoreCase)
            .ThenBy(x=>x.CustomerKey,StringComparer.Ordinal)
            .Skip(request.Skip).Take(51).ToArray();
        return Results.Ok(new {Items=matches.Take(50),More=matches.Length>50});
    }
}
