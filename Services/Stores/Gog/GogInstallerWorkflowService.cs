using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogInstallerPayloadUnavailableException(Exception? inner = null)
    : IOException("The queued GOG installer payload is missing, invalid or unreadable.", inner);

internal enum GogInstallerWorkflowFailureStage
{
    None = 0,
    Download = 1,
    Execution = 2,
    Cancelled = 3,
    Storage = 4,
    PayloadUnavailable = 5
}

internal sealed record GogInstallerWorkflowRequest(
    MediaItem Item,
    string StoreGameId,
    string InstallPath,
    GogInstallPlatform Platform,
    GogInstallerPackage InstallerPackage,
    string StagingDirectory,
    GogWindowsInstallerPreference WindowsInstallerPreference,
    bool CreateDesktopShortcut,
    bool CreateStartMenuShortcuts,
    bool CleanInstall,
    bool UseTemporaryLinuxDestination,
    bool RequireLinuxPayloadChange,
    DownloadSettings? DownloadSettings = null,
    bool RequireCachedPayload = false,
    PrefixResolution? ResolvedPrefix = null,
    bool TrackBaseGameInstallation = false,
    bool ValidatePackageFiles = false,
    Func<string, Task<bool>>? IsInstallDirectoryReferenced = null,
    StoreDirectoryDeletionHelper.DirectoryIdentity? ConfirmedDirectory = null,
    string? PreparedPayloadRevision = null,
    GogArchiveInstallAuthorization? ArchiveInstallAuthorization = null,
    Guid? QueuedJob = null, int QueuedRecoveryAttempt = 0)
{
    internal bool IsDlc => !string.Equals(StoreGameId, InstallerPackage.GameId, StringComparison.Ordinal);
}

internal sealed record GogInstallerWorkflowResult(
    bool Success,
    GogInstallerWorkflowFailureStage FailureStage,
    string? ErrorMessage = null,
    GogDownloadedInstallerPackage? DownloadedPackage = null,
    bool ArchivePending = false,
    bool? PackageFilesVerified = null,
    bool PayloadMayBeIncomplete = false,
    StoreDirectoryDeletionHelper.DirectoryIdentity? InstallDirectory = null,
    GogInstallerStagingUse? StagingUse = null, string? ArchiveGeneration = null,
    Guid QueuedStagingEvidenceId = default, GogQueuedStagingRelease? QueuedStagingRelease = null,
    DownloadReason ArchiveFailure = DownloadReason.None);

/// <summary>
/// Coordinates the shared download and execution workflow for GOG base-game and DLC installers.
/// UI confirmation, dialogs, and media-item persistence remain with the application layer.
/// </summary>
public sealed partial class GogInstallerWorkflowService
{
    private static readonly object InstallerLogFileWriteLock = new();

    private readonly GogInstallService _installService;
    private readonly GogInstallerExecutionService _executionService;
    private readonly ProtonPrefixRelocationService _protonPrefixRelocationService;
    private readonly string _logRoot;

    public GogInstallerWorkflowService(
        GogInstallService installService,
        GogInstallerExecutionService executionService,
        ProtonPrefixRelocationService protonPrefixRelocationService)
        : this(installService, executionService, protonPrefixRelocationService,
            Path.Combine(AppPaths.DataRoot, "Logs", "GogInstall"))
    {
    }

    internal GogInstallerWorkflowService(
        GogInstallService installService,
        GogInstallerExecutionService executionService,
        ProtonPrefixRelocationService protonPrefixRelocationService,
        string logRoot)
    {
        _installService = installService ?? throw new ArgumentNullException(nameof(installService));
        _executionService = executionService ?? throw new ArgumentNullException(nameof(executionService));
        _protonPrefixRelocationService = protonPrefixRelocationService ??
                                         throw new ArgumentNullException(nameof(protonPrefixRelocationService));
        _logRoot = logRoot;
    }

