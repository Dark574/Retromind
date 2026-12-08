using System.Diagnostics;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class LaunchProcessServiceTests
{
    [Fact]
    public async Task WatchProcessByNameAsync_ReturnsNotFoundAfterConfiguredTimeout()
    {
        var missingProcessName = "retromind-missing-" + Guid.NewGuid().ToString("N");
        var stopwatch = Stopwatch.StartNew();

        var outcome = await new LaunchProcessService().WatchProcessByNameAsync(
            missingProcessName,
            wasRunningBeforeLaunch: false,
            startupTimeout: TimeSpan.FromMilliseconds(50),
            startupPollInterval: TimeSpan.FromMilliseconds(10),
            CancellationToken.None);

        stopwatch.Stop();
        Assert.Equal(ProcessWatchOutcome.NotFound, outcome);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task WatchProcessByNameAsync_DoesNotWaitForProcessThatWasAlreadyRunning()
    {
        var outcome = await new LaunchProcessService().WatchProcessByNameAsync(
            "already-running",
            wasRunningBeforeLaunch: true,
            startupTimeout: TimeSpan.FromSeconds(30),
            startupPollInterval: TimeSpan.FromSeconds(1),
            CancellationToken.None);

        Assert.Equal(ProcessWatchOutcome.AlreadyRunning, outcome);
    }

    [Fact]
    public async Task StartAndOutputCapture_PreserveStandardOutputAndError()
    {
        var service = new LaunchProcessService();
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("printf 'process-output\\n'; printf 'process-error\\n' >&2");

        using var process = service.Start(startInfo);
        Assert.NotNull(process);
        using var capture = service.StartOutputCapture(process);
        Assert.NotNull(capture);

        await process.WaitForExitAsync();
        await capture.WaitForCompletionAsync(TimeSpan.FromSeconds(1));

        var output = capture.GetOutput();
        Assert.Contains("stderr:\nprocess-error", output);
        Assert.Contains("stdout:\nprocess-output", output);
    }

    [Fact]
    public void StartFailure_IncludesCommandAndWorkingDirectory()
    {
        var service = new LaunchProcessService();
        var startInfo = new ProcessStartInfo
        {
            FileName = "/retromind/missing executable",
            WorkingDirectory = "/retromind/missing working directory",
            UseShellExecute = false
        };

        var exception = Assert.Throws<InvalidOperationException>(() => service.Start(startInfo));

        Assert.Contains("Command: \"/retromind/missing executable\"", exception.Message);
        Assert.Contains("Working directory: /retromind/missing working directory", exception.Message);
    }

    [Fact]
    public void StartFailure_RedactsSensitiveArguments()
    {
        const string exchangeCode = "secret-exchange-code";
        var service = new LaunchProcessService();
        var startInfo = new ProcessStartInfo
        {
            FileName = "/retromind/missing-executable",
            Arguments = $"game.exe -AUTH_PASSWORD={exchangeCode} -AUTH_TYPE=exchangecode",
            UseShellExecute = false
        };

        var exception = Assert.Throws<InvalidOperationException>(() => service.Start(startInfo));

        Assert.Contains("-AUTH_PASSWORD=<redacted>", exception.Message);
        Assert.DoesNotContain(exchangeCode, exception.Message);
    }

    [Fact]
    public async Task SessionStop_RequiresASecondRequestBeforeForceKillingDirectProcess()
    {
        var service = new LaunchProcessService();
        using var process = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        var registration = service.BeginDirectSession(process);

        try
        {
            var first = await service.RequestActiveSessionStopAsync(
                TimeSpan.Zero,
                TimeSpan.FromSeconds(30));

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed, first);
            Assert.False(process.HasExited);
            Assert.False(service.WasStopRequested(registration));

            var second = await service.RequestActiveSessionStopAsync(
                TimeSpan.Zero,
                TimeSpan.FromSeconds(30));

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested, second);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(service.WasStopRequested(registration));
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task SessionStop_OnlyForceKillsRegisteredWatchedProcessIds()
    {
        using var temp = new TemporaryDirectory();
        var processName = "rtm" + Guid.NewGuid().ToString("N")[..8];
        var executablePath = temp.GetPath(processName);
        File.Copy("/bin/sleep", executablePath);
        File.SetUnixFileMode(
            executablePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var service = new LaunchProcessService();
        var ownership = new LaunchProcessOwnership();
        using var process = service.Start(new ProcessStartInfo(executablePath, "30") { UseShellExecute = false }, ownership);
        using var unrelatedProcess = Process.Start(executablePath, "30");
        Assert.NotNull(process);
        Assert.NotNull(unrelatedProcess);
        ownership.AttachRoot(process);

        var registration = service.BeginOwnedWatchedSession(processName, ownership);
        try
        {
            Assert.Equal(
                LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(30)));
            Assert.False(process.HasExited);

            Assert.Equal(
                LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(30)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(service.WasStopRequested(registration));
            Assert.False(unrelatedProcess.HasExited);
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            if (!unrelatedProcess.HasExited)
                unrelatedProcess.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task SessionStop_ForceKillsOnlyRegisteredObservedProcessIdentities()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var process = Process.Start("/bin/sleep", "30");
        using var unrelatedProcess = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        Assert.NotNull(unrelatedProcess);

        var service = new LaunchProcessService();
        var stale = SteamIdentity(unrelatedProcess);
        var registration = service.BeginObservedSession([
            SteamIdentity(process),
            stale with { StartTime = stale.StartTime - 1 },
            new SteamProcessIdentity(int.MaxValue, 1),
            stale with { StartTime = 0 }
        ]);
        try
        {
            Assert.Equal(
                LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(30)));
            Assert.False(process.HasExited);

            Assert.Equal(
                LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(30)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(service.WasStopRequested(registration));
            Assert.False(unrelatedProcess.HasExited);
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            if (!unrelatedProcess.HasExited)
                unrelatedProcess.Kill(entireProcessTree: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservedSessionStopRequiresTwoGesturesAfterARejectedFirstRequest(bool includeInvalidIdentities)
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var process = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        var identity = SteamIdentity(process);
        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession(includeInvalidIdentities
            ? [identity with { StartTime = identity.StartTime - 1 }, identity with { StartTime = 0 }]
            : []);
        var window = TimeSpan.FromSeconds(30);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.False(service.WasStopRequested(registration));
            Assert.False(process.HasExited);

            service.UpdateObservedSession(registration, [identity]);
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.False(service.WasStopRequested(registration));
            Assert.False(process.HasExited);

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(service.WasStopRequested(registration));
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task ObservedSessionStopKeepsIntentClearWhenNoTargetIsAvailable()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession([]);
        var window = TimeSpan.FromSeconds(30);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.False(service.WasStopRequested(registration));

            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.False(service.WasStopRequested(registration));
        }
        finally
        {
            service.EndActiveSession(registration);
        }
    }

    [Fact]
    public async Task ObservedSessionStopRequiresAnotherFirstGestureAfterTheConfirmationWindowExpires()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var process = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession([SteamIdentity(process)]);
        var shortWindow = TimeSpan.FromMilliseconds(50);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, shortWindow));
            await Task.Delay(TimeSpan.FromMilliseconds(200));

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, shortWindow));
            Assert.False(service.WasStopRequested(registration));
            Assert.False(process.HasExited);

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(30)));
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(service.WasStopRequested(registration));
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task ObservedSessionStopDoesNotTargetAReplacementRegistrationDuringTheGracePeriod()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var first = Process.Start("/bin/sleep", "30");
        using var replacement = Process.Start("/bin/sleep", "30");
        Assert.NotNull(first);
        Assert.NotNull(replacement);
        var service = new LaunchProcessService();
        var grace = TimeSpan.FromSeconds(2);
        var window = TimeSpan.FromSeconds(30);
        var registration = service.BeginObservedSession([SteamIdentity(first)]);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(grace, window));
            var pending = service.RequestActiveSessionStopAsync(grace, window);
            Assert.False(pending.IsCompleted);
            var oldRegistration = registration;
            registration = service.BeginObservedSession([SteamIdentity(replacement)]);
            service.UpdateObservedSession(oldRegistration, [SteamIdentity(first)]);

            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited,
                await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(first.HasExited);
            Assert.False(replacement.HasExited);
            Assert.False(service.WasStopRequested(registration));
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            await replacement.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(first.HasExited);
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!first.HasExited)
                first.Kill();
            if (!replacement.HasExited)
                replacement.Kill();
        }
    }

    [Fact]
    public async Task ObservedSessionUpdateKeepsValidTargetsAlongsideAnInvalidCandidate()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var first = Process.Start("/bin/sleep", "30");
        using var later = Process.Start("/bin/sleep", "30");
        using var unrelated = Process.Start("/bin/sleep", "30");
        Assert.NotNull(first);
        Assert.NotNull(later);
        Assert.NotNull(unrelated);
        var firstIdentity = SteamIdentity(first);
        var unrelatedIdentity = SteamIdentity(unrelated);
        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession([firstIdentity]);
        try
        {
            service.UpdateObservedSession(registration, [
                firstIdentity with { StartTime = firstIdentity.StartTime - 1 },
                unrelatedIdentity with { StartTime = unrelatedIdentity.StartTime - 1 },
                SteamIdentity(later)
            ]);
            var window = TimeSpan.FromSeconds(30);
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            Assert.False(first.HasExited);
            Assert.False(later.HasExited);
            Assert.False(unrelated.HasExited);

            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            await Task.WhenAll(first.WaitForExitAsync(), later.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.False(unrelated.HasExited);
        }
        finally
        {
            service.EndActiveSession(registration);
            foreach (var process in new[] { first, later, unrelated })
                if (!process.HasExited)
                    process.Kill();
        }
    }

    [Fact]
    public void SteamStopSignalRejectsAnExpiredIdentityForAPidThatIsStillLive()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var process = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        try
        {
            var live = SteamIdentity(process);
            Assert.False(LaunchProcessService.TryStopObservedSteamProcess(live with { StartTime = live.StartTime - 1 }));
            Assert.False(LaunchProcessService.TryStopObservedSteamProcess(live with { StartTime = 0 }));
            Assert.False(LaunchProcessService.TryStopObservedSteamProcess(new(int.MaxValue, live.StartTime)));
            Assert.False(process.HasExited);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task ObservedSessionStopSkipsAProcessThatExitsBeforeConfirmation()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var process = Process.Start("/bin/sleep", "30");
        Assert.NotNull(process);
        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession([SteamIdentity(process)]);
        var window = TimeSpan.FromSeconds(30);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited,
                await service.RequestActiveSessionStopAsync(TimeSpan.Zero, window));
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill();
        }
    }

    [Fact]
    public async Task ObservedSessionStopRetainsConfirmedIntentWhenTheProcessExitsDuringGrace()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        var exitPath = temp.GetPath("exit");
        var startInfo = new ProcessStartInfo("/bin/sh");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("while [ ! -e \"$1\" ]; do /bin/sleep 0.02; done; exit 0");
        startInfo.ArgumentList.Add("sh");
        startInfo.ArgumentList.Add(exitPath);
        using var process = Process.Start(startInfo);
        Assert.NotNull(process);

        var service = new LaunchProcessService();
        var registration = service.BeginObservedSession([SteamIdentity(process)]);
        var grace = TimeSpan.FromSeconds(2);
        var window = TimeSpan.FromSeconds(30);
        try
        {
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await service.RequestActiveSessionStopAsync(grace, window));
            var pending = service.RequestActiveSessionStopAsync(grace, window);
            Assert.False(pending.IsCompleted);
            Assert.True(service.WasStopRequested(registration));

            File.WriteAllText(exitPath, "");
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(LaunchSessionStopRequestResult.AlreadyExited, await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(service.WasStopRequested(registration));
        }
        finally
        {
            service.EndActiveSession(registration);
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
    }

    private static SteamProcessIdentity SteamIdentity(Process process)
    {
        var identity = Assert.IsType<LaunchProcessOwnership.ProcessIdentity>(LaunchProcessOwnership.ReadIdentity(process.Id));
        return new(identity.Pid, identity.StartTime);
    }
}
