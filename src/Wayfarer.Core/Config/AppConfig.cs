using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wayfarer.Core.Config;

public enum SyncMode
{
    /// <summary>Files can be online-only and download when opened (Windows Cloud Files).</summary>
    OnDemand,
    /// <summary>Every file is kept on this PC.</summary>
    FullCopy,
}

public sealed class SyncPairConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public string AccountName { get; set; } = "";
    /// <summary>Account key, encrypted for the current Windows user. Never stored in plain text.</summary>
    public string ProtectedKey { get; set; } = "";
    public string Container { get; set; } = "";
    public string Prefix { get; set; } = "";
    public string EndpointSuffix { get; set; } = "core.windows.net";
    /// <summary>Optional full blob endpoint, for the Azurite emulator or a custom domain. Overrides the account name and suffix.</summary>
    public string? ServiceUri { get; set; }
    public SyncMode Mode { get; set; } = SyncMode.OnDemand;
    public bool Paused { get; set; }
    public int PollSeconds { get; set; } = 30;

    public SyncPairConfig Clone() => (SyncPairConfig)MemberwiseClone();
}

public sealed class AppConfig
{
    public List<SyncPairConfig> Pairs { get; set; } = new();
    public bool StartWithWindows { get; set; } = true;
    /// <summary>Colour theme of the app window: "Dark" (default) or "Light".</summary>
    public string Theme { get; set; } = "Dark";
}

public interface ISecretProtector
{
    string Protect(string secret);
    string Unprotect(string protectedSecret);
}

public sealed class ConfigStore
{
    static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string Directory { get; }
    public string FilePath => Path.Combine(Directory, "config.json");

    public ConfigStore(string? directory = null)
    {
        // WAYFARER_CONFIG_DIR lets tests and side-by-side setups use a separate profile.
        var overridden = Environment.GetEnvironmentVariable("WAYFARER_CONFIG_DIR");
        Directory = directory ?? (string.IsNullOrWhiteSpace(overridden) ? null : overridden) ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wayfarer");
    }

    public string StatePath(string pairId) => Path.Combine(Directory, "state", pairId + ".db");

    public AppConfig Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Json) ?? new AppConfig();
        }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".broken", true);
        }
        return new AppConfig();
    }

    public void Save(AppConfig config)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var tmp = FilePath + ".new";
        File.WriteAllText(tmp, JsonSerializer.Serialize(config, Json));
        File.Move(tmp, FilePath, true);
    }
}

public static class PairValidation
{
    /// <summary>Returns a problem description, or null when the settings look valid.</summary>
    public static string? Validate(SyncPairConfig pair, IEnumerable<SyncPairConfig> others)
    {
        if (string.IsNullOrWhiteSpace(pair.LocalPath)) return "Choose a local folder.";
        if (!Path.IsPathFullyQualified(pair.LocalPath)) return "The local folder must be a full path.";
        if (pair.AccountName.Length is < 3 or > 24 || !pair.AccountName.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9'))
            return "The storage account name is 3 to 24 lowercase letters and numbers.";
        var c = pair.Container;
        if (c != "$root" && c != "$web" && (c.Length is < 3 or > 63 || c.StartsWith('-') || c.EndsWith('-') || c.Contains("--") ||
            !c.All(ch => ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            return "The container name is 3 to 63 lowercase letters, numbers and single hyphens.";
        var mine = Normalize(pair.LocalPath);
        foreach (var o in others)
        {
            if (o.Id == pair.Id) continue;
            var theirs = Normalize(o.LocalPath);
            if (mine.StartsWith(theirs, StringComparison.OrdinalIgnoreCase) || theirs.StartsWith(mine, StringComparison.OrdinalIgnoreCase))
                return $"This folder overlaps with the folder of \"{o.Name}\".";
        }
        return null;
    }

    static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
}
