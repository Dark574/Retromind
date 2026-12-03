using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogInstallerPayloadUnavailableException()
    : IOException("The queued GOG installer payload is missing or invalid.");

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
    StoreDirectoryDeletionHelper.DirectoryIdentity? ConfirmedDirectory = null);

internal sealed record GogInstallerWorkflowResult(
    bool Success,
    GogInstallerWorkflowFailureStage FailureStage,
    string? ErrorMessage = null,
    GogDownloadedInstallerPackage? DownloadedPackage = null,
    bool ArchivePending = false,
    bool? PackageFilesVerified = null);

/// <summary>
/// Coordinates the shared download and execution workflow for GOG base-game and DLC installers.
/// UI confirmation, dialogs, and media-item persistence remain with the application layer.
/// </summary>
public sealed class GogInstallerWorkflowService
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

    internal async Task<GogInstallerWorkflowResult> RunAsync(
        GogInstallerWorkflowRequest request,
        Action<string> appendLog,
        CancellationToken cancellationToken = default,
        Action? installationStarted = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(appendLog);

        await Task.Yield();
        StoreDirectoryDeletionHelper.DirectoryIdentity? install = null;
        if (request.TrackBaseGameInstallation || request.CleanInstall || request.IsInstallDirectoryReferenced != null)
        {
            try
            {
                if (request.ConfirmedDirectory is { } confirmed)
                {
                    if (!FileSystemPathIdentity.Equals(confirmed.Path,
                            Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.InstallPath))))
                        throw new IOException($"The game folder changed after confirmation: '{request.InstallPath}'.");
                    confirmed.Verify();
                    StoreDirectoryDeletionHelper.RequireNoMountedEntries(confirmed.Path, includeRoot: false);
                    install = confirmed;
                }
                else if (Directory.Exists(request.InstallPath))
                    install = StoreMutationSafety.CaptureInstallDirectory(request.InstallPath, removeRoot: false);
                else
                    StoreDirectoryDeletionHelper.RequireNoMountedEntries(request.InstallPath, includeRoot: false);
                if (request.IsInstallDirectoryReferenced != null &&
                    await request.IsInstallDirectoryReferenced(request.InstallPath).ConfigureAwait(false))
                    return new(false, GogInstallerWorkflowFailureStage.Execution, SharedDirectoryMessage(request.InstallPath));
                install?.Verify();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new(false, GogInstallerWorkflowFailureStage.Execution, ex.Message);
            }
        }
        var spaceAssessment = GogInstallSpaceService.Assess(
            request.InstallerPackage,
            request.StagingDirectory,
            request.InstallPath);
        if (spaceAssessment.Status == GogInstallSpaceStatus.InsufficientForDownload)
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
        var reusableStagingFiles = CountExistingStagedInstallerFiles(
            request.InstallerPackage,
            request.StagingDirectory);
        if (reusableStagingFiles > 0)
        {
            appendLog(
                $"[Download] Validating {reusableStagingFiles}/{request.InstallerPackage.Files.Count} staged installer file(s) for reuse.");
        }

        GogDownloadedInstallerPackage downloadedPackage;
        var package = request.InstallerPackage;
        var settings = request.DownloadSettings ?? new DownloadSettings();
        var archivePending = false;
        try
        {
            var queuedStaging = GogInstallerArchive.GetStagingDirectory(package);
            string? archive = null;
            string? legacyArchive = null;
            try
            {
                archive = GogInstallerArchive.GetPackageDirectory(settings, package, request.StoreGameId, request.Item.Title);
                legacyArchive = GogInstallerArchive.GetLegacyPackageDirectory(settings, package);
                GogInstallerArchive.EnsureSeparateFromInstallation(archive, request.InstallPath);
                GogInstallerArchive.EnsureSeparateFromInstallation(legacyArchive, request.InstallPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                archive = null;
                legacyArchive = null;
            }

            var limiter = settings.BytesPerSecond > 0
                ? new DownloadRateLimiter(settings.BytesPerSecond, TimeProvider.System)
                : null;
            downloadedPackage = await _installService.DownloadInstallerPackageAsync(
                    package, request.StagingDirectory, CreateDownloadProgress(appendLog), limiter, queuedStaging,
                    cancellationToken, archiveDirectory: archive, requireCachedPayload: request.RequireCachedPayload,
                    legacyArchiveDirectory: legacyArchive)
                .ConfigureAwait(false);

            if (settings.KeepGogInstallers)
            {
                try
                {
                    if (archive == null)
                        throw new IOException("The archive directory is unavailable.");
                    var archivedDirectory = await _installService.FindArchivedPackageAsync(package, archive, null, cancellationToken)
                        .ConfigureAwait(false) ?? await _installService.ArchivePackageAsync(package, archive, downloadedPackage, cancellationToken)
                        .ConfigureAwait(false);
                    appendLog($"[Storage] Offline installer archive: {archivedDirectory}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    appendLog("[Storage] Could not save the offline installer archive. Staging will be retained.");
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

        installationStarted?.Invoke();
        appendLog("[Install] Starting installer execution...");
        var executionResult = await RunDownloadedInstallerAsync(
                request,
                downloadedPackage,
                appendLog,
                install,
                cancellationToken)
            .ConfigureAwait(false);
        return executionResult with { DownloadedPackage = downloadedPackage, ArchivePending = archivePending };
    }

    internal static void DeleteStagingDirectoryBestEffort(string? stagingDirectory)
    {
        if (string.IsNullOrWhiteSpace(stagingDirectory))
            return;

        string fullStagingPath;
        try
        {
            fullStagingPath = Path.GetFullPath(stagingDirectory);
        }
        catch
        {
            return;
        }

        var marker = $"{Path.DirectorySeparatorChar}.retromind-gog-installers{Path.DirectorySeparatorChar}";
        if (fullStagingPath.IndexOf(marker, FileSystemPathIdentity.Comparison) < 0)
            return;

        try
        {
            StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(fullStagingPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Failed to delete staging directory '{fullStagingPath}': {ex.Message}");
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
        CancellationToken cancellationToken)
    {
        string? installerLogPath = null;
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
            Directory.CreateDirectory(downloadedPackage.StagingDirectory);

            if (request.CleanInstall)
            {
                AppendInstallerLog("Clean install requested: removing existing target files.");
                if (!TryPrepareCleanInstallDirectory(
                        request.Item,
                        request.InstallPath,
                        downloadedPackage.StagingDirectory,
                        AppendInstallerLog,
                        cancellationToken,
                        out var cleanError))
                {
                    return Fail(cleanError ?? "Clean install preparation failed.");
                }
            }

            GogInstallerExecutionResult result;
            if (request.Platform == GogInstallPlatform.Linux)
            {
                await VerifyInstallMutationAsync().ConfigureAwait(false);
                MarkBaseGameIncomplete();
                result = await _executionService.RunLinuxAsync(
                        new GogLinuxInstallerExecutionRequest(
                            request.StoreGameId,
                            request.InstallPath,
                            downloadedPackage,
                            request.UseTemporaryLinuxDestination,
                            request.RequireLinuxPayloadChange),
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
                MarkBaseGameIncomplete();
                result = await _executionService.RunWindowsAsync(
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
                            request.TrackBaseGameInstallation ? request.Item.Id : null),
                        AppendInstallerLog,
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return result.Success
                ? new GogInstallerWorkflowResult(true, GogInstallerWorkflowFailureStage.None,
                    PackageFilesVerified: result.PackageFilesVerified)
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
            Debug.WriteLine("[GOG] Installer execution cancelled by user.");
            return new GogInstallerWorkflowResult(
                false,
                GogInstallerWorkflowFailureStage.Cancelled,
                "Installation cancelled by user.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Installer execution failed: {ex.Message}");
            return Fail(ex.Message);
        }

        async Task VerifyInstallMutationAsync()
        {
            if (request.IsInstallDirectoryReferenced != null &&
                await request.IsInstallDirectoryReferenced(request.InstallPath).ConfigureAwait(false))
                throw new IOException(SharedDirectoryMessage(request.InstallPath));

            cancellationToken.ThrowIfCancellationRequested();
            install?.Verify();
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(request.InstallPath, includeRoot: false);
        }

        void MarkBaseGameIncomplete()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.TrackBaseGameInstallation && !request.CleanInstall)
                GogInstallDirectorySafety.WriteMarker(request.InstallPath, request.Item, incomplete: true);
        }

        GogInstallerWorkflowResult Fail(string? message)
        {
            AppendInstallerLog($"[Install] {message ?? "Installer execution failed."}");
            return new GogInstallerWorkflowResult(false, GogInstallerWorkflowFailureStage.Execution, message);
        }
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

    private static bool TryPrepareCleanInstallDirectory(
        MediaItem item,
        string installPath,
        string? preservePath,
        Action<string> appendLog,
        CancellationToken cancellationToken,
        out string? errorMessage)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(installPath))
            return true;

        var assessment = GogInstallDirectorySafety.Assess(
            installPath,
            item,
            rejectSymbolicLinks: true);
        var fullInstallPath = assessment.FullPath;
        if (!assessment.IsAllowed)
        {
            errorMessage = "Clean install was blocked because the selected folder is unsafe or is no longer owned by this Retromind item.";
            appendLog(errorMessage);
            return false;
        }

        var root = StoreMutationSafety.CaptureInstallDirectory(fullInstallPath, removeRoot: false);
        root.Verify();
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(fullInstallPath);
        try
        {
            GogInstallDirectorySafety.WriteMarker(fullInstallPath, item, incomplete: true);
        }
        catch (Exception ex)
        {
            errorMessage = $"Failed to mark the Retromind installation as incomplete: {ex.Message}";
            return false;
        }

        var preservedPaths = new List<string>
        {
            Path.Combine(fullInstallPath, GogInstallDirectorySafety.MarkerFileName)
        };
        if (!string.IsNullOrWhiteSpace(preservePath))
        {
            var fullPreservePath = Path.GetFullPath(preservePath);
            if (IsSubPathOfOrEqual(fullPreservePath, fullInstallPath))
                preservedPaths.Add(fullPreservePath);
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(fullInstallPath))
        {
            if (ShouldPreserveDuringCleanInstall(entry, preservedPaths))
            {
                appendLog($"Preserving: {entry}");
                continue;
            }

            try
            {
                root.Verify();
                StoreDirectoryDeletionHelper.DeleteDirectoryEntryWithoutFollowingLinks(entry, root.Entry, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                errorMessage = $"Failed to remove '{entry}': {ex.Message}";
                appendLog(errorMessage);
                return false;
            }
        }

        return true;
    }

    private static bool ShouldPreserveDuringCleanInstall(
        string candidatePath,
        IReadOnlyList<string> preservedPaths)
    {
        if (preservedPaths.Count == 0 || string.IsNullOrWhiteSpace(candidatePath))
            return false;

        var fullCandidatePath = Path.GetFullPath(candidatePath);
        foreach (var preservedPath in preservedPaths)
        {
            if (PathsEqual(fullCandidatePath, preservedPath) ||
                IsSubPathOfOrEqual(preservedPath, fullCandidatePath))
            {
                return true;
            }
        }

        return false;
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
