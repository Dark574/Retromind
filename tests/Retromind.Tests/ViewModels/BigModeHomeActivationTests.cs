using System.Collections.ObjectModel;
using System.Reflection;
using Avalonia.Input;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;
using Direction = Retromind.Services.GamepadService.GamepadDirection;

namespace Retromind.Tests.ViewModels;

public sealed class BigModeHomeActivationTests(ITestOutputHelper log)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static Task OnUi(Func<Task> test)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(test).WaitAsync(Timeout);
    }

    private static ObservableCollection<MediaNode> Library() =>
        [new("A") { Items = [new("Alpha")] }, new("B") { Items = [new("Bravo")] }];

    private static AppSettings Settings() => new() { EnableBigModeHomeScreen = true };

    private static async Task<BigModeHomeSectionViewModel> DrillInto(BigModeViewModel vm, MediaNode target)
    {
        Assert.True(vm.IsHomeActive);
        var row = vm.HomeSections.Single(s => s.IsLibraryNavigation);
        row.SelectedEntry = row.Entries.Single(e => e.IsLibraryChild && ReferenceEquals(e.Node, target));
        await vm.PlayCurrentCommand.ExecuteAsync(null);
        Assert.True(vm.SelectedHomeEntry?.IsLibraryCurrent);
        Assert.Same(target, vm.SelectedHomeEntry?.Node);
        Assert.Null(vm.CurrentNode);
        return row;
    }

    // Record actual location changes, including transient visits hidden by Home or Search.
    private sealed class Trace
    {
        private readonly BigModeViewModel _vm;
        private readonly BigModeNavigationSession _session;
        private readonly List<MediaNode?> _visits = [];
        internal readonly List<MediaItem> Plays = [];

        internal Trace(BigModeViewModel vm, BigModeNavigationSession session)
        {
            _vm = vm;
            _session = session;
            Assert.Equal(0, session.Depth);
            var previous = session.Current.OpenedNode;
            session.Changed += (_, _) =>
            {
                if (!ReferenceEquals(previous, session.Current.OpenedNode))
                    _visits.Add(previous = session.Current.OpenedNode);
            };
            vm.RequestPlay += item => { Plays.Add(item); return Task.CompletedTask; };
        }

        internal void Check(ITestOutputHelper output, string step, BigModeInputContext context,
            MediaNode? expected, int plays = 0)
        {
            var node = _session.Current.OpenedNode;
            var home = _vm.SelectedHomeEntry;
            var visible = _vm.IsHomeActive
                ? home?.IsLibraryBack == true ? "Back" : home?.Title
                : _vm.SelectedEntry?.Title;
            if (_vm.Search is { } search)
                visible = $"Search({search.FocusArea},{search.SelectedResult?.Title ?? "-"})/{visible}";
            output.WriteLine($"state {step} home={_vm.IsHomeActive} search={_vm.IsSearchOpen} context={_vm.InputContext} " +
                $"node={node?.Name ?? "root"} vm={_vm.CurrentNode?.Name ?? "root"} depth={_session.Depth} " +
                $"selection={visible ?? "-"} visits={string.Join(",", _visits.Select(n => n?.Name ?? "root"))} play={Plays.Count}");
            Assert.Equal(plays, Plays.Count);
            Assert.Equal(context, _vm.InputContext);
            Assert.Equal(context is BigModeInputContext.Home or BigModeInputContext.Search, _vm.IsHomeActive);
            Assert.Equal(context == BigModeInputContext.Search, _vm.IsSearchOpen);
            Assert.Same(expected, node);
            Assert.Same(expected, _vm.CurrentNode);
            Assert.Equal(expected == null ? 0 : 1, _session.Depth);
            if (expected == null) Assert.Empty(_visits);
            else
            {
                Assert.Same(expected, Assert.Single(_visits));
                Assert.Same(expected.Items[0], _vm.SelectedItem);
            }
        }
    }

    public static IEnumerable<object[]> HomeCases()
    {
        foreach (var action in new[] { "none", "search", "pointer", "second_node" })
            for (var i = 1; i <= 3; i++)
                yield return [action, i];
    }

    [Theory]
    [MemberData(nameof(HomeCases))]
    public Task OnlyTheCurrentHomeRequestMayOpenANode(string action, int repeat) => OnUi(async () =>
    {
        var roots = Library();
        using var f = new BigModeNavigationFixture(roots, home: true, settings: Settings());
        var vm = f.Vm;
        await vm.ToggleHomeCommand.ExecuteAsync(null);
        var row = await DrillInto(vm, roots[0]);
        var trace = new Trace(vm, f.Session);
        if (action == "second_node")
            OnHomeExit(vm, () => Assert.True(f.Session.TryOpenNode(new(BigModeNavigationEntryKind.Node, roots[1].Id))));

        var pending = vm.PlayCurrentCommand.ExecuteAsync(null);
        Assert.False(pending.IsCompleted);
        if (action == "search") Assert.True(vm.OpenSearch());
        if (action == "pointer") row.SelectedEntry = row.Entries.Single(e => e.IsLibraryBack);
        await pending;
        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Background);

        var step = $"{action}-{repeat}";
        switch (action)
        {
            case "search":
                trace.Check(log, step, BigModeInputContext.Search, null);
                Assert.Same(roots[0], vm.SelectedHomeEntry?.Node);
                break;
            case "pointer":
                trace.Check(log, step, BigModeInputContext.Home, null);
                Assert.True(vm.SelectedHomeEntry?.IsLibraryBack);
                Assert.Same(row.SelectedEntry, vm.SelectedHomeEntry);
                break;
            default:
                var expected = roots[action == "none" ? 0 : 1];
                trace.Check(log, step, BigModeInputContext.Library, expected);
                vm.BackCommand.Execute(null);
                Assert.Equal(0, f.Session.Depth);
                Assert.Same(expected, vm.SelectedCategory);
                break;
        }
    });

    private static void OnHomeExit(BigModeViewModel vm, Action action)
    {
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BigModeViewModel.IsHomeActive) && !vm.IsHomeActive)
                action();
        };
    }

    [Theory]
    [InlineData("search_roundtrip")]
    [InlineData("keyboard")]
    [InlineData("controller")]
    [InlineData("controller_page")]
    [InlineData("controller_search")]
    [InlineData("restore_binding")]
    [InlineData("focus")]
    [InlineData("toggle")]
    [InlineData("new_node")]
    public Task NewerInputWhileHomeIsActiveOwnsTheTransition(string input) => OnUi(async () =>
    {
        var roots = Library();
        using var f = new BigModeNavigationFixture(roots, home: true, settings: Settings(), startOnHome: true);
        var vm = f.Vm;
        var row = await DrillInto(vm, roots[0]);
        var trace = new Trace(vm, f.Session);
        var pending = vm.PlayCurrentCommand.ExecuteAsync(null);
        Assert.False(pending.IsCompleted);
        switch (input)
        {
            case "search_roundtrip":
                Assert.True(vm.OpenSearch());
                Assert.True(vm.CloseSearch());
                break;
            case "keyboard":
                Assert.True(vm.HandleKeyboardKeyDown(Key.Left, 0));
                vm.HandleKeyboardKeyUp(Key.Left);
                break;
            case "controller":
                f.Call("OnGamepadDirectionStateChanged", Direction.Left, true);
                f.Call("OnGamepadDirectionStateChanged", Direction.Left, false);
                Assert.True(vm.SelectedHomeEntry?.IsLibraryCurrent);
                break;
            case "controller_page":
                f.Call("OnGamepadPageStateChanged", 1, true);
                f.Call("OnGamepadPageStateChanged", 1, false);
                break;
            case "controller_search":
                f.Call("OnGamepadSearch");
                Assert.False(vm.IsSearchOpen);
                break;
            case "restore_binding":
                f.Session.Changed += (_, _) =>
                {
                    if (vm.IsHomeActive) row.SelectedEntry = row.Entries.Single(e => e.IsLibraryBack);
                };
                break;
            case "focus":
                vm.NotifyWindowFocusChanged(false);
                vm.NotifyWindowFocusChanged(true);
                break;
            case "toggle":
                await vm.ToggleHomeCommand.ExecuteAsync(null);
                break;
            case "new_node":
                row.SelectedEntry = row.Entries.Single(e => e.IsLibraryBack);
                await vm.PlayCurrentCommand.ExecuteAsync(null);
                await DrillInto(vm, roots[1]);
                await vm.PlayCurrentCommand.ExecuteAsync(null);
                break;
        }
        await pending;
        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Background);
        var context = input switch
        {
            "toggle" or "new_node" => BigModeInputContext.Library,
            "controller_search" => BigModeInputContext.Search,
            _ => BigModeInputContext.Home
        };
        trace.Check(log, input, context, input == "new_node" ? roots[1] : null);
        if (input is "keyboard" or "controller" or "controller_page" or "restore_binding")
            Assert.True(vm.SelectedHomeEntry?.IsLibraryBack);
    });

    [Theory]
    [InlineData("binding")]
    [InlineData("controller")]
    [InlineData("search_roundtrip")]
    [InlineData("flush")]
    public Task LibraryInputAfterRestoreSupersedesHome(string input) => OnUi(async () =>
    {
        var roots = Library();
        using var f = new BigModeNavigationFixture(roots, home: true, settings: Settings(), startOnHome: true);
        var vm = f.Vm;
        await DrillInto(vm, roots[0]);
        var trace = new Trace(vm, f.Session);
        OnHomeExit(vm, () =>
        {
            switch (input)
            {
                case "binding":
                    vm.SelectedEntry = vm.NavigationEntries[1];
                    break;
                case "controller":
                    f.Call("OnGamepadDirectionStateChanged", Direction.Right, true);
                    f.Call("OnGamepadDirectionStateChanged", Direction.Right, false);
                    break;
                case "search_roundtrip":
                    Assert.True(vm.OpenSearch());
                    Assert.True(vm.CloseSearch());
                    break;
                case "flush":
                    // The pending edit is coalesced. Its refresh synchronously changes selection.
                    roots[1].Items.Add(new("Extra"));
                    f.Session.Changed += SelectB;
                    break;
            }
        });
        void SelectB(object? sender, EventArgs e)
        {
            f.Session.Changed -= SelectB;
            Assert.True(f.Session.TrySelect(1));
        }

        await vm.PlayCurrentCommand.ExecuteAsync(null);
        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Background);
        trace.Check(log, $"late-{input}", BigModeInputContext.Library, null);
        Assert.Same(roots[input == "search_roundtrip" ? 0 : 1], vm.SelectedCategory);
    });

    [Theory]
    [InlineData("removed")]
    [InlineData("replaced")]
    [InlineData("changed_id")]
    [InlineData("protected")]
    public Task PendingTargetMustStillBeTheSameVisibleNode(string change) => OnUi(async () =>
    {
        var roots = Library();
        var original = roots[0];
        using var f = new BigModeNavigationFixture(roots, home: true, settings: Settings(), startOnHome: true);
        var vm = f.Vm;
        await DrillInto(vm, original);
        var trace = new Trace(vm, f.Session);
        var pending = vm.PlayCurrentCommand.ExecuteAsync(null);
        Assert.False(pending.IsCompleted);
        switch (change)
        {
            case "removed": roots.RemoveAt(0); break;
            case "replaced": roots[0] = new("Replacement") { Id = original.Id }; break;
            case "changed_id": original.Id = "new-id"; break;
            case "protected": original.Items[0].IsProtected = true; vm.SetParentalFilterActive(true); break;
        }
        // Exercise the already refreshed index, too, not just a pending dirty flag.
        f.Call("FlushNavigationChanges");
        await pending;
        trace.Check(log, change, vm.IsHomeActive ? BigModeInputContext.Home : BigModeInputContext.Library, null);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplicitSearchResultStillRevealsOrLaunchesExactlyOnce(bool launch) => OnUi(async () =>
    {
        var roots = Library();
        using var f = new BigModeNavigationFixture(roots, home: true, settings: Settings(), startOnHome: true);
        var vm = f.Vm;
        await DrillInto(vm, roots[0]);
        var trace = new Trace(vm, f.Session);
        Assert.True(vm.OpenSearch());
        vm.Search!.SearchText = "Bravo";
        await vm.Search.PendingSearch;
        trace.Check(log, $"result-before-{launch}", BigModeInputContext.Search, null);
        Assert.True(await vm.ActivateSearchResultAsync(launch));
        trace.Check(log, $"result-after-{launch}", BigModeInputContext.Library, roots[1], launch ? 1 : 0);
        if (launch) Assert.Same(roots[1].Items[0], Assert.Single(trace.Plays));
    });

    [Theory]
    [InlineData("release")]
    [InlineData("search")]
    [InlineData("reopen")]
    public Task ConstructedSessionHonorsHomeAndDisposal(string action) => OnUi(async () =>
    {
        var settings = Settings();
        var roots = Library();
        using var pad = new GamepadService(settings, loadSdl: false);
        BigModeViewModel Create() => BigModeConstructionTests.Create(pad, settings, roots, startOnHome: true);
        static Trace Observe(BigModeViewModel vm) => new(vm, (BigModeNavigationSession)typeof(BigModeViewModel)
            .GetField("_navigation", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!);

        var first = Create();
        try
        {
            await DrillInto(first, roots[0]);
            var trace = Observe(first);
            Assert.True(first.HandleKeyboardKeyDown(Key.Enter, 0));
            var pending = first.PlayCurrentCommand.ExecutionTask!;
            Assert.False(pending.IsCompleted);
            first.HandleKeyboardKeyUp(Key.Enter);
            if (action == "search") Assert.True(first.OpenSearch());
            if (action == "reopen")
            {
                first.Dispose();
                var next = Create();
                try
                {
                    await DrillInto(next, roots[1]);
                    var current = Observe(next);
                    await Task.WhenAll(pending, next.PlayCurrentCommand.ExecuteAsync(null), first.VideoTeardown);
                    current.Check(log, "reopened", BigModeInputContext.Library, roots[1]);
                    trace.Check(log, "disposed", BigModeInputContext.Home, null);
                }
                finally { await next.DisposeAsync(); }
                return;
            }

            await pending;
            if (action == "search") trace.Check(log, "constructed-search", BigModeInputContext.Search, null);
            else
            {
                trace.Check(log, "release", BigModeInputContext.Library, roots[0]);
                first.BackCommand.Execute(null);
                Assert.Null(first.CurrentNode);
                Assert.Same(roots[0], first.SelectedCategory);
            }
        }
        finally { await first.DisposeAsync(); }
    });
}
