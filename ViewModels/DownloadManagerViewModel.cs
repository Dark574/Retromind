using Retromind.Services.LocalArchive;
using Retromind.Resources;
using System;
using Retromind.Services.Stores.Itch;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class DownloadManagerViewModel : ViewModelBase, IDisposable
{
    private readonly DownloadManagerService _manager;
    private readonly Func<string, string?> _title;
    private readonly Func<DownloadStore?> _selectedStore;
    private readonly Func<bool>? _selectedItchInstallation;
    private readonly MediaItem? _game;
    private readonly Action<MediaItem, bool> _setExcluded;
    private readonly Func<MediaItem, bool> _isExcluded;
    private int _refreshPosted;
    private bool _disposed;
    private Entry? _selected;

    internal DownloadManagerViewModel(DownloadManagerService manager, Func<string, string?> title, MediaItem? game,
        Func<DownloadStore?> selectedStore, Func<MediaItem, bool> isExcluded, Action<MediaItem, bool> setExcluded,
        Func<string, Task<bool>> confirm, Action? showGameArchive = null, Action? showUpdates = null,
        Func<DownloadJob, IReadOnlyCollection<string>>? reapplyProducts = null, Func<bool>? selectedItchInstallation = null,
        Func<DownloadJob, Task>? retryGogArchive = null, Func<string, Task<bool>>? confirmGogRecovery = null)
    {
        _manager = manager;
        _title = title;
        _game = game;
        _selectedStore = selectedStore;
        _selectedItchInstallation = selectedItchInstallation;
        _isExcluded = isExcluded;
        _setExcluded = setExcluded;

        AddUpdate = new AsyncRelayCommand(() => Enqueue(DownloadKind.Update), () => _selectedStore() != null && !QueueUnavailable);
        AddWindowsInstaller = new AsyncRelayCommand(() => Enqueue(DownloadKind.OfflineInstaller, "windows"),
            () => _selectedStore() == DownloadStore.Gog && !QueueUnavailable);
        AddLinuxInstaller = new AsyncRelayCommand(() => Enqueue(DownloadKind.OfflineInstaller, "linux"),
            () => _selectedStore() == DownloadStore.Gog && !QueueUnavailable);
        ToggleQueuePause = new RelayCommand(_manager.ToggleQueuePause, () => !QueueUnavailable);
        ShowGameArchive = new RelayCommand(() => showGameArchive?.Invoke(), () => showGameArchive != null);
        ShowUpdates = new RelayCommand(() => showUpdates?.Invoke(), () => showUpdates != null);
        Start = Create(DownloadAction.Start, DownloadState.Queued, DownloadState.WaitingForWindow, DownloadState.WaitingForSpace,
            DownloadState.WaitingForGame, DownloadState.Paused);
        Pause = Create(DownloadAction.Pause, DownloadState.Queued, DownloadState.WaitingForWindow,
            DownloadState.WaitingForSpace, DownloadState.WaitingForGame, DownloadState.Downloading);
        Resume = Create(DownloadAction.Resume, DownloadState.Paused);
        Cancel = Create(DownloadAction.Cancel, DownloadState.Queued, DownloadState.WaitingForWindow,
            DownloadState.WaitingForSpace, DownloadState.WaitingForGame, DownloadState.Downloading,
            DownloadState.Paused, DownloadState.InstallationPending, DownloadState.Failed);
        Retry = new AsyncRelayCommand(() => RetryAsync(confirm), CanRetry);
        RetryGogArchive = new AsyncRelayCommand(() => Selected is { Job: var job } && retryGogArchive != null
            ? retryGogArchive(job) : Task.CompletedTask, () => !QueueUnavailable && ShowGogArchiveRetry);
        Install = new AsyncRelayCommand(async () =>
        {
            if (Selected is { Job: var job })
            {
                var products = reapplyProducts?.Invoke(job);
                await Task.Run(() => _manager.RequestInstallation(job.Id, products));
            }
        }, () => !QueueUnavailable && !_manager.IsPausedForGameplay &&
            Selected is { } selected && MayChange(selected.Job, DownloadAction.Install) &&
            DownloadManagerService.CanRequestInstallation(selected.Job, _manager.IsQueuePaused));
        Repair = Create(DownloadAction.Repair, DownloadState.RepairRequired);
        Earlier = Create(DownloadAction.Earlier, DownloadState.Queued, DownloadState.Paused, DownloadState.WaitingForWindow,
            DownloadState.WaitingForGame, DownloadState.WaitingForSpace);
        Later = Create(DownloadAction.Later, DownloadState.Queued, DownloadState.Paused, DownloadState.WaitingForWindow,
            DownloadState.WaitingForGame, DownloadState.WaitingForSpace);
        Remove = new AsyncRelayCommand(() => RemoveAsync(confirm),
            () => !QueueUnavailable && Selected is { } selected && MayChange(selected.Job, DownloadAction.Remove) &&
                  !selected.Job.HasUnconfirmedItchInstallation && !selected.Job.HasUnconfirmedGogInstallation &&
                  (selected.Job.State != DownloadState.Completed || !selected.Job.KeepsPreparedGogSources) &&
                  (selected.Job.State != DownloadState.Cancelled || !selected.Job.KeepsPreparedGogSources) &&
                  (selected.Job.State != DownloadState.RepairRequired ||
                      selected.Job.GogPlan is not ({ IsCheckpointed: true, HasStarted: true } or { IsStandaloneDlc: true })) &&
                  selected.Job.State is DownloadState.Completed or DownloadState.Cancelled or DownloadState.RepairRequired);
        ContinueLocal = new AsyncRelayCommand(async () =>
        {
            if (Selected is not { } entry) return;
            if (entry.Job.LocalArchive is { Additional: true, Phase: LocalArchiveInstallPhase.Failed } &&
                !await (confirmGogRecovery ?? confirm)(LocalArchiveStrings.Get("QueueAdditionalRetryConfirm")))
                return;
            if (!_manager.ContinueLocalArchive(entry.Job.Id, end: false))
                LocalDecisionError = LocalArchiveStrings.Get("QueueAdditionalBusy");
        }, () => ShowLocalContinue && !_manager.IsPausedForGameplay);
        EndLocal = new AsyncRelayCommand(async () =>
        {
            if (Selected is { } entry && await (confirmGogRecovery ?? confirm)(LocalArchiveStrings.Get("QueueEndConfirm")))
                if (!_manager.ContinueLocalArchive(entry.Job.Id, end: true))
                    LocalDecisionError = LocalArchiveStrings.Get("QueueAdditionalBusy");
        }, () => ShowLocalEnd);
        InitializeGogRecoveryCommands(confirmGogRecovery ?? confirm);
        _manager.Changed += OnQueueChanged;
        Refresh();
    }

    public ObservableCollection<Entry> Entries { get; } = [];
    public bool IsEmpty => Entries.Count == 0 && !QueueUnavailable;
    public bool QueueUnavailable => _manager.PersistenceFailed;
    public string QueuePauseLabel => _manager.IsQueuePaused
        ? Retromind.Resources.DownloadStrings.ResumeQueue
        : Retromind.Resources.DownloadStrings.PauseQueue;
    public bool IsPausedForGameplay => _manager.IsPausedForGameplay;
    public string GameplayPauseStatus => _manager.IsInstalling
        ? Retromind.Resources.DownloadStrings.GameplayFinishingInstallation
        : Retromind.Resources.DownloadStrings.PausedForGameplay;
    public string? InterruptionCompletionHint => (Selected is { } selected
        ? _manager.GetFinishingInterruption(selected.Job.Id) : null) switch
    {
        null => null,
        DownloadState.Paused => T("Downloads.PauseCompletion", "Wait for the current transfer to finish pausing."),
        _ => T("Downloads.InterruptionCompletion", "Wait for the current operation to stop.")
    };
    public string? InstallOrRepairHint => InterruptionCompletionHint ??
        (IsPausedForGameplay ? GameplayPauseStatus :
            _manager.IsQueuePaused ? Retromind.Resources.DownloadStrings.QueuePauseHint : null);

    public bool HasSelectedGame => _game != null && (_selectedStore() != null || IsItchSelection);
    private bool IsItchSelection => _selectedItchInstallation?.Invoke() == true;
    public bool ShowQueueActions => !IsItchSelection;
    public string ExclusionLabel => IsItchSelection
        ? T("Itch.Update.Exclude", "Disable update checks for this game") : Retromind.Resources.DownloadStrings.Exclude;
    public string? SelectedGameTitle => _game == null ? null : string.Format(CultureInfo.CurrentCulture,
        T("Downloads.LibrarySelection", "Library selection when opened · {0}"), _game.Title);
    public bool Excluded
    {
        get => HasSelectedGame && _game != null && _isExcluded(_game);
        set
        {
            if (HasSelectedGame && _game != null)
                _setExcluded(_game, value);
        }
    }

    public Entry? Selected
    {
        get => _selected;
        set
        {
            if (SetProperty(ref _selected, value))
            {
                LocalDecisionError = null;
                RefreshCommands();
                if (value is { Job.CanRetryGogArchive: true })
                    _ = ReadArchivePresenceAsync(value);
            }
        }
    }

    public IRelayCommand AddUpdate { get; }
    public IRelayCommand AddWindowsInstaller { get; }
    public IRelayCommand AddLinuxInstaller { get; }
    public IRelayCommand ToggleQueuePause { get; }
    public IRelayCommand ShowGameArchive { get; }
    public IRelayCommand ShowUpdates { get; }
    public bool ShowStoreInstallCommands => Selected?.Job.LocalArchive == null;
    public bool ShowLocalContinue => !QueueUnavailable && Selected is { } entry && DownloadManagerService.CanContinueLocalArchive(entry.Job);
    public bool ShowLocalEnd => !QueueUnavailable && Selected is { } entry && DownloadManagerService.CanEndLocalArchive(entry.Job);
    public string LocalContinueLabel => LocalArchiveStrings.Get(Selected?.Job.LocalArchive?.ActionPhase switch
    {
        LocalArchiveInstallPhase.SavePending => "QueueSave",
        LocalArchiveInstallPhase.Failed => "QueueAdditionalRetry",
        _ => "QueueContinue"
    });
    private string? _localDecisionError;
    public string? LocalDecisionError { get => _localDecisionError; private set => SetProperty(ref _localDecisionError, value); }
    public IAsyncRelayCommand ContinueLocal { get; }
    public IAsyncRelayCommand EndLocal { get; }
    public IRelayCommand Start { get; }
    public IRelayCommand Pause { get; }
    public IRelayCommand Resume { get; }
    public IRelayCommand Cancel { get; }
    public IAsyncRelayCommand Retry { get; }
    public IAsyncRelayCommand RetryGogArchive { get; }
    public bool ShowGogArchiveRetry => Selected?.Job.CanRetryGogArchive == true;
    public IRelayCommand Earlier { get; }
    public IRelayCommand Later { get; }
    public IAsyncRelayCommand Install { get; }
    public IRelayCommand Repair { get; }
    public IAsyncRelayCommand Remove { get; }

    private bool CanRetry() => !QueueUnavailable && Selected is { } selected &&
        selected.Job.GogPlan?.Local == null && selected.Job.GogPlan is not { Version: 2, HasStarted: true } && MayChange(selected.Job, DownloadAction.Retry) &&
        (selected.Job.State is DownloadState.Failed or DownloadState.WaitingForSpace or DownloadState.WaitingForGame ||
            selected.Job is { State: DownloadState.InstallationPending, Reason: DownloadReason.GogPreparedScopeChanged } ||
            selected.Job is { Store: DownloadStore.Itch, State: DownloadState.Cancelled } ||
            DownloadManagerService.CanRetryCancelledInstaller(selected.Job)) &&
        (selected.Job.ArchiveDownload == null ||
            !DownloadManagerService.NeedsArchiveRetryApproval(selected.Job, _manager.CurrentGogArchiveTarget));

    private async Task RetryAsync(Func<string, Task<bool>> confirm)
    {
        if (_disposed || Selected is not { } selected || !CanRetry())
            return;

        var job = selected.Job;
        if (job.Reason is DownloadReason.GogPreparedSourceUnavailable or DownloadReason.GogPreparedScopeChanged or
            DownloadReason.GogPreparationRequired &&
            !await confirm(T("Downloads.Gog.ConfirmPrepareAgain",
                "Prepare this GOG installer again? Retromind will contact GOG and may download installer files.")))
            return;
        if (_disposed || Selected?.Job != job)
            return;
        var target = _manager.CurrentGogArchiveTarget;
        if (!DownloadManagerService.NeedsArchiveRetryApproval(job, target))
        {
            _manager.Change(job.Id, DownloadAction.Retry);
            return;
        }
        if (job.ArchiveDownload != null)
            return;

        var directory = string.IsNullOrWhiteSpace(target.Directory) ? GogInstallerArchive.DefaultRoot : target.Directory;
        var format = T("Downloads.ConfirmArchiveRetry",
            "Retry ‘{0}’ using the currently configured GOG archive?\n\n{1}\n\nExisting download data will be checked before reuse.");
        if (await confirm(string.Format(CultureInfo.CurrentCulture, format, selected.Title, directory)) && !_disposed)
            _manager.Change(job.Id, DownloadAction.Retry, (job, target));
    }

    private async Task RemoveAsync(Func<string, Task<bool>> confirmDiscardRepair)
    {
        if (Selected is not { } selected)
            return;

        var id = selected.Job.Id;
        if (selected.Job.State == DownloadState.RepairRequired)
        {
            var format = T("Downloads.DiscardRepairConfirmationFormat",
                "Dismiss the repair notice for ‘{0}’? The installation may still be incomplete. Game files and downloads will be kept.");
            var message = string.Format(CultureInfo.CurrentCulture, format, selected.Title);
            if (await confirmDiscardRepair(message))
                _manager.Change(id, DownloadAction.DiscardRepair);
            return;
        }

        _manager.Change(id, DownloadAction.Remove);
    }

    private IRelayCommand Create(DownloadAction action, params DownloadState[] allowed) =>
        new RelayCommand(() => { if (Selected is { } selected) _manager.Change(selected.Job.Id, action); },
            () => !QueueUnavailable &&
                  (action is not (DownloadAction.Start or DownloadAction.Repair) ||
                   !_manager.IsQueuePaused && !IsPausedForGameplay) &&
                  Selected is { } selected && (action != DownloadAction.Resume || selected.Job.Reason != DownloadReason.Excluded) &&
                  (action != DownloadAction.Cancel || selected.Job.GogPlan?.Decision == GogInstallDecision.Redownload ||
                   selected.Job.GogPlan is not { IsCheckpointed: true, HasStarted: true }) &&
                  MayChange(selected.Job, action) &&
                  allowed.Contains(selected.Job.State));

    private bool MayChange(DownloadJob job, DownloadAction action) =>
        (job.LocalArchive == null || action switch
        {
            DownloadAction.Repair or DownloadAction.Retry or DownloadAction.Install => false,
            DownloadAction.Remove => job.State is DownloadState.Completed or DownloadState.Cancelled,
            DownloadAction.Cancel => job.LocalArchive.ActionPhase == LocalArchiveInstallPhase.Ready,
            _ => true
        }) &&
        (action != DownloadAction.Repair || job.GogPlan is not { Version: 2, HasStarted: true } && job.GogPlan?.Local == null) &&
        (!job.ItchCommitStarted || action is not (DownloadAction.Cancel or DownloadAction.DiscardRepair or DownloadAction.Remove)) &&
        (_manager.GetFinishingInterruption(job.Id) is not { } interruption ||
         interruption == DownloadState.Paused && action == DownloadAction.Cancel);

    private async Task Enqueue(DownloadKind kind, string? platform = null)
    {
        if (_game == null || _selectedStore() is not { } store)
            return;

        var gameId = store == DownloadStore.Gog
            ? GogMediaItemStateHelper.TryGetGameId(_game)
            : EpicMediaItemStateHelper.TryGetGameId(_game);
        if (gameId != null)
            await _manager.EnqueueAsync(_game.Id, store, kind, platform: platform, storeGameId: gameId);
    }

    private void OnQueueChanged()
    {
        if (Interlocked.Exchange(ref _refreshPosted, 1) != 0)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _refreshPosted, 0);
            if (!_disposed)
                Refresh();
        });
    }

    private void Refresh()
    {
        var selectedId = Selected?.Job.Id;
        var snapshot = _manager.Snapshot();
        var existing = Entries.ToDictionary(entry => entry.Job.Id);
        var ids = snapshot.Select(row => row.Job.Id).ToHashSet();
        for (var index = Entries.Count - 1; index >= 0; index--)
        {
            if (!ids.Contains(Entries[index].Job.Id))
                Entries.RemoveAt(index);
        }

        for (var index = 0; index < snapshot.Length; index++)
        {
            var (job, progress) = snapshot[index];
            if (existing.TryGetValue(job.Id, out var entry))
            {
                entry.Refresh(job, progress);
                if (!ReferenceEquals(Entries[index], entry))
                    Entries.Move(Entries.IndexOf(entry), index);
            }
            else
            {
                Entries.Insert(index, new Entry(job,
                    job.LocalArchive?.Title ?? _title(job.ItemId) ?? T("Downloads.UnavailableGame", "Unavailable game"), progress));
            }
        }

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(QueueUnavailable));
        OnPropertyChanged(nameof(QueuePauseLabel));
        OnPropertyChanged(nameof(IsPausedForGameplay));
        OnPropertyChanged(nameof(GameplayPauseStatus));
        var next = Entries.FirstOrDefault(entry => entry.Job.Id == selectedId) ?? Entries.FirstOrDefault();
        if (ReferenceEquals(Selected, next))
            RefreshCommands();
        else
            Selected = next;
    }

    private void RefreshCommands()
    {
        OnPropertyChanged(nameof(InterruptionCompletionHint));
        OnPropertyChanged(nameof(InstallOrRepairHint));
        OnPropertyChanged(nameof(ShowGogArchiveRetry));
        RefreshGogRecovery();
        OnPropertyChanged(nameof(ShowStoreInstallCommands));
        OnPropertyChanged(nameof(ShowLocalContinue));
        OnPropertyChanged(nameof(ShowLocalEnd));
        OnPropertyChanged(nameof(LocalContinueLabel));
        ContinueLocal.NotifyCanExecuteChanged();
        EndLocal.NotifyCanExecuteChanged();
        foreach (var command in new[] { Start, Pause, Resume, Cancel, Retry, RetryGogArchive, Earlier, Later, Install, Repair, Remove,
                     AddUpdate, AddWindowsInstaller, AddLinuxInstaller, ToggleQueuePause })
            command.NotifyCanExecuteChanged();
    }

    private async Task ReadArchivePresenceAsync(Entry entry)
    {
        var job = entry.Job;
        var present = await _manager.HasCompletedGogArchiveAsync(job);
        if (!_disposed && entry.Job == job)
            entry.SetArchivePresence(present);
    }

    public void Dispose()
    {
        _disposed = true;
        _manager.Changed -= OnQueueChanged;
    }

    public sealed class Entry : ViewModelBase
    {
        private bool? _archivePresent;

        internal void SetArchivePresence(bool? present)
        {
            if (_archivePresent == present)
                return;
            _archivePresent = present;
            OnPropertyChanged(nameof(Reason));
        }
        private DownloadProgress _progress;
        private string? _componentIssues;
        internal Entry(DownloadJob job, string title, DownloadProgress progress)
        {
            Job = job;
            Title = job.ArchiveDownload is { } archive ? $"{archive.Product.Title} · {archive.Language}" :
                job.GogPlan is { Local: not null, Base.Title: { } localTitle } ? localTitle :
                job.Itch?.Archive?.Only == true ? job.Itch.Archive.Title : title;
            _progress = progress;
            _componentIssues = job.GogPlan is { IsCheckpointed: true } plan ? DescribeComponentIssues(job, plan) : null;
        }

        internal void Refresh(DownloadJob job, DownloadProgress progress)
        {
            if (Job == job && _progress == progress)
                return;

            var jobChanged = Job != job;
            Job = job;
            _progress = progress;
            if (jobChanged)
            {
                _componentIssues = job.GogPlan is { IsCheckpointed: true } plan ? DescribeComponentIssues(job, plan) : null;
                OnPropertyChanged(nameof(Kind));
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(Reason));
                OnPropertyChanged(nameof(Components));
                OnPropertyChanged(nameof(ComponentIssues));
                OnPropertyChanged(nameof(HasComponentIssueDetails));
            }
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(Indeterminate));
            OnPropertyChanged(nameof(Percent));
            OnPropertyChanged(nameof(Data));
            OnPropertyChanged(nameof(Speed));
            OnPropertyChanged(nameof(CurrentComponent));
        }

        internal DownloadJob Job { get; private set; }
        public string Title { get; }
        public string Store => Job.Store switch { DownloadStore.Gog => "GOG", DownloadStore.Itch => "itch.io", DownloadStore.Local => GameArchiveStrings.Get("Local", "Local"), _ => "Epic Games" };
        public string Kind => Job.LocalArchive is { Additional: true } additional ?
            LocalArchiveStrings.Get("QueueAdditionalKind") + " · " + additional.ComponentName
            : Job.LocalArchive != null ? LocalArchiveStrings.Get("QueueKind") : Job.GogPlan?.IsStandaloneDlc == true ? T("Downloads.Gog.ArchiveDlcInstall", "Local add-on installation")
            : Job.GogPlan?.Local != null ? T("Downloads.Gog.ArchiveInstall", "Local archive installation")
            : Job.Itch?.Archive is { } archive
            ? (archive.Import ? T("Itch.Archive.ImportOrder", "Import archive package")
                : archive.Only ? T("Itch.Archive.Order", "Archive package") : T("Itch.Archive.InstallOrder", "Install and archive")) +
                " · " + ItchPlatform.Label(Job.Platform!) +
                (archive.Update != null ? " · " + GameArchiveStrings.FormatItchOfferVersion(archive.Offer.Version, Job.Itch.BuildId) : "")
            : Job.Itch?.ArchivedSource != null ? T("Itch.Archive.InstallSource", "Install from archive") + " · " + ItchPlatform.Label(Job.Platform!)
            : Job.Itch?.LocalSource != null ? T("Itch.Install.ManualSource", "Manually supplied package") + " · " + ItchPlatform.Label(Job.Platform!)
            : Job.Itch?.ExternalDownload == true ? T("Itch.Install.External", "External download")
            : Job.Kind == DownloadKind.OfflineInstaller
            ? T("Downloads.OfflineInstaller", "Offline installer") + (Job.Platform == "windows" ? " · Windows" : " · Linux")
            : Job.RepairRequested ? Retromind.Resources.DownloadStrings.Repair
                : Job.InstallRequested || Job.Kind == DownloadKind.Installation ? Retromind.Resources.DownloadStrings.Install
                : T("Downloads.Update", "Update");
        public string Status => Job switch
        {
            { State: DownloadState.Downloading, LocalArchive: not null } => LocalArchiveStrings.Get("QueueChecking"),
            { State: DownloadState.Downloading, GogPlan.Local: not null } =>
                T("Downloads.Gog.ArchiveChecking", "Checking local installers"),
            { State: DownloadState.Completed, Reason: DownloadReason.GogInstallationLimited } =>
                T("Downloads.Gog.Limited", "Completed with exceptions"),
            { Reason: DownloadReason.GogInstallationUncertain } =>
                T("Downloads.Gog.Uncertain", "Installation needs review"),
            { State: DownloadState.RepairRequired, Reason: DownloadReason.SavePending } or
                { GogPlan.IsCheckpointed: true, Reason: DownloadReason.SavePending } =>
                T("Downloads.Gog.SaveRequired", "Installation needs saving"),
            { State: DownloadState.Completed, GogPlan: { IsCheckpointed: true, HasPendingSave: true } } =>
                T("Downloads.Gog.SaveRequired", "Installation needs saving"),
            { State: DownloadState.Completed, GogPlan: { IsCheckpointed: true, IsApplied: false, IsSettled: true } } =>
                T("Downloads.Gog.Limited", "Completed with exceptions"),
            { State: DownloadState.Completed, GogPlan: { IsCheckpointed: true, IsApplied: false } } =>
                T("Downloads.Gog.FamilyPartial", "Installation partially completed"),
            { State: DownloadState.RepairRequired, GogPlan: { IsStandaloneDlc: true, Next.State: GogInstallComponentState.Failed } } =>
                T("Downloads.Gog.Status.Failed", "Installation failed"),
            { State: DownloadState.RepairRequired, GogPlan: { HasSavedWork: true } } =>
                T("Downloads.Gog.FamilyPartial", "Installation partially completed"),
            { Store: DownloadStore.Gog, Kind: DownloadKind.OfflineInstaller,
                State: DownloadState.Completed, Reason: DownloadReason.None, GogArchivePendingAfterInstall: false } =>
                T("Downloads.Gog.Archived", "Archived"),
            { State: DownloadState.InstallationPending, GogPlan: { Version: 2, IsReady: true } } when
                Job.Reason != DownloadReason.GogPreparedScopeChanged =>
                T("Downloads.Gog.FamilyReadyOffline", "Game and add-ons ready offline"),
            { State: DownloadState.InstallationPending, GogPlan.AppliesToBaseOnly: true } when
                Job.Reason != DownloadReason.GogPreparedScopeChanged =>
                T("Downloads.Gog.ReadyOffline", "Base game ready offline"),
            { Store: DownloadStore.Gog, State: DownloadState.InstallationPending, GogPlan: null } =>
                T("Downloads.Gog.CheckPreparation", "Check installation sources"),
            { Reason: DownloadReason.GogPreparedScopeChanged } =>
                T("Downloads.Gog.CheckPreparation", "Check installation sources"),
            { Reason: DownloadReason.GogInstallationPartial } =>
                T("Downloads.Gog.FamilyPartial", "Installation partially completed"),
            _ => T("Downloads.State." + Job.State, Job.State.ToString())
        };
        public string? Reason
        {
            get
            {
                if (Job.LocalArchive is { Additional: true } additional)
                {
                    if (additional.Phase == LocalArchiveInstallPhase.Failed)
                        return string.Format(LocalArchiveStrings.Get("QueueAdditionalFailed"), additional.ExitCode?.ToString() ?? "–");
                    if (additional.Phase == LocalArchiveInstallPhase.Applied)
                        return LocalArchiveStrings.Get(Job.Reason == DownloadReason.LocalAdditionalStartMissing
                            ? "QueueAdditionalStartMissing" : "QueueAdditionalFinished");
                }
                if (Job.LocalArchive != null && Job.Reason switch
                {
                    DownloadReason.LocalSourceUnavailable or DownloadReason.LocalSourceChanged => "QueueSource",
                    DownloadReason.LocalInstallationUncertain => "QueueUncertain",
                    DownloadReason.LocalTargetChanged => "QueueTarget",
                    DownloadReason.LocalChooseStartFile => "QueueChooseStart",
                    DownloadReason.SavePending => "QueueSavePending",
                    _ => null
                } is { } localReason)
                    return LocalArchiveStrings.Get(localReason);
                var protectedStaging = Job.GogStagingCleanupProtected && GogInstallerArchive.GetKnownStagingDirectory(Job) is { } stage
                    ? DesktopGogWorkflow.FormatProtectedStaging(stage, Job.GogStagingProtection)
                    : null;
                var previousAttempt = Job.GogRecoveryAttempt > 0 &&
                    GogInstallerArchive.GetKnownStagingDirectory(Job with { GogRecoveryAttempt = Job.GogRecoveryAttempt - 1 }) is { } previous
                    ? string.Format(CultureInfo.CurrentCulture, T("Gog.Staging.Restarted",
                        "A fresh download was started because the interrupted transfer could not be verified. The earlier files are kept here.\n{0}"), previous)
                    : null;
                if (Job.Reason == DownloadReason.None)
                    return JoinNotices(Job.GogArchiveRetry switch
                    {
                        GogArchiveRetryStatus.Confirmed => JoinNotices(T("Downloads.Gog.ArchiveConfirmedAfterRetry", "Archive package confirmed."), protectedStaging),
                        GogArchiveRetryStatus.StagingProtected when protectedStaging != null => JoinNotices(
                            T("Downloads.Gog.ArchiveConfirmedAfterRetry", "Archive package confirmed."), protectedStaging),
                        GogArchiveRetryStatus.StagingProtected => T("Downloads.Gog.ArchiveConfirmedStagingProtected",
                            "Archive package confirmed. The installer files in staging remain protected."),
                        _ when Job.GogArchivePendingAfterInstall && _archivePresent == true => T("Downloads.Gog.ArchivePresentPendingConfirmation",
                            "Archive package present. Confirmation is pending and the installer files in staging are protected."),
                        _ when Job.GogArchivePendingAfterInstall && _archivePresent == false => T("Downloads.Gog.ArchivePackagePending",
                            "Archiving is pending. The installer files were kept for retry."),
                        _ when Job.GogArchivePendingAfterInstall => T("Downloads.Gog.ArchivePendingAtCompletion",
                            "Archiving was still pending when this installation finished. The installer files were kept for retry."),
                        _ => protectedStaging
                    }, previousAttempt);
                if (Job is { Reason: DownloadReason.ArchiveTargetChanged, ArchiveDownload: not null })
                    return T("Downloads.ArchiveOrderTargetChanged",
                        "This order is bound to the previous GOG archive. Select that archive again or plan a new order for the current archive.");
                if (Job.GogPlan is { IsCheckpointed: true } affectedPlan && ComponentIssues != null &&
                    (Job.Reason is DownloadReason.GogInstallationPartial or DownloadReason.GogInstallationLimited or
                         DownloadReason.GogInstallationUncertain ||
                     Job.Reason == DownloadReason.GogDependencyBlocked &&
                         affectedPlan.Components.Any(part => part.State == GogInstallComponentState.Blocked) ||
                     Job.Reason == DownloadReason.GogPreparedSourceUnavailable &&
                         AffectedComponents(Job, affectedPlan).Any(part => part.Problem == GogInstallProblem.Source)))
                    return JoinNotices(protectedStaging, previousAttempt);
                if (Job is { GogPlan.Local: not null, Reason: DownloadReason.GogPreparedSourceUnavailable })
                    return T("Downloads.Gog.ArchiveSource", "The selected archive source is missing or has changed.");
                if (Job is { GogPlan: { IsCheckpointed: true } saving, Reason: DownloadReason.SavePending })
                    return saving.HasPendingSave ? null : T("Downloads.Gog.PendingSaveHint", "Save the installation result before continuing.");
                if (Job is { GogPlan.IsStandaloneDlc: true, Reason: DownloadReason.SavePending or DownloadReason.GogInstallationPartial } or
                    { GogPlan: { IsStandaloneDlc: true, Next.State: GogInstallComponentState.Failed }, Reason: DownloadReason.InstallInterrupted })
                    return null;
                var reason = T("Downloads.Reason." + Job.Reason, Job.Reason.ToString());
                if (Job.GogPlan?.Local == null && Job.PayloadReady && Job.Reason is DownloadReason.ArchiveVolumeMissing or DownloadReason.ArchiveVolumeDifferent
                    or DownloadReason.ArchiveVolumeUnverified or DownloadReason.ArchiveTransferFailed or DownloadReason.ArchiveSpace
                    or DownloadReason.ArchiveAssignmentRequired or DownloadReason.GogArchiveFolderConflict or DownloadReason.ArchiveBusy or DownloadReason.GogArchiveDurabilityUnconfirmed
                    or DownloadReason.GogArchiveReadOnly or DownloadReason.GogArchiveIoError)
                    reason = string.Format(CultureInfo.CurrentCulture,
                        T("Downloads.ArchivePendingFormat", "The verified installer is available in staging. {0}"), reason);
                if ((Job.Reason is DownloadReason.GogArchiveDurabilityUnconfirmed or DownloadReason.GogArchiveStagingProtected ||
                    Job.PayloadReady && Job.Reason is DownloadReason.ArchiveSpace or DownloadReason.GogArchiveReadOnly or DownloadReason.GogArchiveIoError) &&
                    GogInstallerArchive.GetKnownStagingDirectory(Job) is { } path)
                    reason += "\n" + string.Format(CultureInfo.CurrentCulture,
                        T("Downloads.Gog.ArchiveStagingPath", "Installer download directory\n{0}"), path);
                return JoinNotices(JoinNotices(reason, protectedStaging), previousAttempt);
            }
        }

        private static string? JoinNotices(string? first, string? second) =>
            first == null ? second : second == null ? first : first + "\n" + second;
        public bool IsActive => Job.State is DownloadState.Installing or DownloadState.Downloading;
        public bool Indeterminate => IsActive && !_progress.Fraction.HasValue && !_progress.Total.HasValue;
        public double Percent => Math.Clamp(100d * (_progress.Fraction ??
            (_progress.Total is > 0 ? (double)_progress.Bytes / _progress.Total.Value : Job.PayloadReady ? 1 : 0)), 0, 100);
        public string Data => _progress.Total is { } total
            ? StoreDiskSpaceHelper.FormatByteSize(_progress.Bytes) + " / " + StoreDiskSpaceHelper.FormatByteSize(total)
            : _progress.Bytes > 0 ? StoreDiskSpaceHelper.FormatByteSize(_progress.Bytes) : string.Empty;
        public string? Speed => IsActive && _progress.BytesPerSecond is { } speed
            ? string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB/s", speed / 1_000_000)
            : null;
        public string? Components
        {
            get
            {
                if (Job.GogPlan is not { Version: 2, Dlcs: { Length: > 0 } dlcs } plan)
                    return null;
                var applying = plan.HasStarted ||
                    Job.State is DownloadState.Installing or DownloadState.RepairRequired or DownloadState.Completed or DownloadState.Cancelled;
                var count = applying ? plan.Components.Count(part => part.IsSatisfied)
                    : plan.Components.Count(part => part.State is GogInstallComponentState.Ready or GogInstallComponentState.Retained);
                var format = applying
                    ? T("Downloads.Gog.ComponentsInstalled", "{0} of {1} components installed")
                    : T("Downloads.Gog.ComponentsPrepared", "{0} of {1} components prepared");
                return string.Format(CultureInfo.CurrentCulture, format, count, dlcs.Length + 1);
            }
        }

        public string? ComponentIssues => _componentIssues;
        public bool HasComponentIssueDetails => ComponentIssues is { Length: > 160 } ||
            Job.GogPlan is { IsCheckpointed: true } plan && AffectedComponents(Job, plan).Skip(1).Any();

        public string? CurrentComponent => Job.State == DownloadState.Installing &&
            Job.GogPlan?.Components.FirstOrDefault(part => part.State == GogInstallComponentState.Started) is { } installing
            ? string.Format(CultureInfo.CurrentCulture, T("Downloads.Gog.ArchiveComponentInstalling", "Installing {0}"), ComponentTitle(installing))
            : _progress.GogComponent is not { } title ? null : Job.State switch
        {
            DownloadState.Installing when Job.GogPlan?.IsCheckpointed == true => string.Format(CultureInfo.CurrentCulture,
                T("Downloads.Gog.ArchiveComponentInstalling", "Installing {0}"), title),
            DownloadState.Downloading => string.Format(CultureInfo.CurrentCulture, _progress.Total.HasValue || _progress.Bytes > 0
                ? T("Downloads.Gog.ComponentDownload", "Downloading {0}")
                : T("Downloads.Gog.ComponentChecking", "Checking the installer for {0}"), title),
            _ => null
        };
    }
}
