using System.Security.Principal;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace Wayfarer.Windows.CloudFiles;

public sealed record SyncRootEntry(string Id, string Path, string DisplayName);

/// <summary>Registers Wayfarer folders with Windows as cloud sync roots (the mechanism OneDrive uses).</summary>
public static class SyncRoots
{
    public const string ProviderName = "Wayfarer";

    public static bool IsSupported
    {
        get
        {
            try { return StorageProviderSyncRootManager.IsSupported(); }
            catch { return false; }
        }
    }

    /// <summary>Unique per Windows user and per folder pair, so it can never collide with another provider.</summary>
    public static string IdFor(string pairId) =>
        $"{ProviderName}!{WindowsIdentity.GetCurrent().User!.Value}!{pairId}";

    public static bool IsOurs(string syncRootId) => syncRootId.StartsWith(ProviderName + "!", StringComparison.Ordinal);

    public static void Register(string pairId, string folderPath, string displayName, string iconResource)
    {
        Directory.CreateDirectory(folderPath);
        var folder = StorageFolder.GetFolderFromPathAsync(folderPath).AsTask().GetAwaiter().GetResult();
        var info = new StorageProviderSyncRootInfo
        {
            Id = IdFor(pairId),
            Path = folder,
            DisplayNameResource = displayName,
            IconResource = iconResource,
            HydrationPolicy = StorageProviderHydrationPolicy.Full,
            HydrationPolicyModifier = StorageProviderHydrationPolicyModifier.AutoDehydrationAllowed,
            PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
            InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime,
            HardlinkPolicy = StorageProviderHardlinkPolicy.None,
            ShowSiblingsAsGroup = false,
            AllowPinning = true,
            Version = "1.0",
            Context = CryptographicBuffer.ConvertStringToBinary(pairId, BinaryStringEncoding.Utf8),
        };
        StorageProviderSyncRootManager.Register(info);
    }

    public static void Unregister(string pairId)
    {
        try { StorageProviderSyncRootManager.Unregister(IdFor(pairId)); }
        catch (Exception e) when (e.HResult is unchecked((int)0x80070490) or unchecked((int)0x80070002)) { /* not registered */ }
    }

    /// <summary>All cloud sync roots of all providers for this user (OneDrive, Mountain Duck, Wayfarer...).</summary>
    public static List<SyncRootEntry> All()
    {
        var result = new List<SyncRootEntry>();
        try
        {
            foreach (var root in StorageProviderSyncRootManager.GetCurrentSyncRoots())
            {
                try { result.Add(new SyncRootEntry(root.Id, root.Path.Path, root.DisplayNameResource ?? root.Id)); }
                catch { /* a root whose folder is gone */ }
            }
        }
        catch { /* not supported on this edition */ }
        return result;
    }
}
