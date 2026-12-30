using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class ArchiveLayoutF28CTests
{
    [Fact]
    public async Task F28C_HistoryAndRecoveryActionsRemainReachableInNarrowQueue()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var digest = new string('A', 64);
        var completed = new DownloadJob(Guid.NewGuid(), "completed", DownloadStore.Gog, DownloadKind.Update, "",
            false, false, false, DownloadState.Completed);
        var main = new GogPreparedInstallComponent("11", "windows", digest, digest, State: GogInstallComponentState.Applied);
        var recovery = new DownloadJob(Guid.NewGuid(), "recovery", DownloadStore.Gog, DownloadKind.Update, digest,
            false, false, false, DownloadState.RepairRequired, DownloadReason.GogInstallationPartial, true,
            "windows", PayloadRevision: digest,
            GogPlan: new GogPreparedInstallPlan(2, main,
                [main with { Product = "12", Parent = "11", State = GogInstallComponentState.Failed, Problem = GogInstallProblem.Installer }],
                digest, digest));
        var path = root.GetPath("queue.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([completed], isPaused: true);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new DownloadSettings(), (_, _) => throw new InvalidOperationException("No transfer expected."));
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                using var windows = new ManagedTestWindows(_ => { });
                windows.AttachRetromindTheme();
                using var model = new DownloadManagerViewModel(manager, _ => "Game",
                    new MediaItem { Title = new string('W', 110) }, () => DownloadStore.Gog,
                    _ => false, (_, _) => { }, _ => Task.FromResult(true));
                var view = new DownloadManagerView { DataContext = model };
                view.Show();
                LayoutAt(view, 850, 550);
                var remove = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Command, model.Remove));
                var cancel = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Command, model.Cancel));
                var list = view.GetVisualDescendants().OfType<ListBox>().Single();
                Assert.True(remove.IsEffectivelyEnabled);
                Assert.True(remove.Focusable && remove.IsTabStop);
                Assert.False(cancel.IsEffectivelyEnabled);
                AssertReachable(view, remove);
                LayoutAt(view, 700, 380);
                AssertReachable(view, remove);
                var before = Bounds(view, remove);
                var entry = new DownloadManagerViewModel.Entry(recovery, "Game family", new(0, null));
                model.Entries.Add(entry);
                model.Selected = entry;
                const string error = "The requested recovery decision cannot be completed. Review the archived source and retry.";
                typeof(DownloadManagerViewModel).GetProperty(nameof(model.LocalDecisionError))!.SetValue(model, error);
                LayoutAt(view, 700, 380);
                Assert.True(model.HasGogRecoveryActions);
                Assert.Contains(view.GetVisualDescendants().OfType<Button>(), button =>
                    ReferenceEquals(button.Command, model.GogLocalRetry) && button.IsEffectivelyVisible && button.Focusable);
                var message = view.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == error);
                AssertReachable(view, message);
                var recoveryViewport = message.FindAncestorOfType<ScrollViewer>()!;
                Assert.False(recoveryViewport.AllowAutoHide);
                Assert.True(Bounds(view, message).Bottom <= Bounds(view, recoveryViewport).Bottom + 1);
                Assert.True(list.Bounds.Height >= remove.Bounds.Height * 2);
                Assert.Equal(before, Bounds(view, remove));
                model.Selected = model.Entries.First();
                model.Entries.Remove(entry);
                LayoutAt(view, 850, 550);
                AssertReachable(view, remove);
                ((IInvokeProvider)new ButtonAutomationPeer(remove)).Invoke();
                await (model.Remove.ExecutionTask ?? Task.CompletedTask);
                Assert.DoesNotContain(manager.Snapshot(), row => row.Job.Id == completed.Id);
                view.Close();
            });
        }
        finally
        {
            await manager.StopAsync();
            manager.Release();
        }
    }

    internal static void LayoutAt(Window view, double width, double height)
    {
        view.Width = width;
        view.Height = height;
        view.UpdateLayout();
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
    }

    internal static Rect Bounds(Window view, Control control) =>
        new(control.TranslatePoint(default, view) ?? throw new InvalidOperationException("Control outside view"), control.Bounds.Size);

    internal static void AssertReachable(Window view, Control control)
    {
        var rect = Bounds(view, control);
        Assert.True(control.IsEffectivelyVisible && rect.Width > 0 && rect.Height > 0);
        Assert.True(rect.X >= -1 && rect.Y >= -1 && rect.Right <= view.Bounds.Width + 1 &&
            rect.Bottom <= view.Bounds.Height + 1, $"{control} outside window: {rect}, {view.Bounds}");
    }
}

