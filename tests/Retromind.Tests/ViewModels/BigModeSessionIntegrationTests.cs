using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using Silk.NET.SDL;
using Xunit.Abstractions;
using Window = Avalonia.Controls.Window;

namespace Retromind.Tests.ViewModels;

public sealed partial class BigModeSessionIntegrationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Shared = "Library/category.mp4";
    private const string Own = "Library/Arcade/Video/Comet__12345678_Video_01.mp4";

    // Keep the application lifetime, SDL monitor and portable data root local to this
    // process. All ten cycles share one desktop, dispatcher and gamepad service.
    [Theory]
    [InlineData("reuse-boundaries")]
    [InlineData("reuse-theme-frame-fade")]
    [InlineData("reuse-direction-frame-cut")]
    [InlineData("reuse-theme-timeout-cut")]
    [InlineData("reuse-direction-timeout-fade")]
    [InlineData("early-direct")]
    [InlineData("early-prism")]
    [InlineData("early-keyboard")]
    [InlineData("early-controller")]
    [InlineData("paths-refresh")]
    [InlineData("paths-session")]
    [InlineData("audio-handoff")]
    [InlineData("audio-cancel")]
    [InlineData("audio-overlay")]
    [InlineData("audio-failure")]
    [InlineData("audio-close")]
    [InlineData("cycles")]
    [InlineData("disabled")]
    [InlineData("rollback")]
    [InlineData("duplicate-restore")]
    [InlineData("duplicate-no-restore")]
    public async Task DesktopRoundTrip(string scenario)
    {
        using var root = new TemporaryDirectory();
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(BigModeSessionIntegrationTests).Assembly.Location,
                "--bigmode-session-probe", root.RootPath, scenario },
            WorkingDirectory = root.RootPath,
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        })!;
        var log = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try
        {
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            output.WriteLine(await log);
            output.WriteLine(await errors);
        }
        Assert.Equal(0, child.ExitCode);
    }

    internal static async Task<int> RunProbeAsync(string path, string scenario)
    {
        var root = new TemporaryDirectory(path);
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        root.CreateFile(Shared, "440");
        root.CreateFile(Own, "880");
        root.CreateFile(Path.Combine("Themes", ThemeDiscovery.DefaultThemePath), """
            <Grid xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                  xmlns:ext="clr-namespace:Retromind.Extensions;assembly=Retromind"
                  ext:ThemeProperties.NavigationPresentation="MixedEntries"
                  ext:ThemeProperties.PrimaryVideoEnabled="True" ext:ThemeProperties.VideoSlotName="VideoSlot"
                  ext:ThemeProperties.VideoFadeDurationMs="240">
                <Border x:Name="VideoSlot"/>
            </Grid>
            """);
        var themePath = ThemeDiscovery.DefaultThemePath;
        if (scenario.StartsWith("early-", StringComparison.Ordinal))
        {
            themePath = scenario is "early-direct" or "early-prism" ? "Prism/theme.axaml" : "Wheel/theme.axaml";
            var theme = Path.Combine("Themes", themePath);
            root.CreateFile(theme, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, theme)));
        }
        if (scenario is "audio-overlay" or "audio-failure")
        {
            themePath = "Navigator/theme.axaml";
            var theme = Path.Combine("Themes", themePath);
            root.CreateFile(theme, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, theme)));
        }
        var library = new MediaDataService();
        var duplicate = scenario.StartsWith("duplicate-", StringComparison.Ordinal);
        var first = new MediaItem("Atlas");
        var second = new MediaItem("Borealis");
        if (duplicate) second.Id = first.Id;
        await library.SaveJsonAsync(library.Serialize([new MediaNode("Arcade")
        {
            VideoFallbackEnabled = true, ThemePath = themePath,
            Assets = [new MediaAsset { Type = AssetType.Video, RelativePath = Shared }],
            Items = [first, second,
                new MediaItem("Comet") { Id = "12345678-0000-4000-8000-000000000003", Assets = [new MediaAsset { Type = AssetType.Video, RelativePath = Own }] }]
        }]));
        var settings = new AppSettings
        {
            RestoreBigModeNavigationOnStartup = scenario != "duplicate-no-restore", EnableBigModeHomeScreen = false,
            RootBigModeThemePath = themePath
        };
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SettingsService());
        App.ConfigureServices(services);
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        var errors = new RecordingErrorService();
        services.AddSingleton<IErrorService>(errors);
        using var provider = services.BuildServiceProvider();
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            windows.AttachDesktopLifetime();
            Avalonia.Application.Current!.RegisterServices();
            var overlay = new Border();
            windows.Owner.Template = new FuncControlTemplate<Window>((_, _) => overlay);
            windows.Owner.ApplyTemplate();
            var tool = new Window();
            tool.Show(windows.Owner);
            var desktop = provider.GetRequiredService<MainWindowViewModel>();
            try
            {
                await desktop.LoadData();
                desktop.SetGamepadUiInputEnabled(true);
                if (duplicate)
                {
                    Assert.Equal(settings.RestoreBigModeNavigationOnStartup, desktop.ShowLibraryLoadError);
                    var enter = Assert.IsAssignableFrom<IAsyncRelayCommand>(desktop.EnterBigModeCommand);
                    Assert.Equal(!desktop.ShowLibraryLoadError, enter.CanExecute(null));
                    if (!desktop.ShowLibraryLoadError)
                    {
                        var playback = new Playback(1);
                        desktop.CreatePreviewOutput = () => playback;
                        await enter.ExecuteAsync(null);
                        Assert.Equal([0, 1, 2], playback.Released.Order());
                        Assert.IsType<ArgumentException>(Assert.Single(errors.Reports,
                            report => report.Code == "Desktop.BigModeOpenFailed").Exception);
                        Assert.True(enter.CanExecute(null));
                    }
                    else
                        Assert.DoesNotContain(errors.Reports, report => report.Code == "Desktop.BigModeOpenFailed");
                    Assert.True(tool.IsVisible);
                    Assert.Null(desktop.FullScreenContent);
                    Assert.True(windows.Owner.IsVisible && windows.Owner.IsEnabled);
                }
                else
                    await ExerciseAsync(desktop, settings, overlay, tool, scenario, errors);
            }
            finally
            {
                await desktop.PrepareAndFlushForCloseAsync();
                await desktop.CleanupAsync();
            }
        });
        if (duplicate)
        {
            var saved = Assert.Single(await library.LoadAsync());
            Assert.Equal(2, saved.Items.Count(item => item.Id == first.Id));
        }
        return 0;
    }

    private static async Task ExerciseAsync(MainWindowViewModel desktop, AppSettings settings, Border overlay,
        Window tool, string scenario, RecordingErrorService errors)
    {
        var node = Assert.Single(desktop.RootItems);
        var enter = Assert.IsAssignableFrom<IAsyncRelayCommand>(desktop.EnterBigModeCommand);
        MediaAreaViewModel Area() => Assert.IsType<MediaAreaViewModel>(desktop.SelectedNodeContent);
        var number = 0;
        var fail = scenario == "rollback";
        Playback playback = null!;
        BigModeViewModel vm = null!;
        desktop.CreatePreviewOutput = () => playback = new Playback(++number);
        desktop.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName != nameof(desktop.FullScreenContent)) return;
            overlay.Child = (Control?)desktop.FullScreenContent;
            if (overlay.Child == null) return;
            vm = Assert.IsType<BigModeViewModel>(overlay.Child.DataContext);
            if (fail)
            {
                fail = false;
                throw new InvalidOperationException("Failed to publish host");
            }
        };

        Console.WriteLine($"scenario={scenario} pid={Environment.ProcessId}");
        Area().SelectedMediaItem = node.Items[1];
        if (scenario.StartsWith("audio-", StringComparison.Ordinal))
        {
            if (scenario is "audio-overlay" or "audio-failure")
            {
                node.VideoFallbackEnabled = false;
                Area().SelectedMediaItem = node.Items[2];
            }
            await enter.ExecuteAsync(null);
            Action? afterClose;
            var first = vm;
            try
            {
                var host = Assert.IsType<BigModeHostView>(desktop.FullScreenContent);
                afterClose = await ExerciseAudioAsync(scenario, vm, playback, host);
            }
            finally { await vm.HardExitBigModeCommand.ExecuteAsync(null); }
            AssertRetired(vm, playback, desktop, tool);
            if (afterClose == null) return;

            Area().SelectedMediaItem = node.Items[1];
            await enter.ExecuteAsync(null);
            try
            {
                Assert.NotSame(first, vm);
                var reopened = await playback.NextAsync(Shared);
                await reopened.PresentAsync(vm);
                Dispatcher.UIThread.Post(afterClose, DispatcherPriority.Background);
                await DrainAsync();
                reopened.AssertCurrent(vm, playback);
                Assert.True(vm.IsVideoOverlayVisible);
                Assert.Equal(1, vm.MainVideoFrameRevision);
                Assert.Equal(1, playback.Starts);
            }
            finally { await vm.HardExitBigModeCommand.ExecuteAsync(null); }
            AssertRetired(vm, playback, desktop, tool);
            return;
        }
        if (scenario is "paths-session" or "paths-refresh")
        {
            await enter.ExecuteAsync(null);
            var first = vm;
            try
            {
                var shared = await playback.NextAsync(Shared);
                await shared.PresentAsync(vm);
                await SelectAndSettleAsync(vm, 0);
                await SelectAndSettleAsync(vm, 1);
                shared.AssertCurrent(vm, playback);
                Assert.Equal(1, playback.Starts);
                Assert.Equal(1, vm.MainVideoFrameRevision);

                await SelectAndSettleAsync(vm, 2);
                var own = await playback.NextAsync(Own);
                await own.PresentAsync(vm);
                await shared.Stopped.Task.WaitAsync(Timeout);
                own.AssertCurrent(vm, playback);

                await SelectAndSettleAsync(vm, 1);
                var again = await playback.NextAsync(Shared);
                await again.PresentAsync(vm);
                await own.Stopped.Task.WaitAsync(Timeout);
                again.AssertCurrent(vm, playback);
                Assert.Equal(3, playback.Starts);
                Assert.Equal(3, vm.MainVideoFrameRevision);
                if (scenario == "paths-refresh")
                {
                    // The initial selection still knows Comet's old path. Its file
                    // disappears before the timer settles on the retained fallback.
                    vm.SelectedEntryIndex = 2;
                    File.Delete(AppPaths.ResolveDataPathInsideRootOrEmpty(Own));
                    await WaitForSelectionAsync(vm);
                    Assert.Equal(again.Path, vm.Preview.TargetPath);
                    again.AssertCurrent(vm, playback);
                    Assert.Equal(3, playback.Starts);
                    Assert.Equal(3, vm.MainVideoFrameRevision);
                }
                vm.InvalidatePreviewCaches(stopCurrentPreview: false);
                Assert.False(again.Stopped.Task.IsCompleted);
                vm.InvalidatePreviewCaches(stopCurrentPreview: true);
                await again.Stopped.Task.WaitAsync(Timeout);
                Assert.False(vm.IsVideoVisible);
            }
            finally { await vm.HardExitBigModeCommand.ExecuteAsync(null); }
            AssertRetired(vm, playback, desktop, tool);

            // A new session must not reuse a previous path or negative result.
            if (scenario == "paths-session") File.Delete(AppPaths.ResolveDataPathInsideRootOrEmpty(Own));
            Area().SelectedMediaItem = node.Items[2];
            await enter.ExecuteAsync(null);
            try
            {
                Assert.NotSame(first, vm);
                Assert.Same(node.Items[2], vm.SelectedItem);
                var fallback = await playback.NextAsync(Shared);
                await fallback.PresentAsync(vm);
                fallback.AssertCurrent(vm, playback);
                Assert.Equal(1, vm.MainVideoFrameRevision);
            }
            finally { await vm.HardExitBigModeCommand.ExecuteAsync(null); }
            AssertRetired(vm, playback, desktop, tool);
            return;
        }
        if (scenario.StartsWith("early-", StringComparison.Ordinal))
        {
            await enter.ExecuteAsync(null);
            var active = Assert.IsType<BigModeHostView>(desktop.FullScreenContent);
            try
            {
                Assert.Same(node.Items[1], vm.SelectedItem);
                await EarlyReturnAsync(desktop, active, vm, playback, scenario);
            }
            finally { await vm.HardExitBigModeCommand.ExecuteAsync(null); }
            AssertRetired(vm, playback, desktop, tool);
            return;
        }
        settings.RestoreBigModeNavigationOnStartup = scenario != "disabled";
        if (scenario == "disabled")
        {
            settings.BigModeNavigation = new()
            {
                EnteredNodeIds = [node.Id], SelectedIndexHint = 1, SelectedMediaId = node.Items[1].Id
            };
        }
        var bookmark = JsonSerializer.Serialize(settings.BigModeNavigation);
        Area().SelectedMediaItem = node.Items[0];
        BigModeViewModel? failedSession = null;
        if (fail)
        {
            await enter.ExecuteAsync(null);
            var report = Assert.Single(errors.Reports, e => e.Code == "Desktop.BigModeOpenFailed");
            Assert.Equal("Failed to publish host", Assert.IsType<InvalidOperationException>(report.Exception).Message);
            Assert.True(enter.CanExecute(null));
            AssertRetired(vm, playback, desktop, tool);
            failedSession = vm;
            Assert.Same(node.Items[0], Area().SelectedMediaItem);
            Console.WriteLine("Rollback completed");
        }

        Clip? late = null;
        for (var cycle = 1; cycle <= (scenario == "cycles" ? 10 : 1); cycle++)
        {
            Assert.Same(node.Items[0], Area().SelectedMediaItem);
            await enter.ExecuteAsync(null);
            var host = Assert.IsType<BigModeHostView>(desktop.FullScreenContent);
            if (failedSession != null)
            {
                Assert.NotSame(failedSession, vm);
                await failedSession.DisposeAsync();
                var notify = Assert.Single(errors.Notifications, notification => notification != null);
                await notify!().WaitAsync(Timeout);
                Assert.Same(host, desktop.FullScreenContent);
                Assert.Same(vm, host.DataContext);
                Assert.True(TopLevel.GetTopLevel(overlay)!.IsEnabled);
            }
            Assert.True(host.IsAttachedToVisualTree());
            Assert.False(tool.IsVisible);
            Assert.Equal(9, Handlers(desktop.Gamepad, vm));
            Console.WriteLine($"session={number} attached, 9 gamepad handlers, desktop tool hidden");
            if (scenario == "disabled")
            {
                Assert.Null(vm.ThemeContextNode);
                Assert.Null(vm.SelectedItem);
                vm.BackCommand.Execute(null);
                Assert.Same(host, desktop.FullScreenContent);
                Assert.Null(vm.ThemeContextNode);
                Assert.Same(node, vm.SelectedCategory);
                Assert.Null(vm.SelectedItem);
                Assert.Equal(bookmark, JsonSerializer.Serialize(settings.BigModeNavigation));
                Console.WriteLine($"Back at virtual root, bookmark preserved {bookmark}");
                await vm.PlayCurrentCommand.ExecuteAsync(null);
            }

            void Selection(int index)
            {
                Assert.Same(node, vm.ThemeContextNode);
                Assert.Same(node.Items[index], vm.SelectedItem);
                Assert.Same(vm.NavigationEntries[index], vm.SelectedEntry);
                Console.WriteLine($"session={number} category={node.Id} selected={node.Items[index].Id} {node.Items[index].Title}");
            }

            Selection(0);
            var shared = await playback.NextAsync(Shared);
            var starting = cycle % 2 == 0;
            if (!starting) await shared.PresentAsync(vm);
            var moves = 0;
            vm.PropertyChanged += (_, change) =>
            {
                if (change.PropertyName == nameof(vm.SelectedEntryIndex)) moves++;
            };
            await MoveAsync(desktop, vm, controller: cycle % 3 != 0);
            Selection(1);
            Assert.Equal(1, moves);
            Console.WriteLine($"one move, shared preview starting={starting}");
            if (starting) await shared.PresentAsync(vm);
            if (late != null)
            {
                late.DeliverLateFrame();
                await DrainAsync();
                Selection(1);
            }
            shared.AssertCurrent(vm, playback);
            Assert.Equal(1, playback.Starts);
            Assert.Equal(0, playback.Pauses);
            Assert.Equal(1, vm.MainVideoFrameRevision);

            Clip own;
            if (scenario == "reuse-boundaries")
                own = await PlaybackBoundariesAsync(vm, playback, shared);
            else if (scenario.StartsWith("reuse-", StringComparison.Ordinal))
                own = await ReuseSurfaceAsync(vm, playback, shared, scenario, Selection);
            else
            {
                await MoveAsync(desktop, vm, controller: false);
                Selection(2);
                own = await playback.NextAsync(Own);
                Assert.False(shared.Stopped.Task.IsCompleted);
                Assert.False(vm.GetPreviewPresentationState().CanReuseCurrentFrame);
                Assert.Equal(1, vm.MainVideoFrameRevision);
                if (!starting)
                {
                    // Exercise both an already queued notification and a native display
                    // callback arriving after the theme has selected the old entry again.
                    var queued = cycle % 4 == 3;
                    if (queued) own.DeliverLateFrame();
                    vm.SelectedEntry = vm.NavigationEntries[1];
                    Selection(1);
                    if (!queued) own.DeliverLateFrame();
                    await DrainAsync();
                    shared.AssertCurrent(vm, playback);
                    Assert.Equal(1, vm.MainVideoFrameRevision);
                    Assert.True(own.Stopped.Task.IsCompletedSuccessfully);
                    Assert.Equal(2, playback.Starts);
                    vm.SelectedEntry = vm.NavigationEntries[2];
                    Selection(2);
                    own = await playback.NextAsync(Own);
                    Assert.Equal(240, vm.VideoFadeDurationMs);
                    await own.PresentAsync(vm);
                    Assert.False(shared.Stopped.Task.IsCompleted);
                    await shared.Stopped.Task.WaitAsync(Timeout);
                    own.AssertCurrent(vm, playback);
                }
                else Console.WriteLine("Closing before the first Comet frame");
            }

            var timers = Fields(vm).Concat(Fields(host)).OfType<DispatcherTimer>().ToArray();
            Assert.NotEmpty(timers);
            playback.HoldRelease = cycle <= 2;
            var closing = vm.HardExitBigModeCommand.ExecuteAsync(null);
            try
            {
                if (playback.HoldRelease)
                {
                    await playback.Releasing.Task.WaitAsync(Timeout);
                    await DrainAsync();
                    Assert.True(Dispatcher.UIThread.CheckAccess());
                    Assert.False(vm.VideoTeardown.IsCompleted);
                    Assert.False(closing.IsCompleted);
                    var opened = number;
                    await enter.ExecuteAsync(null);
                    Assert.Same(host, desktop.FullScreenContent);
                    Assert.Equal(opened, number);
                    Console.WriteLine("UI dispatched while teardown held, second open ignored");
                }
            }
            finally { playback.AllowRelease.TrySetResult(); }
            await closing.WaitAsync(Timeout);
            AssertRetired(vm, playback, desktop, tool);
            Assert.All(timers, timer => Assert.False(timer.IsEnabled));
            Assert.False(host.IsAttachedToVisualTree());
            Assert.Same(TopLevel.GetTopLevel(overlay), tool.Owner);
            Assert.Same(node, desktop.SelectedNode);
            Assert.Same(node.Items[2], Area().SelectedMediaItem);
            Console.WriteLine($"desktop={node.Id} item={node.Items[2].Id} timers={timers.Length} stopped");
            Area().SelectedMediaItem = node.Items[0];
            Assert.Same(node.Items[0], Area().SelectedMediaItem);
            if (scenario == "disabled")
                Assert.Equal(bookmark, JsonSerializer.Serialize(settings.BigModeNavigation));
            late = own;
        }
    }

    private static async Task<Clip> PlaybackBoundariesAsync(BigModeViewModel vm, Playback output, Clip shared)
    {
        void Observe(string step)
        {
            Console.WriteLine($"TRACE {step} selected={vm.SelectedItem?.Title} generation={vm.Preview.Generation} " +
                $"active={vm.MainVideoActiveSurfaceIndex} revision={vm.MainVideoFrameRevision} " +
                $"visible={vm.IsVideoVisible} starts={output.Starts} playing={vm.MainVideoIsPlaying}");
        }

        output.FailNextPlay = true;
        vm.SelectedEntryIndex = 2;
        var failed = await output.NextAsync(Own);
        await failed.Stopped.Task.WaitAsync(Timeout);
        Observe("play-failed");
        Assert.Equal(1, vm.MainVideoFrameRevision);
        Assert.False(vm.IsVideoVisible);
        vm.SelectedEntryIndex = 1;
        shared.AssertCurrent(vm, output);
        Observe("restored");

        vm.SelectedEntryIndex = 2;
        var delayed = await output.NextAsync(Own);
        await shared.Stopped.Task.WaitAsync(Timeout);
        Observe("timeout");
        Assert.Equal(-1, vm.MainVideoActiveSurfaceIndex);
        Assert.False(delayed.Stopped.Task.IsCompleted);
        Assert.Equal(1, vm.MainVideoFrameRevision);
        await delayed.PresentAsync(vm);
        delayed.AssertCurrent(vm, output);
        Observe("after-timeout");

        await vm.PrepareForThemeSwapAsync();
        Assert.True(delayed.Stopped.Task.IsCompletedSuccessfully);
        Assert.False(vm.MainVideoIsPlaying);
        Observe("swap");
        vm.PreviewFileExistsOverride = _ => false;
        vm.InvalidatePreviewCaches();
        output.NextStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.NotifyViewReady();
        await output.NextStop.Task.WaitAsync(Timeout);
        Assert.False(vm.MainVideoHasContent);
        Assert.False(vm.IsVideoVisible);
        Observe("missing");

        vm.PreviewFileExistsOverride = null;
        vm.InvalidatePreviewCaches();
        vm.NotifyViewReady();
        var replacement = await output.NextAsync(Own);
        await replacement.PresentAsync(vm);
        replacement.AssertCurrent(vm, output);
        Observe("ready");
        return replacement;
    }

    private static async Task<Clip> ReuseSurfaceAsync(BigModeViewModel vm, Playback output, Clip shared,
        string scenario, Action<int> selection)
    {
        var direction = scenario.Contains("-direction-");
        var timeout = scenario.Contains("-timeout-");
        var fade = scenario.EndsWith("-fade", StringComparison.Ordinal);
        vm.VideoFadeDurationMs = fade ? 240 : 0;

        void Select(int index)
        {
            if (direction)
            {
                var key = index == 1 ? Key.Up : Key.Down;
                Assert.True(vm.HandleKeyboardKeyDown(key, KeyModifiers.None));
                Assert.True(vm.HandleKeyboardKeyUp(key));
            }
            else vm.SelectedEntry = vm.NavigationEntries[index];
            selection(index);
        }

        void Observe(string step, Clip clip)
        {
            Console.WriteLine($"TRACE {step} selected={vm.SelectedItem?.Title} video={Path.GetFileName(clip.Path)} " +
                $"generation={vm.Preview.Generation} slot={clip.Index} active={vm.MainVideoActiveSurfaceIndex} " +
                $"revision={vm.MainVideoFrameRevision} visible={vm.IsVideoVisible} starts={output.Starts} " +
                $"stopped={clip.Stopped.Task.IsCompleted} sharedStopped={shared.Stopped.Task.IsCompleted}");
        }

        Observe("B", shared);
        Select(2);
        var first = await output.NextAsync(Own);
        var generation = vm.Preview.Generation;
        Assert.NotEqual(shared.Index, first.Index);
        Observe("C1", first);
        // Capture the callback at the dispatcher boundary before the slot is
        // reused. Calling VideoDisplay after reuse cannot identify its producer.
        output.HoldFrame = true;
        await Task.Run(() => first.Surface.VideoDisplay(IntPtr.Zero, IntPtr.Zero));
        output.HoldFrame = false;
        var (c1, deliver) = output.Captured!.Value;
        Assert.Equal(generation, c1.Generation);
        Assert.Equal(first.Index, c1.Surface);
        Assert.Same(c1, vm.Preview.Starting);
        Select(1);
        await DrainAsync();
        Observe("back", first);
        shared.AssertCurrent(vm, output);
        Assert.True(first.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, vm.MainVideoFrameRevision);

        Select(2);
        var second = await output.NextAsync(Own);
        Assert.Same(first.Surface, second.Surface);
        Assert.NotEqual(generation, vm.Preview.Generation);
        Observe("C2", second);
        void Pending()
        {
            Assert.Equal(3, output.Starts);
            Assert.Equal(shared.Index, vm.MainVideoActiveSurfaceIndex);
            Assert.Equal(1, vm.MainVideoFrameRevision);
            Assert.False(vm.IsVideoVisible);
            Assert.False(second.Stopped.Task.IsCompleted);
            Assert.False(shared.Stopped.Task.IsCompleted);
            Assert.False(vm.GetPreviewPresentationState().CanReuseCurrentFrame);
        }
        Pending();
        if (timeout)
        {
            vm.CompletePreviewTimeout(c1);
            Observe("C1-timeout", second);
            Pending();
        }
        await Dispatcher.UIThread.InvokeAsync(deliver, DispatcherPriority.Background);
        Observe("C1-frame", second);
        Pending();

        await second.PresentAsync(vm);
        Observe("C2-frame", second);
        Assert.Equal(second.Index, vm.MainVideoActiveSurfaceIndex);
        Assert.True(vm.IsVideoVisible);
        Assert.Equal(!fade, shared.Stopped.Task.IsCompletedSuccessfully);
        second.Surface.VideoDisplay(IntPtr.Zero, IntPtr.Zero);
        await DrainAsync();
        Assert.Equal(2, vm.MainVideoFrameRevision);
        await shared.Stopped.Task.WaitAsync(Timeout);
        Observe("C2-duplicate", second);
        second.AssertCurrent(vm, output);
        return second;
    }

    private static async Task SelectAndSettleAsync(BigModeViewModel vm, int index)
    {
        vm.SelectedEntry = vm.NavigationEntries[index];
        await WaitForSelectionAsync(vm);
        Assert.Equal(index, vm.SelectedEntryIndex);
    }

    private static DispatcherTimer PreviewTimer(BigModeViewModel vm) =>
        (DispatcherTimer)typeof(BigModeViewModel).GetField("_previewDebounceTimer",
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;

    private static async Task WaitForSelectionAsync(BigModeViewModel vm)
    {
        var timer = PreviewTimer(vm);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTick(object? sender, EventArgs args) => settled.TrySetResult();
        timer.Tick += OnTick;
        try
        {
            await settled.Task.WaitAsync(Timeout);
            Assert.False(timer.IsEnabled);
        }
        finally { timer.Tick -= OnTick; }
    }

    private static async Task EarlyReturnAsync(MainWindowViewModel desktop, BigModeHostView host,
        BigModeViewModel vm, Playback output, string scenario)
    {
        var shared = await output.NextAsync(Shared);
        await shared.PresentAsync(vm);
        var video = host.GetVisualDescendants().OfType<CrossfadeVideoSurfaceControl>()
            .Single(control => ReferenceEquals(control.SurfaceA, vm.MainVideoSurfaceA));
        var slot = video.GetVisualAncestors().OfType<Border>().First(border => border.Name == "VideoSlot");
        Assert.True(video.IsEffectivelyVisible && slot.IsVisible);
        var generation = vm.Preview.Generation;
        var list = scenario == "early-prism" ? host.GetVisualDescendants().OfType<ListBox>()
            .Single(control => control.Classes.Contains("prism-carousel")) : null;

        async Task Select(int index)
        {
            if (list != null)
                list.SetCurrentValue(ListBox.SelectedItemProperty, vm.NavigationEntries[index]);
            else if (scenario == "early-direct")
                vm.SelectedEntry = vm.NavigationEntries[index];
            else
                await MoveAsync(desktop, vm, controller: scenario == "early-controller", back: index == 1);

            Assert.Same(vm.NavigationEntries[index], vm.SelectedEntry);
            Console.WriteLine($"selected={vm.SelectedItem?.Title} generation={vm.Preview.Generation} " +
                $"visible={vm.IsVideoVisible} slot={slot.IsVisible} element={video.IsEffectivelyVisible}");
        }

        // The VM subscribed first. Observe the actual one-shot evaluation, including
        // its settled path check, instead of guessing when a start should be absent.
        var timer = PreviewTimer(vm);
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnTick(object? sender, EventArgs args) => settled.TrySetResult();
        timer.Tick += OnTick;
        try
        {
            await Select(2);
            Assert.False(vm.IsVideoVisible);
            await Select(1);
            Assert.False(settled.Task.IsCompleted);
            // Direction release resumes B synchronously and consumes the pending timer.
            if (scenario is "early-keyboard" or "early-controller")
                Assert.Equal(1, output.Resumes);
            else
                await settled.Task.WaitAsync(Timeout);
        }
        finally { timer.Tick -= OnTick; }
        await DrainAsync();
        Console.WriteLine($"settled={vm.SelectedItem?.Title} generation={vm.Preview.Generation} " +
            $"starts={output.Starts} revision={vm.MainVideoFrameRevision} visible={vm.IsVideoVisible} " +
            $"slot={slot.IsVisible} element={video.IsEffectivelyVisible} tones={string.Join(",", output.Tones)}");
        Assert.False(timer.IsEnabled);
        Assert.True(vm.MainVideoHasContent);
        Assert.Equal(1, vm.SelectedEntryIndex);
        Assert.Equal(generation, vm.Preview.Generation);
        Assert.Equal(1, output.Starts);
        Assert.Equal(1, vm.MainVideoFrameRevision);
        Assert.Equal([440], output.Tones);
        Assert.False(shared.Stopped.Task.IsCompleted);
        Assert.True(vm.IsVideoVisible && video.IsEffectivelyVisible && slot.IsVisible);
        shared.AssertCurrent(vm, output);

        await Select(2);
        var own = await output.NextAsync(Own);
        await own.PresentAsync(vm);
        await shared.Stopped.Task.WaitAsync(Timeout);
        Assert.Equal(2, output.Starts);
        Assert.Equal(2, vm.MainVideoFrameRevision);
        Assert.True(video.IsEffectivelyVisible && slot.IsVisible);
        own.AssertCurrent(vm, output);
    }

    private static async Task MoveAsync(MainWindowViewModel desktop, BigModeViewModel vm, bool controller, bool back = false)
    {
        var key = back ? Key.Up : Key.Down;
        Console.WriteLine($"{(controller ? "SDL D-pad" : "Keyboard")} {key}");
        if (controller)
        {
            foreach (var pressed in new[] { true, false })
                desktop.Gamepad.ProcessEvent(new Event { Cbutton = new ControllerButtonEvent
                {
                    Type = (uint)(pressed ? EventType.Controllerbuttondown : EventType.Controllerbuttonup),
                    Which = 42, Button = (byte)(back ? GameControllerButton.DpadUp : GameControllerButton.DpadDown)
                } });
        }
        else
        {
            Assert.True(vm.HandleKeyboardKeyDown(key, KeyModifiers.None));
            vm.HandleKeyboardKeyUp(key);
        }
        await DrainAsync();
    }

    private static async Task DrainAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    // Observe subscriptions and timers without changing the state under test.
    private static IEnumerable<object?> Fields(object owner) => owner.GetType()
        .GetFields(BindingFlags.Instance | BindingFlags.NonPublic).Select(field => field.GetValue(owner));

    private static int Handlers(object source, BigModeViewModel vm) => Fields(source).OfType<Delegate>()
        .SelectMany(handler => handler.GetInvocationList()).Count(handler => ReferenceEquals(handler.Target, vm));

    private static void AssertRetired(BigModeViewModel vm, Playback playback, MainWindowViewModel desktop, Window tool)
    {
        Assert.True(vm.VideoTeardown.IsCompletedSuccessfully);
        Assert.True(vm.VideoTeardownSucceeded);
        Assert.Equal(0, Handlers(desktop.Gamepad, vm));
        Assert.All(new[] { vm.MainVideoSurfaceA, vm.MainVideoSurfaceB }, surface =>
        {
            Assert.Null(typeof(LibVlcVideoSurface).GetField(nameof(surface.FrameReady),
                BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(surface));
            Assert.Equal(IntPtr.Zero, surface.GetCurrentFrame());
        });
        Assert.Equal([0, 1, 2], playback.Released.Order());
        Assert.Empty(playback.Tones);
        Assert.Null(desktop.FullScreenContent);
        Assert.True(tool.IsVisible);
        Console.WriteLine("Teardown complete, no session handlers, desktop window restored");
    }

    private sealed class Playback(int session) : IBigModePreviewOutput
    {
        private readonly Channel<Clip> _starts = Channel.CreateUnbounded<Clip>();
        private readonly Clip?[] _active = new Clip?[3];
        internal readonly TaskCompletionSource Releasing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource AllowRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<int> Released = [];
        internal bool HoldRelease;
        internal int Starts;
        internal int Pauses;
        internal readonly List<(int Index, int Volume)> VolumeWrites = [];
        internal int Resumes;
        internal bool FailNextPlay;
        internal bool HoldFrame;
        internal (PreviewStart Start, Action Present)? Captured;
        internal TaskCompletionSource? NextStop;
        internal IEnumerable<int> Tones => _active.OfType<Clip>().Where(c => !c.Paused && c.Volume > 0).Select(c => c.Tone);

        public void SetVolume(int index, int volume)
        {
            Assert.DoesNotContain(index, Released);
            var active = Assert.IsType<Clip>(_active[index]);
            VolumeWrites.Add((index, volume));
            active.Volume = volume;
            if (volume == 100 && ++active.VolumeRaises == 3)
                active.BothRetries.TrySetResult();
            Console.WriteLine($"session={session} volume={volume} slot={index} video={active.Path}");
        }

        public void PostFrame(PreviewStart start, Action present)
        {
            if (HoldFrame) Captured = (start, present);
            else Dispatcher.UIThread.Post(present, DispatcherPriority.Background);
        }

        public bool Play(int index, string path, LibVlcVideoSurface surface)
        {
            var clip = new Clip(index, path, surface);
            clip.PrepareFrame();
            Console.WriteLine($"session={session} play={++Starts} slot={index} video={path} simulatedHz={clip.Tone}");
            _active[index] = clip;
            var fail = FailNextPlay;
            FailNextPlay = false;
            return _starts.Writer.TryWrite(clip) && !fail;
        }

        internal async Task<Clip> NextAsync(string expected)
        {
            var clip = await _starts.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.EndsWith(expected, clip.Path);
            Assert.Equal(expected == Shared ? 440 : 880, clip.Tone);
            return clip;
        }

        public void Pause(int index)
        {
            Pauses++;
            Console.WriteLine($"session={session} pause={index}");
            if (_active[index] is { } clip) clip.Paused = true;
        }

        public bool Resume(int index)
        {
            if (_active[index] is not { } clip) return false;
            Resumes++;
            Console.WriteLine($"session={session} resume={index}");
            clip.Paused = false;
            return true;
        }

        public PreviewRelease Release(int index, bool dispose) => new(() =>
        {
            if (dispose && HoldRelease && Releasing.TrySetResult())
                AllowRelease.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            Console.WriteLine($"session={session} stop={index} video={_active[index]?.Path} dispose={dispose}");
            _active[index]?.Stopped.TrySetResult();
            _active[index] = null;
            if (dispose) Released.Add(index);
            NextStop?.TrySetResult();
        });
    }

    private sealed class Clip(int index, string path, LibVlcVideoSurface surface)
    {
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Index => index;
        internal LibVlcVideoSurface Surface => surface;
        internal string Path => path;
        internal int Tone { get; } = int.Parse(File.ReadAllText(path));
        internal bool Paused;
        internal int Volume = 100;
        internal int VolumeRaises;
        internal readonly TaskCompletionSource BothRetries = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int Pixel => Tone == 440 ? 0x0080ff : 0xff8000;

        internal void PrepareFrame()
        {
            var chroma = Marshal.AllocHGlobal(4);
            try
            {
                IntPtr opaque = IntPtr.Zero;
                uint width = 16, height = 16, pitch = 0, lines = 0;
                Assert.Equal(1U, surface.VideoFormat(ref opaque, chroma, ref width, ref height, ref pitch, ref lines));
                Marshal.WriteInt32(surface.GetCurrentFrame(), Pixel);
            }
            finally { Marshal.FreeHGlobal(chroma); }
        }

        internal async Task PresentAsync(BigModeViewModel vm)
        {
            var before = vm.MainVideoFrameRevision;
            surface.VideoDisplay(IntPtr.Zero, IntPtr.Zero);
            await DrainAsync();
            Assert.Equal(before + 1, vm.MainVideoFrameRevision);
            Console.WriteLine($"first frame={path} slot={index} pixel={Pixel:X6}");
        }

        internal void DeliverLateFrame()
        {
            Console.WriteLine($"late frame={path} slot={index}");
            surface.VideoDisplay(IntPtr.Zero, IntPtr.Zero);
        }

        internal void AssertCurrent(BigModeViewModel vm, Playback playback)
        {
            Assert.Equal(index, vm.MainVideoActiveSurfaceIndex);
            Assert.True(vm.IsVideoVisible);
            Assert.True(vm.GetPreviewPresentationState().CanReuseCurrentFrame);
            Assert.False(Stopped.Task.IsCompleted);
            Assert.Equal(Pixel, Marshal.ReadInt32(surface.GetCurrentFrame()));
            Assert.Equal([Tone], playback.Tones);
            Console.WriteLine($"current={path} pixel={Pixel:X6} simulatedHz={Tone} revision={vm.MainVideoFrameRevision}");
        }
    }
}
