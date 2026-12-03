using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Epic.Legendary;

namespace Retromind.Services.Stores.Epic;

internal enum EpicInstallDirectoryStatus
{
    NewDirectory,
    EmptyDirectory,
    OwnedDirectory,
    InvalidPath,
    DangerousPath,
    SymbolicLink,
    UnreadableDirectory,
    UnownedDirectory
}

internal readonly record struct EpicInstallDirectoryAssessment(
    EpicInstallDirectoryStatus Status,
    string FullPath)
{
    internal bool IsAllowed => Status is
        EpicInstallDirectoryStatus.NewDirectory or
        EpicInstallDirectoryStatus.EmptyDirectory or
        EpicInstallDirectoryStatus.OwnedDirectory;
}

internal enum EpicInstallSpaceStatus
{
    Sufficient,
    EstimatedInstallMayNotFit,
    EstimateUnavailable,
    FreeSpaceUnavailable
}

internal sealed record EpicInstallSpaceAssessment(
    EpicInstallSpaceStatus Status,
    string CheckedPath,
    long? AvailableBytes,
    long? EstimatedInstallBytes,
    long? RequiredBytes);

internal sealed record EpicUninstallResult(
    bool PrefixPreserved,
    string? PreservedInstallDirectory,
    bool CleanupFailed = false,
    bool CleanupCancelled = false,
    LegendaryRegistrationState Registration = LegendaryRegistrationState.Removed,
    EpicUninstallFiles Files = EpicUninstallFiles.Removed,
    int RemovedDlcCount = 0,
    bool BackendFailed = false,
    bool BackendCancelled = false,
    bool InterruptedDuringCommand = false,
    string? BlockReason = null)
{
    internal bool BackendComplete => Registration == LegendaryRegistrationState.Removed &&
        Files == EpicUninstallFiles.Removed && !BackendFailed && !BackendCancelled && BlockReason == null;
}

internal enum EpicUninstallFiles { NotChecked, Removed, Remaining, Unknown }

public sealed partial class EpicInstallService
{
    internal const string MarkerFileName = ".retromind-install.json";
    private readonly LegendaryCliClient _client;
    private readonly IErrorService _errorService;
    private readonly Action<string, CancellationToken>? _deletePrefix;
    private readonly Action<string> _deleteInstallMarker;
    private readonly Action<string> _deleteEmptyInstallDirectory;

    internal EpicInstallService(LegendaryCliClient client, IErrorService errorService,
        Action<string, CancellationToken>? deletePrefix = null,
        Action<string>? deleteInstallMarker = null,
        Action<string>? deleteEmptyInstallDirectory = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _errorService = errorService ?? throw new ArgumentNullException(nameof(errorService));
        _deletePrefix = deletePrefix;
        _deleteInstallMarker = deleteInstallMarker ?? File.Delete;
        _deleteEmptyInstallDirectory = deleteEmptyInstallDirectory ?? (path => Directory.Delete(path, recursive: false));
    }

    internal Task<LegendaryInstallEstimate> GetInstallEstimateAsync(
        string appName,
        CancellationToken ct = default) =>
        _client.GetInstallEstimateAsync(appName, ct: ct);

    internal Task<LegendaryUpdateStatus> GetUpdateStatusAsync(
        string appName,
        CancellationToken ct = default) =>
        _client.GetUpdateStatusAsync(appName, ct);

    internal Task<IReadOnlyDictionary<string, LegendaryUpdateStatus>> GetUpdateStatusesAsync(CancellationToken ct) =>
        _client.GetUpdateStatusesAsync(ct);

    internal Task<IReadOnlyList<LegendaryDlc>> GetDlcCatalogAsync(
        MediaItem item,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var appName = EpicMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(appName))
            throw new InvalidOperationException("The media item has no Epic Games identity.");

