using System.Net;
using System.Security.Claims;
using System.Text;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace CharleyCompany.Dashboard.Tests;

public sealed class CompanyCamFridayEvidenceTests
{
    [ReportingPostgresFact]
    public async Task UsesScopedJobLinksAndCountsOnlyEvidenceFromTheJobWindow()
    {
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CCD_REPORTING_TEST_POSTGRES"))
        {
            Database = "ccd_companycam_" + Guid.NewGuid().ToString("N")
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddMemoryCache();
        services.AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(connection.ConnectionString));
        services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var db = factory.CreateDbContext();

        try
        {
            await db.Database.MigrateAsync();
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var daysSinceFriday = ((int)today.DayOfWeek - (int)DayOfWeek.Friday + 7) % 7;
            var friday = today.AddDays(-daysSinceFriday - 7);
            var noon = new DateTimeOffset(friday.ToDateTime(new TimeOnly(17, 0)), TimeSpan.Zero);

            var nashville = new LocalOperation { Slug = "nashville", Name = "Nashville" };
            var knoxville = new LocalOperation { Slug = "knoxville", Name = "Knoxville" };
            db.AddRange(nashville, knoxville, new ApplicationUser { Id = "assigned" }, new ApplicationUser { Id = "away" });
            await db.SaveChangesAsync();
            db.UserLocalOperations.AddRange(
                new UserLocalOperation { UserId = "assigned", LocalOperationId = nashville.Id },
                new UserLocalOperation { UserId = "away", LocalOperationId = knoxville.Id });
            db.HousecallProJobs.AddRange(
                Job(nashville.Id, "job-current", "101", "Address A", noon),
                Job(nashville.Id, "job-old", "102", "Address A", noon.AddDays(-21)),
                Job(nashville.Id, "job-without-link", "103", "Address B", noon),
                Job(nashville.Id, "job-overlap", "104", "Address C", noon),
                Job(nashville.Id, "job-other-overlap", "105", "Address C", noon.AddMinutes(15)),
                Job(knoxville.Id, "job-knox", "999", "Address D", noon));
            await db.SaveChangesAsync();

            var hcpOptions = OptionsFactory.Create(new HousecallProOptions
            {
                OperationApiKeys = new() { ["nashville"] = "test-hcp-key" }
            });
            using var hcpHttp = new HttpClient(new ReadHandler(uri => uri.AbsolutePath switch
            {
                "/jobs/job-current" when uri.Query.Contains("attachments", StringComparison.Ordinal) =>
                    """{"id":"job-current","attachments":[{"url":"https://app.companycam.com/projects/123"}]}""",
                "/jobs/job-without-link" => """{"id":"job-without-link","attachments":[{"url":"https://app.companycam.com.evil.invalid/projects/123"}]}""",
                _ => throw new InvalidOperationException("Unexpected Housecall Pro request.")
            }, "api.housecallpro.com", "test-hcp-key"));
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();
            var hcp = new HousecallProDataService(hcpHttp, provider.GetRequiredService<IHttpClientFactory>(),
                new HousecallProConnectionResolver(scopeFactory, hcpOptions), scopeFactory, hcpOptions,
                provider.GetRequiredService<IMemoryCache>(),
                new HousecallProCloseRateCache(new EphemeralDataProtectionProvider(), hcpOptions, NullLogger<HousecallProCloseRateCache>.Instance),
                NullLogger<HousecallProDataService>.Instance);
            using var companyHttp = new HttpClient(new ReadHandler(uri => uri.AbsolutePath switch
            {
                "/public_api/v1/projects/123/photos" when uri.Query.Contains("after=next", StringComparison.Ordinal) =>
                    Envelope($$"""[{"id":"photo","project_id":"123","captured_at":"{{noon:O}}"}]"""),
                "/public_api/v1/projects/123/photos" =>
                    Envelope($$"""[{"id":"old","project_id":"123","captured_at":"{{noon.AddDays(-1):O}}"},{"id":"photo","project_id":"123","captured_at":"{{noon:O}}"}]""", true),
                "/public_api/v1/projects/123/legacy_checklists" =>
                    Envelope($$"""[{"id":"c1","project_id":"123","template_id":"A","completed":true,"completed_at":"{{noon:O}}"},{"id":"c2","project_id":"123","template_id":"B","completed":true,"completed_at":"{{noon:O}}"}]"""),
                "/public_api/v1/projects/123/conditional_checklists" =>
                    Envelope($$"""[{"id":"c3","instantiated_from_id":"A","is_populating":false,"completed_at":"{{noon:O}}"},{"id":"c4","instantiated_from_id":"A","completed_at":null}]"""),
                _ => throw new InvalidOperationException("Unexpected CompanyCam request.")
            }, "app.companycam.com", "test-companycam-key"))
            {
                BaseAddress = new Uri("https://app.companycam.com/public_api/v1/")
            };

            CompanyCamFridayEvidenceService EvidenceFor(string userId)
            {
                var auth = new FixedAuthentication(userId);
                var reports = new OperationsReportingService(auth, new OperationAccessService(auth, factory), factory);
                return new CompanyCamFridayEvidenceService(companyHttp, OptionsFactory.Create(new CompanyCamOptions
                {
                    Enabled = true, ApplicationKey = "test-companycam-key", ChecklistTemplateIds = ["A"]
                }), reports, hcp, factory, NullLogger<CompanyCamFridayEvidenceService>.Instance);
            }

            await Assert.ThrowsAsync<ReportingException>(() => EvidenceFor("away").ReadAsync(friday, "101"));
            var evidence = await EvidenceFor("assigned").ReadAsync(friday, "101, 103, 104, 999");
            Assert.Equal(4, evidence.Jobs.Length);
            Assert.Equal(new CompanyCamJobEvidence("101", "123", 1, 2, null), evidence.Jobs[0]);
            Assert.Contains("did not expose", evidence.Jobs[1].UnavailableReason);
            Assert.Contains("share this evidence window", evidence.Jobs[2].UnavailableReason);
            Assert.Contains("No unique Nashville job", evidence.Jobs[3].UnavailableReason);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static string Envelope(string data, bool next = false) =>
        $$$"""{"data":{{{data}}},"errors":[],"meta":{"has_next":{{{(next ? "true" : "false")}}},"next_cursor":"next"}}""";

    private static HousecallProJob Job(int operation, string id, string number, string address, DateTimeOffset noon) =>
        new() { LocalOperationId = operation, ExternalId = id, JobNumber = number, Address = address,
            ScheduledStart = noon.AddHours(-1), ScheduledEnd = noon.AddHours(1) };

    private sealed class ReadHandler(Func<Uri, string> response, string host, string key) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal(host, request.RequestUri!.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(key, request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response(request.RequestUri), Encoding.UTF8, "application/json")
            });
        }
    }

    private sealed class FixedAuthentication(string userId) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Role, ApplicationRoles.OperationsManager)], "test"))));
    }
}
