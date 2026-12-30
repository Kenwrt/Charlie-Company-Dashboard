using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Globalization;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;
using static CharleyCompany.Dashboard.Web.Services.EstimateMediaProvider;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record MissionPicture(Guid EntryId,string ExternalTicketId,int Revision,int WorkKind,DateTimeOffset CapturedAt,byte[] Jpeg);
internal static class EstimatorGallery
{
    internal static async Task<EstimateMediaLink> Link(ApplicationDbContext db,int op,string account,
        string estimateId,string number,string customer,string address,string? managedProject,CancellationToken ct)
    {
        await using var tx=db.Database.CurrentTransaction==null ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct) : null;
        var link=await db.Set<EstimateMediaLink>().SingleOrDefaultAsync(l=>l.LocalOperationId==op && l.EstimateId==estimateId,ct);
        // An estimate may have multiple workspaces. Only the recorded binding
        // identifies which one owns the gallery. Never guess for an unbound import.
        if (link != null && link.CompanyId != account) throw new InvalidDataException();
        var candidates = db.Set<QuoteCase>().Where(q => q.LocalOperationId == op && q.HousecallProQuoteId == estimateId);
        if (link != null) candidates = candidates.Where(q => q.Id == link.QuoteId);
        var matches = await candidates.Take(2).ToListAsync(ct);
        if (matches.Count > 1 || (link != null && matches.Count == 0))
            throw new InvalidDataException("Missing or ambiguous estimate workspace binding.");
        var quote = matches.SingleOrDefault();
        if (quote==null)
        {
            quote=new QuoteCase {LocalOperationId=op,HousecallProQuoteId=estimateId,HousecallProEstimateNumber=number,
                CustomerName=customer,CustomerAddress=address,WorkDescription="Estimate workspace created from Housecall Pro."};
            quote.Versions.Add(new QuoteVersion {OptionsJson=new EstimateOptions().Write()});
            db.Add(quote);
            await db.SaveChangesAsync(ct);
        }
        if (link==null)
        {
            link=new EstimateMediaLink {LocalOperationId=op,CompanyId=account,QuoteId=quote.Id,EstimateId=estimateId,State="Gallery"};
            db.Add(link);
        }
        if (managedProject!=null)
        {
            if ((link.ProjectId!=null && link.ProjectId!=managedProject) ||
                (quote.CompanyCamProjectId!=null && quote.CompanyCamProjectId!=managedProject)) throw new InvalidDataException();
            link.ProjectId=quote.CompanyCamProjectId=managedProject;
            link.State="Ready";
        }
        await db.SaveChangesAsync(ct);
        if (tx!=null) await tx.CommitAsync(ct);
        return link;
    }

    internal static async Task<EstimateMediaItem> Save(ApplicationDbContext db,EstimateMediaStorage storage,int linkId,
        string source,DateTimeOffset captured,MediaBytes media,string state,CancellationToken ct,string kind="photo")
    {
        var row=await db.Set<EstimateMediaItem>().SingleOrDefaultAsync(x=>x.LinkId==linkId && x.Kind==kind && x.SourceId==source,ct);
        if (row==null)
        {
            row=new EstimateMediaItem {LinkId=linkId,Kind=kind,SourceId=source,CapturedAt=captured.ToUniversalTime(),State="Storing"};
            db.Add(row);
            await db.SaveChangesAsync(ct);
        }
        if (row.RemovedAt!=null) return row;
        if (source.StartsWith("mission-",StringComparison.Ordinal)) await storage.PutMission(EstimateMediaStorage.ArchiveKey(row),media,ct);
        if (!storage.Contains(row)) await storage.SaveAsync(row,media,ct);
        if (row.State=="Storing" || state=="JobPosted" || row.State=="Pending") row.State=state;
        await db.SaveChangesAsync(ct);
        return row;
    }

    internal static async Task<IResult> Receive(ApplicationDbContext db,MissionBinding binding,
        EstimateMediaProvider provider,EstimateMediaStorage storage,MissionPicture pic,CancellationToken ct)
    {
        if (!binding.Publish || pic.EntryId==Guid.Empty || pic.Revision<0 || pic.WorkKind is not (0 or 1) ||
            pic.CapturedAt==default || pic.CapturedAt>DateTimeOffset.UtcNow.AddMinutes(10) ||
            pic.Jpeg is not {Length:>=4 and <=16777216} || pic.Jpeg[0]!=255 || pic.Jpeg[1]!=216 ||
            pic.Jpeg[2]!=255 || pic.Jpeg[^2]!=255 || pic.Jpeg[^1]!=217) return Results.BadRequest();
        var accepted=await MissionFiles.Store(db,binding,storage,pic.EntryId,pic.ExternalTicketId,pic.WorkKind,
            pic.CapturedAt,"photo",new MediaBytes(pic.Jpeg,"image/jpeg","jpg"),ct);
        return accepted ? Results.Ok() : Results.Conflict();
    }
}
