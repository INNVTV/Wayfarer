namespace Wayfarer.Core;

/// <summary>A blob (or folder marker) as seen in the container. Paths are relative, '/'-separated.</summary>
public sealed record RemoteItem(
    string Path,
    bool IsDirectory,
    long Size,
    string ETag,
    DateTimeOffset LastModified,
    string? ContentMd5,
    long? SourceMtimeTicks,
    bool OwnMarker = false)
{
    // OwnMarker: a folder marker that Wayfarer created. Only those are removed again once the folder has content.

    /// <summary>Timestamp to give the local copy: the original file time if known, else the blob time.</summary>
    public long EffectiveMtimeTicks => SourceMtimeTicks ?? LastModified.UtcTicks;
}

/// <summary>A file or folder on disk. MtimeTicks is the UTC last-write time in .NET ticks.</summary>
public sealed record LocalItem(string Path, bool IsDirectory, long Size, long MtimeTicks, bool IsOnlineOnly = false);

/// <summary>The last state both sides agreed on for one path.</summary>
public sealed record BaseEntry(string Path, bool IsDirectory, string ETag, long Size, long LocalMtimeTicks, bool HasMarker);

/// <summary>Identifies the blob version a local placeholder stands for.</summary>
public sealed record RemoteRef(string Path, string ETag);

public sealed class LocalSnapshot
{
    public Dictionary<string, LocalItem> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, LocalItem> Directories { get; } = new(StringComparer.OrdinalIgnoreCase);
}

public enum ActivityKind { Uploaded, Downloaded, DeletedLocal, DeletedRemote, Conflict, Info, Warning, Error }

public sealed record SyncActivity(DateTimeOffset Time, ActivityKind Kind, string Path, string? Message = null);

public sealed record SyncIssue(string Path, string Message);

public sealed class SyncReport
{
    public int Uploaded, Downloaded, DeletedLocal, DeletedRemote, Conflicts;
    public List<SyncIssue> Issues { get; } = new();
    /// <summary>True when another pass should run right away (conflict copies to upload, stale remote view).</summary>
    public bool FollowUp;
    public bool AnyChange => Uploaded + Downloaded + DeletedLocal + DeletedRemote + Conflicts > 0;
}

public class RemotePreconditionFailedException(string message, Exception? inner = null) : Exception(message, inner);
/// <summary>The storage service cannot be reached right now.</summary>
public class RemoteUnavailableException(string message, Exception? inner = null) : IOException(message, inner);
/// <summary>The container named in the settings does not exist.</summary>
public class RemoteContainerMissingException(string message, Exception? inner = null) : IOException(message, inner);
public class RemoteNotFoundException(string message, Exception? inner = null) : Exception(message, inner);
/// <summary>The local file changed between scanning and applying a change. The next pass sorts it out.</summary>
public class LocalChangedException(string message) : Exception(message);
/// <summary>A pass would wipe one whole side. The user has to confirm or restore.</summary>
public class SyncSafetyException(string message) : Exception(message);
