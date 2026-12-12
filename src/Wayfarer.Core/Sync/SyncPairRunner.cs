using System.Collections.Concurrent;
using Wayfarer.Core.Local;

namespace Wayfarer.Core.Sync;

public enum PairState { Starting, Syncing, UpToDate, Paused, Offline, Error, NeedsAttention }

public sealed record PairStatus(PairState State, string Message, DateTimeOffset? LastSync, IReadOnlyList<SyncIssue> Issues, int TrackedFiles);

/// <summary>
/// Keeps one sync pair up to date: runs a pass at start, when local files change (debounced),
/// when the remote poll interval elapses, and on request.
/// </summary>
public sealed class SyncPairRunner : IAsyncDisposable
{
    readonly ILocalReplica _local;
    readonly SyncEngine _engine;
    readonly TimeSpan _pollInterval;
    readonly TimeSpan _debounce;
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _signal = new(0);
    readonly ConcurrentDictionary<string, byte> _touched = new(StringComparer.OrdinalIgnoreCase);
    FileSystemWatcher? _watcher;
    Task? _loop;
    volatile bool _paused, _manual, _localChange, _settleAll = true, _allowMassDelete, _reset;
    long _lastLocalEventTicks;

    public SyncPairRunner(ILocalReplica local, SyncEngine engine, TimeSpan? pollInterval = null, TimeSpan? debounce = null)
    {
        _local = local;
        _engine = engine;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(30);
        _debounce = debounce ?? TimeSpan.FromSeconds(1.5);
        Status = new PairStatus(PairState.Starting, "Starting", null, [], 0);
    }

    public PairStatus Status { get; private set; }
    public event Action<PairStatus>? StatusChanged;
    public bool IsPaused => _paused;

    public void Start(bool paused = false)
    {
        _paused = paused;
        _loop ??= Task.Run(() => LoopAsync(_cts.Token));
    }

    public void Pause() { _paused = true; Wake(); }
    public void Resume() { _paused = false; _manual = true; Wake(); }
    public void SyncNow() { _manual = true; Wake(); }
    /// <summary>Lets the next pass delete everything on one side (after a safety stop).</summary>
    public void ConfirmMassDelete() { _allowMassDelete = true; _manual = true; Wake(); }
    /// <summary>Forgets the sync history so the next pass merges both sides without deleting anything.</summary>
    public void ResetAndMerge() { _reset = true; _manual = true; Wake(); }

    void Wake() => _signal.Release();

    void StartWatcher()
    {
        if (_watcher is not null) return;
        var w = new FileSystemWatcher(_local.RootPath)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite |
                           NotifyFilters.Size | NotifyFilters.Attributes,
        };
        w.Changed += (_, e) => OnLocalEvent(e.FullPath);
        w.Created += (_, e) => OnLocalEvent(e.FullPath);
        w.Deleted += (_, e) => OnLocalEvent(e.FullPath);
        w.Renamed += (_, e) => { OnLocalEvent(e.OldFullPath); OnLocalEvent(e.FullPath); };
        w.Error += (_, _) => { _settleAll = true; _localChange = true; Wake(); };
        w.EnableRaisingEvents = true;
        _watcher = w;
    }

    void OnLocalEvent(string fullPath)
    {
        var rel = Path.GetRelativePath(_local.RootPath, fullPath).Replace('\\', '/');
        if (rel == "." || rel.StartsWith("..") || PathRules.IsIgnoredPath(rel)) return;
        if (_touched.Count < 5000) _touched[rel] = 0; else _settleAll = true;
        Interlocked.Exchange(ref _lastLocalEventTicks, Environment.TickCount64);
        _localChange = true;
        Wake();
    }

    void Set(PairState state, string message, IReadOnlyList<SyncIssue>? issues = null, bool synced = false)
    {
        Status = new PairStatus(state, message, synced ? DateTimeOffset.Now : Status.LastSync, issues ?? Status.Issues,
            _engine.TrackedFileCount);
        try { StatusChanged?.Invoke(Status); } catch { /* a UI handler must not stop syncing */ }
    }

    async Task LoopAsync(CancellationToken ct)
    {
        var refresh = true;
        var lastRefresh = DateTime.MinValue;
        var failures = 0;
        var followUps = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_paused)
                {
                    Set(PairState.Paused, "Paused");
                    await _signal.WaitAsync(ct);
                    continue;
                }
                StartWatcher();
                if (_reset) { _reset = false; _engine.ResetState(); _settleAll = true; }
                Set(PairState.Syncing, "Syncing");
                _manual = false;
                _localChange = false;
                var settleAll = _settleAll;
                _settleAll = false;
                var touched = _touched.Keys.ToList();
                foreach (var t in touched) _touched.TryRemove(t, out _);
                var allow = _allowMassDelete;
                _allowMassDelete = false;

                var report = await _engine.RunPassAsync(refresh, allow, ct);
                if (refresh) lastRefresh = DateTime.UtcNow;
                try { await _local.SettleAsync(settleAll ? null : touched, _engine.GetBase, ct); }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    report.Issues.Add(new SyncIssue("", "Could not update file status: " + e.Message));
                }
                failures = 0;
                var message = report.Issues.Count == 0 ? "Up to date" : $"Up to date, {report.Issues.Count} item(s) need attention";
                Set(PairState.UpToDate, message, report.Issues, synced: true);
                if (report.FollowUp && followUps++ < 3)
                {
                    refresh = _engine.RemoteStale;
                    continue;
                }
                followUps = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (SyncSafetyException e)
            {
                Set(PairState.NeedsAttention, e.Message);
                while (!_allowMassDelete && !_reset && !_paused && !ct.IsCancellationRequested)
                    await _signal.WaitAsync(ct);
                refresh = true;
                continue;
            }
            catch (Exception e)
            {
                failures++;
                var offline = e is RemoteUnavailableException;
                Set(offline ? PairState.Offline : PairState.Error, e.Message);
                refresh = true;
                var wait = TimeSpan.FromSeconds(Math.Min(120, 5 * Math.Pow(2, Math.Min(failures, 5))));
                try { await _signal.WaitAsync(wait, ct); } catch (OperationCanceledException) { break; }
                continue;
            }

            // Wait for the next reason to sync.
            try
            {
                while (!_manual && !_localChange && !_paused)
                {
                    var untilPoll = _pollInterval - (DateTime.UtcNow - lastRefresh);
                    if (untilPoll <= TimeSpan.Zero) break;
                    await _signal.WaitAsync(untilPoll, ct);
                }
                if (_localChange && !_manual)
                {
                    // Let a burst of file events settle before scanning.
                    var started = Environment.TickCount64;
                    while (Environment.TickCount64 - Interlocked.Read(ref _lastLocalEventTicks) < _debounce.TotalMilliseconds &&
                           Environment.TickCount64 - started < 10_000)
                        await Task.Delay(100, ct);
                }
            }
            catch (OperationCanceledException) { break; }
            refresh = _manual || _engine.RemoteStale || DateTime.UtcNow - lastRefresh >= _pollInterval;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _watcher?.Dispose();
        if (_loop is not null)
        {
            try { await _loop; } catch { /* shutting down */ }
        }
        _cts.Dispose();
    }
}
