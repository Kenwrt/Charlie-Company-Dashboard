using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class CompanyCamConnectionService(
    AuthenticationStateProvider authentication,
    IDbContextFactory<ApplicationDbContext> database,
    IDataProtectionProvider protection,
    IHttpClientFactory clients,
    IOptions<CompanyCamOptions> fallback,
    IWebHostEnvironment environment)
{
    internal const string ProviderName = "CompanyCam";

    public async Task<CompanyCamSetup> GetSetupAsync()
    {
        await RequireAdministratorAsync();
        await using var db = await database.CreateDbContextAsync();
        var operations = await db.LocalOperations.AsNoTracking().Where(row => row.IsActive).OrderBy(row => row.Name).ToListAsync();
        var accounts = await db.CompanyCamAccounts.AsNoTracking().OrderBy(row => row.Name)
            .Select(row => new CompanyCamAccountIdentity(row.Id, row.Name)).ToListAsync();
        var mappings = await db.OperationIntegrations.AsNoTracking()
            .Where(row => row.Provider == ProviderName && row.SecretReference == "CompanyCamAccounts" && row.IsEnabled)
            .ToDictionaryAsync(row => row.LocalOperationId, row => row.ExternalAccountId);
        return new(operations.Select(row => new CompanyCamOperationMapping(row.Id, row.EffectiveDisplayName,
            mappings.GetValueOrDefault(row.Id), !mappings.ContainsKey(row.Id) && HasFallback(row))).ToArray(), accounts);
    }

    public async Task<CompanyCamAccountIdentity> IdentifyAsync(string key)
    {
        await RequireAdministratorAsync();
        return await IdentifyKeyAsync(key);
    }

    public async Task SaveAsync(int operationId, string accountId, string? newKey)
    {
        var actor = await RequireAdministratorAsync();
        CompanyCamAccountIdentity? identity = null;
        if (!string.IsNullOrWhiteSpace(newKey))
        {
            identity = await IdentifyKeyAsync(newKey);
            if (identity.Id != accountId)
                throw new ReportingException("The key identifies a different CompanyCam account. Identify it again before saving.");
        }

        await using var db = await database.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
        if (!await db.LocalOperations.AnyAsync(row => row.Id == operationId && row.IsActive))
            throw new ReportingException("Select an active local operation.");

        var account = await db.CompanyCamAccounts.FindAsync(accountId);
        if (identity is not null)
        {
            if (account is null)
            {
                account = new CompanyCamAccount { Id = identity.Id };
                db.CompanyCamAccounts.Add(account);
            }

            account.Name = identity.Name;
            account.ProtectedKey = Protector(accountId).Protect(newKey!.Trim());
        }
        if (account is null)
            throw new ReportingException("Select an existing CompanyCam account or identify a new key.");

        var mapping = await db.OperationIntegrations.SingleOrDefaultAsync(row =>
            row.LocalOperationId == operationId && row.Provider == ProviderName);
        var priorAccount = mapping?.ExternalAccountId;
        if (mapping is null)
        {
            mapping = new OperationIntegration { LocalOperationId = operationId, Provider = ProviderName };
            db.OperationIntegrations.Add(mapping);
        }

        mapping.ExternalAccountId = accountId;
        mapping.SecretReference = "CompanyCamAccounts";
        mapping.IsEnabled = true;

        db.OperationalEvents.Add(new OperationalEvent
        {
            Environment = environment.EnvironmentName,
            Machine = Environment.MachineName,
            Service = "CCD",
            Module = ProviderName,
            LocalOperationId = operationId,
            CorrelationId = Guid.NewGuid().ToString("N"),
            Step = "Account mapping",
            Status = "Succeeded",
            Message = "Administrator saved a CompanyCam account mapping.",
            MetadataJson = JsonSerializer.Serialize(new { ActorId = actor, PreviousAccountId = priorAccount,
                AccountId = accountId, CredentialUpdated = identity is not null })
        });

        try
        {
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }
        catch (Exception ex) when ((ex as Npgsql.PostgresException ?? ex.InnerException as Npgsql.PostgresException)
            is { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation or Npgsql.PostgresErrorCodes.SerializationFailure })
        {
            throw new ReportingException("CompanyCam setup changed concurrently. Reload setup and try again.");
        }
    }

    internal async Task<bool> IsConfiguredAsync(LocalOperation operation)
    {
        await using var db = await database.CreateDbContextAsync();
        var mapping = await FindMappingAsync(db, operation.Id);
        return mapping is null ? HasFallback(operation)
            : mapping.IsEnabled && await db.CompanyCamAccounts.AnyAsync(row => row.Id == mapping.ExternalAccountId);
    }

    // Reporting callers must first resolve this operation through OperationAccessService.
    internal async Task<CompanyCamCredential?> ResolveAsync(LocalOperation operation)
    {
        await using var db = await database.CreateDbContextAsync();
        var mapping = await FindMappingAsync(db, operation.Id);
        if (mapping is null)
            return HasFallback(operation) ? new(null, fallback.Value.ApplicationKey) : null;
        if (!mapping.IsEnabled || mapping.ExternalAccountId is null)
            return null;

        var account = await db.CompanyCamAccounts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == mapping.ExternalAccountId);
        if (account is null)
            return null;

        try { return new(account.Id, Protector(account.Id).Unprotect(account.ProtectedKey)); }
        catch (CryptographicException)
        {
            throw new ReportingException("CompanyCam needs its read-only key re-entered by an administrator.");
        }
    }

    private static Task<OperationIntegration?> FindMappingAsync(ApplicationDbContext db, int operationId) =>
        db.OperationIntegrations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.LocalOperationId == operationId && row.Provider == ProviderName);

    private bool HasFallback(LocalOperation operation) =>
        operation.Slug.Equals("nashville", StringComparison.OrdinalIgnoreCase) &&
        fallback.Value.Enabled && !string.IsNullOrWhiteSpace(fallback.Value.ApplicationKey);

    private IDataProtector Protector(string accountId) => protection.CreateProtector("CCD.CompanyCam.AccountKey.v1", accountId);

    private async Task<string> RequireAdministratorAsync()
    {
        var user = (await authentication.GetAuthenticationStateAsync()).User;
        var actor = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!user.IsInRole(ApplicationRoles.Administrator) || string.IsNullOrWhiteSpace(actor))
            throw new ReportingException("CompanyCam setup requires an administrator.");
        return actor;
    }

    private async Task<CompanyCamAccountIdentity> IdentifyKeyAsync(string key)
    {
        key = key.Trim();
        if (key.Length is < 10 or > 2048 || key.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            throw new ReportingException("Paste a valid CompanyCam read-only Application Key.");

        try
        {
            using var client = clients.CreateClient("CompanyCam");
            using var request = new HttpRequestMessage(HttpMethod.Get, "companies/current");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode)
                throw new ReportingException($"CompanyCam could not identify the account with this key (HTTP {(int)response.StatusCode}).");
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var company = json.RootElement.GetProperty("data");
            var id = company.GetProperty("id").GetString();
            var name = company.GetProperty("name").GetString();
            if (string.IsNullOrWhiteSpace(id) || id.Length > 160 || string.IsNullOrWhiteSpace(name) || name.Length > 200)
                throw new ReportingException("CompanyCam returned an invalid account identity.");
            return new(id, name);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
            or KeyNotFoundException or OperationCanceledException)
        {
            throw new ReportingException("CompanyCam account identification could not be completed.");
        }
    }
}

// Class avoids a generated ToString that would contain the key.
internal sealed class CompanyCamCredential(string? accountId, string key)
{
    internal string? AccountId { get; } = accountId;
    internal string Key { get; } = key;
}

public sealed record CompanyCamSetup(IReadOnlyList<CompanyCamOperationMapping> Operations,
    IReadOnlyList<CompanyCamAccountIdentity> Accounts);
public sealed record CompanyCamOperationMapping(int Id, string Name, string? AccountId, bool UsesProtectedNashvilleSetting);
public sealed record CompanyCamAccountIdentity(string Id, string Name);
