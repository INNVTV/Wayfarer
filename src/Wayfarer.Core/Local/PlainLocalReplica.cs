namespace Wayfarer.Core.Local;

/// <summary>Full-copy replica: every file is fully present on disk. Works on any file system.</summary>
public class PlainLocalReplica : ILocalReplica
{
    public string RootPath { get; }

    public PlainLocalReplica(string rootPath) => RootPath = Path.GetFullPath(rootPath);

    protected string Full(string path) => Path.Combine(RootPath, path.Replace('/', Path.DirectorySeparatorChar));

    public virtual LocalSnapshot Scan()
    {
        if (!Directory.Exists(RootPath)) throw new DirectoryNotFoundException($"The folder {RootPath} is missing.");
        var snap = new LocalSnapshot();
        ScanDirectory(new DirectoryInfo(RootPath), "", snap);
        return snap;
    }

    void ScanDirectory(DirectoryInfo dir, string prefix, LocalSnapshot snap)
    {
        // An unreadable folder aborts the pass: treating it as empty would look like its files were deleted.
        foreach (var info in dir.EnumerateFileSystemInfos())
        {
            if (PathRules.IsIgnoredName(info.Name)) continue;
            var attrs = info.Attributes;
            if ((attrs & FileAttributes.Hidden) != 0 && (attrs & FileAttributes.System) != 0) continue;
            var rel = prefix + info.Name;
            if (info is DirectoryInfo sub)
            {
                if (IsLink(sub)) continue;
                snap.Directories[rel] = new LocalItem(rel, true, 0, 0);
                ScanDirectory(sub, rel + "/", snap);
            }
            else if (info is FileInfo file)
            {
                if (IsLink(file)) continue;
                snap.Files[rel] = ToItem(rel, file);
            }
        }
    }

    /// <summary>Symbolic links and junctions are not followed.</summary>
    protected virtual bool IsLink(FileSystemInfo info) => info.LinkTarget is not null;

    protected virtual LocalItem ToItem(string rel, FileInfo file) =>
        new(rel, false, file.Length, file.LastWriteTimeUtc.Ticks);

    public virtual LocalItem? Stat(string path)
    {
        var full = Full(path);
        var file = new FileInfo(full);
        if (file.Exists) return ToItem(path, file);
        return Directory.Exists(full) ? new LocalItem(path, true, 0, 0) : null;
    }

    public virtual Stream OpenRead(string path) =>
        new FileStream(Full(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

    protected static bool Same(LocalItem? a, LocalItem? b) =>
        a is null ? b is null : b is not null && a.IsDirectory == b.IsDirectory && a.Size == b.Size && a.MtimeTicks == b.MtimeTicks;

    public virtual Task<LocalItem> MaterializeAsync(RemoteItem remote, LocalItem? expected,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct) =>
        DownloadReplaceAsync(expected?.Path ?? remote.Path, remote, expected, download, ct);

    protected async Task<LocalItem> DownloadReplaceAsync(string path, RemoteItem remote, LocalItem? expected,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct)
    {
        var full = Full(path);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        if (!Same(Stat(path), expected)) throw new LocalChangedException($"{path} changed locally during sync");
        var tmp = Path.Combine(dir, PathRules.TempPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                await download(fs, ct);
            File.SetLastWriteTimeUtc(tmp, ToDateTime(remote.EffectiveMtimeTicks));
            if (!Same(Stat(path), expected)) throw new LocalChangedException($"{path} changed locally during sync");
            File.Move(tmp, full, true);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
        }
        return Stat(path) ?? throw new IOException($"{path} vanished after download");
    }

    protected static DateTime ToDateTime(long ticks)
    {
        var min = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks;
        var max = DateTime.UtcNow.AddYears(50).Ticks;
        return new DateTime(Math.Clamp(ticks, min, max), DateTimeKind.Utc);
    }

    public virtual void Adopt(string path, RemoteItem remote) { }

    public virtual void DeleteFile(string path)
    {
        var full = Full(path);
        if (!File.Exists(full)) return;
        var attrs = File.GetAttributes(full);
        if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(full, attrs & ~FileAttributes.ReadOnly);
        File.Delete(full);
    }

    public virtual void CreateDirectory(string path) => Directory.CreateDirectory(Full(path));

    public virtual bool TryDeleteDirectory(string path)
    {
        var full = Full(path);
        if (!Directory.Exists(full)) return true;
        var entries = Directory.GetFileSystemEntries(full);
        if (entries.Any(e => Directory.Exists(e) || !PathRules.IsIgnoredName(Path.GetFileName(e)))) return false;
        foreach (var e in entries)
        {
            File.SetAttributes(e, FileAttributes.Normal);
            File.Delete(e);
        }
        Directory.Delete(full);
        return true;
    }

    public virtual string RenameToConflict(string path, string machineName)
    {
        var now = DateTime.Now;
        for (var i = 0; ; i++)
        {
            var candidate = PathRules.ConflictName(path, machineName, now.AddSeconds(i));
            if (File.Exists(Full(candidate))) continue;
            File.Move(Full(path), Full(candidate));
            return candidate;
        }
    }

    public virtual RemoteRef? GetRemoteSource(string path) => null;

    public virtual Task SettleAsync(IReadOnlyCollection<string>? paths, Func<string, BaseEntry?> lookup, CancellationToken ct) =>
        Task.CompletedTask;
}
