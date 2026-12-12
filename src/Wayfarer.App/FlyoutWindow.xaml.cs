using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Wayfarer.Windows;

namespace Wayfarer.App;

/// <summary>
/// The small panel that opens above the notification area when the tray icon is clicked:
/// every folder with its status, the latest activity and the main actions.
/// </summary>
public partial class FlyoutWindow : Window
{
    readonly WayfarerService _service;
    readonly Action _openMain, _addFolder, _quit;
    readonly ObservableCollection<PairVm> _pairs = new();
    readonly DispatcherTimer _refresh;
    DateTime _hiddenAt = DateTime.MinValue;

    public FlyoutWindow(WayfarerService service, Action openMain, Action addFolder, Action quit)
    {
        _service = service;
        _openMain = openMain;
        _addFolder = addFolder;
        _quit = quit;
        InitializeComponent();
        PairList.ItemsSource = _pairs;
        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _refresh.Tick += (_, _) => { _refresh.Stop(); if (IsVisible) Refresh(); };
        service.Changed += () => Dispatcher.BeginInvoke(() => { if (IsVisible && !_refresh.IsEnabled) _refresh.Start(); });
        Theme.Changed += () => { if (IsVisible) Refresh(); };
        // Clicking anywhere else closes the panel, like other notification-area panels.
        Deactivated += (_, _) => Dismiss();
        SizeChanged += (_, _) => Place();
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Dismiss(); };
    }

    /// <summary>Opens the panel, or closes it when it is already open (a second click on the tray icon).</summary>
    public void Toggle()
    {
        // The click that closes the panel by taking focus away must not immediately open it again.
        if (IsVisible || DateTime.UtcNow - _hiddenAt < TimeSpan.FromMilliseconds(350))
        {
            Dismiss();
            return;
        }
        Refresh();
        Show();
        Place();
        Activate();
        // Start clean each time: no button keeps the focus ring or the hover highlight from the last visit.
        System.Windows.Input.Keyboard.ClearFocus();
        System.Windows.Input.FocusManager.SetFocusedElement(this, null);
        System.Windows.Input.Mouse.Synchronize();
    }

    void Dismiss()
    {
        if (!IsVisible) return;
        _hiddenAt = DateTime.UtcNow;
        Hide();
    }

    /// <summary>Bottom-right corner of the work area, just above the taskbar.</summary>
    void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth;
        Top = area.Bottom - ActualHeight;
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

        var (text, key) = MainWindow.Overall(hosts, configured);
        OverallText.Text = text;
        OverallDot.Fill = Theme.Get(key);

        var allPaused = hosts.Count > 0 && hosts.All(h => h.Config.Paused);
        PauseAll.Content = allPaused ? "Resume" : "Pause";
        PauseAll.Visibility = hosts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SyncAll.Visibility = hosts.Count > 0 && !allPaused ? Visibility.Visible : Visibility.Collapsed;

        var recent = _service.RecentActivity.Take(4).Select(a => ActivityVm.From(a.Pair, a.Activity)).ToList();
        RecentList.ItemsSource = recent;
        RecentEmpty.Visibility = recent.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void SyncAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var h in _service.Hosts) h.Runner?.SyncNow();
    }

    void PauseAll_Click(object sender, RoutedEventArgs e)
    {
        var hosts = _service.Hosts;
        var allPaused = hosts.Count > 0 && hosts.All(h => h.Config.Paused);
        foreach (var h in hosts) _service.SetPaused(h.Config.Id, !allPaused);
        Refresh();
    }

    void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var id = (string)((FrameworkElement)sender).Tag;
        if (_service.Hosts.FirstOrDefault(h => h.Config.Id == id) is not { } host) return;
        try
        {
            Directory.CreateDirectory(host.Config.LocalPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{host.Config.LocalPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { App.Log("Open folder: " + ex.Message); }
        Dismiss();
    }

    void OpenMain_Click(object sender, RoutedEventArgs e)
    {
        Dismiss();
        _openMain();
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        Dismiss();
        _addFolder();
    }

    void Quit_Click(object sender, RoutedEventArgs e)
    {
        Dismiss();
        _quit();
    }
}
