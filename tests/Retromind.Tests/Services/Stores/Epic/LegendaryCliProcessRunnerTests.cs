using Retromind.Services.Stores.Epic.Legendary;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Epic;

public sealed class LegendaryCliProcessRunnerTests
{
    [Fact]
    public async Task ExactAppCommandDisablesAliasesWithoutEditingUserConfiguration()
    {
        using var root = new TemporaryDirectory();
        var executable = LegendaryExecutableResolver.GetManagedExecutablePath(root.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        await File.WriteAllTextAsync(executable, """
            #!/bin/sh
            [ "$1" = --config-file ] || exit 3
            /usr/bin/cat "$2"
            printf '\napp=%s\n' "$5"
            printf 'config=%s\n' "$2"
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        const string original = "[Legendary.aliases]\nExactApp = OtherApp\n";
        var userConfig = root.CreateFile("config/config.ini", original);
        var runner = new LegendaryCliProcessRunner(new LegendaryExecutableResolver(root.RootPath, root.RootPath, null, null),
            Path.GetDirectoryName(userConfig)!);

        var result = await runner.RunAsync(new LegendaryCliCommand("managed install", ["--yes", "install", "ExactApp"],
            TimeSpan.FromSeconds(5), UseExactAppConfiguration: true));

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("disable_auto_aliasing = true", result.StandardOutput);
        Assert.DoesNotContain("OtherApp", result.StandardOutput);
        Assert.Contains("app=ExactApp", result.StandardOutput);
        Assert.Equal(original, File.ReadAllText(userConfig));
        var suppliedConfig = result.StandardOutput.Split('\n').Single(line => line.StartsWith("config=", StringComparison.Ordinal));
        Assert.False(File.Exists(suppliedConfig["config=".Length..]));
    }

    [Fact]
    public void ExactLaunchConfigurationRetainsOfflineArgumentsAndEnvironment()
    {
        string[] original =
        [
            "[Legendary]", "disable_auto_aliasing = false", "egl_sync = true",
            "[Legendary.aliases]", "ExampleGame = OtherApp",
            "[ExampleGame]", "offline = true", "start_params = --fixture \"two words\"",
            "[ExampleGame.env]", "FIXTURE = yes"
        ];
        var config = LegendaryCliProcessRunner.BuildExactLaunchConfiguration(original);
        Assert.Contains("disable_auto_aliasing = true", config);
        Assert.Contains("egl_sync = false", config);
        Assert.DoesNotContain("OtherApp", config);
        Assert.DoesNotContain("disable_auto_aliasing = false", config);
        Assert.Contains("offline = true", config);
        Assert.Contains("start_params = --fixture \"two words\"", config);
        Assert.Contains("FIXTURE = yes", config);
    }

    [Fact]
    public void Command_ToString_DoesNotExposeStandardInput()
    {
        var command = new LegendaryCliCommand(
            "Epic sign-in",
            ["auth", "--disable-webview"],
            TimeSpan.FromMinutes(2),
            StandardInput: "secret-input");

        var description = command.ToString();

        Assert.DoesNotContain("secret-input", description, StringComparison.Ordinal);
        Assert.Contains("<redacted>", description, StringComparison.Ordinal);
    }

    [Fact]
    public void GetDefaultConfigDirectory_KeepsDataBesideManagedTool()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), "retromind-root");

        var result = LegendaryCliProcessRunner.GetDefaultConfigDirectory(dataRoot);

        Assert.Equal(
            Path.Combine(Path.GetFullPath(dataRoot), "Tools", "Legendary", "Data"),
            result);
    }

    [Fact]
    public async Task RunAsync_UsesIsolatedConfigAndPreservesArgumentBoundaries()
    {
        using var temp = new TempDirectory();
        var executablePath = LegendaryExecutableResolver.GetManagedExecutablePath(temp.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        await File.WriteAllTextAsync(
            executablePath,
            "#!/bin/sh\nprintf '%s\\n' \"$LEGENDARY_CONFIG_PATH\"\nprintf '%s\\n' \"$@\"\n");
        File.SetUnixFileMode(
            executablePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var configDirectory = Path.Combine(temp.RootPath, "config with spaces");
        var resolver = new LegendaryExecutableResolver(
            temp.RootPath,
            Path.Combine(temp.RootPath, "app"),
            appDir: null,
            pathEnvironment: null);
        var runner = new LegendaryCliProcessRunner(resolver, configDirectory);

        var result = await runner.RunAsync(
            new LegendaryCliCommand(
                "test",
                ["argument with spaces", "; touch should-not-exist"],
                TimeSpan.FromSeconds(5)));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            [
                Path.GetFullPath(configDirectory),
                "argument with spaces",
                "; touch should-not-exist"
            ],
            result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.True(Directory.Exists(configDirectory));
        Assert.False(File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "should-not-exist")));
    }

    [Fact]
    public async Task RunAsync_StreamsCarriageReturnAndNewlineSeparatedProgress()
    {
        using var temp = new TempDirectory();
        var executablePath = LegendaryExecutableResolver.GetManagedExecutablePath(temp.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        await File.WriteAllTextAsync(
            executablePath,
            "#!/bin/sh\nprintf 'Downloading 10%%\\rDownloading 20%%\\nFinished\\n' >&2\n");
        File.SetUnixFileMode(
            executablePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var resolver = new LegendaryExecutableResolver(
            temp.RootPath,
            Path.Combine(temp.RootPath, "app"),
            appDir: null,
            pathEnvironment: null);
        var runner = new LegendaryCliProcessRunner(
            resolver,
            Path.Combine(temp.RootPath, "config"));
        var progress = new List<string>();

        var result = await runner.RunAsync(
            new LegendaryCliCommand(
                "test",
                [],
                Timeout.InfiniteTimeSpan,
                progress.Add));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["Downloading 10%", "Downloading 20%", "Finished"],
            progress);
    }

    [Fact]
    public async Task RunAsync_WritesSensitiveInputThroughStandardInput()
    {
        using var temp = new TempDirectory();
        var executablePath = LegendaryExecutableResolver.GetManagedExecutablePath(temp.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(executablePath)!);
        await File.WriteAllTextAsync(
            executablePath,
            "#!/bin/sh\nIFS= read -r value\nprintf 'input=%s\\nbrowser=%s\\n' \"$value\" \"$BROWSER\"\n");
        File.SetUnixFileMode(
            executablePath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var resolver = new LegendaryExecutableResolver(
            temp.RootPath,
            Path.Combine(temp.RootPath, "app"),
            appDir: null,
            pathEnvironment: null);
        var runner = new LegendaryCliProcessRunner(
            resolver,
            Path.Combine(temp.RootPath, "config"));

        var result = await runner.RunAsync(
            new LegendaryCliCommand(
                "test",
                ["visible-argument"],
                TimeSpan.FromSeconds(5),
                StandardInput: "secret-input",
                SuppressBrowserLaunch: true));

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            ["input=secret-input", "browser=true"],
            result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingCaptureBoundsBothPipesAndKeepsEarlyOrLateErrorAndProgress(bool lateError)
    {
        using var root = new TemporaryDirectory();
        var runner = CreateRunner(root, """
            #!/bin/sh
            if [ "$1" = early ]; then printf '[Core] ERROR early fixture\n' >&2; fi
            printf 'Downloading 10%%\r' >&2
            head -c 10000000 /dev/zero | tr '\000' x
            printf '\nstdout-end\n'
            head -c 10000000 /dev/zero | tr '\000' y >&2
            printf '\nstderr-end\nDownloading 90%%\r' >&2
            if [ "$1" = late ]; then printf '[Core] ERROR late fixture\n' >&2; fi
            exit 7
            """);
        var progress = new List<string>();
        var result = await runner.RunAsync(new LegendaryCliCommand("fixture", [lateError ? "late" : "early"],
            TimeSpan.FromSeconds(15), progress.Add, LimitStreamingOutput: true));

        Assert.Equal(7, result.ExitCode);
        Assert.True(result.OutputTruncated);
        Assert.Contains(lateError ? "ERROR late fixture" : "ERROR early fixture", result.DiagnosticOutput);
        Assert.True(result.StandardOutput.Length < LegendaryCliProcessRunner.StreamingHistoryCharacters + 256);
        Assert.True(result.StandardError.Length < LegendaryCliProcessRunner.StreamingHistoryCharacters + 256);
        Assert.Contains("stdout-end", result.StandardOutput);
        Assert.Contains("stderr-end", result.StandardError);
        Assert.Contains("Downloading 10%", progress);
        Assert.Contains("Downloading 90%", progress);
        Assert.All(progress, line => Assert.True(line.Length <= LegendaryCliProcessRunner.StreamingLineCharacters + 4));
    }

    [Fact]
    public async Task StructuredJsonAndRemovalDiagnosticsUseTheFullCapture()
    {
        using var root = new TemporaryDirectory();
        var runner = CreateRunner(root, """
            #!/bin/sh
            printf '{"padding":"'
            head -c 200000 /dev/zero | tr '\000' z
            printf '","status":"complete"}'
            printf 'first diagnostic\n' >&2
            head -c 200000 /dev/zero | tr '\000' x >&2
            printf '\nlast diagnostic\n' >&2
            """);
        var result = await runner.RunAsync(new LegendaryCliCommand("fixture", [], TimeSpan.FromSeconds(10)));
        using var json = System.Text.Json.JsonDocument.Parse(result.StandardOutput);
        Assert.Equal("complete", json.RootElement.GetProperty("status").GetString());
        Assert.Equal(200000, json.RootElement.GetProperty("padding").GetString()!.Length);
        Assert.StartsWith("first diagnostic", result.StandardError);
        Assert.EndsWith("last diagnostic\n", result.StandardError);
        Assert.False(result.OutputTruncated);
    }

    [Fact]
    public async Task CancellingAStreamingCommandReleasesProcessAndRunner()
    {
        using var root = new TemporaryDirectory();
        var runner = CreateRunner(root, """
            #!/bin/sh
            [ "$1" = finished ] && exit 0
            printf 'running %s\n' "$$"
            while :; do sleep 1; done
            """);
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = runner.RunAsync(new LegendaryCliCommand("fixture", [], TimeSpan.FromSeconds(10),
            line => started.TrySetResult(int.Parse(line.Split(' ')[1])), LimitStreamingOutput: true), cancellation.Token);
        var pid = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(Directory.Exists($"/proc/{pid}"));
        Assert.Equal(0, (await runner.RunAsync(new LegendaryCliCommand("next", ["finished"], TimeSpan.FromSeconds(5)))).ExitCode);
    }

    private static LegendaryCliProcessRunner CreateRunner(TemporaryDirectory root, string script)
    {
        var executable = LegendaryExecutableResolver.GetManagedExecutablePath(root.RootPath);
        Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
        File.WriteAllText(executable, script);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new LegendaryCliProcessRunner(new LegendaryExecutableResolver(root.RootPath, root.RootPath, null, null),
            root.GetPath("config"));
    }

    private sealed class TempDirectory : IDisposable
    {
        internal TempDirectory()
        {
            RootPath = Path.Combine(Path.GetTempPath(), "retromind-legendary-runner-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(RootPath);
        }

        internal string RootPath { get; }

        public void Dispose()
        {
            if (Directory.Exists(RootPath))
                Directory.Delete(RootPath, recursive: true);
        }
    }
}
