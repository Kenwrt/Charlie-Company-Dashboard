using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Options;
using CharleyCompany.Dashboard.Web.Services;
using Microsoft.Extensions.Configuration;
using Xunit;
using OptionsFactory = Microsoft.Extensions.Options.Options;

namespace CharleyCompany.Dashboard.Tests;

public sealed class ConvertedEstimateMediaTests
{
    [Theory]
    [InlineData("Murfreesboro")]
    [InlineData("Nashville")]
    public async Task SameAddressConversionsKeepSeparateJobsAndDoNotUploadTwice(string locationName)
    {
        var root = Path.Combine(Path.GetTempPath(), "ccd-job-media-" + Guid.NewGuid().ToString("N"));
        using var remote = new Provider(locationName);
        try
        {
            var storage = new EstimateMediaStorage(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["EstimateMediaPilot:StoragePath"] = root }).Build());
            var client = new EstimateMediaProvider(new Factory(remote),
                OptionsFactory.Create(new HousecallProOptions { Ccvg = new() { Enabled = true, ApiKey = "test" } }),
                OptionsFactory.Create(new CompanyCamOptions { ApplicationKey = "test" }),
                OptionsFactory.Create(new EstimateMediaPilotOptions { SharedCompanyCamAccountId = "camera-account" }));
            var handoff = new ConvertedEstimateMediaPilot(client, storage);
            var jobs = await client.ListConvertedJobsAsync("murfreesboro-test", default);
            var cutoff = DateTimeOffset.Parse("2026-12-13T20:00:00Z", CultureInfo.InvariantCulture);
            foreach (var number in new[] { "1", "2" })
            {
                var estimate = await client.EstimateAsync("murfreesboro-test", "estimate-" + number, default);
                var job = ConvertedEstimateMediaPilot.FindJob(estimate, jobs);
                Assert.Equal("job-" + number, job);
                var conversion = new ConvertedEstimateMediaOptions
                {
                    CompanyId = "murfreesboro-test", EstimateId = "estimate-" + number, JobId = job!,
                    ProjectId = "project-" + number, ProgressAfterUtc = cutoff
                };
                await handoff.SyncAsync(conversion, "camera-account", default, estimate, locationName: locationName);
                if (locationName == "Nashville")
                    remote.Names[number] = $"Same Customer · Murfreesboro · Job #{number} · Estimate #{number}";
                await handoff.SyncAsync(conversion, "camera-account", default, estimate, locationName: locationName);
                Assert.Equal($"Same Customer · {locationName} · Job #{number} · Estimate #{number}", remote.Names[number]);
            }
            Assert.Equal(new[] { "1", "2" }, remote.Writes.Select(write => write.Job));
            Assert.Equal(2, remote.Writes.Select(write => write.Name).Distinct().Count());
            var first = await client.EstimateAsync("murfreesboro-test", "estimate-1", default);
            using var secondJob = JsonDocument.Parse(
                """{"id":"different-job","original_estimate_id":"option-1","original_estimate_uuids":["option-1"]}""");
            Assert.Throws<PilotMediaException>(() => ConvertedEstimateMediaPilot.FindJob(first,
                jobs.Append(secondJob.RootElement).ToArray()));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Factory(Provider handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = name == "CompanyCam" ? new Uri("https://app.companycam.com/public_api/v1/") : null
        };
    }

    private sealed class Provider(string locationName) : HttpMessageHandler
    {
        public Dictionary<string, string> Names { get; } = new()
        {
            ["1"] = "Same Customer · Estimate #1", ["2"] = "Same Customer · Estimate #2"
        };
        public List<(string Job, string Name)> Writes { get; } = [];
        private static readonly object Customer = new { id = "same-customer", display_name = "Same Customer" };
        private static readonly object Address = new { street = "Same address" };

        private object Job(string n) => new
        {
            id = "job-" + n, company_id = "murfreesboro-test", invoice_number = n, customer = Customer, address = Address,
            original_estimate_id = "option-" + n, original_estimate_uuids = new[] { "option-" + n },
            created_at = "2026-12-13T20:10:00Z", canceled_at = (string?)null, deleted_at = (string?)null,
            attachments = Writes.Where(item => item.Job == n).Select(item => new { id = item.Name, file_name = item.Name })
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var parts = uri.AbsolutePath.Trim('/').Split('/');
            if (uri.Host == "img.companycam.com")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([255, 216, 255, 0]) };

            if (uri.Host == "api.housecallpro.com")
            {
                Assert.Equal("murfreesboro-test", Assert.Single(request.Headers.GetValues("X-Company-Id")));
                if (parts.Length == 1) return Json(new { total_pages = 1, jobs = new[] { Job("1"), Job("2") } });
                var n = parts[1][^1..];
                if (request.Method == HttpMethod.Post)
                {
                    Assert.Equal("jobs", parts[0]);
                    Assert.Equal("attachments", parts[2]);
                    var file = Assert.Single(Assert.IsType<MultipartFormDataContent>(request.Content));
                    Writes.Add((n, file.Headers.ContentDisposition!.FileName!.Trim('"')));
                    return new HttpResponseMessage(HttpStatusCode.Created);
                }
                if (parts[0] == "jobs") return Json(Job(n));
                return Json(new { id = "estimate-" + n, company_id = "murfreesboro-test", estimate_number = n,
                    customer = Customer, address = Address, options = new[] { new { id = "option-" + n } } });
            }

            var number = parts[3][^1..];
            if (parts.Length == 5)
                return Envelope(new[] { Photo(number, "old", "2026-12-13T20:05:00Z"),
                    Photo(number, "new", "2026-12-13T20:15:00Z") });
            if (request.Method == HttpMethod.Patch)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
                Names[number] = json.RootElement.GetProperty("project").GetProperty("name").GetString()!;
            }
            return Envelope(new { id = "project-" + number, company_id = "camera-account", name = Names[number],
                integrations = System.Array.Empty<object>(),
                description = $"CCD source record | Housecall Pro location: {locationName} | Location ID: murfreesboro-test | Estimate ID: estimate-" + number });
        }

        private static object Photo(string project, string id, string created) => new
        {
            id, project_id = "project-" + project, company_id = "camera-account",
            created_at = created, uris = new[] { new { type = "original", url = "https://img.companycam.com/example.jpg" } }
        };

        private static HttpResponseMessage Envelope(object data) =>
            Json(new { data, errors = System.Array.Empty<object>(), meta = new { has_next = false } });

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
