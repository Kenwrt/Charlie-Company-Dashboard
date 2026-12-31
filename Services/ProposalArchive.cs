using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed class ProposalArchive(IDbContextFactory<ApplicationDbContext> factory,DocumentObjectStore store,
    ILogger<ProposalArchive> logger) : BackgroundService
{
    internal static IQueryable<ProposalRow> Rows(ApplicationDbContext db)=>
        db.Database.SqlQueryRaw<ProposalRow>("SELECT * FROM centcom_proposals");

    internal async Task<(byte[] Bytes,string Digest)> Read(ApplicationDbContext db,ProposalRow p,Guid id,CancellationToken ct)
    {
        var file=await db.Database.SqlQuery<FileObject>($"""
            SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",filename AS "Name",mime AS "Mime"
            FROM record_file_library WHERE id={id} AND customer={p.Customer} AND op={p.Operation} AND ((quote={p.Quote} AND {p.JobId==null}) OR (kind='work' AND target={p.JobId}))
            """).SingleAsync(ct);
        using var data=await RecordFileStore.OpenVerified(store,file,ct);
        return (((MemoryStream)data).ToArray(),file.Digest);
    }

    // The proposal row reserves the three object IDs before any R2 writes.
    // Retries recover a verified copy at that ID without replacing the first object.
    private async Task<string> Store(ApplicationDbContext db,ProposalRow p,Guid id,string category,
        Func<byte[]> generate,CancellationToken ct)
    {
        var json=id==p.Evidence;
        var mime=json?"application/json":"application/pdf";
        var key=p.JobId!=null
            ? $"centcom/v1/{p.Operation}/{p.Customer}/jobs/{p.JobId}/changes/{p.ChangeNo}/{p.Id:N}/{id:N}"
            : $"centcom/v1/{p.Operation}/{p.Customer}/proposals/{p.Quote}/{p.Id:N}/{id:N}";
        var name=$"{category.Replace(' ','-')}-{p.Id:N}."+(json?"json":"pdf");
        if(p.JobId!=null)
        {
            category=json?"Signature evidence":id==p.Executed?"Signed change order":"Change order";
            name=$"CC-{p.JobId}-CO-{p.ChangeNo}-"+(json?"evidence.json":id==p.Executed?"signed.pdf":"original.pdf");
        }
        byte[]? content=null;
        if(!await store.ExistsAsync(key,ct))
        {
            content=generate();
            if(content.LongLength is <=0 or >RecordFileStore.Limit) throw new InvalidDataException();
            using var stream=new MemoryStream(content,false);
            await store.PutAsync(key,stream,mime,ct);
        }
        using var response=await store.GetAsync(key,ct);
        if(response.ContentLength is <=0 or >RecordFileStore.Limit) throw new InvalidDataException();
        using var memory=new MemoryStream();
        await response.ResponseStream.CopyToAsync(memory,ct);
        var saved=memory.ToArray();
        if(saved.Length!=response.ContentLength || (content!=null && !saved.AsSpan().SequenceEqual(content)))
            throw new InvalidDataException();
        var digest=ProposalDocument.Hash(saved);
        var actor=id==p.Original?p.PreparedBy:"proposal-signing";
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO record_files(id,op,customer,quote,work,origin,object_key,filename,mime,size_bytes,digest,category,actor,captured,verified)
            VALUES({id},{p.Operation},{p.Customer},{(p.JobId==null?(int?)p.Quote:null)},{p.JobId},'upload',{key},{name},{mime},{saved.Length},{digest},
                {category},{actor},{p.AcceptedAt??p.PreparedAt},now())
            """,ct);
        await RecordFileStore.Audit(db,id,actor,"verified",ct);
        return digest;
    }

    internal async Task Finish(Guid id,CancellationToken ct)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var row=(await db.Database.SqlQuery<ProposalRow>($"""
            SELECT * FROM centcom_proposals WHERE "Id"={id} AND "State" IN ('Preparing','Signing') FOR UPDATE
            """).ToListAsync(ct)).SingleOrDefault();
        if(row==null)return;
        if(row.State=="Preparing")
        {
            await Store(db,row,row.Original,"Official proposal",()=>ProposalDocument.Render(row),ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE centcom_proposals SET \"State\"='Ready' WHERE \"Id\"={id}",ct);
        }
        else
        {
            var original=await Read(db,row,row.Original,ct);
            var acceptance=JsonSerializer.Deserialize<Acceptance>(row.Signature!)!;
            if(acceptance.OriginalSha256!=original.Digest)throw new InvalidDataException();
            var signed=await Store(db,row,row.Executed,"Signed proposal",()=>ProposalDocument.Render(row,original.Bytes),ct);
            await Store(db,row,row.Evidence,"Signature evidence",()=>JsonSerializer.SerializeToUtf8Bytes(new {
                Schema=row.JobId==null?"centcom-acceptance-v1":"centcom-change-order-v1",
                row.JobId,row.ChangeNo,row.ContractId,row.PreviousId,row.PriorTotal,row.Adjustment,row.Id,row.Operation,row.Customer,row.Quote,row.Version,
                row.PreparedBy,row.PreparedAt,row.Recipient,row.SentBy,row.SentAt,row.ProviderId,row.OpenedAt,row.Expires,
                row.Original,row.Executed,row.Evidence,OriginalSha256=original.Digest,SignedSha256=signed,
                Proposal=row.Details(),Signature=acceptance
            },new JsonSerializerOptions{WriteIndented=true}),ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE centcom_proposals SET \"State\"='Signed' WHERE \"Id\"={id}",ct);
            await RecordFileStore.Audit(db,row.Original,"proposal-signing","signed",ct);
        }
        await tx.CommitAsync(ct);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMinutes(1));
        while(await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var db=await factory.CreateDbContextAsync(ct);
                var ids=await Rows(db).Where(p=>p.State=="Preparing" || p.State=="Signing").OrderBy(p=>p.PreparedAt)
                    .Select(p=>p.Id).ToListAsync(ct);
                foreach(var id in ids)
                {
                    try { await Finish(id,ct); }
                    catch(Exception e) when(!ct.IsCancellationRequested)
                    { logger.LogWarning("Proposal archive deferred {ProposalId} ({Failure})",id,e.GetType().Name); }
                }
            }
            catch(Exception e) when(!ct.IsCancellationRequested)
            { logger.LogWarning("Proposal queue unavailable ({Failure})",e.GetType().Name); }
        }
    }
}
