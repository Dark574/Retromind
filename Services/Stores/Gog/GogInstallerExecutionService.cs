using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Retromind.Helpers;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogLinuxInstallerExecutionRequest(
    string StoreGameId,
    string InstallPath,
    GogDownloadedInstallerPackage DownloadedPackage,
    bool UseTemporaryDestination,
    bool RequirePayloadChange,
    StoreDirectoryDeletionHelper.DirectoryIdentity? ConfirmedDirectory = null,
    Func<Task>? VerifyInstallMutation = null,
    Action? InstallerStarting = null,
    LocalInstallerSource? PreservedSource = null);

internal sealed record GogInstallerExecutionResult(
    bool Success, string? ErrorMessage = null, bool? PackageFilesVerified = null);

/// <summary>
/// Owns platform-specific GOG installer workflows independently from dialogs
/// and media-item mutation.
/// </summary>
public sealed partial class GogInstallerExecutionService
{
    private readonly GogInstallerProcessService _processService;
    private readonly string _libraryRoot;

    public GogInstallerExecutionService(GogInstallerProcessService processService, string libraryRoot)
    {
        _processService = processService ?? throw new ArgumentNullException(nameof(processService));
        if (string.IsNullOrWhiteSpace(libraryRoot))
            throw new ArgumentException("A library root is required.", nameof(libraryRoot));

        _libraryRoot = Path.GetFullPath(libraryRoot);
    }