    internal GogPreparedInstallSource OpenPreparedSource(DownloadSettings selection, GogPreparedInstallComponent component,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!component.IsValid)
            throw new GogInstallerPayloadUnavailableException();
        if (component.Archive == null)
            return GogPreparedInstallSource.OpenStaging(component);
        return new GogArchiveManifestStore(checks: _installService.ArchiveChecks).OpenPreparedArchive(selection, component, ct);
    }

    internal async Task<GogInstallerWorkflowResult> RunAsync(
        GogInstallerWorkflowRequest request,
        Action<string> appendLog,
        CancellationToken cancellationToken = default,
        Action? installationStarted = null,
        GogPreparedInstallSource? preparedSource = null,
        Func<GogInstallerStagingUse, bool, bool>? checkpointStaging = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(appendLog);

        await Task.Yield();
        StoreDirectoryDeletionHelper.DirectoryIdentity? install = null;
        GogInstallerStagingUse? stagingUse = null;
        LocalInstallerSource? nativeSource = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GameArchiveConfiguration.ConflictsWithInstallation(request.DownloadSettings, request.InstallPath, AppPaths.DataRoot))
                throw new IOException("The installation overlaps the game archive.");
            if (preparedSource == null)
            {
                request = request with { StagingDirectory = GetInstallStaging(request, out var interrupted) };
                if (interrupted != null)
                    appendLog(string.Format(CultureInfo.CurrentCulture, Strings.ResourceManager.GetString("Gog.Staging.Restarted", Strings.Culture) ??
                        "A fresh download was started because the interrupted transfer could not be verified. The earlier files are kept here.\n{0}", interrupted));
                stagingUse = GogInstallerStagingUse.Begin(request.StagingDirectory);
            }
            else
            {
                request = request with { StagingDirectory = preparedSource.Files.StagingDirectory, InstallerPackage = preparedSource.Package };
                GogInstallerArchive.EnsureSeparateFromInstallation(preparedSource.Lease.Root, request.InstallPath);
                VerifyPreparedSource();
                if (request.Platform == GogInstallPlatform.Linux)
                {
                    nativeSource = LocalInstallerSource.Inspect(preparedSource.Files.EntryFilePath);
                    if (nativeSource is not { Platform: LocalInstallPlatform.Linux })
                        throw new GogInstallerPayloadUnavailableException();
                    VerifyPreparedSource();
                }
            }
            if (request.IsDlc && (request.TrackBaseGameInstallation || request.CleanInstall || request.UseTemporaryLinuxDestination))
                throw new IOException("A GOG DLC cannot replace or clean the main-game installation.");
            if (request.CleanInstall)
            {
                var archivePath = request.DownloadSettings?.EffectiveGogArchiveDirectory;
                var archiveRoot = string.IsNullOrWhiteSpace(archivePath) ? GogInstallerArchive.DefaultRoot : AppPaths.ResolveDataPath(archivePath);
                if (StoreMutationSafety.Contains(request.InstallPath, archiveRoot) || StoreMutationSafety.Contains(archiveRoot, request.InstallPath) ||
                    StoreMutationSafety.Contains(request.InstallPath, GogInstallerArchive.QueueRoot) ||
                    StoreMutationSafety.Contains(GogInstallerArchive.QueueRoot, request.InstallPath))
                    throw new IOException($"Clean installation would overlap the installer archive or download queue: '{request.InstallPath}'.");
            }

            if (request.IsInstallDirectoryReferenced != null &&
                await request.IsInstallDirectoryReferenced(request.InstallPath).ConfigureAwait(false))
                throw new IOException(SharedDirectoryMessage(request.InstallPath));

            cancellationToken.ThrowIfCancellationRequested();
            if (request.ConfirmedDirectory is { } confirmed)
            {
                if (!FileSystemPathIdentity.Equals(confirmed.Path,
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.InstallPath))))
                    throw new IOException($"The game folder changed after confirmation: '{request.InstallPath}'.");
                confirmed.Verify();
                install = confirmed;
            }

            if (request.IsDlc)
            {
                var dlc = GogInstallDirectorySafety.CaptureDlcInstallDirectory(request.Item, request.StoreGameId,
                    request.InstallPath, cancellationToken);
                if (install != null && install != dlc)
                    throw new IOException($"The GOG DLC destination changed after confirmation: '{request.InstallPath}'.");
                install = dlc;
            }
            else if (request.TrackBaseGameInstallation || request.CleanInstall)
            {
                var assessment = GogInstallDirectorySafety.Assess(request.InstallPath, request.Item, rejectSymbolicLinks: false);
                if (!assessment.IsAllowed)
                    throw new IOException($"The GOG installation folder is unsafe or belongs to another item: '{request.InstallPath}'.");
                if (GogInstallPathHelper.TryResolveStoredPath(request.Item.CustomFields.GetValueOrDefault(
                        CustomFieldKeyHelper.StoreInstallPath), out var registered) &&
                    !PathsEqual(registered, assessment.FullPath) &&
                    (StoreMutationSafety.Contains(registered, assessment.FullPath) ||
                     StoreMutationSafety.Contains(assessment.FullPath, registered)))
                    throw new IOException($"The selected GOG folder overlaps its registered installation. Select '{registered}'.");
                if (assessment.Status != GogInstallDirectoryStatus.OwnedDirectory)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    GogInstallDirectorySafety.WriteMarker(assessment.FullPath, request.Item, incomplete: true, expected: install);
                }
            }

            if (install == null && Directory.Exists(request.InstallPath))
                install = StoreMutationSafety.CaptureInstallDirectory(request.InstallPath, removeRoot: false);
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(request.InstallPath, includeRoot: false);
            if (preparedSource == null)
                VerifyStaging(request.StagingDirectory, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return new(false, GogInstallerWorkflowFailureStage.Cancelled, "Installation cancelled by user.");
        }
        catch (GogInstallerPayloadUnavailableException ex)
        {
            return new(false, GogInstallerWorkflowFailureStage.PayloadUnavailable, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new(false, GogInstallerWorkflowFailureStage.Execution, ex.Message);
        }
        var package = request.InstallerPackage;
        var settings = request.DownloadSettings ?? new DownloadSettings();
        GogArchiveVolume? archiveVolume = null;
        GogArchiveDestination? registeredArchive = null;
        string? archive = null;
        string? legacyArchive = null;
        string? legacyGameArchive = null;
        string? archiveProblem = null;
        var archiveFailure = DownloadReason.None;
        if (!settings.GameArchiveDisabled && preparedSource?.Receipt == null)
        {
            try
            {
                archiveVolume = GogArchiveVolume.Validate(settings);
                var previous = GogInstallerArchive.GetPackageDirectory(settings, package, request.StoreGameId, request.Item.Title);
                var legacy = GogInstallerArchive.GetLegacyPackageDirectory(settings, package);
                archiveVolume.VerifyPath(previous);
                archiveVolume.VerifyPath(legacy);
                GogInstallerArchive.EnsureSeparateFromInstallation(previous, request.InstallPath);
                GogInstallerArchive.EnsureSeparateFromInstallation(legacy, request.InstallPath);
                legacyArchive = legacy;
                if (archiveVolume.ArchiveId != null)
                {
                    legacyGameArchive = previous;
                    registeredArchive = await _installService.ResolveArchiveDestinationAsync(settings, archiveVolume, package,
                        request.StoreGameId, cancellationToken, request.InstallPath,
                        allowProviderLookup: preparedSource == null).ConfigureAwait(false);
                }
                archive = registeredArchive?.FullPath ?? previous;
                archiveVolume.VerifyPath(archive);
                GogInstallerArchive.EnsureSeparateFromInstallation(archive, request.InstallPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                archive = null;
                registeredArchive = null;
                if (ex is not GogArchivePublicationDeferred { Reason: DownloadReason.ArchiveAssignmentRequired or DownloadReason.GogArchiveFolderConflict })
                {
                    legacyGameArchive = null;
                    legacyArchive = null;
                    archiveVolume = null;
                }
                archiveFailure = ex is GogArchiveVolumeException or GogArchivePublicationDeferred
                    ? GogArchivePublication.FailureReason(ex)
                    : GogArchivePublication.StorageFailure(ex) ?? DownloadReason.ArchiveVolumeUnverified;
                archiveProblem = GogArchiveVolume.Message(archiveFailure);
                if (settings.EffectiveKeepGogInstallers)
                    appendLog($"[Storage] {archiveProblem}");
            }
        }

        var spaceAssessment = preparedSource == null
            ? GogInstallSpaceService.Assess(request.InstallerPackage, request.StagingDirectory, request.InstallPath)
            : null;
        if (spaceAssessment?.Status == GogInstallSpaceStatus.InsufficientForDownload)
        {
            var message = BuildInsufficientSpaceMessage(spaceAssessment);
            appendLog($"[Storage] {message}");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Storage,
                message);
        }

        appendLog(request.RequireCachedPayload
            ? "[Download] Preparing the verified local installer..."
            : "[Download] Starting installer download...");
        var reusableStagingFiles = preparedSource == null
            ? CountExistingStagedInstallerFiles(request.InstallerPackage, request.StagingDirectory) : 0;
        if (reusableStagingFiles > 0)
        {
            appendLog(
                $"[Download] Validating {reusableStagingFiles}/{request.InstallerPackage.Files.Count} staged installer file(s) for reuse.");
        }

        GogDownloadedInstallerPackage downloadedPackage;
        var archivePending = false;
        string? archiveGeneration = null;
        GogStagingArchiveProof? confirmedArchive = null;
        Guid queuedEvidenceId = Guid.Empty;
        try
        {
            if (preparedSource != null)
            {
                VerifyPreparedSource();
                downloadedPackage = preparedSource.Files;
                queuedEvidenceId = downloadedPackage.StagingEvidenceId ?? Guid.Empty;
                if (preparedSource.Receipt is { } receipt)
                    archiveGeneration = receipt.GenerationId;
            }
            else
            {
                var queuedStaging = GogInstallerArchive.GetStagingDirectory(package, request.QueuedJob, request.QueuedRecoveryAttempt);
                queuedEvidenceId = GogStagingEvidence.ReadId(queuedStaging, package, request.PreparedPayloadRevision, request.QueuedJob) ?? Guid.Empty;
                var priorStagingRoot = Path.Combine(request.InstallPath, ".retromind-gog-installers",
                    package.GameId, GogInstallerArchive.GetPlatformName(package.Platform));
                var legacyStaging = FileSystemPathIdentity.Equals(Path.GetDirectoryName(request.StagingDirectory), priorStagingRoot)
                    ? priorStagingRoot : null;
                var limiter = settings.BytesPerSecond > 0
                    ? new DownloadRateLimiter(settings.BytesPerSecond, TimeProvider.System)
                    : null;
                var prepared = request.RequireCachedPayload ? request.PreparedPayloadRevision : null;
                try
                {
                    downloadedPackage = await PrepareAsync(archive ?? legacyGameArchive, legacyArchive, archiveVolume).ConfigureAwait(false);
                }
                catch (IOException ex) when (ex is GogArchiveVolumeException or GogArchivePublicationDeferred)
                {
                    archive = null;
                    legacyArchive = null;
                    archiveVolume = null;
                    registeredArchive = null;
                    archiveProblem = ex.Message;
                    downloadedPackage = await PrepareAsync(null, null, null).ConfigureAwait(false);
                }

                Task<GogDownloadedInstallerPackage> PrepareAsync(string? currentArchive, string? oldArchive, GogArchiveVolume? volume) =>
                    _installService.DownloadInstallerPackageAsync(
                        package, request.StagingDirectory, CreateDownloadProgress(appendLog), limiter, queuedStaging,
                        cancellationToken, archiveDirectory: currentArchive, requireCachedPayload: request.RequireCachedPayload,
                        legacyArchiveDirectory: oldArchive, preparedPayloadRevision: prepared,
                        legacyStagingDirectory: legacyStaging, archiveVolume: volume,
                        registeredArchive: currentArchive == null ? null : registeredArchive,
                        legacyGameDirectory: currentArchive == null ? null : legacyGameArchive,
                        protectArchiveStaging: settings.EffectiveKeepGogInstallers, prepareForInstallation: true);
            }

            appendLog("[Download] " + (downloadedPackage.LocalPayload == null
                ? GogArchiveStrings.Get("Publication.ProviderVerified", "Installer download complete. GOG checksums match.")
                : GogArchiveStrings.Get("Publication.LocallyVerified", "Installer download complete. Local SHA-256 evidence recorded.")));
            if (settings.EffectiveKeepGogInstallers && preparedSource?.Receipt == null)
            {
                try
                {
                    if (archive == null)
                        throw new GogArchivePublicationDeferred(archiveFailure == DownloadReason.None
                            ? DownloadReason.ArchiveVolumeUnverified : archiveFailure);
                    var existing = registeredArchive == null
                        ? await _installService.FindArchivedPackageAsync(package, archive, null, cancellationToken,
                            downloadedPackage.LocalPayload?.Revision, archiveVolume, confirmDurability: true,
                            confirmed: proof => confirmedArchive = proof).ConfigureAwait(false)
                        : null;
                    var archivedDirectory = existing ?? await _installService.ArchivePackageAsync(package, archive, downloadedPackage,
                        cancellationToken, archiveVolume: archiveVolume, registeredArchive: registeredArchive,
                        installAuthorization: request.ArchiveInstallAuthorization,
                        publishedReceipt: receipt => archiveGeneration = receipt.GenerationId,
                        confirmedStaging: proof => confirmedArchive = proof).ConfigureAwait(false);
                    appendLog($"[Storage] Offline installer archive: {archivedDirectory}");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    archiveFailure = GogArchivePublication.FailureReason(ex);
                    var reason = GogArchiveVolume.Message(archiveFailure);
                    var message = Strings.ResourceManager.GetString("Downloads.ArchivePendingFormat", Strings.Culture) ??
                        "The verified installer is available in staging. {0}";
                    appendLog("[Storage] " + string.Format(message, reason));
                    archivePending = true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine("[GOG] Installer download cancelled by user.");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Cancelled,
                "Installation cancelled by user.");
        }
        catch (GogInstallerPayloadUnavailableException ex)
        {
            return new GogInstallerWorkflowResult(false, GogInstallerWorkflowFailureStage.PayloadUnavailable, ex.Message);
        }
        catch (GogInsufficientDiskSpaceException ex)
        {
            Debug.WriteLine($"[GOG] Installer download stopped because free space is insufficient: {ex.Message}");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Storage,
                ex.Message);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Installer download failed: {ex.Message}");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Download,
                ex.Message);
        }

        stagingUse?.Capture(downloadedPackage, package, confirmedArchive, archiveFailure: archivePending ? archiveFailure : DownloadReason.None);
        try
        {
            if (stagingUse != null && checkpointStaging?.Invoke(stagingUse, archivePending) == false)
                throw new GogQueueCapacityException();
            VerifyPreparedSource();
            installationStarted?.Invoke();
        }
        catch (GogInstallerPayloadUnavailableException ex)
        {
            return new(false, GogInstallerWorkflowFailureStage.PayloadUnavailable, ex.Message);
        }
        catch (IOException ex)
        {
            return new(false, GogInstallerWorkflowFailureStage.Storage, ex.Message);
        }
        appendLog("[Install] Starting installer execution...");
        var executionResult = await RunDownloadedInstallerAsync(
                request,
                downloadedPackage,
                appendLog,
                install,
                cancellationToken, preparedSource == null ? null : VerifyPreparedSource, nativeSource, archiveFailure)
            .ConfigureAwait(false);
        var queuedRelease = executionResult.Success && queuedEvidenceId != Guid.Empty &&
            request.QueuedJob is { } job && request.PreparedPayloadRevision is { } payload
            ? GogQueuedStagingRelease.Capture(package, job, request.QueuedRecoveryAttempt, queuedEvidenceId, payload,
                archivePending ? null : confirmedArchive, settings, awaitingArchive: archivePending)
            : null;
        return executionResult with { DownloadedPackage = downloadedPackage, ArchivePending = archivePending, StagingUse = stagingUse,
            ArchiveGeneration = executionResult.Success && !archivePending ? archiveGeneration : null,
            QueuedStagingEvidenceId = queuedEvidenceId, QueuedStagingRelease = queuedRelease,
            ArchiveFailure = archivePending ? archiveFailure : DownloadReason.None };

        void VerifyPreparedSource()
        {
            try { preparedSource?.Lease.Verify(); nativeSource?.Verify(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GogInstallerPayloadUnavailableException(ex);
            }
        }
    }

    // A fresh install can reuse provider-verified files, but cannot replace a different retained snapshot.
    private static string GetInstallStaging(GogInstallerWorkflowRequest request, out string? interrupted)
    {
        interrupted = null;
        var revision = GogInstallerArchive.GetRevision(request.InstallerPackage);
        var providerIdentified = GogInstallerFingerprint.HasProviderIdentity(request.InstallerPackage);
        var reusablePayload = request.RequireCachedPayload ? request.PreparedPayloadRevision
            : providerIdentified ? revision : null;
        var directory = request.StagingDirectory;
        for (var attempt = 1; ; attempt++)
        {
            if (GogInterruptedStaging.RequiresFreshAttempt(request.InstallerPackage, directory))
            {
                interrupted = directory;
            }
            else if (GogInstallerPayload.HasArchiveRetry(directory))
            {
                if (reusablePayload != null && GogInstallerPayload.ReadArchiveRetryRevision(directory) == reusablePayload)
                    return directory;
                if (GogInstallerPayload.HasReservedArchiveRetry(directory) &&
                    GogInstallerArchive.EnsureSafeFile(GogInstallerPayload.ReceiptPath(directory, revision)) == null &&
                    (providerIdentified || !GogInstallerPayload.HasAllStagedParts(request.InstallerPackage, directory)))
                    return directory;
            }
            else if (providerIdentified ||
                     GogInstallerArchive.EnsureSafeFile(GogInstallerPayload.ReceiptPath(directory, revision)) == null)
            {
                return directory;
            }
            directory = request.StagingDirectory + ".pending-" + attempt.ToString(CultureInfo.InvariantCulture);
        }
    }

    internal static bool HasPendingArchives(string stagingDirectory) =>
        PendingArchiveDirectories(stagingDirectory).Any();

    private static IEnumerable<string> PendingArchiveDirectories(string stagingDirectory)
    {
        if (HasRetryablePayload(stagingDirectory))
            yield return stagingDirectory;

        var parent = Path.GetDirectoryName(stagingDirectory)!;
        GogInstallerArchive.EnsureSafeDirectory(parent);
        if (!Directory.Exists(parent))
            yield break;

        var prefix = Path.GetFileName(stagingDirectory) + ".pending-";
        foreach (var directory in Directory.EnumerateDirectories(parent, prefix + "*"))
        {
            var name = Path.GetFileName(directory);
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name[prefix.Length..].All(char.IsAsciiDigit) &&
                HasRetryablePayload(directory))
                yield return directory;
        }

        static bool HasRetryablePayload(string directory) =>
            GogInstallerPayload.ReadArchiveRetryRevision(directory) != null ||
            GogInstallerPayload.HasReservedArchiveRetry(directory) &&
            Directory.EnumerateFiles(directory, ".retromind-gog-payload-v1-*.json")
                .Any(path => GogInstallerArchive.EnsureSafeFile(path) != null);
    }

    // Archival recovery consumes a local receipt. It never uses the current download link or starts an installer.
    internal async Task<int> RetryPendingArchivesAsync(GogInstallerPackage package, string stagingDirectory,
        string installPath, string baseGameId, string gameTitle, DownloadSettings settings, CancellationToken ct,
        Action<GogStagingCleanup>? onCleanup = null)
    {
        var volume = GogArchiveVolume.Validate(settings);
        var registered = volume.ArchiveId == null ? null : await _installService.ResolveArchiveDestinationAsync(settings, volume,
            package, baseGameId, ct, installPath).ConfigureAwait(false);
        var destination = registered?.FullPath ?? GogInstallerArchive.GetPackageDirectory(settings, package, baseGameId, gameTitle);
        GogInstallerArchive.EnsureSeparateFromInstallation(destination, installPath);
        var count = 0;
        foreach (var directory in PendingArchiveDirectories(stagingDirectory))
        {
            ct.ThrowIfCancellationRequested();
            if (!StoreMutationSafety.Contains(Path.Combine(installPath, ".retromind-gog-installers"), directory))
                throw new IOException("Archive retry source is outside the game's installer staging.");
            VerifyStaging(directory, ct);
            var payloadRevision = GogInstallerPayload.ReadArchiveRetryRevision(directory) ??
                await GogInstallerPayload.ReadStagedReceiptRevisionAsync(package, directory, ct).ConfigureAwait(false);
            if (payloadRevision == null)
                continue;

            GogInstallerPayload? localPayload = null;
            if (GogInstallerFingerprint.HasProviderIdentity(package))
            {
                if (!await _installService.VerifyStagedPackageAsync(package, directory, payloadRevision, ct).ConfigureAwait(false))
                    continue;
            }
            else
            {
                localPayload = await GogInstallerPayload.VerifyAsync(package, directory, payloadRevision, ct).ConfigureAwait(false);
                if (localPayload == null)
                    continue;
            }

            var files = GogInstallerArchive.GetSafeFileNames(package).Select(name => Path.Combine(directory, name)).ToArray();
            var staged = new GogDownloadedInstallerPackage(directory, files[0], files) { LocalPayload = localPayload };
            GogStagingArchiveProof? confirmed = null;
            await _installService.ArchivePackageAsync(package, destination, staged, ct, archiveVolume: volume,
                registeredArchive: registered, confirmedStaging: proof => confirmed = proof).ConfigureAwait(false);
            var queued = confirmed == null ? null : _installService.StagingArchiveConfirmed?.Invoke(directory, confirmed, settings);
            var cleanup = queued switch
            {
                true => new GogStagingCleanup(directory, GogStagingCleanupStatus.Deferred),
                false => new GogStagingCleanup(directory, GogStagingCleanupStatus.Protected, Protection: GogStagingProtection.ArchiveUnconfirmed),
                null => DeleteStagingDirectoryBestEffort(directory, package, archive: confirmed)
            };
            onCleanup?.Invoke(cleanup);
            count++;
        }

        return count;
    }

    internal static GogStagingCleanup DeleteStagingDirectoryBestEffort(string? stagingDirectory,
        GogInstallerPackage? package = null, Guid? evidenceId = null, GogStagingArchiveProof? archive = null,
        LinuxFileSystemHelper.FileStamp? evidenceStamp = null)
    {
        if (string.IsNullOrWhiteSpace(stagingDirectory))
            return new(string.Empty, GogStagingCleanupStatus.Missing);

        try
        {
            var fullPath = Path.GetFullPath(stagingDirectory);
            var marker = $"{Path.DirectorySeparatorChar}.retromind-gog-installers{Path.DirectorySeparatorChar}";
            if (!fullPath.Contains(marker, FileSystemPathIdentity.Comparison))
                return new(fullPath, GogStagingCleanupStatus.Incomplete, "The path is outside managed installer staging.");
            return GogStagingCleanup.RemoveDirectory(fullPath, package, evidenceId, archive, evidenceStamp: evidenceStamp);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return new(stagingDirectory, GogStagingCleanupStatus.Incomplete, ex.Message);
        }
    }

    internal static int CountExistingStagedInstallerFiles(
        GogInstallerPackage package,
        string stagingDirectory)
    {
        if (package.Files.Count == 0 ||
            string.IsNullOrWhiteSpace(stagingDirectory) ||
            !Directory.Exists(stagingDirectory))
        {
            return 0;
        }

        var existing = 0;
        foreach (var file in package.Files)
        {
            var fileName = GogInstallerStagingPathHelper.SanitizeFileName(file.FileName);
            if (File.Exists(Path.Combine(stagingDirectory, fileName)))
                existing++;
        }

        return existing;
    }

    internal static string BuildDownloadProgressLine(GogInstallerDownloadProgress progress)
    {
        var filePercent = CalculateProgressPercent(
            progress.BytesDownloadedCurrentFile,
            progress.BytesTotalCurrentFile);
        var overallPercent = CalculateProgressPercent(
            progress.BytesDownloadedOverall,
            progress.BytesTotalOverall);

        var filePart = $"{progress.FileIndex}/{progress.FileCount} {progress.FileName}";
        var fileBytes = progress.BytesTotalCurrentFile.HasValue && progress.BytesTotalCurrentFile.Value > 0
            ? $"{GogInstallSpaceService.FormatByteSize(progress.BytesDownloadedCurrentFile)} / {GogInstallSpaceService.FormatByteSize(progress.BytesTotalCurrentFile.Value)}"
            : GogInstallSpaceService.FormatByteSize(progress.BytesDownloadedCurrentFile);
        var fileProgress = filePercent >= 0 ? $"{filePercent}% ({fileBytes})" : fileBytes;

        var overallProgress = progress.BytesTotalOverall.HasValue && progress.BytesTotalOverall.Value > 0
            ? overallPercent >= 0
                ? $"{overallPercent}% ({GogInstallSpaceService.FormatByteSize(progress.BytesDownloadedOverall)} / {GogInstallSpaceService.FormatByteSize(progress.BytesTotalOverall.Value)})"
                : $"{GogInstallSpaceService.FormatByteSize(progress.BytesDownloadedOverall)} / {GogInstallSpaceService.FormatByteSize(progress.BytesTotalOverall.Value)}"
            : GogInstallSpaceService.FormatByteSize(progress.BytesDownloadedOverall);

        return $"Download {filePart}: {fileProgress} | Overall: {overallProgress}";
    }

    private async Task<GogInstallerWorkflowResult> RunDownloadedInstallerAsync(
        GogInstallerWorkflowRequest request,
        GogDownloadedInstallerPackage downloadedPackage,
        Action<string> appendLog,
        StoreDirectoryDeletionHelper.DirectoryIdentity? install,
        CancellationToken cancellationToken, Action? verifySource, LocalInstallerSource? nativeSource,
        DownloadReason archiveFailure)
    {
        string? installerLogPath = null;
        var installerMayHaveChangedPayload = false;
        var cleaningStarted = false;
        void AppendInstallerLog(string line)
        {
            if (installerLogPath != null)
                TryAppendLineToInstallerLogFile(installerLogPath, line);
            appendLog(line);
        }

        try
        {
            var logDirectory = CreateInstallerLogDirectory(appendLog);
            installerLogPath = Path.Combine(logDirectory, "retromind-install.log");
            InitializeInstallerLogFile(installerLogPath, request.InstallPath, downloadedPackage.StagingDirectory);
            if (request.DownloadSettings?.EffectiveKeepGogInstallers == true)
                TryAppendLineToInstallerLogFile(installerLogPath, archiveFailure == DownloadReason.None
                    ? "[Storage] Archive publication confirmed."
                    : $"[Storage] Archive pending ({archiveFailure}): {GogArchiveVolume.Message(archiveFailure)}");
            AppendInstallerLog($"Detailed log file: {installerLogPath}");

            var windowsPrefix = request.Platform == GogInstallPlatform.Windows
                ? request.ResolvedPrefix ?? _executionService.ResolveWindowsPrefix(
                    request.StoreGameId, request.Item.Title, request.Item.PrefixPath)
                : null;
            if (windowsPrefix is { } windows && (!windows.CanPrepare ||
                windows.FromOverride && !WinePrefixService.StillSelectsSameTree(windows)))
                return Fail("The Windows prefix could not be safely selected. Check the prefix layout and overrides.");
            if (request.CleanInstall && windowsPrefix?.ResolvedWindowsPrefix is { } prefixPath)
            {
                var installPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.InstallPath));
                if (IsSubPathOfOrEqual(prefixPath, installPath) ||
                    IsSubPathOfOrEqual(windowsPrefix.CompatRoot, installPath))
                    return Fail("The Windows prefix is inside the game directory. A clean installation would delete it.");
            }

            await VerifyInstallMutationAsync().ConfigureAwait(false);
            Directory.CreateDirectory(request.InstallPath);
            install ??= StoreMutationSafety.CaptureInstallDirectory(request.InstallPath, removeRoot: false);
            if (verifySource == null)
                VerifyStaging(downloadedPackage.StagingDirectory, cancellationToken);
            else
                verifySource();
            var staging = StoreDirectoryDeletionHelper.CaptureDirectory(downloadedPackage.StagingDirectory);

            void PrepareCleanTarget()
            {
                AppendInstallerLog("Clean install requested: removing existing target files.");
                if (!TryPrepareCleanInstallDirectory(
                        request.Item,
                        install.Value,
                        staging,
                        AppendInstallerLog,
                        cancellationToken,
                        () => cleaningStarted = true,
                        out var cleanError))
                    throw new IOException(cleanError ?? "Clean install preparation failed.");
            }

            GogInstallerExecutionResult result;
            if (request.Platform == GogInstallPlatform.Linux)
            {
                await VerifyInstallMutationAsync().ConfigureAwait(false);
                if (request.CleanInstall)
                    PrepareCleanTarget();
                MarkBaseGameIncomplete();
                result = await _executionService.RunLinuxAsync(
                        new GogLinuxInstallerExecutionRequest(
                            request.StoreGameId,
                            request.InstallPath,
                            downloadedPackage,
                            request.UseTemporaryLinuxDestination,
                            request.RequireLinuxPayloadChange,
                            install,
                            VerifyInstallMutationAsync,
                            () => installerMayHaveChangedPayload = true,
                            nativeSource),
                        AppendInstallerLog,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                var winePath = EmulatorResolverHelper.ResolveSystemWine();
                if (string.IsNullOrWhiteSpace(winePath))
                    return Fail("Windows installation requires a system wine version.");

                foreach (var line in WinePrefixService.Describe(windowsPrefix!))
                    AppendInstallerLog($"[Windows prefix] {line}");
                var prefixRepair = _protonPrefixRelocationService.Repair(request.Item, windowsPrefix);
                if (prefixRepair.IsProtonManagedPrefix)
                {
                    if (prefixRepair.RepairedLinks > 0)
                    {
                        AppendInstallerLog(
                            $"[Windows prefix] Repaired {prefixRepair.RepairedLinks} relocated Proton runtime link(s).");
                    }

                    if (prefixRepair.FailedLinks > 0)
                    {
                        return Fail(
                            $"Could not repair {prefixRepair.FailedLinks} relocated Proton prefix link(s).");
                    }

                    if (prefixRepair.ProtonRootPath == null && prefixRepair.UnresolvedLinks > 0)
                    {
                        return Fail(
                            "The existing prefix contains relocated Proton links, but its configured Proton runner is unavailable.");
                    }

                    if (prefixRepair.UnresolvedLinks > 0)
                    {
                        AppendInstallerLog(
                            $"[Windows prefix] Warning: {prefixRepair.UnresolvedLinks} obsolete Proton link(s) " +
                            "have no equivalent in the selected runner.");
                    }
                }

                await VerifyInstallMutationAsync().ConfigureAwait(false);
                result = await Task.Run(() => _executionService.RunWindowsAsync(
                        new GogWindowsInstallerExecutionRequest(
                            request.StoreGameId,
                            request.Item.Title,
                            request.Item.PrefixPath,
                            request.InstallPath,
                            winePath,
                            downloadedPackage,
                            request.WindowsInstallerPreference,
                            request.CreateDesktopShortcut,
                            request.CreateStartMenuShortcuts,
                            windowsPrefix,
                            logDirectory,
                            request.ValidatePackageFiles,
                            request.TrackBaseGameInstallation ? request.Item.Id : null,
                            install,
                            VerifyInstallMutationAsync,
                            () =>
                            {
                                if (!installerMayHaveChangedPayload)
                                    MarkBaseGameIncomplete();
                                installerMayHaveChangedPayload = true;
                            },
                            PrepareTarget: request.CleanInstall ? PrepareCleanTarget : null),
                        AppendInstallerLog,
                        cancellationToken), cancellationToken)
                    .ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            verifySource?.Invoke();
            install.Value.Verify();
            return result.Success
                ? new GogInstallerWorkflowResult(true, GogInstallerWorkflowFailureStage.None,
                    PackageFilesVerified: result.PackageFilesVerified, InstallDirectory: install)
                : Fail(result.ErrorMessage);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            Debug.WriteLine($"[GOG] Installer execution failed: {ex.Message}");
            return Fail($"Executable not found: {ex.Message}");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 13)
        {
            Debug.WriteLine($"[GOG] Installer execution failed: {ex.Message}");
            return Fail($"Permission denied while starting installer: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            AppendInstallerLog("Installer execution cancelled by user.");
            LogIncompleteState();
            Debug.WriteLine("[GOG] Installer execution cancelled by user.");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Cancelled,
                "Installation cancelled by user.", PayloadMayBeIncomplete: installerMayHaveChangedPayload || cleaningStarted);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Installer execution failed: {ex.Message}");
            return Fail(ex.Message);
        }

        async Task VerifyInstallMutationAsync()
        {
            verifySource?.Invoke();
            if (request.IsInstallDirectoryReferenced != null &&
                await request.IsInstallDirectoryReferenced(request.InstallPath).ConfigureAwait(false))
                throw new IOException(SharedDirectoryMessage(request.InstallPath));

            cancellationToken.ThrowIfCancellationRequested();
            install?.Verify();
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(request.InstallPath, includeRoot: false);
            if (request.IsDlc && GogInstallDirectorySafety.CaptureDlcInstallDirectory(request.Item, request.StoreGameId,
                    request.InstallPath, cancellationToken) != install)
                throw new IOException($"The GOG DLC destination changed: '{request.InstallPath}'.");
            if ((request.TrackBaseGameInstallation || request.CleanInstall) &&
                !GogInstallDirectorySafety.HasOwnershipMarker(request.InstallPath, request.Item))
                throw new IOException($"The GOG ownership marker changed: '{request.InstallPath}'.");
        }

        void MarkBaseGameIncomplete()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.TrackBaseGameInstallation && !request.CleanInstall)
                GogInstallDirectorySafety.WriteMarker(request.InstallPath, request.Item, incomplete: true, expected: install);
        }

        GogInstallerWorkflowResult Fail(string? message)
        {
            AppendInstallerLog($"[Install] {message ?? "Installer execution failed."}");
            LogIncompleteState();
            return new GogInstallerWorkflowResult(false, GogInstallerWorkflowFailureStage.Execution, message,
                PayloadMayBeIncomplete: installerMayHaveChangedPayload || cleaningStarted);
        }

        void LogIncompleteState()
        {
            if (installerMayHaveChangedPayload || cleaningStarted)
                AppendInstallerLog($"[Recovery] Installation may be incomplete in '{request.InstallPath}'. " +
                    $"Retry the same operation. Installer files remain in '{downloadedPackage.StagingDirectory}'.");
        }
    }

    private static void VerifyStaging(string path, CancellationToken ct)
    {
        GogInstallerArchive.EnsureSafeDirectory(path);
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(path, includeRoot: true);
        if (Directory.Exists(path))
            GogLinuxInstallTree.Inspect(StoreDirectoryDeletionHelper.CaptureDirectory(path), ct, allowLinks: false)
                .RequireSingleLinks();
    }

    private string CreateInstallerLogDirectory(Action<string> appendLog)
    {
        var folder = $"{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        try
        {
            return Directory.CreateDirectory(Path.Combine(_logRoot, folder)).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var temporaryDirectory = Directory.CreateTempSubdirectory("retromind-gog-install-").FullName;
            appendLog($"Could not write to the installer log directory. Using {temporaryDirectory}: {ex.Message}");
            return temporaryDirectory;
        }
    }

    private static IProgress<GogInstallerDownloadProgress> CreateDownloadProgress(Action<string> appendLog)
    {
        var lastLoggedFileIndex = -1;
        var lastLoggedFilePercent = -1;
        var lastLoggedOverallPercent = -1;
        var lastLoggedAtUtc = DateTimeOffset.MinValue;

        return new Progress<GogInstallerDownloadProgress>(progress =>
        {
            var now = DateTimeOffset.UtcNow;
            var currentFilePercent = CalculateProgressPercent(
                progress.BytesDownloadedCurrentFile,
                progress.BytesTotalCurrentFile);
            var overallPercent = CalculateProgressPercent(
                progress.BytesDownloadedOverall,
                progress.BytesTotalOverall);
            var fileChanged = progress.FileIndex != lastLoggedFileIndex;
            var fileAdvanced = currentFilePercent >= 0 && currentFilePercent >= lastLoggedFilePercent + 2;
            var overallAdvanced = overallPercent >= 0 && overallPercent >= lastLoggedOverallPercent + 1;
            var timedPulse = now - lastLoggedAtUtc >= TimeSpan.FromMilliseconds(900);

            if (!fileChanged && !fileAdvanced && !overallAdvanced && !timedPulse)
                return;

            lastLoggedFileIndex = progress.FileIndex;
            if (currentFilePercent >= 0)
                lastLoggedFilePercent = currentFilePercent;
            if (overallPercent >= 0)
                lastLoggedOverallPercent = overallPercent;
            lastLoggedAtUtc = now;
            appendLog(BuildDownloadProgressLine(progress));
        });
    }

    private static int CalculateProgressPercent(long downloadedBytes, long? totalBytes)
    {
        if (!totalBytes.HasValue || totalBytes.Value <= 0)
            return -1;

        return (int)Math.Clamp(
            Math.Round(downloadedBytes * 100.0 / totalBytes.Value, MidpointRounding.AwayFromZero),
            0,
            100);
    }

    private static string BuildInsufficientSpaceMessage(GogInstallSpaceAssessment assessment)
    {
        var remainingBytes = assessment.RemainingDownloadBytes.GetValueOrDefault();
        var requiredBytes = remainingBytes > long.MaxValue - GogInstallSpaceService.FreeSpaceReserveBytes
            ? long.MaxValue
            : remainingBytes + GogInstallSpaceService.FreeSpaceReserveBytes;
        return $"Not enough free space on '{assessment.CheckedPath}'. " +
               $"The remaining installer download requires " +
               $"{GogInstallSpaceService.FormatByteSize(requiredBytes)}, " +
               $"including the safety reserve, but only " +
               $"{GogInstallSpaceService.FormatByteSize(assessment.AvailableBytes.GetValueOrDefault())} is available.";
    }

    private static string SharedDirectoryMessage(string path) => string.Format(
        Strings.ResourceManager.GetString("Gog.Uninstall.SharedInstallDirectoryFormat", Strings.Culture)
            ?? "The game folder is also used by another library item and will not be modified:\n{0}", path);

    internal static bool TryPrepareCleanInstallDirectory(
        MediaItem item,
        StoreDirectoryDeletionHelper.DirectoryIdentity root,
        StoreDirectoryDeletionHelper.DirectoryIdentity staging,
        Action<string> appendLog,
        CancellationToken cancellationToken,
        Action cleaningStarted,
        out string? errorMessage)
    {
        errorMessage = null;
        cancellationToken.ThrowIfCancellationRequested();
        root.Verify();
        staging.Verify();
        if (!GogInstallDirectorySafety.HasOwnershipMarker(root.Path, item) ||
            StoreMutationSafety.Contains(staging.Path, root.Path))
        {
            errorMessage = $"Clean install was blocked because the selected folder is unsafe or is no longer owned by this Retromind item: '{root.Path}'.";
            appendLog(errorMessage);
            return false;
        }

        StoreDirectoryDeletionHelper.RequireNoMountedEntries(root.Path, includeRoot: false);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            GogInstallDirectorySafety.WriteMarker(root.Path, item, incomplete: true, expected: root);
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to mark the Retromind installation as incomplete: {ex.Message}";
            return false;
        }

        cleaningStarted();
        var marker = Path.Combine(root.Path, GogInstallDirectorySafety.MarkerFileName);
        foreach (var entry in Directory.EnumerateFileSystemEntries(root.Path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (PathsEqual(entry, marker) || Path.GetFileName(entry) == ".retromind-gog-installers" ||
                StoreMutationSafety.Contains(entry, staging.Path))
            {
                appendLog($"Preserving: {entry}");
                continue;
            }

            try
            {
                root.Verify();
                staging.Verify();
                StoreDirectoryDeletionHelper.DeleteDirectoryEntryWithoutFollowingLinks(entry, root.Entry, cancellationToken);
                appendLog($"[Clean install] Removed '{entry}'.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorMessage = $"Failed to remove '{entry}': {ex.Message}";
                appendLog(errorMessage);
                return false;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return true;
    }

    private static bool PathsEqual(string pathA, string pathB)
        => FileSystemPathIdentity.Equals(Path.GetFullPath(pathA), Path.GetFullPath(pathB));

    private static bool IsSubPathOfOrEqual(string path, string potentialParentPath)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(potentialParentPath))
            return false;

        var fullPath = Path.GetFullPath(path);
        var fullParent = Path.GetFullPath(potentialParentPath);
        if (FileSystemPathIdentity.Equals(fullPath, fullParent))
            return true;

        var parentWithSeparator = fullParent.EndsWith(Path.DirectorySeparatorChar)
            ? fullParent
            : fullParent + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(parentWithSeparator, FileSystemPathIdentity.Comparison);
    }

    private static void InitializeInstallerLogFile(
        string logFilePath,
        string installPath,
        string stagingPath)
    {
        try
        {
            var directory = Path.GetDirectoryName(logFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
                Directory.CreateDirectory(directory);

            var header = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] Retromind GOG installer log{Environment.NewLine}" +
                         $"Install path: {installPath}{Environment.NewLine}" +
                         $"Staging path: {stagingPath}{Environment.NewLine}" +
                         new string('-', 70) + Environment.NewLine;
            File.WriteAllText(logFilePath, header, Encoding.UTF8);
        }
        catch
        {
            // Detailed file logging is best-effort; the visible process log remains available.
        }
    }

    private static void TryAppendLineToInstallerLogFile(string logFilePath, string line)
    {
        try
        {
            lock (InstallerLogFileWriteLock)
            {
                File.AppendAllText(logFilePath, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Detailed file logging is best-effort; the visible process log remains available.
        }
    }
}
