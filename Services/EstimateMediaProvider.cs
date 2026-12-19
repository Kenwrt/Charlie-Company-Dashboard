using System.Net.Http.Json;
using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CharleyCompany.Dashboard.Web.Data;
using CharleyCompany.Dashboard.Web.Options;
using Microsoft.Extensions.Options;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class EstimateMediaProvider(IHttpClientFactory clients, IOptions<HousecallProOptions> hcp,
    IOptions<CompanyCamOptions> companyCam, IOptions<EstimateMediaPilotOptions> pilot)
{
    internal const int MaxBytes = 25 * 1024 * 1024;

    internal async Task<JsonElement> EstimateAsync(string company, string estimate, CancellationToken ct)
    {
        var path = $"estimates/{Segment(estimate)}?expand%5B%5D=attachments";
        var result = await HousecallAsync(company, HttpMethod.Get, path, null, ct);
        if (Text(result, "id") != estimate || Text(result, "company_id") != company)
            throw new PilotMediaException("The umbrella API returned an estimate outside the configured location.");
        return result;
    }

    internal async Task<JsonElement> JobAsync(string company, string job, CancellationToken ct)
    {
        var result = await HousecallAsync(company, HttpMethod.Get,
            $"jobs/{Segment(job)}?expand%5B%5D=attachments", null, ct);
        if (Text(result, "id") != job || Text(result, "company_id") != company ||
            Property(result, "attachments").ValueKind != JsonValueKind.Array)
            throw new PilotMediaException("Housecall Pro did not return the exact job and its attachments.");
        return result;
    }

    internal async Task<IReadOnlyList<HousecallProEstimate>> ListRecentEstimatesAsync(
        string company, DateTimeOffset start, CancellationToken ct)
    {
        var estimates = new Dictionary<string, HousecallProEstimate>(StringComparer.Ordinal);
        var previous = DateTimeOffset.MaxValue;
        for (var page = 1; ; page++)
        {
            var result = await HousecallAsync(company, HttpMethod.Get,
                $"estimates?sort_by=created_at&sort_direction=desc&page={page}&page_size=100", null, ct);
            if (Property(result, "estimates").ValueKind != JsonValueKind.Array ||
                !int.TryParse(Text(result, "total_pages"), out var totalPages) || totalPages < 0)
                throw new PilotMediaException("Housecall Pro estimate pagination could not be verified.");
            var reachedCutoff = false;
            foreach (var estimate in Array(result, "estimates"))
            {
                var id = Text(estimate, "id");
                if (id is null || company != Text(estimate, "company_id") ||
                    !DateTimeOffset.TryParse(Text(estimate, "created_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var created) || created > previous)
                    throw new PilotMediaException("Housecall Pro did not return scoped estimates in creation order.");
                previous = created;
                if (created < start)
                {
                    reachedCutoff = true;
                    continue;
                }
                var number = Text(estimate, "estimate_number");
                if (string.IsNullOrWhiteSpace(number)) continue;
                var customer = Property(estimate, "customer");
                var address = Property(estimate, "address");
                estimates.TryAdd(id, new HousecallProEstimate
                {
                    ExternalId = id, EstimateNumber = number, EstimateDate = created,
                    CustomerName = Text(customer, "display_name") ?? string.Join(" ",
                        new[] { Text(customer, "first_name"), Text(customer, "last_name") }.OfType<string>()),
                    CustomerAddress = string.Join(", ", new[] { Text(address, "street") ?? Text(address, "street_line_1"),
                        Text(address, "city"), Text(address, "state"), Text(address, "zip") }.OfType<string>())
                });
            }
            if (reachedCutoff || page >= totalPages) return estimates.Values.ToArray();
        }
    }

    internal async Task<IReadOnlyList<JsonElement>> ListConvertedJobsAsync(string company, CancellationToken ct)
    {
        var jobs = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        for (var page = 1; ; page++)
        {
            var result = await HousecallAsync(company, HttpMethod.Get, $"jobs?page={page}&page_size=100", null, ct);
            if (Property(result, "jobs").ValueKind != JsonValueKind.Array ||
                Property(result, "total_pages").ValueKind != JsonValueKind.Number ||
                !Property(result, "total_pages").TryGetInt32(out var totalPages) || totalPages < 0)
                throw new PilotMediaException("Housecall Pro job pagination could not be verified.");
            foreach (var job in Array(result, "jobs"))
            {
                var id = Text(job, "id");
                if (id is null || Text(job, "company_id") != company)
                    throw new PilotMediaException("Housecall Pro returned a job outside the configured location.");
                if (Text(job, "original_estimate_id") is not null || Array(job, "original_estimate_uuids").Length > 0)
                    jobs.TryAdd(id, job);
            }
            if (page >= totalPages) return jobs.Values.ToArray();
        }
    }

    internal Task<JsonElement> ProjectAsync(string project, CancellationToken ct) =>
        CamAsync(HttpMethod.Get, $"projects/{Segment(project)}", null, ct);

    internal Task<JsonElement> RenameProjectAsync(string project, string name, CancellationToken ct) =>
        CamAsync(HttpMethod.Patch, $"projects/{Segment(project)}", new { project = new { name } }, ct);

    internal Task UploadJobAsync(string company, string job, string filename, MediaBytes media, CancellationToken ct) =>
        UploadAttachmentAsync(company, $"jobs/{Segment(job)}/attachments", filename, media, ct);

    internal async Task<string> VerifyCompanyCamAccountAsync(CancellationToken ct)
    {
        var company = await CamAsync(HttpMethod.Get, "companies/current", null, ct);
        var id = Text(company, "id");
        if (id is null || id != pilot.Value.SharedCompanyCamAccountId)
            throw new PilotMediaException("The shared CompanyCam key does not match the configured account ID.");
        return id;
    }

    internal async Task<string> CreateProjectAsync(JsonElement estimate, string name, CancellationToken ct)
    {
        var address = Property(estimate, "address");
        var street = Text(address, "street") ?? Text(address, "street_line_1");
        var city = Text(address, "city");
        var state = Text(address, "state");
        if (street is null || city is null || state is null)
            throw new PilotMediaException("The estimate needs a street, city, and state before creating its CompanyCam project.");

        var result = await CamAsync(HttpMethod.Post, "projects", new
        {
            project = new { name, street_address_1 = street, city, state, postal_code = Text(address, "zip"),
                country = Text(address, "country") ?? "US" }
        }, ct);
        var projectId = Text(result, "id");
        if (projectId is null || Text(result, "company_id") != pilot.Value.SharedCompanyCamAccountId)
            throw new PilotMediaException("CompanyCam project creation needs review.");
        return projectId;
    }

    internal async Task<string> RestorePhotoAsync(string project,MediaBytes media,DateTimeOffset captured,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,$"projects/{Segment(project)}/photos");
        request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",companyCam.Value.ApplicationKey);
        using var body=new MultipartFormDataContent();
        var file=new ByteArrayContent(media.Bytes);
        file.Headers.ContentType=new MediaTypeHeaderValue(media.ContentType);
        body.Add(file,"photo[photo_data]","dashboard."+media.Extension);
        body.Add(new StringContent(captured.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture)),"photo[captured_at]");
        request.Content=body;
        using var client=clients.CreateClient("CompanyCam");
        using var response=await client.SendAsync(request,ct);
        response.EnsureSuccessStatusCode();
        using var result=await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct),cancellationToken:ct);
        var photo=Property(result.RootElement,"data");
        if (Text(photo,"company_id")!=pilot.Value.SharedCompanyCamAccountId || Text(photo,"project_id")!=project ||
            Text(photo,"id") is not {Length:>0} id) throw new InvalidDataException();
        return id;
    }

    internal Task<JsonElement> SaveSourceAsync(EstimateMediaLink link, string locationName, CancellationToken ct) =>
        CamAsync(HttpMethod.Patch, $"projects/{Segment(link.ProjectId!)}/description", new
        {
            description = $"CCD source record | Housecall Pro location: {locationName} | Location ID: {link.CompanyId} | Estimate ID: {link.EstimateId}"
        }, ct);

    internal async Task<IReadOnlyList<SourceMedia>> ReadMediaAsync(string project, string resource, CancellationToken ct)
    {
        var output = new List<SourceMedia>();
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var path = $"projects/{Segment(project)}/{resource}?limit=50";
            if (cursor is not null) path += $"&after={Segment(cursor)}";
            var envelope = await CamEnvelopeAsync(HttpMethod.Get, path, null, ct);
            foreach (var row in Array(envelope, "data"))
            {
                var id = Text(row, "id");
                if (id is null || Text(row, "project_id") != project ||
                    Text(row, "company_id") != pilot.Value.SharedCompanyCamAccountId)
                    throw new PilotMediaException("CompanyCam returned media outside the expected project or account.");
                var url = resource == "videos" ? Text(row, "playback_url") :
                    Array(row, "uris").Where(item => Text(item, "type") == "original")
                        .Select(item => Text(item, "url") ?? Text(item, "uri")).FirstOrDefault();
                if (url is null) continue;
                var captured = DateTimeOffset.TryParse(Text(row, "captured_at"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp.ToUniversalTime() : DateTimeOffset.UtcNow;
                DateTimeOffset? created = DateTimeOffset.TryParse(Text(row, "created_at"), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var added) ? added.ToUniversalTime() : null;
                output.Add(new(id, resource == "videos" ? "video" : "photo", url, captured, created));
            }
            var meta = Property(envelope, "meta");
            if (Property(meta, "has_next").ValueKind == JsonValueKind.False) return output;
            cursor = Text(meta, "next_cursor");
            if (cursor is null || !cursors.Add(cursor)) break;
        }
        throw new PilotMediaException("CompanyCam media could not be fully paginated.");
    }

    internal async Task<MediaBytes> DownloadAsync(SourceMedia media, CancellationToken ct)
    {
        var host = media.Kind == "photo" ? "img.companycam.com" : "companycam-video.s3.amazonaws.com";
        if (!Uri.TryCreate(media.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != host || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
            throw new PilotMediaException("The media host is outside the CompanyCam pilot allowlist.");

        using var client = clients.CreateClient("CompanyCam");
        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new PilotMediaException("CompanyCam media could not be downloaded.");
        if (response.Content.Headers.ContentLength > MaxBytes) throw new PilotMediaException("The pilot limits media to 25 MiB.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > MaxBytes) throw new PilotMediaException("The pilot limits media to 25 MiB.");
            buffer.Write(chunk, 0, count);
        }
        var bytes = buffer.ToArray();
        if (media.Kind == "video" && bytes.Length >= 12 && bytes.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            return new(bytes, "video/mp4", "mp4");
        if (media.Kind == "photo")
        {
            if (bytes.AsSpan().StartsWith(new byte[] { 255, 216, 255 })) return new(bytes, "image/jpeg", "jpg");
            if (bytes.AsSpan().StartsWith(new byte[] { 137,80,78,71,13,10,26,10 })) return new(bytes, "image/png", "png");
            if (bytes.Length >= 12 && bytes.AsSpan().StartsWith("RIFF"u8) && bytes.AsSpan(8,4).SequenceEqual("WEBP"u8))
                return new(bytes, "image/webp", "webp");
        }
        throw new PilotMediaException("This file type is outside the pilot's supported image and MP4 formats.");
    }

    internal Task UploadAsync(EstimateMediaLink link, string optionId, string filename, MediaBytes media, CancellationToken ct) =>
        UploadAttachmentAsync(link.CompanyId,
            $"estimates/{Segment(link.EstimateId)}/options/{Segment(optionId)}/attachments", filename, media, ct);

    private async Task UploadAttachmentAsync(string company, string path, string filename, MediaBytes media, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        using var file = new ByteArrayContent(media.Bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(media.ContentType);
        form.Add(file, "file", filename);
        await HousecallAsync(company, HttpMethod.Post, path, form, ct);
    }

    internal static string Filename(EstimateMediaLink link, string option, string kind, string source, string extension)
    {
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { link.CompanyId, link.EstimateId, option, link.ProjectId, kind, source })))).ToLowerInvariant();
        var sourceName = kind == "design" ? "centcom" : "companycam";
        return $"ccd-{sourceName}-{digest[..32]}.{extension}";
    }

    private async Task<JsonElement> HousecallAsync(string company, HttpMethod method, string path,
        HttpContent? body, CancellationToken ct)
    {
        var settings = hcp.Value.Ccvg;
        if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.ApiKey) || settings.ApiKey.Contains("PLACEHOLDER", StringComparison.OrdinalIgnoreCase))
            throw new PilotMediaException("The Housecall Pro umbrella connection is unavailable.");
        using var client = clients.CreateClient("HcpCcvg");
        using var request = new HttpRequestMessage(method, "https://api.housecallpro.com/" + path) { Content = body };
        new HcpConnection(settings.ApiKey, company).Apply(request);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
            throw new PilotMediaException($"Housecall Pro returned HTTP {(int)response.StatusCode}.");
        if (method == HttpMethod.Post) return default;
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return json.RootElement.Clone();
    }

    private async Task<JsonElement> CamAsync(HttpMethod method, string path, object? body, CancellationToken ct) =>
        (await CamEnvelopeAsync(method, path, body, ct)).GetProperty("data");

    private async Task<JsonElement> CamEnvelopeAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var key = companyCam.Value.ApplicationKey;
        if (string.IsNullOrWhiteSpace(key)) throw new PilotMediaException("The shared CompanyCam connection is unavailable.");
        using var client = clients.CreateClient("CompanyCam");
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new PilotMediaException($"CompanyCam returned HTTP {(int)response.StatusCode}.");
        using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        if (Property(json.RootElement, "errors").ValueKind != JsonValueKind.Array ||
            json.RootElement.GetProperty("errors").GetArrayLength() != 0)
            throw new PilotMediaException("CompanyCam returned an invalid response.");
        return json.RootElement.Clone();
    }

    private static string Segment(string value) => Uri.EscapeDataString(value);
    internal static JsonElement Property(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) ? value : default;
    internal static string? Text(JsonElement item, string name)
    {
        var value = Property(item, name);
        return value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;
    }
    internal static JsonElement[] Array(JsonElement item, string name) =>
        Property(item, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray().ToArray() : [];
}

internal sealed record SourceMedia(string Id, string Kind, string Url, DateTimeOffset CapturedAt, DateTimeOffset? CreatedAt = null);
internal sealed record MediaBytes(byte[] Bytes, string ContentType, string Extension);
public sealed class PilotMediaException(string message) : Exception(message) { }