    internal async Task<GogInstallerExecutionResult> RunLinuxAsync(
        GogLinuxInstallerExecutionRequest request,
        Action<string> appendLog,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(appendLog);

        GogInstallerExecutionResult Fail(string message) => new(false, message);

        cancellationToken.ThrowIfCancellationRequested();
        var target = request.ConfirmedDirectory ?? StoreMutationSafety.CaptureInstallDirectory(request.InstallPath, removeRoot: false);
        if (!PathsEqual(target.Path, request.InstallPath))
            return Fail("The native GOG destination changed after confirmation.");
        target.Verify();
        var staging = StoreDirectoryDeletionHelper.CaptureDirectory(request.DownloadedPackage.StagingDirectory);

        var baseline = request.RequirePayloadChange
            ? GogInstallPayloadTracker.Capture(request.InstallPath)
            : default;
        var installerPath = request.DownloadedPackage.EntryFilePath;
        var installerEntry = VerifyInstallerEntry(staging, installerPath);
        if (request.PreservedSource == null)
            EnsureExecutableBitBestEffort(installerPath);
        else if (request.PreservedSource.Interpreter == null &&
                 (request.PreservedSource.Stamp.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            return Fail("The prepared native installer has no usable interpreter or executable permission.");
        appendLog($"Install path: {request.InstallPath}");
        appendLog($"Staging path: {request.DownloadedPackage.StagingDirectory}");

        var effectiveInstallPath = request.UseTemporaryDestination
            ? ResolveSafeDestinationPath(request.InstallPath)
            : request.InstallPath;
        LinuxDestinationAlias? existingInstallAlias = null;
        if (!request.UseTemporaryDestination &&
            OperatingSystem.IsLinux() &&
            HasShellSensitivePathCharacters(request.InstallPath))
        {
            try
            {
                existingInstallAlias = CreateSafeDestinationAlias(target);
                effectiveInstallPath = existingInstallAlias.Path;
                appendLog($"Installer destination (safe alias): {effectiveInstallPath}");
            }
            catch (Exception ex)
            {
                return Fail($"Could not create a safe Linux installer destination alias: {ex.Message}");
            }
        }

        var usesTemporaryInstallPath = request.UseTemporaryDestination &&
                                       !PathsEqual(effectiveInstallPath, request.InstallPath);
        var effective = usesTemporaryInstallPath
            ? StoreMutationSafety.CaptureInstallDirectory(effectiveInstallPath, removeRoot: true)
            : target;
        if (usesTemporaryInstallPath)
            appendLog($"Installer destination (temporary): {effectiveInstallPath}");

        var compatibilityEnvironment = _processService.PrepareLinuxCompatibilityEnvironment(appendLog);
        try
        {
            if (request.VerifyInstallMutation != null)
                await request.VerifyInstallMutation().ConfigureAwait(false);
            LogMetadataRepair(GogLinuxInstallRelocationRepair.RepairFromManifest(target, cancellationToken));

            var profiles = BuildArgumentProfiles(effectiveInstallPath);
            var profileSucceeded = false;
            for (var index = 0; index < profiles.Count; index++)
            {
                var profile = profiles[index];
                var startInfo = _processService.CreateStartInfo(request.DownloadedPackage.StagingDirectory);
                GogInstallerProcessService.ApplyLinuxCompatibilityEnvironment(startInfo, compatibilityEnvironment);
                ConfigureInstaller(startInfo);
                foreach (var argument in profile.Arguments)
                    startInfo.ArgumentList.Add(argument);

                appendLog($"[Linux installer] Attempt {index + 1}/{profiles.Count} ({profile.Name})");
                appendLog($"> {GogInstallerProcessService.FormatCommand(startInfo)}");

                await VerifyBeforeInstallerAsync().ConfigureAwait(false);
                request.InstallerStarting?.Invoke();
                var execution = await _processService.ExecuteAsync(
                    startInfo,
                    appendLog,
                    cancellationToken).ConfigureAwait(false);
                if (!execution.Started)
                {
                    LogRecovery();
                    return Fail(execution.StartErrorMessage ?? "Installer process could not be started.");
                }

                if (execution.ExitCode == 0)
                {
                    profileSucceeded = true;
                    break;
                }

                if (index < profiles.Count - 1 &&
                    (execution.HasUnsupportedFlagsError ||
                     execution.HasShellParsingError ||
                     execution.HasTerminalSpawnError))
                {
                    if (execution.HasUnsupportedFlagsError)
                        appendLog("Installer rejected flags, retrying with compatibility profile.");
                    else if (execution.HasShellParsingError)
                        appendLog("Installer hit shell argument parsing issue, retrying with compatibility profile.");
                    else
                        appendLog("Installer hit terminal launch issue, retrying with compatibility profile.");
                    continue;
                }

                break;
            }

            if (!profileSucceeded)
            {
                appendLog("[Linux installer] Fallback: extract mode (noexec + startmojo direct)");
                var fallbackResult = await RunViaExtractedStartMojoAsync(
                    ConfigureInstaller,
                    request.DownloadedPackage.StagingDirectory,
                    effectiveInstallPath,
                    compatibilityEnvironment,
                    appendLog,
                    VerifyBeforeInstallerAsync,
                    request.InstallerStarting,
                    cancellationToken).ConfigureAwait(false);
                if (!fallbackResult.Success)
                {
                    LogRecovery();
                    return fallbackResult;
                }
            }

            if (request.VerifyInstallMutation != null)
                await request.VerifyInstallMutation().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            target.Verify();
            existingInstallAlias?.Verify();
            if (usesTemporaryInstallPath)
            {
                // Check the existing and incoming manifests in their own trees before merging.
                GogLinuxInstallRelocationRepair.RepairInstallerOutput(target, target.Path, target.Path, cancellationToken);
                LogMetadataRepair(GogLinuxInstallRelocationRepair.RepairInstallerOutput(
                    effective, target.Path, effective.Path, cancellationToken));
                if (request.VerifyInstallMutation != null)
                    await request.VerifyInstallMutation().ConfigureAwait(false);
                appendLog($"Promoting install from temporary path to requested path: {request.InstallPath}");
                await GogLinuxInstallTransfer.MoveDirectoryContentsOverwrite(effective, target, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                LogMetadataRepair(GogLinuxInstallRelocationRepair.RepairInstallerOutput(
                    target, target.Path, effectiveInstallPath, cancellationToken));
            }

            EnsureInstalledExecutablePermissionsBestEffort(target, cancellationToken);
            if (request.RequirePayloadChange && !GogInstallPayloadTracker.HasChanged(request.InstallPath, baseline))
            {
                LogRecovery();
                return Fail(
                    "Linux installer exited without changing game files. " +
                    "The installation may have been declined or cancelled.");
            }

            if (usesTemporaryInstallPath)
            {
                effective.Verify();
                Directory.Delete(effective.Path, recursive: false);
            }
            return new GogInstallerExecutionResult(true);
        }
        catch (OperationCanceledException)
        {
            LogRecovery();
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ex.InnerException is XmlException xmlError)
                appendLog($"[MojoSetup] {nameof(XmlException)}: {xmlError.Message}");
            LogRecovery();
            return Fail(ex.Message);
        }
        finally
        {
            GogInstallerProcessService.CleanupLinuxCompatibilityEnvironment(compatibilityEnvironment);
            TryDeleteDestinationAlias(existingInstallAlias);
        }

        async Task VerifyBeforeInstallerAsync()
        {
            if (request.VerifyInstallMutation != null)
                await request.VerifyInstallMutation().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            target.Verify();
            GogLinuxInstallTree.Inspect(effective, cancellationToken).RequireSingleLinks();
            existingInstallAlias?.Verify();
            if (VerifyInstallerEntry(staging, installerPath) != installerEntry)
                throw new IOException($"The Linux GOG installer changed: '{installerPath}'.");
        }

        void ConfigureInstaller(ProcessStartInfo startInfo)
        {
            if (request.PreservedSource is { Interpreter: { } interpreter } source && Path.IsPathFullyQualified(interpreter))
            {
                startInfo.FileName = interpreter;
                if (source.InterpreterOption is { } option)
                    startInfo.ArgumentList.Add(option);
                startInfo.ArgumentList.Add(installerPath);
            }
            else
                startInfo.FileName = installerPath;
        }

        void LogMetadataRepair(int repairedFiles)
        {
            if (repairedFiles > 0)
                appendLog($"Repaired {repairedFiles} relocated MojoSetup metadata file(s).");
        }

        void LogRecovery()
        {
            appendLog($"[Recovery] Retry with the same managed game folder. Installer files remain in '{staging.Path}'.");
            if (usesTemporaryInstallPath)
                appendLog($"[Recovery] Remaining temporary installation data: '{effective.Path}'.");
        }
    }

    internal static bool HasShellSensitivePathCharacters(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        foreach (var character in path)
        {
            if (character is ' ' or '\t' or '\r' or '\n' or '(' or ')' or '\'' or '"' or '`' or '$' or '\\' or '#' or
                '&' or ';' or '|' or '<' or '>' or '*' or '?' or '[' or ']' or '{' or '}' or '!')
            {
                return true;
            }
        }

        return false;
    }

    private async Task<GogInstallerExecutionResult> RunViaExtractedStartMojoAsync(
        Action<ProcessStartInfo> configureInstaller,
        string installerWorkingDirectory,
        string installPath,
        GogLinuxInstallerCompatibilityEnvironment compatibilityEnvironment,
        Action<string> appendLog,
        Func<Task> verifyBeforeInstaller,
        Action? installerStarting,
        CancellationToken cancellationToken)
    {
        var extractionRoot = Directory
            .CreateTempSubdirectory("retromind-gog-extract-")
            .FullName;
        var extraction = StoreMutationSafety.CaptureInstallDirectory(extractionRoot, removeRoot: true);
        try
        {
            var extractStartInfo = _processService.CreateStartInfo(installerWorkingDirectory);
            GogInstallerProcessService.ApplyLinuxCompatibilityEnvironment(extractStartInfo, compatibilityEnvironment);
            configureInstaller(extractStartInfo);
            extractStartInfo.ArgumentList.Add("--noexec");
            extractStartInfo.ArgumentList.Add("--target");
            extractStartInfo.ArgumentList.Add(extractionRoot);

            appendLog($"> {GogInstallerProcessService.FormatCommand(extractStartInfo)}");
            await verifyBeforeInstaller().ConfigureAwait(false);
            extraction.Verify();
            var extractExecution = await _processService.ExecuteAsync(
                extractStartInfo,
                appendLog,
                cancellationToken).ConfigureAwait(false);
            if (!extractExecution.Started)
            {
                return new GogInstallerExecutionResult(
                    false,
                    extractExecution.StartErrorMessage ?? "Installer extraction process could not be started.");
            }

            if (extractExecution.ExitCode != 0)
                return new GogInstallerExecutionResult(false, $"Exit code {extractExecution.ExitCode}");

            var startMojoPath = Path.Combine(extractionRoot, "startmojo.sh");
            var runStartMojoInfo = _processService.CreateStartInfo(extractionRoot);
            GogInstallerProcessService.ApplyLinuxCompatibilityEnvironment(runStartMojoInfo, compatibilityEnvironment);
            runStartMojoInfo.FileName = startMojoPath;
            runStartMojoInfo.ArgumentList.Add("--i-agree-to-all-licenses");
            runStartMojoInfo.ArgumentList.Add("--noreadme");
            runStartMojoInfo.ArgumentList.Add("--destination");
            runStartMojoInfo.ArgumentList.Add(installPath);

            appendLog($"> {GogInstallerProcessService.FormatCommand(runStartMojoInfo)}");
            await verifyBeforeInstaller().ConfigureAwait(false);
            VerifyInstallerEntry(extraction, startMojoPath);
            EnsureExecutableBitBestEffort(startMojoPath);
            installerStarting?.Invoke();
            var runExecution = await _processService.ExecuteAsync(
                runStartMojoInfo,
                appendLog,
                cancellationToken).ConfigureAwait(false);
            if (!runExecution.Started)
            {
                return new GogInstallerExecutionResult(
                    false,
                    runExecution.StartErrorMessage ?? "startmojo process could not be started.");
            }

            return runExecution.ExitCode == 0
                ? new GogInstallerExecutionResult(true)
                : new GogInstallerExecutionResult(false, $"Exit code {runExecution.ExitCode}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(extractionRoot))
                {
                    StoreDirectoryDeletionHelper.DeleteDirectoryTree(extraction, CancellationToken.None);
                }
            }
            catch
            {
                // Best-effort cleanup of extracted installer files.
            }
        }
    }

    private static IReadOnlyList<LinuxInstallerArgumentProfile> BuildArgumentProfiles(string installPath) =>
    [
        new(
            "makeself-pass-through",
            ["--nox11", "--", "--i-agree-to-all-licenses", "--noreadme", "--destination", installPath]),
        new(
            "legacy-direct",
            ["--nox11", "--i-agree-to-all-licenses", "--noreadme", "--destination", installPath]),
        new(
            "pass-through-destination-only",
            ["--nox11", "--", "--destination", installPath]),
        new(
            "legacy-destination-only",
            ["--nox11", "--destination", installPath])
    ];

    private static string ResolveSafeDestinationPath(string requestedInstallPath)
    {
        if (!HasShellSensitivePathCharacters(requestedInstallPath))
            return requestedInstallPath;

        return Directory
            .CreateTempSubdirectory("retromind-gog-install-")
            .FullName;
    }

    private sealed record LinuxDestinationAlias(StoreDirectoryDeletionHelper.DirectoryIdentity Root,
        StoreDirectoryDeletionHelper.DirectoryIdentity Target, LinuxFileSystemHelper.EntryIdentity Entry) : IDisposable
    {
        internal string Path => System.IO.Path.Combine(Root.Path, "target");

        public void Dispose() => TryDeleteDestinationAlias(this);

        internal void Verify()
        {
            Root.Verify();
            Target.Verify();
            if (LinuxFileSystemHelper.ReadEntryIdentity(Path) != Entry ||
                !string.Equals(new DirectoryInfo(Path).LinkTarget, Target.Path, StringComparison.Ordinal))
                throw new IOException($"The private GOG destination alias changed: '{Path}'.");
        }
    }

    private static LinuxDestinationAlias CreateSafeDestinationAlias(StoreDirectoryDeletionHelper.DirectoryIdentity target)
    {
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(
            Directory.CreateTempSubdirectory("retromind-gog-target-").FullName);
        var link = Path.Combine(root.Path, "target");
        root.Verify();
        target.Verify();
        Directory.CreateSymbolicLink(link, target.Path);
        var identity = LinuxFileSystemHelper.ReadEntryIdentity(link);
        if (identity is not { IsLink: true })
            throw new IOException($"Could not verify the private GOG destination alias: '{link}'.");
        return new LinuxDestinationAlias(root, target, identity.Value);
    }

    private static void TryDeleteDestinationAlias(LinuxDestinationAlias? alias)
    {
        if (alias == null)
            return;

        try
        {
            alias.Verify();
            File.Delete(alias.Path);
            Directory.Delete(alias.Root.Path, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[GOG] Failed to remove private installer alias '{alias.Path}': {ex.Message}");
        }
    }

    private static LinuxFileSystemHelper.EntryIdentity VerifyInstallerEntry(
        StoreDirectoryDeletionHelper.DirectoryIdentity staging, string installer)
    {
        staging.Verify();
        if (!PathsEqual(Path.GetDirectoryName(Path.GetFullPath(installer))!, staging.Path) ||
            LinuxFileSystemHelper.ReadEntryIdentity(installer, out var links) is not { IsRegularFile: true } file ||
            file.MountId != staging.Entry.MountId || links != 1)
            throw new IOException($"The GOG installer is missing or unsafe: '{installer}'.");
        return file;
    }

    private static bool PathsEqual(string pathA, string pathB) => FileSystemPathIdentity.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathA)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(pathB)));

