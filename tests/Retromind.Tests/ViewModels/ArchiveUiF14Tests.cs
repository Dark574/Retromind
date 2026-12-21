using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Interactivity;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class ArchiveUiF14Tests
{
    [Fact]
    public async Task F14_ClearSearchUpdatesTwoWayBindingAndKeepsReservedSpace()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var model = new SearchModel();
            var box = new ArchiveSearchBox();
            box.Bind(TextBox.TextProperty, new Binding(nameof(SearchModel.Text)) { Source = model, Mode = BindingMode.TwoWay });
            var slot = Assert.IsType<Grid>(box.InnerRightContent);
            var button = Assert.IsType<Button>(Assert.Single(slot.Children));
            Assert.False(button.IsVisible);
            Assert.Equal(30, slot.Width);
            Assert.Equal(28, slot.Height);
            model.Text = new string('x', 500);
            Assert.Equal(model.Text, box.Text);
            Assert.True(button.IsVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(string.IsNullOrEmpty(box.Text));
            Assert.True(string.IsNullOrEmpty(model.Text));
            Assert.False(button.IsVisible);
            Assert.Equal(30, slot.Width);
            Assert.Equal(28, slot.Height);
        });
    }

    [Theory]
    [InlineData(GogInstallComponentState.Applied, DownloadState.Completed, DownloadReason.None, 10, false)]
    [InlineData(GogInstallComponentState.Skipped, DownloadState.Completed, DownloadReason.GogInstallationLimited, 9, true)]
    [InlineData(GogInstallComponentState.AppliedPendingSave, DownloadState.RepairRequired, DownloadReason.SavePending, 9, true)]
    [InlineData(GogInstallComponentState.Failed, DownloadState.RepairRequired, DownloadReason.GogInstallationPartial, 9, true)]
    [InlineData(GogInstallComponentState.Failed, DownloadState.Completed, DownloadReason.None, 9, true)]
    public void F14_ComponentRowsReflectConfirmedCompletion(object lastValue, object stateValue,
        object reasonValue, int installed, bool issues)
    {
        var last = (GogInstallComponentState)lastValue;
        var state = (DownloadState)stateValue;
        var reason = (DownloadReason)reasonValue;
        var digest = new string('A', 64);
        var main = new GogPreparedInstallComponent("11", "windows", digest, digest, State: GogInstallComponentState.Applied);
        var dlcs = Enumerable.Range(1, 9).Select(i => main with
        {
            Product = (100 + i).ToString(), Parent = main.Product, Title = "DLC " + i,
            State = i == 9 ? last : GogInstallComponentState.Applied,
            Problem = i == 9 && last == GogInstallComponentState.Failed ? GogInstallProblem.Installer : GogInstallProblem.None
        }).ToArray();
        var plan = new GogPreparedInstallPlan(2, main, dlcs, digest, digest);
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, digest,
            false, false, false, state, reason, Platform: "windows", StoreGameId: "11", PayloadRevision: digest, GogPlan: plan);
        var row = new DownloadManagerViewModel.Entry(job, "Game", new(0, null));
        Assert.Equal(string.Format(System.Globalization.CultureInfo.CurrentCulture,
            Strings.ResourceManager.GetString("Downloads.Gog.ComponentsInstalled", Strings.Culture)!, installed, 10), row.Components);
        Assert.Equal(issues, row.ComponentIssues != null);
        if (issues)
        {
            Assert.Contains("DLC 9", row.ComponentIssues!);
            Assert.DoesNotContain("DLC 8", row.ComponentIssues!);
            Assert.NotEqual(Strings.ResourceManager.GetString("Downloads.State.Completed", Strings.Culture), row.Status);
            if (reason is DownloadReason.SavePending or DownloadReason.GogInstallationPartial or DownloadReason.GogInstallationLimited)
                Assert.Null(row.Reason);
        }
        else
            Assert.Null(row.ComponentIssues);
    }

    [Fact]
    public async Task F14_LibraryContextDoesNotFollowQueueSelection()
    {
        using var root = new TemporaryDirectory();
        var library = new MediaItem { Id = "library", Title = "Dwarf Fortress" };
        var job = new DownloadJob(Guid.NewGuid(), "other", DownloadStore.Gog, DownloadKind.Update, "",
            false, false, false, DownloadState.Completed, Platform: "windows", StoreGameId: "11");
        var path = root.GetPath("downloads.json");
        using (var queue = new DownloadQueueStore(path))
        {
            queue.Load();
            queue.Save([job], isPaused: true);
        }
        var manager = new DownloadManagerService(path, new RecordingErrorService(), TimeProvider.System);
        manager.Start(new DownloadSettings(), (_, _) => throw new InvalidOperationException("No download expected."));
        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                MediaItem? changed = null;
                using var model = new DownloadManagerViewModel(manager, _ => "Return to Castle Wolfenstein",
                    library, () => DownloadStore.Gog, _ => false, (game, value) => { if (value) changed = game; },
                    _ => Task.FromResult(false));
                Assert.Equal(job.Id, model.Selected!.Job.Id);
                Assert.Contains(library.Title, model.SelectedGameTitle!);
                model.Excluded = true;
                Assert.Same(library, changed);
                model.Selected = null;
                Assert.Contains(library.Title, model.SelectedGameTitle!);
            });
        }
        finally { await manager.StopAsync(); manager.Release(); }
    }

    [Fact]
    public void F14_ActiveAndAffectedComponentsStayVisibleInTheirOwnRow()
    {
        var digest = new string('B', 64);
        var main = new GogPreparedInstallComponent("11", "linux", digest, digest, State: GogInstallComponentState.Applied);
        var next = main with { Product = "12", Parent = "11", Title = "Cursed Sands", State = GogInstallComponentState.Started };
        var other = main with { Product = "13", Parent = "11", Title = "German Voice Pack", State = GogInstallComponentState.Ready };
        var plan = new GogPreparedInstallPlan(2, main, [next, other], digest, digest);
        var job = new DownloadJob(Guid.NewGuid(), "game", DownloadStore.Gog, DownloadKind.Update, digest,
            false, false, false, DownloadState.Installing, Platform: "linux", StoreGameId: "11", GogPlan: plan);
        var row = new DownloadManagerViewModel.Entry(job, "Game", new(0, null));
        Assert.Contains("Cursed Sands", row.CurrentComponent!);
        Assert.Null(row.ComponentIssues);
        row.Refresh(job with
        {
            State = DownloadState.RepairRequired,
            GogPlan = plan with
            {
                Dlcs = [next with { State = GogInstallComponentState.Failed, Problem = GogInstallProblem.Installer },
                    other with { State = GogInstallComponentState.Blocked, Problem = GogInstallProblem.Prerequisite }]
            }
        }, new(0, null));
        Assert.Contains("Cursed Sands", row.ComponentIssues!);
        Assert.Contains("German Voice Pack", row.ComponentIssues!);
        Assert.True(row.HasComponentIssueDetails);
        Assert.Null(row.CurrentComponent);
    }

    private sealed class SearchModel : ViewModelBase
    {
        private string? _text = "";
        public string? Text { get => _text; set => SetProperty(ref _text, value); }
    }
}
