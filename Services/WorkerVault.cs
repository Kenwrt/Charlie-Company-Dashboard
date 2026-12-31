using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

internal sealed record WorkerDocument(Guid Id,string Category,string Extension,DateTimeOffset Created,bool Verified);
internal sealed record PrivateDetails(string LegalName,string Address,string Phone,string Email,string BirthDate,
    string IdentifierType,string Identifier,string StartDate,string EndDate);
internal sealed class WorkerVault(WorkforceService workforce,IDbContextFactory<ApplicationDbContext> factory,
    DocumentObjectStore objects,IDataProtectionProvider protection)
{
    internal const int Limit=10*1024*1024;
    internal static readonly string[] Categories=["Tax form","Agreement","Identification","Insurance","License","Other"];

    internal async Task<List<WorkerDocument>> Documents(ClaimsPrincipal user,long worker)
    {
        var person=await workforce.Require(user,worker);
        await using var db=await factory.CreateDbContextAsync();
        return await db.Database.SqlQuery<WorkerDocument>($"""
            SELECT id AS "Id",category AS "Category",extension AS "Extension",created AS "Created",
                verified IS NOT NULL AS "Verified"
            FROM workforce_files WHERE worker={worker} AND op={person.Operation} ORDER BY created DESC
            """).ToListAsync();
    }

    private IDataProtector Protector(Worker person,Guid id,string category,string ext)=>
        protection.CreateProtector("CentCom.Personnel.v1",person.Operation.ToString(),person.Id.ToString(),
            id.ToString("N"),category,ext);

    internal async Task Profile(ClaimsPrincipal user,long worker,PrivateDetails info,CancellationToken ct)
    {
        static bool Date(string s)=>s=="" || DateOnly.TryParseExact(s,"yyyy-MM-dd",out _);
        var tax=info.Identifier.Replace("-","").Trim();
        if(string.IsNullOrWhiteSpace(info.LegalName)||info.LegalName.Length>180||info.Address.Length>500||
            info.Phone.Length>40||info.Email.Length>254||!Date(info.BirthDate)||!Date(info.StartDate)||!Date(info.EndDate)||
            (info.StartDate!="" && info.EndDate!="" && string.CompareOrdinal(info.StartDate,info.EndDate)>0) ||
            (info.IdentifierType=="None" ? tax!="" : info.IdentifierType is not ("SSN" or "EIN") ||
                tax.Length!=9 || !tax.All(char.IsAsciiDigit)))
            throw new WorkforceError("Invalid profile.");
        await Save(user,worker,"Private profile","json",JsonSerializer.SerializeToUtf8Bytes(info with { Identifier=tax },new JsonSerializerOptions { WriteIndented=true }),ct);
    }

    internal async Task Upload(ClaimsPrincipal user,long worker,string category,IFormFile file,CancellationToken ct)
    {
        await workforce.Require(user,worker);
        if(!Categories.Contains(category)||file.Length is <=0 or >Limit ||
            file.FileName.IndexOfAny(['/','\\',':'])>=0 || file.FileName.Any(char.IsControl) ||
            Path.GetExtension(file.FileName).ToLowerInvariant() is not (".pdf" or ".jpg" or ".jpeg" or ".png"))
            throw new WorkforceError("Invalid document.");
        await using var stream=file.OpenReadStream();
        var mime=await Endpoints.RecordFileEndpoints.Identify(file,stream,ct);
        var ext=mime switch {"application/pdf"=>"pdf","image/jpeg"=>"jpg","image/png"=>"png",_=>throw new InvalidDataException()};
        if(file.ContentType!=mime)throw new WorkforceError("Invalid content type.");
        using var copy=new MemoryStream();
        await file.CopyToAsync(copy,ct);
        await Save(user,worker,category,ext,copy.ToArray(),ct);
    }

    private async Task Save(ClaimsPrincipal user,long worker,string category,string ext,byte[] content,CancellationToken ct)
    {
        var person=await workforce.Require(user,worker);
        if(!objects.IsConfigured)throw new InvalidOperationException();
        var actor=WorkforceService.Actor(user);
        var id=Guid.NewGuid();
        var key=$"centcom/personnel/v1/{Guid.NewGuid():N}";
        var protector=Protector(person,id,category,ext);
        var encrypted=protector.Protect(content);
        CryptographicOperations.ZeroMemory(content);
        var digest=Convert.ToHexString(SHA256.HashData(encrypted));
        await using var db=await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_files(id,op,worker,category,extension,object_key,size_bytes,digest,actor)
            VALUES({id},{person.Operation},{worker},{category},{ext},{key},{encrypted.Length},{digest},{actor})
            """,ct);
        using var stream=new MemoryStream(encrypted,false);
        await objects.PutAsync(key,stream,"application/octet-stream",ct);
        await Verify(db,objects,new FileObject(id,key,encrypted.Length,digest,"",""),ct);
    }

    internal static async Task Verify(ApplicationDbContext db,DocumentObjectStore store,FileObject file,CancellationToken ct)
    {
        using var checkedFile=await RecordFileStore.OpenVerified(store,file,ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            WITH saved AS (
                UPDATE workforce_files SET verified=clock_timestamp() WHERE id={file.Id} AND verified IS NULL
                RETURNING id,worker,actor)
            INSERT INTO workforce_events(worker,actor,action,file_id)
            SELECT worker,actor,'Archived private record',id FROM saved
            """,ct);
    }

    internal async Task<(byte[] Content,string Extension)> Read(ClaimsPrincipal user,long worker,Guid id,CancellationToken ct)
    {
        var person=await workforce.Require(user,worker);
        await using var db=await factory.CreateDbContextAsync(ct);
        var file=await db.Database.SqlQuery<FileObject>($"""
            SELECT id AS "Id",object_key AS "Key",size_bytes AS "Size",digest AS "Digest",
                category AS "Name",extension AS "Mime"
            FROM workforce_files WHERE worker={worker} AND op={person.Operation} AND id={id} AND verified IS NOT NULL
            """).SingleOrDefaultAsync(ct)??throw new UnauthorizedAccessException();
        using var encrypted=await RecordFileStore.OpenVerified(objects,file,ct);
        var content=Protector(person,id,file.Name,file.Mime).Unprotect(((MemoryStream)encrypted).ToArray());
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO workforce_events(worker,actor,action,file_id)
            VALUES({worker},{WorkforceService.Actor(user)},'Accessed private record',{id})
            """,ct);
        return (content,file.Mime);
    }
}
