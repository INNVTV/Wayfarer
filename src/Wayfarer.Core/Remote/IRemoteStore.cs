namespace Wayfarer.Core.Remote;

public enum UploadCondition { None, IfMatch, IfNotExists }

/// <summary>One blob container (optionally a prefix inside it), addressed with relative '/' paths.</summary>
public interface IRemoteStore
{
    IAsyncEnumerable<RemoteItem> ListAsync(CancellationToken ct);
    Task<RemoteItem?> GetAsync(string path, CancellationToken ct);
    Task<RemoteItem> UploadAsync(string path, Stream content, long mtimeTicks, string? contentMd5,
        UploadCondition condition, string? etag, CancellationToken ct);
    /// <summary>Writes blob bytes to <paramref name="destination"/>. Fails if the blob no longer has <paramref name="etag"/>.</summary>
    Task DownloadAsync(string path, string? etag, long offset, long? length, Stream destination, CancellationToken ct);
    Task DeleteAsync(string path, string? ifMatchEtag, CancellationToken ct);
    Task<RemoteItem> CreateDirectoryAsync(string path, CancellationToken ct);
    Task<RemoteItem> CopyAsync(string sourcePath, string sourceEtag, string destinationPath, CancellationToken ct);
    /// <summary>Cheap check that the account, key and container work.</summary>
    Task TestAsync(CancellationToken ct);
}
