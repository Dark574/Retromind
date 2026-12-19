using System;
using Retromind.Services.LocalArchive;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private static readonly TimeSpan BlockedRetryDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan[] ArchiveLeaseRetries = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];
    internal static readonly TimeSpan WindowRecheckInterval = TimeSpan.FromSeconds(45);
    private long? _lastSystemZoneRefresh;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly DownloadQueueStore _store;
    private readonly IErrorService _errors;
    private readonly TimeProvider _time;
    private readonly string? _itchDataRoot;
    private readonly Dictionary<Guid, DateTimeOffset> _blockedUntil = new();
    private readonly Dictionary<Guid, DownloadProgress> _progress = new();
    private readonly HashSet<string> _automaticUpdateExclusions = new(StringComparer.Ordinal);
    private readonly HashSet<GameplaySession> _gameplaySessions = [];
    private readonly HashSet<Guid> _gogArchiveRetries = [];
    private bool _exclusiveInstallAccess;
    private List<DownloadJob> _jobs = [];
    private ImmutableHashSet<(string ItemId, string? StoreGameId)> _pendingGogInstallations =
        ImmutableHashSet<(string, string?)>.Empty;
    private DownloadSettings _settings = new();
    private ExecuteDownloadAsync? _execute;
    private Func<Action, Task>? _gogStagingTransfer;
    private IReadOnlyList<GogQueuedStagingRelease> _pendingGogStaging = [];
    private readonly Dictionary<string, (int Attempts, DateTimeOffset? RetryAt)> _gogStagingLeaseRetry = new(StringComparer.Ordinal);
    private Func<DownloadSettings, IReadOnlyList<DownloadJob>, IReadOnlyList<GogArchiveLibraryCompletion>, Func<bool>, Action<GogStagingReceiptWrite>?,
        Task<GogArchiveCompletionRun>>? _archiveHandoff;
    private Func<DownloadSettings, IReadOnlyCollection<string>, Func<bool>, Task>? _archiveRetirement;
    private IReadOnlyList<DownloadJob> _pendingArchiveJobs = [];
    private IReadOnlyList<DownloadJob> _pendingItchCleanup = [];
    private DateTimeOffset _itchCleanupRetryAt;
    private IReadOnlyList<GogArchiveLibraryCompletion> _pendingArchiveInstalls = [];
    private ILookup<string, InstalledGameVersion>? _publishedDlcs;
    private bool _hasPublishedLibrary;
    private bool _archiveCleanupRequested;
    private bool _archiveCleanupDeferred;
    private int _archiveLeaseAttempts;
    private DateTimeOffset _archiveRetryAt;
    private bool _probeArchiveVolume;
    private Task _worker = Task.CompletedTask;
    private ActiveJob? _active;
    private bool _queuePaused;
    private bool _stopping;
    private bool _loaded;
    private bool _persistenceFailed;
    private IReadOnlyDictionary<string, InstalledGameVersion> _publishedInstallations =
        new Dictionary<string, InstalledGameVersion>(StringComparer.Ordinal);

    public DownloadManagerService(IErrorService errors)
        : this(Path.Combine(AppPaths.DataRoot, "State", "downloads.json"), errors, TimeProvider.System, itchDataRoot: AppPaths.DataRoot) { }

    internal DownloadManagerService(string path, IErrorService errors, TimeProvider time,
        Action<DownloadQueueCheckpoint>? queueCheckpoint = null, string? itchDataRoot = null)
    {
        _store = new DownloadQueueStore(path, queueCheckpoint);
        _errors = errors;
        _time = time;
        _itchDataRoot = itchDataRoot;
    }

    internal event Action? Changed;
    internal bool PersistenceFailed { get { lock (_gate) return _persistenceFailed; } }
    internal bool IsInstalling { get { lock (_gate) return _active?.Installing == true; } }

    internal IDisposable? TryBeginItchRemoval(string itemId) => TryBeginExclusiveInstallAccess(itemId);

    internal IDisposable? TryBeginExclusiveInstallAccess(string? itemId)
    {
        lock (_gate)
        {
            if (_exclusiveInstallAccess || _active?.Installing == true || itemId != null &&
                (IsPlayingLocked(itemId) || _jobs.Exists(job => job.ItemId == itemId && !CanRemoveHistory(job))))
                return null;
            _exclusiveInstallAccess = true;
            return new ExclusiveInstallAccess(this);
        }
    }

    private sealed class ExclusiveInstallAccess(DownloadManagerService owner) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                var wasRemoval = owner._removing != null;
                owner._removing = null;
                owner._exclusiveInstallAccess = false;
                if (!wasRemoval && owner._archiveCleanupDeferred) owner.ScheduleArchiveCleanup();
                owner.Notify();
            }
        }
    }
    internal bool IsQueuePaused { get { lock (_gate) return _queuePaused; } }
    internal bool IsPausedForGameplay { get { lock (_gate) return GameplayPauseApplies; } }
    internal GogArchiveTarget CurrentGogArchiveTarget { get { lock (_gate) return GogArchiveTarget.Capture(_settings); } }
    internal (DownloadState? Activity, bool NeedsRepair,
        IReadOnlySet<(string ItemId, string? StoreGameId)> PendingGogInstallations) GetQueueStatus()
    {
        lock (_gate)
        {
            var activity = _persistenceFailed
                ? null
                : _jobs.Find(job => job.State is DownloadState.Downloading or DownloadState.Installing)?.State;
            return (activity, _jobs.Exists(NeedsRepair), _pendingGogInstallations);
        }
    }

    internal (DownloadJob Job, DownloadProgress Progress)[] Snapshot()
    {
        lock (_gate)
            return _jobs.Select(job => (job, _progress.GetValueOrDefault(job.Id))).ToArray();
    }

    internal async Task<bool> RetryCompletedGogArchiveAsync(DownloadJob job,
        Func<DownloadSettings, Func<bool>, Task<GogArchiveRetryStatus>> retry)
        => await RetryCompletedGogArchiveAsync(job, (settings, current, _) => retry(settings, current)).ConfigureAwait(false);

    internal async Task<bool> RetryCompletedGogArchiveAsync(DownloadJob job,
        Func<DownloadSettings, Func<bool>, Action<GogQueuedStagingRelease>, Task<GogArchiveRetryStatus>> retry)
    {
        DownloadSettings settings;
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed || !job.CanRetryGogArchive ||
                !_jobs.Contains(job) || !_gogArchiveRetries.Add(job.Id))
                return false;
            settings = _settings;
        }

        try
        {
            GogQueuedStagingRelease? release = null;
            var result = await retry(settings, Current, captured => release = captured).ConfigureAwait(false);
            lock (_gate)
            {
                if (!Current() || result == GogArchiveRetryStatus.None)
                    return false;

                var next = _jobs.Select(entry => entry == job
                    ? entry with { GogArchivePendingAfterInstall = false, GogArchiveRetry = result }
                    : entry).ToList();
                // This notification acknowledges archive publication only. The existing completion
                // handoff and any prior cleanup authorization are independent of this retry.
                var pending = MergeStagingRelease(_pendingGogStaging, release);
                if (pending == null || !Persist(next, _queuePaused, gogStaging: pending))
                    return false;
                _pendingGogStaging = pending;
                SetJobs(next);
                Notify();
                return true;
            }
        }
        finally
        {
            lock (_gate)
            {
                _gogArchiveRetries.Remove(job.Id);
                Notify();
            }
        }

        bool Current()
        {
            lock (_gate)
                return !_stopping && !_persistenceFailed && _jobs.Contains(job) &&
                    GogArchiveTarget.Capture(_settings) == GogArchiveTarget.Capture(settings);
        }
    }

    internal Task<bool?> HasCompletedGogArchiveAsync(DownloadJob job)
    {
        DownloadSettings settings;
        lock (_gate) settings = _settings;
        return Task.Run<bool?>(() =>
        {
            if (job.ArchiveTarget != GogArchiveTarget.Capture(settings))
                return null;
            try
            {
                var volume = GogArchiveVolume.Validate(settings);
                return new GogArchiveManifestStore().FindCompletedInstallationArchive(settings, volume, job, default,
                    requirePresent: true) != null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        });
    }

    // Called with the queue lock held. Session registrations are intentionally memory-only.
    private bool GameplayPauseApplies => _settings.GameplayDownloads switch
    {
        GameplayDownloadMode.PauseForAll => _gameplaySessions.Count != 0,
        GameplayDownloadMode.PauseForSelected => _gameplaySessions.Any(session => session.Selected),
        _ => false
    };

    internal IDisposable BeginGameplaySession(bool selected) => BeginGameplaySession(null, selected);

    internal IDisposable BeginGameplaySession(string? itemId, bool selected)
    {
        lock (_gate)
        {
            var wasPaused = GameplayPauseApplies;
            var session = new GameplaySession(this, selected, itemId);
            _gameplaySessions.Add(session);
            if (!wasPaused && GameplayPauseApplies)
            {
                InterruptForGameplay();
                Notify();
            }
            return session;
        }
    }

    private void EndGameplaySession(GameplaySession session)
    {
        lock (_gate)
        {
            var wasPaused = GameplayPauseApplies;
            if (!_gameplaySessions.Remove(session))
                return;
            var readyReplacement = false;
            foreach (var job in _jobs.Where(job => job.Itch?.Replacement != null && job.State == DownloadState.WaitingForGame &&
                         job.ItemId == session.ItemId && !IsPlayingLocked(job.ItemId)))
                readyReplacement |= _blockedUntil.Remove(job.Id);
            if (readyReplacement || wasPaused && !GameplayPauseApplies)
                Notify();
        }
    }

    private bool IsPlayingLocked(string itemId) => _gameplaySessions.Any(session => session.ItemId == itemId);

    internal bool IsPlaying(string itemId)
    {
        lock (_gate) return IsPlayingLocked(itemId);
    }

    private void InterruptForGameplay()
    {
        if (GameplayPauseApplies && _active is { Installing: false } active)
            active.StopForGameplay = true;
    }

    internal void SetPublishedInstallations(IEnumerable<InstalledGameVersion> installations,
        IEnumerable<InstalledGameVersion>? dlcs = null, IEnumerable<InstalledGameVersion>? localArchive = null,
        IEnumerable<InstalledGameVersion>? localArchiveDlcs = null)
    {
        lock (_gate)
        {
            // Duplicate IDs cannot authorize a queue acknowledgement.
            _publishedInstallations = installations.GroupBy(item => item.ItemId, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
            _publishedDlcs = dlcs?.ToLookup(dlc => dlc.ItemId, StringComparer.Ordinal);
            _publishedLocalArchive = localArchive?.ToLookup(installed => installed.ItemId, StringComparer.Ordinal);
            _publishedLocalArchiveDlcs = localArchiveDlcs?.ToLookup(dlc => dlc.ItemId, StringComparer.Ordinal);
            _hasPublishedLibrary = true;
            if (!_loaded || _persistenceFailed)
                return;

            var reconciled = _jobs.Select(ConfirmPendingInstallation).ToList();
            var installs = ConfirmArchiveInstalls();
            if (!_jobs.SequenceEqual(reconciled) || !_pendingArchiveInstalls.SequenceEqual(installs) ||
                _pendingGogStaging.Any(release => ConfirmDirectStaging(release) != release))
                Save(reconciled, installs);
        }
    }

    internal void StageArchiveInstallation(GogArchiveLibraryCompletion proof)
    {
        lock (_gate)
        {
            if (!proof.IsValid || _pendingArchiveInstalls.Any(pending => pending.Archive == proof.Archive))
                return;
            var installs = _pendingArchiveInstalls.Append(proof).ToArray();
            if (Persist(_jobs, _queuePaused, installs: installs))
                _pendingArchiveInstalls = installs;
        }
    }

    internal bool StageDirectGogStaging(GogQueuedStagingRelease release)
    {
        lock (_gate)
            return release.Direct != null && release.IsValid && Save(_jobs.ToList(), stagingRelease: release);
    }

    // Archive-only retry must finish through an already persisted release if one exists.
    // A null result denotes a legacy source without a queue release.
    internal bool? ConfirmPendingStagingArchive(string path, GogStagingArchiveProof proof, DownloadSettings settings)
    {
        lock (_gate)
        {
            var pending = _pendingGogStaging.FirstOrDefault(release => FileSystemPathIdentity.Equals(release.Path, path));
            if (pending == null)
                return null;
            if (_stopping || _persistenceFailed || GogArchiveTarget.Capture(settings) != GogArchiveTarget.Capture(_settings) ||
                pending.Revision != proof.PackageRevision || pending.PayloadRevision != proof.PayloadRevision)
                return false;
            try
            {
                proof.Verify();
                var archive = GogQueuedStagingArchive.Capture(proof, settings);
                if (archive == null)
                    return false;
                var updated = _pendingGogStaging.Select(release => release == pending
                    ? pending with { Archive = archive, AwaitingArchive = null } : release).ToArray();
                if (!Persist(_jobs, _queuePaused, gogStaging: updated))
                    return false;
                _pendingGogStaging = updated;
                _gogStagingLeaseRetry.Remove(path);
                Notify();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }
    }

    private GogQueuedStagingRelease ConfirmDirectStaging(GogQueuedStagingRelease release)
    {
        if (release.Direct is not { Published: false } direct)
            return release;
        var saved = direct.IsDlc
            ? _publishedDlcs?[direct.ItemId].Where(installed => installed.StoreGameId == release.GameId)
                .Take(2).ToArray() is [var dlc] ? dlc : null
            : _publishedInstallations.GetValueOrDefault(direct.ItemId);
        return direct.Matches(saved, release) ? release with { Direct = direct with { Published = true } } : release;
    }

    private GogArchiveLibraryCompletion[] ConfirmArchiveInstalls() => _pendingArchiveInstalls.Select(proof =>
        !proof.Published && (proof.IsDlc
            ? _publishedDlcs?[proof.ItemId].Where(installed => installed.StoreGameId == proof.Archive.ProductId)
                .Take(2).ToArray() is [var dlc] && proof.Matches(dlc)
            : _publishedInstallations.TryGetValue(proof.ItemId, out var game) && proof.Matches(game))
            ? proof with { Published = true } : proof).ToArray();

    private DownloadJob ConfirmPendingInstallation(DownloadJob job)
    {
        if (job.LocalArchive != null)
            return ConfirmLocalArchive(job);
        if (job is { GogPlan: { IsCheckpointed: true } family, State: DownloadState.RepairRequired or DownloadState.Cancelled })
        {
            var confirmed = family;
            var savedBase = family.Local == null
                ? _publishedInstallations.GetValueOrDefault(job.ItemId)
                : _publishedLocalArchive?[job.ItemId].Take(2).ToArray() is [var localProof] ? localProof : null;
            var savedDlcs = (family.Local == null ? _publishedDlcs : _publishedLocalArchiveDlcs)?[job.ItemId];
            foreach (var component in family.Components.Where(part => part.State == GogInstallComponentState.AppliedPendingSave ||
                         part.State == GogInstallComponentState.Uncertain && part.Operation != null))
            {
                var matching = family.InstallsBase(component)
                    ? savedBase
                    : savedDlcs?.Where(dlc => dlc.StoreGameId == component.Product).Take(2).ToArray()
                        is [var dlc] ? dlc : null;
                if (matching is { Store: DownloadStore.Gog, Receipt: { } proof } &&
                    matching.StoreGameId == component.Product && matching.Platform == component.Platform &&
                    (component.Completion == proof || component.Completion == null && component.Operation == proof.Token &&
                     component.Revision == proof.Revision && proof.PathHash == (component == family.Base
                         ? family.Target : family.Base.Completion?.PathHash)))
                    confirmed = confirmed.WithComponent(component with { State = GogInstallComponentState.Applied, Completion = proof });
            }
            if (job.State != DownloadState.Cancelled && confirmed.IsSettled && (family.IsStandaloneDlc || savedBase != null &&
                savedBase.Store == job.Store && savedBase.StoreGameId == job.StoreGameId && savedBase.Platform == job.Platform &&
                savedBase.Receipt == confirmed.Base.Completion &&
                confirmed.Dlcs!.All(part => part.State is GogInstallComponentState.Retained or GogInstallComponentState.Skipped ||
                    savedDlcs?.Where(dlc => dlc.StoreGameId == part.Product).Take(2).ToArray() is [var savedDlc] &&
                    savedDlc.Platform == part.Platform && savedDlc.Receipt == part.Completion)))
                return FinishGogFamily(job with { GogPlan = confirmed with { StopAfterCurrent = false } });
            var reconciled = job with { GogPlan = confirmed,
                Reason = job.State == DownloadState.RepairRequired && confirmed != family && job.Reason == DownloadReason.SavePending
                    ? FamilyReason(confirmed) : job.Reason,
                PendingInstallation = confirmed.Base.State == GogInstallComponentState.Applied ? null : job.PendingInstallation };
            return confirmed.StopAfterCurrent && !confirmed.HasPendingSave ? AbortGogFamily(reconciled, confirmed) : reconciled;
        }
        if (job is not
            {
                Reason: DownloadReason.SavePending,
                State: DownloadState.Completed or DownloadState.Paused, PendingInstallation: { } receipt
            } ||
            job is { Kind: DownloadKind.OfflineInstaller, State: DownloadState.Paused } ||
            !_publishedInstallations.TryGetValue(job.ItemId, out var published) ||
            published.Store != job.Store || published.StoreGameId != job.StoreGameId ||
            published.Platform != job.Platform || published.Receipt != receipt ||
            (job.State == DownloadState.Completed ? job.Revision != receipt.Revision : job.Revision == receipt.Revision) ||
            (_active != null && _active.Id == job.Id))
            return job;

        return job with
        {
            Reason = job.State == DownloadState.Completed ? DownloadReason.None : DownloadReason.UpdatePendingAfterRepair,
            PendingInstallation = null
        };
    }

    internal void RecordAppliedInstallation(InstalledGameVersion installed)
    {
        if (installed.Receipt == null)
            return;

        lock (_gate)
        {
            if (_active is not { Installing: true } active || _persistenceFailed)
                return;

            var job = _jobs.FirstOrDefault(entry => entry.Id == active.Id);
            if (job is not { State: DownloadState.Installing } || job.GogPlan?.Local != null ||
                !installed.CanMatchUpdateRevision && job.GogPlan?.Base.Revision != installed.Receipt.Revision ||
                job.Kind != DownloadKind.Update && ((job.ArchiveInstallConsent == null && job.PreparedOriginals == null && job.GogPlan == null) ||
                    job.Revision != installed.Revision) ||
                job.ItemId != installed.ItemId || job.Store != installed.Store ||
                (job.Platform != null && job.Platform != installed.Platform) ||
                (job.StoreGameId != null && job.StoreGameId != installed.StoreGameId))
                return;

            Update(job with
            {
                StoreGameId = installed.StoreGameId,
                Platform = installed.Platform,
                PreparedOriginals = job.Revision == installed.Revision ? job.PreparedOriginals?.Confirm(installed) : null,
                InstalledArchiveGeneration = installed.ArchiveGeneration,
                PendingInstallation = installed.Receipt,
                GogPlan = job.GogPlan is { Version: 2, Base.State: GogInstallComponentState.Started } family
                    ? family.WithComponent(family.Base with { State = GogInstallComponentState.AppliedPendingSave,
                        Completion = installed.Receipt })
                    : job.GogPlan,
                Reason = DownloadReason.SavePending
            });
        }
    }

    private static DownloadJob RecoverAppliedInstallation(DownloadJob job)
    {
        if (job.LocalArchive != null)
            return RecoverLocalArchive(job);
        if (job.GogPlan is { IsCheckpointed: true } family && (job.State == DownloadState.Installing ||
            family.IsStandaloneDlc && job.State == DownloadState.Downloading ||
            family.Decision != GogInstallDecision.None || family.StopAfterCurrent ||
            family.Components.Any(part => part.State == GogInstallComponentState.Started)))
            return RecoverGogFamily(job, family);
        if (job is { State: DownloadState.Cancelled, GogPlan: { IsCheckpointed: true, HasPendingSave: true } pending })
            return AbortGogFamily(job, pending);
        if (job is { State: DownloadState.Installing, Reason: DownloadReason.SavePending,
                PendingInstallation: { } receipt, StoreGameId: { } product, Platform: { } platform } &&
            (job.Kind == DownloadKind.Update || (job.ArchiveInstallConsent != null || job.PreparedOriginals != null || job.GogPlan != null) &&
                job.Revision == receipt.Revision))
            return ReconcileInstallation(job, new(job.ItemId, job.Store, product, receipt.Revision, platform,
                CanMatchUpdateRevision: job.GogPlan == null || job.Revision == job.PayloadRevision,
                Receipt: receipt, PreparedOriginalOperation: job.PreparedOriginals?.Applied == receipt ? job.PreparedOriginals.Scope.Operation : null,
                ArchiveGeneration: job.InstalledArchiveGeneration), librarySaved: false);

        return Recover(job);
    }

    internal void CompleteInstalledUpdate(InstalledGameVersion installed, bool librarySaved)
    {
        lock (_gate)
        {
            if (!_loaded || _persistenceFailed || (!installed.ConfirmsRepair && string.IsNullOrWhiteSpace(installed.Revision)))
                return;

            var next = _jobs.Select(job =>
            {
                if (!CanReconcileInstallation(job, installed))
                    return job;

                if (_active is { } active && active.Id == job.Id)
                {
                    // A queued installer owns its own result. For a transfer/preflight, wait
                    // for its actual payload revision before reconciling: GOG may serve a newer package.
                    if (!active.Installing)
                        active.InstalledVersion = (installed, librarySaved);
                    return job;
                }

                return ConfirmPendingInstallation(ReconcileInstallation(job, installed, librarySaved));
            }).ToList();

            if (!_jobs.SequenceEqual(next) && Save(next))
            {
                foreach (var job in next.Where(job => job.State is DownloadState.Completed or DownloadState.Paused))
                    _blockedUntil.Remove(job.Id);
            }
        }
    }

    private static bool MatchesInstalledRevision(DownloadJob job, InstalledGameVersion installed) =>
        installed.CanMatchUpdateRevision && !string.IsNullOrWhiteSpace(installed.Revision) &&
        (job.Revision == installed.Revision ||
            job.Revision.Length == 0 && job.PayloadRevision == null && installed.CompletesUnversionedUpdates);

    private static bool CanReconcileInstallation(DownloadJob job, InstalledGameVersion installed)
    {
        if (job.Kind != DownloadKind.Update || IsHistory(job.State) || job.GogPlan is { Version: 2, HasStarted: true } ||
            job.Store == DownloadStore.Itch && installed.Receipt?.Token != job.Id.ToString("N") ||
            job.ItemId != installed.ItemId || job.Store != installed.Store ||
            (job.Platform ?? installed.PreviousPlatform ?? installed.Platform) != installed.Platform ||
            job.StoreGameId != null && job.StoreGameId != installed.StoreGameId)
            return false;

        if (NeedsRepair(job))
            return installed.ConfirmsRepair && (MatchesInstalledRevision(job, installed) ||
                job.StoreGameId != null && (job.Platform != null || installed.PreviousPlatform != null));

        return MatchesInstalledRevision(job, installed);
    }

    private static DownloadJob ReconcileInstallation(DownloadJob job, InstalledGameVersion installed, bool librarySaved)
    {
        var matchesProvider = MatchesInstalledRevision(job, installed);
        var sameRevision = matchesProvider || job.GogPlan?.Base.Revision == installed.Receipt?.Revision &&
            job.GogPlan != null && installed.Receipt != null;
        var updateRemains = job.Kind == DownloadKind.Update && !sameRevision && job.Revision.Length != 0;
        var keepPayload = sameRevision || updateRemains ||
            job.Kind == DownloadKind.OfflineInstaller && job.ArchiveDownload == null && job.Revision == installed.Revision;
        return job with
        {
            StoreGameId = installed.Receipt != null ? installed.StoreGameId : job.StoreGameId,
            Platform = installed.Receipt != null ? installed.Platform : job.Platform,
            AwaitingFirstStart = false,
            PreparedOriginals = matchesProvider ? job.PreparedOriginals?.Confirm(installed) : null,
            PreparedDlcs = null,
            ArchiveInstallApplied = (!job.PublicationBased || job.GogArchivePendingAfterInstall) &&
                job.ArchiveInstallConsent != null && matchesProvider && installed.Receipt != null,
            InstalledArchiveGeneration = sameRevision ? installed.ArchiveGeneration : null,
            PendingInstallation = librarySaved ? null : installed.Receipt,
            State = updateRemains ? DownloadState.Paused : DownloadState.Completed,
            Revision = updateRemains ? job.Revision : installed.Revision,
            Reason = !librarySaved ? DownloadReason.SavePending
                : updateRemains ? DownloadReason.UpdatePendingAfterRepair : DownloadReason.None,
            PayloadReady = keepPayload && job.PayloadReady,
            PayloadRevision = keepPayload ? job.PayloadRevision : null,
            GogPlan = keepPayload && job.GogPlan is { } plan
                ? (sameRevision || job.Revision == installed.Revision
                    ? plan with { Base = plan.Base with { State = GogInstallComponentState.Applied, Completion = installed.Receipt } }
                    : plan)
                : null,
            InstallRequested = false,
            RepairRequested = false,
            OverrideWindow = false
        };
    }

    internal DownloadState? GetFinishingInterruption(Guid id)
    {
        lock (_gate)
            return _active is { } active && active.Id == id ? active.InterruptedJob?.State : null;
    }

    internal void Start(DownloadSettings? settings, ExecuteDownloadAsync execute,
        IEnumerable<string>? excludedItemIds = null,
        Func<DownloadSettings, IReadOnlyList<DownloadJob>, IReadOnlyList<GogArchiveLibraryCompletion>, Func<bool>, Action<GogStagingReceiptWrite>?,
            Task<GogArchiveCompletionRun>>? archiveHandoff = null, Func<Action, Task>? gogStagingTransfer = null,
        Func<DownloadSettings, IReadOnlyCollection<string>, Func<bool>, Task>? archiveRetirement = null)
    {
        lock (_gate)
        {
            if (!_worker.IsCompleted || _persistenceFailed)
                return;

            _settings = settings ?? new();
            _execute = execute;
            _archiveHandoff = archiveHandoff;
            _archiveRetirement = archiveRetirement;
            _gogStagingTransfer = gogStagingTransfer;
            _gogStagingLeaseRetry.Clear();
            ScheduleArchiveCleanup();
            _stopping = false;
            _automaticUpdateExclusions.Clear();
            if (excludedItemIds != null)
                _automaticUpdateExclusions.UnionWith(excludedItemIds);
            var openingQueue = !_loaded;
            if (openingQueue)
            {
                try
                {
                    var state = _store.Load();
                    SetJobs(state.Jobs.ToList());
                    _queuePaused = state.IsPaused;
                    _pendingArchiveJobs = state.PendingArchiveJobs ?? state.Jobs.Where(job => job.HasCleanupCompletion).ToArray();
                    _pendingItchCleanup = state.PendingItchCleanup ?? state.Jobs.Where(job => job.HasItchStagingCleanup).ToArray();
                    _pendingGogStaging = state.PendingGogStaging ?? [];
                    _itchCleanupRetryAt = default;
                    _pendingArchiveInstalls = state.PendingArchiveInstalls ?? [];
                    _loaded = true;
                }
                catch (Exception ex)
                {
                    FailPersistence(ex);
                    _store.Dispose();
                    return;
                }
            }

            var recovered = _jobs.Select(job => ConfirmPendingInstallation(ApplyAutomaticUpdateExclusion(RecoverAppliedInstallation(job)))).ToList();
            var installs = ConfirmArchiveInstalls();
            if (openingQueue && _hasPublishedLibrary)
            {
                var openSaves = recovered.Where(job => job.GogPlan is { Version: 2, Local: null, HasPendingSave: true })
                    .ToLookup(job => job.ItemId, StringComparer.Ordinal);
                installs = installs.Where(proof => proof.Published || openSaves[proof.ItemId].Any(job =>
                    job.ArchiveTarget == proof.Archive.Target && job.GogPlan!.Components.Any(part =>
                        part.State == GogInstallComponentState.AppliedPendingSave && part.Completion == proof.Installation &&
                        part.Product == proof.Archive.ProductId && part.Platform == proof.Archive.Platform &&
                        proof.IsDlc == (part != job.GogPlan.Base)))).ToArray();
            }
            if ((!_jobs.SequenceEqual(recovered) || !_pendingArchiveInstalls.SequenceEqual(installs) ||
                _pendingGogStaging.Any(release => ConfirmDirectStaging(release) != release)) && !Save(recovered, installs))
                return;

            _worker = Task.Run(RunAsync);
            Notify();
        }
    }

    internal void UpdateSettings(DownloadSettings? settings)
    {
        lock (_gate)
        {
            var previous = _settings;
            _settings = settings ?? new();
            InterruptForGameplay();
            if (previous != _settings)
                ScheduleArchiveCleanup();
            if (_settings.AutomaticUpdates == AutomaticUpdateMode.DownloadAndInstall &&
                _jobs.Any(IsWaitingForAutomaticEpicInstallation))
            {
                Save(_jobs.Select(job => IsWaitingForAutomaticEpicInstallation(job)
                    ? ApplyAutomaticUpdateExclusion(job with { State = DownloadState.Queued, Reason = DownloadReason.None })
                    : job).ToList());
            }
            Notify();
        }
    }

    internal void RequestArchiveCleanup()
    {
        lock (_gate)
        {
            ScheduleArchiveCleanup();
            Notify();
        }
    }

    private void ScheduleArchiveCleanup()
    {
        _archiveCleanupRequested = _archiveHandoff != null;
        _archiveRetryAt = default;
        _archiveLeaseAttempts = 0;
        _probeArchiveVolume = false;
        foreach (var path in _gogStagingLeaseRetry.Where(entry => entry.Value.RetryAt == null).Select(entry => entry.Key).ToArray())
            _gogStagingLeaseRetry.Remove(path);
    }

    internal bool CanRunArchiveCleanup(DownloadSettings requested)
    {
        lock (_gate)
            return _settings.ConfirmedGogCleanupConsent != null && CanRunArchiveHandoff(requested);
    }

    private bool CanRunArchiveHandoff(DownloadSettings requested)
    {
        lock (_gate)
            return _loaded && !_stopping && !_persistenceFailed && !_queuePaused &&
                _settings.ConfirmedGogCleanupConsent == requested.ConfirmedGogCleanupConsent &&
                _settings.ConfirmedGogImportedCleanupConsent == requested.ConfirmedGogImportedCleanupConsent &&
                _settings.GogCleanupExplicitConfirmation == requested.GogCleanupExplicitConfirmation &&
                _settings.GogCleanupFileSystem == requested.GogCleanupFileSystem &&
                GogArchiveTarget.Capture(requested).IsConfirmed &&
                GogArchiveTarget.Capture(_settings) == GogArchiveTarget.Capture(requested);
    }

    internal bool IsGogArchiveSourceInUse(string archive, string directory)
    {
        lock (_gate)
            return !_loaded || _persistenceFailed ||
                _active is { Job.Store: DownloadStore.Gog, Installing: false } ||
                _jobs.Any(job => UsesPreparedSource(job, archive, directory));
    }

    internal bool EnqueueLocalArchiveInstallation(Guid id, string item, GogPreparedInstallPlan plan, GogArchiveTarget archive)
    {
        lock (_gate)
        {
            var job = new DownloadJob(id, item, DownloadStore.Gog, DownloadKind.Installation, plan.Base.Revision,
                false, true, true, DownloadState.Queued, PayloadReady: true, Platform: plan.Base.Platform,
                StoreGameId: plan.Base.Product, PayloadRevision: plan.Base.Payload, ArchiveTarget: archive, GogPlan: plan);
            if (!_loaded || _stopping || _persistenceFailed || _exclusiveInstallAccess || !DownloadQueueStore.IsValid(job) ||
                _jobs.Any(other => !CanRemoveHistory(other) && (other.ItemId == item ||
                    other.GogPlan?.Local is { } local && FileSystemPathIdentity.Equals(local.Path, plan.Local!.Path))))
                return false;
            var next = _jobs.ToList();
            if (next.Count == DownloadQueueStore.Capacity)
            {
                var oldest = next.FindIndex(CanRemoveHistory);
                if (oldest < 0)
                    return false;
                next.RemoveAt(oldest);
            }
            next.Add(job);
            return Save(next);
        }
    }

    private static bool IsWaitingForAutomaticEpicInstallation(DownloadJob job) =>
        job.Automatic && job.State == DownloadState.InstallationPending && job.Reason == DownloadReason.EpicCombinedUpdate;

    internal void SetAutomaticUpdateExcluded(string itemId, bool excluded)
    {
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed)
                return;

            var changed = excluded ? _automaticUpdateExclusions.Add(itemId) : _automaticUpdateExclusions.Remove(itemId);
            if (!changed)
                return;

            if (excluded && _active is { Installing: false } active && active.Job.ItemId == itemId &&
                active.Job is { Automatic: true, Kind: DownloadKind.Update } &&
                (active.InterruptedJob == null || IsWaiting(active.InterruptedJob.State)))
            {
                active.InterruptedJob = active.Job with { State = DownloadState.Paused, Reason = DownloadReason.Excluded };
            }

            var next = _jobs.Select(job => job.ItemId == itemId ? ApplyAutomaticUpdateExclusion(job) : job).ToList();
            if (_jobs.SequenceEqual(next))
                Notify();
            else
                Save(next);
        }
    }

    private DownloadJob ApplyAutomaticUpdateExclusion(DownloadJob job)
    {
        if (job is not { Automatic: true, Kind: DownloadKind.Update })
            return job;
        if (_automaticUpdateExclusions.Contains(job.ItemId))
            return IsWaiting(job.State) ? job with { State = DownloadState.Paused, Reason = DownloadReason.Excluded } : job;
        if (job is { State: DownloadState.Paused, Reason: DownloadReason.Excluded })
            return job with { State = DownloadState.Queued, Reason = DownloadReason.None };
        return job;
    }

    internal void ToggleQueuePause()
    {
        lock (_gate)
        {
            if (_stopping || !Persist(_jobs, !_queuePaused))
                return;

            _queuePaused = !_queuePaused;
            if (!_queuePaused)
                ScheduleArchiveCleanup();
            if (_queuePaused && _active is { Installing: false, InterruptedJob: null } active &&
                !CanRunDuringQueuePause(active.Job))
                active.InterruptedJob = active.Job with { State = DownloadState.Queued, Reason = DownloadReason.None };

            Notify();
        }
    }

    internal Task<bool> EnqueueAsync(string itemId, DownloadStore store, DownloadKind kind, string revision = "",
        bool automatic = false, string? platform = null, string? storeGameId = null) =>
        Task.FromResult(Enqueue(itemId, store, kind, revision, automatic, platform, storeGameId));

    internal bool Enqueue(string itemId, DownloadStore store, DownloadKind kind, string revision = "",
        bool automatic = false, string? platform = null, string? storeGameId = null, ItchDownloadPlan? itch = null)
    {
        DownloadSettings settings;
        lock (_gate) settings = _settings;
        var id = Guid.NewGuid();
        var authorization = store == DownloadStore.Gog ? GogArchiveInstallAuthorization.Capture(settings, id, publicationBased: true) : null;
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed || store == DownloadStore.Itch && _exclusiveInstallAccess ||
                IsLocalAdditionalReserved(itemId) ||
                automatic && (_settings.AutomaticUpdates == AutomaticUpdateMode.Disabled || _automaticUpdateExclusions.Contains(itemId)))
                return false;

            var target = store == DownloadStore.Gog ? GogArchiveTarget.Capture(_settings) : null;
            var consent = authorization?.Target == target && authorization?.Consent == _settings.ConfirmedGogCleanupConsent
                ? authorization?.Consent : null;
            var job = new DownloadJob(id, itemId, store, kind, revision, automatic,
                false, false, DownloadState.Queued, Platform: platform, StoreGameId: storeGameId,
                ArchiveTarget: target, ArchiveInstallConsent: consent, Itch: itch,
                PublicationBased: store == DownloadStore.Gog,
                ArchiveImportedCleanupConsent: consent != null &&
                    authorization?.ImportedCleanupConsent == _settings.ConfirmedGogImportedCleanupConsent
                    ? authorization?.ImportedCleanupConsent : null);
            if (!DownloadQueueStore.IsValid(job))
                return false;

            if (itch != null && _jobs.Any(existing => existing.Itch is { } other && !CanRemoveHistory(existing) &&
                    itch.HasSameDestination(other, job.StoreGameId!, existing.StoreGameId!)))
                return false;

            var matches = _jobs.Where(existing => existing.ArchiveDownload == null && existing.ItemId == itemId && existing.Store == store &&
                existing.Kind == kind && (store == DownloadStore.Itch || existing.Platform == platform ||
                    store == DownloadStore.Gog && kind == DownloadKind.Update && platform == null && existing.GogPlan != null)).ToArray();
            if (matches.Any(existing => !CanRemoveHistory(existing) ||
                automatic && existing.Revision == revision))
                return false;

            // Retain the latest terminal result for each title and operation.
            var next = _jobs.Except(matches).ToList();
            if (next.Count == DownloadQueueStore.Capacity)
            {
                var oldestHistory = next.FindIndex(CanRemoveHistory);
                if (oldestHistory < 0)
                    return false;
                next.RemoveAt(oldestHistory);
            }

            next.Add(job);
            return Save(next);
        }
    }

    internal int EnqueueArchives(IEnumerable<GogArchiveDownload> plans) => EnqueueArchives(plans, null);

    internal int EnqueueArchives(IEnumerable<GogArchiveDownload> plans,
        IReadOnlySet<(string ItemId, string ProductId, string Revision)>? selectedGameUpdates)
    {
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed)
                return 0;

            var next = new List<DownloadJob>(_jobs);
            var added = 0;
            foreach (var requested in plans)
            {
                var consent = _settings.ConfirmedGogCleanupConsent;
                var plan = requested.CleanupConsent == consent
                    ? requested with { ImportedCleanupConsent = null }
                    : requested with { CleanupConsent = null, CleanupInstallation = null, OriginalScope = null, ImportedCleanupConsent = null };
                var importedConsent = _settings.ConfirmedGogImportedCleanupConsent;
                var combined = selectedGameUpdates?.Any(update =>
                    update.ProductId == requested.Product.Id && update.Revision == requested.ProviderRevision) == true;
                Guid? combinedInstallation = null;
                if (combined && !plan.PublicationBased)
                {
                    var installation = next.FirstOrDefault(job => job is { Store: DownloadStore.Gog, Kind: DownloadKind.Update } &&
                        job.StoreGameId == requested.Product.Id && job.Revision == requested.ProviderRevision &&
                        selectedGameUpdates!.Contains((job.ItemId, requested.Product.Id, requested.ProviderRevision)) &&
                        (job.Platform == null || job.Platform == GogInstallerArchive.GetPlatformName(requested.Platform)) &&
                        (!IsHistory(job.State) || job.HasArchiveInstallCompletion));
                    if (installation?.ArchiveTarget == requested.Target)
                        combinedInstallation = installation.Id;
                    if (installation?.ArchiveInstallConsent != consent)
                        consent = null;
                    if (installation?.ArchiveImportedCleanupConsent != importedConsent)
                        importedConsent = null;
                    plan = plan.CleanupConsent != null && installation?.ArchiveTarget == plan.Target &&
                        installation.ArchiveInstallConsent == plan.CleanupConsent
                        ? plan with { CleanupInstallation = installation.Id, OriginalScope = CommonOriginals(plan.OriginalScope, installation.OriginalScope) }
                        : plan with { CleanupConsent = null, OriginalScope = null };
                    if (plan.Reason != GogArchiveDownloadReason.UpdateVariant && plan.OriginalScope == null)
                        plan = plan with { CleanupConsent = null, CleanupInstallation = null };
                }
                if (plan is { Reason: GogArchiveDownloadReason.UpdateVariant, CleanupConsent: not null })
                    plan = plan with { ImportedCleanupConsent = importedConsent };

                if (!plan.IsValid || plan.Target != GogArchiveTarget.Capture(_settings) ||
                    next.Any(job => job.ArchiveDownload is { } existing && !IsHistory(job.State) &&
                        (existing.SameVariant(plan) || existing.SamePackage(plan))))
                    continue;

                var job = new DownloadJob(Guid.NewGuid(), "archive-" + plan.Product.Id, DownloadStore.Gog,
                    DownloadKind.OfflineInstaller, plan.ProviderRevision, false, false, false, DownloadState.Queued,
                    Platform: GogInstallerArchive.GetPlatformName(plan.Platform), StoreGameId: plan.Product.Id,
                    ArchiveTarget: plan.Target, ArchiveDownload: plan,
                    PublicationBased: plan.PublicationBased,
                    AwaitingFirstStart: !plan.PublicationBased && (!combined || combinedInstallation != null),
                    CombinedInstallation: plan.CleanupInstallation == null ? combinedInstallation : null,
                    ArchiveFirstStartConsent: !plan.PublicationBased && (!combined || combinedInstallation != null) ? consent : null);
                next.RemoveAll(job => job.ArchiveDownload?.SameVariant(plan) == true && IsHistory(job.State));
                if (next.Count == DownloadQueueStore.Capacity)
                {
                    var history = next.FindIndex(CanRemoveHistory);
                    if (history < 0)
                        break;
                    next.RemoveAt(history);
                }

                next.Add(job);
                added++;
            }
            return added > 0 && Save(next) ? added : 0;
        }
    }

    private static GogOriginalScope? CommonOriginals(GogOriginalScope? order, GogOriginalScope? installation)
    {
        if (order == null || installation == null) return null;
        var common = order.Claims.Intersect(installation.Claims).ToImmutableArray();
        return common.IsEmpty ? null : order with { Claims = common, OriginalsOnly = order.OriginalsOnly || installation.OriginalsOnly };
    }

    internal bool Change(Guid id, DownloadAction action,
        (DownloadJob Job, GogArchiveTarget Target)? archiveApproval = null)
    {
        if (action == DownloadAction.Install)
            return RequestInstallation(id);
        if (action == DownloadAction.DiscardRepair && Snapshot().Any(row =>
                row.Job.Id == id && row.Job.GogPlan is { IsCheckpointed: true, HasStarted: true } or { IsStandaloneDlc: true }))
            return DecideGogRecovery(id, GogInstallDecision.Abandon);
        lock (_gate)
        {
            if (_stopping || _persistenceFailed ||
                (_queuePaused || GameplayPauseApplies) && action == DownloadAction.Start)
                return false;
            var index = _jobs.FindIndex(job => job.Id == id);
            if (index < 0)
                return false;
            var job = _jobs[index];
            if (job.LocalArchive != null && action is DownloadAction.Retry or DownloadAction.Repair or DownloadAction.DiscardRepair ||
                job.LocalArchive is { } local && (local.HasResult && action is DownloadAction.Cancel or DownloadAction.Remove ||
                    action == DownloadAction.Cancel && local.Phase != LocalArchiveInstallPhase.Ready))
                return false;
            if (job.ItchCommitStarted && action is DownloadAction.Cancel or DownloadAction.DiscardRepair or DownloadAction.Remove)
                return false;
            if ((job.GogPlan is { Version: 2, HasStarted: true } || job.GogPlan?.Local != null) &&
                action is DownloadAction.Retry or DownloadAction.Repair)
                return false;
            if (_active is { } active && active.Id == id)
            {
                if (active.Installing || action is not (DownloadAction.Pause or DownloadAction.Cancel))
                    return false;
                if (active.InterruptedJob is { } pending &&
                    (pending.State != DownloadState.Paused || action != DownloadAction.Cancel))
                    return false;
                var interrupted = action == DownloadAction.Pause
                    ? job with { State = DownloadState.Paused,
                        Reason = job.RepairRequested ? DownloadReason.InstallInterrupted : DownloadReason.None }
                    : CancelJob(job);
                var previousInterruption = active.InterruptedJob;
                active.InterruptedJob = interrupted;
                if (Update(interrupted))
                    return true;
                active.InterruptedJob = previousInterruption;
                return false;
            }

            if (action == DownloadAction.Retry)
            {
                var target = GogArchiveTarget.Capture(_settings);
                if (NeedsArchiveRetryApproval(job, target))
                {
                    if (job.ArchiveDownload != null || !target.IsValid || archiveApproval != (job, target))
                        return false;
                    job = job with { ArchiveTarget = target, ArchiveInstallConsent = null, ArchiveImportedCleanupConsent = null,
                        OriginalScope = null, PreparedOriginals = null, PreparedDlcs = null };
                }
                else if (archiveApproval != null)
                    return false;
            }

            var next = new List<DownloadJob>(_jobs);
            switch (action)
            {
                case DownloadAction.Earlier when index > 0:
                    (next[index - 1], next[index]) = (next[index], next[index - 1]);
                    break;
                case DownloadAction.Later when index + 1 < next.Count:
                    (next[index + 1], next[index]) = (next[index], next[index + 1]);
                    break;
                case DownloadAction.Remove when CanRemoveHistory(job):
                case DownloadAction.DiscardRepair when job.State == DownloadState.RepairRequired:
                    next.RemoveAt(index);
                    break;
                case DownloadAction.Pause when IsWaiting(job.State):
                    next[index] = job with { State = DownloadState.Paused,
                        Reason = job.RepairRequested ? DownloadReason.InstallInterrupted : DownloadReason.None };
                    break;
                case DownloadAction.Cancel when IsWaiting(job.State) ||
                    job.State is DownloadState.Paused or DownloadState.InstallationPending or DownloadState.Failed:
                    next[index] = CancelJob(job);
                    break;
                case DownloadAction.Repair when job.State == DownloadState.RepairRequired && !_queuePaused && !GameplayPauseApplies &&
                    job.GogPlan is not { Version: 2, HasStarted: true }:
                    next[index] = job with { State = DownloadState.Queued, Reason = DownloadReason.None,
                        Automatic = false, OverrideWindow = true, InstallRequested = true, RepairRequested = true };
                    break;
                case DownloadAction.Start when IsWaiting(job.State) || job.State == DownloadState.Paused:
                    next[index] = job with { State = DownloadState.Queued, Reason = DownloadReason.None,
                        Automatic = false, OverrideWindow = true };
                    break;
                case DownloadAction.Retry when job is { Store: DownloadStore.Gog, Kind: DownloadKind.Update,
                    State: DownloadState.Failed, Reason: DownloadReason.SharedInstallDirectory or DownloadReason.UnsafeDirectory }:
                    next[index] = job with { State = DownloadState.Queued, Reason = DownloadReason.None, Automatic = false };
                    break;
                case DownloadAction.Retry when job is { Store: DownloadStore.Itch, State: DownloadState.Cancelled }:
                    // A final cancellation owns the old staging directory until cleanup completes.
                    next[index] = job with { Id = Guid.NewGuid(), Itch = job.Itch! with { SharedStagingOnly = true },
                        State = DownloadState.Queued, Reason = DownloadReason.None };
                    break;
                case DownloadAction.Retry when job.Reason is DownloadReason.GogPreparedSourceUnavailable or
                    DownloadReason.GogPreparedScopeChanged or DownloadReason.GogPreparationRequired:
                    next[index] = job with { State = DownloadState.Queued, Reason = DownloadReason.None,
                        InstallRequested = job.Kind == DownloadKind.OfflineInstaller, OverrideWindow = false, RepairRequested = false,
                        PayloadReady = job.GogPlan is { Version: 2 }, GogPlan = job.GogPlan is { Version: 2 } ? job.GogPlan : null,
                        PreparedOriginals = null, PreparedDlcs = null };
                    break;
                case DownloadAction.Resume when job.State == DownloadState.Paused && job.Reason != DownloadReason.Excluded:
                case DownloadAction.Retry when job.State == DownloadState.Failed || IsWaiting(job.State) ||
                    CanRetryCancelledInstaller(job):
                    next[index] = job with { State = DownloadState.Queued, Reason = DownloadReason.None };
                    break;
                default:
                    return false;
            }

            if (!Save(next))
                return false;
            _blockedUntil.Remove(id);
            return true;
        }
    }

    internal bool RequestInstallation(Guid id, IReadOnlyCollection<string>? reapplyProducts = null)
    {
        DownloadJob job;
        DownloadSettings settings;
        lock (_gate)
        {
            if (_stopping || _persistenceFailed || GameplayPauseApplies || _active?.Id == id ||
                _jobs.Find(j => j.Id == id) is not { } selected || !CanRequestInstallation(selected, _queuePaused))
                return false;
            job = selected;
            settings = _settings;
        }

        var prepared = !job.PublicationBased && job.State == DownloadState.InstallationPending && HasPreparedGogInstaller(job)
            ? GogArchiveManifestStore.CapturePreparedInstallation(settings, job, reapplyProducts ?? []) : default;
        lock (_gate)
        {
            if (_stopping || _persistenceFailed || GameplayPauseApplies || _active?.Id == id || _settings != settings ||
                !_jobs.Contains(job) || !CanRequestInstallation(job, _queuePaused))
                return false;
            if (!Update(job with { State = DownloadState.Queued, Reason = DownloadReason.None,
                PreparedOriginals = prepared.Base, PreparedDlcs = prepared.Dlcs, Automatic = false, OverrideWindow = true, InstallRequested = true,
                ArchiveInstallApplied = false, PublishedArchiveGeneration = null, InstalledArchiveGeneration = null }))
                return false;
            _blockedUntil.Remove(id);
            return true;
        }
    }

    // Calling this method also prevents an in-flight preflight from entering the critical phase.
    internal Task StopAsync()
    {
        lock (_gate)
        {
            _stopping = true;
            Notify();
            return _worker;
        }
    }

    internal void Release()
    {
        lock (_gate)
        {
            if (_worker.IsCompleted)
            {
                _store.Dispose();
                _loaded = false;
            }
        }
    }

    // A first start can see new individual approvals only under the policy already confirmed at enqueue.
    private static DownloadJob CaptureFirstStart(DownloadJob job, DownloadSettings settings)
    {
        if (!job.AwaitingFirstStart || job.PublicationBased) return job;
        var consent = job.ArchiveFirstStartConsent ?? job.ArchiveDownload?.CleanupConsent ?? job.ArchiveInstallConsent;
        job = job with { AwaitingFirstStart = false, ArchiveFirstStartConsent = null };
        if (job.StoreGameId is not { } product || job.ArchiveTarget != GogArchiveTarget.Capture(settings) ||
            GogArchiveInstallAuthorization.Capture(settings, job.Id) is not { } auth || auth.Consent != consent) return job;
        var scope = GogArchiveManifestStore.CaptureOriginalScope(settings, job.Id, [product]);
        if (scope == null) return job;
        if (job.ArchiveDownload is not { } plan)
            return job with { OriginalScope = scope };
        var variant = scope.For(product, new(plan.Platform, plan.Language, plan.GroupId));
        if (variant == null) return job;
        return job with { ArchiveDownload = plan with { CleanupConsent = auth.Consent,
            OriginalScope = variant with
            {
                OriginalsOnly = plan.Reason == GogArchiveDownloadReason.ManualVariantUpdate || plan.CleanupConsent != auth.Consent
            } } };
    }

    private async Task RunAsync()
    {
        try
        {
            while (true)
            {
                DownloadJob? next = null;
                DownloadJob[]? completed = null;
                IReadOnlyList<DownloadJob>? itchCleanup = null;
                GogQueuedStagingRelease? gogStaging = null;
                GogArchiveLibraryCompletion[] installs = [];
                DownloadSettings settings;
                TimeSpan? wait = null;
                var probeVolume = false;
                lock (_gate)
                {
                    if (_stopping || _persistenceFailed)
                        return;
                    settings = _settings;
                    var archiveTarget = GogArchiveTarget.Capture(settings);
                    if (_archiveCleanupRequested && !_queuePaused && archiveTarget.IsConfirmed &&
                        (settings.ConfirmedGogCleanupConsent != null ||
                         _pendingArchiveJobs.Any(job => job.ArchiveTarget == archiveTarget) ||
                         _pendingArchiveInstalls.Any(proof => proof.Published && proof.Archive.Target == archiveTarget)))
                    {
                        var now = _time.GetUtcNow();
                        if (_archiveRetryAt <= now)
                        {
                            probeVolume = _probeArchiveVolume;
                            completed = _pendingArchiveJobs.Where(job => job.ArchiveTarget == archiveTarget).ToArray();
                            installs = _pendingArchiveInstalls.Where(proof => proof.Published && proof.Archive.Target == archiveTarget).ToArray();
                            if (_gogStagingTransfer != null)
                                gogStaging = _pendingGogStaging.FirstOrDefault(release => IsGogStagingReady(release, ref wait) &&
                                    (completed.Any(job => job.Id == release.JobId) ||
                                     installs.Any(proof => release.Archive?.RelativeReceipt is { } path &&
                                         Path.GetFileName(path) == GogArchivePackageReceipt.Prefix + proof.Archive.Generation + ".json")));
                            if (gogStaging == null)
                                _archiveCleanupRequested = false;
                            else
                                completed = null;
                        }
                        else
                            wait = _archiveRetryAt - now;
                    }
                    if (completed == null && gogStaging == null && _itchDataRoot != null && _pendingItchCleanup.Count != 0)
                    {
                        var now = _time.GetUtcNow();
                        if (_itchCleanupRetryAt <= now)
                            itchCleanup = _pendingItchCleanup;
                        else
                            wait = Earlier(wait, _itchCleanupRetryAt - now);
                    }
                    if (completed == null && gogStaging == null && itchCleanup == null)
                    {
                        if (_gogStagingTransfer != null)
                            gogStaging = _pendingGogStaging.FirstOrDefault(release => IsGogStagingReady(release, ref wait));
                        if (gogStaging == null)
                        {
                            var selected = SelectJob(settings);
                            next = selected.Item1;
                            wait = Earlier(wait, selected.Item2);
                        }
                    }
                }

                if (completed != null)
                    await ProcessArchiveCompletionsAsync(settings, completed, installs, probeVolume).ConfigureAwait(false);
                else if (itchCleanup != null)
                    ProcessItchCleanup(itchCleanup);
                else if (gogStaging != null)
                {
                    var released = false;
                    await _gogStagingTransfer!(() => released = ProcessGogStaging(gogStaging)).ConfigureAwait(false);
                    if (released && _archiveRetirement != null &&
                        (gogStaging.Archive?.Target ?? gogStaging.AwaitingArchive) == GogArchiveTarget.Capture(settings))
                        await _archiveRetirement(settings, [gogStaging.GameId], () => CanRunArchiveHandoff(settings)).ConfigureAwait(false);
                }
                else if (next == null)
                    await WaitForWakeAsync(wait).ConfigureAwait(false);
                else
                {
                    var started = CaptureFirstStart(next, settings);
                    lock (_gate)
                    {
                        if (_stopping || _persistenceFailed) return;
                        if (_settings != settings || SelectJob(settings).Item1 != next) continue;
                        if (next.AwaitingFirstStart && started.ArchiveDownload is { } plan &&
                            (next.CombinedInstallation ?? plan.CleanupInstallation) is { } partner)
                        {
                            var installation = _jobs.FirstOrDefault(j => j.Id == partner && j.ArchiveInstallConsent == plan.CleanupConsent);
                            var common = CommonOriginals(plan.OriginalScope, installation?.OriginalScope);
                            started = started with { CombinedInstallation = null, ArchiveDownload = common == null
                                ? next.ArchiveDownload : plan with { OriginalScope = common, CleanupInstallation = partner } };
                        }
                        if (!Update(started with { State = DownloadState.Downloading, Reason = DownloadReason.None })) return;
                        _active = new ActiveJob(started);
                    }
                    await RunJobAsync(started, settings).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
                FailPersistence(ex);
        }
    }

    private bool CanReleaseGogStaging(GogQueuedStagingRelease release) =>
        (release.Direct == null || release.Direct.Published && !_exclusiveInstallAccess && _gogArchiveRetries.Count == 0) &&
        (release.AwaitingArchive == null || release.AwaitingArchive == GogArchiveTarget.Capture(_settings)) &&
        (release.Archive == null || release.Archive.Target == GogArchiveTarget.Capture(_settings)) &&
        !_jobs.Any(release.IsStillNeededBy);

    private bool IsGogStagingReady(GogQueuedStagingRelease release, ref TimeSpan? wait)
    {
        if (!CanReleaseGogStaging(release))
            return false;
        if (!_gogStagingLeaseRetry.TryGetValue(release.Path, out var retry))
            return true;
        if (retry.RetryAt == null)
            return false;
        if (retry.RetryAt.Value - _time.GetUtcNow() is { Ticks: > 0 } delay)
        {
            wait = Earlier(wait, delay);
            return false;
        }
        return true;
    }

    private bool ProcessGogStaging(GogQueuedStagingRelease release)
    {
        lock (_gate)
        {
            if (_stopping || _persistenceFailed || !CanReleaseGogStaging(release))
                return false;
            if (!_pendingGogStaging.Contains(release))
                return false;
            if (release.AwaitingArchive != null)
            {
                try
                {
                    if (release.ConfirmArchive(_settings) is { } confirmed)
                    {
                        if (!Checkpoint(confirmed))
                        {
                            _gogStagingLeaseRetry[release.Path] = (1, null);
                            return false;
                        }
                    }
                }
                catch (GogArchiveVolumeException)
                {
                    _gogStagingLeaseRetry[release.Path] = (0, _time.GetUtcNow() + WindowRecheckInterval);
                    return false;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // The archive is not yet provably published. Keep this release for the next handoff.
                }
            }
            var result = release.Remove(_settings, directory => Checkpoint(release with { RemovalDirectory = directory }));

            bool Checkpoint(GogQueuedStagingRelease started)
            {
                var checkpoint = _pendingGogStaging.Select(entry => entry == release ? started : entry).ToArray();
                if (!Persist(_jobs, _queuePaused, gogStaging: checkpoint))
                    return false;
                _pendingGogStaging = checkpoint;
                release = started;
                return true;
            }
            if (result.Status == GogStagingCleanupStatus.Deferred)
            {
                var attempts = _gogStagingLeaseRetry.GetValueOrDefault(release.Path).Attempts;
                // Keep the durable release after a bounded burst. A new archive cleanup request
                // or restart can try it again, including after the history row has been removed.
                _gogStagingLeaseRetry[release.Path] = (attempts + 1, attempts < ArchiveLeaseRetries.Length
                    ? _time.GetUtcNow() + ArchiveLeaseRetries[attempts] : null);
                return false;
            }
            var protectedStaging = result.Status is not (GogStagingCleanupStatus.Removed or GogStagingCleanupStatus.Missing);
            if (protectedStaging)
            {
                var attempts = _gogStagingLeaseRetry.GetValueOrDefault(release.Path).Attempts;
                _gogStagingLeaseRetry[release.Path] = (attempts + 1,
                    result.Protection == GogStagingProtection.ArchiveUnavailable ? _time.GetUtcNow() + WindowRecheckInterval :
                    result.Protection == GogStagingProtection.Io && attempts < ArchiveLeaseRetries.Length
                        ? _time.GetUtcNow() + ArchiveLeaseRetries[attempts] : null);
            }
            else
                _gogStagingLeaseRetry.Remove(release.Path);
            var pending = protectedStaging ? _pendingGogStaging : _pendingGogStaging.Where(entry => entry != release).ToArray();
            var jobs = _jobs.Select(job => job.Id == release.JobId && job.Revision == release.Revision &&
                job.GogRecoveryAttempt == release.Attempt ? job with
                {
                    GogStagingCleanupProtected = protectedStaging,
                    GogStagingProtection = result.Protection == GogStagingProtection.None && protectedStaging
                        ? GogStagingProtection.DownloadFilesUnconfirmed : result.Protection,
                    GogArchivePendingAfterInstall = job.GogArchivePendingAfterInstall &&
                        (protectedStaging || release.Archive == null || job.State != DownloadState.Completed || job.Reason != DownloadReason.None),
                    GogArchiveRetry = !protectedStaging && release.Archive != null && job is { State: DownloadState.Completed, Reason: DownloadReason.None } &&
                        (job.GogArchivePendingAfterInstall || job.GogArchiveRetry != GogArchiveRetryStatus.None)
                        ? GogArchiveRetryStatus.Confirmed
                        : protectedStaging && job.GogArchiveRetry == GogArchiveRetryStatus.Confirmed
                            ? GogArchiveRetryStatus.StagingProtected : job.GogArchiveRetry
                } : job).ToList();
            if (Persist(jobs, _queuePaused, gogStaging: pending))
            {
                _pendingGogStaging = pending;
                if (!protectedStaging && _archiveCleanupDeferred) ScheduleArchiveCleanup();
                SetJobs(jobs);
                PublishChanged();
                return !protectedStaging;
            }
            return false;
        }
    }

    private void ProcessItchCleanup(IReadOnlyList<DownloadJob> jobs)
    {
        var released = new HashSet<Guid>();
        foreach (var job in jobs)
        {
            lock (_gate)
            {
                if (_stopping || _persistenceFailed)
                    break;
            }
            try
            {
                new ItchInstallation(_itchDataRoot!, job).ReleaseStaging();
                released.Add(job.Id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
            {
                Report("Itch.StagingCleanupDeferred", exception, job);
            }
        }
        lock (_gate)
        {
            var remaining = _pendingItchCleanup.Where(job => !released.Contains(job.Id)).ToArray();
            if (released.Count != 0 && Persist(_jobs, _queuePaused, itchCleanup: remaining))
                _pendingItchCleanup = remaining;
            if (_pendingItchCleanup.All(job => jobs.Contains(job)))
                _itchCleanupRetryAt = _time.GetUtcNow() + BlockedRetryDelay;
        }
    }

    private async Task ProcessArchiveCompletionsAsync(DownloadSettings settings, DownloadJob[] completed,
        GogArchiveLibraryCompletion[] installations, bool probeVolume)
    {
        Action<GogStagingReceiptWrite>? stagingReceiptReplacing;
        lock (_gate)
            stagingReceiptReplacing = _pendingGogStaging.Any(release => release.Archive?.RelativeReceipt != null)
                ? write => PrepareGogStagingReceipt(settings, write) : null;
        var run = probeVolume && !IsArchivePresent(settings)
            ? new GogArchiveCompletionRun(GogArchiveCleanupRun.VolumeUnavailable, [], [])
            : await _archiveHandoff!(settings, completed, installations, () => CanRunArchiveHandoff(settings),
                stagingReceiptReplacing).ConfigureAwait(false);
        DownloadJob[] recover;
        lock (_gate)
            recover = _jobs.Where(job => job is { State: DownloadState.Completed, Reason: DownloadReason.None,
                PendingInstallation: null, GogArchivePendingAfterInstall: true } && run.Jobs.Contains(ArchiveCompletionJob(job))).ToArray();
        var recoveredReleases = recover.ToDictionary(job => job.Id,
            job => new GogArchiveManifestStore().RecoverCompletedStagingRelease(settings, job, default));
        string[] retiredProducts = [];
        lock (_gate)
        {
            if (run.Jobs.Count != 0 || run.Installations.Count != 0)
            {
                // An outstanding combined download can still publish an installation
                // operation for an otherwise generation-less installation proof.
                var acknowledged = run.Jobs.Where(job => !job.HasArchiveInstallCompletion ||
                    job.InstalledArchiveGeneration != null || !_jobs.Any(other => !IsHistory(other.State) &&
                        (other.CombinedInstallation == job.Id || other.ArchiveDownload?.CleanupInstallation == job.Id))).ToArray();
                var remaining = _pendingArchiveJobs.Except(acknowledged).ToArray();
                var pendingInstalls = _pendingArchiveInstalls.Except(run.Installations).ToArray();
                var releases = _pendingGogStaging;
                var next = _jobs.ToList();
                for (var index = 0; index < next.Count; index++)
                {
                    var job = next[index];
                    if (!recover.Contains(job) || !acknowledged.Contains(ArchiveCompletionJob(job)))
                        continue;
                    var release = recoveredReleases.GetValueOrDefault(job.Id);
                    var updated = MergeStagingRelease(releases, release);
                    if (updated == null)
                        continue;
                    releases = updated;
                    next[index] = job with { GogArchivePendingAfterInstall = false,
                        GogArchiveRetry = release != null || GogInstallerArchive.GetKnownStagingDirectory(job) is not { } stage || !Directory.Exists(stage)
                            ? GogArchiveRetryStatus.Confirmed : GogArchiveRetryStatus.StagingProtected };
                }
                if ((acknowledged.Length != 0 || run.Installations.Count != 0) &&
                    Persist(next, _queuePaused, remaining, pendingInstalls, gogStaging: releases))
                {
                    _pendingArchiveJobs = remaining;
                    _pendingArchiveInstalls = pendingInstalls;
                    _pendingGogStaging = releases;
                    SetJobs(next);
                    PublishChanged();
                    retiredProducts = acknowledged.Select(job => job.StoreGameId).OfType<string>()
                        .Concat(run.Installations.Select(proof => proof.Archive.ProductId)).Distinct(StringComparer.Ordinal).ToArray();
                }
            }
            if (settings == _settings) _archiveCleanupDeferred = run.Status == GogArchiveCleanupRun.Busy;
            if (!_archiveCleanupRequested && settings == _settings)
            {
                _probeArchiveVolume = run.Status == GogArchiveCleanupRun.VolumeUnavailable;
                if (_probeArchiveVolume || run.Status == GogArchiveCleanupRun.Busy && _archiveLeaseAttempts < ArchiveLeaseRetries.Length)
                {
                    _archiveCleanupRequested = true;
                    _archiveRetryAt = _time.GetUtcNow() + (_probeArchiveVolume ? WindowRecheckInterval :
                        ArchiveLeaseRetries[_archiveLeaseAttempts++]);
                }
            }
        }
        if (_archiveRetirement != null && retiredProducts.Length != 0 && run.Status == GogArchiveCleanupRun.Finished)
            await _archiveRetirement(settings, retiredProducts, () => CanRunArchiveHandoff(settings)).ConfigureAwait(false);
    }

    internal void PrepareGogStagingReceipt(GogStagingReceiptWrite write)
    {
        lock (_gate)
            if (_pendingGogStaging.Any(release => release.Archive is { } archive &&
                archive.Target == write.Target && archive.RelativeReceipt == write.RelativePath))
                PrepareGogStagingReceipt(_settings, write, handoff: false);
    }

    private void PrepareGogStagingReceipt(DownloadSettings settings, GogStagingReceiptWrite write, bool handoff = true)
    {
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed || handoff && !CanRunArchiveHandoff(settings) ||
                write.Target != GogArchiveTarget.Capture(_settings))
                throw new IOException("The GOG archive completion is no longer current.");

            var pending = _pendingGogStaging.ToArray();
            GogStagingReceiptReplacement? next = null;
            for (var index = 0; index < pending.Length; index++)
            {
                var release = pending[index];
                if (release.Archive is not { } archive || archive.Target != write.Target || archive.RelativeReceipt != write.RelativePath)
                    continue;
                if (archive.Directory.MountId != write.Previous.Identity.MountId)
                {
                    try
                    {
                        var rebound = archive.Open(settings, release.Revision, release.PayloadRevision);
                        archive = archive with { Directory = rebound.Directory, Files = rebound.Files,
                            Receipt = rebound.Receipt, Replacement = rebound.Replacement };
                    }
                    catch (IOException) { continue; }
                }
                if (archive.Receipt != write.Previous)
                {
                    // A previously prepared rename may have completed before a restart. Only promote
                    // that exact, durable receipt to the baseline for another metadata-only write.
                    if (archive.Replacement is not { } replacement || !replacement.Matches(write.Previous))
                        continue;
                    try
                    {
                        new GogArchiveManifestStore().ConfirmStagingReceipt(write.Directory, Path.GetFileName(write.RelativePath),
                            write.Previous, replacement);
                    }
                    catch (GogStagingArchiveChanged) { continue; }
                }
                next ??= new(write.Prepared, Convert.ToHexString(SHA256.HashData(write.Bytes)));
                pending[index] = release with { Archive = archive with { Receipt = write.Previous, Replacement = next } };
            }
            if (next == null)
                return;
            if (!Persist(_jobs, _queuePaused, gogStaging: pending))
                throw new IOException("The GOG staging receipt update could not be saved.");
            _pendingGogStaging = pending;
        }
    }

    private static bool IsArchivePresent(DownloadSettings settings)
    {
        try
        {
            var volume = GogArchiveVolume.Validate(settings);
            return volume.ArchiveId != null && (settings.ConfirmedGogCleanupConsent == null || volume.HasCleanupConsent(settings));
        }
        catch (GogArchiveVolumeException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private (DownloadJob?, TimeSpan?) SelectJob(DownloadSettings settings)
    {
        if (_exclusiveInstallAccess || GameplayPauseApplies)
            return (null, null);

        var now = _time.GetUtcNow();
        var zone = GetScheduleTimeZone(settings);
        var allowed = DownloadSchedule.IsAllowed(settings, TimeZoneInfo.ConvertTime(now, zone));
        TimeSpan? wait = null;
        var waitingForWindow = new HashSet<Guid>();
        var hasWindowBlockedJobs = false;
        foreach (var job in _jobs)
        {
            if (!IsWaiting(job.State) || _queuePaused && !CanRunDuringQueuePause(job) ||
                job.Automatic && settings.AutomaticUpdates == AutomaticUpdateMode.Disabled)
                continue;
            if ((job.Itch?.Replacement != null || job.LocalArchive?.Additional == true) &&
                job.State == DownloadState.WaitingForGame && IsPlayingLocked(job.ItemId))
                continue;
            var retry = job.RetryAt ?? _blockedUntil.GetValueOrDefault(job.Id);
            if (retry > now)
            {
                wait = Earlier(wait, retry - now);
                if (!allowed && !job.OverrideWindow && !CanRunDuringQueuePause(job))
                    hasWindowBlockedJobs = true;
                continue;
            }
            if (allowed || job.OverrideWindow || CanRunDuringQueuePause(job))
                return (job, null);

            hasWindowBlockedJobs = true;
            if (job.State != DownloadState.WaitingForWindow)
                waitingForWindow.Add(job.Id);
        }

        if (waitingForWindow.Count > 0)
        {
            Save(_jobs.Select(job => waitingForWindow.Contains(job.Id)
                ? job with
                {
                    State = DownloadState.WaitingForWindow,
                    Reason = job.Reason == DownloadReason.GogPayloadChanged ? job.Reason : DownloadReason.None
                }
                : job).ToList());
        }
        if (hasWindowBlockedJobs)
            wait = Earlier(wait, GetWindowWait(settings, now, zone));
        return (null, wait);
    }

    private async Task RunJobAsync(DownloadJob job, DownloadSettings settings)
    {
        using var cancellation = new CancellationTokenSource();
        var active = _active!;
        var mayInstall = job.Kind == DownloadKind.Installation || job.InstallRequested || job.Itch?.Replacement != null ||
                         job.Automatic && settings.AutomaticUpdates == AutomaticUpdateMode.DownloadAndInstall;
        var execution = new DownloadExecution(job, settings, mayInstall,
            progress => ReportProgress(active, progress), () => BeginInstallation(active, job, cancellation.Token),
            QueueManagesGogStaging: _gogStagingTransfer != null,
            BeginPreparedGogInstallation: plan => BeginInstallation(active, job, cancellation.Token, plan),
            MarkPreparedGogStarted: () => MarkPreparedGogStarted(active),
            CheckpointGogPlan: plan => CheckpointGogPlan(active, plan),
            CheckpointGogComponent: (product, state, receipt, release, problem, attempt) =>
                CheckpointGogComponent(active, product, state, receipt, release, problem, attempt),
            ConfirmGogInstallMode: (clean, keep) => ConfirmGogInstallMode(active, clean, keep),
            CheckpointGogStaging: _gogStagingTransfer == null ? null : release => CheckpointGogStaging(active, release));
        bool stoppedBeforeExecution;
        lock (_gate)
        {
            InterruptForGameplay();
            stoppedBeforeExecution = active.StopForGameplay;
        }
        var work = stoppedBeforeExecution
            ? Task.FromResult(new DownloadOutcome(DownloadState.Queued))
            : ExecuteAsync(execution, cancellation.Token);
        while (!work.IsCompleted)
        {
            TimeSpan? wait = null;
            var interrupt = false;
            lock (_gate)
            {
                if (!active.Installing)
                {
                    var state = active.InterruptedJob?.State;
                    if (state == null && (_queuePaused && !CanRunDuringQueuePause(job) || _stopping || _persistenceFailed || job.Automatic &&
                        _settings.AutomaticUpdates == AutomaticUpdateMode.Disabled))
                        state = DownloadState.Queued;
                    if (state == null && !job.OverrideWindow && !CanRunDuringQueuePause(job) && !IsWindowOpen(_settings))
                        state = DownloadState.WaitingForWindow;
                    if (state != null)
                    {
                        if (active.InterruptedJob == null)
                        {
                            active.InterruptedJob = _jobs.First(entry => entry.Id == job.Id) with
                                { State = state.Value, Reason = DownloadReason.None };
                            PublishChanged();
                        }
                        interrupt = true;
                    }
                    else if (!active.StopForGameplay && !job.OverrideWindow && !CanRunDuringQueuePause(job))
                    {
                        wait = GetWindowWait(_settings, _time.GetUtcNow(), GetScheduleTimeZone(_settings));
                    }
                    interrupt |= active.StopForGameplay;
                }
            }
            if (interrupt)
            {
                await cancellation.CancelAsync().ConfigureAwait(false);
                break;
            }
            await WaitForWakeAsync(wait, work).ConfigureAwait(false);
        }

        var outcome = await work.ConfigureAwait(false);
        lock (_gate)
        {
            _active = null;
            if (_archiveCleanupDeferred) ScheduleArchiveCleanup();
            // A completed transfer still publishes its result when pausing races with completion.
            var installationDeferred = active.InstallationDeferredForGameplay && outcome.State == DownloadState.InstallationPending;
            var current = _jobs.First(entry => entry.Id == job.Id);
            var finished = active.InterruptedJob ?? ((job.LocalArchive != null || job.Store == DownloadStore.Gog &&
                (active.Installing || current.GogPlan is { IsCheckpointed: true }) ? current : job) with
            {
                State = installationDeferred ? DownloadState.Queued : outcome.State,
                Reason = installationDeferred ? DownloadReason.None : outcome.Reason
            });
            finished = ApplyAutomaticUpdateExclusion(ApplyDownloadPayload(finished, outcome));
            finished = finished with { RetryAt = outcome.RetryAt };
            if (job.Store == DownloadStore.Gog && active.Installing && outcome.GogArchivePendingAfterInstall is { } archivePending)
                finished = finished with { GogArchivePendingAfterInstall = archivePending };
            if (job.Store == DownloadStore.Gog && outcome.GogStagingCleanupProtected is { } stagingProtected)
                finished = finished with { GogStagingCleanupProtected = stagingProtected };
            if (job.Store == DownloadStore.Gog && outcome.GogRecoveryAttempt is { } recoveryAttempt)
                finished = finished with { GogRecoveryAttempt = recoveryAttempt };

            if (finished.LocalArchive is { Phase: LocalArchiveInstallPhase.Started } local)
                finished = RestoreRepair(finished with { LocalArchive = local with { Phase = LocalArchiveInstallPhase.Uncertain },
                    Reason = local.Additional && finished.Reason == DownloadReason.LocalSourceChanged
                        ? finished.Reason : DownloadReason.LocalInstallationUncertain });
            if (finished.LocalArchive is { Additional: true, Phase: LocalArchiveInstallPhase.Applied })
                finished = finished with { State = DownloadState.Completed, InstallRequested = false, OverrideWindow = false,
                    Reason = current.Reason };
            else if (finished.LocalArchive is { } localPlan && !installationDeferred &&
                finished.State is DownloadState.RepairRequired or DownloadState.Failed or DownloadState.InstallationPending or DownloadState.Completed)
            {
                var reason = localPlan.Phase == LocalArchiveInstallPhase.SavePending && finished.Reason != DownloadReason.LocalTargetChanged
                    ? DownloadReason.SavePending : finished.Reason;
                finished = RestoreRepair(finished with { Reason = reason });
            }

            if (finished.GogPlan is { IsCheckpointed: true } family && (family.Local != null || family.HasStarted || family.StopAfterCurrent ||
                family.Decision != GogInstallDecision.None))
                finished = SettleGogFamilyExecution(finished, family, outcome, installationDeferred, active.InterruptedJob != null);
            else if (outcome is { State: DownloadState.Completed, Installation: { } applied } && active.Installing &&
                active.InterruptedJob == null && applied.ItemId == job.ItemId && applied.Store == job.Store &&
                (job.StoreGameId == null || job.StoreGameId == applied.StoreGameId) &&
                (job.Platform == null || job.Platform == applied.Platform))
            {
                finished = ReconcileInstallation(finished, applied, outcome.Reason != DownloadReason.SavePending);
            }
            else if (active.InstalledVersion is { } installation && finished.State != DownloadState.Cancelled &&
                (!outcome.RedownloadRequired || installation.Version.ConfirmsRepair && job.RepairRequested) &&
                CanReconcileInstallation(finished with { State = job.State }, installation.Version))
                finished = ReconcileInstallation(finished, installation.Version, installation.LibrarySaved);
            else if (job.RepairRequested)
            {
                if (finished.State == DownloadState.Completed && active.Installing)
                {
                    finished = finished with { RepairRequested = false, InstallRequested = false, OverrideWindow = false };
                }
                else if (active.InterruptedJob?.State != DownloadState.Paused)
                {
                    finished = RestoreRepair(finished);
                }
            }
            else if (finished is { State: DownloadState.InstallationPending, InstallRequested: true })
            {
                finished = RestorePendingInstallation(finished);
            }
            if (finished is { GogPlan: { Base.State: GogInstallComponentState.Started } failedPlan, State: DownloadState.RepairRequired })
                finished = finished with { GogPlan = failedPlan with { Base = failedPlan.Base with { State = GogInstallComponentState.Failed } } };
            else if (active.Installing && finished is { GogPlan: { Base.State: GogInstallComponentState.Started } appliedPlan,
                    State: DownloadState.Completed, Reason: DownloadReason.None })
                finished = finished with { InstallRequested = false, OverrideWindow = false,
                    GogPlan = appliedPlan with { Base = appliedPlan.Base with { State = GogInstallComponentState.Applied } } };
            if (finished.PreparedOriginals != null &&
                (finished.State == DownloadState.Completed && (active.InterruptedJob != null || !active.Installing ||
                    outcome.Installation?.PreparedOriginalOperation != finished.PreparedOriginals.Scope.Operation) ||
                 finished.State != DownloadState.Completed && (!finished.InstallRequested ||
                    finished.State is DownloadState.Failed or DownloadState.Cancelled or DownloadState.RepairRequired)))
                finished = finished with { PreparedOriginals = null };
            if (finished.PreparedDlcs != null && finished.GogPlan is not { Version: 2, HasStarted: true } && (!finished.InstallRequested ||
                finished.State is DownloadState.Completed or DownloadState.Failed or DownloadState.Cancelled or DownloadState.RepairRequired))
                finished = finished with { PreparedDlcs = null };
            if (job.Itch?.Replacement != null)
                finished = finished with { ItchCommitStarted = finished.State != DownloadState.Completed &&
                    (job.ItchCommitStarted || active.Installing && outcome.Reason is DownloadReason.ItchCommitPending or DownloadReason.InstallInterrupted) };

            if (finished.State is DownloadState.WaitingForSpace or DownloadState.WaitingForGame)
                _blockedUntil[job.Id] = _time.GetUtcNow() + BlockedRetryDelay;
            else
                _blockedUntil.Remove(job.Id);

            if (finished is { State: DownloadState.Completed, Kind: DownloadKind.OfflineInstaller } &&
                (finished.ArchiveDownload != null || finished.OriginalScope != null) &&
                active.InterruptedJob == null && outcome.State == DownloadState.Completed)
                finished = finished with { PublishedArchiveGeneration = outcome.PublishedArchiveGeneration };
            finished = ConfirmPendingInstallation(finished);
            var stagingRelease = active.InterruptedJob == null && outcome.GogStagingRelease is { IsValid: true } release &&
                finished.Store == DownloadStore.Gog && finished.Id == release.JobId &&
                finished.StoreGameId == release.GameId && finished.Platform == release.Platform &&
                finished.Revision == release.Revision && finished.PayloadRevision == release.PayloadRevision &&
                finished.GogRecoveryAttempt == release.Attempt &&
                (finished.PendingInstallation == null &&
                     (finished is { State: DownloadState.Completed, Reason: DownloadReason.None } ||
                      release.Archive != null && finished.State == DownloadState.InstallationPending) ||
                 finished is { State: DownloadState.Completed, Reason: DownloadReason.SavePending,
                     PendingInstallation: not null, GogPlan: not null } && release.IsStillNeededBy(finished))
                ? release : null;
            if (!Update(finished, stagingRelease) && !_persistenceFailed)
                FailPersistence(new GogQueueCapacityException());
            Notify();
        }
    }

    private DownloadJob ApplyDownloadPayload(DownloadJob job, DownloadOutcome outcome)
    {
        var revision = outcome.ResolvedRevision ?? (job.Kind == DownloadKind.Update
            ? outcome.PayloadRevision ?? job.Revision
            : job.Revision);
        var changed = revision != job.Revision;
        if (outcome.RedownloadRequired || (job.Store == DownloadStore.Gog && changed &&
            (!outcome.PayloadReady || outcome.PayloadRevision == null)))
        {
            _progress.Remove(job.Id);
            return job with
            {
                Revision = revision,
                PayloadReady = false,
                PayloadRevision = null,
                GogPlan = null,
                PreparedOriginals = null,
                PreparedDlcs = null,
                InstallRequested = job.RepairRequested && job.InstallRequested,
                OverrideWindow = job.RepairRequested && job.OverrideWindow
            };
        }

        if (outcome.PayloadUnavailable)
            _progress.Remove(job.Id);

        var payloadChanged = changed || outcome.PayloadUnavailable ||
            outcome.PayloadRevision != null && outcome.PayloadRevision != job.PayloadRevision;
        return job with
        {
            Revision = revision,
            StoreGameId = outcome.GogProduct ?? job.StoreGameId,
            Platform = outcome.GogPlatform ?? job.Platform,
            GogPlan = outcome.GogPlan ?? (payloadChanged ? null : job.GogPlan),
            PreparedOriginals = payloadChanged ? null : job.PreparedOriginals,
            PreparedDlcs = payloadChanged ? null : job.PreparedDlcs,
            PayloadRevision = outcome.PayloadRevision ?? (changed ? null : job.PayloadRevision),
            PayloadReady = !outcome.PayloadUnavailable && (outcome.PayloadReady || (!changed && job.PayloadReady))
        };
    }

    private async Task<DownloadOutcome> ExecuteAsync(DownloadExecution execution, CancellationToken token)
    {
        try
        {
            return await _execute!(execution, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new DownloadOutcome(DownloadState.Queued);
        }
        catch (Exception ex)
        {
            Report("Downloads.JobFailed", ex, execution.Job);
            return IsInstalling && execution.Job.Itch?.Replacement != null
                ? new DownloadOutcome(DownloadState.Failed, DownloadReason.ItchCommitPending)
                : IsInstalling
                ? new DownloadOutcome(DownloadState.RepairRequired, DownloadReason.InstallInterrupted)
                : new DownloadOutcome(DownloadState.Failed, ex is System.Net.Http.HttpRequestException or TimeoutException
                    ? DownloadReason.NetworkFailure : DownloadReason.OperationFailed);
        }
    }

    private bool BeginInstallation(ActiveJob active, DownloadJob job, CancellationToken token, GogPreparedInstallPlan? plan = null)
    {
        lock (_gate)
        {
            if (GameplayPauseApplies || active.StopForGameplay || (job.Itch?.Replacement != null || job.LocalArchive?.Additional == true) && IsPlayingLocked(job.ItemId))
            {
                active.InstallationDeferredForGameplay = true;
                return false;
            }
            if (_exclusiveInstallAccess || job.LocalArchive?.Additional != true && IsLocalAdditionalReserved(job.ItemId) ||
                _queuePaused && !CanRunDuringQueuePause(job) || _stopping || _persistenceFailed ||
                active.InterruptedJob != null || token.IsCancellationRequested ||
                _jobs.Find(current => current.Id == active.Id)?.GogPlan is { StopAfterCurrent: true } && job.GogPlan?.Decision != GogInstallDecision.Save ||
                active.InstalledVersion is { } installed && CanReconcileInstallation(job, installed.Version) ||
                job.Automatic && (_settings.AutomaticUpdates != AutomaticUpdateMode.DownloadAndInstall ||
                                  _automaticUpdateExclusions.Contains(job.ItemId)) ||
                job.Store is DownloadStore.Epic or DownloadStore.Itch && !job.OverrideWindow && !IsWindowOpen(_settings))
                return false;

            if (plan != null)
            {
                job = job with { GogPlan = plan, Platform = plan.Base.Platform, StoreGameId = plan.Base.Product };
                if (!plan.IsValidFor(job))
                    return false;
            }
            active.Installing = true;
            if (!Update(job with { State = DownloadState.Installing, Reason = DownloadReason.None,
                    ItchCommitStarted = job.Itch?.Replacement != null }))
            {
                active.Installing = false;
                return false;
            }
            Notify();
            return true;
        }
    }

    private bool MarkPreparedGogStarted(ActiveJob active)
    {
        lock (_gate)
        {
            if (_active != active || _persistenceFailed ||
                _jobs.Find(job => job.Id == active.Id) is not { State: DownloadState.Installing, GogPlan: { } plan } job)
                return false;
            return Update(job with { GogPlan = plan with
                { Base = plan.Base with { State = GogInstallComponentState.Started, Completion = null } } });
        }
    }

    private bool CheckpointGogPlan(ActiveJob active, GogPreparedInstallPlan plan)
    {
        lock (_gate)
        {
            if (_active != active || _persistenceFailed || _stopping || active.InterruptedJob != null ||
                _jobs.Find(job => job.Id == active.Id) is not { State: DownloadState.Downloading } job)
                return false;
            var next = job with { GogPlan = plan, StoreGameId = plan.Base.Product, Platform = plan.Base.Platform,
                Revision = plan.Base.Revision, PayloadRevision = plan.Base.Payload, PayloadReady = true,
                GogRecoveryAttempt = plan.Base.Staging?.Attempt ?? job.GogRecoveryAttempt };
            if (job.GogPlan is { StopAfterCurrent: true })
                return false;
            return plan.IsValidFor(next) && Update(next);
        }
    }

    private bool CheckpointGogStaging(ActiveJob active, GogQueuedStagingRelease release)
    {
        lock (_gate)
            return _active == active && !_persistenceFailed && release.JobId == active.Id &&
                release.IsValid && Save(_jobs.ToList(), stagingRelease: release);
    }

    private bool ConfirmGogInstallMode(ActiveJob active, bool clean, bool keepArchive)
    {
        lock (_gate)
        {
            if (_active != active || _persistenceFailed ||
                _jobs.Find(job => job.Id == active.Id) is not { State: DownloadState.Installing, GogPlan: { Version: 2 } plan } job)
                return false;
            return plan.Clean is { } recorded
                ? recorded == clean && (plan.KeepArchive == null || plan.KeepArchive == keepArchive)
                : Update(job with { GogPlan = plan with { Clean = clean, KeepArchive = keepArchive } });
        }
    }

    private bool CheckpointGogComponent(ActiveJob active, string product, GogInstallComponentState state,
        StoreInstallationReceipt? receipt, GogQueuedStagingRelease? release, GogInstallProblem problem, GogComponentAttempt? attempt)
    {
        lock (_gate)
        {
            if (_active != active || _persistenceFailed ||
                _jobs.Find(job => job.Id == active.Id) is not { State: DownloadState.Installing, GogPlan: { IsCheckpointed: true } plan } job ||
                plan.Components.FirstOrDefault(part => part.Product == product) is not { } component)
                return false;
            if (state == GogInstallComponentState.Failed && plan.StopAfterCurrent && component.State != GogInstallComponentState.Started ||
                state == GogInstallComponentState.Started && (plan.StopAfterCurrent ||
                component.State is not (GogInstallComponentState.Ready or GogInstallComponentState.Failed or GogInstallComponentState.Blocked) ||
                product != plan.Base.Product && (!plan.Base.IsSatisfied || plan.DependencyProblem(component) != GogInstallProblem.None)))
                return false;
            var changed = component with { State = state, Completion = receipt, Problem = problem,
                Operation = attempt?.Operation ?? component.Operation, Destination = attempt?.Destination ?? component.Destination,
                Previous = attempt?.Previous ?? component.Previous };
            return changed.IsValid && Update(job with { GogPlan = plan.WithComponent(changed) }, release);
        }
    }

    private void ReportProgress(ActiveJob active, DownloadProgress progress)
    {
        lock (_gate)
        {
            if (_active != active)
                return;
            _progress[active.Id] = progress;
            var now = _time.GetUtcNow();
            if (now - active.LastNotification >= TimeSpan.FromMilliseconds(250))
            {
                active.LastNotification = now;
                PublishChanged();
            }
        }
    }

    private async Task WaitForWakeAsync(TimeSpan? delay, Task? work = null)
    {
        using var cancellation = new CancellationTokenSource();
        var wake = _wake.WaitAsync(cancellation.Token);
        var timer = delay.HasValue ? Task.Delay(delay.Value, _time, cancellation.Token) : null;
        var triggers = new List<Task> { wake };
        if (timer != null) triggers.Add(timer);
        if (work != null) triggers.Add(work);
        await Task.WhenAny(triggers).ConfigureAwait(false);
        cancellation.Cancel();
        try { await wake.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    private bool IsWindowOpen(DownloadSettings settings) =>
        DownloadSchedule.IsAllowed(settings, TimeZoneInfo.ConvertTime(_time.GetUtcNow(), GetScheduleTimeZone(settings)));

    private static TimeSpan? GetWindowWait(DownloadSettings settings, DateTimeOffset now, TimeZoneInfo zone) =>
        DownloadSchedule.UntilTransition(settings, now, zone) is { } transition
            ? Earlier(transition, WindowRecheckInterval)
            : null;

    private TimeZoneInfo GetScheduleTimeZone(DownloadSettings settings)
    {
        if (!settings.LimitToTimeWindow || settings.WindowStart == settings.WindowEnd)
            return TimeZoneInfo.Utc;

        if (ReferenceEquals(_time, TimeProvider.System) &&
            (_lastSystemZoneRefresh is not { } last || _time.GetElapsedTime(last) >= WindowRecheckInterval))
        {
            TimeZoneInfo.ClearCachedData();
            _lastSystemZoneRefresh = _time.GetTimestamp();
        }
        return _time.LocalTimeZone;
    }
    private static TimeSpan? Earlier(TimeSpan? first, TimeSpan? second) =>
        !first.HasValue ? second : !second.HasValue || first.Value < second.Value ? first : second;

    private bool Update(DownloadJob job, GogQueuedStagingRelease? stagingRelease = null) =>
        Save(_jobs.Select(entry => entry.Id == job.Id ? job : entry).ToList(), stagingRelease: stagingRelease);

    private bool Save(List<DownloadJob> next, IReadOnlyList<GogArchiveLibraryCompletion>? installs = null,
        GogQueuedStagingRelease? stagingRelease = null)
    {
        for (var index = 0; index < next.Count; index++)
            next[index] = CompactGogHistory(next[index]);
        var before = _jobs.ToDictionary(job => job.Id);
        var old = _jobs.Select(ArchiveCompletionJob).Where(job => job.HasCleanupCompletion).ToHashSet();
        var additions = next.Select(ArchiveCompletionJob)
            .Concat(next.SelectMany(job => ArchiveAbandonments(job, before.GetValueOrDefault(job.Id))))
            .Where(job => job.HasCleanupCompletion && !old.Contains(job) && !_pendingArchiveJobs.Contains(job)).ToArray();
        var pending = additions.Length == 0 ? _pendingArchiveJobs : [.. _pendingArchiveJobs, .. additions];
        var oldItch = _jobs.Where(job => job.HasItchStagingCleanup).Select(job => job.Id).ToHashSet();
        var pendingItchIds = _pendingItchCleanup.Select(job => job.Id).ToHashSet();
        var newItch = next.Where(job => job.HasItchStagingCleanup && !oldItch.Contains(job.Id) &&
            !pendingItchIds.Contains(job.Id)).ToArray();
        var itchCleanup = newItch.Length == 0 ? _pendingItchCleanup : [.. _pendingItchCleanup, .. newItch];
        var gogStaging = MergeStagingRelease(_pendingGogStaging, stagingRelease);
        if (gogStaging == null)
            return false;
        gogStaging = gogStaging.Select(ConfirmDirectStaging).ToArray();
        if (!Persist(next, _queuePaused, pending, installs, itchCleanup, gogStaging))
            return false;

        _pendingItchCleanup = itchCleanup;
        _pendingGogStaging = gogStaging;
        if (stagingRelease != null)
            _gogStagingLeaseRetry.Remove(stagingRelease.Path);
        if (newItch.Length != 0)
            _itchCleanupRetryAt = default;
        if (additions.Length > 0 || installs?.Any(proof => proof.Published && !_pendingArchiveInstalls.Contains(proof)) == true ||
            SourcesReleased(_jobs, next, _archiveCleanupDeferred))
            ScheduleArchiveCleanup();
        _pendingArchiveJobs = pending;
        _pendingArchiveInstalls = installs ?? _pendingArchiveInstalls;
        SetJobs(next);
        var ids = next.Select(job => job.Id).ToHashSet();
        foreach (var id in _progress.Keys.Where(id => !ids.Contains(id)).ToArray())
            _progress.Remove(id);
        Notify();
        return true;
    }

    private IReadOnlyList<GogQueuedStagingRelease>? MergeStagingRelease(IReadOnlyList<GogQueuedStagingRelease> pending,
        GogQueuedStagingRelease? release)
    {
        if (release == null)
            return pending;
        var existing = pending.FirstOrDefault(entry => entry.Path == release.Path);
        if (existing?.EvidenceId == release.EvidenceId && (existing.RemovalDirectory != null ||
            existing.Archive != null && release.AwaitingArchive != null))
            return pending;
        var awaiting = pending.Where(entry => entry.Path != release.Path).ToArray();
        if (awaiting.Length >= DownloadQueueStore.Capacity)
        {
            Report("Downloads.Reason.GogPreparationCapacity", new GogQueueCapacityException());
            return null;
        }
        return [.. awaiting, release];
    }

    internal static DownloadJob CompactGogHistory(DownloadJob job)
    {
        if (job is not { State: DownloadState.Completed, KeepsPreparedGogSources: false,
                HasUnconfirmedGogInstallation: false, GogPlan: { IsCheckpointed: true, IsSettled: true } plan })
            return job;
        var compact = plan;
        foreach (var part in plan.Components.Where(part => part is { State: GogInstallComponentState.Applied, Completion: not null }))
        {
            var applied = part with { Previous = null, Operation = null, Destination = null };
            if (part.Archive != null && plan.DependencyApproval == null && !job.GogArchivePendingAfterInstall)
                applied = applied with { Staging = null, Installer = null };
            if (applied != part)
                compact = compact.WithComponent(applied);
        }
        return plan == compact ? job : job with { GogPlan = compact };
    }

    private static IEnumerable<DownloadJob> ArchiveAbandonments(DownloadJob job, DownloadJob? previous)
    {
        if (job.PublicationBased || previous == null || previous.State is DownloadState.Cancelled or DownloadState.Completed || job is not { State: DownloadState.Cancelled or DownloadState.Completed,
                ArchiveTarget.IsConfirmed: true,
                GogPlan: { IsCheckpointed: true, Local: null, HasPendingSave: false } plan } ||
                job.ArchiveInstallConsent == null && previous.PreparedDlcs == null)
            yield break;
        // A terminal decision is persisted in the existing archive handoff
        // alongside the queue update. One small record per component survives
        // history removal, without copying the complete prepared plan.
        foreach (var part in plan.Components.Where(part => part.Operation == null &&
            part.State is GogInstallComponentState.Cancelled or GogInstallComponentState.Skipped &&
            GogArchiveInstallCompletion.IsDigest(part.Revision) && GogArchiveInstallCompletion.IsDigest(part.Payload)))
        {
            var proof = new DownloadJob(job.Id, job.ItemId, DownloadStore.Gog, DownloadKind.Update, part.Revision,
                false, false, false, DownloadState.Cancelled, PayloadReady: true, Platform: part.Platform,
                StoreGameId: part.Product, PayloadRevision: part.Payload, ArchiveTarget: job.ArchiveTarget,
                ArchiveInstallConsent: job.ArchiveInstallConsent, InstalledArchiveGeneration: part.Archive?.Generation,
                ArchiveInstallAbandoned: true);
            if (proof.HasArchiveAbandonment) yield return proof;
            if (previous.PreparedDlcs is { } approvals && approvals.Scope.Claims.Any(c => c.ProductId == part.Product))
                yield return proof with { Id = approvals.Scope.Operation, ArchiveInstallConsent = approvals.Consent };
        }
    }

    private static DownloadJob ArchiveCompletionJob(DownloadJob job)
    {
        if (job.GogPlan is not { Version: 2, Local: null, Base.State: GogInstallComponentState.Applied })
            return job;
        // The base and each DLC acknowledge their own installation. The existing base cleanup
        // handoff needs only the base receipt, so it does not duplicate the family plan.
        return job with { GogPlan = null, State = DownloadState.Completed, Reason = DownloadReason.None,
            PendingInstallation = null, PreparedDlcs = null, InstallRequested = false, OverrideWindow = false,
            ArchiveInstallApplied = (!job.PublicationBased || job.GogArchivePendingAfterInstall) &&
                job.InstalledArchiveGeneration != null && job.ArchiveInstallConsent != null };
    }

    private static bool SourcesReleased(IReadOnlyCollection<DownloadJob> before, IReadOnlyCollection<DownloadJob> after,
        bool checkOtherSources)
    {
        var old = BoundArchiveSources(before);
        if (old.Count != 0 && !old.IsSubsetOf(BoundArchiveSources(after)))
            return true;
        var remaining = after.Where(NeedsSource).Select(job => job.Id).ToHashSet();
        return before.Any(job => NeedsSource(job) && !remaining.Contains(job.Id));

        bool NeedsSource(DownloadJob job) => job.KeepsPreparedGogSources || checkOtherSources && !CanRemoveHistory(job);

        static HashSet<GogPreparedArchiveSource> BoundArchiveSources(IEnumerable<DownloadJob> jobs) =>
            jobs.Where(job => job.KeepsPreparedGogSources).SelectMany(job => job.GogPlan!.Components)
                .Where(NeedsComponentSource).Select(part => part.Archive).OfType<GogPreparedArchiveSource>().ToHashSet();
    }

    private bool Persist(List<DownloadJob> jobs, bool isPaused, IReadOnlyList<DownloadJob>? completions = null,
        IReadOnlyList<GogArchiveLibraryCompletion>? installs = null, IReadOnlyList<DownloadJob>? itchCleanup = null,
        IReadOnlyList<GogQueuedStagingRelease>? gogStaging = null)
    {
        if (!_loaded || _persistenceFailed || _removing is { } key &&
            (jobs.Any(job => RemovalConflict(job) && !_jobs.Contains(job)) ||
             installs?.Any(i => i.Archive.Generation == key.Package && !_pendingArchiveInstalls.Contains(i)) == true))
            return false;
        try
        {
            _store.Save(jobs, isPaused, completions ?? _pendingArchiveJobs, installs ?? _pendingArchiveInstalls,
                itchCleanup ?? _pendingItchCleanup, gogStaging ?? _pendingGogStaging);
            return true;
        }
        catch (GogQueueCapacityException ex)
        {
            Report("Downloads.Reason.GogPreparationCapacity", ex);
            return false;
        }
        catch (Exception ex)
        {
            FailPersistence(ex);
            return false;
        }
    }

    private void SetJobs(List<DownloadJob> jobs)
    {
        _jobs = jobs;
        var pending = jobs.Where(job => job is
            {
                Store: DownloadStore.Gog, Kind: DownloadKind.Update,
                State: DownloadState.InstallationPending, PayloadReady: true
            })
            .Select(job => (job.ItemId, job.StoreGameId))
            .ToImmutableHashSet();
        if (!_pendingGogInstallations.SetEquals(pending))
            _pendingGogInstallations = pending;
    }

    private void FailPersistence(Exception ex)
    {
        _persistenceFailed = true;
        Report("Downloads.QueueUnavailable", ex);
        Notify();
    }

    private void Report(string code, Exception ex, DownloadJob? job = null)
    {
        var context = new Dictionary<string, string> { ["ExceptionType"] = ex.GetType().Name };
        if (job != null)
        {
            context["Store"] = job.Store.ToString();
            context["Kind"] = job.Kind.ToString();
            context["JobId"] = job.Id.ToString("N");
        }
        try
        {
            _errors.Report(new ErrorReport(code, ErrorSeverity.Warning, nameof(DownloadManagerService),
                job == null ? "The download queue could not be accessed." : "A download or update job failed.",
                Context: context));
        }
        catch { /* Diagnostics must not interrupt shutdown or recovery. */ }
    }

    private void Notify()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
        PublishChanged();
    }

    private void PublishChanged()
    {
        try { Changed?.Invoke(); }
        catch { /* Presentation must not stop the queue. */ }
    }

    internal static bool HasPreparedGogInstaller(DownloadJob job) => job is
    {
        Store: DownloadStore.Gog, PayloadReady: true,
        PayloadRevision: not null, RepairRequested: false
    } && (job.GogPlan == null || job.GogPlan.IsReady) && (job.Kind == DownloadKind.Update || job is
    {
        Kind: DownloadKind.OfflineInstaller, Platform: "windows" or "linux",
        ArchiveDownload: null, StoreGameId: not null, Revision.Length: > 0
    });

    internal static bool CanRequestInstallation(DownloadJob job, bool queuePaused) =>
        job.GogPlan?.Local != null || job.Reason == DownloadReason.GogPreparedScopeChanged ? false :
        job is { GogPlan: not null, State: DownloadState.Failed, Reason: DownloadReason.GogPreparedSourceUnavailable }
            ? HasPreparedGogInstaller(job) : job.Kind == DownloadKind.OfflineInstaller
            ? HasPreparedGogInstaller(job) && (job.State == DownloadState.InstallationPending ||
                job is { State: DownloadState.Completed, Reason: DownloadReason.None })
            : job.State == DownloadState.InstallationPending && (!queuePaused || HasPreparedGogInstaller(job));

    // Repairs can fetch installers again; only explicit version-bound cached installs bypass the pause.
    internal static bool CanRetryCancelledInstaller(DownloadJob job) => job is
    {
        State: DownloadState.Cancelled, Store: DownloadStore.Gog, PayloadReady: true, PayloadRevision: not null
    } && (job.GogPlan is not { Version: 2 } plan || !plan.HasStarted &&
        plan.Components.All(part => part.State != GogInstallComponentState.Cancelled));

    internal static bool NeedsArchiveRetryApproval(DownloadJob job, GogArchiveTarget current) =>
        job is { Store: DownloadStore.Gog, State: DownloadState.Failed, Reason: DownloadReason.ArchiveTargetChanged,
            ArchiveTarget: { } queued } && queued != current;

    private static bool CanRunDuringQueuePause(DownloadJob job) =>
        job.InstallRequested && !job.Automatic && (job.LocalArchive != null || job.GogPlan?.Local != null || HasPreparedGogInstaller(job) ||
            job.GogPlan?.Decision is GogInstallDecision.Continue or GogInstallDecision.Retry or GogInstallDecision.Save);

    private static bool IsWaiting(DownloadState state) =>
        state is DownloadState.Queued or DownloadState.WaitingForWindow or DownloadState.WaitingForSpace or DownloadState.WaitingForGame;
    private static bool CanRemoveHistory(DownloadJob job) => IsHistory(job.State) && !job.KeepsPreparedGogSources &&
        !job.HasUnconfirmedItchInstallation && !job.HasUnconfirmedGogInstallation && !job.ItchCommitStarted && job.LocalArchive?.HasResult != true;

    private static bool IsHistory(DownloadState state) =>
        state is DownloadState.Completed or DownloadState.Cancelled;

    private static bool NeedsRepair(DownloadJob job) =>
        job.State == DownloadState.RepairRequired || job.RepairRequested && (!IsHistory(job.State) || job.InstallRequested);

    private static DownloadJob CancelJob(DownloadJob job)
    {
        if (job.GogPlan is { IsStandaloneDlc: true } standalone)
            return AbortGogFamily(job, standalone);
        if (job.GogPlan is { Version: 2, Decision: GogInstallDecision.Redownload } plan)
            return RestoreRepair(job with { GogPlan = plan with { Decision = GogInstallDecision.None },
                Reason = FamilyReason(plan) });
        if (job.RepairRequested)
            return RestoreRepair(job);
        if (job.InstallRequested && job.State != DownloadState.InstallationPending)
            return RestorePendingInstallation(job);

        return job with
        {
            State = DownloadState.Cancelled, Reason = DownloadReason.None,
            InstallRequested = false, RepairRequested = false
        };
    }

    private static DownloadJob RestoreRepair(DownloadJob job) => job with
    {
        State = DownloadState.RepairRequired, PreparedOriginals = null,
        PreparedDlcs = job.GogPlan is { Version: 2, HasStarted: true } ? job.PreparedDlcs : null,
        Reason = job.Reason == DownloadReason.None ? DownloadReason.InstallInterrupted : job.Reason,
        OverrideWindow = false, InstallRequested = false, RepairRequested = false
    };

    private static DownloadJob RestorePendingInstallation(DownloadJob job) => job with
    {
        State = DownloadState.InstallationPending, PreparedOriginals = null, PreparedDlcs = null,
        Reason = job.Store == DownloadStore.Gog ? job.Reason == DownloadReason.GogPreparedScopeChanged
            ? job.Reason : DownloadReason.ManualGogInstallation : DownloadReason.EpicCombinedUpdate,
        OverrideWindow = false, InstallRequested = false, RepairRequested = false
    };

    private static DownloadJob Recover(DownloadJob job) => job.State switch
    {
        DownloadState.Installing when job.Store == DownloadStore.Itch => job with { State = DownloadState.Queued },
        DownloadState.Installing when job.GogPlan is { Base.State: GogInstallComponentState.Ready } && !job.RepairRequested =>
            RestorePendingInstallation(job),
        DownloadState.Installing => RestoreRepair(job with { Reason = DownloadReason.InstallInterrupted }),
        DownloadState.Completed when job.RepairRequested => job with
            { RepairRequested = false, InstallRequested = false, OverrideWindow = false },
        _ when NeedsRepair(job) && job.RepairRequested && job.State != DownloadState.Paused => RestoreRepair(job),
        DownloadState.Downloading => job with { State = DownloadState.Queued },
        DownloadState.Cancelled when job.InstallRequested => RestorePendingInstallation(job),
        _ => job
    };

    private sealed class ActiveJob(DownloadJob job)
    {
        internal DownloadJob Job { get; } = job;
        internal Guid Id => Job.Id;
        internal bool Installing { get; set; }
        internal bool StopForGameplay { get; set; }
        internal bool InstallationDeferredForGameplay { get; set; }
        internal (InstalledGameVersion Version, bool LibrarySaved)? InstalledVersion { get; set; }
        internal DownloadJob? InterruptedJob { get; set; }
        internal DateTimeOffset LastNotification { get; set; } = DateTimeOffset.MinValue;
    }

    private sealed class GameplaySession(DownloadManagerService manager, bool selected, string? itemId) : IDisposable
    {
        internal bool Selected { get; } = selected;
        internal string? ItemId { get; } = itemId;
        public void Dispose() => manager.EndGameplaySession(this);
    }
}
