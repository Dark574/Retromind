using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Retromind.Services;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.Stores.Gog;

namespace Retromind.Tests.TestInfrastructure;

internal static class CometProbeProgram
{
    private const string Supervisor = "--comet-probe-supervisor";
    private const string Host = "--comet-probe-host";
    private const string Child = "--comet-probe-child";

    public static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args.Length < 3)
            return 2;
        try
        {
            switch (args[0])
            {
                case "--folder-import-pipe":
                    return await Services.ImportServiceTests.RunPipeProbeAsync(args);
                case "--bigmode-session-probe":
                    return await ViewModels.BigModeSessionIntegrationTests.RunProbeAsync(args[1], args[2]);
                case Supervisor:
                    var run = await SuperviseAsync(args[1], args[2], int.Parse(args[3], CultureInfo.InvariantCulture));
                    Console.WriteLine(JsonSerializer.Serialize(run));
                    return 0;
                case Host:
                    await CometShutdownProbeHost.RunAsync(args[1], args[2]);
                    return 0;
                case Child:
                    return await RunChildAsync(args[1], args[2], int.Parse(args[3], CultureInfo.InvariantCulture), args[4]);
                case "--comet-stream-measure":
                    await CometStreamReleaseTests.MeasureAsync(args[1], int.Parse(args[2], CultureInfo.InvariantCulture));
                    return 0;
                case "--gog-archive-manifest-probe":
                case "--gog-archive-package-probe":
                    return await GogArchiveManifestProcessTests.RunProbeAsync(args);
                case "--gog-archive-confirm-probe":
                    if (Environment.GetEnvironmentVariable("RETROMIND_TEST_PRIVATE_ARCHIVE_MOUNTS") != "1" ||
                        args[2] != Path.Combine(args[1], "Archive"))
                        return 2;
                    using (new EnvironmentVariableScope(("APPIMAGE", Path.Combine(args[1], "Retromind.AppImage"))))
                        return GogArchiveVolume.Confirm(new Retromind.Models.DownloadSettings { GogArchiveDirectory = args[2] })
                            .GogArchiveIdentity != null ? 0 : 1;
                case "--metadata-pair-restore-probe":
                    return await Services.MetadataRestoreTransactionTests.RunPairRestoreProbeAsync(args[1], args[2]);
                case "--provider-metadata-restore-probe":
                    return await Services.MetadataProviderBackupTests.RunRestoreProbeAsync(args[1], args[2], args[3]);
                case "--gog-archive-metadata-backup-probe":
                case "--gog-archive-metadata-restore-probe":
                    return await GogArchiveBackupFailureTests.RunProbeAsync(args);
                case "--gog-flat-publication-probe":
                    return await GogArchiveFlatPublicationTests.RunProbeAsync(args);
                case "--gog-archive-cleanup-probe":
                    return await GogArchiveCleanupTests.RunCleanupProbeAsync(args);
                case "--gog-prepared-install-probe":
                    return await GogInstallServiceDownloadIntegrityTests.RunPreparedInstallProbeAsync(args[1], args[2]);
                case "--gog-prepared-family-probe":
                    return await ViewModels.DesktopGogQueuedInstallationTests.RunPreparedFamilyProbeAsync(args[1], args[2]);
                case "--local-archive-measure":
                    return await Services.LocalArchive.LocalArchiveStoreTests.MeasureAsync(args[1]);
                case "--local-archive-probe":
                    return await Services.LocalArchive.LocalArchiveStoreTests.RunProbeAsync(args[1], args[2], args[3]);
                case "--desktop-additional-probe":
                    return await ViewModels.DesktopGogQueuedInstallationTests.RunDesktopAdditionalProbeAsync(args[1], args[2]);
                case "--desktop-offline-archive-probe":
                    return await ViewModels.DesktopGogQueuedInstallationTests.RunDesktopOfflineArchiveProbeAsync(args[1], args[2]);
                case "--gog-local-archive-family-probe":
                    return await ViewModels.DesktopGogQueuedInstallationTests.RunLocalArchiveFamilyProbeAsync(args[1], args[2]);
                case "--gog-staging-release-probe":
                    return await GogInstallServiceDownloadIntegrityTests.RunStagingReleaseProbeAsync(args[1], args[2]);
                case "--gog-queued-staging-resume-probe":
                    return GogInstallServiceDownloadIntegrityTests.RunQueuedStagingResumeProbe(args[1], args[2]);
                case "--gog-direct-archive-retry-probe":
                    return await GogInstallerWorkflowServiceTests.RunDirectArchiveRetryProbe(args[1], args[2]);
                case "--gog-active-transfer-probe":
                    return await GogInstallServiceDownloadIntegrityTests.RunActiveTransferProbeAsync(args);
                case "--gog-retry-after-416":
                    return await GogInstallServiceDownloadIntegrityTests.RunRetryAfter416Async(args);
                case "--itch-unbound-install-probe":
                    return await ViewModels.DesktopItchWorkflowTests.RunUnboundInstallProbeAsync(args[1], args[2]);
                case "--itch-archive-probe":
                    return await Services.Stores.Itch.ItchArchiveStoreTests.RunArchiveProbeAsync(args[1], args[2]);
                case "--itch-archive-removal-probe":
                    return await Services.Stores.Itch.ItchArchiveStoreTests.RunArchiveRemovalProbeAsync(args[1], args[2]);
                case "--itch-removal-probe":
                    return Services.Stores.Itch.ItchUninstallTests.RunRemovalProbe(args[1], args[2]);
                case "--itch-replacement-probe":
                    return await Services.Stores.Itch.ItchReplacementTests.RunPublicationProbeAsync(args[1], args[2]);
                default:
                    return 2;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    internal static async Task<CometProbeRun> RunAsync(string profile, string scenario, int port = 0)
    {
        var startInfo = Dotnet(Supervisor, profile, scenario, port.ToString(CultureInfo.InvariantCulture));
        var (code, stdout, stderr) = await RunProcessAsync(startInfo, TimeSpan.FromSeconds(35));
        if (code != 0)
            throw new InvalidOperationException($"Comet probe supervisor exited {code}: {stderr}\n{stdout}");
        return JsonSerializer.Deserialize<CometProbeRun>(stdout)!;
    }

    private static async Task<CometProbeRun> SuperviseAsync(string profile, string scenario, int port)
    {
        // Adopt only this supervisor's descendants after the host exits so the test can reap them.
        if (SetChildSubreaper(36, 1, 0, 0, 0) != 0)
            throw new InvalidOperationException("The test process could not become a child subreaper.");
        if (port == 0)
            port = SelectPort();
        var bundleBin = Path.Combine(profile, "bundle", "usr", "bin");
        Directory.CreateDirectory(bundleBin);
        MakeExecutable(Path.Combine(bundleBin, "comet"), profile, "comet", port, scenario);
        MakeExecutable(Path.Combine(profile, "game"), profile, "game", port, scenario);
        File.WriteAllText(Path.Combine(profile, "probe-profile"), "");

        Process? binder = null;
        try
        {
            if (scenario == "foreign-port")
            {
                binder = Process.Start(Dotnet(Child, profile, "binder", port.ToString(CultureInfo.InvariantCulture), scenario));
                using var ready = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!File.Exists(Path.Combine(profile, "binder-listening")))
                    await Task.Delay(15, ready.Token);
            }

            var startInfo = Dotnet(Host, profile, scenario);
            ConfigureProfile(startInfo, profile);
            var clock = Stopwatch.StartNew();
            var (code, stdout, stderr) = await RunProcessAsync(startInfo, TimeSpan.FromSeconds(25));
            clock.Stop();
            if (code != 0)
                throw new InvalidOperationException($"Comet probe host exited {code}: {stderr}\n{stdout}");

            var observations = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(line => line.StartsWith('{'))
                .Select(line => JsonSerializer.Deserialize<CometProbeObservation>(line)!).ToArray();
            return new CometProbeRun(port, code, clock.Elapsed.TotalMilliseconds, observations,
                IsAlive(profile, "game"), IsAlive(profile, "comet"), IsAlive(profile, "binder"), CanBind(port));
        }
        finally
        {
            await ReleaseChildAsync(profile, "game");
            await ReleaseChildAsync(profile, "comet");
            await ReleaseChildAsync(profile, "binder", reapAdoptedChild: false);
            if (binder != null)
                await binder.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            binder?.Dispose();
        }
    }

    private static void ConfigureProfile(ProcessStartInfo startInfo, string profile)
    {
        startInfo.WorkingDirectory = profile;
        startInfo.Environment.Clear();
        startInfo.Environment["PATH"] = "/usr/bin:/bin";
        startInfo.Environment["APPIMAGE"] = Path.Combine(profile, "Probe.AppImage");
        startInfo.Environment["APPDIR"] = Path.Combine(profile, "bundle");
        startInfo.Environment["LANG"] = "C.UTF-8";
        startInfo.Environment["SDL_VIDEODRIVER"] = "dummy";
        startInfo.Environment["SDL_JOYSTICK_HIDAPI"] = "0";
        foreach (var category in new[] { "CONFIG", "DATA", "CACHE", "RUNTIME" })
        {
            var directory = Path.Combine(profile, category.ToLowerInvariant());
            Directory.CreateDirectory(directory);
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            startInfo.Environment[$"XDG_{category}_{(category == "RUNTIME" ? "DIR" : "HOME")}"] = directory;
        }
    }

    private static string HostPath => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
    private static string AssemblyPath => typeof(CometProbeProgram).Assembly.Location;

    private static ProcessStartInfo Dotnet(params string[] args)
    {
        var start = new ProcessStartInfo(HostPath) { UseShellExecute = false };
        start.ArgumentList.Add(AssemblyPath);
        foreach (var argument in args)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static void MakeExecutable(string path, string profile, string role, int port, string scenario)
    {
        var arguments = new[] { HostPath, AssemblyPath, Child, profile, role, port.ToString(CultureInfo.InvariantCulture), scenario };
        File.WriteAllText(path, "#!/bin/sh\nexec " + string.Join(' ', arguments.Select(ShellQuote)) + "\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
    }

    internal static void MakeStreamFixture(string path, string profile, string scenario) =>
        MakeExecutable(path, profile, "streams", 0, scenario);

    private static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static async Task<(int ExitCode, string Stdout, string Stderr)> RunProcessAsync(
        ProcessStartInfo startInfo, TimeSpan timeout)
    {
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(timeout);
            return (process.ExitCode, await stdout, await stderr);
        }
        catch (TimeoutException)
        {
            // Stop only this known test host. The supervisor retains the game and Sidecar identities.
            if (!process.HasExited)
            {
                using var descriptor = LinuxProcessSignal.Open(process.Id);
                if (!descriptor.IsInvalid && !process.HasExited)
                    LinuxProcessSignal.Kill(descriptor);
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3));
            throw;
        }
    }

    private static async Task<int> RunChildAsync(string profile, string role, int port, string scenario)
    {
        if (!File.Exists(Path.Combine(profile, "probe-profile")))
            return 3;
        var pid = Environment.ProcessId;
        var identity = LaunchProcessOwnership.ReadIdentity(pid)!.Value;
        var temporary = Path.Combine(profile, $"{role}.tmp");
        File.WriteAllText(temporary, JsonSerializer.Serialize(new FixtureIdentity(pid, identity.StartTime)));
        File.Move(temporary, Path.Combine(profile, $"{role}.json"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        if (role == "game")
        {
            await WaitForFileAsync(profile, "release-game", deadline.Token);
            return 0;
        }

        if (role == "streams")
        {
            await Console.In.ReadToEndAsync(deadline.Token);
            Console.Error.WriteLine("ERROR synthetic stream fixture");
            File.WriteAllText(Path.Combine(profile, "streams-input-read"), "");
            if (scenario == "ready")
                Console.WriteLine("Listening on port 9977");
            await WaitForFileAsync(profile, "release-streams", deadline.Token);
            return scenario == "ready" ? 0 : 74;
        }

        if (role == "comet" && string.IsNullOrWhiteSpace(await Console.In.ReadToEndAsync(deadline.Token)))
            return 74;
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { return 73; }
        socket.Listen(2);
        File.WriteAllText(Path.Combine(profile, $"{role}-listening"), "");
        if (role == "binder")
        {
            await WaitForFileAsync(profile, "release-binder", deadline.Token);
            return 0;
        }
        if (scenario == "startup-fail")
        {
            await WaitForFileAsync(profile, "reject-comet", deadline.Token);
            return 74;
        }
        if (scenario is "startup-close" or "startup-cancel" or "resume-starting" or "ready-then-close")
            await WaitForFileAsync(profile, "ready-comet", deadline.Token);
        Console.WriteLine("Listening on port 9977");
        await WaitForFileAsync(profile, "release-comet", deadline.Token);
        return 0;
    }

    private static async Task WaitForFileAsync(string profile, string name, CancellationToken token)
    {
        while (!File.Exists(Path.Combine(profile, name)))
            await Task.Delay(15, token);
    }

    internal static bool IsAlive(string profile, string role) => FindLiveChild(profile, role) != null;

    private static FixtureIdentity? ReadIdentity(string profile, string role)
    {
        var path = Path.Combine(profile, $"{role}.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<FixtureIdentity>(File.ReadAllText(path)) : null;
    }

    private static FixtureIdentity? FindLiveChild(string profile, string role)
    {
        var identity = ReadIdentity(profile, role);
        if (identity == null || LaunchProcessOwnership.ReadIdentity(identity.Pid)?.StartTime != identity.Start)
            return null;
        try
        {
            var arguments = File.ReadAllText($"/proc/{identity.Pid}/cmdline").Split('\0');
            return arguments.Contains(Child) && arguments.Contains(profile) && arguments.Contains(role) ? identity : null;
        }
        catch (IOException) { return null; }
    }

    private static async Task ReleaseChildAsync(string profile, string role, bool reapAdoptedChild = true)
    {
        if (ReadIdentity(profile, role) is not { } identity)
            return;
        File.WriteAllText(Path.Combine(profile, $"release-{role}"), "");
        for (var attempt = 0; attempt < 50 && IsAlive(profile, role); attempt++)
            await Task.Delay(10);
        if (FindLiveChild(profile, role) is { } live)
        {
            using var descriptor = LinuxProcessSignal.Open(live.Pid);
            if (!descriptor.IsInvalid && FindLiveChild(profile, role) == live)
                LinuxProcessSignal.Kill(descriptor);
        }
        for (var attempt = 0; attempt < 50 && IsAlive(profile, role); attempt++)
            await Task.Delay(10);
        if (IsAlive(profile, role))
            throw new InvalidOperationException($"The owned {role} fixture is still running.");
        if (reapAdoptedChild)
            WaitPid(identity.Pid, out _, 1);
    }

    private static int SelectPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    private static bool CanBind(int port)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { socket.Bind(new IPEndPoint(IPAddress.Loopback, port)); return true; }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse) { return false; }
    }

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int SetChildSubreaper(int option, nuint value, nuint unused1, nuint unused2, nuint unused3);

    [DllImport("libc", EntryPoint = "waitpid")]
    private static extern int WaitPid(int pid, out int status, int flags);

    private sealed record FixtureIdentity(int Pid, ulong Start);
}

internal sealed record CometProbeRun(int Port, int HostExitCode, double Milliseconds, CometProbeObservation[] Observations,
    bool GameSurvived, bool CometSurvived, bool ForeignSurvived, bool PortFree)
{
    internal CometProbeObservation Step(string name) => Observations.Single(observation => observation.Name == name);
}
