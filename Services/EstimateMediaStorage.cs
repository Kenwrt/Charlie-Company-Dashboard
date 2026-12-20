using CharleyCompany.Dashboard.Web.Data;

namespace CharleyCompany.Dashboard.Web.Services;

public sealed class EstimateMediaStorage(IConfiguration configuration, DocumentObjectStore? archive=null)
{
    private static readonly (string Extension, string ContentType)[] PhotoFormats =
        [("jpg", "image/jpeg"), ("png", "image/png"), ("webp", "image/webp")];

    internal string Root => configuration["EstimateMediaPilot:StoragePath"] is { } path && Path.IsPathFullyQualified(path)
        ? Path.GetFullPath(path)
        : throw new PilotMediaException("CCD estimate media storage is not configured.");

    internal string DesignRoot => Path.Combine(Root, "design-photos");

    private string ItemDirectory(EstimateMediaItem item) =>
        Path.Combine(Root, "originals", item.LinkId.ToString(), item.Id.ToString());

    internal bool Contains(EstimateMediaItem item) => Find(item) is not null;

    private (string Path, string Extension, string ContentType)? Find(EstimateMediaItem item)
    {
        (string Extension, string ContentType)[] formats = item.Kind == "video" ? [("mp4", "video/mp4")] : PhotoFormats;
        foreach (var (extension, contentType) in formats)
        {
            var path = Path.Combine(ItemDirectory(item), $"original.{extension}");
            if (File.Exists(path)) return (path, extension, contentType);
        }
        return null;
    }

    internal static string ArchiveKey(EstimateMediaItem item) =>
        $"project-photos/v1/gallery/{item.LinkId}/{item.Id}";

    internal async Task<MediaBytes?> ReadAsync(EstimateMediaItem item, CancellationToken ct)
    {
        if (Find(item) is { } file)
            return new(await File.ReadAllBytesAsync(file.Path,ct),file.ContentType,file.Extension);
        if (item.Kind!="photo" || item.RemovedAt!=null || archive?.IsConfigured!=true) return null;
        try
        {
            using var response=await archive.GetAsync(ArchiveKey(item),ct);
            var format=PhotoFormats.FirstOrDefault(x=>x.ContentType==response.Headers.ContentType);
            if (format.Extension==null || response.ContentLength is <=0 or >67108864) return null;
            using var buffer=new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer,ct);
            if (buffer.Length!=response.ContentLength) throw new InvalidDataException();
            return new(buffer.ToArray(),format.ContentType,format.Extension);
        }
        catch (Amazon.S3.AmazonS3Exception ex) when (ex.StatusCode==System.Net.HttpStatusCode.NotFound) { return null; }
    }

    internal async Task SaveAsync(EstimateMediaItem item, MediaBytes media, CancellationToken ct)
    {
        var directory = ItemDirectory(item);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"original.{media.Extension}");
        if (File.Exists(path)) return;
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, media.Bytes, ct);
            try { File.Move(temporary, path); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
    }
}
