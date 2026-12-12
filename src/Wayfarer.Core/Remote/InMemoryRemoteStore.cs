using System.Runtime.CompilerServices;
using System.Security.Cryptography;

namespace Wayfarer.Core.Remote;

/// <summary>In-memory store used by tests and dry runs.</summary>
public sealed class InMemoryRemoteStore : IRemoteStore
{
    sealed record Blob(byte[] Data, RemoteItem Item);

    readonly Dictionary<string, Blob> _blobs = new(StringComparer.Ordinal);
    readonly object _lock = new();
    long _etag;
    public int ListCalls, DownloadCalls, UploadCalls, CopyCalls;
    public bool Offline;
    /// <summary>When false, uploads do not record an MD5 (like some other tools).</summary>
    public bool StoreMd5 = true;

    string NextEtag() => "0x" + Interlocked.Increment(ref _etag).ToString("X8");
    void CheckOnline() { if (Offline) throw new IOException("offline"); }

    public async IAsyncEnumerable<RemoteItem> ListAsync([EnumeratorCancellation] CancellationToken ct)
    {
        CheckOnline();
        Interlocked.Increment(ref ListCalls);
        List<RemoteItem> items;
        lock (_lock) items = _blobs.Values.Select(b => b.Item).OrderBy(i => i.Path, StringComparer.Ordinal).ToList();
        foreach (var i in items) yield return i;
        await Task.CompletedTask;
    }

    public Task<RemoteItem?> GetAsync(string path, CancellationToken ct)
    {
        CheckOnline();
        lock (_lock) return Task.FromResult(_blobs.TryGetValue(path, out var b) ? b.Item : null);
    }

    public async Task<RemoteItem> UploadAsync(string path, Stream content, long mtimeTicks, string? contentMd5,
        UploadCondition condition, string? etag, CancellationToken ct)
    {
        CheckOnline();
        Interlocked.Increment(ref UploadCalls);
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        lock (_lock)
        {
            _blobs.TryGetValue(path, out var existing);
            if (condition == UploadCondition.IfNotExists && existing is not null)
                throw new RemotePreconditionFailedException($"{path} already exists");
            if (condition == UploadCondition.IfMatch && existing?.Item.ETag != etag)
                throw new RemotePreconditionFailedException($"{path} changed");
            return Put(path, ms.ToArray(), mtimeTicks, false);
        }
    }

    RemoteItem Put(string path, byte[] data, long? mtimeTicks, bool dir)
    {
        var item = new RemoteItem(path, dir, data.Length, NextEtag(), DateTimeOffset.UtcNow,
            StoreMd5 && !dir ? Convert.ToBase64String(MD5.HashData(data)) : null, mtimeTicks);
        _blobs[path] = new Blob(data, item);
        return item;
    }

    public async Task DownloadAsync(string path, string? etag, long offset, long? length, Stream destination, CancellationToken ct)
    {
        CheckOnline();
        Interlocked.Increment(ref DownloadCalls);
        byte[] data;
        lock (_lock)
        {
            if (!_blobs.TryGetValue(path, out var b)) throw new RemoteNotFoundException(path);
            if (etag is not null && b.Item.ETag != etag) throw new RemotePreconditionFailedException($"{path} changed");
            data = b.Data;
        }
        var len = (int)Math.Min(length ?? long.MaxValue, data.Length - offset);
        await destination.WriteAsync(data.AsMemory((int)offset, len), ct);
    }

    public Task DeleteAsync(string path, string? ifMatchEtag, CancellationToken ct)
    {
        CheckOnline();
        lock (_lock)
        {
            if (_blobs.TryGetValue(path, out var b))
            {
                if (ifMatchEtag is not null && b.Item.ETag != ifMatchEtag)
                    throw new RemotePreconditionFailedException($"{path} changed");
                _blobs.Remove(path);
            }
        }
        return Task.CompletedTask;
    }

    public Task<RemoteItem> CreateDirectoryAsync(string path, CancellationToken ct)
    {
        CheckOnline();
        lock (_lock)
        {
            if (_blobs.TryGetValue(path, out var b) && b.Item.IsDirectory) return Task.FromResult(b.Item);
            var item = Put(path, [], null, true) with { OwnMarker = true };
            _blobs[path] = new Blob([], item);
            return Task.FromResult(item);
        }
    }

    public Task<RemoteItem> CopyAsync(string sourcePath, string sourceEtag, string destinationPath, CancellationToken ct)
    {
        CheckOnline();
        Interlocked.Increment(ref CopyCalls);
        lock (_lock)
        {
            if (!_blobs.TryGetValue(sourcePath, out var b)) throw new RemoteNotFoundException(sourcePath);
            if (b.Item.ETag != sourceEtag) throw new RemotePreconditionFailedException($"{sourcePath} changed");
            return Task.FromResult(Put(destinationPath, b.Data, b.Item.SourceMtimeTicks, false));
        }
    }

    public Task TestAsync(CancellationToken ct) { CheckOnline(); return Task.CompletedTask; }

    // Helpers that act like "someone else" changing the container.
    public RemoteItem PutText(string path, string text, long? mtimeTicks = null)
    {
        lock (_lock) return Put(path, System.Text.Encoding.UTF8.GetBytes(text), mtimeTicks, false);
    }
    public RemoteItem PutBytes(string path, byte[] data) { lock (_lock) return Put(path, data, null, false); }
    /// <summary>A folder marker written by another tool.</summary>
    public RemoteItem PutForeignMarker(string path) { lock (_lock) return Put(path, [], null, true); }
    public void Remove(string path) { lock (_lock) _blobs.Remove(path); }
    public bool Exists(string path) { lock (_lock) return _blobs.ContainsKey(path); }
    public string? ReadText(string path)
    {
        lock (_lock) return _blobs.TryGetValue(path, out var b) ? System.Text.Encoding.UTF8.GetString(b.Data) : null;
    }
    public IReadOnlyList<string> Paths { get { lock (_lock) return _blobs.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(); } }
}
