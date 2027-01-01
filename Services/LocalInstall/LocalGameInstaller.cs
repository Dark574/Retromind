using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Services.LocalInstall;

internal sealed record LocalInstallRunner(string Name, WinePrefixRuntime Runtime, string? Executable,
    string? ProfileId = null, string? RunnerId = null, string? ProtonPath = null)
{
    public override string ToString() => Name;
}

internal sealed record LocalInstallRequest(LocalInstallerSource Source, LocalInstallPlatform Platform, string Destination,
    string Arguments, string? WorkingDirectory, LocalInstallRunner? Runner = null, string? Prefix = null,
    string? ExpectedWindowsTarget = null, IReadOnlyDictionary<string, string>? Environment = null, bool AdditionalSoftware = false,
    StoreDirectoryDeletionHelper.DirectoryIdentity? ConfirmedDirectory = null, string? ExistingPrefixIdentity = null);

internal sealed class LocalInstallerExitException(string message, int exitCode) : IOException(message)
{
    internal int ExitCode { get; } = exitCode;
}

internal sealed class LocalGameInstaller(string libraryRoot)
{
    private readonly GogInstallerProcessService _process = new();

    internal string? PreviewWindowsTarget(LocalInstallRunner runner, string prefixPath, string destination,
        IReadOnlyDictionary<string, string>? environment)
    {
        var prefix = ResolvePrefix(runner, prefixPath, environment);
        return WindowsTarget(prefix, Path.GetFullPath(destination), preview: true);
    }

    internal string ResolveCompatibilityRoot(LocalInstallRunner runner, string? prefixPath,
        IReadOnlyDictionary<string, string>? environment) => ResolvePrefix(runner, prefixPath, environment).CompatRoot;

    internal string CaptureExistingPrefix(LocalInstallRunner runner, string? prefixPath,
        IReadOnlyDictionary<string, string>? environment) =>
        CaptureExistingPrefix(ResolvePrefix(runner, prefixPath, environment), out _);

    internal PrefixResolution ResolveAdditionalPrefix(LocalInstallRunner runner, string? prefixPath,
        IReadOnlyDictionary<string, string>? environment)
    {
        var prefix = ResolvePrefix(runner, prefixPath, environment);
        if (prefix.State != PrefixTreeState.Initialized)
            throw new IOException(Get("AdditionalPrefixUnavailable", "The existing Windows prefix is missing or incomplete."));
        return prefix;
    }

    internal string? PreviewAdditionalWindowsTarget(LocalInstallRunner runner, string prefixPath, string destination,
        IReadOnlyDictionary<string, string>? environment) =>
        WindowsTarget(ResolveAdditionalPrefix(runner, prefixPath, environment), Path.GetFullPath(destination), preview: false);

