using System.Security.Cryptography;
using Wayfarer.Core.Local;
using Wayfarer.Core.Remote;
using Wayfarer.Core.State;

namespace Wayfarer.Core.Sync;

public sealed class SyncOptions
{
    public int Parallelism { get; set; } = 4;
    public string MachineName { get; set; } = Environment.MachineName;
    /// <summary>A pass that would empty one whole side is refused when at least this many files were synced before.</summary>
    public int MassDeleteThreshold { get; set; } = 5;
}

/// <summary>
/// Two-way reconciliation of a local folder and a blob container against the last agreed ("base") state.
/// </summary>
public sealed class SyncEngine
{
    readonly ILocalReplica _local;
    readonly IRemoteStore _remote;
    readonly IStateStore _state;
    readonly SyncOptions _options;
    readonly Action<SyncActivity>? _activity;
    readonly object _gate = new();

    Dictionary<string, BaseEntry>? _base;
    Dictionary<string, RemoteItem>? _remoteFiles;
    Dictionary<string, RemoteItem>? _remoteMarkers;
    List<SyncIssue> _remoteIssues = new();

    public SyncEngine(ILocalReplica local, IRemoteStore remote, IStateStore state, SyncOptions? options = null,
        Action<SyncActivity>? activity = null)
    {
        _local = local;
        _remote = remote;
        _state = state;
        _options = options ?? new SyncOptions();
        _activity = activity;
    }

    /// <summary>True when the cached container listing is known to be out of date.</summary>
    public bool RemoteStale { get; private set; } = true;

    public BaseEntry? GetBase(string path)
    {
        lock (_gate) return _base is not null && _base.TryGetValue(path, out var b) ? b : null;
    }

    public int TrackedFileCount { get { lock (_gate) return _base?.Values.Count(b => !b.IsDirectory) ?? 0; } }

    /// <summary>Forgets the base state. The next pass merges both sides and deletes nothing.</summary>
    public void ResetState()
    {
        lock (_gate)
        {
            _state.Clear();
            _base = null;
            RemoteStale = true;
        }
    }

    public async Task<SyncReport> RunPassAsync(bool refreshRemote, bool allowMassDelete, CancellationToken ct)
    {
        var report = new SyncReport();
        lock (_gate) _base ??= _state.LoadAll();
        var local = _local.Scan();
        if (refreshRemote || RemoteStale || _remoteFiles is null) await RefreshRemoteAsync(ct);
        report.Issues.AddRange(_remoteIssues);

        var remoteFiles = _remoteFiles!;
        var markers = _remoteMarkers!;
        var implied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A folder exists in the container when something lies beneath it: a file, or the marker of an empty subfolder.
        foreach (var f in remoteFiles.Keys.Concat(markers.Keys))
            for (var p = PathRules.Parent(f); p is not null && implied.Add(p); p = PathRules.Parent(p)) { }
        // Local folders that hold something: a file anywhere beneath them, or a subfolder.
        var localOccupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in local.Files.Keys.Concat(local.Directories.Keys))
            for (var p = PathRules.Parent(f); p is not null && localOccupied.Add(p); p = PathRules.Parent(p)) { }

        CheckSafety(local, remoteFiles, allowMassDelete);

        // ---- Folders: create ----
        var dirPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        dirPaths.UnionWith(local.Directories.Keys);
        dirPaths.UnionWith(markers.Keys);
        dirPaths.UnionWith(implied);
        foreach (var b in _base!.Values) if (b.IsDirectory) dirPaths.Add(b.Path);

