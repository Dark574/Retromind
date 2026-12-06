using System.Diagnostics;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class LaunchStage3aTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UmuWrapperRejectsCustomOrBrokenAliasBeforeStarting(bool literalOverride, bool broken)
    {
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("external");
        var save = root.CreateFile("external/save", "unchanged");
        var compat = root.CreateDirectory("compat");
        var link = Path.Combine(compat, "pfx");
        var expectedLink = broken ? root.GetPath("missing") : target;
        Directory.CreateSymbolicLink(link, expectedLink);
        var launch = Executable(root, "umu-run", "#!/bin/sh\nprintf started > \"$1\"\n");
        var started = root.GetPath("started");
        var item = Item(launch);
        item.PrefixPath = literalOverride ? root.GetPath("unused default") : compat;
        var wrappers = literalOverride
            ? new LaunchWrapper[] { new() { Path = "/usr/bin/env" }, new() { Path = "/usr/bin/env",
                Args = $"--ignore-environment WINEPREFIX=\"{compat}\" STEAM_COMPAT_DATA_PATH=\"{compat}\" {{file}}" } }
            : [new() { Path = "/usr/bin/env" }];

        var result = await Launcher(root).LaunchAsync(item, nativeWrappers: wrappers,
            additionalLaunchArguments: [started], recordStatistics: false);

        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.False(File.Exists(started));
        Assert.Equal(expectedLink, new DirectoryInfo(link).LinkTarget);
        Assert.Equal("unchanged", File.ReadAllText(save));
        Assert.False(Directory.Exists(root.GetPath("unused default")));
    }

    [Theory]
    [InlineData("-C \"branch here\"")]
    [InlineData("\"-Cbranch here\"")]
    [InlineData("--chdir \"branch here\"")]
    [InlineData("\"--chdir=branch here\"")]
    [InlineData("-iuPROTONPATH -C missing -C \"branch here\" --")]
    public async Task UmuEnvWorkingDirectoryOptionsRejectEffectiveRelativeAlias(string options)
    {
        using var root = new TemporaryDirectory();
        var target = root.CreateDirectory("external");
        var marker = root.CreateFile("external/save", "unchanged");
        var prefix = root.CreateDirectory("work", "branch here", "compat");
        var link = Path.Combine(prefix, "pfx");
        Directory.CreateSymbolicLink(link, target);
        var executable = Executable(root, "umu-run", "#!/bin/sh\nprintf started > \"$1\"\n");
        var item = Item(executable);
        item.WorkingDirectory = root.GetPath("work");
        item.PrefixPath = root.GetPath("unused default");
        var started = root.GetPath("started");
        var result = await Launcher(root).LaunchAsync(item,
            nativeWrappers: [new() { Path = "/usr/bin/env", Args = $"{options} WINEPREFIX=compat STEAM_COMPAT_DATA_PATH=compat {{file}}" }],
            additionalLaunchArguments: [started], recordStatistics: false);

        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.False(File.Exists(started));
        Assert.Equal(target, new DirectoryInfo(link).LinkTarget);
        Assert.Equal("unchanged", File.ReadAllText(marker));
        Assert.False(Directory.Exists(item.PrefixPath));
    }

    [Fact]
    public async Task NestedEnvUsesPhysicalWorkingDirectoryAndAppliesEnvironmentInOrder()
    {
        using var root = new TemporaryDirectory();
        var work = root.CreateDirectory("work");
        var inner = root.CreateDirectory("work", "physical", "inner");
        Directory.CreateSymbolicLink(root.GetPath("work", "alias"), inner);
        root.CreateDirectory("work", "physical", "compat");
        var executable = Executable(root, "umu-run", """
            #!/bin/sh
            printf '%s\n' "$(pwd -P)" "$WINEPREFIX" "$STEAM_COMPAT_DATA_PATH" "$PROTONPATH" "$WINE" > "$1"
            """);
        var item = Item(executable);
        item.WorkingDirectory = work;
        item.PrefixPath = root.GetPath("unused default");
        var received = root.GetPath("received");

        var result = await Launcher(root).LaunchAsync(item,
            nativeWrappers:
            [
                new() { Path = "/usr/bin/env", Args = "-iC alias/.. -- PROTONPATH=discard WINE=discard {file}" },
                new() { Path = "/usr/bin/env", Args = "-uPROTONPATH --unset WINE -Cinner WINEPREFIX=../compat STEAM_COMPAT_DATA_PATH=../compat {file}" }
            ],
            additionalLaunchArguments: [received], recordStatistics: false);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal([inner, "../compat", "../compat", "", ""], File.ReadAllLines(received));
        Assert.False(Directory.Exists(item.PrefixPath));
        Assert.False(Directory.Exists(root.GetPath("work", "physical", "compat", "drive_c")));
    }

    [Theory]
    [InlineData("umu-run", "-S \"AUDIT_FIXTURE=1\"")]
    [InlineData("proton", "-S \"AUDIT_FIXTURE=1\"")]
    [InlineData("umu-run", "--unset WINEPREFIX")]
    [InlineData("proton", "--unset STEAM_COMPAT_DATA_PATH")]
    [InlineData("umu-run", "WINEPREFIX=relative STEAM_COMPAT_DATA_PATH=different")]
    public async Task KnownRuntimeRejectsIncompleteInspectionsAndUncertainWrapperPrefixes(string runner, string options)
    {
        using var root = new TemporaryDirectory();
        var marker = root.CreateFile("kept/save", "unchanged");
        var item = Item(Executable(root, runner, "#!/bin/sh\nprintf started > \"$1\"\n"));
        item.PrefixPath = root.GetPath("unused");
        var started = root.GetPath("started");

        var result = await Launcher(root).LaunchAsync(item,
            nativeWrappers: [new() { Path = "/usr/bin/env", Args = options + " {file}" }],
            additionalLaunchArguments: [started], recordStatistics: false);

        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.False(File.Exists(started));
        Assert.False(Directory.Exists(item.PrefixPath));
        Assert.Equal("unchanged", File.ReadAllText(marker));
    }

    [Fact]
    public async Task OpaqueWrapperDoesNotScaffoldOrBypassKnownProtonConflict()
    {
        using var root = new TemporaryDirectory();
        var compat = root.CreateDirectory("compat", "drive_c");
        var marker = root.CreateFile("compat/user.reg", "original");
        var target = Executable(root, "proton", "#!/bin/sh\nprintf started > \"$1\"\n");
        var wrapper = Executable(root, "wrapper", "#!/bin/sh\nexec \"$@\"\n");
        var item = Item(target);
        item.PrefixPath = Path.GetDirectoryName(compat);
        var started = root.GetPath("started");
        var result = await Launcher(root).LaunchAsync(item, nativeWrappers: [new() { Path = wrapper }],
            additionalLaunchArguments: [started], recordStatistics: false);

        Assert.Equal(LaunchOutcome.StartFailed, result.Outcome);
        Assert.False(File.Exists(started));
        Assert.False(Directory.Exists(root.GetPath("compat", "pfx")));
        Assert.Equal("original", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-c")]
    [InlineData("-ec")]
    [InlineData("-e -c")]
    [InlineData("-c -e --")]
    [InlineData("-elc")]
    [InlineData("-o errexit -c")]
    public async Task RealProcessPreservesTemplateAndEpicArgumentsThroughNestedWrappers(string? shellOptions)
    {
        using var root = new TemporaryDirectory();
        const string filename = "two  blanks\tquote\" and ' ; $ \\ {file}.iso";
        var game = root.CreateFile(filename);
        var capture = root.GetPath("args");
        var program = Executable(root, "record args", "#!/bin/sh\noutput=$1\nshift\nprintf '%s\\0' \"$@\" > \"$output\"\n");
        var inner = Executable(root, "inner wrapper", "#!/bin/sh\nexec \"$@\"\n");
        var item = Item(game);
        item.MediaType = MediaType.Emulator;
        item.LauncherPath = program;
        item.LauncherArgs = $"\"{capture}\" \"{{file}}\" --name={{fileName}} \"{{fileDir}}\" \"base:{{fileBase}}\" \"\"";
        string[] epic = ["value  with\ttabs", "\"", "literal \\", "$;{fileName}", ""];
        LaunchWrapper outer = shellOptions != null ? new() { Path = "/bin/sh", Args = $"{shellOptions} \"exec {{file}}\"" }
            : new() { Path = "/usr/bin/env" };
        var result = await Launcher(root).LaunchAsync(item, nativeWrappers: [outer, new() { Path = inner }],
            additionalLaunchArguments: epic, recordStatistics: false);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal([game, "--name=" + filename, root.RootPath, "base:" + Path.GetFileNameWithoutExtension(filename),
            "", .. epic], File.ReadAllText(capture).Split('\0').SkipLast(1));
    }

    [Fact]
    public async Task StopRejectsAnOwnedPidWithADifferentStartTime()
    {
        var processes = new LaunchProcessService();
        var ownership = new LaunchProcessOwnership();
        using var game = processes.Start(new ProcessStartInfo("/bin/sleep", "20") { UseShellExecute = false }, ownership)!;
        ownership.AttachRoot(game);
        try
        {
            var actual = Assert.IsType<LaunchProcessOwnership.ProcessIdentity>(LaunchProcessOwnership.ReadIdentity(game.Id));
            Assert.False(ownership.TryStop(actual with { StartTime = actual.StartTime + 1 }));
            Assert.False(game.HasExited);
        }
        finally
        {
            Stop(game);
            await game.WaitForExitAsync();
        }
    }

    [Fact]
    public async Task DirectLaunchWaitsForOwnedBootstrapSuccessor()
    {
        using var root = new TemporaryDirectory();
        var bootstrap = Executable(root, "bootstrap", """
            #!/bin/sh
            /bin/sh -c 'while [ ! -f "$1" ]; do sleep 0.02; done' child "$1" </dev/null >/dev/null 2>&1 &
            printf '%s' "$!" > "$2"
            """);
        var release = root.GetPath("release");
        var pid = root.GetPath("child");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var launch = Launcher(root).LaunchAsync(Item(bootstrap), additionalLaunchArguments: [release, pid],
            recordStatistics: false, cancellationToken: deadline.Token);
        try
        {
            await WaitForFile(pid, deadline.Token);
            await Task.Delay(TimeSpan.FromMilliseconds(450), deadline.Token);
            Assert.False(launch.IsCompleted);
        }
        finally { File.WriteAllText(release, "done"); }
        Assert.True((await launch).WasSessionTracked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WatchAndStopExcludeIndependentlyStartedProcessOfSameName(bool alreadyRunning)
    {
        using var root = new TemporaryDirectory();
        var executable = root.GetPath("rmw" + Guid.NewGuid().ToString("N")[..8]);
        File.Copy("/usr/bin/sleep", executable);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var preexisting = alreadyRunning ? Process.Start(executable, "20") : null;
        var processes = new LaunchProcessService();
        var ownership = new LaunchProcessOwnership();
        using var game = processes.Start(new ProcessStartInfo(executable, "20") { UseShellExecute = false }, ownership)!;
        ownership.AttachRoot(game);
        var active = new TaskCompletionSource<ActiveLaunchSessionRegistration>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = processes.WatchProcessByNameAsync(Path.GetFileName(executable), alreadyRunning,
            TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(20), deadline.Token,
            _ => active.TrySetResult(processes.BeginOwnedWatchedSession(Path.GetFileName(executable), ownership)), ownership);
        using var independent = Process.Start(executable, "20")!;
        try
        {
            var registration = await active.Task.WaitAsync(deadline.Token);
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopArmed,
                await processes.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(2), deadline.Token));
            Assert.Equal(LaunchSessionStopRequestResult.ForceStopRequested,
                await processes.RequestActiveSessionStopAsync(TimeSpan.Zero, TimeSpan.FromSeconds(2), deadline.Token));
            Assert.Equal(ProcessWatchOutcome.Tracked, await watch);
            Assert.False(independent.HasExited);
            Assert.False(preexisting?.HasExited == true);
            processes.EndActiveSession(registration);
        }
        finally
        {
            Stop(game);
            Stop(independent);
            Stop(preexisting);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BootstrapTrackingFollowsReplacementAndCanCancel(bool cancel)
    {
        using var root = new TemporaryDirectory();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var tracking = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        var executable = Executable(root, "phases.sh", """
            #!/bin/sh
            case "$1" in
                start)
                    /usr/bin/sleep 0.2 </dev/null >/dev/null 2>&1 &
                    "$0" first "$2" </dev/null >/dev/null 2>&1 &
                    ;;
                first)
                    /usr/bin/sleep 0.45
                    "$0" second "$2" </dev/null >/dev/null 2>&1 &
                    ;;
                second)
                    printf ready > "$2/second.ready"
                    while [ ! -f "$2/release" ]; do /usr/bin/sleep 0.05; done
                    printf done > "$2/second.done"
                    ;;
            esac
            """);
        var item = Item(executable);
        var launch = Launcher(root).LaunchAsync(item, additionalLaunchArguments: ["start", root.RootPath],
            cancellationToken: tracking.Token);
        try
        {
            await WaitForFile(root.GetPath("second.ready"), deadline.Token);
            Assert.False(launch.IsCompleted);
            if (cancel)
            {
                tracking.Cancel();
                Assert.False((await launch.WaitAsync(deadline.Token)).WasSessionTracked);
                Assert.False(File.Exists(root.GetPath("second.done")));
            }
        }
        finally
        {
            root.CreateFile("release");
            await WaitForFile(root.GetPath("second.done"), deadline.Token);
        }

        if (!cancel)
            Assert.True((await launch.WaitAsync(deadline.Token)).WasSessionTracked);
    }

    private static void Stop(Process? process)
    {
        if (process is { HasExited: false })
            process.Kill();
    }

    private static async Task WaitForFile(string file, CancellationToken ct)
    {
        while (!File.Exists(file) || new FileInfo(file).Length == 0)
            await Task.Delay(20, ct);
    }

    private static string Executable(TemporaryDirectory root, string name, string content)
    {
        var file = root.CreateFile(name, content);
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return file;
    }

    private static LauncherService Launcher(TemporaryDirectory root) =>
        new(root.RootPath, new AppSettings(), new LaunchLogService(root.GetPath("logs")));

    private static MediaItem Item(string path) => new(Path.GetFileName(path))
    {
        MediaType = MediaType.Native,
        Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = path, Index = 1 }]
    };
}
