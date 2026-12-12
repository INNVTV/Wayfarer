using Wayfarer.Core;
using Wayfarer.Core.Config;
using Wayfarer.Core.Local;
using Wayfarer.Core.Remote;
using Wayfarer.Core.State;
using Wayfarer.Core.Sync;
using Wayfarer.Windows.CloudFiles;

namespace Wayfarer.Windows;

/// <summary>One running folder pair: storage client, state, local replica, sync loop.</summary>
public sealed class PairHost : IAsyncDisposable
{
    public SyncPairConfig Config { get; }
    public SyncPairRunner? Runner { get; private set; }
    public CloudFilesReplica? Cloud { get; private set; }
    /// <summary>Set when the pair could not be started at all.</summary>
    public string? StartError { get; private set; }
    SyncRootConnection? _connection;
    IStateStore? _state;

    public PairStatus Status => Runner?.Status ??
        new PairStatus(PairState.Error, StartError ?? "Not running", null, [], 0);

    PairHost(SyncPairConfig config) => Config = config;

    public static PairHost Start(SyncPairConfig config, ConfigStore store, ISecretProtector protector,
        string iconResource, Action<SyncPairConfig, SyncActivity> activity, Action<PairHost> statusChanged)
    {
        var host = new PairHost(config);
        try
        {
            var problem = FolderChecks.Check(config);
            if (problem is not null) throw new InvalidOperationException(problem);
            var key = protector.Unprotect(config.ProtectedKey);
            var remote = new AzureBlobRemoteStore(config.AccountName, key, config.Container, config.Prefix, config.EndpointSuffix,
                string.IsNullOrWhiteSpace(config.ServiceUri) ? null : new Uri(config.ServiceUri));
            Directory.CreateDirectory(config.LocalPath);
            host._state = new SqliteStateStore(store.StatePath(config.Id));
            void Log(SyncActivity a) => activity(config, a);

            ILocalReplica local;
            if (config.Mode == SyncMode.OnDemand)
            {
                if (!SyncRoots.IsSupported) throw new InvalidOperationException("This version of Windows does not support online-only files. Use \"Keep everything on this PC\".");
                SyncRoots.Register(config.Id, config.LocalPath, "Wayfarer - " + config.Name, iconResource);
                host.Cloud = new CloudFilesReplica(config.LocalPath)
                {
                    Warning = (path, e) => Log(new SyncActivity(DateTimeOffset.Now, ActivityKind.Warning, path, e.Message)),
                };
                local = host.Cloud;
                host._connection = new SyncRootConnection(host.Cloud.RootPath, remote, _ => host.Runner?.SyncNow(), Log);
            }
            else local = new PlainLocalReplica(config.LocalPath);

            var engine = new SyncEngine(local, remote, host._state, new SyncOptions(), Log);
            host.Runner = new SyncPairRunner(local, engine, TimeSpan.FromSeconds(Math.Clamp(config.PollSeconds, 5, 3600)));
            host.Runner.StatusChanged += _ => statusChanged(host);
            host.Runner.Start(config.Paused);
        }
        catch (Exception e)
        {
            host.StartError = e.Message;
            host.StopCore();
        }
        return host;
    }

    void StopCore()
    {
        _connection?.Dispose();
        _connection = null;
        Cloud?.Dispose();
        _state?.Dispose();
        _state = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Runner is not null) await Runner.DisposeAsync();
        Runner = null;
        StopCore();
    }
}

/// <summary>Outcome of checking a pair's settings: a problem to show, or null when everything works.</summary>
public sealed record TestResult(string? Problem, bool ContainerMissing);

/// <summary>Owns the configuration and all running folder pairs. The tray app is a thin shell over this.</summary>
public sealed class WayfarerService : IAsyncDisposable
{
    readonly ConfigStore _store;
    readonly ISecretProtector _protector;
    readonly string _iconResource;
    readonly List<PairHost> _hosts = new();
    readonly LinkedList<(string Pair, SyncActivity Activity)> _activity = new();
    readonly object _lock = new();

    public AppConfig Config { get; }
    /// <summary>Raised (on any thread) when a pair's status, the pair list or the activity log changes.</summary>
    public event Action? Changed;

    public WayfarerService(ConfigStore? store = null, ISecretProtector? protector = null, string? iconResource = null)
    {
        _store = store ?? new ConfigStore();
        _protector = protector ?? new DpapiProtector();
        _iconResource = iconResource ?? (Environment.ProcessPath + ",0");
        Config = _store.Load();
        LoadActivity();
    }

    // ---- Recent activity is remembered across restarts (file names and times only, no content) ----
    sealed record SavedActivity(string Pair, DateTimeOffset Time, ActivityKind Kind, string Path, string? Message);
    const int SavedActivityCount = 100;
    static readonly System.Text.Json.JsonSerializerOptions ActivityJson = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    string ActivityPath => Path.Combine(_store.Directory, "activity.json");
    readonly object _activityFileLock = new();
    Timer? _activitySave;

