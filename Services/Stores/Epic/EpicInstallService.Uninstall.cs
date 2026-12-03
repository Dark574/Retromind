using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Epic.Legendary;

namespace Retromind.Services.Stores.Epic;

public sealed partial class EpicInstallService
{
    private sealed record UninstallTarget(LegendaryUninstallRegistration Registration,
        LegendaryUninstallManifest Manifest, string[] Files);

    internal Task<EpicUninstallResult> UninstallDlcAsync(
        MediaItem item, string dlcAppName, Action<string>? outputReceived = null, CancellationToken ct = default,
        Func<string, Task<bool>>? preserveReferencedInstall = null) =>
        UninstallCoreAsync(item, dlcAppName, deletePrefix: false, outputReceived, ct, null, preserveReferencedInstall);

    internal Task<EpicUninstallResult> UninstallAsync(
        MediaItem item, bool deletePrefix = true, Action<string>? outputReceived = null, CancellationToken ct = default,
        Func<string, Task<bool>>? preserveReferencedPrefix = null,
        Func<string, Task<bool>>? preserveReferencedInstall = null) =>
        UninstallCoreAsync(item, null, deletePrefix, outputReceived, ct, preserveReferencedPrefix, preserveReferencedInstall);

    private async Task<EpicUninstallResult> UninstallCoreAsync(
        MediaItem item, string? dlcAppName, bool deletePrefix, Action<string>? outputReceived, CancellationToken ct,
        Func<string, Task<bool>>? preserveReferencedPrefix, Func<string, Task<bool>>? preserveReferencedInstall)
    {
        ArgumentNullException.ThrowIfNull(item);
        ct.ThrowIfCancellationRequested();
        var appName = EpicMediaItemStateHelper.TryGetGameId(item);
        var storedInstallPath = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath);
        if (appName == null || !StoreInstallPathHelper.TryResolveStoredPath(storedInstallPath, out var installPath))
            throw Blocked("Epic.Uninstall.BlockedLocalPathFormat",
                "The saved Epic game folder is missing, invalid or no longer owned by this item: {0}", storedInstallPath ?? item.Title);
        if (dlcAppName == appName)
            throw Blocked("Epic.Uninstall.BlockedDlcFormat",
                "Legendary cannot verify that DLC '{0}' belongs to the game in: {1}", dlcAppName, installPath);

