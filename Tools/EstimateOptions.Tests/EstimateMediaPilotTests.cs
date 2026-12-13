using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace CharleyCompany.Dashboard.Tests;

public sealed class EstimateMediaPilotTests
{
    [ReportingPostgresFact]
    public async Task SameAddressEstimatesKeepSeparateProjectsAndWriteOnceToExactUmbrellaOption()
    {
        var scratch = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("CCD_REPORTING_TEST_POSTGRES"))
        {
            Database = "ccd_est_media_" + Guid.NewGuid().ToString("N")
        };
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<ApplicationDbContext>(options => options.UseNpgsql(scratch.ConnectionString));
        services.AddIdentityCore<ApplicationUser>(options => options.Stores.SchemaVersion = IdentitySchemaVersions.Version3)
            .AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        await using var serviceProvider = services.BuildServiceProvider();
        var factory = serviceProvider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>();
        await using var db = factory.CreateDbContext();
        using var providerHttp = new ProviderHandler();
        var mediaFolder = Path.Combine(Path.GetTempPath(), scratch.Database!);
        try
        {
            await db.Database.MigrateAsync();
            var operation = new LocalOperation { Slug = "murfreesboro", Name = "Murfreesboro", HousecallProLocationId = "location-m" };
            db.Add(operation);
            await db.SaveChangesAsync();
            var start = DateTimeOffset.UtcNow.AddDays(-1);
            db.HousecallProEstimates.AddRange(
                new HousecallProEstimate { LocalOperationId = operation.Id, ExternalId = "estimate-main", EstimateNumber = "1", EstimateDate = start.AddHours(1) },
                new HousecallProEstimate { LocalOperationId = operation.Id, ExternalId = "estimate-addon", EstimateNumber = "2", EstimateDate = start.AddHours(2) });
            await db.SaveChangesAsync();

            var options = OptionsFactory.Create(new EstimateMediaPilotOptions { Enabled = true,
                StartAfterUtc = start, SharedCompanyCamAccountId = "company-test" });
            var provider = new EstimateMediaProvider(new ProviderClientFactory(providerHttp),
                OptionsFactory.Create(new HousecallProOptions { Ccvg = new() { Enabled = true, ApiKey = "umbrella-test" } }),
                OptionsFactory.Create(new CompanyCamOptions { ApplicationKey = "companycam-test" }), options);
            var storage = new EstimateMediaStorage(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["EstimateMediaPilot:StoragePath"] = mediaFolder }).Build());
            var pilot = new EstimateMediaPilot(factory, provider, storage, options, NullLogger<EstimateMediaPilot>.Instance);

            await pilot.RunAsync(start, default);
            Assert.Equal(2, providerHttp.CreatedNames.Count);
            Assert.Contains("Same Customer · Estimate #1", providerHttp.CreatedNames);
            Assert.Contains("Same Customer · Estimate #2", providerHttp.CreatedNames);
            Assert.Single(providerHttp.Writes);
            Assert.Equal(("estimate-main", "option-main"), providerHttp.Writes[0].Target);
            var links = await db.Set<EstimateMediaLink>().OrderBy(row => row.Id).ToListAsync();
            Assert.NotEqual(links[0].ProjectId, links[1].ProjectId);

            var addon = await db.Set<EstimateMediaItem>().Where(row => row.LinkId == links[1].Id).ToListAsync();
            Assert.All(addon, item => Assert.Equal("Pending", item.State));
            Assert.All(addon, item => Assert.True(storage.Contains(item)));
            providerHttp.SourceDeleted = true;
            foreach (var item in addon) item.TargetOptionId = "option-addon-b";
            await db.SaveChangesAsync();

            await pilot.RunAsync(start, default);
            await pilot.RunAsync(start, default);
            Assert.Equal(3, providerHttp.Writes.Count);
            Assert.Equal(("estimate-addon", "option-addon-b"), providerHttp.Writes[1].Target);
            Assert.Equal(("estimate-addon", "option-addon-b"), providerHttp.Writes[2].Target);
            Assert.Equal(3, providerHttp.Writes.Select(row => row.Filename).Distinct().Count());
            Assert.Equal(3, await db.Set<EstimateMediaItem>().CountAsync(row => row.State == "Posted"));
            Assert.Equal(2, await db.Set<QuoteCase>().CountAsync());
            foreach (var item in addon)
                Assert.NotEmpty((await storage.ReadAsync(item, default))!.Bytes);
        }
        finally
        {
            if (Directory.Exists(mediaFolder)) Directory.Delete(mediaFolder, recursive: true);
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public void OptionsMustBeUnambiguousAndReadBackMustMatchTheExactFile()
    {
        using var json = JsonDocument.Parse("""
            {"options":[{"id":"a","attachments":[{"file_name":"other.jpg","id":"1"}]},
                        {"id":"b","attachments":[{"file_name":"expected.jpg","id":"2"}]}]}
            """);
        Assert.Null(EstimateMediaPilot.PickOption(json.RootElement, null));
        Assert.Null(EstimateMediaPilot.PickOption(json.RootElement, "outside"));
        Assert.Null(EstimateMediaPilot.FindAttachment(EstimateMediaPilot.PickOption(json.RootElement, "a")!.Value, "expected.jpg"));
        Assert.Equal("2", EstimateMediaPilot.FindAttachment(EstimateMediaPilot.PickOption(json.RootElement, "b")!.Value, "expected.jpg"));
    }

    private sealed class ProviderClientFactory(ProviderHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = name == "CompanyCam" ? new Uri("https://app.companycam.com/public_api/v1/") : null
        };
    }

    private sealed class ProviderHandler : HttpMessageHandler
    {
        public bool SourceDeleted { get; set; }
        public List<string> CreatedNames { get; } = [];
        public List<((string Estimate, string Option) Target, string Filename)> Writes { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Host is "img.companycam.com" or "companycam-video.s3.amazonaws.com")
            {
                Assert.Null(request.Headers.Authorization);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(
                    uri.Host == "img.companycam.com" ? [255,216,255,0] : [0,0,0,12,102,116,121,112,109,112,52,50]) };
            }

            if (uri.Host == "api.housecallpro.com")
            {
                Assert.Equal("umbrella-test", request.Headers.Authorization?.Parameter);
                Assert.Equal("location-m", Assert.Single(request.Headers.GetValues("X-Company-Id")));
                Assert.Equal("estimates", parts[0]);
                var estimate = parts[1];
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("attachments", parts[4]);
                    var form = Assert.IsType<MultipartFormDataContent>(request.Content);
                    var file = Assert.Single(form);
                    var filename = file.Headers.ContentDisposition!.FileName!.Trim('"');
                    Writes.Add(((estimate, parts[3]), filename));
                    // Lose the first acknowledgement after recording the attachment.
                    return new HttpResponseMessage(Writes.Count == 1 ? HttpStatusCode.BadGateway : HttpStatusCode.Created);
                }

                Assert.Equal(HttpMethod.Get, request.Method);
                string[] options = estimate == "estimate-main" ? ["option-main"] : ["option-addon-a", "option-addon-b"];
                return Json(new { id = estimate, company_id = "location-m",
                    estimate_number = estimate == "estimate-main" ? "1" : "2", customer = new { display_name = "Same Customer" },
                    address = new { street = "Same Address", city = "Same City", state = "TN" },
                    options = options.Select(o => new { id = o, attachments = Writes.Where(row => row.Target == (estimate,o))
                        .Select(row => new { file_name = row.Filename, id = row.Filename }) }) });
            }

            Assert.Equal("app.companycam.com", uri.Host);
            Assert.Equal("companycam-test", request.Headers.Authorization?.Parameter);
            if (parts[2] == "companies") return Envelope(new { id = "company-test" });
            if (request.Method == HttpMethod.Post)
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                CreatedNames.Add(body.RootElement.GetProperty("project").GetProperty("name").GetString()!);
                return Envelope(new { id = CreatedNames.Count.ToString(), company_id = "company-test" });
            }

            if (parts[^1] == "description") return Envelope(new { });
            var project = parts[3];
            if (SourceDeleted || (parts[^1] == "videos" && project == "1")) return Envelope(Array.Empty<object>());
            return Envelope(new[] { new { id = "same-source-id", project_id = project, company_id = "company-test",
                uris = new[] { new { type = "original", url = "https://img.companycam.com/test.jpg" } },
                playback_url = "https://companycam-video.s3.amazonaws.com/test.mp4" } });
        }

        private static HttpResponseMessage Envelope(object data) => Json(new { data, errors = Array.Empty<object>(), meta = new { has_next = false } });
        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
