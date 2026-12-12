using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Wayfarer.Core;
using Wayfarer.Core.Config;
using Wayfarer.Core.Sync;
using Wayfarer.Windows;

namespace Wayfarer.App;

public static class Theme
{
    public static Brush Get(string key) => (Brush)Application.Current.Resources[key];

    public static (string Text, Brush Brush) Describe(PairHost host)
    {
        if (host.StartError is not null) return ("Cannot start", Get("Err"));
        var status = host.Status;
        return status.State switch
        {
            PairState.Starting => ("Starting", Get("Muted")),
            PairState.Syncing => ("Syncing", Get("AccentHover")),
            PairState.UpToDate => status.Issues.Count == 0 ? ("Up to date", Get("Ok")) : ("Up to date, with notes", Get("Warn")),
            PairState.Paused => ("Paused", Get("Muted")),
            PairState.Offline => ("Offline, will retry", Get("Warn")),
            PairState.NeedsAttention => ("Needs your decision", Get("Warn")),
            _ => ("Problem", Get("Err")),
        };
    }
}

public abstract class ViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class PairVm : ViewModel
{
    string _name = "", _route = "", _statusText = "", _detail = "", _problem = "", _attentionText = "", _pauseLabel = "Pause";
    Brush _statusBrush = Brushes.Gray;
    Visibility _problemVisibility = Visibility.Collapsed, _attentionVisibility = Visibility.Collapsed,
        _pinVisibility = Visibility.Collapsed, _retryVisibility = Visibility.Collapsed, _runningVisibility = Visibility.Visible;

    public string Id { get; init; } = "";
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Route { get => _route; set => Set(ref _route, value); }
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }
    public Brush StatusBrush { get => _statusBrush; set => Set(ref _statusBrush, value); }
    public string Detail { get => _detail; set => Set(ref _detail, value); }
    public string Problem { get => _problem; set => Set(ref _problem, value); }
    public Visibility ProblemVisibility { get => _problemVisibility; set => Set(ref _problemVisibility, value); }
    public string AttentionText { get => _attentionText; set => Set(ref _attentionText, value); }
    public Visibility AttentionVisibility { get => _attentionVisibility; set => Set(ref _attentionVisibility, value); }
    public string PauseLabel { get => _pauseLabel; set => Set(ref _pauseLabel, value); }
    public Visibility PinVisibility { get => _pinVisibility; set => Set(ref _pinVisibility, value); }
    public Visibility RetryVisibility { get => _retryVisibility; set => Set(ref _retryVisibility, value); }
    public Visibility RunningVisibility { get => _runningVisibility; set => Set(ref _runningVisibility, value); }

    public void Update(PairHost host)
    {
        var c = host.Config;
        var status = host.Status;
        var (text, brush) = Theme.Describe(host);
        Name = c.Name;
        var target = c.AccountName + " / " + c.Container + (string.IsNullOrEmpty(c.Prefix) ? "" : " / " + c.Prefix.Trim('/'));
        Route = $"{c.LocalPath}   ⇄   {target}";
        StatusText = text;
        StatusBrush = brush;

        var parts = new List<string>();
        if (status.LastSync is { } last) parts.Add("Last synced " + last.LocalDateTime.ToString("t"));
        if (status.TrackedFiles > 0) parts.Add($"{status.TrackedFiles:N0} files");
        parts.Add(c.Mode == SyncMode.OnDemand ? "Online-only files allowed" : "Everything kept on this PC");
        Detail = string.Join("  ·  ", parts);

        var running = host.Runner is not null;
        var attention = running && status.State == PairState.NeedsAttention;
        string problem = "";
        if (host.StartError is not null) problem = host.StartError;
        else if (status.State is PairState.Error or PairState.Offline) problem = status.Message;
        else if (status.Issues.Count > 0)
        {
            problem = string.Join(Environment.NewLine, status.Issues.Take(3).Select(i => (i.Path.Length > 0 ? i.Path + ": " : "") + i.Message));
            if (status.Issues.Count > 3) problem += Environment.NewLine + $"and {status.Issues.Count - 3} more";
        }
        Problem = problem;
        ProblemVisibility = problem.Length > 0 && !attention ? Visibility.Visible : Visibility.Collapsed;
        AttentionText = attention ? status.Message : "";
        AttentionVisibility = attention ? Visibility.Visible : Visibility.Collapsed;
        PauseLabel = c.Paused ? "Resume" : "Pause";
        RunningVisibility = running ? Visibility.Visible : Visibility.Collapsed;
        RetryVisibility = running ? Visibility.Collapsed : Visibility.Visible;
        PinVisibility = running && host.Cloud is not null ? Visibility.Visible : Visibility.Collapsed;
    }
}

public sealed class ActivityVm
{
    public string Time { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Text { get; init; } = "";
    public Brush Brush { get; init; } = Brushes.Gray;

    public static ActivityVm From(string pair, SyncActivity a)
    {
        var (kind, key) = a.Kind switch
        {
            ActivityKind.Uploaded => ("Uploaded", "AccentHover"),
            ActivityKind.Downloaded => ("Downloaded", "Ok"),
            ActivityKind.DeletedLocal => ("Removed here", "Muted"),
            ActivityKind.DeletedRemote => ("Removed in Azure", "Muted"),
            ActivityKind.Conflict => ("Conflict", "Warn"),
            ActivityKind.Warning => ("Note", "Warn"),
            ActivityKind.Error => ("Problem", "Err"),
            _ => ("Info", "Muted"),
        };
        var text = a.Path + (a.Message is null ? "" : "  -  " + a.Message) + "   (" + pair + ")";
        return new ActivityVm { Time = a.Time.LocalDateTime.ToString("HH:mm:ss"), Kind = kind, Text = text, Brush = Theme.Get(key) };
    }
}
