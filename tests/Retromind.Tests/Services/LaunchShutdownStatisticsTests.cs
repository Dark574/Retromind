using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services;

public sealed class LaunchShutdownStatisticsTests
{
    [Fact]
    public async Task GameFinishingAfterRestoreCannotChangeRestoredLibrary()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Probe.AppImage")));
        var executable = temp.CreateFile("game.sh", """
            #!/bin/sh
            touch ready
            while [ ! -e finish ]; do sleep 0.02; done
            """);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var old = new MediaItem("Old game")
        {
            MediaType = MediaType.Native,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = executable }]
        };
        var roots = new System.Collections.ObjectModel.ObservableCollection<MediaNode>
        {
            new("Old library") { Items = [old] }
        };
        var data = new MediaDataService();
        var settings = new SettingsService();
        var tracker = new LibraryChangeTracker(data, (_, _) => { });
        var backups = new MetadataBackupService();
        var coordinator = new DesktopMetadataBackupCoordinator(backups, data, settings, tracker,
            new AppSettings { BackupBeforeRestore = false }, () => roots, () => false, () => { });
        var restored = await backups.CreateBackupAsync(
            new(data.Serialize([new("Restored") { Items = [new MediaItem("Restored game") { Id = old.Id, PlayCount = 8 }] }]), "{}"),
            MetadataBackupReason.Manual);
        var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.GetPath("logs")));
        launcher.StatisticsUpdated += item =>
        {
            if (tracker.IsTrackingItem(item))
                tracker.MarkDirty();
        };
        await UiThreadHelper.InvokeAsync(() => tracker.Initialize(roots));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var launch = launcher.LaunchAsync(old);
        try
        {
            while (!File.Exists(temp.GetPath("ready")))
                await Task.Delay(20, timeout.Token);

            await coordinator.RestoreAsync(restored, MetadataRestoreMode.LibraryAndSettings);
            Assert.True(coordinator.RequiresRestart);
            temp.CreateFile("finish");
            await launch.WaitAsync(timeout.Token);
            Assert.False(tracker.IsTracking);
            Assert.False(tracker.IsDirty);
            Assert.Equal(8, (await data.LoadAsync()).Single().Items.Single().PlayCount);
        }
        finally
        {
            if (!File.Exists(temp.GetPath("finish")))
                temp.CreateFile("finish");
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
            await UiThreadHelper.InvokeAsync(tracker.StopTracking);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalGameFinishingAcrossTheShutdownBoundaryIsCountedAtMostOnce(bool finishDuringClose)
    {
        if (!OperatingSystem.IsLinux())
            return;

        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")));
        var script = temp.CreateFile("game.sh", """
            #!/bin/sh
            printf '%s' "$$" > ready
            while [ ! -e finish ]; do sleep 0.02; done
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var item = new MediaItem("Local fixture")
        {
            MediaType = MediaType.Native,
            Files = [new MediaFileRef { Kind = MediaFileKind.Absolute, Path = script }]
        };
        var settings = new SettingsService();
        var library = new MediaDataService();
        var tracker = new LibraryChangeTracker(library, (_, _) => { });
        var launcher = new LauncherService(temp.RootPath, new AppSettings(), new LaunchLogService(temp.GetPath("log")));
        using var persistence = new DesktopPersistenceCoordinator(tracker, settings, () => false,
            () => Task.FromResult("{}"), new RecordingErrorService(), _ => Task.FromResult(true));
        launcher.StatisticsUpdated += _ => tracker.MarkDirty();
        await UiThreadHelper.InvokeAsync(() => tracker.Initialize([new MediaNode("Test") { Items = [item] }]));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var launch = launcher.LaunchAsync(item);
        try
        {
            while (!File.Exists(temp.GetPath("ready")) || File.ReadAllText(temp.GetPath("ready")).Length == 0)
                await Task.Delay(20, timeout.Token);

            if (finishDuringClose)
            {
                await launcher.PrepareForShutdownAsync(TimeSpan.Zero);
                Assert.False(launch.IsCompleted);
                Assert.False((await launcher.LaunchAsync(item)).IsStarted);
                using var process = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(temp.GetPath("ready"))));
                Assert.False(process.HasExited);

                temp.CreateFile("finish");
                await launch.WaitAsync(timeout.Token);
                Assert.Equal(0, item.PlayCount);
                launcher.ResumeAfterCancelledShutdown();
                await UiThreadHelper.InvokeAsync(() => Assert.Equal(1, item.PlayCount));
            }
            else
            {
                // Exercise the real playtime threshold as well as the play count and timestamp.
                await Task.Delay(TimeSpan.FromSeconds(5.2), timeout.Token);
                temp.CreateFile("finish");
                await launch.WaitAsync(timeout.Token);
                Assert.True(item.TotalPlayTime > TimeSpan.FromSeconds(5));
            }

            await launcher.PrepareForShutdownAsync(TimeSpan.Zero);
            await persistence.FlushAsync(() => Task.CompletedTask);
            var persisted = (await library.LoadAsync()).Single().Items.Single();
            Assert.Equal(1, persisted.PlayCount);
            Assert.Equal(item.LastPlayed, persisted.LastPlayed);
            Assert.NotNull(persisted.LastPlayed);
            Assert.Equal(item.TotalPlayTime, persisted.TotalPlayTime);
        }
        finally
        {
            if (!File.Exists(temp.GetPath("finish")))
                temp.CreateFile("finish");
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
            await UiThreadHelper.InvokeAsync(tracker.StopTracking);
        }
    }
}
