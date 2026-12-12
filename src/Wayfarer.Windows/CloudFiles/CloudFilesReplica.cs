using System.Collections.Concurrent;
using System.Threading.Channels;
using Windows.Win32.Storage.CloudFilters;
using Wayfarer.Core;
using Wayfarer.Core.Local;

namespace Wayfarer.Windows.CloudFiles;

/// <summary>
/// A local folder that is a Windows cloud sync root. Remote files appear as online-only placeholders
/// and download when opened; Explorer shows sync status and offers "Always keep on this device" and
/// "Free up space".
/// </summary>
public sealed class CloudFilesReplica : PlainLocalReplica, IDisposable
{
    readonly ConcurrentDictionary<string, byte> _knownDirectories = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (int Attrs, long Size, long Mtime)> _pinSeen = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _hydrating = new(StringComparer.OrdinalIgnoreCase);
    readonly Channel<string> _hydrateQueue = Channel.CreateUnbounded<string>();
    readonly CancellationTokenSource _closing = new();

    /// <summary>Non-fatal problems (a file in use, for example).</summary>
    public Action<string, Exception>? Warning { get; set; }

    public CloudFilesReplica(string rootPath) : base(rootPath)
    {
        _ = Task.Run(HydrateLoopAsync);
    }

    static bool OnlineOnly(FileAttributes attrs) => ((int)attrs & (Cf.AttrRecallOnDataAccess | Cf.AttrOffline)) != 0;

    protected override LocalItem ToItem(string rel, FileInfo file) =>
        new(rel, false, file.Length, file.LastWriteTimeUtc.Ticks, OnlineOnly(file.Attributes));

    public override async Task<LocalItem> MaterializeAsync(RemoteItem remote, LocalItem? expected,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        var path = expected?.Path ?? remote.Path;
        var full = Full(path);
        var current = Stat(path);
        if (!Same(current, expected)) throw new LocalChangedException($"{path} changed locally during sync");
        var mtime = ToDateTime(remote.EffectiveMtimeTicks);

        if (current is null)
        {
            // New in the container: show it without downloading it.
            var parent = Path.GetDirectoryName(full)!;
            EnsureDirectoryChain(parent);
            Cf.CreateFilePlaceholder(parent, Path.GetFileName(full), remote.Size, mtime, Cf.Identity(remote));
            return Stat(path) ?? throw new IOException($"{path} vanished after creating its placeholder");
        }

        var pinned = ((int)File.GetAttributes(full) & Cf.AttrPinned) != 0;
        bool dehydrated;
        long onDisk;
        using (var handle = Cf.Open(full))
        {
            var info = Cf.GetInfo(handle);
            dehydrated = info is not null && info.OnDiskDataSize < current.Size;
            onDisk = info?.OnDiskDataSize ?? 0;
        }
        if (dehydrated)
        {
            // Online-only stand-in: point it at the new version, still without downloading.
            if (onDisk > 0)
            {
                using var exclusive = Cf.OpenProtected(full, write: true, exclusive: true);
                Cf.Dehydrate(exclusive);
            }
            using var handle = Cf.Open(full);
            Cf.Update(handle, Cf.Metadata(remote.Size, mtime), Cf.Identity(remote), dehydrate: false);
        }
        if (dehydrated) return Stat(path) ?? throw new IOException($"{path} vanished after updating its placeholder");

        // The file is on disk: fetch the new version and swap it in.
        var result = await DownloadReplaceAsync(path, remote, expected, download, ct);
        Adopt(path, remote);
        if (pinned)
        {
            try
            {
                using var handle = Cf.Open(full);
                Cf.SetPin(handle, CF_PIN_STATE.CF_PIN_STATE_PINNED, false);
            }
            catch (Exception e) { Warning?.Invoke(path, e); }
        }
        return result;
    }

    public override void Adopt(string path, RemoteItem remote)
    {
        try
        {
            using var handle = Cf.Open(Full(path));
            var identity = Cf.Identity(remote);
            if (Cf.GetInfo(handle) is null) Cf.Convert(handle, identity);
            else
            {
                try { Cf.Update(handle, null, identity, dehydrate: false); }
                catch (IOException) { Cf.SetInSync(handle); }
            }
        }
        catch (Exception e) { Warning?.Invoke(path, e); }
    }

    public override void CreateDirectory(string path)
    {
        base.CreateDirectory(path);
        EnsureDirectoryChain(Full(path));
    }

