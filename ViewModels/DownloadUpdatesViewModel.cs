using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.ViewModels;

internal sealed record InstalledUpdateOffer(MediaItem Item, string Title, DownloadStore Store, string StoreId, string Revision);
internal sealed record DownloadUpdateCheck(IReadOnlyList<InstalledUpdateOffer> Games, GogArchiveOfferSnapshot? Archive,
    bool GamesIncomplete = false, string? ArchiveStatus = null, IReadOnlyList<ItchUpdateCheckRow>? ItchChecks = null,
    GogArchiveLocalCheck? LocalArchive = null);

public sealed partial class DownloadUpdatesViewModel : ViewModelBase
{
    private readonly Func<IProgress<DownloadUpdateProgress>, CancellationToken, Task<DownloadUpdateCheck>> _check;
    private readonly Func<DownloadUpdateCheck, IReadOnlyList<Row>, CancellationToken, Task<int>> _queue;
    private readonly TimeProvider _clock;
    private DownloadUpdateCheck? _result;
    private IReadOnlyList<Row> _games = [], _archive = [];
    private string _status = string.Empty, _archiveStatus = string.Empty, _localArchiveStatus = string.Empty;
    private bool _changingSelection, _closed;

    internal DownloadUpdatesViewModel(Func<IProgress<DownloadUpdateProgress>, CancellationToken, Task<DownloadUpdateCheck>> check,
        Func<DownloadUpdateCheck, IReadOnlyList<Row>, CancellationToken, Task<int>> queue, TimeProvider? clock = null)
    {
        _check = check;
        _queue = queue;
        _clock = clock ?? TimeProvider.System;
        Check = new AsyncRelayCommand(CheckAsync, () => !_closed && !Busy);
        QueueSelected = new AsyncRelayCommand(ct => EnqueueAsync(GameRows.Concat(ArchiveRows).Where(row => row.Marked).ToArray(), ct),
            () => !_closed && !Busy && SelectedCount != 0);
        SelectAll = new RelayCommand(() => Mark(GameRows.Concat(ArchiveRows), true),
            () => !Busy && SelectedCount < GameRows.Count(row => row.CanQueue) + ArchiveRows.Count);
        Cancel = new RelayCommand(CancelWork, () => Busy);
        foreach (var command in Commands)
            command.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                    Refresh();
            };
    }

    private IAsyncRelayCommand[] Commands => [Check, QueueSelected];
    public IAsyncRelayCommand Check { get; }
    public IAsyncRelayCommand QueueSelected { get; }
    public IRelayCommand SelectAll { get; }
    public IRelayCommand Cancel { get; }
    public bool Busy => Commands.Any(command => command.IsRunning);
    public bool IsQueueing => QueueSelected.IsRunning;
    public IReadOnlyList<Row> GameRows { get => _games; private set => SetProperty(ref _games, value); }
    public IReadOnlyList<Row> ArchiveRows { get => _archive; private set => SetProperty(ref _archive, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ArchiveStatus { get => _archiveStatus; private set => SetProperty(ref _archiveStatus, value); }
    public string LocalArchiveStatus { get => _localArchiveStatus; private set => SetProperty(ref _localArchiveStatus, value); }
    public bool CanSelectGames => GameRows.Any(row => row.CanQueue);
    public bool HasArchiveUpdates => ArchiveRows.Count != 0;
    public bool? AllGamesMarked { get => Marked(GameRows); set => Mark(GameRows, value != false); }
    public bool? AllArchiveMarked { get => Marked(ArchiveRows); set => Mark(ArchiveRows, value != false); }
    public int SelectedCount => GameRows.Count(row => row.Marked) + ArchiveRows.Count(row => row.Marked);
    public string SelectionCount => string.Format(GogArchiveStrings.Get("Updates.SelectionCount", "{0} updates selected"), SelectedCount);

    private static bool? Marked(IReadOnlyList<Row> rows) =>
        !rows.Any(row => row.Marked) ? false : rows.All(row => !row.CanQueue || row.Marked) ? true : null;

    private void Mark(IEnumerable<Row> rows, bool value)
    {
        _changingSelection = true;
        try
        {
            foreach (var row in rows)
                row.Marked = value;
        }
        finally
        {
            _changingSelection = false;
        }
        Refresh();
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        if (_closed)
            return;
        Status = string.Empty;
        ArchiveStatus = string.Empty;
        LocalArchiveStatus = string.Empty;
        _result = null;
        GameRows = [];
        ArchiveRows = [];
        var progress = StartSearchProgress(ct);
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            ct.ThrowIfCancellationRequested();
            var result = await _check(progress, ct);
            ct.ThrowIfCancellationRequested();
            progress.Report(new(DownloadUpdatePhase.Results));
            RefreshSearchProgress();
            await Dispatcher.Yield(DispatcherPriority.Background);
            ct.ThrowIfCancellationRequested();
            _result = result;
            var itchChecks = _result.ItchChecks ?? [];
            GameRows = _result.Games.Select(offer => new Row(offer.Title, offer.Store == DownloadStore.Gog ? "GOG" : "Epic Games",
                Refresh, game: offer)).Concat(itchChecks.Where(check => check.Result.State != ItchUpdateState.Current)
                .OrderBy(check => check.Result.State != ItchUpdateState.Available)
                .ThenBy(check => check.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(check => new Row(check.Title, ItchDetails(check.Result), Refresh, itch: check))).ToArray();
            if (_result.Archive is { } snapshot)
            {
                var titles = snapshot.Comparison.AccountProducts.ToDictionary(product => product.Id, product => product.Title);
                ArchiveRows = snapshot.Comparison.Variants.Where(variant => variant.Status == GogArchiveUpdateStatus.UpdateAvailable &&
                    variant.Plan is { Kind: GogArchivePlanKind.ReplaceDifferentPackage, Offer.GroupId.Length: > 0 })
                    .Select(variant => variant.Plan!).Select(plan => new Row(titles.GetValueOrDefault(plan.ProductId) ?? plan.ProductId,
                        $"{plan.Offer.Platform} · {plan.Offer.Language} · {plan.Offer.VersionLabel}", Refresh, plan: plan))
                    .OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
            }

            Status = string.Format(GogArchiveStrings.Get("Updates.Found", "{0} game updates · {1} installer updates"),
                _result.Games.Count + itchChecks.Count(check => check.Result.State == ItchUpdateState.Available), ArchiveRows.Count);
            if (_result.GamesIncomplete)
                Status += " · " + GogArchiveStrings.Get("Updates.GamesIncomplete", "Some installed games could not be checked.");
            ArchiveStatus = _result.ArchiveStatus ?? string.Empty;
            if (_result.LocalArchive is { } local)
                LocalArchiveStatus = string.Format(GogArchiveStrings.Get("Updates.LocalResult", "Local archive: {0}"),
                    GogArchiveStrings.DescribeLocalCheck(local));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
        finally
        {
            if (ReferenceEquals(_checkProgress, progress))
                StopSearchProgress();
            OnPropertyChanged(nameof(CanSelectGames));
            OnPropertyChanged(nameof(HasArchiveUpdates));
            Refresh();
        }
    }

    internal void Close()
    {
        _closed = true;
        CancelWork();
        Refresh();
    }

    private void CancelWork()
    {
        StopSearchProgress();
        Check.Cancel();
        QueueSelected.Cancel();
    }

    private static string ItchDetails(ItchUpdateResult result)
    {
        var key = result.State == ItchUpdateState.Available && result.AvailableBuild != null ? "AvailableBuild" : result.State.ToString();
        var status = T("Itch.Update." + key, "The itch.io version could not be verified.");
        return result.AvailableBuild is { } build && result.InstalledBuild is { } installed
            ? $"itch.io · {string.Format(status, installed, build)}" : $"itch.io · {status}";
    }

    private async Task EnqueueAsync(IReadOnlyList<Row> chosen, CancellationToken ct)
    {
        if (_result is not { } current || chosen.Count == 0)
            return;
        try
        {
            var count = await _queue(current, chosen, ct);
            if (!ct.IsCancellationRequested)
                Status = string.Format(GogArchiveStrings.Get("Updates.Queued", "{0} downloads queued · {1} skipped"),
                    count, chosen.Count - count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void Refresh()
    {
        if (_changingSelection)
            return;
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(IsQueueing));
        OnPropertyChanged(nameof(AllGamesMarked));
        OnPropertyChanged(nameof(AllArchiveMarked));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(SelectionCount));
        foreach (var command in Commands)
            command.NotifyCanExecuteChanged();
        Cancel.NotifyCanExecuteChanged();
        SelectAll.NotifyCanExecuteChanged();
    }

    public sealed class Row : ViewModelBase
    {
        private readonly Action _changed;
        private bool _marked;

        internal Row(string title, string details, Action changed, InstalledUpdateOffer? game = null,
            GogArchiveUpdatePlan? plan = null, ItchUpdateCheckRow? itch = null)
        {
            Title = title;
            Details = details;
            _changed = changed;
            Game = game;
            Plan = plan;
            Itch = itch;
        }

        public string Title { get; }
        public string Details { get; }
        public bool CanQueue => Game != null || Plan != null || Itch?.CanQueue == true;
        internal InstalledUpdateOffer? Game { get; }
        internal GogArchiveUpdatePlan? Plan { get; }
        internal ItchUpdateCheckRow? Itch { get; }
        public bool Marked { get => _marked; set { if (SetProperty(ref _marked, CanQueue && value)) _changed(); } }
    }
}
