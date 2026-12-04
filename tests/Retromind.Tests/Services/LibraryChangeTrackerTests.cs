using System.Collections.ObjectModel;
using Retromind.Models;
using Retromind.Services;

namespace Retromind.Tests.Services;

public sealed class LibraryChangeTrackerTests
{
    [Fact]
    public async Task FailedAutosaveRetriesTheCurrentVersionWithoutAnotherEdit()
    {
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;
        var roots = new ObservableCollection<MediaNode>();
        var tracker = new LibraryChangeTracker(new MediaDataService(), (_, _) => { }, null, null, null,
            () => Interlocked.Increment(ref attempts) == 1
                ? Task.FromException(new IOException("Temporary write failure"))
                : Task.CompletedTask);
        tracker.Initialize(roots);
        tracker.SaveFailed += _ => failed.TrySetResult();
        tracker.SaveSucceeded += () => saved.TrySetResult();
        try
        {
            roots.Add(new MediaNode("Save me"));
            await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(tracker.IsDirty);
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(7));
            Assert.Equal(2, attempts);
            Assert.False(tracker.IsDirty);
        }
        finally
        {
            tracker.StopTracking();
        }
    }

    [Fact]
    public void AddingRootNode_MarksLibraryDirty()
    {
        var roots = new ObservableCollection<MediaNode>();
        var tracker = CreateTracker();
        tracker.Initialize(roots);

        roots.Add(new MediaNode("Root"));

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    [Fact]
    public void AddingMediaItem_MarksLibraryDirty()
    {
        var node = new MediaNode("Games");
        var roots = new ObservableCollection<MediaNode> { node };
        var tracker = CreateTracker();
        tracker.Initialize(roots);

        node.Items.Add(new MediaItem("Game"));

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    [Fact]
    public void AddingChildNode_MarksLibraryDirty()
    {
        var node = new MediaNode("Root");
        var roots = new ObservableCollection<MediaNode> { node };
        var tracker = CreateTracker();
        tracker.Initialize(roots);

        node.Children.Add(new MediaNode("Child"));

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    [Fact]
    public void ClearingItems_UntracksRemovedItems()
    {
        var removedItem = new MediaItem("Game");
        var node = new MediaNode("Games");
        node.Items.Add(removedItem);
        var roots = new ObservableCollection<MediaNode> { node };
        var tracker = CreateTracker();
        tracker.Initialize(roots);

        node.Items.Clear();
        var versionAfterClear = tracker.DirtyVersion;
        removedItem.IsFavorite = true;

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, versionAfterClear);
        Assert.Equal(versionAfterClear, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    [Fact]
    public void ClearingChildren_UntracksRemovedSubtree()
    {
        var child = new MediaNode("Child");
        var root = new MediaNode("Root");
        root.Children.Add(child);
        var roots = new ObservableCollection<MediaNode> { root };
        var tracker = CreateTracker();
        tracker.Initialize(roots);

        root.Children.Clear();
        var versionAfterClear = tracker.DirtyVersion;
        child.Items.Add(new MediaItem("Detached game"));

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, versionAfterClear);
        Assert.Equal(versionAfterClear, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    [Fact]
    public async Task NewChangeDuringSave_RemainsDirtyAfterOlderSaveCompletes()
    {
        var saveStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirstSaveToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCount = 0;
        var roots = new ObservableCollection<MediaNode>();
        var tracker = new LibraryChangeTracker(
            new MediaDataService(),
            (_, _) => { },
            onStructureChanged: null,
            onItemProtectionChanged: null,
            onBeforeSaveMigration: null,
            saveOperationOverride: async () =>
            {
                if (Interlocked.Increment(ref saveCount) != 1)
                    return;

                saveStarted.TrySetResult();
                await allowFirstSaveToFinish.Task;
            });
        tracker.Initialize(roots);

        roots.Add(new MediaNode("First"));
        var firstSave = tracker.SaveIfDirtyAsync(force: false);
        await saveStarted.Task;

        roots.Add(new MediaNode("Second"));
        allowFirstSaveToFinish.TrySetResult();
        await firstSave;

        Assert.True(tracker.IsDirty);
        Assert.Equal(2, tracker.DirtyVersion);
        Assert.Equal(1, saveCount);
        tracker.StopTracking();
    }

    [Fact]
    public async Task FailedSave_RetainsDirtyState()
    {
        var roots = new ObservableCollection<MediaNode>();
        var tracker = new LibraryChangeTracker(
            new MediaDataService(),
            (_, _) => { },
            onStructureChanged: null,
            onItemProtectionChanged: null,
            onBeforeSaveMigration: null,
            saveOperationOverride: () => Task.FromException(new IOException("Test save failure")));
        tracker.Initialize(roots);
        roots.Add(new MediaNode("Unsaved"));

        await Assert.ThrowsAsync<IOException>(() => tracker.SaveIfDirtyAsync(force: false));

        Assert.True(tracker.IsDirty);
        Assert.Equal(1, tracker.DirtyVersion);
        tracker.StopTracking();
    }

    private static LibraryChangeTracker CreateTracker()
        => new(new MediaDataService(), (_, _) => { });
}
