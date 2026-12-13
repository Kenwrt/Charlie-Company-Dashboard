using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Services;

namespace CharleyCompany.Dashboard.Web.Endpoints;

public static class EstimateMediaEndpoints
{
    public static void MapEstimateMediaEndpoints(this IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet("/estimate-media/{quoteId:int}/{mediaId:int}",
            (HttpContext http, EstimateMediaWorkspaceService service, int quoteId, int mediaId, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "private, no-store";
                http.Response.Headers["X-Content-Type-Options"] = "nosniff";
                return service.FileAsync(http.User, quoteId, mediaId, ct);
            }).RequireAuthorization(policy => policy.RequireRole(ApplicationRoles.Administrator, ApplicationRoles.LocalOperator));
}
