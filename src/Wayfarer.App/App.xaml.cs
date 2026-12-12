using System.Windows;
using Wayfarer.Windows;

namespace Wayfarer.App;

public partial class App : Application
{
    const string MutexName = @"Local\Wayfarer.SingleInstance";
    const string ShowEventName = @"Local\Wayfarer.Show";
    const string QuitEventName = @"Local\Wayfarer.Quit";

    Mutex? _mutex;
    WayfarerService? _service;
    TrayIcon? _tray;
    MainWindow? _window;
    FlyoutWindow? _flyout;
    bool _quitting;

    public static string LogPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Wayfarer", "wayfarer.log");

    public static void Log(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 2_000_000) File.Delete(LogPath);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
        }
        catch { /* logging must never break the app */ }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var args = e.Args.Select(a => a.ToLowerInvariant()).ToList();

        if (args.Contains("--detach-all") || args.Contains("--quit"))
        {
            // Used by the uninstaller: stop the running copy, then turn sync folders back into ordinary folders.
            SignalRunningInstance(QuitEventName);
            if (args.Contains("--detach-all"))
            {
                WaitForOtherInstanceToExit();
                try
                {
                    new WayfarerService().DetachAll();
                    AutoStart.Set(false);
                }
                catch (Exception ex) { Log("detach-all failed: " + ex); }
            }
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            SignalRunningInstance(ShowEventName);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ex) =>
        {
            Log("UI error: " + ex.Exception);
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) => Log("Fatal: " + ex.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, ex) => { Log("Task error: " + ex.Exception); ex.SetObserved(); };

        try
        {
            _service = new WayfarerService();
            // WAYFARER_THEME lets automated UI checks show a theme without changing the saved setting.
            var themeOverride = Environment.GetEnvironmentVariable("WAYFARER_THEME");
            Theme.Apply(string.IsNullOrWhiteSpace(themeOverride) ? _service.Config.Theme : themeOverride);
            // Keep the Run entry pointing at this copy of the app (it may have moved or been reinstalled).
            AutoStart.Set(_service.Config.StartWithWindows);
            _flyout = new FlyoutWindow(_service, ShowMainWindow, AddFolder, Quit);
            _tray = new TrayIcon(_service, ShowMainWindow, () => _flyout?.Toggle(), Quit);
            _service.Changed += () => Dispatcher.BeginInvoke(() => _tray?.Refresh());
            StartSignalListener();
            var background = args.Contains(AutoStart.BackgroundArgument);
            if (!background || _service.Config.Pairs.Count == 0) ShowMainWindow();
            await Task.Run(_service.Start);
            _tray.Refresh();
            // Lets automated UI checks open the add-folder dialog without clicking.
            if (Environment.GetEnvironmentVariable("WAYFARER_UI_TEST") == "add" && _window is not null)
                new PairDialog(_service, null) { Owner = _window }.Show();
            // And lets them flip the Light / Dark switch the way a click would.
            if (Environment.GetEnvironmentVariable("WAYFARER_UI_TEST") == "flyout") _flyout.Toggle();
            // Writes the tray icon in each state to a folder, so the badges can be checked without a visible tray.
            if (Environment.GetEnvironmentVariable("WAYFARER_ICON_DUMP") is { Length: > 0 } dump)
            {
                Directory.CreateDirectory(dump);
                foreach (var badge in new[] { "", "busy", "paused", "warn", "err" })
                    foreach (var size in new[] { 16, 32, 64 })
                    {
                        using var bitmap = TrayIcon.Render(size, badge);
                        bitmap.Save(Path.Combine(dump, $"tray-{(badge.Length == 0 ? "ok" : badge)}-{size}.png"));
                    }
            }
            if (Environment.GetEnvironmentVariable("WAYFARER_UI_TEST") == "theme") _window?.SwitchTheme(Theme.IsDark ? Theme.Light : Theme.Dark);
        }
        catch (Exception ex)
        {
            Log("Startup failed: " + ex);
            MessageBox.Show("Wayfarer could not start:\n\n" + ex.Message, "Wayfarer", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown();
        }
    }

    static void SignalRunningInstance(string name)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out var handle))
                using (handle) handle.Set();
        }
        catch { }
    }

    static void WaitForOtherInstanceToExit()
    {
        for (var i = 0; i < 100; i++)
        {
            if (!Mutex.TryOpenExisting(MutexName, out var m)) return;
            m.Dispose();
            Thread.Sleep(150);
        }
    }

    void StartSignalListener()
    {
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var quit = new EventWaitHandle(false, EventResetMode.AutoReset, QuitEventName);
        var thread = new Thread(() =>
        {
            while (true)
            {
                var which = WaitHandle.WaitAny([show, quit]);
                if (which == 0) Dispatcher.BeginInvoke(ShowMainWindow);
                else
                {
                    Dispatcher.BeginInvoke(Quit);
                    return;
                }
            }
        }) { IsBackground = true, Name = "Wayfarer signals" };
        thread.Start();
    }

    void ShowMainWindow()
    {
        if (_service is null) return;
        if (_window is null)
        {
            _window = new MainWindow(_service);
            _window.Closing += (_, e) =>
            {
                if (_quitting) return;
                // Closing the window keeps Wayfarer syncing in the tray.
                e.Cancel = true;
                _window.Hide();
            };
        }
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    void AddFolder()
    {
        if (_service is null) return;
        ShowMainWindow();
        new PairDialog(_service, null) { Owner = _window }.ShowDialog();
    }

    async void Quit()
    {
        if (_quitting) return;
        _quitting = true;
        _tray?.Dispose();
        _flyout?.Close();
        _window?.Close();
        try
        {
            if (_service is not null) await Task.Run(async () => await _service.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(8));
        }
        catch (Exception ex) { Log("Shutdown: " + ex.Message); }
        _mutex?.Dispose();
        Shutdown();
    }
}
