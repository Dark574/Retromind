using System.Reflection;
using Avalonia.Input;
using Avalonia.Threading;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.RetroAchievements;
using Retromind.Tests.TestInfrastructure;
using Silk.NET.SDL;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeInputLifecycleTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task HorizontalRowFallback_AfterNativeStartBeforeFirstPresentedFrame_KeepsTheAttempt(int surface) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/fallback.mp4");
            using var fixture = new BigModeNavigationFixture([new MediaNode("Commodore 64")
            {
                ThemePath = "HorizontalRow/theme.axaml",
                VideoFallbackEnabled = true,
                Assets = [new() { Type = AssetType.Video, RelativePath = "Library/fallback.mp4" }],
                Items = [new MediaItem("Commando Libya"), new MediaItem("Computershop"), new MediaItem("Conquestador")]
            }]);
            fixture.Session.ActivateSelected();
            var themeRoot = Avalonia.Markup.Xaml.AvaloniaRuntimeXamlLoader.Parse<Avalonia.Controls.Control>(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Themes", "HorizontalRow", "theme.axaml")));
            var theme = new Theme(themeRoot, new ThemeSounds(), AppContext.BaseDirectory,
                primaryVideoEnabled: true, secondaryVideoEnabled: false,
                navigationPresentation: Retromind.Extensions.NavigationPresentation.MixedEntries);
            fixture.Set("_theme", theme);
            ManagedCursorFactory.EnsureRegistered();
            var host = new Retromind.Views.BigModeHostView { DataContext = fixture.Vm };
            host.SetThemeContent(themeRoot, theme);
            try
            {
                fixture.Set("_isViewReady", true);
                var generation = fixture.SeedPreview(path, surface: surface, awaitingFrame: true).Generation;

                Direction(fixture, dispatcher, GamepadService.GamepadDirection.Right, true);
                Assert.False(fixture.Preview.Paused);
                Assert.Equal(generation, fixture.Preview.Generation);
                Assert.Equal(path, fixture.Preview.TargetPath);
                fixture.Call("BeginVideoPlayback", surface, path, generation, true);
                fixture.Call("OnMainVideoFrameReady", surface);
                dispatcher.RunJobs();
                Assert.Equal(surface, fixture.Preview.Display.Surface);
                Assert.True(fixture.Vm.IsVideoVisible);
                fixture.Call("OnGamepadRepeatTimerTick", null, EventArgs.Empty);
                Direction(fixture, dispatcher, GamepadService.GamepadDirection.Right, false);
                Assert.Equal(generation, fixture.Preview.Generation);
                Assert.Equal(path, fixture.Preview.Display.Path);
            }
            finally { host.DataContext = null; }
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovingFromFallbackToOwnVideo_StillInterruptsThePreviousPreview(bool pending) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/fallback.mp4");
            temp.CreateFile("Library/own.mp4");
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")
            {
                VideoFallbackEnabled = true,
                Assets = [new() { Type = AssetType.Video, RelativePath = "Library/fallback.mp4" }],
                Items = [new MediaItem("Fallback"), new MediaItem("Own")
                    { Assets = [new() { Type = AssetType.Video, RelativePath = "Library/own.mp4" }] }]
            }]);
            fixture.Session.ActivateSelected();
            fixture.SeedPreview(path, pending);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
            Assert.Same(fixture.Vm.Items[1], fixture.Vm.SelectedItem);
            Assert.True(fixture.Preview.Paused);
            Assert.Null(fixture.Preview.Rendering?.Path);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, false);
            Assert.False(fixture.Preview.Scrolling);
            Assert.False(fixture.Preview.Paused);
        });

    [Theory]
    [InlineData(false, "Controller")]
    [InlineData(true, "Controller")]
    [InlineData(false, "Keyboard")]
    [InlineData(true, "Keyboard")]
    [InlineData(false, "Page")]
    [InlineData(true, "Page")]
    public async Task SharedFallbackNavigation_KeepsPlayingOrPendingPreview(bool pending, string input) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/fallback.mp4");
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")
            {
                VideoFallbackEnabled = true,
                Assets = [new() { Type = AssetType.Video, RelativePath = "Library/fallback.mp4" }],
                Items = new(Enumerable.Range(0, 30).Select(i => new MediaItem($"Media {i}")))
            }]);
            fixture.Session.ActivateSelected();
            fixture.Vm.CanShowVideo = true;
            fixture.Set("_isViewReady", true);
            var generation = fixture.SeedPreview(path, pending).Generation;
            fixture.Vm.IsVideoVisible = !pending;

            if (input == "Controller")
            {
                Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
                fixture.Call("OnGamepadRepeatTimerTick", null, EventArgs.Empty);
            }
            else if (input == "Keyboard")
            {
                fixture.Vm.HandleKeyboardKeyDown(Key.Down, KeyModifiers.None);
                fixture.Vm.HandleKeyboardKeyDown(Key.Down, KeyModifiers.None);
            }
            else fixture.Vm.NavigatePage(1);

            Assert.False(fixture.Preview.Paused);
            Assert.Equal(generation, fixture.Preview.Generation);
            Assert.Equal(path, fixture.Preview.TargetPath);
            Assert.Equal(pending ? path : null, fixture.Preview.Rendering?.Path);
            Assert.Equal(pending ? null : path, fixture.Preview.Display.Path);

            if (input == "Controller") Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, false);
            if (input == "Keyboard") fixture.Vm.HandleKeyboardKeyUp(Key.Down);
            fixture.Call("OnPreviewDebounceTimerTick", null, EventArgs.Empty);
            Assert.Equal(generation, fixture.Preview.Generation);
            Assert.False(fixture.Preview.Scrolling);
        });

    [Fact]
    public async Task HoldBeforeFirstVideoFrame_DoesNotPretendAnUnstartedPlayerWasResumed() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var temp = new TemporaryDirectory();
            using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            var path = temp.CreateFile("Library/pending.mp4");
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")
            {
                Items = [new MediaItem("Video") { Assets = [new() { Type = AssetType.Video, RelativePath = "Library/pending.mp4" }] }]
            }]);
            fixture.Session.ActivateSelected();
            fixture.SeedPreview(path, pending: true);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, false);
            Assert.False(fixture.Vm.IsVideoVisible);
            Assert.False(fixture.Preview.Scrolling);
            Assert.False(fixture.Preview.Paused);
        });

    [Fact]
    public async Task HoldCancelsPendingPreview_AndDisposedVmRejectsQueuedInput() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            fixture.Call("EnsurePreviewDebounceTimer");
            fixture.Get<DispatcherTimer>("_previewDebounceTimer").Start();
            fixture.SeedPreview("/pending.mp4", pending: true);
            var generation = fixture.Preview.Generation;
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
            Assert.False(fixture.Get<DispatcherTimer>("_previewDebounceTimer").IsEnabled);
            Assert.Null(fixture.Preview.Rendering?.Path);
            Assert.True(fixture.Preview.Generation > generation);
            fixture.Vm.NotifyNavigationInputLost();
            fixture.Set("_disposed", 1);
            var selected = fixture.Vm.SelectedEntryIndex;
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Up, true);
            fixture.Vm.NavigatePage(1);
            fixture.Call("OnGamepadSelect");
            dispatcher.RunJobs(DispatcherPriority.Input);
            AssertStopped(fixture);
            Assert.Equal(selected, fixture.Vm.SelectedEntryIndex);
        });

    [Theory]
    [InlineData("Focus", false)]
    [InlineData("Remove", false)]
    [InlineData("Stop", false)]
    [InlineData("Focus", true)]
    [InlineData("Remove", true)]
    [InlineData("Stop", true)]
    public async Task ServiceLifecycleRelease_EndsRepeatAndRestoresPreview(string interruption, bool page) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            using var service = new GamepadService(fixture.Settings, loadSdl: false);
            service.OnDirectionStateChanged += (direction, pressed) => fixture.Call("OnGamepadDirectionStateChanged", direction, pressed);
            service.OnPageStateChanged += (direction, pressed) => fixture.Call("OnGamepadPageStateChanged", direction, pressed);
            if (page)
                service.ProcessEvent(new Event { Cbutton = new ControllerButtonEvent
                    { Type = (uint)EventType.Controllerbuttondown, Which = 1, Button = (byte)GameControllerButton.Rightshoulder } });
            else
                service.ProcessEvent(new Event { Caxis = new ControllerAxisEvent
                    { Type = (uint)EventType.Controlleraxismotion, Which = 1, Axis = (byte)GameControllerAxis.Lefty, Value = 20000 } });
            dispatcher.RunJobs(DispatcherPriority.Input);
            Assert.True(fixture.Preview.Scrolling);
            switch (interruption)
            {
                case "Focus": service.SetUiInputEnabled(false); fixture.Vm.NotifyNavigationInputLost(); break;
                case "Remove": service.ProcessEvent(new Event { Cdevice = new ControllerDeviceEvent
                    { Type = (uint)EventType.Controllerdeviceremoved, Which = 1 } }); break;
                case "Stop": service.StopMonitoring(); break;
            }
            dispatcher.RunJobs(DispatcherPriority.Input);
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
            Assert.False(fixture.Preview.Paused);
        });

    [Fact]
    public async Task FocusLostBeforeQueuedPress_CannotStartAStaleHold() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            fixture.Call("OnGamepadDirectionStateChanged", GamepadService.GamepadDirection.Down, true);
            fixture.Vm.NotifyNavigationInputLost();
            dispatcher.RunJobs(DispatcherPriority.Input);
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
        });

    [Fact]
    public async Task OpposingDirections_KeepMostRecentRepeatUntilItsRelease() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Up, true);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, false);
            Assert.Equal(GamepadService.GamepadDirection.Up, fixture.Get<GamepadService.GamepadDirection?>("_gamepadRepeatDirection"));
            Assert.True(fixture.Preview.Scrolling);
            fixture.Call("OnGamepadRepeatTimerTick", null, EventArgs.Empty);
            Assert.Equal(TimeSpan.FromMilliseconds(80), fixture.Get<DispatcherTimer>("_gamepadRepeatTimer").Interval);
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Up, false);
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task KeyboardAndController_OnlyLastActiveSourceResumesPreview(bool page) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            fixture.Vm.HandleKeyboardKeyDown(Key.Down, KeyModifiers.None);
            fixture.Vm.HandleKeyboardKeyDown(Key.Right, KeyModifiers.None);
            NavigationInput(fixture, dispatcher, page, true);
            fixture.Vm.HandleKeyboardKeyUp(Key.Down);
            NavigationInput(fixture, dispatcher, page, false);
            fixture.Call("OnGamepadRepeatTimerTick", null, EventArgs.Empty);
            Assert.True(fixture.Preview.Scrolling);
            fixture.Vm.HandleKeyboardKeyUp(Key.Right);
            Assert.False(fixture.Preview.Scrolling);

            fixture.Vm.HandleKeyboardKeyDown(Key.Down, KeyModifiers.None);
            fixture.Vm.NotifyNavigationInputLost();
            Assert.False(fixture.Preview.Scrolling);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HomeTransition_ConsumesHoldAndRestoresLibraryWithoutSuspension(bool page) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("Library")], home: true,
                settings: new AppSettings { EnableBigModeHomeScreen = true });
            NavigationInput(fixture, dispatcher, page, true);
            var transition = fixture.CallAsync("ToggleHomeAsync");
            dispatcher.RunJobs();
            Assert.True(transition.IsCompletedSuccessfully);
            Assert.True(fixture.Vm.IsHomeActive);
            NavigationInput(fixture, dispatcher, page, false);
            transition = fixture.CallAsync("ToggleHomeAsync");
            dispatcher.RunJobs();
            Assert.True(transition.IsCompletedSuccessfully);
            Assert.False(fixture.Vm.IsHomeActive);
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AchievementOverlay_ConsumesHoldAndRestoresPreviewOnClose(bool page) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            NavigationInput(fixture, dispatcher, page, true);
            var progress = fixture.Vm.RetroAchievementsProgress;
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(Retromind.ViewModels.RetroAchievementsProgressViewModel).GetField("_isEligible", flags)!.SetValue(progress, true);
            typeof(Retromind.ViewModels.RetroAchievementsProgressViewModel).GetField("_snapshot", flags)!.SetValue(progress,
                new RetroAchievementsProgressSnapshot(new() { AchievementCount = 1 }, DateTimeOffset.UtcNow, false));
            // Use the same provider state as a completed RetroAchievements selection.
            var provider = typeof(Retromind.ViewModels.RetroAchievementsProgressViewModel).GetField("_activeProvider", flags)!;
            provider.SetValue(progress, Enum.Parse(provider.FieldType, "RetroAchievements"));
            typeof(Retromind.ViewModels.RetroAchievementsProgressViewModel).GetField("_achievementItems", flags)!.SetValue(progress,
                new[] { new Retromind.ViewModels.RetroAchievementsAchievementItemViewModel(new RetroAchievementsAchievement()) });
            Assert.True(fixture.Vm.CanOpenAchievementsOverlay);
            fixture.Vm.OpenAchievementsOverlay();
            Assert.True(fixture.Vm.IsAchievementsOverlayOpen);
            NavigationInput(fixture, dispatcher, page, false);
            fixture.Vm.CloseAchievementsOverlay();
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
        });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MediaSession_ConsumesHoldAndRestoresPreviewAfterReturnOrFailure(bool fail, bool page)
    {
        Task? play = null;
        BigModeNavigationFixture? fixture = null;
        var session = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            fixture = CreateFixture();
            fixture.Session.ActivateSelected();
            fixture.Vm.RequestPlay += _ => session.Task;
            NavigationInput(fixture, dispatcher, page, true);
            play = fixture.CallAsync("PlayCurrent");
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
            NavigationInput(fixture, dispatcher, page, false);
        });
        try
        {
            if (fail) session.SetException(new InvalidOperationException("Simulated launch failure"));
            else session.SetResult();
            if (fail) await Assert.ThrowsAsync<InvalidOperationException>(() => play!);
            else await play!.WaitAsync(TimeSpan.FromSeconds(5));
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.False(fixture!.Get<bool>("_isLaunching"));
                Assert.False(fixture.Preview.Scrolling);
                AssertStopped(fixture);
            });
        }
        finally { await AvaloniaTestDispatcher.InvokeAsync(_ => fixture!.Dispose()); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseInProgress_IgnoresQueuedDirectionsAndLeavesNoHold(bool page) =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fixture.Vm.RequestClose += () => close.Task;
            NavigationInput(fixture, dispatcher, page, true);
            var closing = fixture.CallAsync("RequestBigModeCloseAsync");
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Up, true);
            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
            close.SetResult();
            dispatcher.RunJobs();
        });

    [Fact]
    public async Task SystemMenuInterruptsHold_ReleaseAndCloseLeavePreviewUsable() =>
        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            using var fixture = CreateFixture();
            fixture.Call("InitializeSystemMenu");
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, true);
            Assert.True(fixture.Preview.Scrolling);

            fixture.Vm.ToggleSystemMenu();
            Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, false);
            fixture.Vm.CloseSystemMenu();

            AssertStopped(fixture);
            Assert.False(fixture.Preview.Scrolling);
            Assert.False(fixture.Preview.Paused);
        });

    internal static BigModeNavigationFixture CreateFixture() => new(
        [new MediaNode("Library") { Items = new(Enumerable.Range(0, 20).Select(i => new MediaItem($"Media {i}"))) }]);

    internal static void Direction(BigModeNavigationFixture fixture, Dispatcher dispatcher,
        GamepadService.GamepadDirection direction, bool pressed)
    {
        fixture.Call("OnGamepadDirectionStateChanged", direction, pressed);
        dispatcher.RunJobs(DispatcherPriority.Input);
    }

    internal static void AssertStopped(BigModeNavigationFixture fixture)
    {
        Assert.Null(fixture.Get<GamepadService.GamepadDirection?>("_gamepadRepeatDirection"));
        Assert.Equal(0, fixture.Get<int>("_gamepadRepeatPageDirection"));
        Assert.False(fixture.Get<DispatcherTimer?>("_gamepadRepeatTimer")?.IsEnabled ?? false);
    }

    private static void NavigationInput(BigModeNavigationFixture fixture, Dispatcher dispatcher, bool page, bool pressed)
    {
        if (page) BigModeScrollAccelerationTests.Page(fixture, dispatcher, 1, pressed);
        else Direction(fixture, dispatcher, GamepadService.GamepadDirection.Down, pressed);
    }
}