        var storedPrefix = item.PrefixPath;
        var hadPrefix = !string.IsNullOrWhiteSpace(storedPrefix);
        var removedDlcs = 0;
        var operation = "ValidateInstallDirectory";
        StoreDirectoryDeletionHelper.DirectoryIdentity install;
        StoreDirectoryDeletionHelper.DirectoryIdentity? prefix;
        EpicUninstallResult result;
        try
        {
            if (AssessDirectory(installPath, item).Status != EpicInstallDirectoryStatus.OwnedDirectory)
                throw Blocked("Epic.Uninstall.BlockedLocalPathFormat",
                    "The saved Epic game folder is missing, invalid or no longer owned by this item: {0}", installPath);

            try
            {
                install = StoreMutationSafety.CaptureInstallDirectory(installPath, removeRoot: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Blocked("Epic.Uninstall.BlockedTreeFormat",
                    "The Epic game folder cannot be safely inspected or contains a link, special file or mount: {0}",
                    installPath);
            }

            prefix = StoreMutationSafety.FindOwnedPrefix(item, install.Path, deletePrefix && preserveReferencedPrefix != null);
            operation = "PreflightLegendary";
            var config = _client.GetLocalUninstallConfigDirectory();
            if (!await _client.IsSupportedUninstallVersionAsync(ct).ConfigureAwait(false))
                throw Blocked("Epic.Uninstall.BlockedVersionFormat",
                    "This Legendary version has not been verified for file removal. Use the bundled Legendary for: {0}", installPath);

            var registry = await ReadRegistryAsync().ConfigureAwait(false);
            if (!registry.TryGetValue(appName, out var main) || main.IsDlc)
                throw WrongRegistration(appName, install.Path, main?.InstallPath);

            var relatedDlcs = RelatedDlcs(registry);
            if (dlcAppName != null && !relatedDlcs.Contains(dlcAppName, StringComparer.Ordinal))
                throw Blocked("Epic.Uninstall.BlockedDlcFormat",
                    "Legendary cannot verify that DLC '{0}' belongs to the game in: {1}", dlcAppName, install.Path);

            var tree = InspectTree(install, ct);
            var targets = new List<UninstallTarget>();
            foreach (var name in relatedDlcs.Append(appName))
            {
                var game = registry[name];
                VerifyRegisteredPath(install, game);
                var manifest = CaptureManifest(config, game, install.Path);
                string[] files;
                try
                {
                    files = await _client.ReadUninstallManifestAsync(game, manifest, ct).ConfigureAwait(false);
                    tree.VerifyManifestFiles(files);
                }
                catch (Exception ex) when (IsVerificationFailure(ex))
                {
                    throw BadManifest(game.AppName, install.Path);
                }
                if (manifest != CaptureManifest(config, game, install.Path))
                    throw BadManifest(game.AppName, install.Path);
                targets.Add(new UninstallTarget(game, manifest, files));
            }

            if (dlcAppName != null)
            {
                var selected = targets.Single(target => target.Registration.AppName == dlcAppName);
                var shared = new HashSet<string>(targets.Where(target => target != selected)
                    .SelectMany(target => target.Files).Select(EpicUninstallTree.WindowsKey), StringComparer.OrdinalIgnoreCase);
                if (selected.Files.Select(EpicUninstallTree.WindowsKey).Any(shared.Contains))
                    throw Blocked("Epic.Uninstall.BlockedSharedDlcFilesFormat",
                        "This DLC shares manifest files with the game or another installed DLC: {0}", install.Path);
                targets = [selected];
            }

            result = new EpicUninstallResult(hadPrefix, install.Path,
                Registration: LegendaryRegistrationState.StillRegistered, Files: EpicUninstallFiles.NotChecked);
            var processedFiles = new List<string>();
            foreach (var target in targets)
            {
                var game = target.Registration;
                operation = game.IsDlc ? "UninstallDlc" : "UninstallMainGame";
                LegendaryUninstallStep step;
                try
                {
                    await VerifyInstallMutationAsync(install, item, preserveReferencedInstall, ct, removeRoot: true)
                        .ConfigureAwait(false);
                    if (storedInstallPath != item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath))
                        throw WrongRegistration(game.AppName, install.Path, game.InstallPath);
                    var current = await ReadRegistryAsync().ConfigureAwait(false);
                    if (!current.TryGetValue(game.AppName, out var currentTarget))
                        throw WrongRegistration(game.AppName, install.Path, null);
                    VerifyRegisteredPath(install, currentTarget);
                    var currentTree = InspectTree(install, ct);
                    currentTree.VerifyManifestFiles(target.Files);
                    // This includes files removed by preceding steps and files already absent on a retry.
                    var missingBeforeStep = currentTree.FindMissingManifestFiles(target.Files);
                    if (target.Manifest != CaptureManifest(config, game, install.Path))
                        throw BadManifest(game.AppName, install.Path);

                    // This local read follows all asynchronous work and the full tree scan.
                    var latest = LegendaryUninstallData.ReadRegistry(config);
                    var remainingDlcs = relatedDlcs.Where(registry.ContainsKey);
                    if (!remainingDlcs.SequenceEqual(RelatedDlcs(latest), StringComparer.Ordinal))
                        throw Blocked("Epic.Uninstall.BlockedDlcMetadataFormat",
                            "The locally installed DLCs could not be assigned safely for: {0}", install.Path);
                    foreach (var name in remainingDlcs.Append(appName))
                    {
                        if (!current.TryGetValue(name, out var observed) || !registry[name].Matches(observed) ||
                            !latest.TryGetValue(name, out var actual) || !registry[name].Matches(actual))
                            throw WrongRegistration(name, install.Path, latest.GetValueOrDefault(name)?.InstallPath);
                    }
                    install.Verify();
                    if (!HasValidMarker(install.Path, item) ||
                        storedInstallPath != item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath))
                        throw Blocked("Epic.Uninstall.BlockedLocalPathFormat",
                            "The saved Epic game folder is missing, invalid or no longer owned by this item: {0}", install.Path);
                    step = await _client.RunValidatedUninstallAsync(game, target.Files, missingBeforeStep, outputReceived, ct)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (removedDlcs != 0)
                {
                    return result with { BackendCancelled = true, RemovedDlcCount = removedDlcs };
                }
                catch (Exception ex) when (removedDlcs != 0 && IsVerificationFailure(ex))
                {
                    ReportUninstallFailure("Epic.UninstallFailed", ErrorSeverity.Error, operation,
                        appName, installPath, storedPrefix, removedDlcs, mainGameRemoved: false, ex);
                    return result with { BackendFailed = true, RemovedDlcCount = removedDlcs, BlockReason = ex.Message };
                }

                processedFiles.AddRange(target.Files);
                var files = VerifyFileRemoval(install, processedFiles);
                var removed = step.Registration == LegendaryRegistrationState.Removed;
                if (game.IsDlc && removed)
                {
                    registry.Remove(game.AppName);
                    removedDlcs++;
                }

                if (!game.IsDlc || dlcAppName != null)
                    result = result with { Registration = step.Registration, Files = files };

                if (!removed || step.BackendFailed || step.Cancelled || files != EpicUninstallFiles.Removed)
                {
                    if (game.IsDlc && dlcAppName == null)
                    {
                        result = result with
                        {
                            Registration = step.Registration == LegendaryRegistrationState.Unknown
                                ? LegendaryRegistrationState.Unknown : LegendaryRegistrationState.StillRegistered,
                            Files = files
                        };
                    }
                    result = result with
                    {
                        BackendFailed = step.BackendFailed, BackendCancelled = step.Cancelled,
                        InterruptedDuringCommand = step.InterruptedDuringCommand
                    };
                    ReportUninstallFailure(step.Cancelled ? "Epic.UninstallInterrupted" : "Epic.UninstallFailed",
                        step.Cancelled ? ErrorSeverity.Diagnostic : ErrorSeverity.Error, operation, appName, installPath,
                        storedPrefix, removedDlcs, mainGameRemoved: !game.IsDlc && removed);
                    break;
                }
            }

            async Task<Dictionary<string, LegendaryUninstallRegistration>> ReadRegistryAsync()
            {
                try { return await _client.GetUninstallRegistryAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (IsVerificationFailure(ex))
                {
                    throw Blocked("Epic.Uninstall.BlockedRegistryFormat",
                        "Legendary's local installation registrations could not be verified for: {0}", installPath);
                }
            }

            string[] RelatedDlcs(Dictionary<string, LegendaryUninstallRegistration> entries)
            {
                try { return LegendaryUninstallData.GetRelatedDlcs(config, appName, entries, ct); }
                catch (Exception ex) when (IsVerificationFailure(ex))
                {
                    throw Blocked("Epic.Uninstall.BlockedDlcMetadataFormat",
                        "The locally installed DLCs could not be assigned safely for: {0}", installPath);
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (removedDlcs > 0)
                ReportUninstallFailure("Epic.UninstallInterrupted", ErrorSeverity.Diagnostic,
                    operation, appName, installPath, storedPrefix, removedDlcs, mainGameRemoved: false);
            throw;
        }
        catch (Exception ex) when (IsVerificationFailure(ex))
        {
            ReportUninstallFailure("Epic.UninstallFailed", ErrorSeverity.Error, operation,
                appName, installPath, storedPrefix, removedDlcs, mainGameRemoved: false, ex);
            if (ex is EpicUninstallBlockedException)
                throw;
            throw Blocked("Epic.Uninstall.BlockedVerificationFormat",
                "The Epic installation could not be safely verified for removal: {0}", installPath);
        }

        result = result with { RemovedDlcCount = removedDlcs };
        if (dlcAppName != null || result.Registration != LegendaryRegistrationState.Removed)
            return result;

        // Persist confirmed deregistration even when file cleanup failed or the UI cancelled.
        ClearInstallState(item, prefixPreserved: hadPrefix, storedInstallPath!);
        if (!result.BackendComplete)
            return result;

        return await CompleteUninstallCleanupAsync(result, item, appName, install, prefix, storedPrefix,
            preserveReferencedPrefix, preserveReferencedInstall, ct).ConfigureAwait(false);
    }

    private async Task<EpicUninstallResult> CompleteUninstallCleanupAsync(EpicUninstallResult result,
        MediaItem item, string appName, StoreDirectoryDeletionHelper.DirectoryIdentity install,
        StoreDirectoryDeletionHelper.DirectoryIdentity? prefix, string? storedPrefix,
        Func<string, Task<bool>>? preserveReferencedPrefix, Func<string, Task<bool>>? preserveReferencedInstall,
        CancellationToken ct)
    {
        var installPath = install.Path;
        var prefixPreserved = result.PrefixPreserved;
        string? preservedInstallDirectory = installPath;
        var cleanupFailed = false;
        var cleanupCancelled = false;
        var operation = "InspectRemainingInstallDirectory";
        try
        {
            ct.ThrowIfCancellationRequested();
            if (EntryExists(installPath))
            {
                install.Verify();
                StoreDirectoryDeletionHelper.RequireNoMountedEntries(install.Path, includeRoot: true);
                if (preserveReferencedInstall != null &&
                    await preserveReferencedInstall(install.Path).ConfigureAwait(false))
                    throw new IOException($"The Epic game directory is now in use: '{install.Path}'.");
                install.Verify();
                var remainingAssessment = AssessDirectory(installPath, item);
                if (remainingAssessment.Status != EpicInstallDirectoryStatus.OwnedDirectory)
                    throw new IOException("The remaining Epic install directory no longer passes ownership/path checks.");

                operation = "RemoveInstallMarker";
                _deleteInstallMarker(Path.Combine(remainingAssessment.FullPath, MarkerFileName));
                operation = "RemoveEmptyInstallDirectory";
                // Nonempty remnants are expected, not an invitation to recursively delete unknown files.
                if (!Directory.EnumerateFileSystemEntries(remainingAssessment.FullPath).Any())
                    _deleteEmptyInstallDirectory(remainingAssessment.FullPath);
            }
            if (!EntryExists(installPath)) preservedInstallDirectory = null;

            operation = "DeletePrefix";
            ct.ThrowIfCancellationRequested();
            if (prefix is { } target && await Task.Run(async () =>
                {
                    if (preserveReferencedPrefix != null &&
                        await preserveReferencedPrefix(target.Path).ConfigureAwait(false))
                        return false;

                    ct.ThrowIfCancellationRequested();
                    if (storedPrefix != item.PrefixPath ||
                        StoreMutationSafety.FindOwnedPrefix(item, install.Path, true) != target)
                        throw new IOException($"The Wine/Proton prefix changed before cleanup: '{target.Path}'.");
                    if (_deletePrefix == null)
                        StoreDirectoryDeletionHelper.DeleteDirectoryTree(target, ct);
                    else
                        _deletePrefix(target.Path, ct);
                    if (EntryExists(target.Path))
                        throw new IOException("The Epic prefix remains after the requested deletion.");
                    return true;
                }, ct).ConfigureAwait(false))
            {
                prefixPreserved = false;
                item.PrefixPath = null;
            }
        }
        catch (OperationCanceledException)
        {
            cleanupCancelled = true;
            ReportUninstallFailure("Epic.UninstallCleanupCancelled", ErrorSeverity.Diagnostic, operation,
                appName, installPath, item.PrefixPath, result.RemovedDlcCount, mainGameRemoved: true);
        }
        catch (Exception ex)
        {
            cleanupFailed = true;
            ReportUninstallFailure("Epic.UninstallCleanupFailed", ErrorSeverity.Warning, operation,
                appName, installPath, item.PrefixPath, result.RemovedDlcCount, mainGameRemoved: true, ex);
        }

        if (preservedInstallDirectory == null)
        {
            var fields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal);
            fields.Remove(CustomFieldKeyHelper.StoreUninstallRemainingInstallPath);
            item.CustomFields = fields;
        }
        return result with
        {
            PrefixPreserved = prefixPreserved,
            PreservedInstallDirectory = preservedInstallDirectory,
            CleanupFailed = cleanupFailed,
            CleanupCancelled = cleanupCancelled
        };
    }

    private static void VerifyRegisteredPath(StoreDirectoryDeletionHelper.DirectoryIdentity target,
        LegendaryUninstallRegistration game)
    {
        try
        {
            if (game.EglGuid != null || game.Platform != "Windows")
                throw Blocked("Epic.Uninstall.BlockedPlatformFormat",
                    "Retromind cannot safely remove an Epic Launcher-synchronized or non-Windows registration: {0}", game.InstallPath);
            if (!Path.IsPathFullyQualified(game.InstallPath) ||
                !char.IsAsciiLetterOrDigit(game.AppName[0]) ||
                game.AppName.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.')) ||
                !FileSystemPathIdentity.Equals(Path.TrimEndingDirectorySeparator(game.InstallPath), target.Path) ||
                StoreDirectoryDeletionHelper.CaptureDirectory(game.InstallPath) != target)
                throw WrongRegistration(game.AppName, target.Path, game.InstallPath);
        }
        catch (Exception ex) when (IsVerificationFailure(ex) && ex is not EpicUninstallBlockedException)
        {
            throw WrongRegistration(game.AppName, target.Path, game.InstallPath);
        }
    }

    private static EpicUninstallFiles VerifyFileRemoval(StoreDirectoryDeletionHelper.DirectoryIdentity target, IEnumerable<string> files)
    {
        try
        {
            return EpicUninstallTree.Inspect(target, CancellationToken.None).HasManifestFiles(files)
                ? EpicUninstallFiles.Remaining : EpicUninstallFiles.Removed;
        }
        catch (Exception ex) when (IsVerificationFailure(ex))
        {
            return EpicUninstallFiles.Unknown;
        }
    }

    private static EpicUninstallTree InspectTree(StoreDirectoryDeletionHelper.DirectoryIdentity target, CancellationToken ct)
    {
        try { return EpicUninstallTree.Inspect(target, ct); }
        catch (Exception ex) when (IsVerificationFailure(ex))
        {
            throw Blocked("Epic.Uninstall.BlockedTreeFormat",
                "The Epic game folder cannot be safely inspected or contains a link, special file or mount: {0}",
                target.Path);
        }
    }

    private static LegendaryUninstallManifest CaptureManifest(string config, LegendaryUninstallRegistration game, string path)
    {
        try { return LegendaryUninstallData.CaptureManifest(config, game); }
        catch (Exception ex) when (IsVerificationFailure(ex)) { throw BadManifest(game.AppName, path); }
    }

    private static bool IsVerificationFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or LegendaryCliException or
            InvalidOperationException or ArgumentException or KeyNotFoundException;

    private static EpicUninstallBlockedException WrongRegistration(string appName, string expected, string? reported) =>
        Blocked("Epic.Uninstall.BlockedRegistrationFormat",
            "Legendary's registration for '{0}' does not match the managed game folder. Expected {1}. Registered {2}.",
            appName, expected, reported ?? UninstallText("Epic.Uninstall.RegistrationMissing", "missing"));

    private static EpicUninstallBlockedException BadManifest(string appName, string path) =>
        Blocked("Epic.Uninstall.BlockedManifestFormat",
            "The installed manifest for '{0}' could not be verified or contains unsafe paths. Game folder: {1}",
            appName, path);

    private static EpicUninstallBlockedException Blocked(string key, string fallback, params object[] values) =>
        new(string.Format(CultureInfo.CurrentCulture, UninstallText(key, fallback), values));

    private static string UninstallText(string key, string fallback) =>
        Strings.ResourceManager.GetString(key, Strings.Culture) ?? fallback;

}

internal sealed class EpicUninstallBlockedException(string message) : InvalidOperationException(message);
