using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace CharleyCompany.Dashboard.Web.Endpoints;

internal static class WorkforceEndpoints
{
    private const int RequestLimit=WorkerVault.Limit+65536;

    internal static void MapWorkforce(this WebApplication app)
    {
        app.MapPost("/workforce/{worker:long}/private/{action}",Handle)
            .RequireAuthorization(p=>p.RequireRole(ApplicationRoles.Administrator))
            .WithMetadata(new RequestSizeLimitAttribute(RequestLimit));
    }

    private static async Task<IResult> Handle(HttpContext context,long worker,string action,
        IAntiforgery antiforgery,WorkerVault vault,ILogger<WorkerVault> logger,CancellationToken ct)
    {
        var request=context.Request;
        var user=context.User;
        IResult Back(string status)=>Results.LocalRedirect($"/workforce/{worker}?result={status}");
        if(!request.HasFormContentType || request.ContentLength is not (>0 and <=RequestLimit))return Results.BadRequest();
        try
        {
            // Keep the bounded personnel upload in memory until it is encrypted.
            var data=await request.ReadFormAsync(new FormOptions {
                MemoryBufferThreshold=RequestLimit,MultipartBodyLengthLimit=RequestLimit,
                ValueCountLimit=16,ValueLengthLimit=2048
            },ct);
            await antiforgery.ValidateRequestAsync(context);
            string Field(string key)=>data[key].ToString().Trim();
            if(action=="profile")
            {
                await vault.Profile(user,worker,new PrivateDetails(Field("legal"),Field("address"),Field("phone"),
                    Field("email"),Field("birth"),Field("type"),Field("identifier"),Field("start"),Field("end")),ct);
            }
            else if(action=="upload" && data.Files.Count==1)
                await vault.Upload(user,worker,Field("category"),data.Files[0],ct);
            else if(action=="open" && Guid.TryParse(Field("file"),out var id))
            {
                var file=await vault.Read(user,worker,id,ct);
                context.Response.Headers["X-Content-Type-Options"]="nosniff";
                context.Response.Headers.ContentSecurityPolicy="default-src 'none'; frame-ancestors 'none'; sandbox";
                if(file.Extension=="json")return Results.Bytes(file.Content,"text/plain; charset=utf-8");
                return Results.File(file.Content,"application/octet-stream",$"personnel-{id:N}.{file.Extension}");
            }
            else return Results.BadRequest();
            return Back("saved");
        }
        catch(AntiforgeryValidationException){return Results.BadRequest();}
        catch(UnauthorizedAccessException){return Results.NotFound();}
        catch(Exception ex) when(ex is WorkforceError or InvalidDataException or BadHttpRequestException)
        {return Back("invalid");}
        catch(Exception ex) when(!ct.IsCancellationRequested)
        {
            logger.LogWarning("Personnel operation unavailable ({Failure})",ex.GetType().Name);
            return Back("unavailable");
        }
    }
}
