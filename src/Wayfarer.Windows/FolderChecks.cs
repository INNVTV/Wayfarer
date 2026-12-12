using Wayfarer.Core.Config;
using Wayfarer.Windows.CloudFiles;

namespace Wayfarer.Windows;

/// <summary>Refuses folders where Wayfarer would get in the way of Windows or of another sync app.</summary>
public static class FolderChecks
{
    /// <summary>Returns the reason the folder cannot be used, or null when it is fine.</summary>
    public static string? Check(SyncPairConfig pair)
    {
        string path;
        try { path = Path.GetFullPath(pair.LocalPath); }
        catch { return "The folder path is not valid."; }
        if (path.StartsWith(@"\\")) return "Network folders are not supported. Choose a folder on a local drive.";
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root)) return "The folder path is not valid.";
        if (Same(path, root)) return "A whole drive cannot be synced. Choose a folder.";

        DriveInfo drive;
        try { drive = new DriveInfo(root); }
        catch { return "The drive of this folder cannot be read."; }
        if (!drive.IsReady) return "The drive of this folder is not available.";
        if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
            return "This drive is a network or virtual drive (for example one mounted by another sync app). Choose a folder on a local drive.";
        if (pair.Mode == SyncMode.OnDemand && !string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
            return $"Online-only files need an NTFS drive, and this drive is {drive.DriveFormat}. Choose \"Keep everything on this PC\" or another drive.";

        foreach (var special in new[]
                 {
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles,
                     Environment.SpecialFolder.ProgramFilesX86, Environment.SpecialFolder.UserProfile,
                     Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.CommonApplicationData,
                 })
        {
            var s = Environment.GetFolderPath(special);
            if (s.Length == 0) continue;
            var strict = special is Environment.SpecialFolder.UserProfile;
            if (Same(path, s) || Inside(s, path) || (!strict && Inside(path, s)))
                return $"{path} is a system folder or contains one. Choose an ordinary folder.";
        }

        // Other cloud sync roots: OneDrive, Mountain Duck, Dropbox, iCloud and so on.
        var ownId = SyncRoots.IdFor(pair.Id);
        foreach (var other in SyncRoots.All())
        {
            if (string.Equals(other.Id, ownId, StringComparison.OrdinalIgnoreCase)) continue;
            if (Same(path, other.Path) || Inside(path, other.Path) || Inside(other.Path, path))
                return $"This folder overlaps with a folder managed by {Describe(other)} ({other.Path}). Two sync apps on one folder would fight over the files.";
        }
        foreach (var name in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
        {
            var p = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrEmpty(p) && (Same(path, p) || Inside(path, p) || Inside(p, path)))
                return $"This folder overlaps with OneDrive ({p}). Choose a folder outside OneDrive.";
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (var name in new[] { "Dropbox", "iCloudDrive", "Google Drive", "My Drive", "Box", "pCloudDrive" })
        {
            var p = Path.Combine(profile, name);
            if (Directory.Exists(p) && (Same(path, p) || Inside(path, p)))
                return $"This folder is inside {name}. Choose a folder that no other sync app manages.";
        }
        if (pair.Mode == SyncMode.OnDemand && Directory.Exists(path))
        {
            // Catches sync roots that are not listed for this user.
            var registeredAsOurs = SyncRoots.All().Any(r => string.Equals(r.Id, ownId, StringComparison.OrdinalIgnoreCase) && Same(r.Path, path));
            if (!registeredAsOurs && Cf.IsInsideSyncRoot(path))
                return "This folder is already managed by another cloud sync app.";
        }
        return null;
    }

    static string Describe(SyncRootEntry root)
    {
        var provider = root.Id.Split('!')[0];
        return SyncRoots.IsOurs(root.Id) ? "another Wayfarer folder pair" : provider;
    }

    static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');
    static bool Same(string a, string b) => string.Equals(Norm(a), Norm(b), StringComparison.OrdinalIgnoreCase);
    /// <summary>True when <paramref name="child"/> lies inside <paramref name="parent"/>.</summary>
    static bool Inside(string child, string parent) =>
        Norm(child).StartsWith(Norm(parent) + "\\", StringComparison.OrdinalIgnoreCase);
}
