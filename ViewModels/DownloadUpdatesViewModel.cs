using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed record InstalledUpdateOffer(MediaItem Item, string Title, DownloadStore Store, string StoreId, string Revision);
internal sealed record DownloadUpdateCheck(IReadOnlyList<InstalledUpdateOffer> Games, GogArchiveOfferSnapshot? Archive,
    bool GamesIncomplete = false, string? ArchiveStatus = null);

public sealed class DownloadUpdatesViewModel : ViewModelBase
{
    private readonly Func<CancellationToken, Task<DownloadUpdateCheck>> _check;
    private readonly Func<DownloadUpdateCheck, IReadOnlyList<Row>, CancellationToken, Task<int>> _queue;
    private DownloadUpdateCheck? _result;
    private IReadOnlyList<Row> _games = [], _archive = [];
    private string _status = string.Empty, _archiveStatus = string.Empty;
    private Row? _selectedGame, _selectedArchive;

    internal DownloadUpdatesViewModel(Func<CancellationToken, Task<DownloadUpdateCheck>> check,
        Func<DownloadUpdateCheck, IReadOnlyList<Row>, CancellationToken, Task<int>> queue)
    {
        _check = check;
        _queue = queue;
        Check = new AsyncRelayCommand(CheckAsync, () => !Busy);
        QueueSelected = new AsyncRelayCommand(ct => EnqueueAsync(GameRows.Concat(ArchiveRows).Where(row => row.Marked).ToArray(), ct),
            () => !Busy && GameRows.Concat(ArchiveRows).Any(row => row.Marked));
        QueueGame = new AsyncRelayCommand(ct => EnqueueAsync([SelectedGame!], ct), () => !Busy && SelectedGame != null);
        QueueArchive = new AsyncRelayCommand(ct => EnqueueAsync([SelectedArchive!], ct), () => !Busy && SelectedArchive != null);
        QueueAllArchive = new AsyncRelayCommand(ct => EnqueueAsync(ArchiveRows, ct), () => !Busy && ArchiveRows.Count != 0);
        Cancel = new RelayCommand(() => { Check.Cancel(); QueueSelected.Cancel(); QueueGame.Cancel(); QueueArchive.Cancel(); QueueAllArchive.Cancel(); },
            () => Busy);
        foreach (var command in Commands)
            command.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
                    Refresh();
            };
    }

    private IAsyncRelayCommand[] Commands => [Check, QueueSelected, QueueGame, QueueArchive, QueueAllArchive];
    public IAsyncRelayCommand Check { get; }
    public IAsyncRelayCommand QueueSelected { get; }
    public IAsyncRelayCommand QueueGame { get; }
    public IAsyncRelayCommand QueueArchive { get; }
    public IAsyncRelayCommand QueueAllArchive { get; }
    public IRelayCommand Cancel { get; }
    public bool Busy => Commands.Any(command => command.IsRunning);
    public IReadOnlyList<Row> GameRows { get => _games; private set => SetProperty(ref _games, value); }
    public IReadOnlyList<Row> ArchiveRows { get => _archive; private set => SetProperty(ref _archive, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string ArchiveStatus { get => _archiveStatus; private set => SetProperty(ref _archiveStatus, value); }
    public Row? SelectedGame { get => _selectedGame; set { if (SetProperty(ref _selectedGame, value)) Refresh(); } }
    public Row? SelectedArchive { get => _selectedArchive; set { if (SetProperty(ref _selectedArchive, value)) Refresh(); } }

    private async Task CheckAsync(CancellationToken ct)
    {
        Status = GogArchiveStrings.Get("Updates.Checking", "Checking for updates…");
        ArchiveStatus = string.Empty;
        _result = null;
        GameRows = [];
        ArchiveRows = [];
        try
        {
            _result = await _check(ct);
            ct.ThrowIfCancellationRequested();
            GameRows = _result.Games.Select(offer => new Row(offer.Title, offer.Store == DownloadStore.Gog ? "GOG" : "Epic Games",
                Refresh, game: offer)).ToArray();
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
                GameRows.Count, ArchiveRows.Count);
            if (_result.GamesIncomplete)
                Status += " · " + GogArchiveStrings.Get("Updates.GamesIncomplete", "Some installed games could not be checked.");
            ArchiveStatus = _result.ArchiveStatus ?? string.Empty;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Status = GogArchiveStrings.Get("Cancelled", "Check cancelled.");
        }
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
        OnPropertyChanged(nameof(Busy));
        foreach (var command in Commands)
            command.NotifyCanExecuteChanged();
        Cancel.NotifyCanExecuteChanged();
    }

    public sealed class Row : ViewModelBase
    {
        private readonly Action _changed;
        private bool _marked;

        internal Row(string title, string details, Action changed, InstalledUpdateOffer? game = null, GogArchiveUpdatePlan? plan = null)
        {
            Title = title;
            Details = details;
            _changed = changed;
            Game = game;
            Plan = plan;
        }

        public string Title { get; }
        public string Details { get; }
        internal InstalledUpdateOffer? Game { get; }
        internal GogArchiveUpdatePlan? Plan { get; }
        public bool Marked { get => _marked; set { if (SetProperty(ref _marked, value)) _changed(); } }
    }
}