    void LoadActivity()
    {
        try
        {
            if (!File.Exists(ActivityPath)) return;
            var saved = System.Text.Json.JsonSerializer.Deserialize<List<SavedActivity>>(File.ReadAllText(ActivityPath), ActivityJson);
            if (saved is null) return;
            foreach (var a in saved.Take(SavedActivityCount))
                _activity.AddLast((a.Pair, new SyncActivity(a.Time, a.Kind, a.Path, a.Message)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
    }

    void SaveActivity()
    {
        List<SavedActivity> items;
        lock (_lock)
            items = _activity.Take(SavedActivityCount)
                .Select(a => new SavedActivity(a.Pair, a.Activity.Time, a.Activity.Kind, a.Activity.Path, a.Activity.Message)).ToList();
        try
        {
            lock (_activityFileLock)
            {
                Directory.CreateDirectory(_store.Directory);
                var temp = ActivityPath + ".tmp";
                File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(items, ActivityJson));
                File.Move(temp, ActivityPath, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public IReadOnlyList<PairHost> Hosts { get { lock (_lock) return _hosts.ToList(); } }

    public IReadOnlyList<(string Pair, SyncActivity Activity)> RecentActivity { get { lock (_lock) return _activity.ToList(); } }

    public void Start()
    {
        foreach (var pair in Config.Pairs) StartHost(pair);
        Raise();
    }

    void StartHost(SyncPairConfig pair)
    {
        var host = PairHost.Start(pair, _store, _protector, _iconResource, OnActivity, _ => Raise());
        lock (_lock) _hosts.Add(host);
    }

    void OnActivity(SyncPairConfig pair, SyncActivity activity)
    {
        lock (_lock)
        {
            _activity.AddFirst((pair.Name, activity));
            while (_activity.Count > 300) _activity.RemoveLast();
            // Written a moment later, so a burst of file changes costs one write.
            _activitySave ??= new Timer(_ => SaveActivity());
            _activitySave.Change(2000, Timeout.Infinite);
        }
        Raise();
    }

    void Raise()
    {
        try { Changed?.Invoke(); } catch { }
    }

    /// <summary>Checks settings and credentials without changing anything.</summary>
    public async Task<TestResult> TestAsync(SyncPairConfig pair, string accountKey, CancellationToken ct = default)
    {
        var problem = PairValidation.Validate(pair, Config.Pairs) ?? FolderChecks.Check(pair);
        if (problem is not null) return new TestResult(problem, false);
        try
        {
            Convert.FromBase64String(accountKey.Trim());
        }
        catch (FormatException)
        {
            return new TestResult("The account key does not look right. Paste key1 or key2 from the storage account's Access keys page.", false);
        }
        try
        {
            await Store(pair, accountKey).TestAsync(ct);
            return new TestResult(null, false);
        }
        catch (RemoteContainerMissingException e) { return new TestResult(e.Message, true); }
        catch (Exception e) { return new TestResult(e.Message, false); }
    }

    static AzureBlobRemoteStore Store(SyncPairConfig pair, string accountKey) =>
        new(pair.AccountName, accountKey.Trim(), pair.Container, pair.Prefix, pair.EndpointSuffix, maxRetries: 1);

    public Task CreateContainerAsync(SyncPairConfig pair, string accountKey, CancellationToken ct = default) =>
        Store(pair, accountKey).CreateContainerAsync(ct);

    public string GetAccountKey(SyncPairConfig pair) => _protector.Unprotect(pair.ProtectedKey);

    public async Task AddPairAsync(SyncPairConfig pair, string accountKey)
    {
        pair.ProtectedKey = _protector.Protect(accountKey.Trim());
        Config.Pairs.Add(pair);
        _store.Save(Config);
        await Task.Run(() => StartHost(pair));
        Raise();
    }

    /// <summary>Changes name, key, poll interval or pause state. Folder and container are fixed for a pair.</summary>
    public async Task UpdatePairAsync(string pairId, Action<SyncPairConfig> change, string? newAccountKey = null)
    {
        var pair = Config.Pairs.First(p => p.Id == pairId);
        await StopHostAsync(pairId);
        change(pair);
        if (!string.IsNullOrWhiteSpace(newAccountKey)) pair.ProtectedKey = _protector.Protect(newAccountKey.Trim());
        _store.Save(Config);
        await Task.Run(() => StartHost(pair));
        Raise();
    }

    public void SetPaused(string pairId, bool paused)
    {
        var pair = Config.Pairs.First(p => p.Id == pairId);
        pair.Paused = paused;
        _store.Save(Config);
        var runner = Hosts.FirstOrDefault(h => h.Config.Id == pairId)?.Runner;
        if (paused) runner?.Pause(); else runner?.Resume();
        Raise();
    }

    /// <summary>Stops syncing a folder. Files already on this PC stay; nothing is deleted from the container.</summary>
    public async Task RemovePairAsync(string pairId)
    {
        var pair = Config.Pairs.First(p => p.Id == pairId);
        await StopHostAsync(pairId);
        if (pair.Mode == SyncMode.OnDemand) await Task.Run(() => DetachSyncRoot(pair));
        Config.Pairs.Remove(pair);
        _store.Save(Config);
        foreach (var file in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_store.StatePath(pair.Id) + file); } catch (IOException) { }
        }
        Raise();
    }

    static void DetachSyncRoot(SyncPairConfig pair)
    {
        try { CloudFilesReplica.Detach(pair.LocalPath); } catch { }
        try { SyncRoots.Unregister(pair.Id); } catch { }
    }

    /// <summary>Used by the uninstaller: turns every Wayfarer folder back into an ordinary folder.</summary>
    public void DetachAll()
    {
        foreach (var pair in Config.Pairs.Where(p => p.Mode == SyncMode.OnDemand)) DetachSyncRoot(pair);
    }

    async Task StopHostAsync(string pairId)
    {
        PairHost? host;
        lock (_lock)
        {
            host = _hosts.FirstOrDefault(h => h.Config.Id == pairId);
            if (host is not null) _hosts.Remove(host);
        }
        if (host is not null) await host.DisposeAsync();
    }

    public void SaveSettings() => _store.Save(Config);

    public async ValueTask DisposeAsync()
    {
        foreach (var host in Hosts) await host.DisposeAsync();
        lock (_lock) _hosts.Clear();
        Timer? timer;
        lock (_lock) { timer = _activitySave; _activitySave = null; }
        if (timer is not null)
        {
            await timer.DisposeAsync();
            SaveActivity();
        }
    }
}
