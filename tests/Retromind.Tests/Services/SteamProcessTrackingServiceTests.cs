using System.Diagnostics;
using System.Text;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class SteamProcessTrackingServiceTests
{
    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("YES")]
    [InlineData("On")]
    public void IsEnabledValue_AcceptsExplicitTruthyValues(string value)
    {
        Assert.True(SteamProcessTrackingService.IsEnabledValue(value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("diagnostics")]
    public void IsEnabledValue_RejectsOtherValues(string? value)
    {
        Assert.False(SteamProcessTrackingService.IsEnabledValue(value));
    }

    [Fact]
    public void Prepare_RemainsAvailableWhenDiagnosticLoggingIsDisabled()
    {
        using var temp = new TemporaryDirectory();
        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: false,
            observationDuration: TimeSpan.FromSeconds(1),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(5));

        var session = service.Prepare(123, "Steam game");

        Assert.NotNull(session);
        Assert.Empty(messages);
    }

    [Fact]
    public void TryMatchSteamAppId_ReportsEveryMatchingSupportedVariable()
    {
        var environment = BuildEnvironment(
            "PATH=/usr/bin",
            "SteamAppId=457140",
            "SteamGameId=999",
            "STEAM_COMPAT_APP_ID=457140");

        var matched = SteamProcessTrackingService.TryMatchSteamAppId(
            environment,
            457140,
            out var matchedVariables);

        Assert.True(matched);
        Assert.Equal("SteamAppId,STEAM_COMPAT_APP_ID", matchedVariables);
    }

    [Fact]
    public void TryMatchSteamAppId_RequiresAnExactNumericValue()
    {
        var environment = BuildEnvironment(
            "SteamAppId=4571400",
            "MY_SteamGameId=457140",
            "STEAM_COMPAT_APP_ID=not-a-number");

        var matched = SteamProcessTrackingService.TryMatchSteamAppId(
            environment,
            457140,
            out var matchedVariables);

        Assert.False(matched);
        Assert.Empty(matchedVariables);
    }

    [Fact]
    public async Task ObserveAsync_LogsOnlyNewProcessesWithMatchingAppId()
    {
        using var temp = new TemporaryDirectory();
        CreateFakeProcess(temp, 111, 1, 457140, "already-running", "old-game");
        CreateFakeProcess(temp, 222, 42, 457140, "OxygenNotIncluded", "OxygenNotIncluded.exe");
        CreateFakeProcess(temp, 333, 42, 999, "different-game", "different-game");

        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: true,
            observationDuration: TimeSpan.FromMilliseconds(40),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(5));
        var session = new SteamProcessTrackingSession(
            1,
            457140,
            "Oxygen Not Included",
            new HashSet<SteamProcessIdentity> { new(111, 111000) });

        var observation = service.ObserveAsync(session, CancellationToken.None);
        await Task.Delay(15);
        Directory.Delete(temp.GetPath("222"), recursive: true);
        var result = await observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.WasTracked);
        Assert.True(result.Duration > TimeSpan.Zero);
        Assert.Contains(messages, message =>
            message.Contains("PID=222", StringComparison.Ordinal) &&
            message.Contains("PPID=42", StringComparison.Ordinal) &&
            message.Contains("Command=OxygenNotIncluded.exe", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message =>
            message.Contains("PID=111", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message =>
            message.Contains("PID=333", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.Contains("PID=222", StringComparison.Ordinal) &&
            message.Contains("exited", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.Contains("session boundary observed", StringComparison.Ordinal) &&
            message.Contains("1 matching process instance(s)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObserveAsync_DetectsNewProcessWhenPreLaunchPidIsReused()
    {
        using var temp = new TemporaryDirectory();
        CreateFakeProcess(temp, 111, 1, 457140, "old-process", "old-process");

        var messages = new List<string>();
        var confirmed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            message =>
            {
                messages.Add(message);
                if (message.Contains("likely game process group confirmed", StringComparison.Ordinal))
                    confirmed.TrySetResult();
            },
            enabled: true,
            observationDuration: TimeSpan.FromSeconds(10),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(10));
        var session = new SteamProcessTrackingSession(
            2,
            457140,
            "Reused PID game",
            new HashSet<SteamProcessIdentity> { new(111, 111000) });

        var observation = service.ObserveAsync(session, cancellation.Token);
        try
        {
            Directory.Delete(temp.GetPath("111"), recursive: true);
            CreateFakeProcess(
                temp,
                111,
                1,
                457140,
                "new-game",
                "new-game",
                startTime: 222000);
            // Keep the new PID instance alive until the real confirmation path has observed it.
            // A fixed 30 ms lifetime can disappear between polls on a busy CI runner.
            await confirmed.Task.WaitAsync(cancellation.Token);
            Directory.Delete(temp.GetPath("111"), recursive: true);
            var result = await observation.WaitAsync(cancellation.Token);

            Assert.True(result.WasTracked);
            Assert.Contains(messages, message =>
                message.Contains("PID=111", StringComparison.Ordinal) &&
                message.Contains("Name=new-game", StringComparison.Ordinal) &&
                message.Contains("appeared", StringComparison.Ordinal));
        }
        finally
        {
            cancellation.Cancel();
            try { await observation; }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Fact]
    public async Task ObserveAsync_StopsAfterDiscoveryTimeoutWhenNoProcessMatches()
    {
        using var temp = new TemporaryDirectory();
        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: true,
            observationDuration: TimeSpan.FromMilliseconds(20),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(5));
        var session = new SteamProcessTrackingSession(
            1,
            457140,
            "Missing game",
            new HashSet<SteamProcessIdentity>());

        var result = await service.ObserveAsync(session, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(result.WasTracked);
        Assert.Contains(messages, message =>
            message.Contains("no matching process", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message =>
            message.Contains("session boundary observed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("iscriptevaluator.exe", "iscriptevaluator.exe", "iscriptevaluator.exe", false)]
    [InlineData("VC_redist.x64.exe", "VC_redist.x64.exe", "VC_redist.x64.exe", false)]
    [InlineData("wineboot.exe", "wine64-preloader", "wineboot.exe", false)]
    [InlineData("crashpad_handler.exe", "wine64-preloader", "crashpad_handler.exe", false)]
    [InlineData("reaper", "reaper", "DRG Survivor.exe", false)]
    [InlineData("pressure-vessel", "pressure-vessel-wrap", "DRG Survivor.exe", false)]
    [InlineData("pv-adverb", "pv-adverb", "DRG Survivor.exe", false)]
    [InlineData("srt-bwrap", "srt-bwrap", "Achilles.exe", false)]
    [InlineData("bootstrapper-v2", "bootstrapper-v2", "bootstrapper-v2", false)]
    [InlineData("ClientLauncherG", "wine-preloader", "ClientLauncherG.exe", false)]
    [InlineData("Paradox Launche", "dash", "sh", false)]
    [InlineData("cpatch", "cpatch", "cpatch", false)]
    [InlineData("exe", "Launcher", "exe", false)]
    [InlineData("ldconfig", "ldconfig", "ldconfig", false)]
    [InlineData("python3", "python3.13", "DRG Survivor.exe", false)]
    [InlineData("rundll32.exe", "wine64-preloader", "rundll32.exe", false)]
    [InlineData("infinst.exe", "wine64-preloader", "infinst.exe", false)]
    [InlineData("msiexec", "wine-preloader", "msiexec", false)]
    [InlineData("UE4PrereqSetup_", "wine-preloader", "UE4PrereqSetup_x64.exe", false)]
    [InlineData("regsvr32.exe", "wine64-preloader", "regsvr32.exe", false)]
    [InlineData("UnityCrashHandl", "wine64-preloader", "UnityCrashHandler64.exe", false)]
    [InlineData("FactoryGame", "wine64-preloader", "FactoryGameSteam-Win64-Shipping.exe", true)]
    [InlineData("Unity Main Thre", "wine64-preloader", "DRG Survivor.exe", true)]
    [InlineData("sh", "dash", "sh", true)]
    [InlineData("Cities.x64", "Cities.x64", "Cities.x64", true)]
    [InlineData("OxygenNotInclud", "OxygenNotIncluded", "OxygenNotIncluded", true)]
    public void IsLikelyGameProcess_DistinguishesSetupHelpersFromGameCandidates(
        string processName,
        string executableName,
        string commandName,
        bool expected)
    {
        var match = new SteamProcessMatch(
            new SteamProcessIdentity(123, 456),
            123,
            1,
            processName,
            executableName,
            commandName,
            "SteamAppId");

        Assert.Equal(expected, SteamProcessTrackingService.IsLikelyGameProcess(match));
    }

    [Fact]
    public async Task ObserveAsync_ContinuesAfterShortSetupGroupUntilGameCandidateAppears()
    {
        using var temp = new TemporaryDirectory();
        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: true,
            observationDuration: TimeSpan.FromMilliseconds(200),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(10));
        var session = new SteamProcessTrackingSession(
            7,
            526870,
            "Satisfactory",
            new HashSet<SteamProcessIdentity>());

        CreateFakeProcess(temp, 111, 1, 526870, "VC_redist.x64.e", "VC_redist.x64.exe");
        var observation = service.ObserveAsync(session, CancellationToken.None);
        await Task.Delay(20);
        Directory.Delete(temp.GetPath("111"), recursive: true);
        await Task.Delay(20);
        CreateFakeProcess(
            temp,
            222,
            1,
            526870,
            "FactoryGame",
            "FactoryGameSteam-Win64-Shipping.exe");
        await Task.Delay(30);
        Directory.Delete(temp.GetPath("222"), recursive: true);
        var result = await observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.WasTracked);
        Assert.Contains(messages, message =>
            message.Contains("helper/setup process group ended", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.Contains("likely game process group confirmed", StringComparison.Ordinal));
        Assert.Contains(messages, message =>
            message.Contains("session boundary observed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ObserveAsync_ConfirmsContinuousCandidateGroupAcrossProcessHandoff()
    {
        using var temp = new TemporaryDirectory();
        CreateFakeProcess(temp, 111, 1, 457140, "game-bootstrap", "game-bootstrap");

        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: true,
            observationDuration: TimeSpan.FromMilliseconds(200),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(25));
        var session = new SteamProcessTrackingSession(
            8,
            457140,
            "Process handoff game",
            new HashSet<SteamProcessIdentity>());

        var observation = service.ObserveAsync(session, CancellationToken.None);
        await Task.Delay(15);
        CreateFakeProcess(temp, 222, 111, 457140, "actual-game", "actual-game");
        await Task.Delay(10);
        Directory.Delete(temp.GetPath("111"), recursive: true);
        await Task.Delay(25);
        Directory.Delete(temp.GetPath("222"), recursive: true);
        var result = await observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(result.WasTracked);
        Assert.Contains(messages, message =>
            message.Contains("likely game process group confirmed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Paradox Launche", "sh")]
    [InlineData("ClientLauncherG", "ClientLauncherG.exe")]
    public async Task ObserveAsync_StopsAfterRecognizedLauncherClosesWithoutStartingGame(
        string processName,
        string commandName)
    {
        using var temp = new TemporaryDirectory();
        var messages = new List<string>();
        var service = new SteamProcessTrackingService(
            temp.RootPath,
            messages.Add,
            enabled: true,
            observationDuration: TimeSpan.FromMilliseconds(200),
            initialPollInterval: TimeSpan.FromMilliseconds(5),
            steadyPollInterval: TimeSpan.FromMilliseconds(5),
            quietPeriod: TimeSpan.FromMilliseconds(10),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(5));
        var session = new SteamProcessTrackingSession(
            9,
            255710,
            "Cities: Skylines",
            new HashSet<SteamProcessIdentity>());

        CreateFakeProcess(temp, 111, 1, 255710, processName, commandName);
        var observation = service.ObserveAsync(session, CancellationToken.None);
        await Task.Delay(20);
        Directory.Delete(temp.GetPath("111"), recursive: true);
        var result = await observation.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.False(result.WasTracked);
        Assert.Contains(messages, message =>
            message.Contains("launcher closed", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, message =>
            message.Contains("startup observation finished", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LaunchAsync_SteamStopRegistrationUsesOnlyTheConfirmedProcessInstance(
        bool updateRegistration, bool sameProcessInstance)
    {
        if (!OperatingSystem.IsLinux())
            return;

        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var game = Process.Start("/bin/sleep", "30");
        Assert.NotNull(game);
        var actual = Assert.IsType<LaunchProcessOwnership.ProcessIdentity>(LaunchProcessOwnership.ReadIdentity(game.Id));
        var confirmedStartTime = sameProcessInstance ? actual.StartTime : actual.StartTime - 1;
        const uint appId = 457140;
        const int vanishedPid = int.MaxValue;
        var executable = temp.CreateFile("steam", "#!/bin/sh\nexit 0\n");
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var item = new MediaItem("Steam identity fixture")
        {
            MediaType = MediaType.Command,
            LauncherArgs = $"steam://rungameid/{appId}",
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = executable }]
        };
        var tracker = new RegistrationTrackingService(temp.RootPath, game.Id, vanishedPid);
        var processes = new LaunchProcessService();
        var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.GetPath("logs")),
            launchProcessService: processes, steamProcessTrackingService: tracker);
        var publications = 0;
        launcher.StatisticsUpdated += _ => publications++;
        var launch = launcher.LaunchAsync(item, cancellationToken: deadline.Token);
        try
        {
            // Prepare has already taken the pre-launch snapshot when TrackAsync is entered.
            await tracker.TrackingStarted.Task.WaitAsync(deadline.Token);
            if (updateRegistration)
            {
                CreateFakeProcess(temp, vanishedPid, 1, appId, "first-game", "first-game");
                await tracker.ExistingSessionRegistered.Task.WaitAsync(deadline.Token);
            }

            CreateFakeProcess(temp, game.Id, 1, appId, "fixture-game", "fixture-game", confirmedStartTime);
            await tracker.GameRegistered.Task.WaitAsync(deadline.Token);
            // The first request never exercises the force-stop path.
            var stop = await launcher.RequestActiveSessionStopAsync(deadline.Token);
            Assert.Equal(sameProcessInstance ? LaunchSessionStopRequestResult.ForceStopArmed
                : LaunchSessionStopRequestResult.AlreadyExited, stop);
            Assert.False(game.HasExited);
            Assert.False(launch.IsCompleted);

            Directory.Delete(temp.GetPath(game.Id.ToString()), recursive: true);
            if (updateRegistration)
                Directory.Delete(temp.GetPath(vanishedPid.ToString()), recursive: true);
            var result = await launch.WaitAsync(deadline.Token);
            Assert.Equal(LaunchOutcome.Started, result.Outcome);
            Assert.True(result.WasSessionTracked);
            Assert.False(result.WasStoppedByUser);
            Assert.Equal(1, item.PlayCount);
            Assert.NotNull(item.LastPlayed);
            Assert.Equal(1, publications);
            Assert.Equal(LaunchSessionStopRequestResult.NotAvailable, await launcher.RequestActiveSessionStopAsync());
            Assert.False(game.HasExited);
        }
        finally
        {
            await deadline.CancelAsync();
            if (!game.HasExited)
                game.Kill();
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class RegistrationTrackingService(string procRoot, int gamePid, int vanishedPid)
        : SteamProcessTrackingService(procRoot, _ => { }, enabled: false,
            observationDuration: TimeSpan.FromSeconds(8), initialPollInterval: TimeSpan.FromMilliseconds(10),
            steadyPollInterval: TimeSpan.FromMilliseconds(10), quietPeriod: TimeSpan.FromMilliseconds(30),
            candidateConfirmationDuration: TimeSpan.FromMilliseconds(20))
    {
        internal TaskCompletionSource TrackingStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ExistingSessionRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource GameRegistered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override Task<SteamProcessTrackingResult> TrackAsync(SteamProcessTrackingSession? session,
            Action<IReadOnlyCollection<SteamProcessIdentity>>? onGameProcessesDetected = null,
            CancellationToken cancellationToken = default)
        {
            TrackingStarted.TrySetResult();
            return base.TrackAsync(session, identities =>
            {
                onGameProcessesDetected?.Invoke(identities);
                if (identities.Any(identity => identity.ProcessId == vanishedPid))
                    ExistingSessionRegistered.TrySetResult();
                if (identities.Any(identity => identity.ProcessId == gamePid))
                    GameRegistered.TrySetResult();
            }, cancellationToken);
        }
    }

    private static byte[] BuildEnvironment(params string[] entries)
        => Encoding.ASCII.GetBytes(string.Join('\0', entries) + '\0');

    private static void CreateFakeProcess(
        TemporaryDirectory temp,
        int processId,
        int parentProcessId,
        uint appId,
        string processName,
        string commandName,
        ulong? startTime = null)
    {
        // Publish a complete /proc fixture atomically, so the observer cannot reject a process
        // while the test is still writing its stat/environment/command files.
        var processDirectory = temp.CreateDirectory($".process-{processId}-{Guid.NewGuid():N}");
        File.WriteAllBytes(
            Path.Combine(processDirectory, "environ"),
            BuildEnvironment($"SteamAppId={appId}"));
        File.WriteAllText(Path.Combine(processDirectory, "comm"), processName);
        File.WriteAllText(
            Path.Combine(processDirectory, "stat"),
            $"{processId} ({processName}) S {parentProcessId} " +
            string.Join(' ', Enumerable.Repeat("0", 17)) +
            $" {startTime ?? (ulong)processId * 1000UL}");
        File.WriteAllBytes(
            Path.Combine(processDirectory, "cmdline"),
            Encoding.UTF8.GetBytes($"/games/{commandName}\0"));
        Directory.Move(processDirectory, temp.GetPath(processId.ToString()));
    }
}
