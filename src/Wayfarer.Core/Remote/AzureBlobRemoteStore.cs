using System.Runtime.CompilerServices;
using Azure;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace Wayfarer.Core.Remote;

/// <summary>Azure Blob Storage container accessed with an account name and key.</summary>
public sealed class AzureBlobRemoteStore : IRemoteStore
{
    public const string FolderMetadataKey = "hdi_isfolder";
    public const string MtimeMetadataKey = "wayfarer_mtime";
    /// <summary>Marks a folder marker as created by Wayfarer, so it may be removed once the folder has content.</summary>
    public const string OwnMarkerMetadataKey = "wayfarer_folder";

    static bool IsOwn(IDictionary<string, string>? metadata) => metadata is not null && metadata.ContainsKey(OwnMarkerMetadataKey);

    readonly BlobContainerClient _container;
    readonly string _prefix;

    public AzureBlobRemoteStore(string accountName, string accountKey, string container, string? prefix = null,
        string endpointSuffix = "core.windows.net", Uri? serviceUri = null, int maxRetries = 4)
    {
        var service = serviceUri ?? new Uri($"https://{accountName}.blob.{endpointSuffix}");
        var uri = new Uri(service.AbsoluteUri.TrimEnd('/') + "/" + container);
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = maxRetries;
        options.Retry.NetworkTimeout = TimeSpan.FromMinutes(5);
        _container = new BlobContainerClient(uri, new StorageSharedKeyCredential(accountName, accountKey), options);
        _prefix = string.IsNullOrWhiteSpace(prefix) ? "" : prefix.Trim('/') + "/";
    }

    string Full(string path) => _prefix + path;
    BlobClient Blob(string path) => _container.GetBlobClient(Full(path));
    static string Norm(ETag etag) => etag.ToString().Trim('"');

