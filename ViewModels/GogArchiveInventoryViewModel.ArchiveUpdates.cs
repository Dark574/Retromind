using System;
using System.Threading;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private Action<string?>? _startArchiveUpdate;
    private Action? _cancelArchiveUpdate;
    private bool _archiveUpdateRunning, _itchArchiveUpdateRunning;
    private string _archiveUpdateProgress = "";
    private bool _refreshingOffers;
    private bool _refreshOffersAgain;

    public bool ArchiveUpdateRunning => _archiveUpdateRunning;
    public string ArchiveUpdateProgress => _archiveUpdateProgress;
    public IRelayCommand CheckGogArchiveUpdates { get; private set; } = null!;
    public IRelayCommand<ArchiveTableRow> CheckGogProductUpdates { get; private set; } = null!;
    public IRelayCommand CancelGogArchiveUpdates { get; private set; } = null!;

    private void InitializeArchiveUpdates()
    {
        InitializeItchUpdates();
        CheckGogArchiveUpdates = new RelayCommand(() => _startArchiveUpdate?.Invoke(null), CanStartArchiveUpdates);
        CheckGogProductUpdates = new RelayCommand<ArchiveTableRow>(row =>
        {
            if (row != null) _startArchiveUpdate?.Invoke(row.Product.Id);
        }, row => row is { Product.Registered: true } && CanStartArchiveUpdates());
        CancelGogArchiveUpdates = new RelayCommand(() =>
        {
            if (_itchArchiveUpdateRunning) _cancelItchUpdate?.Invoke();
            else _cancelArchiveUpdate?.Invoke();
        }, () => ArchiveUpdateRunning);
    }

    private bool CanStartArchiveUpdates() => _startArchiveUpdate != null && !ArchiveUpdateRunning && CanCheckArchive();

    internal void ConfigureArchiveUpdates(Action<string?> start, Action cancel)
    {
        _startArchiveUpdate = start;
        _cancelArchiveUpdate = cancel;
        RefreshArchiveUpdateCommands();
    }

    private void RefreshArchiveUpdateCommands()
    {
        RefreshItchUpdateCommands();
        CheckGogArchiveUpdates?.NotifyCanExecuteChanged();
        CheckGogProductUpdates?.NotifyCanExecuteChanged();
        CancelGogArchiveUpdates?.NotifyCanExecuteChanged();
    }

    internal void SetArchiveUpdateProgress(bool running, string text, bool itch = false)
    {
        _itchArchiveUpdateRunning = itch && running;
        SetProperty(ref _archiveUpdateRunning, running, nameof(ArchiveUpdateRunning));
        SetProperty(ref _archiveUpdateProgress, text, nameof(ArchiveUpdateProgress));
        RefreshArchiveUpdateCommands();
    }

    private readonly HashSet<string> _offerRefreshProducts = new(StringComparer.Ordinal);
    private bool _refreshAllOffers;

    internal async Task RefreshArchiveOffersAsync(IReadOnlySet<string>? products = null)
    {
        if (_disposed) return;
        if (products == null) _refreshAllOffers = true;
        else _offerRefreshProducts.UnionWith(products);
        if (_refreshingOffers)
        {
            _refreshOffersAgain = true;
            return;
        }
        _refreshingOffers = true;
        try
        {
            do
            {
                _refreshOffersAgain = false;
                if (LoadAssignments.IsRunning && LoadAssignments.ExecutionTask is { } loading)
                    await loading;
                var all = _refreshAllOffers;
                var changed = new HashSet<string>(_offerRefreshProducts, StringComparer.Ordinal);
                _refreshAllOffers = false;
                _offerRefreshProducts.Clear();
                if (!_disposed && _overview is { } overview && ConfirmedSelectionFor(Root) is { } settings)
                {
                    if (all) await ReloadStoredChecksAsync(settings, overview, CancellationToken.None);
                    else await ReloadOfferChecksAsync(settings, overview, changed);
                }
            } while (_refreshOffersAgain && !_disposed);
        }
        finally { _refreshingOffers = false; }
    }
}