        var localDirDeletes = new List<string>();
        var markerDeletes = new List<(string Key, RemoteItem Marker)>();
        // Folders whose content this pass removes from the container. If such a folder still exists here and
        // ends up with nothing in the container, it gets a marker so that it survives as an empty folder.
        var emptied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void NoteRemoved(string path)
        {
            for (var p = PathRules.Parent(path); p is not null && emptied.Add(p); p = PathRules.Parent(p)) { }
        }
        foreach (var d in dirPaths.OrderBy(PathRules.Depth).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var hasLocal = local.Directories.ContainsKey(d);
                markers.TryGetValue(d, out var marker);
                var hasRemote = marker is not null || implied.Contains(d);
                _base.TryGetValue(d, out var b);
                if (b is { IsDirectory: false }) b = null;
                if (local.Files.ContainsKey(d) || remoteFiles.ContainsKey(d))
                {
                    report.Issues.Add(new SyncIssue(d, "A file and a folder have the same name; the file is skipped."));
                    // The folder wins only when it already exists in the container.
                    if (local.Files.ContainsKey(d) || !hasRemote) continue;
                }
                if (hasLocal)
                {
                    if (hasRemote)
                    {
                        if (b is null || b.HasMarker != (marker is not null))
                            SetBase(new BaseEntry(marker?.Path ?? local.Directories[d].Path, true, "", 0, 0, marker is not null));
                    }
                    // Synced before and now gone from the container: it was deleted there.
                    else if (b is not null) localDirDeletes.Add(d);
                    // A new, empty folder: only a marker can represent it. A new folder with content needs none,
                    // because the names of the blobs beneath it already imply it.
                    else if (!localOccupied.Contains(d))
                    {
                        var created = await _remote.CreateDirectoryAsync(local.Directories[d].Path, ct);
                        lock (_gate) markers[d] = created;
                        SetBase(new BaseEntry(created.Path, true, "", 0, 0, true));
                    }
                }
                else if (hasRemote)
                {
                    if (b is null)
                    {
                        var path = marker?.Path ?? RemoteDirectoryCasing(d, remoteFiles);
                        _local.CreateDirectory(path);
                        SetBase(new BaseEntry(path, true, "", 0, 0, marker is not null));
                    }
                    else if (marker is not null) markerDeletes.Add((d, marker));
                    else RemoveBase(d);
                }
                else if (b is not null) RemoveBase(d);
            }
            catch (Exception e) when (e is not OperationCanceledException) { Fail(report, d, e); }
        }

        // ---- Files: decide ----
        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        filePaths.UnionWith(local.Files.Keys);
        filePaths.UnionWith(remoteFiles.Keys);
        foreach (var b in _base.Values) if (!b.IsDirectory) filePaths.Add(b.Path);

        var uploads = new List<Plan>();
        var downloads = new List<Plan>();
        var both = new List<Plan>();
        var localDeletes = new List<Plan>();
        var remoteDeletes = new List<Plan>();
        foreach (var path in filePaths)
        {
            local.Files.TryGetValue(path, out var l);
            remoteFiles.TryGetValue(path, out var r);
            _base.TryGetValue(path, out var b);
            if (b is { IsDirectory: true }) b = null;
            if (l is not null && (markers.ContainsKey(path) || implied.Contains(path))) continue; // reported above
            if (r is not null && (local.Directories.ContainsKey(path) || markers.ContainsKey(path) || implied.Contains(path))) continue;
            var plan = new Plan(path, l, r, b);
            if (l is null && r is null) { if (b is not null) RemoveBase(path); continue; }
            var lChanged = l is not null && (b is null || l.Size != b.Size || l.MtimeTicks != b.LocalMtimeTicks);
            var rChanged = r is not null && (b is null || r.ETag != b.ETag);
            if (l is not null && r is not null)
            {
                if (lChanged && rChanged) both.Add(plan);
                else if (lChanged) uploads.Add(plan);
                else if (rChanged) downloads.Add(plan);
            }
            else if (l is not null)
            {
                if (b is null || lChanged) uploads.Add(plan);
                else localDeletes.Add(plan);
            }
            else
            {
                if (b is null || rChanged) downloads.Add(plan);
                else remoteDeletes.Add(plan);
            }
        }

        // ---- Files: act. Uploads go first so a moved online-only file can be copied before its old blob is deleted. ----
        await RunAsync(uploads, report, ct, p => UploadAsync(p, report, ct));
        await RunAsync(both, report, ct, p => ResolveBothAsync(p, report, ct));
        await RunAsync(downloads, report, ct, p => DownloadAsync(p.Remote!, p.Local, report, ct));
        await RunAsync(remoteDeletes, report, ct, async p =>
        {
            await _remote.DeleteAsync(p.Remote!.Path, p.Base!.ETag, ct);
            lock (_gate) { remoteFiles.Remove(p.Key); NoteRemoved(p.Key); }
            RemoveBase(p.Key);
            Interlocked.Increment(ref report.DeletedRemote);
            Log(ActivityKind.DeletedRemote, p.Remote.Path);
        });
        await RunAsync(localDeletes, report, ct, p =>
        {
            var now = _local.Stat(p.Local!.Path);
            if (now is not null && (now.Size != p.Local.Size || now.MtimeTicks != p.Local.MtimeTicks))
            {
                report.FollowUp = true;
                return Task.CompletedTask;
            }
            _local.DeleteFile(p.Local.Path);
            RemoveBase(p.Key);
            Interlocked.Increment(ref report.DeletedLocal);
            Log(ActivityKind.DeletedLocal, p.Local.Path);
            return Task.CompletedTask;
        });

        // ---- Folders: delete, deepest first ----
        foreach (var (key, marker) in markerDeletes.OrderByDescending(m => PathRules.Depth(m.Key)))
        {
            try
            {
                await _remote.DeleteAsync(marker.Path, null, ct);
                lock (_gate) { markers.Remove(key); NoteRemoved(key); }
                RemoveBase(key);
            }
            catch (Exception e) when (e is not OperationCanceledException) { Fail(report, key, e); }
        }
        foreach (var d in localDirDeletes.OrderByDescending(PathRules.Depth))
        {
            try
            {
                if (_local.TryDeleteDirectory(local.Directories[d].Path)) RemoveBase(d);
                else
                {
                    // New local content appeared in a folder that was removed remotely: keep the folder.
                    // Its files upload on the next pass and imply it; until then treat it as new.
                    RemoveBase(d);
                    report.FollowUp = true;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException) { Fail(report, d, e); }
        }

        // ---- Folder markers: keep one only where a folder is empty ----
        var nowImplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Imply(string path)
        {
            for (var p = PathRules.Parent(path); p is not null && nowImplied.Add(p); p = PathRules.Parent(p)) { }
        }
        List<KeyValuePair<string, RemoteItem>> ownMarkers;
        lock (_gate)
        {
            foreach (var f in remoteFiles.Keys.Concat(markers.Keys)) Imply(f);
            ownMarkers = markers.Where(m => m.Value.OwnMarker).ToList();
        }
        // A marker Wayfarer wrote is no longer needed once the folder has content in the container.
        foreach (var (key, marker) in ownMarkers)
        {
            if (!nowImplied.Contains(key) || !local.Directories.ContainsKey(key)) continue;
            try
            {
                await _remote.DeleteAsync(marker.Path, marker.ETag, ct);
                lock (_gate) markers.Remove(key);
                if (_base.TryGetValue(key, out var b) && b.IsDirectory) SetBase(b with { HasMarker = false });
            }
            catch (Exception e) when (e is not OperationCanceledException) { Fail(report, key, e); }
        }
        // Remember folders that now exist on both sides through their content, so that a later disappearance
        // from the container reads as a deletion there and not as a new local folder.
        foreach (var d in nowImplied)
        {
            if (!local.Directories.TryGetValue(d, out var dir) || localDirDeletes.Contains(d)) continue;
            if (_base.TryGetValue(d, out var b) && b.IsDirectory) continue;
            bool hasMarker;
            lock (_gate) hasMarker = markers.ContainsKey(d);
            SetBase(new BaseEntry(dir.Path, true, "", 0, 0, hasMarker));
        }
        // A folder that this pass emptied in the container, and that still exists here, stays as an empty folder.
        foreach (var d in emptied.OrderByDescending(PathRules.Depth))
        {
            if (!local.Directories.TryGetValue(d, out var dir) || localDirDeletes.Contains(d)) continue;
            bool present;
            lock (_gate) present = markers.ContainsKey(d) || nowImplied.Contains(d);
            // Local files still waiting to upload will imply the folder by themselves.
            if (present || local.Files.Keys.Any(f => f.StartsWith(d + "/", StringComparison.OrdinalIgnoreCase))) continue;
            try
            {
                var created = await _remote.CreateDirectoryAsync(dir.Path, ct);
                lock (_gate) markers[d] = created;
                Imply(d);
                SetBase(new BaseEntry(created.Path, true, "", 0, 0, true));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Forget the folder, so the next pass sees a new empty folder and tries the marker again
                // instead of reading the missing marker as a deletion in the container.
                RemoveBase(d);
                Fail(report, d, e);
            }
        }

        if (RemoteStale) report.FollowUp = true;
        return report;
    }

    sealed record Plan(string Key, LocalItem? Local, RemoteItem? Remote, BaseEntry? Base);

    static string RemoteDirectoryCasing(string dir, Dictionary<string, RemoteItem> files)
    {
        foreach (var f in files.Values)
            if (f.Path.Length > dir.Length && f.Path[dir.Length] == '/' && f.Path.StartsWith(dir, StringComparison.OrdinalIgnoreCase))
                return f.Path[..dir.Length];
        return dir;
    }

    void CheckSafety(LocalSnapshot local, Dictionary<string, RemoteItem> remoteFiles, bool allow)
    {
        if (allow) return;
        var tracked = _base!.Values.Where(b => !b.IsDirectory).ToList();
        if (tracked.Count < _options.MassDeleteThreshold) return;
        if (local.Files.Count == 0 && tracked.Any(b => remoteFiles.ContainsKey(b.Path)))
            throw new SyncSafetyException(
                $"The local folder is empty, but {tracked.Count} files were synced before. Confirm to delete them from the container, or restore them to this PC.");
        if (remoteFiles.Count == 0 && tracked.Any(b => local.Files.ContainsKey(b.Path)))
            throw new SyncSafetyException(
                $"The container is empty, but {tracked.Count} files were synced before. Confirm to delete them from this PC, or restore them to the container.");
    }

    async Task RefreshRemoteAsync(CancellationToken ct)
    {
        var files = new Dictionary<string, RemoteItem>(StringComparer.OrdinalIgnoreCase);
        var markers = new Dictionary<string, RemoteItem>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<SyncIssue>();
        await foreach (var item in _remote.ListAsync(ct))
        {
            if (PathRules.IsIgnoredPath(item.Path)) continue;
            if (!PathRules.IsValidRelativePath(item.Path))
            {
                issues.Add(new SyncIssue(item.Path, "This name is not allowed on Windows; left in the container only."));
                continue;
            }
            var target = item.IsDirectory ? markers : files;
            if (!target.TryAdd(item.Path, item))
                issues.Add(new SyncIssue(item.Path, "Another blob has the same name with different upper/lower case; skipped."));
        }
        lock (_gate)
        {
            _remoteFiles = files;
            _remoteMarkers = markers;
            _remoteIssues = issues;
            RemoteStale = false;
        }
    }

    async Task RunAsync(List<Plan> plans, SyncReport report, CancellationToken ct, Func<Plan, Task> action)
    {
        if (plans.Count == 0) return;
        await Parallel.ForEachAsync(plans,
            new ParallelOptions { MaxDegreeOfParallelism = _options.Parallelism, CancellationToken = ct },
            async (plan, _) =>
            {
                try { await action(plan); }
                catch (Exception e) when (e is not OperationCanceledException) { Fail(report, plan.Key, e); }
            });
    }

    void Fail(SyncReport report, string path, Exception e)
    {
        if (e is RemotePreconditionFailedException or RemoteNotFoundException)
        {
            RemoteStale = true;
            return;
        }
        if (e is LocalChangedException)
        {
            report.FollowUp = true;
            return;
        }
        // Network-level failures abort the pass; per-file problems are reported and retried next pass.
        if (e is RemoteUnavailableException) throw e;
        if (e is HttpRequestException or System.Net.Sockets.SocketException ||
            e.InnerException is HttpRequestException or System.Net.Sockets.SocketException)
            throw new RemoteUnavailableException("Cannot reach the storage account: " + e.Message, e);
        lock (report.Issues) report.Issues.Add(new SyncIssue(path, e.Message));
        Log(ActivityKind.Warning, path, e.Message);
    }

    async Task UploadAsync(Plan p, SyncReport report, CancellationToken ct)
    {
        var l = p.Local!;
        var target = p.Remote?.Path ?? p.Base?.Path ?? l.Path;
        RemoteItem? item = null;
        if (p.Base is null && p.Remote is null && _local.GetRemoteSource(l.Path) is { } source &&
            !string.Equals(source.Path, target, StringComparison.Ordinal))
        {
            // A moved or copied file whose content is already in the container: copy it there.
            try { item = await _remote.CopyAsync(source.Path, source.ETag, target, ct); }
            catch (Exception e) when (e is RemoteNotFoundException or RemotePreconditionFailedException) { }
        }
        if (item is null)
        {
            string md5;
            await using (var s = _local.OpenRead(l.Path)) md5 = Convert.ToBase64String(await MD5.HashDataAsync(s, ct));
            await using var stream = _local.OpenRead(l.Path);
            item = p.Remote is null
                ? await _remote.UploadAsync(target, stream, l.MtimeTicks, md5, UploadCondition.IfNotExists, null, ct)
                : await _remote.UploadAsync(target, stream, l.MtimeTicks, md5, UploadCondition.IfMatch, p.Base!.ETag, ct);
        }
        lock (_gate) _remoteFiles![p.Key] = item;
        var now = _local.Stat(l.Path);
        if (now is not null && now.Size == l.Size && now.MtimeTicks == l.MtimeTicks) _local.Adopt(l.Path, item);
        else report.FollowUp = true; // edited while uploading; the next pass uploads again
        SetBase(new BaseEntry(target, false, item.ETag, l.Size, l.MtimeTicks, false));
        Interlocked.Increment(ref report.Uploaded);
        Log(ActivityKind.Uploaded, target);
    }

    async Task DownloadAsync(RemoteItem r, LocalItem? expected, SyncReport report, CancellationToken ct)
    {
        var result = await _local.MaterializeAsync(r, expected,
            (stream, token) => _remote.DownloadAsync(r.Path, r.ETag, 0, null, stream, token), ct);
        SetBase(new BaseEntry(r.Path, false, r.ETag, result.Size, result.MtimeTicks, false));
        Interlocked.Increment(ref report.Downloaded);
        Log(ActivityKind.Downloaded, r.Path);
    }

    async Task ResolveBothAsync(Plan p, SyncReport report, CancellationToken ct)
    {
        var l = p.Local!;
        var r = p.Remote!;
        if (l.IsOnlineOnly)
        {
            // An online-only stand-in holds no local edits; the container version is the truth.
            if (_local.GetRemoteSource(l.Path)?.ETag == r.ETag)
                SetBase(new BaseEntry(r.Path, false, r.ETag, l.Size, l.MtimeTicks, false));
            else await DownloadAsync(r, l, report, ct);
            return;
        }
        if (await ContentEqualsAsync(l, r, ct))
        {
            _local.Adopt(l.Path, r);
            SetBase(new BaseEntry(r.Path, false, r.ETag, l.Size, l.MtimeTicks, false));
            return;
        }
        var copy = _local.RenameToConflict(l.Path, _options.MachineName);
        Interlocked.Increment(ref report.Conflicts);
        Log(ActivityKind.Conflict, l.Path, "Both sides changed. Your version was kept as " + PathRules.Name(copy));
        report.FollowUp = true;
        await DownloadAsync(r, null, report, ct);
    }

    async Task<bool> ContentEqualsAsync(LocalItem l, RemoteItem r, CancellationToken ct)
    {
        if (l.Size != r.Size) return false;
        byte[] localHash;
        await using (var s = _local.OpenRead(l.Path)) localHash = await MD5.HashDataAsync(s, ct);
        if (r.ContentMd5 is not null) return Convert.ToBase64String(localHash) == r.ContentMd5;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        await using (var sink = new HashingStream(hash))
            await _remote.DownloadAsync(r.Path, r.ETag, 0, null, sink, ct);
        return hash.GetHashAndReset().AsSpan().SequenceEqual(localHash);
    }

    void SetBase(BaseEntry entry)
    {
        lock (_gate)
        {
            _base![entry.Path] = entry;
            _state.Upsert(entry);
        }
    }

    void RemoveBase(string path)
    {
        lock (_gate)
        {
            if (_base!.Remove(path)) _state.Remove(path);
        }
    }

    void Log(ActivityKind kind, string path, string? message = null) =>
        _activity?.Invoke(new SyncActivity(DateTimeOffset.Now, kind, path, message));

    sealed class HashingStream(IncrementalHash hash) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => hash.AppendData(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => hash.AppendData(buffer);
    }
}
