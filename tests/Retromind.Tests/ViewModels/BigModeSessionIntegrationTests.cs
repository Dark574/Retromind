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
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;
using Silk.NET.SDL;
using Xunit.Abstractions;
using Window = Avalonia.Controls.Window;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeSessionIntegrationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private const string Shared = "Library/category.mp4";
    private const string Own = "Library/Arcade/Video/Comet__12345678_Video_01.mp4";

    // Keep the application lifetime, SDL monitor and portable data root local to this
    // process. All ten cycles share one desktop, dispatcher and gamepad service.
    [Theory]
    [InlineData("cycles")]
    [InlineData("disabled")]
    [InlineData("rollback")]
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
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([new MediaNode("Arcade")
        {
            VideoFallbackEnabled = true, ThemePath = ThemeDiscovery.DefaultThemePath,
            Assets = [new MediaAsset { Type = AssetType.Video, RelativePath = Shared }],
            Items = [new MediaItem("Atlas"), new MediaItem("Borealis"),
                new MediaItem("Comet") { Id = "12345678-0000-4000-8000-000000000003", Assets = [new MediaAsset { Type = AssetType.Video, RelativePath = Own }] }]
        }]));
        var settings = new AppSettings
        {
            RestoreBigModeNavigationOnStartup = true, EnableBigModeHomeScreen = false,
            RootBigModeThemePath = ThemeDiscovery.DefaultThemePath
        };
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SettingsService());
        App.ConfigureServices(services);
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddSingleton<IErrorService>(new RecordingErrorService());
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
                await ExerciseAsync(desktop, settings, overlay, tool, scenario);
            }
            finally
            {
                await desktop.PrepareAndFlushForCloseAsync();
                await desktop.CleanupAsync();
            }
        });
        return 0;
    }

    private static async Task ExerciseAsync(MainWindowViewModel desktop, AppSettings settings, Border overlay,
        Window tool, string scenario)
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
        if (fail)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => enter.ExecuteAsync(null));
            Assert.Equal("Failed to publish host", error.Message);
            AssertRetired(vm, playback, desktop, tool);
            Assert.Same(node.Items[0], Area().SelectedMediaItem);
            Console.WriteLine("Rollback completed");
        }

        Clip? late = null;
        for (var cycle = 1; cycle <= (scenario == "cycles" ? 10 : 1); cycle++)
        {
            Assert.Same(node.Items[0], Area().SelectedMediaItem);
            await enter.ExecuteAsync(null);
            var host = Assert.IsType<BigModeHostView>(desktop.FullScreenContent);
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

            await MoveAsync(desktop, vm, controller: false);
            Selection(2);
            var own = await playback.NextAsync(Own);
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

    private static async Task MoveAsync(MainWindowViewModel desktop, BigModeViewModel vm, bool controller)
    {
        Console.WriteLine(controller ? "SDL D-pad down" : "Keyboard down");
        if (controller)
        {
            foreach (var pressed in new[] { true, false })
                desktop.Gamepad.ProcessEvent(new Event { Cbutton = new ControllerButtonEvent
                {
                    Type = (uint)(pressed ? EventType.Controllerbuttondown : EventType.Controllerbuttonup),
                    Which = 42, Button = (byte)GameControllerButton.DpadDown
                } });
        }
        else
        {
            Assert.True(vm.HandleKeyboardKeyDown(Key.Down, KeyModifiers.None));
            vm.HandleKeyboardKeyUp(Key.Down);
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
        internal IEnumerable<int> Tones => _active.OfType<Clip>().Where(c => !c.Paused).Select(c => c.Tone);

        public bool Play(int index, string path, LibVlcVideoSurface surface)
        {
            var clip = new Clip(index, path, surface);
            clip.PrepareFrame();
            Console.WriteLine($"session={session} play={++Starts} slot={index} video={path} simulatedHz={clip.Tone}");
            _active[index] = clip;
            return _starts.Writer.TryWrite(clip);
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
            Console.WriteLine($"session={session} resume={index}");
            clip.Paused = false;
            return true;
        }

        public void Stop(int index, bool dispose)
        {
            if (dispose && HoldRelease && Releasing.TrySetResult())
                AllowRelease.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            Console.WriteLine($"session={session} stop={index} video={_active[index]?.Path} dispose={dispose}");
            _active[index]?.Stopped.TrySetResult();
            _active[index] = null;
            if (dispose) Released.Add(index);
        }
    }

    private sealed class Clip(int index, string path, LibVlcVideoSurface surface)
    {
        internal readonly TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string Path => path;
        internal int Tone { get; } = int.Parse(File.ReadAllText(path));
        internal bool Paused;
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
