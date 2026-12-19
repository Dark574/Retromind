using System;
using Retromind.Services.LocalArchive;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

internal enum DownloadQueueCheckpoint { BeforeDirectorySync, Synced }

internal sealed class GogQueueCapacityException() : IOException("The download queue cannot reserve space for installation results.");

internal sealed class DownloadQueueStore(string path, Action<DownloadQueueCheckpoint>? checkpoint = null) : IDisposable
{
    internal const int Capacity = 1000;
    private const int MaxQueueBytes = 2 * 1024 * 1024;
    private FileStream? _lease;
    private StoreDirectoryDeletionHelper.DirectoryIdentity _directory;
    private LinuxFileSystemHelper.EntryIdentity _leaseIdentity;

    internal sealed record QueueState(bool IsPaused, IReadOnlyList<DownloadJob> Jobs,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DownloadJob>? PendingArchiveJobs = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<GogArchiveLibraryCompletion>? PendingArchiveInstalls = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<DownloadJob>? PendingItchCleanup = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<GogQueuedStagingRelease>? PendingGogStaging = null);

    internal QueueState Load()
    {
        if (_lease != null)
            throw new InvalidOperationException("The download queue is already open.");
        _directory = StoreDirectoryDeletionHelper.PrepareDirectory(Path.GetDirectoryName(path)!);
        var leasePath = path + ".lock";
        var lease = StoreDirectoryDeletionHelper.ReadRegularChild(_directory, leasePath, singleLink: true);
        _lease = LinuxFileSystemHelper.OpenRegularFile(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            lease, out _leaseIdentity, exclusiveLease: true);
        try
        {
            VerifyLease();
            var entry = StoreDirectoryDeletionHelper.ReadRegularChild(_directory, path);
            if (entry == null)
                return new(false, []);

            using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
            if (stream.Length > MaxQueueBytes)
                throw new InvalidDataException("The download queue exceeds its size limit.");

            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            var state = root.ValueKind == JsonValueKind.Array
                ? new QueueState(false, root.Deserialize<DownloadJob[]>()!)
                : root.Deserialize<QueueState>();
            if (state?.Jobs is not { } jobs || jobs.Count > Capacity || jobs.Any(job => !IsValid(job)) ||
                jobs.Select(job => job.Id).Distinct().Count() != jobs.Count ||
                state.PendingArchiveJobs?.Any(job => !IsValid(job) || !job.HasCleanupCompletion) == true ||
                state.PendingItchCleanup?.Any(job => !IsValid(job) || !job.HasItchStagingCleanup) == true ||
                state.PendingItchCleanup?.Select(job => job.Id).Distinct().Count() != state.PendingItchCleanup?.Count ||
                state.PendingItchCleanup?.Any(pending => jobs.Any(job => job.Id == pending.Id && !job.HasItchStagingCleanup)) == true ||
                state.PendingArchiveInstalls?.Any(proof => proof?.IsValid != true) == true ||
                state.PendingArchiveInstalls?.Select(proof => proof.Archive).Distinct().Count() != state.PendingArchiveInstalls?.Count ||
                state.PendingGogStaging is { Count: > Capacity } ||
                state.PendingGogStaging?.Any(release => release?.IsValid != true) == true ||
                state.PendingGogStaging?.Select(release => release.Path).Distinct(StringComparer.Ordinal).Count() != state.PendingGogStaging?.Count)
                throw new InvalidDataException("The download queue could not be validated.");

            if (jobs.Any(job => job.HasCleanupCompletion || job.HasItchStagingCleanup) || state.PendingArchiveJobs?.Count > 0 ||
                state.PendingItchCleanup?.Count > 0 ||
                state.PendingArchiveInstalls?.Count > 0 || state.PendingGogStaging?.Count > 0)
            {
                using var parent = new LinuxFileSystemHelper.DirectoryHandle(_directory.Path, _directory.Entry);
                if (state.PendingGogStaging?.Count > 0)
                    GogArchivePublication.FlushFile(stream, path, null);
                parent.Flush();
                VerifyLease();
            }
            return state;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal void Save(IReadOnlyList<DownloadJob> jobs, bool isPaused = false,
        IReadOnlyList<DownloadJob>? pendingArchiveJobs = null, IReadOnlyList<GogArchiveLibraryCompletion>? pendingArchiveInstalls = null,
        IReadOnlyList<DownloadJob>? pendingItchCleanup = null, IReadOnlyList<GogQueuedStagingRelease>? pendingGogStaging = null)
    {
        if (_lease == null)
            throw new InvalidOperationException("The download queue is not open.");

        if (jobs.Count > Capacity)
            throw new InvalidDataException("The download queue exceeds its job limit.");
        if (pendingGogStaging is { Count: > Capacity })
            throw new GogQueueCapacityException();
        var staging = (pendingGogStaging ?? []).Select(release =>
            (release.JobId, release.Attempt, release.EvidenceId)).ToHashSet();
        foreach (var component in jobs.Where(job => job.KeepsPreparedGogSources).SelectMany(job => job.GogPlan!.Components))
            if (component.Staging is { } source && component.State is not (GogInstallComponentState.Applied or GogInstallComponentState.Skipped))
                staging.Add((source.Owner, source.Attempt, source.Evidence));
        if (staging.Count > Capacity)
            throw new GogQueueCapacityException();
        VerifyLease();
        var state = new QueueState(isPaused, jobs, pendingArchiveJobs, pendingArchiveInstalls,
            pendingItchCleanup, pendingGogStaging is { Count: > 0 } ? pendingGogStaging : null);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        var reserved = jobs.Where(job => job.KeepsPreparedGogSources && job.GogPlan is { IsCheckpointed: true })
            .Sum(job => ReservedFamilyBytes(job.GogPlan!)) +
            jobs.Count(job => job.LocalArchive is { Additional: false, Phase: LocalArchiveInstallPhase.Ready or LocalArchiveInstallPhase.Started or
                LocalArchiveInstallPhase.ChooseStart } && job.State != DownloadState.Cancelled) * 25_600L;
        if (reserved > 0 && bytes.Length + reserved > MaxQueueBytes)
            throw new GogQueueCapacityException();
        if (bytes.Length > MaxQueueBytes)
            throw new InvalidDataException("The download queue exceeds its size limit.");
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(_directory.Path, _directory.Entry);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(_directory, path, stream =>
        {
            stream.Write(bytes);
            if (pendingGogStaging is { Count: > 0 })
                GogArchivePublication.FlushFile((FileStream)stream, path, null);
            else
                ((FileStream)stream).Flush(flushToDisk: true);
        });
        checkpoint?.Invoke(DownloadQueueCheckpoint.BeforeDirectorySync);
        VerifyLease();
        parent.Flush();
        VerifyLease();
        checkpoint?.Invoke(DownloadQueueCheckpoint.Synced);
    }

    // Reserve room for the durable library receipt, the queued release and archive completion.
    // Multipart archive release proofs also contain an observation for each published file.
    internal static long ReservedFamilyBytes(GogPreparedInstallPlan plan) =>
        2048L + plan.Components.Where(part => part.State != GogInstallComponentState.Applied).Sum(part =>
            1850L + (part.Staging == null ? 0 : 520L * part.Installer!.Parts.Length));

    private void VerifyLease()
    {
        if (StoreDirectoryDeletionHelper.ReadRegularChild(_directory, path + ".lock", singleLink: true) != _leaseIdentity)
            throw new IOException("The download queue lease changed.");
    }

    internal static bool IsValid(DownloadJob? job) =>
        job != null && job.Id != Guid.Empty && IsIdentifier(job.ItemId) &&
        (job.ArchiveImportedCleanupConsent == null || job.ArchiveImportedCleanupConsent != Guid.Empty &&
            job.Store == DownloadStore.Gog && job.Kind == DownloadKind.Update && job.ArchiveDownload == null &&
            job.ArchiveInstallConsent != null && job.ArchiveTarget?.IsConfirmed == true) &&
        (job.Revision is "" || job.Revision is { Length: 64 } && job.Revision.All(Uri.IsHexDigit)) &&
        (job.PayloadRevision == null || job.Store == DownloadStore.Gog &&
            job.PayloadRevision.Length == 64 && job.PayloadRevision.All(Uri.IsHexDigit)) &&
        (job.GogPlan == null || job.PayloadReady && job.GogPlan.IsValidFor(job)) &&
        (job.Store == DownloadStore.Local ? job.LocalArchive?.IsValidFor(job) == true : job.LocalArchive == null) &&
        (job.PendingInstallation == null || job.PendingInstallation.IsValid) &&
        (job.InstalledArchiveGeneration == null || job.Store == DownloadStore.Gog &&
            GogArchiveInstallCompletion.IsDigest(job.InstalledArchiveGeneration)) &&
        (job.GogArchiveRetry == GogArchiveRetryStatus.None || Enum.IsDefined(job.GogArchiveRetry) &&
            job is { Store: DownloadStore.Gog, State: DownloadState.Completed, GogArchivePendingAfterInstall: false }) &&
        Enum.IsDefined(job.Store) && Enum.IsDefined(job.Kind) && Enum.IsDefined(job.State) && Enum.IsDefined(job.Reason) &&
        (job.Platform is null or "windows" or "linux") &&
        (job.StoreGameId == null || IsIdentifier(job.StoreGameId)) &&
        (!job.ItchCommitStarted || job is { Store: DownloadStore.Itch, Itch.Replacement: not null,
            State: not (DownloadState.Completed or DownloadState.Cancelled) }) &&
        (job.Store == DownloadStore.Itch
            ? job is { Automatic: false, Platform: "linux" or "windows", Itch.IsValid: true,
                ArchiveDownload: null, ArchiveTarget: null, PayloadRevision: null, RepairRequested: false } &&
              job.Kind == (job.Itch.Archive?.Only == true ? DownloadKind.OfflineInstaller :
                  job.Itch.Replacement == null ? DownloadKind.Installation : DownloadKind.Update) &&
              (job.Itch.Archive?.Only != true || !job.InstallRequested && job.PendingInstallation == null) &&
              long.TryParse(job.StoreGameId, System.Globalization.NumberStyles.None,
                  System.Globalization.CultureInfo.InvariantCulture, out var itchId) && itchId > 0
            : job.Itch == null && (job.Kind != DownloadKind.Installation || job.GogPlan?.Local != null || job.LocalArchive != null)) &&
        (job.Kind != DownloadKind.OfflineInstaller || job.Store == DownloadStore.Gog || job.Itch?.Archive?.Only == true) &&
        (!(job.GogArchivePendingAfterInstall || job.GogStagingCleanupProtected) || job.Store == DownloadStore.Gog) &&
        (job.GogRecoveryAttempt == 0 || job.GogRecoveryAttempt > 0 && job.Store == DownloadStore.Gog) &&
        (job.ArchiveTarget == null || job.Store == DownloadStore.Gog && job.ArchiveTarget.IsValid) &&
        (job.ArchiveInstallConsent == null || job.ArchiveInstallConsent != Guid.Empty &&
            job is { Store: DownloadStore.Gog, ArchiveTarget.IsConfirmed: true, ArchiveDownload: null }) &&
        (!job.PublicationBased || job.Store == DownloadStore.Gog && !job.AwaitingFirstStart &&
            job.CombinedInstallation == null && job.ArchiveFirstStartConsent == null && job.OriginalScope == null &&
            job.PreparedOriginals == null && job.PreparedDlcs == null && !job.ArchiveInstallAbandoned &&
            (job.ArchiveDownload == null || job.ArchiveDownload.PublicationBased)) &&
        (job.OriginalScope == null || job.ArchiveInstallConsent != null && job.OriginalScope.IsValid && job.OriginalScope.Operation == job.Id) &&
        (!job.AwaitingFirstStart || job.Store == DownloadStore.Gog && !job.PayloadReady && job.PayloadRevision == null &&
            !job.InstallRequested && job.PendingInstallation == null && job.State is
                DownloadState.Queued or DownloadState.WaitingForWindow or DownloadState.Paused or DownloadState.Cancelled) &&
        (job.CombinedInstallation == null || job.CombinedInstallation != Guid.Empty && job.CombinedInstallation != job.Id &&
            job.AwaitingFirstStart && job.ArchiveDownload is { CleanupInstallation: null }) &&
        (job.ArchiveFirstStartConsent == null || job.ArchiveFirstStartConsent != Guid.Empty &&
            job is { AwaitingFirstStart: true, ArchiveDownload: not null }) &&
        (job.PreparedDlcs is not { } dlcs || job is
            { Store: DownloadStore.Gog, Kind: DownloadKind.Update, ArchiveTarget.IsConfirmed: true, ArchiveDownload: null,
                PayloadReady: true, PayloadRevision: not null, Revision.Length: 64, StoreGameId: not null,
                Automatic: false, RepairRequested: false } &&
            (job.InstallRequested || job.GogPlan is { Version: 2, HasStarted: true }) &&
            dlcs.Consent != Guid.Empty && dlcs.Scope?.IsValid == true && dlcs.Scope.Operation != job.Id &&
            dlcs.Scope.Claims.All(c => c.ProductId != job.StoreGameId)) &&
        (job.PreparedOriginals is not { } prepared || job is
            { Store: DownloadStore.Gog, ArchiveTarget.IsConfirmed: true, ArchiveDownload: null,
                PayloadReady: true, PayloadRevision: not null, Revision.Length: 64 } &&
            prepared.Consent != Guid.Empty && (prepared.Generation == null ? prepared.VerifiedUtc == null :
                prepared.Generation.Length == 64 && prepared.Generation.All(Uri.IsHexDigit) && prepared.VerifiedUtc is { } verified && verified != default) &&
            (prepared.Applied == null || prepared.Applied.IsValid && prepared.Applied.Revision == job.Revision &&
                (job.State == DownloadState.Installing && job.PendingInstallation == prepared.Applied ||
                 job.State == DownloadState.Completed && (job.PendingInstallation == null || job.PendingInstallation == prepared.Applied))) &&
            prepared.Scope?.IsValid == true && (prepared.Generation == null || prepared.Scope.CanShareVariant) &&
            prepared.Scope.Claims.All(c => c.ProductId == job.StoreGameId &&
                (job.Platform == null || job.Platform == GogInstallerArchive.GetPlatformName(c.Variant.Platform)))) &&
        (!job.ArchiveInstallAbandoned || job.HasArchiveAbandonment) &&
        (!job.ArchiveInstallApplied || job is
            { State: DownloadState.Completed, ArchiveInstallConsent: not null, Revision.Length: 64,
                StoreGameId: not null, Platform: "windows" or "linux" }) &&
        (job.PublishedArchiveGeneration == null || job is
            { State: DownloadState.Completed, Kind: DownloadKind.OfflineInstaller, PublishedArchiveGeneration.Length: 64 } &&
            (job.ArchiveDownload != null || job.OriginalScope != null) &&
            job.PublishedArchiveGeneration.All(Uri.IsHexDigit)) &&
        (job.ArchiveDownload == null || job is
            { Store: DownloadStore.Gog, Kind: DownloadKind.OfflineInstaller, InstallRequested: false, RepairRequested: false,
                Automatic: false, PendingInstallation: null } &&
            job.ArchiveDownload.IsValid && job.ArchiveTarget == job.ArchiveDownload.Target &&
            job.StoreGameId == job.ArchiveDownload.Product.Id &&
            job.Platform == Retromind.Services.Stores.Gog.GogInstallerArchive.GetPlatformName(job.ArchiveDownload.Platform));

    internal static bool IsIdentifier(string? value) =>
        value is { Length: > 0 and <= 128 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    public void Dispose()
    {
        _lease?.Dispose();
        _lease = null;
    }
}
