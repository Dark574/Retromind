using System;
using Retromind.Services.LocalArchive;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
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
    private readonly GogStagingConfirmationAccess _gogStagingConfirmation = new();
    private bool _exclusiveInstallAccess;
    private List<DownloadJob> _jobs = [];
    private ImmutableHashSet<(string ItemId, string? StoreGameId)> _pendingGogInstallations =
        ImmutableHashSet<(string, string?)>.Empty;
    private DownloadSettings _settings = new();
    private ExecuteDownloadAsync? _execute;
    private Func<Action, Task>? _gogStagingTransfer;
    private IReadOnlyList<GogQueuedStagingRelease> _pendingGogStaging = [];
    private readonly Dictionary<string, (int Attempts, DateTimeOffset? RetryAt)> _gogStagingLeaseRetry = new(StringComparer.Ordinal);
    private Func<DownloadSettings, IReadOnlyList<DownloadJob>, Func<bool>, Action<GogStagingReceiptWrite>?,
        Task<GogArchiveCompletionRun>>? _archiveHandoff;
    private Func<DownloadSettings, IReadOnlyCollection<string>, Func<bool>, Task>? _archiveRetirement;
    private IReadOnlyList<DownloadJob> _pendingArchiveJobs = [];
    private IReadOnlyList<DownloadJob> _pendingItchCleanup = [];
    private readonly Dictionary<Guid, ItchStagingCleanupRetry> _itchCleanupRetries = new();
    private static readonly TimeSpan[] ItchStagingRetryDelays =
        [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(8),
            TimeSpan.FromMinutes(16), TimeSpan.FromMinutes(32), TimeSpan.FromHours(1)];
    private sealed record ItchStagingCleanupFailure(string ExceptionType, ItchFailure? Failure,
        ItchStagingCleanupPhase Phase, int ErrorCode);
    private sealed record ItchStagingCleanupRetry(int Attempts, DateTimeOffset RetryAt, ItchStagingCleanupFailure? ReportedFailure);
    private ILookup<string, InstalledGameVersion>? _publishedDlcs;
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

    internal IDisposable? TryBeginExclusiveInstallAccess(string? itemId, bool requireIdle = false)
    {
        lock (_gate)
        {
            if (_exclusiveInstallAccess || requireIdle && _active != null || _active?.Installing == true || itemId != null &&
                (IsPlayingLocked(itemId) || _jobs.Exists(job => job.ItemId == itemId && !CanRemoveHistory(job))))
                return null;
            _exclusiveInstallAccess = true;
            return new ExclusiveInstallAccess(this);
        }
    }

    private sealed class ExclusiveInstallAccess(DownloadManagerService owner) : IDisposable
    {
        private bool _disposed;
        internal bool IsHeldBy(DownloadManagerService manager) => !_disposed && ReferenceEquals(owner, manager);

        public void Dispose()
        {
            lock (owner._gate)
            {
                if (_disposed) return;
                _disposed = true;
                var wasRemoval = owner._removing != null;
                owner._removing = null;
                owner._exclusiveInstallAccess = false;
                if (!wasRemoval && owner._archiveCleanupDeferred) owner.ScheduleArchiveCleanup();
                if (!wasRemoval && owner._itchRetirementDeferred) owner.ScheduleItchArchiveCleanup();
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

    internal bool HasOutstandingWork
    {
        get
        {
            lock (_gate)
                return _persistenceFailed || _jobs.Any(job => !IsHistory(job.State) || NeedsRepair(job) ||
                    job.GogArchivePendingAfterInstall) || _pendingGogStaging.Any(release => release.AwaitingArchive != null);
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
                // Publication retry has its own durable staging proof. Retire only
                // the corresponding handoff, even if it came from an older queue.
                var remaining = _pendingArchiveJobs.Where(entry => entry.Id != job.Id ||
                    entry.StoreGameId != job.StoreGameId || entry.Revision != job.Revision).ToArray();
                var pending = MergeStagingRelease(_pendingGogStaging, release);
                if (pending == null || !Persist(next, _queuePaused, remaining, gogStaging: pending))
                    return false;
                _pendingArchiveJobs = remaining;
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
            if (!_loaded || _persistenceFailed)
                return;

            var reconciled = _jobs.Select(ConfirmPendingInstallation).ToList();
            if (!_jobs.SequenceEqual(reconciled) || _pendingGogStaging.Any(release => ConfirmDirectStaging(release) != release))
                Save(reconciled);
        }
    }

    internal bool StageDirectGogStaging(GogQueuedStagingRelease release)
    {
        lock (_gate)
            return release.Direct != null && release.IsValid && Save(_jobs.ToList(), stagingRelease: release);
    }

    internal GogQueuedStagingRelease[] PendingDirectArchives(string itemId)
    {
        lock (_gate)
            return _pendingGogStaging.Where(release => release.AwaitingArchive != null &&
                release.Direct is { Published: true } direct && direct.ItemId == itemId).ToArray();
    }

    internal DownloadJob? PendingDirectArchiveBlocker(string itemId)
    {
        lock (_gate)
            return _jobs.FirstOrDefault(job => job.ItemId == itemId && !CanRemoveHistory(job));
    }

    internal async Task<bool> RetryDirectGogArchiveAsync(GogQueuedStagingRelease pending,
        Func<GogQueuedStagingRelease, DownloadSettings, Func<bool>, Task<GogQueuedStagingArchive>> publish,
        CancellationToken ct = default)
    {
        if (pending.Direct is not { Published: true } direct || pending.AwaitingArchive == null)
            return false;

        Task<GogQueuedStagingRelease?>? backgroundConfirmation;
        lock (_gate) backgroundConfirmation = _gogStagingConfirmation.TryBeginRetry();
        if (backgroundConfirmation == null)
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy);

        // Let any selected receipt check release its archive lease before doing archive work.
        // The worker stays free to run other tasks until this retry releases its reservation.
        try
        {
            if (await backgroundConfirmation.WaitAsync(ct).ConfigureAwait(false) == pending)
                return true;
            return await RetryDirectGogArchiveCoreAsync(pending, direct, publish, ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _gogStagingConfirmation.EndRetry();
                WakeWorker();
            }
        }
    }

    private async Task<bool> RetryDirectGogArchiveCoreAsync(GogQueuedStagingRelease pending, GogDirectStagingSource direct,
        Func<GogQueuedStagingRelease, DownloadSettings, Func<bool>, Task<GogQueuedStagingArchive>> publish,
        CancellationToken ct)
    {
        DownloadSettings initial;
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed)
                return false;
            initial = _settings;
        }
        if (await Task.Run(() => TryReconcilePublishedGogArchive(pending, initial), ct).ConfigureAwait(false))
            return true;
        ct.ThrowIfCancellationRequested();
        using var access = TryBeginExclusiveInstallAccess(direct.ItemId);
        if (access == null)
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy);

        DownloadSettings settings;
        lock (_gate)
        {
            settings = _settings;
            if (settings.GameArchiveDisabled)
                throw new GogArchivePublicationDeferred(DownloadReason.GameArchiveDisabled);
            if (!Current())
                return false;
            var target = GogArchiveTarget.Capture(settings);
            if (pending.AwaitingArchive is { IsConfirmed: false } awaiting && awaiting != target && target.IsConfirmed &&
                (awaiting.Directory == null || awaiting.Directory == target.Directory))
            {
                // The user confirmed the previously unconfirmed archive in settings.
                // Persist that identity before any bytes can be published.
                var rebound = pending with { AwaitingArchive = target };
                var updated = _pendingGogStaging.Select(release => release == pending ? rebound : release).ToArray();
                if (!Persist(_jobs, _queuePaused, gogStaging: updated))
                    return false;
                _pendingGogStaging = updated;
                pending = rebound;
            }
        }

        try
        {
            if (pending.AwaitingArchive != GogArchiveTarget.Capture(settings))
                throw new GogArchiveVolumeException(DownloadReason.ArchiveTargetChanged);
            var archive = await publish(pending, settings, Current).ConfigureAwait(false);
            if (archive.Target != pending.AwaitingArchive || !archive.IsValid)
                throw GogStagingEvidence.Protected();
            archive.Open(settings, pending.Revision, pending.PayloadRevision).Verify();
            lock (_gate)
                return Current() && CompletePendingStagingArchive(pending, archive);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Http.HttpRequestException)
        {
            lock (_gate)
            {
                if (Current() && pending.ArchiveFailure != GogArchivePublication.FailureReason(ex))
                {
                    var updated = _pendingGogStaging.Select(release => release == pending
                        ? pending with { ArchiveFailure = GogArchivePublication.FailureReason(ex) } : release).ToArray();
                    if (Persist(_jobs, _queuePaused, gogStaging: updated))
                    {
                        _pendingGogStaging = updated;
                        Notify();
                    }
                }
            }
            throw;
        }

        bool Current()
        {
            lock (_gate)
                return !_settings.GameArchiveDisabled && _loaded && !_stopping && !_persistenceFailed && _pendingGogStaging.Contains(pending) &&
                    GogArchiveTarget.Capture(_settings) == GogArchiveTarget.Capture(settings) && !_jobs.Any(pending.IsStillNeededBy);
        }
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
                return CompletePendingStagingArchive(pending, archive);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }
    }

    // Called with the queue lock held, after the exact archive proof has been verified.
    private bool CompletePendingStagingArchive(GogQueuedStagingRelease pending, GogQueuedStagingArchive archive)
    {
        var updated = _pendingGogStaging.Select(release => release == pending
            ? pending with { Archive = archive, AwaitingArchive = null, ArchiveFailure = DownloadReason.None } : release).ToArray();
        bool Matches(DownloadJob job) => job.CanRetryGogArchive && job.ArchiveTarget == archive.Target &&
            job.StoreGameId == pending.GameId && job.Platform == pending.Platform &&
            job.Revision == pending.Revision && job.PayloadRevision == pending.PayloadRevision;
        var jobs = _jobs.Select(job => Matches(job) ? job with
        {
            GogArchivePendingAfterInstall = false, GogArchiveRetry = GogArchiveRetryStatus.Confirmed
        } : job).ToList();
        var completions = _pendingArchiveJobs.Where(job => !Matches(job)).ToArray();
        if (!Persist(jobs, _queuePaused, completions, gogStaging: updated))
            return false;
        _pendingGogStaging = updated;
        _pendingArchiveJobs = completions;
        SetJobs(jobs);
        _gogStagingLeaseRetry.Remove(pending.Path);
        Notify();
        return true;
    }

    // Archive publication and release of its original staging files are separate.
    // A prepared installation may still need the old staging source even after
    // the same content has been durably published by another order.
    private bool TryReconcilePublishedGogArchive(GogQueuedStagingRelease pending, DownloadSettings settings)
    {
        if (settings.GameArchiveDisabled || pending.AwaitingArchive != GogArchiveTarget.Capture(settings))
            return false;
        try
        {
            var confirmed = pending.ConfirmArchive(settings);
            if (confirmed?.Archive is not { } archive) return false;
            lock (_gate)
            {
                if (!_loaded || _stopping || _persistenceFailed || _settings.GameArchiveDisabled ||
                    GogArchiveTarget.Capture(_settings) != archive.Target || !_pendingGogStaging.Contains(pending))
                    return false;
                archive.Open(settings, pending.Revision, pending.PayloadRevision).Verify();
                return CompletePendingStagingArchive(pending, archive);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        { return false; }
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
                job.Kind != DownloadKind.Update && ((job.Store != DownloadStore.Gog || job.ArchiveDownload != null) ||
                    job.Revision != installed.Revision) ||
                job.ItemId != installed.ItemId || job.Store != installed.Store ||
                (job.Platform != null && job.Platform != installed.Platform) ||
                (job.StoreGameId != null && job.StoreGameId != installed.StoreGameId))
                return;

            Update(job with
            {
                StoreGameId = installed.StoreGameId,
                Platform = installed.Platform,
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
            (job.Kind == DownloadKind.Update || (job.Store == DownloadStore.Gog && job.ArchiveDownload == null) &&
                job.Revision == receipt.Revision))
            return ReconcileInstallation(job, new(job.ItemId, job.Store, product, receipt.Revision, platform,
                CanMatchUpdateRevision: job.GogPlan == null || job.Revision == job.PayloadRevision,
                Receipt: receipt,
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
        Func<DownloadSettings, IReadOnlyList<DownloadJob>, Func<bool>, Action<GogStagingReceiptWrite>?,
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
            ScheduleItchArchiveCleanup();
            _itchRetirementDeferred = false;
            _gogStagingLeaseRetry.Clear();
            ScheduleArchiveCleanup();
            _stopping = false;
            _automaticUpdateExclusions.Clear();
            if (excludedItemIds != null)
                _automaticUpdateExclusions.UnionWith(excludedItemIds);
            var openingQueue = !_loaded;
            var recoveredArchiveHandoffs = false;
            if (openingQueue)
            {
                try
                {
                    var state = _store.Load();
                    SetJobs(state.Jobs.ToList());
                    _queuePaused = state.IsPaused;
                    _pendingArchiveJobs = state.PendingArchiveJobs ?? state.Jobs.Where(job => job.HasCleanupCompletion).ToArray();
                    var actual = state.Jobs.Select(job => ArchiveCompletionJob(job))
                        .Where(job => job.CanRetryGogArchive).ToArray();
                    if (actual.Any(job => !_pendingArchiveJobs.Contains(job)))
                    {
                        var actualIds = actual.Select(job => job.Id).ToHashSet();
                        _pendingArchiveJobs = [.. _pendingArchiveJobs.Where(job => !actualIds.Contains(job.Id)), .. actual];
                        recoveredArchiveHandoffs = true;
                    }
                    _pendingItchCleanup = state.PendingItchCleanup ?? state.Jobs.Where(job => job.HasItchStagingCleanup).ToArray();
                    _pendingGogStaging = state.PendingGogStaging ?? [];
                    _itchCleanupRetries.Clear();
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
            if ((recoveredArchiveHandoffs || !_jobs.SequenceEqual(recovered) ||
                _pendingGogStaging.Any(release => ConfirmDirectStaging(release) != release)) && !Save(recovered))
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
            if (_itchDataRoot != null && (previous.GameArchiveDisabled != _settings.GameArchiveDisabled || previous.ItchCleanupApproval != _settings.ItchCleanupApproval ||
                ItchCleanupTarget(previous) != ItchCleanupTarget(_settings) || _itchRetirementDeferred))
                ScheduleItchArchiveCleanup();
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
            return !_settings.GameArchiveDisabled && _loaded && !_stopping && !_persistenceFailed && !_queuePaused &&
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

    internal bool PromoteArchivedUpdate(DownloadJob completed, string item, GogPreparedInstallPlan plan, IDisposable? access = null)
    {
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed ||
                _exclusiveInstallAccess && (access is not ExclusiveInstallAccess held || !held.IsHeldBy(this) || _removing != null) ||
                completed is not { State: DownloadState.Completed, ArchiveDownload.Reason: GogArchiveDownloadReason.UpdateVariant,
                    PublishedArchiveGeneration: not null } ||
                completed.ArchiveTarget != GogArchiveTarget.Capture(_settings) ||
                !_jobs.Contains(completed) || _jobs.Any(job => job.ItemId == item && !CanRemoveHistory(job)))
                return false;
            var order = completed.ArchiveDownload;
            if (!plan.Components.Any(part => part.Product == order.Product.Id && part.Revision == order.ProviderRevision &&
                part.Archive?.Generation == completed.PublishedArchiveGeneration))
                return false;
            var job = new DownloadJob(completed.Id, item, DownloadStore.Gog, DownloadKind.Update, plan.Base.Revision,
                false, false, false, DownloadState.InstallationPending, DownloadReason.ManualGogInstallation,
                PayloadReady: true, Platform: plan.Base.Platform, StoreGameId: plan.Base.Product,
                PayloadRevision: plan.Base.Payload, ArchiveTarget: completed.ArchiveTarget, GogPlan: plan);
            if (!DownloadQueueStore.IsValid(job) || RemovalConflict(job)) return false;
            var next = _jobs.ToList();
            next[next.IndexOf(completed)] = job;
            return Save(next);
        }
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
            {
                ScheduleArchiveCleanup();
                if (_itchRetirementDeferred) ScheduleItchArchiveCleanup();
            }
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
        bool automatic = false, string? platform = null, string? storeGameId = null, ItchDownloadPlan? itch = null,
        Guid? requestedId = null)
    {
        if (store == DownloadStore.Itch && kind == DownloadKind.OfflineInstaller && !automatic &&
            itch is { Archive.Only: true } && storeGameId != null && platform != null &&
            itch.ArchiveSourceKey(storeGameId, platform) != null)
            return EnqueueItchArchives([(storeGameId, platform, itch)]) == 1;
        DownloadSettings settings;
        lock (_gate) settings = _settings;
        var id = requestedId ?? Guid.NewGuid();
        if (itch != null && storeGameId != null && platform != null && _itchDataRoot != null)
            itch = new ItchArchiveStore(_itchDataRoot).AuthorizeSelectedCleanup(settings, storeGameId, platform, itch);
        var authorization = store == DownloadStore.Gog ? GogArchiveInstallAuthorization.Capture(settings, id) : null;
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed || store == DownloadStore.Itch && _exclusiveInstallAccess ||
                IsLocalAdditionalReserved(itemId) ||
                automatic && (_settings.AutomaticUpdates == AutomaticUpdateMode.Disabled || _automaticUpdateExclusions.Contains(itemId)))
                return false;

            if (_settings.GameArchiveDisabled && (kind == DownloadKind.OfflineInstaller || itch?.Archive != null))
                return false;
            var target = store == DownloadStore.Gog && !_settings.GameArchiveDisabled ? GogArchiveTarget.Capture(_settings) : null;
            var consent = authorization?.Target == target && authorization?.Consent == _settings.ConfirmedGogCleanupConsent
                ? authorization?.Consent : null;
            itch = CurrentItchCleanup(itch);
            var direct = _settings.DownloadManagerDisabled && !automatic && store == DownloadStore.Itch &&
                kind != DownloadKind.OfflineInstaller && requestedId.HasValue;
            if (id == Guid.Empty || _jobs.Any(existing => existing.Id == id)) return false;
            var job = new DownloadJob(id, itemId, store, kind, revision, automatic,
                direct, direct, DownloadState.Queued, Platform: platform, StoreGameId: storeGameId,
                ArchiveTarget: target, ArchiveInstallConsent: consent, Itch: itch,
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

            if (direct) next.Insert(0, job);
            else next.Add(job);
            return Save(next);
        }
    }

    internal DownloadJob? PendingItchArchive(DownloadJob consumer, ItchLocalPackage package)
    {
        if (_settings.GameArchiveDisabled || consumer.Itch?.TechnicalSourceKey(consumer.StoreGameId!, consumer.Platform!) is not { } key ||
            package.ArchiveEvidence == null) return null;
        // A paused archive order still expresses an archive request. Another
        // explicitly requested install may already have the complete package.
        // Leave the paused order's state alone; resuming it will find coverage.
        lock (_gate)
            return _jobs.FirstOrDefault(job => job.Itch is { Archive.Only: true } plan &&
                job.State is DownloadState.Queued or DownloadState.WaitingForWindow or DownloadState.WaitingForSpace or DownloadState.Paused &&
                plan.AccountId == consumer.Itch.AccountId && plan.Session == consumer.Itch.Session &&
                job.StoreGameId == consumer.StoreGameId && job.Platform == consumer.Platform &&
                plan.UploadId == consumer.Itch.UploadId && plan.BuildId == consumer.Itch.BuildId &&
                plan.TechnicalSourceKey(job.StoreGameId!, job.Platform!) == key &&
                ItchProvider.SameRevision(plan.SourceOffer!, package.ArchiveEvidence.Offer, plan.BuildId, job.Platform!) &&
                (plan.Archive.SourceValidator == null || plan.Archive.SourceValidator == package.ArchiveEvidence.Validator));
    }

    internal int EnqueueItchArchives(IEnumerable<(string Product, string Platform, ItchDownloadPlan Plan)> plans)
    {
        DownloadSettings settings;
        lock (_gate) settings = _settings;
        if (settings.ConfirmedItchCleanupConsent != null && _itchDataRoot != null)
        {
            var store = new ItchArchiveStore(_itchDataRoot);
            plans = plans.Select(entry => (entry.Product, entry.Platform,
                store.AuthorizeSelectedCleanup(settings, entry.Product, entry.Platform, entry.Plan))).ToArray();
        }
        lock (_gate)
        {
            if (_settings.GameArchiveDisabled || !_loaded || _stopping || _persistenceFailed || _exclusiveInstallAccess) return 0;
            var exact = new Dictionary<(string Key, long Account, Guid Session), HashSet<ItchPackageTransfer.PartialIdentity?>>();
            var strong = new HashSet<(string Variant, long Account, Guid Session, ItchPackageTransfer.PartialIdentity Validator)>();
            var consumers = new Dictionary<string, Guid>();
            var activeJobs = _jobs.Where(job => !CanRemoveHistory(job)).ToArray();
            var activeCount = activeJobs.Length;
            var remainingBytes = DownloadQueueStore.RemainingBytes(new(_queuePaused, activeJobs, _pendingArchiveJobs,
                _pendingItchCleanup, _pendingGogStaging.Count == 0 ? null : _pendingGogStaging));
            var cleanupReserve = activeJobs.Where(job => job.Itch?.Archive?.Only == true)
                .Select(job => JsonSerializer.SerializeToUtf8Bytes(job).LongLength).DefaultIfEmpty(0).Max();
            foreach (var existing in activeJobs)
            {
                if (existing.Itch is not { } other) continue;
                if (other.ArchiveSourceKey(existing.StoreGameId!, existing.Platform!) is { } key)
                    Remember(other, existing.StoreGameId!, existing.Platform!, key);
                else if (existing.State is DownloadState.Queued or DownloadState.WaitingForWindow or DownloadState.WaitingForSpace &&
                    other.TechnicalSourceKey(existing.StoreGameId!, existing.Platform!) is { } source)
                    consumers.TryAdd(source, existing.Id);
            }

            var target = new ItchArchiveTarget(_settings.EffectiveItchArchiveDirectory ?? "",
                _settings.ItchArchiveIdentity ?? Guid.Empty, _settings.ItchArchiveInode, _settings.ItchArchiveFileSystem);
            var added = new List<DownloadJob>();
            var precede = new Dictionary<Guid, List<DownloadJob>>();
            foreach (var (product, platform, requested) in plans)
            {
                var plan = CurrentItchCleanup(requested)!;
                if (activeCount >= DownloadQueueStore.Capacity) break;
                if (plan.Archive is not { Only: true } archive || archive.Target != target ||
                    plan.ArchiveSourceKey(product, platform) is not { } key) continue;
                var validator = archive.SourceValidator;
                var identity = (key, plan.AccountId, plan.Session);
                if (exact.TryGetValue(identity, out var variants) &&
                    (validator == null || variants.Contains(null) || variants.Contains(validator)) ||
                    validator != null && strong.Contains((plan.ArchiveVariantKey(product, platform)!, plan.AccountId, plan.Session, validator)))
                    continue;
                var revision = validator == null ? key : StoreInstallationReceipt.Hash(key + validator.Resource + validator.Validator + validator.Length);
                var job = new DownloadJob(Guid.NewGuid(), "itch_archive_" + revision, DownloadStore.Itch,
                    DownloadKind.OfflineInstaller, revision, false, false, false, DownloadState.Queued,
                    Platform: platform, StoreGameId: product, Itch: plan);
                if (!DownloadQueueStore.IsValid(job)) continue;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(job).LongLength + 1;
                // Keep space for the terminal transition and its pending staging cleanup record.
                var reserve = Math.Max(cleanupReserve, bytes);
                if (remainingBytes - bytes < reserve + 512) continue;
                cleanupReserve = reserve;
                remainingBytes -= bytes;
                Remember(plan, product, platform, key);
                activeCount++;
                added.Add(job);
                if (consumers.TryGetValue(plan.TechnicalSourceKey(product, platform)!, out var consumer))
                {
                    if (!precede.TryGetValue(consumer, out var scheduled)) precede[consumer] = scheduled = [];
                    scheduled.Add(job);
                }
            }
            if (added.Count == 0) return 0;
            var replacedHistory = added.Select(job => job.ItemId).ToHashSet();
            var history = _jobs.Where(job => CanRemoveHistory(job) && !replacedHistory.Contains(job.ItemId))
                .Select(job => (job.Id, Bytes: JsonSerializer.SerializeToUtf8Bytes(job).LongLength + 1)).ToArray();
            var historyBytes = history.Sum(entry => entry.Bytes);
            var historyToRemove = 0;
            while (historyToRemove < history.Length &&
                (activeCount + history.Length - historyToRemove > DownloadQueueStore.Capacity ||
                 historyBytes > remainingBytes - cleanupReserve - 512))
                historyBytes -= history[historyToRemove++].Bytes;
            var next = new List<DownloadJob>();
            foreach (var existing in _jobs)
            {
                if (CanRemoveHistory(existing))
                {
                    if (replacedHistory.Contains(existing.ItemId)) continue;
                    if (historyToRemove > 0) { historyToRemove--; continue; }
                }
                if (precede.TryGetValue(existing.Id, out var scheduled)) next.AddRange(scheduled);
                next.Add(existing);
            }
            var prioritized = precede.Values.SelectMany(jobs => jobs).Select(job => job.Id).ToHashSet();
            next.AddRange(added.Where(job => !prioritized.Contains(job.Id)));
            return Save(next) ? added.Count : 0;

            void Remember(ItchDownloadPlan plan, string product, string platform, string key)
            {
                var identity = (key, plan.AccountId, plan.Session);
                if (!exact.TryGetValue(identity, out var variants)) exact[identity] = variants = [];
                var validator = plan.Archive!.SourceValidator;
                variants.Add(validator);
                if (validator != null)
                    strong.Add((plan.ArchiveVariantKey(product, platform)!, plan.AccountId, plan.Session, validator));
            }
        }
    }

    internal bool IsManualArchiveDownloadPending(GogArchiveDownload plan)
    {
        lock (_gate)
            return IsManualArchiveDownloadPending(plan, _jobs);
    }

    private bool IsManualArchiveDownloadPending(GogArchiveDownload plan, IEnumerable<DownloadJob> jobs) =>
        jobs.Any(job => !IsHistory(job.State) && job.Store == DownloadStore.Gog && job.ArchiveTarget == plan.Target &&
            (job.ArchiveDownload is { } existing && (existing.SamePackage(plan) || existing.SameVariant(plan)) ||
             job.ArchiveDownload == null && _settings.EffectiveKeepGogInstallers &&
             (job.StoreGameId == plan.Product.Id && job.Revision == plan.ProviderRevision &&
                job.Platform == GogInstallerArchive.GetPlatformName(plan.Platform) ||
              job.GogPlan?.Components.Any(part => part.Product == plan.Product.Id &&
                  part.Platform == GogInstallerArchive.GetPlatformName(plan.Platform) && part.Revision == plan.ProviderRevision) == true)));

    internal int EnqueueArchives(IEnumerable<GogArchiveDownload> plans, bool manualSelection = false)
    {
        lock (_gate)
        {
            if (!_loaded || _stopping || _persistenceFailed)
                return 0;

            var next = new List<DownloadJob>(_jobs);
            var added = 0;
            foreach (var requested in plans)
            {
                var plan = requested;
                var consent = _settings.ConfirmedGogCleanupConsent;
                plan = plan with
                {
                    CleanupConsent = plan.CleanupConsent == consent ? consent : null,
                    ImportedCleanupConsent = plan.CleanupConsent != null && plan.CleanupConsent == consent
                        ? _settings.ConfirmedGogImportedCleanupConsent : null
                };

                if (_settings.GameArchiveDisabled || !plan.IsValid || plan.Target != GogArchiveTarget.Capture(_settings) ||
                    plan.Reason == GogArchiveDownloadReason.RestrictedArchiveOffer && !manualSelection ||
                    manualSelection && IsManualArchiveDownloadPending(plan, next) ||
                    next.Any(job => !IsHistory(job.State) &&
                        (job.ArchiveDownload is { } existing && (existing.SameVariant(plan) || existing.SamePackage(plan)) ||
                         job.Store == DownloadStore.Gog && job.ArchiveTarget == plan.Target &&
                         job.GogPlan?.Components.Any(part => part.Product == plan.Product.Id &&
                            part.Platform == GogInstallerArchive.GetPlatformName(plan.Platform) &&
                            part.Revision == plan.ProviderRevision && part.Archive != null) == true)))
                    continue;

                var job = new DownloadJob(Guid.NewGuid(), "archive-" + plan.Product.Id, DownloadStore.Gog,
                    DownloadKind.OfflineInstaller, plan.ProviderRevision, false, false, false, DownloadState.Queued,
                    Platform: GogInstallerArchive.GetPlatformName(plan.Platform), StoreGameId: plan.Product.Id,
                    ArchiveTarget: plan.Target, ArchiveDownload: plan);
                next.RemoveAll(job => job.ArchiveDownload?.SameVariant(plan) == true && IsHistory(job.State));
                if (next.Count == DownloadQueueStore.Capacity)
                {
                    var history = next.FindIndex(CanRemoveHistory);
                    if (history < 0)
                        break;
                    next.RemoveAt(history);
                }

                // When a matching library update has not started yet, prepare the
                // archive first so that the ordinary managed download can reuse it.
                var consumer = next.FindIndex(other => other is { Store: DownloadStore.Gog, ArchiveDownload: null,
                    Kind: DownloadKind.Update, PayloadReady: false, State: DownloadState.Queued or DownloadState.WaitingForWindow or DownloadState.WaitingForSpace } &&
                    other.StoreGameId == plan.Product.Id && other.Revision == plan.ProviderRevision &&
                    other.ArchiveTarget == plan.Target);
                if (consumer < 0) next.Add(job);
                else next.Insert(consumer, job);
                added++;
            }
            return added > 0 && Save(next) ? added : 0;
        }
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
                    action == DownloadAction.Cancel && local.ActionPhase != LocalArchiveInstallPhase.Ready))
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
                    job = job with { ArchiveTarget = target, ArchiveInstallConsent = null, ArchiveImportedCleanupConsent = null };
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
                        PayloadReady = job.GogPlan is { Version: 2 }, GogPlan = job.GogPlan is { Version: 2 } ? job.GogPlan : null };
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

        lock (_gate)
        {
            if (_stopping || _persistenceFailed || GameplayPauseApplies || _active?.Id == id || _settings != settings ||
                !_jobs.Contains(job) || !CanRequestInstallation(job, _queuePaused))
                return false;
            if (!Update(job with { State = DownloadState.Queued, Reason = DownloadReason.None,
                Automatic = false, OverrideWindow = true, InstallRequested = true, PublishedArchiveGeneration = null, InstalledArchiveGeneration = null }))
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
                _itchCleanupRetries.Clear();
                _loaded = false;
            }
        }
    }

    private async Task RunAsync()
    {
        try
        {
            if (_itchDataRoot != null) LocalArchiveZipWork.Recover(_itchDataRoot);
            while (true)
            {
                DownloadJob? next = null;
                DownloadJob[]? completed = null;
                IReadOnlyList<DownloadJob>? itchCleanup = null;
                GogQueuedStagingRelease? gogStaging = null;
                GogQueuedStagingRelease? gogConfirmation = null;
                DownloadSettings settings;
                TimeSpan? wait = null;
                var probeVolume = false;
                var retireItch = false;
                lock (_gate)
                {
                    if (_stopping || _persistenceFailed)
                        return;
                    settings = _settings;
                    var archiveTarget = GogArchiveTarget.Capture(settings);
                    if (_archiveCleanupRequested && !_settings.GameArchiveDisabled && !_queuePaused && archiveTarget.IsConfirmed &&
                        (settings.ConfirmedGogCleanupConsent != null ||
                         _pendingArchiveJobs.Any(job => job.ArchiveTarget == archiveTarget)))
                    {
                        var now = _time.GetUtcNow();
                        if (_archiveRetryAt <= now)
                        {
                            probeVolume = _probeArchiveVolume;
                            completed = _pendingArchiveJobs.Where(job => job.ArchiveTarget == archiveTarget).ToArray();
                            if (_gogStagingTransfer != null)
                                gogStaging = _pendingGogStaging.FirstOrDefault(release => IsGogStagingReady(release, ref wait) &&
                                    completed.Any(job => job.Id == release.JobId));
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
                        List<DownloadJob>? due = null;
                        foreach (var job in _pendingItchCleanup)
                        {
                            if (_itchCleanupRetries.TryGetValue(job.Id, out var retry) && retry.RetryAt > now)
                                wait = Earlier(wait, retry.RetryAt - now);
                            else
                                (due ??= []).Add(job);
                        }
                        itchCleanup = due;
                    }
                    if (completed == null && gogStaging == null && itchCleanup == null)
                    {
                        if (_itchRetirementRequested && !_exclusiveInstallAccess)
                        {
                            var now = _time.GetUtcNow();
                            if (_itchRetirementRetryAt <= now)
                            {
                                _itchRetirementRequested = false;
                                retireItch = true;
                            }
                            else wait = Earlier(wait, _itchRetirementRetryAt - now);
                        }
                        if (!retireItch && _gogStagingTransfer != null)
                            gogStaging = _pendingGogStaging.FirstOrDefault(release => IsGogStagingReady(release, ref wait));
                        if (gogStaging == null && !retireItch && !settings.GameArchiveDisabled)
                            gogConfirmation = _pendingGogStaging.FirstOrDefault(release => release.AwaitingArchive == archiveTarget &&
                                (release.Direct == null || release.Direct.Published) && !CanReleaseGogStaging(release) &&
                                !_gogStagingLeaseRetry.ContainsKey(release.Path));
                        if (gogConfirmation != null && !_gogStagingConfirmation.TryBeginBackgroundConfirmation())
                            gogConfirmation = null;
                        if (gogStaging == null && gogConfirmation == null && !retireItch)
                        {
                            var selected = SelectJob(settings);
                            next = selected.Item1;
                            wait = Earlier(wait, selected.Item2);
                        }
                    }
                }

                if (completed != null)
                    await ProcessArchiveCompletionsAsync(settings, completed, probeVolume).ConfigureAwait(false);
                else if (itchCleanup != null)
                    ProcessItchCleanup(itchCleanup);
                else if (retireItch)
                    await ProcessItchArchiveRetirementAsync(settings).ConfigureAwait(false);
                else if (gogConfirmation != null)
                {
                    GogQueuedStagingRelease? confirmed = null;
                    try
                    {
                        if (TryReconcilePublishedGogArchive(gogConfirmation, settings))
                            confirmed = gogConfirmation;
                        else
                            lock (_gate) _gogStagingLeaseRetry.TryAdd(gogConfirmation.Path, (0, null));
                    }
                    finally
                    {
                        lock (_gate) _gogStagingConfirmation.EndBackgroundConfirmation(confirmed);
                    }
                }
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
                    var started = next;
                    lock (_gate)
                    {
                        if (_stopping || _persistenceFailed) return;
                        if (_settings != settings || SelectJob(settings).Item1 != next) continue;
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
        (!_settings.GameArchiveDisabled || release.AwaitingArchive == null && release.Archive == null) &&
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
        if (retry is { Attempts: 0, RetryAt: null })
            return true; // An earlier confirmation was blocked by a source consumer, now released.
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
                        if (confirmed.Archive is not { } archive || !CompletePendingStagingArchive(release, archive))
                        {
                            _gogStagingLeaseRetry[release.Path] = (1, null);
                            return false;
                        }
                        release = _pendingGogStaging.Single(entry => entry.Path == confirmed.Path);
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
            if (ReferenceEquals(pending, _pendingGogStaging) && jobs.SequenceEqual(_jobs))
                return false;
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
            var phase = ItchStagingCleanupPhase.SharedStaging;
            try
            {
                // The queue's original data volume must still be reachable before
                // absence in its shared staging can authorize a durable release.
                _store.VerifyLease();
                new ItchInstallation(_itchDataRoot!, job).ReleaseStaging(value => phase = value);
                released.Add(job.Id);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
            {
                DeferItchStagingCleanup(job, phase, exception);
            }
        }
        if (released.Count == 0)
            return;
        lock (_gate)
        {
            var remaining = _pendingItchCleanup.Where(job => !released.Contains(job.Id)).ToArray();
            if (Persist(_jobs, _queuePaused, itchCleanup: remaining))
            {
                _pendingItchCleanup = remaining;
                foreach (var id in released)
                    _itchCleanupRetries.Remove(id);
            }
        }
    }

    private void DeferItchStagingCleanup(DownloadJob job, ItchStagingCleanupPhase phase, Exception exception)
    {
        var failure = new ItchStagingCleanupFailure(exception.GetType().Name, (exception as ItchException)?.Failure,
            phase, exception.Data["LinuxErrno"] is int errno ? errno : exception.HResult);
        ItchStagingCleanupRetry? previous;
        int attempts;
        lock (_gate)
        {
            _itchCleanupRetries.TryGetValue(job.Id, out previous);
            var count = previous?.Attempts ?? 0;
            attempts = count < int.MaxValue ? count + 1 : count;
            var delay = ItchStagingRetryDelays[Math.Min(count, ItchStagingRetryDelays.Length - 1)];
            _itchCleanupRetries[job.Id] = new(attempts, _time.GetUtcNow() + delay, previous?.ReportedFailure);
        }
        if (previous?.ReportedFailure == failure)
            return;
        var context = new Dictionary<string, string>
        {
            ["JobId"] = job.Id.ToString("N"), ["Store"] = job.Store.ToString(), ["Kind"] = job.Kind.ToString(),
            ["ExceptionType"] = failure.ExceptionType, ["CleanupPhase"] = phase.ToString(),
            ["Attempt"] = attempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["ErrorCode"] = failure.ErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (failure.Failure is { } reason)
            context["ItchFailure"] = reason.ToString();
        try
        {
            _errors.Report(new ErrorReport("Itch.StagingCleanupDeferred", ErrorSeverity.Warning, nameof(DownloadManagerService),
                "Cleanup of a settled itch.io job is deferred. Its remaining work files stay protected.", Context: context));
            lock (_gate)
                _itchCleanupRetries[job.Id] = _itchCleanupRetries[job.Id] with { ReportedFailure = failure };
        }
        catch { /* Diagnostics must not interrupt shutdown or recovery. */ }
    }

    private async Task ProcessArchiveCompletionsAsync(DownloadSettings settings, DownloadJob[] completed, bool probeVolume)
    {
        Action<GogStagingReceiptWrite>? stagingReceiptReplacing;
        lock (_gate)
            stagingReceiptReplacing = _pendingGogStaging.Any(release => release.Archive?.RelativeReceipt != null)
                ? write => PrepareGogStagingReceipt(settings, write) : null;
        var run = probeVolume && !IsArchivePresent(settings)
            ? new GogArchiveCompletionRun(GogArchiveCleanupRun.VolumeUnavailable, [])
            : await _archiveHandoff!(settings, completed, () => CanRunArchiveHandoff(settings),
                stagingReceiptReplacing).ConfigureAwait(false);
        Dictionary<DownloadJob, DownloadJob> recover;
        lock (_gate)
            recover = _jobs.Where(job => ArchiveCompletionJob(job).CanRetryGogArchive)
                .ToDictionary(ArchiveCompletionJob, job => job);
        var recoveredReleases = run.Jobs.Where(job => job.CanRetryGogArchive).Distinct().ToDictionary(job => job,
            job => new GogArchiveManifestStore().RecoverCompletedStagingRelease(settings,
                recover.GetValueOrDefault(job, job), default));
        string[] retiredProducts = [];
        lock (_gate)
        {
            if (run.Jobs.Count != 0)
            {
                var acknowledged = new List<DownloadJob>();
                var releases = _pendingGogStaging;
                var next = _jobs.ToList();
                foreach (var completion in run.Jobs)
                {
                    if (completion.CanRetryGogArchive)
                    {
                        var job = recover.GetValueOrDefault(completion);
                        var release = recoveredReleases.GetValueOrDefault(completion);
                        var updated = MergeStagingRelease(releases, release);
                        if (updated == null)
                            continue;
                        var pendingStage = GogInstallerArchive.GetKnownStagingDirectory(job ?? completion) is { } stage &&
                            Directory.Exists(stage);
                        var index = job == null ? -1 : next.IndexOf(job);
                        // If the visible history was removed, keep an unresolved
                        // staging handoff until it has actual release evidence.
                        if (index < 0 && release == null && pendingStage)
                            continue;
                        releases = updated;
                        if (index >= 0)
                            next[index] = job! with { GogArchivePendingAfterInstall = false,
                                GogArchiveRetry = release != null || !pendingStage
                                    ? GogArchiveRetryStatus.Confirmed : GogArchiveRetryStatus.StagingProtected };
                    }
                    acknowledged.Add(completion);
                }
                var remaining = _pendingArchiveJobs.Except(acknowledged).ToArray();
                if ((acknowledged.Count != 0) &&
                    Persist(next, _queuePaused, remaining, gogStaging: releases))
                {
                    _pendingArchiveJobs = remaining;
                    _pendingGogStaging = releases;
                    SetJobs(next);
                    PublishChanged();
                    retiredProducts = acknowledged.Select(job => job.StoreGameId).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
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
        if (settings.GameArchiveDisabled)
        {
            var paused = _jobs.Select(job => IsWaiting(job.State) && (job.ArchiveDownload != null || job.Itch?.Archive != null ||
                job.Kind == DownloadKind.OfflineInstaller && job.Store == DownloadStore.Gog && !job.InstallRequested)
                    ? job with { State = DownloadState.Paused, Reason = DownloadReason.GameArchiveDisabled } : job).ToList();
            if (!_jobs.SequenceEqual(paused) && !Save(paused)) return (null, null);
        }
        foreach (var job in _jobs)
        {
            if (!IsWaiting(job.State) || _queuePaused && !CanRunDuringQueuePause(job) ||
                job.Automatic && settings.AutomaticUpdates == AutomaticUpdateMode.Disabled)
                continue;
            if ((job.Itch?.Replacement != null || job.LocalArchive is { Additional: true } or { Phase: LocalArchiveInstallPhase.Applied, NextFamilyStep: not null }) &&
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
            var finished = active.InterruptedJob ?? ((job.LocalArchive != null || current.Itch?.RunnerSelected == true ||
                job.Store == DownloadStore.Gog &&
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
            if (finished.LocalArchive is { Phase: LocalArchiveInstallPhase.Applied, Family: not null } localFamily)
                finished = SettleLocalFamily(finished, localFamily);
            else if (finished.LocalArchive is { Additional: true, Phase: LocalArchiveInstallPhase.Applied })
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
            if (job.Itch?.Replacement != null)
                finished = finished with { ItchCommitStarted = finished.State != DownloadState.Completed &&
                    (job.ItchCommitStarted || active.Installing && outcome.Reason is DownloadReason.ItchCommitPending or DownloadReason.InstallInterrupted) };

            if (finished.State is DownloadState.WaitingForSpace or DownloadState.WaitingForGame)
                _blockedUntil[job.Id] = _time.GetUtcNow() + BlockedRetryDelay;
            else
                _blockedUntil.Remove(job.Id);

            if (finished is { State: DownloadState.Completed, Kind: DownloadKind.OfflineInstaller } &&
                finished.ArchiveDownload != null &&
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
            var additional = job.LocalArchive is { Additional: true } or { Phase: LocalArchiveInstallPhase.Applied, NextFamilyStep: not null };
            if (GameplayPauseApplies || active.StopForGameplay || (job.Itch?.Replacement != null || additional) && IsPlayingLocked(job.ItemId))
            {
                active.InstallationDeferredForGameplay = true;
                return false;
            }
            if (_exclusiveInstallAccess || !additional && IsLocalAdditionalReserved(job.ItemId) ||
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
            if (job.Itch != null && _jobs.Find(current => current.Id == active.Id)?.Itch is { RunnerSelected: true } selected)
                job = job with { Itch = selected };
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

    internal bool RecordItchRunner(Guid id, string? runner)
    {
        lock (_gate)
        {
            if (_active is not { InterruptedJob: null } active || active.Id != id || _persistenceFailed ||
                _jobs.Find(job => job.Id == id) is not { State: DownloadState.Installing or DownloadState.Downloading,
                    Platform: "windows", Itch: { Replacement: null } plan } job)
                return false;
            var updated = job with { Itch = plan with { RunnerId = runner, RunnerSelected = true } };
            return DownloadQueueStore.IsValid(updated) && Update(updated);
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
        // A notification already waiting for the worker must be processed before
        // arming a timer for a delay that is about to be recalculated.
        if (wake.IsCompletedSuccessfully) return;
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

    private bool Save(List<DownloadJob> next, GogQueuedStagingRelease? stagingRelease = null)
    {
        for (var index = 0; index < next.Count; index++)
            next[index] = CompactGogHistory(next[index]);
        var old = _jobs.Select(ArchiveCompletionJob).Where(job => job.CanRetryGogArchive).ToHashSet();
        var additions = next.Select(ArchiveCompletionJob)
            .Where(job => job.CanRetryGogArchive && !old.Contains(job) && !_pendingArchiveJobs.Contains(job)).ToArray();
        var retryIds = additions.Where(job => job.CanRetryGogArchive).Select(job => job.Id).ToHashSet();
        var pending = additions.Length == 0 ? _pendingArchiveJobs :
            [.. _pendingArchiveJobs.Where(job => !retryIds.Contains(job.Id)),
                .. additions];
        var oldItch = _jobs.Where(job => job.HasItchStagingCleanup).Select(job => job.Id).ToHashSet();
        var pendingItchIds = _pendingItchCleanup.Select(job => job.Id).ToHashSet();
        var newItch = next.Where(job => job.HasItchStagingCleanup && !oldItch.Contains(job.Id) &&
            !pendingItchIds.Contains(job.Id)).ToArray();
        var itchCleanup = newItch.Length == 0 ? _pendingItchCleanup : [.. _pendingItchCleanup, .. newItch];
        var gogStaging = MergeStagingRelease(_pendingGogStaging, stagingRelease);
        if (gogStaging == null)
            return false;
        gogStaging = gogStaging.Select(ConfirmDirectStaging).ToArray();
        if (!Persist(next, _queuePaused, pending, itchCleanup: itchCleanup, gogStaging: gogStaging))
            return false;

        _pendingItchCleanup = itchCleanup;
        _pendingGogStaging = gogStaging;
        if (stagingRelease != null)
            _gogStagingLeaseRetry.Remove(stagingRelease.Path);
        var published = _jobs.Where(job => job.PublishedArchiveGeneration != null)
            .ToDictionary(job => job.Id, job => job.PublishedArchiveGeneration);
        var archivePublished = next.Any(job => job is { Store: DownloadStore.Gog, State: DownloadState.Completed,
            PublishedArchiveGeneration: not null } && published.GetValueOrDefault(job.Id) != job.PublishedArchiveGeneration);
        if (archivePublished || additions.Length > 0 ||
            SourcesReleased(_jobs, next, _archiveCleanupDeferred))
            ScheduleArchiveCleanup();
        if (_itchRetirementDeferred && SourcesReleased(_jobs, next, true))
            ScheduleItchArchiveCleanup();
        _pendingArchiveJobs = pending;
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

    private static DownloadJob ArchiveCompletionJob(DownloadJob job)
    {
        if (job.GogPlan is not { Version: 2, Local: null, Base.State: GogInstallComponentState.Applied })
            return job;
        // The base and each DLC acknowledge their own installation. The existing base cleanup
        // handoff needs only the base receipt, so it does not duplicate the family plan.
        return job with { GogPlan = null, State = DownloadState.Completed, Reason = DownloadReason.None,
            PendingInstallation = null, InstallRequested = false, OverrideWindow = false };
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
        IReadOnlyList<DownloadJob>? itchCleanup = null,
        IReadOnlyList<GogQueuedStagingRelease>? gogStaging = null)
    {
        if (!_loaded || _persistenceFailed || _removing is { } key &&
            jobs.Any(job => RemovalConflict(job) && !_jobs.Contains(job)))
            return false;
        try
        {
            _store.Save(jobs, isPaused, completions ?? _pendingArchiveJobs,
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
        WakeWorker();
        PublishChanged();
    }

    private void WakeWorker()
    {
        if (_wake.CurrentCount == 0)
            _wake.Release();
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
        job.InstallRequested && !job.Automatic && (job.Store == DownloadStore.Itch && job.OverrideWindow ||
            job.LocalArchive != null || job.GogPlan?.Local != null || HasPreparedGogInstaller(job) ||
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
        if (job.LocalArchive is { Phase: LocalArchiveInstallPhase.Applied, NextFamilyStep.Phase: LocalArchiveInstallPhase.Ready })
            return job with { State = DownloadState.Cancelled, Reason = DownloadReason.None, InstallRequested = false, OverrideWindow = false };
        if (job.GogPlan is { IsStandaloneDlc: true } standalone)
            return AbortGogFamily(job, standalone);
        if (job.GogPlan is { Version: 2, Decision: GogInstallDecision.Redownload } plan)
            return RestoreRepair(job with { GogPlan = plan with { Decision = GogInstallDecision.None },
                Reason = FamilyReason(plan) });
        if (job.RepairRequested)
            return RestoreRepair(job);
        // A direct itch.io installation also uses InstallRequested to bypass the queue pause.
        // Cancelling it must release the installation order even if no payload has been prepared.
        if (job.InstallRequested && job.Store != DownloadStore.Itch && job.State != DownloadState.InstallationPending)
            return RestorePendingInstallation(job);

        return job with
        {
            State = DownloadState.Cancelled, Reason = DownloadReason.None,
            InstallRequested = false, RepairRequested = false
        };
    }

    private static DownloadJob RestoreRepair(DownloadJob job) => job with
    {
        State = DownloadState.RepairRequired,
        Reason = job.Reason == DownloadReason.None ? DownloadReason.InstallInterrupted : job.Reason,
        OverrideWindow = false, InstallRequested = false, RepairRequested = false
    };

    private static DownloadJob RestorePendingInstallation(DownloadJob job) => job with
    {
        State = DownloadState.InstallationPending,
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
