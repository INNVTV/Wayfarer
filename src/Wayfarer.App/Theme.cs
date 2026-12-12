using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Wayfarer.Core.Sync;
using Wayfarer.Windows;

namespace Wayfarer.App;

/// <summary>The colour themes. "Dark" (neutral charcoal) is the default; "Light" is parchment; "Purple" is the original Viking purple, kept for reference.</summary>
public static class Theme
{
    public const string Light = "Light", Dark = "Dark", Purple = "Purple";

    sealed record Palette(bool IsDark, string WindowTop, string WindowBottom, Dictionary<string, string> Colors);

    static readonly Dictionary<string, Palette> Palettes = new(StringComparer.OrdinalIgnoreCase)
    {
        // Parchment with dusty purple
        [Light] = new(false, "#F6F1E7", "#EEE7DA", new()
        {
            ["Bg"] = "#F1EBDF", ["Panel"] = "#FFFFFF", ["Card"] = "#FFFFFF", ["CardBorder"] = "#DDD3C2", ["Hover"] = "#F4EFE6",
            ["Accent"] = "#625082", ["AccentHover"] = "#746395", ["AccentPressed"] = "#524270", ["AccentText"] = "#FFFFFF", ["Busy"] = "#625082",
            ["Gold"] = "#625082", ["Text"] = "#2A2433", ["Muted"] = "#776F80", ["Ok"] = "#1E8E55", ["Warn"] = "#B36B00",
            ["WarnBg"] = "#FFF3D6", ["Err"] = "#C62846", ["Input"] = "#FFFFFF", ["InputBorder"] = "#CFC4B0", ["Scroll"] = "#CFC4B0",
        }),
        // Neutral charcoal with gold: plain greys with no colour tint
        [Dark] = new(true, "#1C1C1C", "#191919", new()
        {
            ["Bg"] = "#191919", ["Panel"] = "#212121", ["Card"] = "#262626", ["CardBorder"] = "#3A3A3A", ["Hover"] = "#333333",
            ["Accent"] = "#E0B95A", ["AccentHover"] = "#EBC977", ["AccentPressed"] = "#C9A247", ["AccentText"] = "#1E1707", ["Busy"] = "#B9A2F5",
            ["Gold"] = "#E0B95A", ["Text"] = "#EDEDED", ["Muted"] = "#9B9B9B", ["Ok"] = "#6EE7A8", ["Warn"] = "#F5B041", ["WarnBg"] = "#3A2A14",
            ["Err"] = "#FF6B81", ["Input"] = "#141414", ["InputBorder"] = "#4A4A4A", ["Scroll"] = "#4A4A4A",
        }),
        // The first Wayfarer theme: deep Viking purple. Not offered in the window; set "Theme": "Purple" in config.json to use it.
        [Purple] = new(true, "#1E0F3A", "#120820", new()
        {
            ["Bg"] = "#140A24", ["Panel"] = "#1C1033", ["Card"] = "#251643", ["CardBorder"] = "#3A2466", ["Hover"] = "#33205C",
            ["Accent"] = "#8B5CF6", ["AccentHover"] = "#A07BFA", ["AccentPressed"] = "#7446E0", ["AccentText"] = "#FFFFFF", ["Busy"] = "#A07BFA",
            ["Gold"] = "#E9C46A", ["Text"] = "#F1EAFE", ["Muted"] = "#A898C8", ["Ok"] = "#6EE7A8", ["Warn"] = "#F5B041", ["WarnBg"] = "#3A2A14",
            ["Err"] = "#FF6B81", ["Input"] = "#170C2B", ["InputBorder"] = "#46307A", ["Scroll"] = "#4B3486",
        }),
    };

    static Palette _palette = Palettes[Light];

    public static string Current { get; private set; } = Light;
    public static bool IsDark => _palette.IsDark;

    /// <summary>Raised after the colours change, so code that holds brushes can fetch them again.</summary>
    public static event Action? Changed;

    public static string Normalize(string? name) =>
        name is not null && Palettes.Keys.FirstOrDefault(k => k.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase)) is { } known ? known : Dark;

    public static void Apply(string? name)
    {
        Current = Normalize(name);
        _palette = Palettes[Current];
        var resources = Application.Current.Resources;
        foreach (var (key, hex) in _palette.Colors) resources[key] = Frozen(new SolidColorBrush(Color(hex)));
        resources["WindowBg"] = Frozen(new LinearGradientBrush(Color(_palette.WindowTop), Color(_palette.WindowBottom), 90));
        foreach (Window window in Application.Current.Windows) ApplyTitleBar(window);
        Changed?.Invoke();
    }

    public static Brush Get(string key) => (Brush)Application.Current.Resources[key];

    public static Color Color(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static System.Drawing.Color Drawing(string key)
    {
        var c = Color(_palette.Colors[key]);
        return System.Drawing.Color.FromArgb(c.R, c.G, c.B);
    }

    static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Matches the window's title bar to the theme on Windows 10 and 11.</summary>
    public static void ApplyTitleBar(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dark = IsDark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));     // dark or light frame
            var caption = ColorRef(Color(_palette.WindowTop));
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // caption colour (Windows 11)
            var text = ColorRef(Color(_palette.Colors["Text"]));
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch { /* purely cosmetic */ }
    }

    static int ColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);   // COLORREF is 0x00BBGGRR

    public static (string Text, Brush Brush) Describe(PairHost host)
    {
        if (host.StartError is not null) return ("Cannot start", Get("Err"));
        var status = host.Status;
        return status.State switch
        {
            PairState.Starting => ("Starting", Get("Muted")),
            PairState.Syncing => ("Syncing", Get("Busy")),
            PairState.UpToDate => status.Issues.Count == 0 ? ("Up to date", Get("Ok")) : ("Up to date, with notes", Get("Warn")),
            PairState.Paused => ("Paused", Get("Muted")),
            PairState.Offline => ("Offline, will retry", Get("Warn")),
            PairState.NeedsAttention => ("Needs your decision", Get("Warn")),
            _ => ("Problem", Get("Err")),
        };
    }
}
