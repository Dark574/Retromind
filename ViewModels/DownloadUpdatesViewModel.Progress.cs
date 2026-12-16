using System;
using System.Threading;
using Avalonia.Threading;
using Retromind.Resources;

namespace Retromind.ViewModels;

internal enum DownloadUpdatePhase { Starting, GogGames, EpicCatalog, EpicGames, ItchGames, ArchiveMetadata, ArchiveLocal, ArchiveComparison, Results }

internal readonly record struct DownloadUpdateProgress(DownloadUpdatePhase Phase, int Checked = 0, int? Total = null,
    string? Title = null, int? Requests = null);

public sealed partial class DownloadUpdatesViewModel
{
    public sealed record ProgressDisplay(string Phase, bool Indeterminate, int Percent, string Counts, string Current,
        string Activity, string Waiting);

    private CheckProgress? _checkProgress;
    private DispatcherTimer? _progressTimer;
    private ProgressDisplay? _searchProgress;

    public ProgressDisplay? SearchProgress
    {
        get => _searchProgress;
        private set => SetProperty(ref _searchProgress, value);
    }

    private CheckProgress StartSearchProgress(CancellationToken ct)
    {
        var progress = new CheckProgress(_clock, ct);
        _checkProgress = progress;
        _progressTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(125) };
        _progressTimer.Tick += OnProgressTick;
        _progressTimer.Start();
        RefreshSearchProgress();
        return progress;
    }

    private void StopSearchProgress()
    {
        if (_progressTimer is { } timer)
        {
            timer.Stop();
            timer.Tick -= OnProgressTick;
            _progressTimer = null;
        }
        _checkProgress = null;
        SearchProgress = null;
    }

    private void OnProgressTick(object? sender, EventArgs e) => RefreshSearchProgress();

    private void RefreshSearchProgress()
    {
        if (_checkProgress is not { } progress)
            return;

        var (value, elapsed, idle) = progress.Read();
        var determination = value.Total is > 0;
        var percent = determination ? (int)(100L * value.Checked / value.Total!.Value) : 0;
        var (name, fallback) = value.Phase switch
        {
            DownloadUpdatePhase.GogGames => ("GogGames", "Checking installed GOG games…"),
            DownloadUpdatePhase.EpicCatalog => ("EpicCatalog", "Loading the Epic update catalogue…"),
            DownloadUpdatePhase.EpicGames => ("EpicGames", "Checking installed Epic games…"),
            DownloadUpdatePhase.ItchGames => ("ItchGames", "Checking itch.io updates…"),
            DownloadUpdatePhase.ArchiveMetadata => ("ArchiveMetadata", "Loading GOG archive metadata…"),
            DownloadUpdatePhase.ArchiveLocal => ("ArchiveLocal", "Checking the local GOG archive…"),
            DownloadUpdatePhase.ArchiveComparison => ("ArchiveComparison", "Comparing GOG offline installers…"),
            DownloadUpdatePhase.Results => ("Results", "Preparing results…"),
            _ => ("Starting", "Checking for updates…")
        };
        var activity = Format("Elapsed", "Elapsed {0}", elapsed.TotalHours >= 1
            ? $"{(long)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
            : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}");
        if (value.Requests is { } requests)
            activity = Format("Requests", "{0:N0} GOG requests", requests) + " · " + activity;

        var counts = value.Phase == DownloadUpdatePhase.ArchiveLocal && value.Checked > 0
            ? Format("Directories", "Directories checked: {0:N0}", value.Checked)
            : determination ? Format(value.Phase == DownloadUpdatePhase.ArchiveComparison ? "Products" : "Games",
                value.Phase == DownloadUpdatePhase.ArchiveComparison ? "{0:N0} of {1:N0} products checked · {2:N0}%" :
                    "{0:N0} of {1:N0} games checked · {2:N0}%", value.Checked, value.Total, percent) : string.Empty;
        SearchProgress = new(
            name == "Starting" ? GogArchiveStrings.Get("Updates.Checking", fallback) : GogArchiveStrings.Get("Updates.Progress." + name, fallback),
            !determination, percent, counts,
            string.IsNullOrWhiteSpace(value.Title) ? string.Empty : Format("Current", "Current: {0}", value.Title),
            activity,
            idle.TotalSeconds < 30 ? string.Empty : Format("Idle", "No new progress for {0:N0} seconds", (long)idle.TotalSeconds));

        static string Format(string key, string fallback, params object?[] values) =>
            string.Format(GogArchiveStrings.Get("Updates.Progress." + key, fallback), values);
    }

    // Keep at most one pending snapshot per search, including when a provider reports from a worker thread.
    private sealed class CheckProgress(TimeProvider clock, CancellationToken ct) : IProgress<DownloadUpdateProgress>
    {
        private readonly object _gate = new();
        private readonly long _startedAt = clock.GetTimestamp();
        private long _lastProgressAt = clock.GetTimestamp();
        private DownloadUpdateProgress _value = new(DownloadUpdatePhase.Starting);

        public void Report(DownloadUpdateProgress value)
        {
            lock (_gate)
            {
                if (ct.IsCancellationRequested || value == _value || value.Phase < _value.Phase)
                    return;
                _value = value;
                _lastProgressAt = clock.GetTimestamp();
            }
        }

        internal (DownloadUpdateProgress Value, TimeSpan Elapsed, TimeSpan Idle) Read()
        {
            lock (_gate)
            {
                var now = clock.GetTimestamp();
                return (_value, clock.GetElapsedTime(_startedAt, now), clock.GetElapsedTime(_lastProgressAt, now));
            }
        }
    }
}
