using System.Diagnostics;
using System.Reflection;
using Wayfarer.Core.Sync;
using Wayfarer.Windows;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Wayfarer.App;

/// <summary>The notification-area icon and its menu.</summary>
sealed class TrayIcon : IDisposable
{
    readonly WayfarerService _service;
    readonly Forms.NotifyIcon _icon;
    readonly Forms.ContextMenuStrip _menu;
    readonly Action _open;
    readonly Action _quit;
    readonly Dictionary<string, Drawing.Icon> _icons = new();
    string _badge = "";
    readonly HashSet<string> _alerted = new();

    public TrayIcon(WayfarerService service, Action open, Action flyout, Action quit)
    {
        _service = service;
        _open = open;
        _quit = quit;
        _menu = new Forms.ContextMenuStrip
        {
            Renderer = new Forms.ToolStripProfessionalRenderer(new ThemeColors()) { RoundedEdges = false },
            ShowImageMargin = false,
            Font = new Drawing.Font("Segoe UI", 9.5f),
        };
        _menu.Opening += (_, _) => BuildMenu();
        _icon = new Forms.NotifyIcon
        {
            Icon = IconFor(""),
            Text = "Wayfarer",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        // Left click opens the panel above the notification area; double-click opens the full window.
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) flyout(); };
        _icon.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _open(); };
        BuildMenu();
    }

    /// <summary>The badge to show for the overall state: "" (none), "busy", "paused", "warn" or "err".</summary>
    public static string BadgeFor(string overallText, string brushKey) => brushKey switch
    {
        "Busy" => "busy",
        "Warn" => "warn",
        "Err" => "err",
        "Muted" when overallText == "Paused" => "paused",
        _ => "",
    };

    Drawing.Icon IconFor(string badge)
    {
        if (_icons.TryGetValue(badge, out var cached)) return cached;
        Drawing.Icon icon;
        try
        {
            using var bitmap = Render(Forms.SystemInformation.SmallIconSize.Width, badge);
            icon = Drawing.Icon.FromHandle(bitmap.GetHicon());
        }
        catch { icon = Drawing.SystemIcons.Application; }
        return _icons[badge] = icon;
    }

    /// <summary>Draws the app icon at the given size with a small status badge in the lower right corner.</summary>
    public static Drawing.Bitmap Render(int size, string badge)
    {
        var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Drawing.Graphics.FromImage(bitmap);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.InterpolationMode = Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("wayfarer.ico"))
        {
            if (stream is not null)
            {
                using var icon = new Drawing.Icon(stream, size, size);
                using var image = icon.ToBitmap();
                g.DrawImage(image, 0, 0, size, size);
            }
        }
        if (badge.Length == 0) return bitmap;

        var color = badge switch
        {
            "busy" => Drawing.Color.FromArgb(0xB9, 0xA2, 0xF5),
            "paused" => Drawing.Color.FromArgb(0xC8, 0xC0, 0xB4),
            "warn" => Drawing.Color.FromArgb(0xF5, 0xB0, 0x41),
            _ => Drawing.Color.FromArgb(0xFF, 0x6B, 0x81),
        };
        float d = Math.Max(8f, size * 0.48f), x = size - d, y = size - d;
        using (var rim = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x1C, 0x1A, 0x17))) g.FillEllipse(rim, x - 1, y - 1, d + 1, d + 1);
        using (var fill = new Drawing.SolidBrush(color)) g.FillEllipse(fill, x, y, d - 1, d - 1);
        // A mark inside the badge, when there is room for one.
        if (d >= 9)
        {
            float cx = x + (d - 1) / 2, cy = y + (d - 1) / 2, r = d * 0.22f;
            using var pen = new Drawing.Pen(Drawing.Color.FromArgb(0x1C, 0x1A, 0x17), Math.Max(1.2f, d * 0.14f))
            {
                StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round,
            };
            switch (badge)
            {
                case "paused":
                    g.DrawLine(pen, cx - r * 0.7f, cy - r, cx - r * 0.7f, cy + r);
                    g.DrawLine(pen, cx + r * 0.7f, cy - r, cx + r * 0.7f, cy + r);
                    break;
                case "warn":
                    g.DrawLine(pen, cx, cy - r * 1.2f, cx, cy + r * 0.2f);
                    g.DrawLine(pen, cx, cy + r * 1.2f, cx, cy + r * 1.25f);
                    break;
                case "err":
                    g.DrawLine(pen, cx - r, cy - r, cx + r, cy + r);
                    g.DrawLine(pen, cx - r, cy + r, cx + r, cy - r);
                    break;
                default: // busy: two arrows chasing each other, drawn as an open ring
                    g.DrawArc(pen, cx - r * 1.1f, cy - r * 1.1f, r * 2.2f, r * 2.2f, 30, 250);
                    break;
            }
        }
        return bitmap;
    }

    void BuildMenu()
    {
        _menu.Items.Clear();
        _menu.BackColor = Theme.Drawing("Panel");
        _menu.ForeColor = Theme.Drawing("Text");
        var open = new Forms.ToolStripMenuItem("Open Wayfarer", null, (_, _) => _open());
        open.Font = new Drawing.Font(_menu.Font, Drawing.FontStyle.Bold);
        _menu.Items.Add(open);
        var hosts = _service.Hosts;
        if (hosts.Count > 0) _menu.Items.Add(new Forms.ToolStripSeparator());
        foreach (var host in hosts)
        {
            var (text, _) = Theme.Describe(host);
            var path = host.Config.LocalPath;
            _menu.Items.Add(new Forms.ToolStripMenuItem($"{host.Config.Name}   ({text})", null, (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true }); }
                catch { }
            }));
        }
        if (hosts.Count > 0)
        {
            _menu.Items.Add(new Forms.ToolStripSeparator());
            _menu.Items.Add(new Forms.ToolStripMenuItem("Sync all now", null, (_, _) =>
            {
                foreach (var h in _service.Hosts) h.Runner?.SyncNow();
            }));
            var allPaused = hosts.All(h => h.Config.Paused);
            _menu.Items.Add(new Forms.ToolStripMenuItem(allPaused ? "Resume syncing" : "Pause syncing", null, (_, _) =>
            {
                foreach (var h in _service.Hosts) _service.SetPaused(h.Config.Id, !allPaused);
            }));
        }
        _menu.Items.Add(new Forms.ToolStripSeparator());
        _menu.Items.Add(new Forms.ToolStripMenuItem("Quit Wayfarer", null, (_, _) => _quit()));
        foreach (Forms.ToolStripItem item in _menu.Items) item.ForeColor = Theme.Drawing("Text");
    }

    /// <summary>Updates the tooltip and raises a notification when a folder newly needs the user.</summary>
    public void Refresh()
    {
        var hosts = _service.Hosts;
        var (text, key) = MainWindow.Overall(hosts, _service.Config.Pairs.Count);
        // Tooltip: the overall state, then how many folders are in each state.
        var counts = hosts.GroupBy(h => Theme.Describe(h).Text).Select(g => $"{g.Count()} {g.Key.ToLowerInvariant()}");
        var tip = "Wayfarer - " + text + (hosts.Count > 1 ? "\n" + string.Join(", ", counts) : "");
        _icon.Text = tip.Length > 120 ? tip[..120] : tip;
        var badge = BadgeFor(text, key);
        if (badge != _badge)
        {
            _badge = badge;
            _icon.Icon = IconFor(badge);
        }
        foreach (var host in hosts)
        {
            var needsUser = host.StartError is not null || host.Status.State is PairState.NeedsAttention or PairState.Error;
            var id = host.Config.Id;
            if (!needsUser) _alerted.Remove(id);
            else if (_alerted.Add(id))
            {
                var message = host.StartError ?? host.Status.Message;
                if (message.Length > 200) message = message[..200];
                _icon.ShowBalloonTip(8000, "Wayfarer: " + host.Config.Name, message, Forms.ToolTipIcon.Warning);
            }
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
    }

    /// <summary>Menu colours that follow the current theme.</summary>
    sealed class ThemeColors : Forms.ProfessionalColorTable
    {
        static Drawing.Color Background => Theme.Drawing("Panel");
        static Drawing.Color Selected => Theme.Drawing("Hover");
        static Drawing.Color Border => Theme.Drawing("CardBorder");

        public override Drawing.Color ToolStripDropDownBackground => Background;
        public override Drawing.Color MenuBorder => Border;
        public override Drawing.Color MenuItemBorder => Selected;
        public override Drawing.Color MenuItemSelected => Selected;
        public override Drawing.Color MenuItemSelectedGradientBegin => Selected;
        public override Drawing.Color MenuItemSelectedGradientEnd => Selected;
        public override Drawing.Color MenuItemPressedGradientBegin => Selected;
        public override Drawing.Color MenuItemPressedGradientEnd => Selected;
        public override Drawing.Color ImageMarginGradientBegin => Background;
        public override Drawing.Color ImageMarginGradientMiddle => Background;
        public override Drawing.Color ImageMarginGradientEnd => Background;
        public override Drawing.Color SeparatorDark => Border;
        public override Drawing.Color SeparatorLight => Border;
    }
}