    internal async Task RunAsync(LocalInstallRequest request, Action<string> log, CancellationToken ct,
        LocalInstallerLease? preparedSource = null, Action<StoreDirectoryDeletionHelper.DirectoryIdentity>? beforeLaunch = null,
        LaunchProcessOwnership? ownership = null)
    {
        ct.ThrowIfCancellationRequested();
        using var acquired = preparedSource == null && request.Source.AcquireLease is { } acquire
            ? await acquire(ct).ConfigureAwait(false) : null;
        var sourceLease = preparedSource ?? acquired;
        RequireOutsideSourceArchive(sourceLease?.ArchiveRoot, request.Destination);
        request.Source.Verify();
        if (request.AdditionalSoftware && request.Runner != null && ownership != null && request.ExistingPrefixIdentity == null)
            throw new IOException(Get("MissingPrefix", "Select a Windows prefix."));
        if (request.Platform != request.Source.Platform)
            throw new IOException(Get("UnsupportedInstaller", "Select an executable installer for the chosen platform."));
        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory) && !Path.IsPathFullyQualified(request.WorkingDirectory))
            throw new IOException(Get("WorkingDirectoryRequired", "Enter an absolute path for the installer working directory."));
        var workingDirectory = StoreDirectoryDeletionHelper.CaptureDirectory(string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? request.Source.Directory.Path : request.WorkingDirectory);
        var startInfo = _process.CreateStartInfo(workingDirectory.Path);
        // Keep stdin inherited for installers that read directly from the terminal.
        var source = request.Source;
        TemporaryInstaller? temporary = null;
        try
        {
            GogWineInstallerCancellation? windowsCancellation = null;
            PrefixResolution? prefix = null;
            StoreDirectoryDeletionHelper.DirectoryIdentity target;
            if (request.Environment != null && (ownership != null || request.Platform == LocalInstallPlatform.Windows))
                foreach (var (key, value) in request.Environment)
                {
                    if (ChildProcessEnvironment.IsCopiedCredential(key, value)) continue;
                    startInfo.Environment[key] = EnvironmentPathHelper.NormalizeDataRootPathIfNeeded(key, value);
                }
            if (request.Platform == LocalInstallPlatform.Windows)
            {
                var runner = request.Runner ?? throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
                var runnerPath = ResolveTool(runner.Executable) ??
                    throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
                if (runner.Runtime == WinePrefixRuntime.Umu)
                    foreach (var (key, value) in LocalUmuEnvironment.Prepare(startInfo, runner.ProtonPath))
                        startInfo.Environment[key] = value;

                prefix = ResolvePrefix(runner, request.Prefix!, request.Environment);
                RequireOutsideSourceArchive(sourceLease?.ArchiveRoot, prefix.CompatRoot);
                RequireOutsideSourceArchive(sourceLease?.ArchiveRoot, prefix.ResolvedWindowsPrefix!);
                if (StoreMutationSafety.Contains(Path.GetFullPath(request.Destination), prefix.CompatRoot))
                    throw new IOException(Get("UnsafeTarget", "Choose a separate, safe installation directory."));
                target = PrepareTarget(request);
                if (request.ExistingPrefixIdentity is { } binding)
                {
                    if (CaptureExistingPrefix(prefix, out var devices) != binding)
                        throw new IOException(Get("PrefixChanged", "The selected prefix changed before the installer started."));
                    if (ownership == null)
                        PrefixPathHelper.EnsurePortableGamesDriveMapping(prefix.CompatRoot, devices.Path, libraryRoot);
                    devices.Verify();
                }
                else
                    PreparePrefix(prefix);
                if (WindowsTarget(prefix, target.Path, preview: false) is not { } windowsTarget ||
                    !string.Equals(windowsTarget, request.ExpectedWindowsTarget, StringComparison.Ordinal))
                    throw new IOException(Get("MappingChanged", "The drive mapping changed. Reopen the setup to confirm the new Windows path."));

                startInfo.FileName = runnerPath;
                startInfo.Environment["WINEPREFIX"] = runner.Runtime == WinePrefixRuntime.Umu
                    ? prefix.CompatRoot : prefix.WindowsPrefix;
                if (runner.Runtime is WinePrefixRuntime.Umu or WinePrefixRuntime.Proton)
                    startInfo.Environment["STEAM_COMPAT_DATA_PATH"] = prefix.CompatRoot;
                else
                {
                    if (prefix.PortableProfile)
                        startInfo.Environment["USER"] = WinePrefixService.PortableProfileUser;
                    startInfo.Environment.Remove("STEAM_COMPAT_DATA_PATH");
                }
                if (runner.Runtime == WinePrefixRuntime.Proton)
                    startInfo.ArgumentList.Add("run");

                startInfo.ArgumentList.Add(source.Path);
                if (ownership == null)
                {
                    windowsCancellation = new GogWineInstallerCancellation(source.Path);
                    windowsCancellation.Mark(startInfo);
                }
                log(windowsTarget);
            }
            else
            {
                target = PrepareTarget(request);
                (startInfo.FileName, temporary) = await NativeExecutableAsync(source, startInfo, sourceLease?.ArchiveRoot != null, ct).ConfigureAwait(false);
            }

            foreach (var argument in LaunchCommandLineHelper.SplitArguments(request.Arguments))
                startInfo.ArgumentList.Add(argument);

            StoreDirectoryDeletionHelper.RequireNoMountedEntries(target.Path, includeRoot: false);
            target.Verify();
            workingDirectory.Verify();
            source.Verify();
            sourceLease?.Verify();
            if (prefix != null && !WinePrefixService.StillSelectsSameTree(prefix))
                throw new IOException(Get("PrefixChanged", "The selected prefix changed before the installer started."));
            if (prefix != null && request.ExistingPrefixIdentity is { } existing &&
                CaptureExistingPrefix(prefix, out _) != existing)
                throw new IOException(Get("PrefixChanged", "The selected prefix changed before the installer started."));

            beforeLaunch?.Invoke(target);
            target.Verify();
            sourceLease?.Verify();
            var result = await _process.ExecuteAsync(startInfo, log, ct, windowsCancellation, ownership).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!result.Started || result.ExitCode != 0 || result.HasRuntimeCrashError)
            {
                var hint = request.Runner?.Runtime == WinePrefixRuntime.Umu
                    ? " " + Get("UmuFailed", "If the Steam runtime could not start, check whether its Linux containers can run on this system.") : "";
                var message = string.Format(Get("ExitFailed", "The installer did not complete successfully (exit code {0})."), result.ExitCode) + hint;
                throw ownership != null ? new LocalInstallerExitException(message, result.ExitCode) : new IOException(message);
            }
            target.Verify();
            sourceLease?.Verify();
        }
        finally
        {
            if (temporary != null)
                temporary.Dispose();
        }

    }

    internal void ValidateArchiveDestination(LocalInstallRequest request, string archiveRoot, bool existingMappingOnly = false)
    {
        RequireOutsideSourceArchive(archiveRoot, request.Destination);
        if (StoreInstallPathSafety.IsDangerousInstallPath(request.Destination) ||
            GogInstallDirectorySafety.ContainsSymbolicLinkInPath(request.Destination))
            throw new IOException(Get("UnsafeTarget", "Choose a separate, safe installation directory."));
        if (request.Runner is { } runner)
        {
            if (ResolveTool(runner.Executable) == null || runner.Runtime == WinePrefixRuntime.Umu &&
                RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner.ProtonPath) == null)
                throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
            var prefix = ResolvePrefix(runner, request.Prefix, request.Environment);
            RequireOutsideSourceArchive(archiveRoot, prefix.CompatRoot);
            RequireOutsideSourceArchive(archiveRoot, prefix.ResolvedWindowsPrefix!);
            if (StoreMutationSafety.Contains(Path.GetFullPath(request.Destination), prefix.CompatRoot) ||
                WindowsTarget(prefix, request.Destination, preview: !existingMappingOnly) != request.ExpectedWindowsTarget)
                throw new IOException(Get("MappingChanged", "The drive mapping changed. Reopen the setup to confirm the new Windows path."));
        }
    }

    private static void RequireOutsideSourceArchive(string? root, string path)
    {
        if (root != null && (StoreMutationSafety.Contains(root, path) || StoreMutationSafety.Contains(path, root)))
            throw new IOException(Get("ArchiveUnsafeTarget", "Choose an installation directory and prefix outside the source archive."));
    }

    internal static IReadOnlyList<ItchLaunchTarget> FindLaunchTargets(string destination, LocalInstallPlatform platform,
        CancellationToken ct) =>
        ItchLaunchTarget.Find(StoreDirectoryDeletionHelper.CaptureDirectory(destination),
            platform == LocalInstallPlatform.Windows ? "windows" : "linux", cancellationToken: ct);

    private static StoreDirectoryDeletionHelper.DirectoryIdentity PrepareTarget(LocalInstallRequest request)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.Destination));
        if (StoreInstallPathSafety.IsDangerousInstallPath(path) ||
            !request.AdditionalSoftware && StoreMutationSafety.Contains(path, request.Source.Path))
            throw new IOException(Get("UnsafeTarget", "Choose a separate, safe installation directory."));

        var target = request.AdditionalSoftware
            ? request.ConfirmedDirectory ?? StoreDirectoryDeletionHelper.CaptureDirectory(path)
            : StoreDirectoryDeletionHelper.PrepareDirectory(path);
        if (!FileSystemPathIdentity.Equals(target.Path, path))
            throw new IOException(Get("UnsafeTarget", "Choose a separate, safe installation directory."));
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(path, includeRoot: false);
        if (!request.AdditionalSoftware && Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException(Get("TargetOccupied", "Choose an empty directory for the new installation."));
        target.Verify();
        return target;
    }

    private PrefixResolution ResolvePrefix(LocalInstallRunner runner, string? path,
        IReadOnlyDictionary<string, string>? environment)
    {
        PrefixResolution? prefix = null;
        if (environment != null)
        {
            prefix = WinePrefixService.ResolveExplicitOverride(runner.Runtime, environment, out var overridden);
            if (overridden && prefix == null)
                throw new IOException(Get("UnsafePrefix", "The selected prefix layout cannot be used safely."));
        }
        if (prefix == null)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new IOException(Get("MissingPrefix", "Select a Windows prefix."));
            prefix = WinePrefixService.ResolveManaged(PrefixPathHelper.ResolveAbsolutePrefixPath(path, libraryRoot), runner.Runtime, libraryRoot);
        }
        if (!prefix.CanPrepare || StoreInstallPathSafety.IsDangerousInstallPath(prefix.CompatRoot) ||
            StoreInstallPathSafety.IsDangerousInstallPath(prefix.ResolvedWindowsPrefix!))
            throw new IOException(Get("UnsafePrefix", "The selected prefix layout cannot be used safely."));
        return prefix;
    }

    private void PreparePrefix(PrefixResolution prefix)
    {
        WinePrefixService.PreparePortableProfile(prefix, libraryRoot);
        var windows = prefix.ResolvedWindowsPrefix!;
        StoreDirectoryDeletionHelper.PrepareDirectory(windows);
        StoreDirectoryDeletionHelper.PrepareDirectory(Path.Combine(windows, "drive_c"));
        var devices = StoreDirectoryDeletionHelper.PrepareDirectory(Path.Combine(windows, "dosdevices"));
        PrefixPathHelper.EnsureDosDeviceMapping(devices.Path, "c:", "../drive_c");
        PrefixPathHelper.EnsureDosDeviceMapping(devices.Path, "z:", "/");
        PrefixPathHelper.EnsurePortableGamesDriveMapping(prefix.CompatRoot, devices.Path, libraryRoot);
        devices.Verify();
    }

    private static string CaptureExistingPrefix(PrefixResolution prefix,
        out StoreDirectoryDeletionHelper.DirectoryIdentity devices)
    {
        var compat = StoreDirectoryDeletionHelper.CaptureDirectory(prefix.CompatRoot);
        var windows = StoreDirectoryDeletionHelper.CaptureDirectory(prefix.ResolvedWindowsPrefix!);
        var drive = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(windows.Path, "drive_c"));
        devices = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(windows.Path, "dosdevices"));
        return GogArchiveManifestStore.CheckKey(new { Compat = compat.Entry, Windows = windows.Entry, Drive = drive.Entry, Devices = devices.Entry });
    }

    private string? WindowsTarget(PrefixResolution prefix, string target, bool preview)
    {
        var windows = prefix.ResolvedWindowsPrefix!;
        var devices = Path.Combine(windows, "dosdevices");
        var games = Path.Combine(libraryRoot, "Games");
        if (StoreMutationSafety.Contains(games, target) &&
            (preview ? PrefixPathHelper.EnsurePortableGamesDriveMapping(prefix.CompatRoot, devices, libraryRoot, preview: true)
                     : FindGamesDrive()) is { } gamesDrive)
            return FormatWindows(gamesDrive, games, target);

        return Enumerable.Range('a', 26).Select(code => (Letter: (char)code, Directory: ReadDrive((char)code)))
            .Where(drive => drive.Directory != null && StoreMutationSafety.Contains(drive.Directory, target))
            .OrderByDescending(drive => drive.Directory!.Length)
            .Select(drive => FormatWindows(drive.Letter.ToString().ToUpperInvariant(), drive.Directory!, target))
            .FirstOrDefault();

        string? FindGamesDrive() => Enumerable.Range('d', 'r' - 'd' + 1).Select(code => (Letter: (char)code, Directory: ReadDrive((char)code)))
            .Where(drive => drive.Directory != null && FileSystemPathIdentity.Equals(drive.Directory, games))
            .OrderByDescending(drive => drive.Letter)
            .Select(drive => drive.Letter.ToString().ToUpperInvariant()).FirstOrDefault();

        string? ReadDrive(char letter)
        {
            var link = Path.Combine(devices, $"{letter}:");
            if (PrefixPathHelper.FileSystemEntryExists(link + ":"))
                return null;
            if (PrefixPathHelper.FileSystemEntryExists(link))
                return WinePrefixService.ResolvePrefixReferencePath(link);
            return preview ? letter switch { 'c' => Path.Combine(windows, "drive_c"), 'z' => "/", _ => null } : null;
        }
    }

    private static string? FormatWindows(string letter, string root, string target)
    {
        var relative = Path.GetRelativePath(root, target);
        if (relative != "." && relative.Split('/').Any(part => part.EndsWith(' ') || part.EndsWith('.') ||
            part.Any(character => char.IsControl(character) || character is '<' or '>' or ':' or '"' or '\\' or '|' or '?' or '*')))
            return null;
        return letter + @":\" + (relative == "." ? "" : relative.Replace('/', '\\'));
    }

    internal static string? ResolveTool(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return null;
        var path = Path.IsPathFullyQualified(command) ? command
            : command.Contains('/') ? LaunchExecutablePathHelper.ResolveConfiguredPath(command)
            : EnvironmentPathHelper.TryFindExecutableInCurrentPath(command);
        if (path == null || !File.Exists(path))
            return null;
        return (File.GetUnixFileMode(path) &
            (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0 ? path : null;
    }

    internal static bool CanRunArchiveEntry(LocalInstallerSource source) =>
        source.Platform == LocalInstallPlatform.Windows ||
        (source.Interpreter == null ? HasExecuteBit(source) : ResolveTool(source.Interpreter) != null);

    private static bool HasExecuteBit(LocalInstallerSource source) =>
        (source.Stamp.Mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;

    private static async Task<(string Executable, TemporaryInstaller? Temporary)> NativeExecutableAsync(LocalInstallerSource source,
        ProcessStartInfo startInfo, bool archived, CancellationToken ct)
    {
        if (!source.NeedsShell && (!archived || source.Interpreter == null) && HasExecuteBit(source))
            return (source.Path, null);
        if (source.Interpreter is { } interpreter && Path.IsPathFullyQualified(interpreter))
        {
            if (source.InterpreterOption is { } option)
                startInfo.ArgumentList.Add(option);
            startInfo.ArgumentList.Add(source.Path);
            return (interpreter, null);
        }
        if (archived)
            throw new IOException(Get("UnsupportedInstaller", "Select an executable installer for the chosen platform."));

        var temp = StoreDirectoryDeletionHelper.CaptureDirectory(Directory.CreateTempSubdirectory("retromind-local-installer-").FullName);
        using var target = new LinuxFileSystemHelper.DirectoryHandle(temp.Path, temp.Entry);
        LinuxFileSystemHelper.EntryIdentity? created = null;
        try
        {
            var path = Path.Combine(temp.Path, "installer");
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(source.Directory.Path, source.Directory.Entry);
            await using var input = directory.OpenRegularFile(Path.GetFileName(source.Path), FileMode.Open, FileAccess.Read,
                source.Stamp.Identity, out _);
            await using (var output = target.OpenRegularFile("installer", FileMode.CreateNew, FileAccess.Write, null, out var identity))
            {
                created = identity;
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                File.SetUnixFileMode(output.SafeFileHandle, GogInstallerExecutionService.PrivateExecutableMode);
            }
            source.Verify();
            return (path, new(temp, created));
        }
        catch
        {
            new TemporaryInstaller(temp, created).Dispose();
            throw;
        }
    }

    private sealed record TemporaryInstaller(StoreDirectoryDeletionHelper.DirectoryIdentity Directory,
        LinuxFileSystemHelper.EntryIdentity? FileIdentity) : IDisposable
    {
        public void Dispose()
        {
            try
            {
                Directory.Verify();
                using var handle = new LinuxFileSystemHelper.DirectoryHandle(Directory.Path, Directory.Entry);
                if (FileIdentity is { } file)
                    handle.RemoveTemporary("installer", file);
                var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(Directory.Path)!);
                using var parentHandle = new LinuxFileSystemHelper.DirectoryHandle(parent.Path, parent.Entry);
                parentHandle.RemoveEmptyChildDirectory(Path.GetFileName(Directory.Path), Directory.Entry);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
