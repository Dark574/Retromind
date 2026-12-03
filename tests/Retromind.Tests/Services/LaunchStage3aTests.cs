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
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealProcessPreservesTemplateAndEpicArgumentsThroughNestedWrappers(bool shellWrapper)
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
        LaunchWrapper outer = shellWrapper ? new() { Path = "/bin/sh", Args = "-c \"exec {file}\"" }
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