        return _client.GetDlcCatalogAsync(appName, ct);
    }

    internal async Task<LegendaryInstalledGame> InstallDlcAsync(
        MediaItem item,
        string dlcAppName,
        Action<string>? outputReceived = null,
        CancellationToken ct = default,
        Func<string, Task<bool>>? preserveReferencedInstall = null)
    {
        var (baseAppName, installPath) = ResolveOwnedInstallation(item);
        var target = StoreMutationSafety.CaptureInstallDirectory(installPath, removeRoot: false);
        var validatedDlcAppName = await ValidateDlcAppNameAsync(baseAppName, dlcAppName, ct)
            .ConfigureAwait(false);

        return await _client
            .InstallAsync(validatedDlcAppName, installPath, outputReceived, ct,
                beforeInstall: () => VerifyInstallMutationAsync(target, item, preserveReferencedInstall, ct),
                dlcBaseAppName: baseAppName)
            .ConfigureAwait(false);
    }

    private async Task VerifyInstallMutationAsync(StoreDirectoryDeletionHelper.DirectoryIdentity target,
        MediaItem item, Func<string, Task<bool>>? preserveReferencedInstall, CancellationToken ct,
        bool removeRoot = false)
    {
        if (preserveReferencedInstall != null && await preserveReferencedInstall(target.Path).ConfigureAwait(false))
            throw new IOException($"The game folder is also used by another library item: '{target.Path}'.");
        ct.ThrowIfCancellationRequested();
        target.Verify();
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(target.Path, includeRoot: removeRoot);
        if (!HasValidMarker(target.Path, item))
            throw new IOException($"The Epic game directory no longer has the expected ownership marker: '{target.Path}'.");
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private void ReportUninstallFailure(string code, ErrorSeverity severity, string operation, string appName,
        string installPath, string? prefixPath, int removedDlcCount, bool mainGameRemoved, Exception? exception = null)
    {
        try
        {
            var context = new Dictionary<string, string>
            {
                ["Operation"] = operation,
                ["AppName"] = appName,
                ["InstallPath"] = installPath,
                ["RemovedDlcCount"] = removedDlcCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["MainGameUninstalled"] = mainGameRemoved.ToString()
            };
            if (prefixPath != null) context["PrefixPath"] = prefixPath;
            if (exception != null) context["ExceptionType"] = exception.GetType().Name;
            // Legendary exceptions may embed CLI output/credentials. Never forward their payloads.
            _errorService.Report(new ErrorReport(code, severity, nameof(EpicInstallService), mainGameRemoved
                ? "Legendary confirmed game removal, but follow-up cleanup did not complete. Recovery paths were preserved."
                : "Epic game uninstallation was not confirmed. The local main-game install state was preserved.", Context: context));
        }
        catch { /* Diagnostic output must not replace the uninstall/cleanup outcome. */ }
    }

    private static void ClearInstallState(MediaItem item, bool prefixPreserved, string storedInstallPath)
    {
        var installFields = new HashSet<string>(StringComparer.Ordinal)
        {
            CustomFieldKeyHelper.StoreInstallPath,
            CustomFieldKeyHelper.StoreInstallPlatform,
            CustomFieldKeyHelper.StoreInstallRunnerVersionId,
            CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference,
            CustomFieldKeyHelper.StoreInstalledVersion,
            CustomFieldKeyHelper.StoreInstalledInstallerSignature,
            CustomFieldKeyHelper.StoreUpdateAvailable,
            CustomFieldKeyHelper.StoreAvailableRevision,
            CustomFieldKeyHelper.StoreDlcUpdateAvailable,
            CustomFieldKeyHelper.StoreUpdateLastCheckedUtc,
            CustomFieldKeyHelper.StoreUpdateLastStatus
        };

        var fields = item.CustomFields
            .Where(entry => !installFields.Contains(entry.Key))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        fields[CustomFieldKeyHelper.StoreUninstallRemainingInstallPath] = storedInstallPath;
        item.CustomFields = fields;
        item.Files = [];
        item.MediaType = MediaType.Command;
        item.EmulatorId = null;
        item.LauncherPath = null;
        item.LauncherArgs = null;
        item.WorkingDirectory = null;
        item.RunnerVersionId = null;
        if (!prefixPreserved)
            item.PrefixPath = null;
    }

    private (string BaseAppName, string InstallPath) ResolveOwnedInstallation(MediaItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        var appName = EpicMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(appName))
            throw new InvalidOperationException("The media item has no Epic Games identity.");
        if (!item.CustomFields.TryGetValue(CustomFieldKeyHelper.StoreInstallPath, out var storedInstallPath) ||
            !StoreInstallPathHelper.TryResolveStoredPath(storedInstallPath, out var installPath))
        {
            throw new InvalidOperationException("The Epic Games install path is missing or invalid.");
        }

        var assessment = AssessDirectory(installPath, item);
        if (assessment.Status != EpicInstallDirectoryStatus.OwnedDirectory)
        {
            throw new InvalidOperationException(
                $"Retromind cannot safely modify DLCs in the Epic Games install directory '{assessment.FullPath}'.");
        }

        return (appName, assessment.FullPath);
    }

    private async Task<string> ValidateDlcAppNameAsync(
        string baseAppName,
        string dlcAppName,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dlcAppName);
        var normalizedDlcAppName = dlcAppName.Trim();
        if (string.Equals(baseAppName, normalizedDlcAppName, StringComparison.Ordinal))
            throw new InvalidOperationException("The main game cannot be changed through the DLC workflow.");

        var catalog = await _client.GetDlcCatalogAsync(baseAppName, ct).ConfigureAwait(false);
        var matchingDlc = catalog.SingleOrDefault(
            dlc => string.Equals(dlc.AppName, normalizedDlcAppName, StringComparison.Ordinal));
        if (matchingDlc == null || !string.Equals(matchingDlc.BaseInstallAppName, baseAppName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The Epic Games title '{normalizedDlcAppName}' is not a DLC of '{baseAppName}'.");
        }

        return matchingDlc.AppName;
    }

    internal EpicInstallSpaceAssessment AssessSpace(
        string installPath,
        LegendaryInstallEstimate? estimate)
    {
        var checkedPath = StoreDiskSpaceHelper.GetNearestExistingPath(installPath);
        if (!StoreDiskSpaceHelper.TryGetAvailableBytes(checkedPath, out var availableBytes))
        {
            return new EpicInstallSpaceAssessment(
                EpicInstallSpaceStatus.FreeSpaceUnavailable,
                checkedPath,
                null,
                estimate?.InstalledBytes,
                null);
        }

        if (estimate is not { InstalledBytes: > 0 })
        {
            return new EpicInstallSpaceAssessment(
                EpicInstallSpaceStatus.EstimateUnavailable,
                checkedPath,
                availableBytes,
                estimate?.InstalledBytes,
                null);
        }

        var requiredBytes = StoreDiskSpaceHelper.SaturatingAdd(
            estimate.InstalledBytes,
            StoreDiskSpaceHelper.FreeSpaceReserveBytes);
        return new EpicInstallSpaceAssessment(
            availableBytes < requiredBytes
                ? EpicInstallSpaceStatus.EstimatedInstallMayNotFit
                : EpicInstallSpaceStatus.Sufficient,
            checkedPath,
            availableBytes,
            estimate.InstalledBytes,
            requiredBytes);
    }

    internal EpicInstallDirectoryAssessment AssessDirectory(string? installPath, MediaItem item)
    {
        if (string.IsNullOrWhiteSpace(installPath))
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.InvalidPath, string.Empty);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(installPath);
        }
        catch
        {
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.InvalidPath, installPath);
        }

        if (StoreInstallPathSafety.IsDangerousInstallPath(fullPath))
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.DangerousPath, fullPath);

        try
        {
            if (ContainsSymbolicLinkInPath(fullPath))
                return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.SymbolicLink, fullPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Epic] Could not inspect install path '{fullPath}': {ex.Message}");
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.UnreadableDirectory, fullPath);
        }

        if (File.Exists(fullPath))
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.InvalidPath, fullPath);
        if (!Directory.Exists(fullPath))
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.NewDirectory, fullPath);

        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(fullPath).GetEnumerator();
            if (!entries.MoveNext())
                return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.EmptyDirectory, fullPath);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Epic] Could not inspect install directory '{fullPath}': {ex.Message}");
            return new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.UnreadableDirectory, fullPath);
        }

        return HasValidMarker(fullPath, item)
            ? new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.OwnedDirectory, fullPath)
            : new EpicInstallDirectoryAssessment(EpicInstallDirectoryStatus.UnownedDirectory, fullPath);
    }

    internal async Task<LegendaryInstalledGame> InstallAsync(
        MediaItem item,
        string installPath,
        Action<string>? outputReceived,
        CancellationToken ct = default,
        bool repair = false,
        bool updateOnly = false,
        Func<string, Task<bool>>? preserveReferencedInstall = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var appName = EpicMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(appName))
            throw new InvalidOperationException("The media item has no Epic Games identity.");

        var assessment = AssessDirectory(installPath, item);
        if (assessment.Status != EpicInstallDirectoryStatus.OwnedDirectory)
        {
            throw new InvalidOperationException(
                $"Retromind cannot safely install into the Epic Games directory '{assessment.FullPath}'.");
        }

        var target = StoreMutationSafety.CaptureInstallDirectory(assessment.FullPath, removeRoot: false);
        var installed = await _client
            .InstallAsync(appName, assessment.FullPath, outputReceived, ct, repair, updateOnly,
                beforeInstall: () => VerifyInstallMutationAsync(target, item, preserveReferencedInstall, ct))
            .ConfigureAwait(false);
        return installed;
    }

    internal void WriteMarker(string installPath, MediaItem item)
    {
        if (!StoreGameIdentityHelper.TryGetIdentity(item, out var providerId, out var gameId) ||
            !string.Equals(providerId, StoreProviderIds.Epic, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The media item has no Epic Games identity.");
        }

        var assessment = AssessDirectory(installPath, item);
        if (!assessment.IsAllowed)
        {
            throw new InvalidOperationException(
                $"Retromind cannot safely claim the Epic Games install directory '{assessment.FullPath}'.");
        }

        var target = StoreDirectoryDeletionHelper.PrepareDirectory(assessment.FullPath);
        assessment = AssessDirectory(target.Path, item);
        if (!assessment.IsAllowed)
        {
            throw new InvalidOperationException(
                $"The Epic Games install directory changed while Retromind was preparing it: '{assessment.FullPath}'.");
        }

        var marker = new InstallMarker(StoreProviderIds.Epic, gameId, item.Id);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(target, Path.Combine(target.Path, MarkerFileName),
            stream => JsonSerializer.Serialize(stream, marker, new JsonSerializerOptions { WriteIndented = true }), singleLink: true);
    }

    private static bool HasValidMarker(string installPath, MediaItem item)
    {
        if (!StoreGameIdentityHelper.TryGetIdentity(item, out var providerId, out var gameId) ||
            !string.Equals(providerId, StoreProviderIds.Epic, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var markerPath = Path.Combine(installPath, MarkerFileName);
            var target = StoreDirectoryDeletionHelper.CaptureDirectory(installPath);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(target, markerPath, singleLink: true) == null)
                return false;

            var marker = JsonSerializer.Deserialize<InstallMarker>(File.ReadAllText(markerPath));
            return marker != null &&
                   string.Equals(marker.ProviderId, StoreProviderIds.Epic, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(marker.StoreGameId, gameId, StringComparison.Ordinal) &&
                   string.Equals(marker.MediaItemId, item.Id, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static bool ContainsSymbolicLinkInPath(string path)
        => StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path);

    private sealed record InstallMarker(string ProviderId, string StoreGameId, string MediaItemId);
}
