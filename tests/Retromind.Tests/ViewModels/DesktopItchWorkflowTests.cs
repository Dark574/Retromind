using System.Collections.ObjectModel;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class DesktopItchWorkflowTests
{
    [Fact]
    public void ImportTargetResolvesTheDisplayedCategoryById()
    {
        var sameName = new MediaNode("PC Games");
        var target = new MediaNode("PC Games");
        var parent = new MediaNode("Games") { Children = [target] };
        var projection = new MediaNode(target.Name) { Id = target.Id };
        var roots = new ObservableCollection<MediaNode> { sameName, parent };
        var workspace = new DesktopStoreWorkspace(
            new AppSettings(),
            GetWindow: () => null,
            GetStorageProvider: () => null,
            GetRootItems: () => roots,
            GetMultiSelectionActive: () => false,
            GetOperationInProgress: () => false,
            SetOperationInProgress: _ => { },
            FindParentNode: _ => null,
            FindInheritedEmulator: _ => null,
            SaveLibraryAsync: () => Task.FromResult(true),
            MarkLibraryDirty: () => { },
            MarkLibraryDirtyAndSaveSoon: () => { },
            RefreshActions: () => { },
            RefreshItemAsync: _ => Task.CompletedTask,
            PublishImportAsync: (_, _) => Task.CompletedTask);
        var workflow = new DesktopItchWorkflow(workspace, null, null, null!, null!);

        Assert.Same(target, workflow.ResolveImportTarget(projection));
        Assert.Same(target, workflow.ResolveImportTarget(target));

        parent.Children.Remove(target);
        Assert.Null(workflow.ResolveImportTarget(projection));
    }
}