    private static void EnsureInstalledExecutablePermissionsBestEffort(
        StoreDirectoryDeletionHelper.DirectoryIdentity install, CancellationToken ct)
    {
        var tree = GogLinuxInstallTree.Inspect(install, ct);
        foreach (var (relative, entry) in tree.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Identity.IsRegularFile || entry.Links != 1 ||
                GogLinuxInstallTree.IsRetromindEntry(relative.Split('/')[0]))
                continue;

            var path = tree.FullPath(relative);
            if (Path.GetExtension(path).Length == 0)
                tree.Verify(relative, entry);
            if (ShouldEnsureExecutableBit(path))
            {
                tree.Verify(relative, entry);
                LinuxFileSystemHelper.EnsureExecutableBitBestEffort(path);
            }
        }
    }

    internal static void EnsureSelectedExecutableBestEffort(StoreDirectoryDeletionHelper.DirectoryIdentity install, string path)
    {
        if (!StoreMutationSafety.Contains(install.Path, path) || !FileSystemPathIdentity.Equals(Path.GetFullPath(path), path) ||
            StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path) ||
            LinuxFileSystemHelper.ReadEntryIdentity(path, out var links) is not { IsRegularFile: true } file ||
            links != 1 || file.MountId != install.Entry.MountId)
            return;

        install.Verify();
        if (!StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path) &&
            LinuxFileSystemHelper.ReadEntryIdentity(path, out links) == file && links == 1)
            LinuxFileSystemHelper.EnsureExecutableBitBestEffort(path);
    }

    private static bool ShouldEnsureExecutableBit(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;
        if (fileName.Equals("start.sh", StringComparison.OrdinalIgnoreCase))
            return true;

        var extension = Path.GetExtension(fileName);
        if (!string.IsNullOrWhiteSpace(extension))
        {
            return extension.Equals(".sh", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".run", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".x86", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".x86_64", StringComparison.OrdinalIgnoreCase) ||
                   extension.Equals(".AppImage", StringComparison.OrdinalIgnoreCase);
        }

        return LooksLikeElfBinary(filePath);
    }

    private static bool LooksLikeElfBinary(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length < 4)
                return false;

            Span<byte> magic = stackalloc byte[4];
            return stream.Read(magic) == 4 &&
                   magic[0] == 0x7F &&
                   magic[1] == (byte)'E' &&
                   magic[2] == (byte)'L' &&
                   magic[3] == (byte)'F';
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureExecutableBitBestEffort(string filePath)
    {
        if (!OperatingSystem.IsLinux())
            return;

        try
        {
            var mode = File.GetUnixFileMode(filePath);
            if ((mode & UnixFileMode.UserExecute) == 0)
                File.SetUnixFileMode(filePath, mode | UnixFileMode.UserExecute);
        }
        catch
        {
            // The installer may already be executable or live on a filesystem without Unix modes.
        }
    }

    internal const UnixFileMode PrivateExecutableMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private sealed record LinuxInstallerArgumentProfile(string Name, IReadOnlyList<string> Arguments);
}