public sealed partial class DesktopGogQueuedInstallationTests
{
    [Fact]
    public async Task F28C_ParentalLockStaysOutsideTreeInEveryState()
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var denied = new DeniedFamilyRequests();
        using var http = new HttpClient(denied);
        var settings = new AppSettings { EnableAutomaticMetadataBackups = false };
        var library = new MediaDataService();
        var first = new MediaNode("Very long synthetic category name · Unicode Ω and nested categories");
        first.Children.Add(new MediaNode("Child"));
        first.IsExpanded = true;
        await library.SaveJsonAsync(library.Serialize([first]));
        using var provider = await CreateServicesAsync(root, settings, http, new RecordingErrorService(), authenticated: false);
        MainWindowViewModel? vm = null;
        ManagedTestWindows? windows = null;
        MainWindow? view = null;
        try
        {
            await UiThreadHelper.InvokeAsync(async () =>
            {
                windows = new ManagedTestWindows(window =>
                {
                    if (window is PasswordPromptView { DataContext: PasswordPromptViewModel prompt })
                    {
                        prompt.Password = "synthetic-password";
                        prompt.ConfirmPassword = prompt.Password;
                        prompt.OkCommand.Execute(window);
                    }
                });
                var app = windows.AttachRetromindTheme();
                vm = provider.GetRequiredService<MainWindowViewModel>();
                view = new MainWindow { DataContext = vm, WindowState = WindowState.Normal };
                Assert.IsAssignableFrom<IClassicDesktopStyleApplicationLifetime>(app.ApplicationLifetime).MainWindow = view;
                await vm.LoadData();
                view.Show();
                ArchiveLayoutF28CTests.LayoutAt(view, 1200, 800);
                var tree = view.FindControl<TreeView>("Tree")!;
                var lockButton = view.GetVisualDescendants().OfType<Button>().Single(b => ReferenceEquals(b.Command, vm.ToggleParentalLockCommand));
                foreach (var width in new[] { 250d, 100d, 400d })
                {
                    vm.TreePaneWidth = new GridLength(width);
                    ArchiveLayoutF28CTests.LayoutAt(view, 1200, 800);
                    AssertLockLocation();
                }
                vm.TreePaneWidth = new GridLength(250);
                await vm.ToggleParentalLockCommand.ExecuteAsync(null);
                Assert.True(vm.HasParentalPassword && vm.IsParentalFilterActive);
                ArchiveLayoutF28CTests.LayoutAt(view, 1200, 800);
                AssertLockLocation();
                await vm.ToggleParentalLockCommand.ExecuteAsync(null);
                Assert.False(vm.IsParentalFilterActive);
                ArchiveLayoutF28CTests.LayoutAt(view, 1200, 800);
                AssertLockLocation();

                void AssertLockLocation()
                {
                    ArchiveLayoutF28CTests.AssertReachable(view, lockButton);
                    Assert.False(ArchiveLayoutF28CTests.Bounds(view, lockButton).Intersects(ArchiveLayoutF28CTests.Bounds(view, tree)));
                    Assert.Equal(vm.ParentalLockButtonText, AutomationProperties.GetName(lockButton));
                    Assert.Equal(vm.ParentalLockToolTip, ToolTip.GetTip(lockButton));
                    Assert.True(lockButton.Focusable && lockButton.IsTabStop);
                }
            });
            Assert.Equal(0, denied.Count);
        }
        finally
        {
            if (vm != null)
            {
                await UiThreadHelper.InvokeAsync(vm.PrepareAndFlushForCloseAsync);
                await vm.CleanupAsync();
            }
            if (windows != null)
                await UiThreadHelper.InvokeAsync(() => { if (view != null) view.DataContext = null; windows.Dispose(); });
        }
    }
}
