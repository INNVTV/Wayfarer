namespace Wayfarer.Core.Local;

/// <summary>The local folder of a sync pair. Paths are relative and '/'-separated.</summary>
public interface ILocalReplica
{
    string RootPath { get; }
    LocalSnapshot Scan();
    LocalItem? Stat(string path);
    Stream OpenRead(string path);

    /// <summary>
    /// Makes the local path reflect <paramref name="remote"/>. A full-copy replica downloads the data;
    /// a Cloud Files replica may create an online-only placeholder instead.
    /// Throws <see cref="LocalChangedException"/> when the file no longer matches <paramref name="expected"/>.
    /// </summary>
    Task<LocalItem> MaterializeAsync(RemoteItem remote, LocalItem? expected,
        Func<Stream, CancellationToken, Task> download, CancellationToken ct);

    /// <summary>Records that the local file now equals <paramref name="remote"/> (after an upload).</summary>
    void Adopt(string path, RemoteItem remote);

    void DeleteFile(string path);
    void CreateDirectory(string path);
    /// <summary>Deletes the folder if it holds nothing but ignored files. Returns false when it is kept.</summary>
    bool TryDeleteDirectory(string path);
    /// <summary>Renames a file to a conflict-copy name and returns the new relative path.</summary>
    string RenameToConflict(string path, string machineName);
    /// <summary>For a local file that is an unmodified stand-in for a blob, the blob it stands for.</summary>
    RemoteRef? GetRemoteSource(string path);

    /// <summary>
    /// Housekeeping after a pass: status icons, pin / free-up-space requests.
    /// <paramref name="paths"/> null means the whole tree.
    /// </summary>
    Task SettleAsync(IReadOnlyCollection<string>? paths, Func<string, BaseEntry?> lookup, CancellationToken ct);
}