    /// <summary>Makes every folder from the root down to <paramref name="fullPath"/> a synced placeholder.</summary>
    void EnsureDirectoryChain(string fullPath)
    {
        Directory.CreateDirectory(fullPath);
        var rel = Path.GetRelativePath(RootPath, fullPath);
        if (rel == "." || rel.StartsWith("..")) return;
        var current = RootPath;
        foreach (var segment in rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            current = Path.Combine(current, segment);
            EnsureDirectory(current, false);
        }
    }

    void EnsureDirectory(string fullPath, bool force)
    {
        if (!force && _knownDirectories.ContainsKey(fullPath)) return;
        try
        {
            using var handle = Cf.Open(fullPath);
            var info = Cf.GetInfo(handle);
            if (info is null) Cf.Convert(handle, Cf.DirectoryIdentity);
            else if (!info.InSync) Cf.SetInSync(handle);
            _knownDirectories[fullPath] = 0;
        }
        catch (Exception e) { Warning?.Invoke(fullPath, e); }
    }

    public override bool TryDeleteDirectory(string path)
    {
        var deleted = base.TryDeleteDirectory(path);
        if (deleted) _knownDirectories.TryRemove(Full(path), out _);
        return deleted;
    }

    public override RemoteRef? GetRemoteSource(string path)
    {
        try
        {
            using var handle = Cf.Open(Full(path), write: false);
            if (Cf.GetInfo(handle) is not { } info) return null;
            // An online-only file holds no local data, so it is by definition the blob it stands for.
            // (Windows clears the in-sync mark when a file is moved, so that mark alone is not enough.)
            var onlineOnly = info.OnDiskDataSize == 0 && new FileInfo(Full(path)).Length > 0;
            return onlineOnly || info.InSync ? Cf.ParseIdentity(info.Identity) : null;
        }
        catch (Exception) { return null; }
    }

    public override Task SettleAsync(IReadOnlyCollection<string>? paths, Func<string, BaseEntry?> lookup, CancellationToken ct) =>
        Task.Run(() =>
        {
            if (paths is not null)
                foreach (var p in paths)
                {
                    ct.ThrowIfCancellationRequested();
                    SettleOne(p, lookup);
                }
            Walk(new DirectoryInfo(RootPath), "", lookup, settle: paths is null, ct);
        }, ct);

    /// <summary>Gives a synced item its green check mark in Explorer.</summary>
    void SettleOne(string rel, Func<string, BaseEntry?> lookup)
    {
        var entry = lookup(rel);
        if (entry is null) return;
        var full = Full(rel);
        if (entry.IsDirectory)
        {
            if (Directory.Exists(full)) EnsureDirectory(full, true);
            return;
        }
        var file = new FileInfo(full);
        if (!file.Exists || file.Length != entry.Size || file.LastWriteTimeUtc.Ticks != entry.LocalMtimeTicks) return;
        try
        {
            using var handle = Cf.Open(full);
            var info = Cf.GetInfo(handle);
            if (info is null) Cf.Convert(handle, Cf.Identity(entry.Path, entry.ETag));
            else if (!info.InSync) Cf.SetInSync(handle);
        }
        catch (Exception) { /* in use; it is retried the next time the file changes */ }
    }

