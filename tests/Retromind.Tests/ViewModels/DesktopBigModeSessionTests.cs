using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Retromind.Extensions;
using Retromind.Helpers.Video;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopBigModeSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Close_WaitsForNativeTeardownOffTheUiThreadBeforeTheNextSession()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        var freeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFree = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transitions = new List<string>();
        BigModeNavigationFixture? first = null;
        BigModeNavigationFixture? second = null;
        DesktopBigModeSession? session = null;
        Task? closing = null;
        Control? firstRoot = null;

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                first = CreateNavigation();
                var surface = new LibVlcVideoSurface(null, 0, Marshal.AllocHGlobal, pointer =>
                {
                    freeStarted.SetResult();
                    allowFree.Task.GetAwaiter().GetResult();
                    Marshal.FreeHGlobal(pointer);
                });
                var chroma = Marshal.AllocHGlobal(4);
                try
                {
                    IntPtr opaque = IntPtr.Zero;
                    uint width = 16, height = 16, pitch = 0, lines = 0;
                    Assert.Equal(1U, surface.VideoFormat(ref opaque, chroma, ref width, ref height, ref pitch, ref lines));
                }
                finally { Marshal.FreeHGlobal(chroma); }
                first.Set("_videoSurfaceA", surface);

                session = new DesktopBigModeSession(
                    first.Settings, () => null, _ => throw new InvalidOperationException("Unexpected launch"),
                    () =>
                    {
                        Assert.True(first.Vm.VideoTeardown.IsCompletedSuccessfully);
                        transitions.Add("sync desktop");
                        return Task.FromResult(true);
                    });
                session.ContentChanged += () => transitions.Add(session.Content != null ? "attach" : "detach");
                Assert.True(session.OpenAsync(_ => first.Vm).IsCompletedSuccessfully);
                firstRoot = (Control)session.Content!.FindControl<ContentPresenter>("ThemePresenter")!.Content!;
                first.Session.ActivateSelected();
                Assert.NotNull(first.Vm.SelectedItem);
                first.Get<System.Collections.ObjectModel.ObservableCollection<MediaNode>>("_rootNodes")[0].Items.Clear();
                closing = first.CallAsync("RequestBigModeCloseAsync");
            });

            await freeStarted.Task.WaitAsync(TestTimeout);
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.NotNull(first!.Settings.BigModeNavigation);
                Assert.Null(first.Settings.BigModeNavigation.SelectedMediaId);
                Assert.False(first.Vm.VideoTeardown.IsCompleted);
                Assert.NotNull(session!.Content);
                Assert.Null(session.ActiveViewModel);
                Assert.Same(first.Vm, firstRoot!.DataContext);
                Assert.Equal(["attach"], transitions);
                Assert.True(session.OpenAsync(_ => throw new InvalidOperationException("Duplicate session")).IsCompletedSuccessfully);
            });

            allowFree.SetResult();
            await closing!.WaitAsync(TestTimeout);
            Assert.Equal(["attach", "detach", "sync desktop"], transitions);

            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.Null(firstRoot!.DataContext);
                second = CreateNavigation();
                Assert.True(session!.OpenAsync(_ => second.Vm).IsCompletedSuccessfully);
                Assert.Same(second.Vm, session.ActiveViewModel);
            });
            await session!.ShutdownAsync().WaitAsync(TestTimeout);
            Assert.Null(session.Content);
            Assert.True(second!.Vm.VideoTeardown.IsCompletedSuccessfully);
        }
        finally
        {
            allowFree.TrySetResult();
            if (session != null)
                await session.ShutdownAsync().WaitAsync(TestTimeout);
            foreach (var fixture in new[] { first, second })
                if (fixture != null)
                    await AvaloniaTestDispatcher.InvokeAsync(_ => DisposeFixtureIfNeeded(fixture));
        }
    }

    [Fact]
    public async Task Shutdown_ContinuesAfterCleanupFailuresWithoutWritingNavigationAgain()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        var failures = new List<string>();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var fixture = CreateNavigation();
            var session = new DesktopBigModeSession(fixture.Settings, () => null,
                _ => throw new InvalidOperationException("Unexpected launch"),
                () => throw new InvalidOperationException("Unexpected desktop return"),
                reportCleanupFailure: (step, _) => failures.Add(step));
            await session.OpenAsync(_ => fixture.Vm);
            await session.PrepareForShutdown();
            Assert.True(session.CaptureShutdownNavigation());
            Assert.False(session.CaptureShutdownNavigation());
            var saved = fixture.Settings.BigModeNavigation;
            fixture.Session.ActivateSelected();

            var theme = (Control)session.Content!.FindControl<ContentPresenter>("ThemePresenter")!.Content!;
            theme.PropertyChanged += (_, change) =>
            {
                if (change.Property == Avalonia.StyledElement.DataContextProperty && theme.DataContext == null)
                    throw new InvalidOperationException("Theme detach failed.");
            };
            session.ContentChanged += () => throw new InvalidOperationException("Content notification failed.");

            await session.ShutdownAsync();
            await session.ShutdownAsync();

            Assert.Null(session.Content);
            Assert.Null(theme.DataContext);
            Assert.Same(saved, fixture.Settings.BigModeNavigation);
            Assert.Equal(["BigMode content notification", "BigMode theme host"], failures);
        }).WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task FailedPresentationRetiresHomeAndAllowsAnotherSession()
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        BigModeNavigationFixture? first = null;
        BigModeNavigationFixture? next = null;
        DesktopBigModeSession? session = null;
        CrossfadeImage? backdrop = null;
        Task? opening = null;
        var failure = new InvalidOperationException("Presentation failed after publication.");

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                first = CreateNavigation();
                var item = new MediaItem("Home entry");
                item.SetTransientAssetPreview(AssetType.Wallpaper, temp.GetPath("pending.png"));
                first.Vm.SelectedHomeEntry = new BigModeHomeEntryViewModel { Title = item.Title, Item = item };
                first.Vm.IsHomeActive = true;
                session = new DesktopBigModeSession(first.Settings, () => null,
                    _ => throw new InvalidOperationException("Unexpected launch"),
                    () => throw new InvalidOperationException("Failed initialization cannot schedule Trim."));
                session.ContentChanged += RejectFirstPresentation;
                opening = session.OpenAsync(_ => first.Vm);

                void RejectFirstPresentation()
                {
                    if (session.Content is not { } host)
                        return;
                    session.ContentChanged -= RejectFirstPresentation;
                    backdrop = host.FindControl<BigModeHomeView>("HomeView")!.FindControl<CrossfadeImage>("HomeBackdrop");
                    Assert.Equal(item.PrimaryWallpaperPath, backdrop!.Url);
                    throw failure;
                }
            });
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => opening!.WaitAsync(TestTimeout)));

            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.Null(session!.Content);
                Assert.True(first!.Vm.VideoTeardown.IsCompletedSuccessfully);
                Assert.Null(backdrop!.Url);
                first.Vm.IsHomeActive = false;
                first.Vm.IsHomeActive = true;
                Assert.Null(backdrop.Url);

                next = CreateNavigation();
                Assert.True(session.OpenAsync(_ => next.Vm).IsCompletedSuccessfully);
                Assert.Same(next.Vm, session.ActiveViewModel);
            });
        }
        finally
        {
            if (session != null)
                await session.ShutdownAsync().WaitAsync(TestTimeout);
            foreach (var fixture in new[] { first, next })
                if (fixture != null)
                    await AvaloniaTestDispatcher.InvokeAsync(_ => DisposeFixtureIfNeeded(fixture));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Play_RestoresFocusOnlyAfterATrackedGameInTheCurrentSession(bool tracked, bool closeBeforeReturn)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        var gameResult = new TaskCompletionSource<LaunchResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var item = new MediaItem("Game");
        BigModeNavigationFixture? fixture = null;
        BigModeHostView? host = null;
        BigModeHostView? focusedHost = null;
        Task? playing = null;

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                fixture = CreateNavigation();
                var session = new DesktopBigModeSession(
                    fixture.Settings, () => null, launchedItem =>
                    {
                        Assert.Same(item, launchedItem);
                        return gameResult.Task;
                    },
                    () => Task.FromResult(true),
                    restoreGameFocus: view => focusedHost = view);
                Assert.True(session.OpenAsync(_ => fixture.Vm).IsCompletedSuccessfully);
                host = session.Content;
                playing = fixture.Get<Func<MediaItem, Task>>("RequestPlay")(item);
                Assert.NotNull(host);
                Assert.Null(focusedHost);
            });

            if (closeBeforeReturn)
                await UiThreadHelper.InvokeAsync(() => fixture!.CallAsync("RequestBigModeCloseAsync"));

            gameResult.SetResult(tracked ? LaunchResult.TrackedSessionCompleted : LaunchResult.Started);
            await playing!.WaitAsync(TestTimeout);

            Assert.Same(tracked && !closeBeforeReturn ? host : null, focusedHost);
        }
        finally
        {
            gameResult.TrySetResult(LaunchResult.Started);
            if (playing != null)
                await playing.WaitAsync(TestTimeout);
            if (fixture != null)
            {
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    if (fixture.Get<int>("_disposed") == 0)
                        await fixture.CallAsync("RequestBigModeCloseAsync");
                    DisposeFixtureIfNeeded(fixture);
                });
            }
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failed-sync")]
    [InlineData("failed-video")]
    [InlineData("shutdown")]
    public async Task TrimRequiresFullSuccessfulDesktopReturn(string outcome)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        var clock = new ManualSearchTimeProvider();
        var calls = 0;
        Func<Task>? worker = null;
        var trim = new DesktopHeapTrim(() => calls++, clock, run =>
        {
            worker = run;
            return Task.CompletedTask;
        });
        var synchronizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishSync = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        BigModeNavigationFixture? fixture = null;
        DesktopBigModeSession? session = null;
        Task? closing = null;
        Control? retiredTheme = null;

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                fixture = CreateNavigation();
                if (outcome == "failed-video")
                {
                    var surface = new LibVlcVideoSurface(null, 0, Marshal.AllocHGlobal, pointer =>
                    {
                        Marshal.FreeHGlobal(pointer);
                        throw new InvalidOperationException("Synthetic teardown failure.");
                    });
                    var chroma = Marshal.AllocHGlobal(4);
                    try
                    {
                        IntPtr opaque = IntPtr.Zero;
                        uint width = 16, height = 16, pitch = 0, lines = 0;
                        Assert.Equal(1U, surface.VideoFormat(ref opaque, chroma, ref width, ref height, ref pitch, ref lines));
                    }
                    finally { Marshal.FreeHGlobal(chroma); }
                    fixture.Set("_videoSurfaceA", surface);
                }
                session = new DesktopBigModeSession(fixture.Settings, () => null,
                    _ => throw new InvalidOperationException("Unexpected launch"),
                    () =>
                    {
                        Assert.Null(retiredTheme!.DataContext);
                        synchronizing.SetResult();
                        return finishSync.Task;
                    }, heapTrim: trim);
                Assert.True(session.OpenAsync(_ => fixture.Vm).IsCompletedSuccessfully);
                retiredTheme = (Control)session.Content!.FindControl<ContentPresenter>("ThemePresenter")!.Content!;
                closing = outcome == "shutdown" ? session.ShutdownAsync() : fixture.CallAsync("RequestBigModeCloseAsync");
            });

            if (outcome != "shutdown")
            {
                await synchronizing.Task.WaitAsync(TestTimeout);
                clock.Advance(3000);
                Assert.Null(worker);
                finishSync.SetResult(outcome != "failed-sync");
            }
            await closing!.WaitAsync(TestTimeout);
            Assert.Null(session!.Content);
            if (outcome == "success")
            {
                Assert.NotNull(worker);
                clock.Advance(3000);
                await worker().WaitAsync(TestTimeout);
                Assert.Equal(1, calls);
            }
            else
            {
                Assert.Null(worker);
                Assert.Equal(0, calls);
            }
        }
        finally
        {
            finishSync.TrySetResult(false);
            if (session != null)
                await session.ShutdownAsync().WaitAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunningTrimKeepsDispatcherResponsiveAndOpeningIsCoalesced(bool shutDown)
    {
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        using var allowTrim = new ManualResetEventSlim();
        var trimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new ManualSearchTimeProvider();
        var ranOnUi = true;
        var trim = new DesktopHeapTrim(() =>
        {
            ranOnUi = UiThreadHelper.CheckAccess();
            trimStarted.SetResult();
            if (!allowTrim.Wait(TestTimeout))
                throw new TimeoutException();
        }, clock);
        DesktopBigModeSession? session = null;
        BigModeNavigationFixture? second = null;
        Task? closing = null;
        Task? opening = null;
        Task? shutdown = null;
        var created = 0;

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                var first = CreateNavigation();
                session = new DesktopBigModeSession(first.Settings, () => null, _ => Task.FromResult<LaunchResult?>(null),
                    () => Task.FromResult(true), heapTrim: trim);
                Assert.True(session.OpenAsync(_ => first.Vm).IsCompletedSuccessfully);
                closing = first.CallAsync("RequestBigModeCloseAsync");
            });
            await closing!.WaitAsync(TestTimeout);
            clock.Advance(3000);
            await trimStarted.Task.WaitAsync(TestTimeout);
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                opening = session!.OpenAsync(_ =>
                {
                    created++;
                    second = CreateNavigation();
                    return second.Vm;
                });
                Assert.False(opening.IsCompleted);
                Assert.True(session.OpenAsync(_ => throw new InvalidOperationException("Opening was duplicated."))
                    .IsCompletedSuccessfully);
                if (shutDown)
                {
                    shutdown = session.ShutdownAsync();
                    Assert.False(shutdown.IsCompleted);
                }
            }).WaitAsync(TestTimeout);
            await AvaloniaTestDispatcher.InvokeAsync(_ => Assert.Null(session!.Content)).WaitAsync(TestTimeout);
            Assert.False(ranOnUi);
            Assert.Equal(0, created);

            allowTrim.Set();
            await opening!.WaitAsync(TestTimeout);
            if (shutDown)
            {
                await shutdown!.WaitAsync(TestTimeout);
                Assert.Equal(0, created);
            }
            else
            {
                Assert.Equal(1, created);
                Assert.Same(second!.Vm, session!.ActiveViewModel);
            }
        }
        finally
        {
            allowTrim.Set();
            if (session != null)
                await session.ShutdownAsync().WaitAsync(TestTimeout);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DesktopWindowsKeepTheirOwnersAndViewModelsAcrossBigMode(bool nested, bool failToOpen)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            using var fixture = CreateNavigation();
            var main = windows.Owner;
            var state = new object();
            var downloads = new Window { DataContext = state, Width = 640, Height = 410 };
            var archive = new Window { DataContext = state, Width = 725, Height = 520 };
            var hidden = new Window();
            downloads.Show(main);
            hidden.Show(downloads);
            hidden.Hide();
            if (nested)
                archive.Show(downloads);
            var downloadSize = downloads.ClientSize;
            var archiveSize = archive.ClientSize;
            var closed = 0;
            downloads.Closed += (_, _) => closed++;
            archive.Closed += (_, _) => closed++;

            var session = new DesktopBigModeSession(fixture.Settings, () => main, _ => Task.FromResult<LaunchResult?>(null),
                () => Task.FromResult(true));
            session.ContentChanged += () =>
            {
                if (session.Content == null) return;
                Assert.False(downloads.IsVisible);
                Assert.False(archive.IsVisible);
                Assert.False(hidden.IsVisible);
                if (failToOpen) throw new InvalidOperationException("Failed to mount the BigMode theme.");
            };

            try
            {
                if (failToOpen)
                    await Assert.ThrowsAsync<InvalidOperationException>(() => session.OpenAsync(_ => fixture.Vm));
                else
                {
                    await session.OpenAsync(_ => fixture.Vm);
                    await fixture.CallAsync("RequestBigModeCloseAsync");
                }

                Assert.Null(session.Content);
                Assert.Equal(WindowState.Normal, main.WindowState);
                Assert.True(downloads.IsVisible);
                Assert.Same(main, downloads.Owner);
                Assert.Same(state, downloads.DataContext);
                Assert.Equal(downloadSize, downloads.ClientSize);
                Assert.Equal(nested, archive.IsVisible);
                if (nested)
                {
                    Assert.Same(downloads, archive.Owner);
                    Assert.Equal(archiveSize, archive.ClientSize);
                    Assert.Same(state, archive.DataContext);
                }
                Assert.False(hidden.IsVisible);
                Assert.Equal(0, closed);
            }
            finally
            {
                await session.ShutdownAsync();
                if (hidden.PlatformImpl != null) hidden.Close();
                if (archive.PlatformImpl != null) archive.Close();
            }
        }).WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task ActiveOwnedModalLeavesTheDesktopIntactAndShutdownClosesHiddenWindows()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var environment = UseTestTheme(temp);
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            using var fixture = CreateNavigation();
            var main = windows.Owner;
            var downloads = new Window();
            var archive = new Window();
            var confirm = new Window();
            downloads.Show(main);
            archive.Show(downloads);
            var confirmation = confirm.ShowDialog<bool>(archive);
            var session = new DesktopBigModeSession(fixture.Settings, () => main, _ => Task.FromResult<LaunchResult?>(null),
                () => throw new InvalidOperationException("Shutdown must not restore the desktop."));

            await session.OpenAsync(_ => throw new InvalidOperationException("BigMode started behind a modal dialog."));
            Assert.False(session.IsOpen);
            Assert.True(confirm.IsVisible);
            Assert.Same(archive, confirm.Owner);
            Assert.False(confirmation.IsCompleted);
            confirm.Close(true);
            Assert.True(await confirmation);

            await session.OpenAsync(_ => fixture.Vm);
            Assert.False(downloads.IsVisible);
            Assert.False(archive.IsVisible);
            var lateConfirmation = DesktopDialogs.ShowConfirmAsync(archive, "Late confirmation");
            Assert.False(lateConfirmation.IsCompleted);
            await session.ShutdownAsync();
            Assert.False(await lateConfirmation);
            Assert.Null(downloads.PlatformImpl);
            Assert.Null(archive.PlatformImpl);
            Assert.Null(session.Content);
        }).WaitAsync(TestTimeout);
    }

    private static EnvironmentVariableScope UseTestTheme(TemporaryDirectory temp)
    {
        temp.CreateFile(Path.Combine("Themes", ThemeDiscovery.DefaultThemePath),
            """<Border xmlns="https://github.com/avaloniaui" />""");
        return new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
    }

    private static BigModeNavigationFixture CreateNavigation()
    {
        ManagedCursorFactory.EnsureRegistered();
        var fixture = new BigModeNavigationFixture([new MediaNode("Category") { Items = [new MediaItem("Game")] }]);
        fixture.Set("_gamepadService", new GamepadService(fixture.Settings, errorService: new RecordingErrorService()));
        return fixture;
    }

    private static void DisposeFixtureIfNeeded(BigModeNavigationFixture fixture)
    {
        if (fixture.Get<int>("_disposed") == 0)
            fixture.Dispose();
    }
}
