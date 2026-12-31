using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PdfSharp.Pdf.IO;

namespace CharleyCompany.Dashboard.Web.Endpoints;

public static class RecordFileEndpoints
{
    public static void MapRecordFiles(this IEndpointRouteBuilder app)
    {
        var group=app.MapGroup("/record-files").RequireAuthorization(p=>p.RequireRole(
            ApplicationRoles.Administrator,ApplicationRoles.LocalOperator));
        group.MapGet("/{id:guid}",async (HttpContext http,Guid id,RecordFileLibrary library,CancellationToken ct)=>
        {
            http.Response.Headers.CacheControl="private, no-store";
            http.Response.Headers["X-Content-Type-Options"]="nosniff";
            return await library.Download(http.User,id,ct);
        });
        group.MapPost("/{customer:long}/{kind}/{target:long}",Upload)
            .WithMetadata(new RequestSizeLimitAttribute(RecordFileStore.Limit+1024*1024));
    }

    private static async Task<IResult> Upload(HttpContext http,long customer,string kind,long target,
        [FromForm] string category,IFormFile file,RecordFileLibrary library,RecordFileStore store,
        IDbContextFactory<ApplicationDbContext> factory,ILogger<RecordFileStore> log,CancellationToken ct)
    {
        var destination=(await library.Targets(http.User,customer,ct)).SingleOrDefault(x=>x.Kind==kind && x.Target==target);
        if(destination==null || (category=="Receipt" && !await library.Receipts(http.User))) return Results.NotFound();
        var page=$"/files/{customer}/{kind}/{target}";
        IResult Back(string result)=>Results.LocalRedirect($"{page}?result={result}");
        var name=file.FileName.Normalize();
        if(!RecordFileLibrary.Categories.Contains(category) || file.Length is <=0 or >RecordFileStore.Limit ||
            name.Length is <3 or >180 || name.StartsWith('.') || name.IndexOfAny(['/', '\\', ':'])>=0 ||
            name.Any(char.IsControl) || name.Any(x=>char.GetUnicodeCategory(x)==System.Globalization.UnicodeCategory.Format))
            return Back("invalid");
        string mime;
        try
        {
            await using var validation=file.OpenReadStream();
            mime=await Identify(file,validation,ct);
        }
        catch(Exception ex) when(!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        { return Back("invalid"); }
        try
        {
            await using var db=await factory.CreateDbContextAsync(ct);
            await using var stream=file.OpenReadStream();
            await store.Save(db,destination,http.User.FindFirstValue(ClaimTypes.NameIdentifier)!,category,name,mime,stream,null,ct);
            return Back("saved");
        }
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            log.LogWarning("Record upload unavailable for operation {Operation} ({Failure})",destination.Operation,ex.GetType().Name);
            return Back("unavailable");
        }
    }

    internal static async Task<string> Identify(IFormFile file,Stream input,CancellationToken ct)
    {
        var ext=Path.GetExtension(file.FileName).ToLowerInvariant();
        if(ext==".docx")
        {
            using var validated=await WordUpload.ReadAsync(file,ct);
            return DocumentObjectStore.WordContentType;
        }
        if(input.Length<32) throw new InvalidDataException();
        var start=new byte[32];
        await input.ReadExactlyAsync(start,ct);
        var end=new byte[12];
        input.Seek(-12,SeekOrigin.End);
        await input.ReadExactlyAsync(end,ct);
        input.Position=0;
        if(ext==".pdf" && start.AsSpan().StartsWith("%PDF-"u8))
        {
            using var pdf=PdfReader.Open(input,PdfDocumentOpenMode.Import);
            if(pdf.PageCount>0) return "application/pdf";
        }
        if(ext is ".jpg" or ".jpeg" && start[0]==255 && start[1]==216 && start[2]==255 && end[10]==255 && end[11]==217)
            return "image/jpeg";
        if(ext==".png" && start.AsSpan().StartsWith(new byte[]{137,80,78,71,13,10,26,10}) &&
            start.AsSpan(12,4).SequenceEqual("IHDR"u8) && end.AsSpan(4,4).SequenceEqual("IEND"u8)) return "image/png";
        if(ext==".webp" && start.AsSpan().StartsWith("RIFF"u8) && start.AsSpan(8).StartsWith("WEBPVP8"u8)) return "image/webp";
        if(ext==".webm" && start.AsSpan().StartsWith(new byte[]{26,69,223,163}) && start.AsSpan().IndexOf("webm"u8)>=0)
            return "video/webm";
        if(ext is ".mp4" or ".mov" && start.AsSpan(4,4).SequenceEqual("ftyp"u8) &&
            System.Text.Encoding.ASCII.GetString(start,8,4) is "isom" or "iso2" or "mp41" or "mp42" or "avc1" or "qt  " or "M4V ")
            return ext==".mov" ? "video/quicktime" : "video/mp4";
        throw new InvalidDataException();
    }
}
