using System.Runtime.InteropServices;
using System.Text;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.CloudFilters;
using Windows.Win32.Storage.FileSystem;
using Wayfarer.Core;

namespace Wayfarer.Windows.CloudFiles;

/// <summary>What Windows knows about one cloud placeholder.</summary>
internal sealed record PlaceholderInfo(bool InSync, CF_PIN_STATE Pin, long OnDiskDataSize, byte[] Identity);

/// <summary>Thin, safe wrappers over the Windows Cloud Files API (cldapi.dll).</summary>
internal static unsafe class Cf
{
    public const int AttrOffline = 0x1000;
    public const int AttrPinned = 0x80000;
    public const int AttrUnpinned = 0x100000;
    public const int AttrRecallOnDataAccess = 0x400000;
    const int ErrorNotACloudFile = unchecked((int)0x80070178);
    const int ErrorMoreData = unchecked((int)0x800700EA);

    public static void Check(HRESULT hr, string what)
    {
        if (hr.Value >= 0) return;
        var inner = Marshal.GetExceptionForHR(hr.Value);
        throw new IOException($"{what} failed: {inner?.Message ?? "error"} (0x{hr.Value:X8})", hr.Value);
    }

    /// <summary>
    /// Opens a file or folder for Cloud Files calls. Folders use a Cloud Files handle; files use a plain
    /// Win32 handle with WRITE_DAC (no data access, so nothing is downloaded and nothing is locked).
    /// </summary>
    public static SafeHandle Open(string fullPath, bool write = true)
    {
        if (Directory.Exists(fullPath)) return OpenProtected(fullPath, write, false);
        const uint writeDac = 0x00040000, readAttributes = 0x80;
        var handle = PInvoke.CreateFile(fullPath, write ? writeDac | readAttributes : readAttributes,
            FILE_SHARE_MODE.FILE_SHARE_READ | FILE_SHARE_MODE.FILE_SHARE_WRITE | FILE_SHARE_MODE.FILE_SHARE_DELETE,
            null, FILE_CREATION_DISPOSITION.OPEN_EXISTING,
            FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAGS_AND_ATTRIBUTES.FILE_FLAG_BACKUP_SEMANTICS, null);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException($"Opening {fullPath} failed: {Marshal.GetPInvokeErrorMessage(error)}", error | unchecked((int)0x80070000));
        }
        return handle;
    }

    /// <summary>Cloud Files handle with an oplock; exclusive handles fail while another program has the file open.</summary>
    public static SafeHandle OpenProtected(string fullPath, bool write = true, bool exclusive = false)
    {
        var flags = CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_NONE;
        if (write) flags |= CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_WRITE_ACCESS;
        if (exclusive) flags |= CF_OPEN_FILE_FLAGS.CF_OPEN_FILE_FLAG_EXCLUSIVE;
        Check(PInvoke.CfOpenFileWithOplock(fullPath, flags, out var handle), "Opening " + fullPath);
        return handle;
    }

    /// <summary>Placeholder details, or null when the item is an ordinary file or folder.</summary>
    public static PlaceholderInfo? GetInfo(SafeHandle handle)
    {
        Span<byte> buffer = stackalloc byte[8192];
        var hr = PInvoke.CfGetPlaceholderInfo(handle, CF_PLACEHOLDER_INFO_CLASS.CF_PLACEHOLDER_INFO_STANDARD, buffer, out var returned);
        if (hr.Value == ErrorNotACloudFile) return null;
        if (hr.Value != ErrorMoreData) Check(hr, "Reading placeholder state");
        fixed (byte* p = buffer)
        {
            var info = (CF_PLACEHOLDER_STANDARD_INFO*)p;
            var header = sizeof(CF_PLACEHOLDER_STANDARD_INFO) - 1;
            var idOffset = (int)((byte*)&info->FileIdentity - p);
            var idLength = (int)Math.Min(info->FileIdentityLength, (uint)Math.Max(0, (int)returned - idOffset));
            _ = header;
            var identity = idLength > 0 ? buffer.Slice(idOffset, idLength).ToArray() : [];
            return new PlaceholderInfo(info->InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, info->PinState,
                info->OnDiskDataSize, identity);
        }
    }

    public static byte[] Identity(RemoteItem remote) => Identity(remote.Path, remote.ETag);
    public static byte[] Identity(string path, string etag) => Encoding.UTF8.GetBytes("v1\n" + path + "\n" + etag);
    public static readonly byte[] DirectoryIdentity = Encoding.UTF8.GetBytes("v1-dir");

    public static RemoteRef? ParseIdentity(ReadOnlySpan<byte> identity)
    {
        if (identity.Length == 0) return null;
        var parts = Encoding.UTF8.GetString(identity).Split('\n');
        return parts.Length == 3 && parts[0] == "v1" && parts[1].Length > 0 && parts[2].Length > 0
            ? new RemoteRef(parts[1], parts[2]) : null;
    }

    public static CF_FS_METADATA Metadata(long size, DateTime mtimeUtc, bool directory = false)
    {
        var ft = mtimeUtc.ToFileTimeUtc();
        var meta = new CF_FS_METADATA { FileSize = size };
        meta.BasicInfo.FileAttributes = directory ? 0x10u : 0x80u; // DIRECTORY / NORMAL
        meta.BasicInfo.CreationTime = ft;
        meta.BasicInfo.LastWriteTime = ft;
        meta.BasicInfo.LastAccessTime = ft;
        meta.BasicInfo.ChangeTime = ft;
        return meta;
    }

    /// <summary>Creates an online-only file: name, size and time on disk, data in the cloud.</summary>
    public static void CreateFilePlaceholder(string parentFullPath, string name, long size, DateTime mtimeUtc, byte[] identity)
    {
        fixed (char* pName = name)
        fixed (char* pParent = parentFullPath)
        fixed (byte* pId = identity)
        {
            var info = new CF_PLACEHOLDER_CREATE_INFO
            {
                RelativeFileName = pName,
                FsMetadata = Metadata(size, mtimeUtc),
                FileIdentity = pId,
                FileIdentityLength = (uint)identity.Length,
                Flags = CF_PLACEHOLDER_CREATE_FLAGS.CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC,
            };
            uint processed = 0;
            var hr = PInvoke.CfCreatePlaceholders(pParent, &info, 1, CF_CREATE_FLAGS.CF_CREATE_FLAG_NONE, &processed);
            Check(hr, "Creating placeholder " + name);
            Check(info.Result, "Creating placeholder " + name);
        }
    }

    public static void Convert(SafeHandle handle, byte[] identity) =>
        Check(PInvoke.CfConvertToPlaceholder(handle, identity, CF_CONVERT_FLAGS.CF_CONVERT_FLAG_MARK_IN_SYNC), "Converting to placeholder");

    public static void Update(SafeHandle handle, CF_FS_METADATA? metadata, byte[] identity, bool dehydrate)
    {
        var flags = CF_UPDATE_FLAGS.CF_UPDATE_FLAG_MARK_IN_SYNC;
        if (dehydrate) flags |= CF_UPDATE_FLAGS.CF_UPDATE_FLAG_DEHYDRATE;
        Check(PInvoke.CfUpdatePlaceholder(handle, metadata, identity, default, flags), "Updating placeholder");
    }

    public static void SetInSync(SafeHandle handle) =>
        Check(PInvoke.CfSetInSyncState(handle, CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC, CF_SET_IN_SYNC_FLAGS.CF_SET_IN_SYNC_FLAG_NONE), "Marking in sync");

    public static void SetPin(SafeHandle handle, CF_PIN_STATE state, bool recurse) =>
        Check(PInvoke.CfSetPinState(handle, state, recurse ? CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_RECURSE : CF_SET_PIN_FLAGS.CF_SET_PIN_FLAG_NONE), "Changing pin state");

    public static void Hydrate(SafeHandle handle) =>
        Check(PInvoke.CfHydratePlaceholder(handle, 0, -1, CF_HYDRATE_FLAGS.CF_HYDRATE_FLAG_NONE), "Downloading file");

    public static void Dehydrate(SafeHandle handle) =>
        Check(PInvoke.CfDehydratePlaceholder(handle, 0, -1, CF_DEHYDRATE_FLAGS.CF_DEHYDRATE_FLAG_NONE), "Freeing up space");

    public static void Revert(SafeHandle handle) =>
        Check(PInvoke.CfRevertPlaceholder(handle, CF_REVERT_FLAGS.CF_REVERT_FLAG_NONE), "Reverting placeholder");

    /// <summary>True when the path lies inside any registered cloud sync root (OneDrive, Wayfarer, ...).</summary>
    public static bool IsInsideSyncRoot(string fullPath)
    {
        var info = new CF_SYNC_ROOT_BASIC_INFO();
        var hr = PInvoke.CfGetSyncRootInfoByPath(fullPath, CF_SYNC_ROOT_INFO_CLASS.CF_SYNC_ROOT_INFO_BASIC, &info,
            (uint)sizeof(CF_SYNC_ROOT_BASIC_INFO), out _);
        return hr.Value >= 0 && info.SyncRootFileId != 0;
    }
}
