using System.Security.Claims;
using CharleyCompany.Dashboard.Web.Data;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class OperationAccessService(
    AuthenticationStateProvider authenticationStateProvider,
    IDbContextFactory<ApplicationDbContext> dbContextFactory)
{
    public async Task<bool> IsAdministratorAsync()
    {
        var user = (await authenticationStateProvider.GetAuthenticationStateAsync()).User;
        return user.IsInRole(ApplicationRoles.Administrator);
    }

    public async Task<IReadOnlyList<LocalOperation>> GetAccessibleOperationsAsync(CancellationToken cancellationToken = default)
    {
        var principal = (await authenticationStateProvider.GetAuthenticationStateAsync()).User;
        return await GetAccessibleOperationsAsync(principal, cancellationToken);
    }

    public async Task<IReadOnlyList<LocalOperation>> GetAccessibleOperationsAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await dbContextFactory.CreateDbContextAsync(cancellationToken);
        var query = dbContext.LocalOperations.AsNoTracking().Where(operation => operation.IsActive);

        if (principal.IsInRole(ApplicationRoles.Administrator) && !principal.IsInRole(ApplicationRoles.OperationsManager))
        {
            return await query.OrderBy(operation => operation.Name).ToListAsync(cancellationToken);
        }

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return [];
        }

        return await query
            .Where(operation => operation.UserMemberships.Any(membership => membership.UserId == userId))
            .OrderBy(operation => operation.Name)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> CanAccessAsync(string slug, CancellationToken cancellationToken = default) =>
        (await GetAccessibleOperationsAsync(cancellationToken))
            .Any(operation => operation.Slug.Equals(slug, StringComparison.OrdinalIgnoreCase));
}
