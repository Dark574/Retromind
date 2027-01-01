using System.Diagnostics;
using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Helpers;

public sealed class SystemBrowserLauncherTests
{
    [Fact]
    public void CreateStartInfo_OnLinuxUsesSanitizedXdgOpen()
    {
        using var environment = new EnvironmentVariableScope(
            ("LD_LIBRARY_PATH", "/tmp/retromind-appimage-libs"),
            ("VLC_PLUGIN_PATH", "/tmp/retromind-vlc-plugins"),
            ("RETROMIND_GOG_CLIENT_SECRET", "test-marker"));
        var uri = new Uri("https://example.com/login?state=test");

        var startInfo = SystemBrowserLauncher.CreateStartInfo(uri);

        Assert.Equal("xdg-open", startInfo.FileName);
        Assert.False(startInfo.UseShellExecute);
        Assert.True(startInfo.CreateNoWindow);
        Assert.Equal([uri.AbsoluteUri], startInfo.ArgumentList);
        Assert.False(startInfo.Environment.ContainsKey("LD_LIBRARY_PATH"));
        Assert.False(startInfo.Environment.ContainsKey("VLC_PLUGIN_PATH"));
        Assert.False(startInfo.Environment.ContainsKey("RETROMIND_GOG_CLIENT_SECRET"));
        Assert.Equal("test-marker", Environment.GetEnvironmentVariable("RETROMIND_GOG_CLIENT_SECRET"));
    }

    [Fact]
    public void CreateStartInfo_RejectsRelativeUri()
    {
        var uri = new Uri("login", UriKind.Relative);

        Assert.Throws<ArgumentException>(() => SystemBrowserLauncher.CreateStartInfo(uri));
    }

    [Fact]
    public async Task QuietLinuxOpener_DiscardsOutputAndReportsFailure()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("DBUS_SESSION_BUS_ADDRESS", "unix:path=/tmp/retromind-private-bus-test"),
            ("XDG_RUNTIME_DIR", temp.RootPath),
            ("RETROMIND_GOG_CLIENT_SECRET", "test-marker"));
        var opener = temp.CreateFile("xdg-open", """
            #!/bin/sh
            [ -z "${RETROMIND_GOG_CLIENT_SECRET+x}" ] || exit 98
            [ "$#" -eq 1 ] && [ "$1" = "$EXPECTED_TEST_URL" ] || exit 99
            printf '%s\n' "$1"
            printf '%s\n' "$1" >&2
            exit 17
            """);
        File.SetUnixFileMode(opener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var uri = new Uri("https://example.com/login?state=test%2Bvalue&next=example");
        var startInfo = SystemBrowserLauncher.CreateQuietLinuxStartInfo(uri);
        startInfo.Environment["PATH"] = temp.RootPath;
        startInfo.Environment["EXPECTED_TEST_URL"] = uri.AbsoluteUri;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        Assert.Equal("unix:path=/tmp/retromind-private-bus-test", startInfo.Environment["DBUS_SESSION_BUS_ADDRESS"]);
        Assert.Equal(temp.RootPath, startInfo.Environment["XDG_RUNTIME_DIR"]);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var process = Process.Start(startInfo)!;
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(17, process.ExitCode);
        Assert.Empty(await process.StandardOutput.ReadToEndAsync(timeout.Token));
        Assert.Empty(await process.StandardError.ReadToEndAsync(timeout.Token));
    }
}