    public async Task TestAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var _ in _container.GetBlobsAsync(BlobTraits.None, BlobStates.None, _prefix.Length > 0 ? _prefix : null, ct)
                               .AsPages(pageSizeHint: 1).WithCancellation(ct))
                break;
        }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, _container.Name); }
    }

    public async Task CreateContainerAsync(CancellationToken ct)
    {
        try { await _container.CreateIfNotExistsAsync(cancellationToken: ct); }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, _container.Name); }
    }

    public async IAsyncEnumerable<RemoteItem> ListAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var pages = _container.GetBlobsAsync(BlobTraits.Metadata, BlobStates.None, _prefix.Length > 0 ? _prefix : null, ct);
        await using var e = pages.GetAsyncEnumerator(ct);
        while (true)
        {
            try { if (!await e.MoveNextAsync()) break; }
            catch (Exception ex) when (ex is not OperationCanceledException) { throw Translate(ex, _container.Name); }
            var b = e.Current;
            var name = b.Name[_prefix.Length..];
            var isDir = b.Metadata is not null && b.Metadata.TryGetValue(FolderMetadataKey, out var v) &&
                        string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            if (name.EndsWith('/')) { isDir = true; name = name.TrimEnd('/'); }
            if (name.Length == 0) continue;
            yield return new RemoteItem(name, isDir, b.Properties.ContentLength ?? 0,
                b.Properties.ETag is { } tag ? Norm(tag) : "", b.Properties.LastModified ?? DateTimeOffset.MinValue,
                b.Properties.ContentHash is { Length: > 0 } h ? Convert.ToBase64String(h) : null,
                ParseMtime(b.Metadata), isDir && IsOwn(b.Metadata));
        }
    }

    static long? ParseMtime(IDictionary<string, string>? metadata) =>
        metadata is not null && metadata.TryGetValue(MtimeMetadataKey, out var s) && long.TryParse(s, out var t) && t > 0
            ? t : null;

    public async Task<RemoteItem?> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            var p = (await Blob(path).GetPropertiesAsync(cancellationToken: ct)).Value;
            var isDir = p.Metadata.TryGetValue(FolderMetadataKey, out var v) && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
            return new RemoteItem(path, isDir, p.ContentLength, Norm(p.ETag), p.LastModified,
                p.ContentHash is { Length: > 0 } h ? Convert.ToBase64String(h) : null, ParseMtime(p.Metadata),
                isDir && IsOwn(p.Metadata));
        }
        catch (RequestFailedException e) when (e.Status == 404) { return null; }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, path); }
    }

    public async Task<RemoteItem> UploadAsync(string path, Stream content, long mtimeTicks, string? contentMd5,
        UploadCondition condition, string? etag, CancellationToken ct)
    {
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders
            {
                ContentType = MimeTypes.ForPath(path),
                ContentHash = contentMd5 is null ? null : Convert.FromBase64String(contentMd5),
            },
            Metadata = new Dictionary<string, string> { [MtimeMetadataKey] = mtimeTicks.ToString() },
            Conditions = condition switch
            {
                UploadCondition.IfMatch => new BlobRequestConditions { IfMatch = new ETag(etag!) },
                UploadCondition.IfNotExists => new BlobRequestConditions { IfNoneMatch = ETag.All },
                _ => null,
            },
            TransferOptions = new StorageTransferOptions
            {
                MaximumConcurrency = 4, InitialTransferSize = 8 * 1024 * 1024, MaximumTransferSize = 8 * 1024 * 1024,
            },
        };
        try
        {
            var info = (await Blob(path).UploadAsync(content, options, ct)).Value;
            var size = content.CanSeek ? content.Length : 0;
            return new RemoteItem(path, false, size, Norm(info.ETag), info.LastModified, contentMd5, mtimeTicks);
        }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, path); }
    }

    public async Task DownloadAsync(string path, string? etag, long offset, long? length, Stream destination, CancellationToken ct)
    {
        if (length == 0) return;
        try
        {
            var options = new BlobDownloadOptions();
            if (offset != 0 || length is not null) options.Range = new HttpRange(offset, length);
            if (etag is not null) options.Conditions = new BlobRequestConditions { IfMatch = new ETag(etag) };
            using var result = (await Blob(path).DownloadStreamingAsync(options, ct)).Value;
            await result.Content.CopyToAsync(destination, 81920, ct);
        }
        // An empty blob cannot satisfy a range request; there is nothing to copy.
        catch (RequestFailedException e) when (e.Status == 416) { }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, path); }
    }

    public async Task DeleteAsync(string path, string? ifMatchEtag, CancellationToken ct)
    {
        try
        {
            await Blob(path).DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots,
                ifMatchEtag is null ? null : new BlobRequestConditions { IfMatch = new ETag(ifMatchEtag) }, ct);
        }
        catch (RequestFailedException e) when (e.Status == 404) { }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, path); }
    }

    public async Task<RemoteItem> CreateDirectoryAsync(string path, CancellationToken ct)
    {
        try
        {
            var options = new BlobUploadOptions
            {
                Metadata = new Dictionary<string, string> { [FolderMetadataKey] = "true", [OwnMarkerMetadataKey] = "1" },
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            };
            var info = (await Blob(path).UploadAsync(new MemoryStream(), options, ct)).Value;
            return new RemoteItem(path, true, 0, Norm(info.ETag), info.LastModified, null, null, true);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            return await GetAsync(path, ct) ?? throw Translate((Exception)e, path);
        }
        catch (Exception e) when (e is not OperationCanceledException) { throw Translate(e, path); }
    }

    public async Task<RemoteItem> CopyAsync(string sourcePath, string sourceEtag, string destinationPath, CancellationToken ct)
    {
        try
        {
            var op = await Blob(destinationPath).StartCopyFromUriAsync(Blob(sourcePath).Uri,
                new BlobCopyFromUriOptions { SourceConditions = new BlobRequestConditions { IfMatch = new ETag(sourceEtag) } }, ct);
            await op.WaitForCompletionAsync(ct);
            return await GetAsync(destinationPath, ct) ?? throw new RemoteNotFoundException(destinationPath);
        }
        catch (Exception e) when (e is not OperationCanceledException and not RemoteNotFoundException) { throw Translate(e, sourcePath); }
    }

    /// <summary>The underlying cause in one short line (the SDK wraps it in retry summaries).</summary>
    static string Reason(Exception ex)
    {
        while (true)
        {
            if (ex is AggregateException { InnerExceptions.Count: > 0 } aggregate) ex = aggregate.InnerExceptions[0];
            else if (ex.InnerException is not null && ex is not RequestFailedException { Status: > 0 }) ex = ex.InnerException;
            else break;
        }
        return ex.Message.Split('\n')[0].Trim();
    }

    static Exception Translate(Exception ex, string path)
    {
        if (ex is not RequestFailedException e)
            return ex is RemotePreconditionFailedException or RemoteNotFoundException or RemoteUnavailableException or UnauthorizedAccessException
                ? ex
                : new RemoteUnavailableException("Cannot reach the storage account: " + Reason(ex), ex);
        return e.Status switch
        {
            412 or 409 => new RemotePreconditionFailedException($"{path}: changed in the container ({e.ErrorCode})", e),
            404 when e.ErrorCode == "ContainerNotFound" => new RemoteContainerMissingException("The container does not exist in this storage account.", e),
            404 => new RemoteNotFoundException($"{path}: not found in the container ({e.ErrorCode})", e),
            403 => new UnauthorizedAccessException("Azure rejected the account name or key (403 " + e.ErrorCode + ").", e),
            0 or >= 500 => new RemoteUnavailableException("Cannot reach the storage account: " + Reason(e), e),
            _ => new IOException($"Azure Blob Storage error {e.Status} {e.ErrorCode} for {path}", e),
        };
    }
}

static class MimeTypes
{
    static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = "text/plain", [".htm"] = "text/html", [".html"] = "text/html", [".css"] = "text/css",
        [".js"] = "text/javascript", [".json"] = "application/json", [".xml"] = "application/xml",
        [".csv"] = "text/csv", [".md"] = "text/markdown", [".pdf"] = "application/pdf",
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".svg"] = "image/svg+xml", [".webp"] = "image/webp", [".ico"] = "image/x-icon",
        [".mp4"] = "video/mp4", [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".zip"] = "application/zip",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
    };

    public static string ForPath(string path) =>
        Map.TryGetValue(Path.GetExtension(path), out var t) ? t : "application/octet-stream";
}
