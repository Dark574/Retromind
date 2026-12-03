using System.Collections.ObjectModel;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopStoreOperationTests
{
    [Fact]
    public void TwoStoreWorkflowsCannotHoldTheDesktopOperationGuard()
    {
        var busy = false;
        var workspace = Workspace([], () => busy, value => busy = value);
        var gog = new Workflow(workspace);
        var epic = new Workflow(workspace);

        using (var operation = gog.Start())
        {
            Assert.NotNull(operation);
            Assert.True(gog.HasForegroundOperation);
            Assert.Null(epic.Start());
        }

        using var epicOperation = epic.Start();
        Assert.NotNull(epicOperation);
        Assert.Null(gog.Start());
    }

    [Fact]
    public async Task RescansWhenLibraryChangesAfterSnapshot()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        var target = temp.CreateDirectory("game");
        var item = new MediaItem("Selected");
        var node = new MediaNode { Items = [item] };
        var version = 0;
        var workspace = Workspace([node], () => false, _ => { }, () =>
        {
            if (version != 0)
                return version;
            // Capture has completed. Publish a new reference before the worker's result is accepted.
            node.Items.Add(new MediaItem("Other")
            {
                Files = [new MediaFileRef { Path = Path.Combine(target, "other.exe") }]
            });
            version = 1;
            return 0;
        });

        Assert.True(await new Workflow(workspace).IsShared(target, item));
    }

    private static DesktopStoreWorkspace Workspace(ObservableCollection<MediaNode> roots, Func<bool> get,
        Action<bool> set, Func<int>? version = null) =>
        new(new AppSettings(), () => null, () => null, () => roots, () => false,
            get, set, _ => null, _ => null, () => Task.FromResult(true),
            () => { }, () => { }, () => { }, _ => Task.CompletedTask, (_, _) => Task.CompletedTask, version);

    private sealed class Workflow(DesktopStoreWorkspace workspace) : DesktopStoreWorkflow(workspace)
    {
        internal IDisposable? Start() => TryBeginStoreOperation();
        internal Task<bool> IsShared(string path, MediaItem item) => IsInstallDirectoryUsedByAnotherItemAsync(path, item);
    }
}
