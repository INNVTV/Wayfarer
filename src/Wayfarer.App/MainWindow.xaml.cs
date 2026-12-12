using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Wayfarer.Core.Sync;
using Wayfarer.Windows;

namespace Wayfarer.App;

public partial class MainWindow : Window
{
    readonly WayfarerService _service;
    readonly ObservableCollection<PairVm> _pairs = new();
    readonly DispatcherTimer _refresh;
    bool _activityShown;

    public MainWindow(WayfarerService service)
    {
        _service = service;
        InitializeComponent();
        PairList.ItemsSource = _pairs;
        AutoStartCheck.IsChecked = service.Config.StartWithWindows;
        VersionText.Text = "v" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0");
        // Status changes can arrive in bursts; redraw at most a few times per second.
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refresh.Tick += (_, _) => { _refresh.Stop(); Refresh(); };
        service.Changed += () => Dispatcher.BeginInvoke(() => { if (!_refresh.IsEnabled) _refresh.Start(); });
        SourceInitialized += (_, _) => DarkTitleBar.Apply(this);
        Refresh();
    }

    void Refresh()
    {
        var hosts = _service.Hosts;
        var configured = _service.Config.Pairs.Count;
        for (var i = _pairs.Count - 1; i >= 0; i--)
            if (hosts.All(h => h.Config.Id != _pairs[i].Id)) _pairs.RemoveAt(i);
        foreach (var host in hosts)
        {
            var vm = _pairs.FirstOrDefault(p => p.Id == host.Config.Id);
            if (vm is null)
            {
                vm = new PairVm { Id = host.Config.Id };
                _pairs.Add(vm);
            }
            vm.Update(host);
        }
        EmptyState.Visibility = configured == 0 ? Visibility.Visible : Visibility.Collapsed;

        var (text, key) = Overall(hosts, configured);
        OverallText.Text = text;
        OverallDot.Fill = Theme.Get(key);
        if (_activityShown) ActivityList.ItemsSource = _service.RecentActivity.Take(150).Select(a => ActivityVm.From(a.Pair, a.Activity)).ToList();
    }

    public static (string Text, string BrushKey) Overall(IReadOnlyList<PairHost> hosts, int configured)
    {
        if (configured == 0) return ("No folders yet", "Muted");
        if (hosts.Count < configured) return ("Starting", "Muted");
        if (hosts.Any(h => h.StartError is not null || h.Status.State == PairState.Error)) return ("A folder has a problem", "Err");
        if (hosts.Any(h => h.Status.State == PairState.NeedsAttention)) return ("A folder needs your decision", "Warn");
        if (hosts.Any(h => h.Status.State == PairState.Offline)) return ("Offline", "Warn");
        if (hosts.Any(h => h.Status.State is PairState.Syncing or PairState.Starting)) return ("Syncing", "AccentHover");
        if (hosts.All(h => h.Status.State == PairState.Paused)) return ("Paused", "Muted");
        return ("All folders up to date", "Ok");
    }

    PairHost? Host(object sender) =>
        _service.Hosts.FirstOrDefault(h => h.Config.Id == (string)((FrameworkElement)sender).Tag);

    void Add_Click(object sender, RoutedEventArgs e) => new PairDialog(_service, null) { Owner = this }.ShowDialog();

    void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is { } host) new PairDialog(_service, host.Config) { Owner = this }.ShowDialog();
    }

    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is not { } host) return;
        try
        {
            Directory.CreateDirectory(host.Config.LocalPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{host.Config.LocalPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { App.Log("Open folder: " + ex.Message); }
    }

    void Sync_Click(object sender, RoutedEventArgs e) => Host(sender)?.Runner?.SyncNow();

    void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is { } host) _service.SetPaused(host.Config.Id, !host.Config.Paused);
    }

    async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is { } host) await _service.UpdatePairAsync(host.Config.Id, _ => { });
    }

    void KeepLocal_Click(object sender, RoutedEventArgs e) => SetPinned(sender, true);

    void FreeSpace_Click(object sender, RoutedEventArgs e) => SetPinned(sender, false);

    async void SetPinned(object sender, bool pinned)
    {
        if (Host(sender) is not { Cloud: { } cloud } host) return;
        var button = (FrameworkElement)sender;
        button.IsEnabled = false;
        try
        {
            await Task.Run(() => cloud.SetPinned("", pinned));
            host.Runner?.SyncNow();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Wayfarer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { button.IsEnabled = true; }
    }

    async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is not { } host) return;
        var answer = MessageBox.Show(this,
            $"Stop syncing \"{host.Config.Name}\"?\n\n" +
            "Nothing is deleted from the Azure container.\n" +
            "Files already downloaded stay on this PC as ordinary files.\n" +
            "Online-only files are removed from this PC, because their data lives only in Azure.",
            "Remove folder", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        IsEnabled = false;
        try { await _service.RemovePairAsync(host.Config.Id); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Wayfarer", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { IsEnabled = true; }
    }

    void Restore_Click(object sender, RoutedEventArgs e) => Host(sender)?.Runner?.ResetAndMerge();

    void ConfirmDelete_Click(object sender, RoutedEventArgs e)
    {
        if (Host(sender) is not { } host) return;
        var answer = MessageBox.Show(this, host.Status.Message + "\n\nThis cannot be undone. Delete them?", "Confirm deletion",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer == MessageBoxResult.OK) host.Runner?.ConfirmMassDelete();
    }

    void ActivityToggle_Click(object sender, RoutedEventArgs e)
    {
        _activityShown = !_activityShown;
        ActivityScroll.Visibility = _activityShown ? Visibility.Visible : Visibility.Collapsed;
        ActivityToggle.Content = _activityShown ? "Hide" : "Show";
        Refresh();
    }

    void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        var enabled = AutoStartCheck.IsChecked == true;
        try
        {
            _service.Config.StartWithWindows = enabled;
            _service.SaveSettings();
            AutoStart.Set(enabled);
        }
        catch (Exception ex) { App.Log("Autostart: " + ex.Message); }
    }
}

/// <summary>Gives the window a dark purple title bar on Windows 10 and 11.</summary>
static class DarkTitleBar
{
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Apply(Window window)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            var on = 1;
            DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));      // dark mode frame
            var caption = 0x003A0F1E;                                   // COLORREF 0x00BBGGRR for #1E0F3A
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // caption colour (Windows 11)
            var text = 0x00FEEAF1;                                      // #F1EAFE
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
        }
        catch { /* purely cosmetic */ }
    }
}