    /// <summary>
    /// Walks the tree to honour pin requests: pinned files are downloaded, files marked
    /// "Free up space" give their data back once they are safely in the container.
    /// </summary>
    void Walk(DirectoryInfo dir, string prefix, Func<string, BaseEntry?> lookup, bool settle, CancellationToken ct)
    {
        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos().ToList(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (var info in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (PathRules.IsIgnoredName(info.Name)) continue;
            var rel = prefix + info.Name;
            var attrs = (int)info.Attributes;
            if (settle) SettleOne(rel, lookup);
            if (info is DirectoryInfo sub)
            {
                if (IsLink(sub)) continue;
                Walk(sub, rel + "/", lookup, settle, ct);
                if ((attrs & Cf.AttrUnpinned) != 0) ResetPin(sub.FullName);
            }
            else if (info is FileInfo file && (attrs & (Cf.AttrPinned | Cf.AttrUnpinned)) != 0)
            {
                var key = (attrs, file.Length, file.LastWriteTimeUtc.Ticks);
                if (_pinSeen.TryGetValue(rel, out var seen) && seen == key) continue;
                try
                {
                    if (ApplyPin(rel, file, attrs, lookup)) _pinSeen[rel] = key;
                }
                catch (Exception) { /* in use; try again on the next pass */ }
            }
        }
    }

    /// <summary>Returns true when nothing more needs doing for this file in its current state.</summary>
    bool ApplyPin(string rel, FileInfo file, int attrs, Func<string, BaseEntry?> lookup)
    {
        if ((attrs & Cf.AttrPinned) != 0)
        {
            using var handle = Cf.Open(file.FullName);
            var info = Cf.GetInfo(handle);
            if (info is null || info.OnDiskDataSize >= file.Length) return true;
            QueueHydrate(file.FullName);
            return false;
        }
        var entry = lookup(rel);
        var synced = entry is not null && !entry.IsDirectory && entry.Size == file.Length &&
                     entry.LocalMtimeTicks == file.LastWriteTimeUtc.Ticks;
        if (!synced) return false; // never drop data that is not in the container yet
        using (var handle = Cf.OpenProtected(file.FullName, write: true, exclusive: true))
        {
            var info = Cf.GetInfo(handle);
            if (info is null || !info.InSync) return false;
            if (info.OnDiskDataSize > 0) Cf.Dehydrate(handle);
        }
        // "Free up space" is a one-time request: afterwards the file may be opened and kept again.
        ResetPin(file.FullName);
        return true;
    }

    void ResetPin(string fullPath)
    {
        try
        {
            using var handle = Cf.Open(fullPath);
            Cf.SetPin(handle, CF_PIN_STATE.CF_PIN_STATE_UNSPECIFIED, false);
        }
        catch (Exception) { }
    }

    void QueueHydrate(string fullPath)
    {
        if (_hydrating.TryAdd(fullPath, 0)) _hydrateQueue.Writer.TryWrite(fullPath);
    }

    async Task HydrateLoopAsync()
    {
        try
        {
            await foreach (var fullPath in _hydrateQueue.Reader.ReadAllAsync(_closing.Token))
            {
                try
                {
                    using var handle = Cf.OpenProtected(fullPath);
                    Cf.Hydrate(handle);
                }
                catch (Exception e) { Warning?.Invoke(fullPath, e); }
                finally { _hydrating.TryRemove(fullPath, out _); }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Explorer's "Always keep on this device" (true) or "Free up space" (false) for the whole folder or one item.</summary>
    public void SetPinned(string relativePath, bool pinned)
    {
        var full = string.IsNullOrEmpty(relativePath) ? RootPath : Full(relativePath);
        using var handle = Cf.Open(full);
        Cf.SetPin(handle, pinned ? CF_PIN_STATE.CF_PIN_STATE_PINNED : CF_PIN_STATE.CF_PIN_STATE_UNPINNED, recurse: true);
        _pinSeen.Clear();
    }

    /// <summary>
    /// Turns the folder back into an ordinary folder before the sync root is unregistered:
    /// downloaded files stay as normal files, online-only stand-ins are removed (their data stays in the container).
    /// </summary>
    public static void Detach(string rootPath)
    {
        if (!Directory.Exists(rootPath)) return;
        DetachDirectory(new DirectoryInfo(rootPath), isRoot: true);
    }

    static void DetachDirectory(DirectoryInfo dir, bool isRoot)
    {
        IEnumerable<FileSystemInfo> entries;
        try { entries = dir.EnumerateFileSystemInfos().ToList(); }
        catch (Exception) { return; }
        foreach (var info in entries)
        {
            try
            {
                if (info is DirectoryInfo sub)
                {
                    if (sub.LinkTarget is null) DetachDirectory(sub, false);
                    continue;
                }
                var file = (FileInfo)info;
                var remove = false;
                using (var handle = Cf.Open(file.FullName))
                {
                    var p = Cf.GetInfo(handle);
                    if (p is null) continue;
                    if (p.OnDiskDataSize < file.Length) remove = true;
                    else Cf.Revert(handle);
                }
                if (remove) file.Delete();
            }
            catch (Exception) { /* leave the item as it is */ }
        }
        if (isRoot) return;
        try
        {
            using var handle = Cf.Open(dir.FullName);
            if (Cf.GetInfo(handle) is not null) Cf.Revert(handle);
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _closing.Cancel();
        _hydrateQueue.Writer.TryComplete();
    }
}
