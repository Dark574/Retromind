using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Services.RetroAchievements;
using Retromind.Services.SteamAchievements;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeConstructionTests(ITestOutputHelper log)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task RepeatedFailure_DoesNotRetainSessionInput()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var settings = new AppSettings();
            using var pad = new GamepadService(settings, loadSdl: false);
            var foreign = 0;
            pad.OnSystemMenu += () => foreign++;

            int Count() => Handlers(pad).Count(handler => handler.Target is BigModeViewModel);
            var counts = new List<int> { Count() };
            var good = Create(pad, settings, Roots());
            counts.Add(Count());
            await good.DisposeAsync();
            counts.Add(Count());
            var invalid = Roots();
            invalid[0].Items[1].Id = invalid[0].Items[0].Id;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var output = new Output();
                Assert.Throws<ArgumentException>(() => Create(pad, settings, invalid, output));
                counts.Add(Count());
                await Task.WhenAll(output.Released.Select(signal => signal.Task)).WaitAsync(Timeout);
                Assert.Equal([0, 1, 2], output.Calls.Order());
            }

            log.WriteLine("before, active, closed, failures 1-3: " + string.Join(", ", counts));
            Assert.Equal([0, 9, 0, 0, 0, 0], counts);
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var next = Create(pad, settings, Roots());
                try
                {
                    Assert.Equal(9, Count());
                    var actions = 0;
                    next.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(next.IsSystemMenuOpen)) actions++;
                    };
                    SendMenu(pad);
                    await DrainAsync();
                    Assert.True(next.IsSystemMenuOpen);
                    Assert.Equal(1, actions);
                    Assert.Equal(attempt, foreign);
                }
                finally { await next.DisposeAsync(); }
                Assert.Equal(0, Count());
                log.WriteLine($"retry {attempt}: one menu action, one foreign callback, remaining={Count()}");
            }
        }).WaitAsync(Timeout);
    }

    [Fact]
    public void Observer_UnsubscribesIfEnumerationFailsDuringConstructionOrRebind()
    {
        var roots = new FailingRoots { Fail = true };
        var calls = 0;
        Assert.Throws<InvalidOperationException>(() => new BigModeLibraryObserver(roots, () => calls++));
        roots.Notify();
        log.WriteLine($"Callbacks after failed construction: {calls}");
        Assert.Equal(0, calls);
        roots.Fail = false;
        using var observer = new BigModeLibraryObserver(roots, () => calls++);
        roots.Fail = true;
        Assert.Throws<InvalidOperationException>(observer.Rebind);
        roots.Notify();
        Assert.Equal(0, calls);
        roots.Fail = false;
        observer.Rebind();
        roots.Notify();
        Assert.Equal(1, calls);
    }

    private static void SendMenu(GamepadService pad) =>
        ((Action)typeof(GamepadService).GetField(nameof(GamepadService.OnSystemMenu),
            BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pad)!)();

    private static async Task DrainAsync() =>
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);

    private static bool WatchesSort(BigModeViewModel vm) =>
        typeof(MediaSortHelper).GetField(nameof(MediaSortHelper.TitleSortRuleChanged),
            BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) is Delegate changed &&
        changed.GetInvocationList().Any(handler => ReferenceEquals(handler.Target, vm));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SurfaceSetupFailure_OnlyReleasesAcquiredChannels(int failAt)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseTheme(root);
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var settings = new AppSettings();
            using var pad = new GamepadService(settings, loadSdl: false);
            var output = new Output { FailAt = failAt };
            BigModeViewModel? failed = null;
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                Session(settings).OpenAsync((_, own) => Create(pad, settings, Roots(), output, vm =>
                {
                    own(vm);
                    failed = vm;
                })));
            Assert.Same(output.Failure, error);
            Assert.NotNull(failed);
            Assert.True(failed.VideoTeardown.IsCompletedSuccessfully);
            Assert.True(failed.VideoTeardownSucceeded);
            Assert.Throws<ObjectDisposedException>(failed.RetroAchievementsProgress.EnsureAchievementBadgesLoaded);
            await failed.DisposeAsync();
            Assert.Equal(Enumerable.Range(0, failAt), output.Calls.Order());
            Assert.DoesNotContain(Handlers(pad), handler => handler.Target is BigModeViewModel);
        }).WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(nameof(BigModeViewModel.NavigationEntries))]
    [InlineData(nameof(BigModeViewModel.SupportsHome))]
    public async Task NavigationFailure_DetachesSubscriptionsAndInvalidatesQueuedInput(string failAt)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseTheme(root);
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var settings = new AppSettings();
            using var pad = new GamepadService(settings, loadSdl: false);
            var roots = Roots();
            var session = Session(settings);
            var output = new Output { ThrowOnRelease = true };
            BigModeViewModel? failed = null;
            var failure = new InvalidOperationException("navigation failure");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.OpenAsync((_, own) => Create(pad, settings, roots, output, vm =>
                {
                    own(vm);
                    failed = vm;
                    vm.PropertyChanged += (_, change) =>
                    {
                        if (change.PropertyName != failAt) return;
                        Assert.True(WatchesSort(vm));
                        Assert.Equal(9, Handlers(pad).Count(d => d.Target == vm));
                        SendMenu(pad);
                        throw failure;
                    };
                })));

            Assert.Same(failure, error);
            Assert.NotNull(failed);
            Assert.Throws<ObjectDisposedException>(failed.RetroAchievementsProgress.EnsureAchievementBadgesLoaded);
            Assert.False(WatchesSort(failed));
            Assert.DoesNotContain(Handlers(pad), d => d.Target == failed);
            Assert.True(failed.VideoTeardown.IsCompletedSuccessfully);
            Assert.False(failed.VideoTeardownSucceeded);
            var changes = 0;
            failed.PropertyChanged += (_, _) => changes++;
            var rule = MediaSortHelper.IgnoreLeadingArticlesInTitleSort;
            try
            {
                MediaSortHelper.SetIgnoreLeadingArticlesInTitleSort(!rule);
                roots[0].Name = "changed";
                roots[0].Items.Add(new MediaItem("another"));
                roots.Add(new MediaNode("another"));
                await DrainAsync();
                Assert.False(failed.IsSystemMenuOpen);
                Assert.Equal(0, changes);
                Assert.Single(failed.NavigationEntries);
            }
            finally { MediaSortHelper.SetIgnoreLeadingArticlesInTitleSort(rule); }
            await failed.DisposeAsync();
            Assert.Equal([0, 1, 2], output.Calls.Order());
        }).WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOpening_ShutdownJoinsReleaseBeforeRestoringOrClosingWindows(bool cancel)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseTheme(root);
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            var tool = new Window { Width = 400, Height = 300 };
            tool.Show(windows.Owner);
            var shown = 0;
            tool.Opened += (_, _) => shown++;
            var settings = new AppSettings();
            using var pad = new GamepadService(settings, loadSdl: false);
            var session = Session(settings, windows.Owner);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var output = new Output { Hold = release.Task };
            var invalid = Roots();
            invalid[0].Items[1].Id = invalid[0].Items[0].Id;
            var reports = new List<(Exception Error, bool ShowDesktop)>();
            var opening = session.OpenAsync((_, own) => Create(pad, settings, invalid, output, own),
                onFailure: (error, showDesktop) => reports.Add((error, showDesktop)));
            Task waiting;
            try
            {
                await output.Releasing.Task.WaitAsync(Timeout);
                Assert.Null(session.Content);
                Assert.False(tool.IsVisible);
                Assert.False(opening.IsCompleted);
                Assert.DoesNotContain(Handlers(pad), handler => handler.Target is BigModeViewModel);
                await session.OpenAsync(_ => throw new InvalidOperationException("Overlapping session"));
                waiting = cancel ? session.PrepareForShutdown() : session.ShutdownAsync();
                await DrainAsync();
                Assert.False(waiting.IsCompleted);
            }
            finally { release.TrySetResult(); }
            await Task.WhenAll(opening, waiting).WaitAsync(Timeout);
            Assert.Equal(0, shown);
            Assert.False(tool.IsVisible);
            Assert.Equal([0, 1, 2], output.Calls.Order());
            if (cancel)
            {
                Assert.Empty(reports);
                session.ResumeAfterCancelledShutdown();
                Assert.True(tool.IsVisible);
                Assert.Same(windows.Owner, tool.Owner);
                Assert.Equal(1, shown);
                await session.OpenAsync((_, own) => Create(pad, settings, Roots(), new Output(), own));
                Assert.NotNull(session.ActiveViewModel);
                await session.ActiveViewModel.HardExitBigModeCommand.ExecuteAsync(null);
                Assert.True(tool.IsVisible);
            }
            else
            {
                Assert.Null(tool.PlatformImpl);
                await session.OpenAsync(_ => throw new InvalidOperationException("Reopened during shutdown"));
            }
            var report = Assert.Single(reports);
            Assert.IsType<ArgumentException>(report.Error);
            Assert.Equal(cancel, report.ShowDesktop);
            Assert.Null(session.Content);
        }).WaitAsync(Timeout + Timeout);
    }

    private static DesktopBigModeSession Session(AppSettings settings, Window? owner = null) =>
        new(settings, () => owner, _ => throw new InvalidOperationException(), () => Task.FromResult(true));

    private static EnvironmentVariableScope UseTheme(TemporaryDirectory root)
    {
        root.CreateFile(Path.Combine("Themes", ThemeDiscovery.DefaultThemePath),
            """<Border xmlns="https://github.com/avaloniaui" />""");
        return new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
    }

    private sealed class FailingRoots : IReadOnlyList<MediaNode>, INotifyCollectionChanged
    {
        public event NotifyCollectionChangedEventHandler? CollectionChanged;
        internal bool Fail;
        internal void Notify() => CollectionChanged?.Invoke(this, new(NotifyCollectionChangedAction.Reset));
        public int Count => 0;
        public MediaNode this[int index] => throw new IndexOutOfRangeException();
        public IEnumerator<MediaNode> GetEnumerator() => Fail
            ? throw new InvalidOperationException("Failed to enumerate roots")
            : Enumerable.Empty<MediaNode>().GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static IEnumerable<Delegate> Handlers(GamepadService pad) =>
        typeof(GamepadService).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Select(field => field.GetValue(pad)).OfType<Delegate>().SelectMany(d => d.GetInvocationList());

    private static ObservableCollection<MediaNode> Roots() =>
        [new MediaNode("root") { Items = [new MediaItem("x"), new MediaItem("y")] }];

    internal static BigModeViewModel Create(GamepadService pad, AppSettings settings, ObservableCollection<MediaNode> roots,
        Output? output = null, Action<BigModeViewModel>? own = null, bool startOnHome = false) =>
        new(output ?? new Output(), roots, settings, new Theme(new Border(), new ThemeSounds(), AppContext.BaseDirectory,
            primaryVideoEnabled: false, secondaryVideoEnabled: false, supportsHome: startOnHome), new SoundEffectService(), pad,
            Stub<IRetroAchievementsProgressService>(), Stub<IRetroAchievementsBadgeService>(),
            Stub<ISteamAchievementsProgressService>(), new RecordingErrorService(), false, startOnHome, null, null, own);

    private static T Stub<T>() where T : class => DispatchProxy.Create<T, UnexpectedCall>();

    public class UnexpectedCall : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            throw new InvalidOperationException(method?.Name);
    }

    internal sealed class Output : IBigModePreviewOutput
    {
        internal int FailAt = -1;
        internal bool ThrowOnRelease;
        internal Task? Hold;
        internal readonly TaskCompletionSource Releasing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource[] Released = Enumerable.Range(0, 3)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        internal readonly List<int> Calls = [];
        internal readonly InvalidOperationException Failure = new("Surface creation failed");

        public LibVlcVideoSurface CreateSurface(int index, Action<ErrorReport> report) =>
            index == FailAt ? throw Failure : new LibVlcVideoSurface(report, index);

        public bool Play(int index, string path, LibVlcVideoSurface surface) => false;
        public void SetVolume(int index, int volume) { }
        public void Pause(int index) { }
        public bool Resume(int index) => false;
        public void PostFrame(PreviewStart start, Action present) { }
        public PreviewRelease Release(int index, bool dispose)
        {
            if (!dispose) return new(() => { });
            Calls.Add(index);
            Releasing.TrySetResult();
            if (Hold != null && !Hold.Wait(Timeout)) throw new TimeoutException();
            if (ThrowOnRelease && index == 2) throw new IOException("Synthetic release failure");
            return new(() => Released[index].TrySetResult());
        }
    }
}
