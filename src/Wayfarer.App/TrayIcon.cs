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
    readonly HashSet<string> _alerted = new();

    public TrayIcon(WayfarerService service, Action open, Action quit)
    {
        _service = service;
        _open = open;
        _quit = quit;
        _menu = new Forms.ContextMenuStrip
        {
            Renderer = new Forms.ToolStripProfessionalRenderer(new PurpleColors()) { RoundedEdges = false },
            ShowImageMargin = false,
            BackColor = PurpleColors.Background,
            ForeColor = PurpleColors.Text,
            Font = new Drawing.Font("Segoe UI", 9.5f),
        };
        _menu.Opening += (_, _) => BuildMenu();
        _icon = new Forms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "Wayfarer",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) _open(); };
        BuildMenu();
    }

    static Drawing.Icon LoadIcon()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("wayfarer.ico");
        return stream is null ? Drawing.SystemIcons.Application : new Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
    }

    void BuildMenu()
    {
        _menu.Items.Clear();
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
        foreach (Forms.ToolStripItem item in _menu.Items) item.ForeColor = PurpleColors.Text;
    }

    /// <summary>Updates the tooltip and raises a notification when a folder newly needs the user.</summary>
    public void Refresh()
    {
        var hosts = _service.Hosts;
        var (text, _) = MainWindow.Overall(hosts, _service.Config.Pairs.Count);
        var tip = "Wayfarer - " + text;
        _icon.Text = tip.Length > 60 ? tip[..60] : tip;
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

    sealed class PurpleColors : Forms.ProfessionalColorTable
    {
        public static readonly Drawing.Color Background = Drawing.Color.FromArgb(0x1C, 0x10, 0x33);
        public static readonly Drawing.Color Text = Drawing.Color.FromArgb(0xF1, 0xEA, 0xFE);
        static readonly Drawing.Color Selected = Drawing.Color.FromArgb(0x4B, 0x34, 0x86);
        static readonly Drawing.Color Border = Drawing.Color.FromArgb(0x3A, 0x24, 0x66);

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
