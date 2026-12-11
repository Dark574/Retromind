using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Helpers;

public sealed class SystemFileManagerLauncherTests
{
    [Fact]
    public async Task SendsOneAbsolutePathToTheHostDesktopAndReportsOpenerFailure()
    {
        if (!OperatingSystem.IsLinux())
            return;

        using var temp = new TemporaryDirectory();
        var bundled = temp.CreateDirectory("AppDir", "usr", "bin");
        var host = temp.CreateDirectory("host");
        var target = temp.CreateDirectory("PC Installer", "Foundation # 1");
        var opener = temp.CreateFile("host/xdg-open", """
            #!/bin/sh
            [ "$#" -eq 1 ] && [ "$1" = "$EXPECTED_ARCHIVE_FOLDER" ] &&
                [ -z "$LD_LIBRARY_PATH$VLC_PLUGIN_PATH" ] &&
                [ "$WAYLAND_DISPLAY" = "wayland-test" ] && [ "$DBUS_SESSION_BUS_ADDRESS" = "unix:path=/test-bus" ] || exit 99
            printf '%s' "$1" > "$EXPECTED_ARCHIVE_LOG"
            exit "$EXPECTED_ARCHIVE_EXIT"
            """);
        File.SetUnixFileMode(opener, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        temp.CreateFile("AppDir/usr/bin/xdg-open", "not the host executable");
        var seen = temp.GetPath("opened");
        using var environment = new EnvironmentVariableScope(
            ("APPDIR", temp.GetPath("AppDir")), ("PATH", $"{bundled}:{host}"),
            ("LD_LIBRARY_PATH", temp.GetPath("AppDir/lib")), ("VLC_PLUGIN_PATH", temp.GetPath("AppDir/vlc")),
            ("WAYLAND_DISPLAY", "wayland-test"), ("DBUS_SESSION_BUS_ADDRESS", "unix:path=/test-bus"),
            ("EXPECTED_ARCHIVE_FOLDER", target), ("EXPECTED_ARCHIVE_LOG", seen), ("EXPECTED_ARCHIVE_EXIT", "0"));

        Assert.Null(SystemFileManagerLauncher.CreateLinuxStartInfo("relative/folder"));
        Assert.Equal(opener, SystemFileManagerLauncher.CreateLinuxStartInfo(target)!.FileName);
        Assert.True(await SystemFileManagerLauncher.OpenLinuxDirectoryAsync(target, default));
        Assert.Equal(target, await File.ReadAllTextAsync(seen));
        using (new EnvironmentVariableScope(("EXPECTED_ARCHIVE_EXIT", "17")))
            Assert.False(await SystemFileManagerLauncher.OpenLinuxDirectoryAsync(target, default));
    }
}
