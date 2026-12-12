namespace Wayfarer.Core;

public static class PathRules
{
    public const string TempPrefix = ".wayfarer-tmp-";

    static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
        { "desktop.ini", "thumbs.db", ".ds_store", "ehthumbs.db" };

    static readonly string[] IgnoredSuffixes = { ".tmp", ".crdownload", ".partial", ".part" };
    static readonly string[] IgnoredPrefixes = { TempPrefix, "~$", ".~lock." };

    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Temporary and system files that are never synced.</summary>
    public static bool IsIgnoredName(string name)
    {
        if (IgnoredNames.Contains(name)) return true;
        foreach (var p in IgnoredPrefixes) if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
        foreach (var s in IgnoredSuffixes) if (name.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static bool IsIgnoredPath(string relativePath)
    {
        foreach (var seg in relativePath.Split('/', '\\'))
            if (IsIgnoredName(seg)) return true;
        return false;
    }

    /// <summary>Whether a blob path can exist as a Windows path.</summary>
    public static bool IsValidRelativePath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 1024) return false;
        foreach (var seg in path.Split('/'))
        {
            if (seg.Length == 0 || seg.Length > 255 || seg == "." || seg == "..") return false;
            if (seg[^1] == ' ' || seg[^1] == '.') return false;
            foreach (var c in seg)
                if (c < 32 || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '\\') return false;
            var stem = seg;
            var dot = seg.IndexOf('.');
            if (dot >= 0) stem = seg[..dot];
            if (Reserved.Contains(stem.TrimEnd(' '))) return false;
        }
        return true;
    }

    public static string? Parent(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? null : path[..i];
    }

    public static string Name(string path)
    {
        var i = path.LastIndexOf('/');
        return i < 0 ? path : path[(i + 1)..];
    }

    public static int Depth(string path)
    {
        var n = 0;
        foreach (var c in path) if (c == '/') n++;
        return n;
    }

    public static string ConflictName(string path, string machine, DateTime now)
    {
        var parent = Parent(path);
        var name = Name(path);
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var ext = dot > 0 ? name[dot..] : "";
        var result = $"{stem} (conflict {machine} {now:yyyy-MM-dd HHmmss}){ext}";
        return parent is null ? result : parent + "/" + result;
    }
}
