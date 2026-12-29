using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reflection;
using System.Runtime.CompilerServices;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Drop = Retromind.ViewModels.MainWindowViewModel.NodeDropPosition;

namespace Retromind.Tests.ViewModels;

public sealed class NodeAssetMoveIntegrationTests
{
    [Fact]
    public async Task Rename_SaveUpdatesNodeAndItemAssetsAndKeepsExistingUiFlow()
    {
        using var state = new State();
        var item = new MediaItem("Game");
        state.Source.Items.Add(item);
        var nodeAsset = state.AddAsset(state.Source, "Logo", "Node_Logo_01.png");
        var itemAsset = state.AddAsset(item, "Cover", "Game_Cover_01.png");
        var originalNodeLogo = nodeAsset.AbsolutePath;
        var originalItemCover = itemAsset.AbsolutePath;
        var vm = state.Editor();
        vm.Name = "Renamed";
        bool? closed = null;
        vm.RequestClose += value => closed = value;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(closed);
        Assert.Equal("Renamed", state.Source.Name);
        Assert.Equal("Library/Renamed/Logo/Node_Logo_01.png", nodeAsset.RelativePath);
        Assert.Equal("Library/Renamed/Cover/Game_Cover_01.png", itemAsset.RelativePath);
        Assert.True(File.Exists(nodeAsset.AbsolutePath));
        Assert.True(File.Exists(itemAsset.AbsolutePath));
        Assert.True(File.Exists(originalNodeLogo));
        Assert.True(File.Exists(originalItemCover));
        Assert.Equal(2, vm.LastNodeAssetOperation!.OriginalAssets.Count);
        Assert.Empty(state.Errors.Reports);
    }

    [Fact]
    public async Task Rename_InvalidTreeReturnsFailureBeforeImportOrFileChanges()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var vm = state.Editor();
        vm.Name = "Renamed";
        state.Source.Children.Add(state.Source);
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Old", state.Source.Name);
        Assert.StartsWith("Library/Old/", asset.RelativePath);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.False(string.IsNullOrWhiteSpace(vm.SaveErrorMessage));
        var report = Assert.Single(state.Errors.Reports);
        Assert.Equal("NodeAssets.TraversalFailed", report.Code);
        Assert.Equal(ErrorSeverity.Error, report.Severity);
    }

    [Fact]
    public async Task Rename_PathFailureAfterMoveReturnsExistingErrorAndRollsBack()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var vm = state.Editor();
        vm.Name = "Renamed";
        vm.AssetFileOperations = new NodeAssetFileOperations { AfterFilesMoved = () => throw new IOException("Fixture failure") };
        bool? closed = null;
        vm.RequestClose += value => closed = value;
        await vm.SaveCommand.ExecuteAsync(null);
        Assert.Null(closed);
        Assert.Equal("Old", state.Source.Name);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.StartsWith("Library/Old/", asset.RelativePath);
        Assert.False(vm.IsSaving);
        Assert.Equal("NodeAssets.PathUpdateFailed", Assert.Single(state.Errors.Reports).Code);
    }

    [Fact]
    public async Task Rename_IncompleteRollbackDoesNotLetEditorCleanupDeleteImportedRecoveryFile()
    {
        using var state = new State();
        var incoming = state.Temp.CreateFile("incoming.png", "new logo");
        var vm = state.Editor();
        vm.NodeLogoPath = await vm.ImportNodeAssetAsync(incoming, AssetType.Logo);
        vm.Name = "Renamed";
        string? retained = null;
        vm.AssetFileOperations = new NodeAssetFileOperations
        {
            MoveFile = (source, target) =>
            {
                File.Move(source, target);
                if (target.Contains("/Renamed/")) retained = target;
            },
            DeleteFile = _ => throw new IOException("Fixture rollback blocked"),
            AfterFilesMoved = () => throw new IOException("Fixture publication blocked")
        };

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.NotNull(retained);
        Assert.Equal("new logo", File.ReadAllText(retained));
        Assert.False(vm.LastNodeAssetOperation!.RollbackComplete);
        Assert.NotNull(vm.LastNodeAssetOperation.RecoveryManifest);
        Assert.False(vm.SaveCommand.CanExecute(null));
        Assert.Contains(vm.LastNodeAssetOperation.RecoveryManifest!, vm.SaveErrorMessage);
        Assert.Equal(["NodeAssets.PathUpdateFailed", "NodeAssets.RollbackIncomplete"], state.Errors.Reports.Select(report => report.Code));
        Assert.All(state.Errors.Notifications, Assert.Null);
    }

    [Theory]
    [InlineData(false, true, Drop.Before, false)]
    [InlineData(false, false, Drop.After, false)]
    [InlineData(false, true, Drop.After, true)]
    [InlineData(false, false, Drop.Before, true)]
    [InlineData(true, true, Drop.Before, false)]
    [InlineData(true, false, Drop.After, false)]
    [InlineData(true, true, Drop.After, true)]
    [InlineData(true, false, Drop.Before, true)]
    public async Task Move_AdjacentSiblingsOnlyPublishAnActualChange(bool nested, bool dragA, Drop position, bool changes)
    {
        using var state = new State();
        var a = state.Source;
        var b = state.Target;
        a.Name = "A";
        b.Name = "B";
        a.IsExpanded = false;
        b.IsExpanded = true;
        var parent = new MediaNode("Parent") { IsExpanded = true };
        if (nested)
        {
            state.Roots.Clear();
            parent.Children.Add(a);
            parent.Children.Add(b);
            state.Roots.Add(parent);
        }
        var third = new MediaNode("Third");
        state.Roots.Add(third);
        var siblings = nested ? parent.Children : state.Roots;
        var source = dragA ? a : b;
        var target = dragA ? b : a;
        var vm = state.Main(third);
        var file = state.Temp.CreateFile($"Library/{(nested ? "Parent/" : "")}{source.Name}/Logo/logo.png", "original");
        var asset = new MediaAsset { Type = AssetType.Logo, RelativePath = NodeAssetFolderHelper.RelativeLocation(file) };
        source.Assets.Add(asset);
        var changesSeen = new List<NotifyCollectionChangedEventArgs>();
        siblings.CollectionChanged += (_, change) => changesSeen.Add(change);
        var selections = new List<MediaNode?>();
        var confirmations = 0;
        var saves = 0;
        var fileSteps = 0;
        vm.NodeAssetFileOperations = new NodeAssetFileOperations
        {
            StageSource = (_, _, _) => fileSteps++,
            MoveFile = (_, _) => fileSteps++,
            DeleteFile = _ => fileSteps++,
            DeleteDirectory = _ => fileSteps++,
            AfterFilesMoved = () => fileSteps++
        };

        var tracker = new LibraryChangeTracker(new MediaDataService(), (_, _) => { });
        tracker.Initialize(state.Roots);
        bool result;
        try
        {
            result = await vm.TryMoveNodeAsync(source, target, position,
                _ => { confirmations++; return Task.FromResult(true); }, selections.Add,
                () => { saves++; return Task.FromResult(true); });
            Assert.Equal(changes, tracker.IsDirty);
        }
        finally
        {
            tracker.StopTracking();
        }

        Assert.Equal(changes, result);
        Assert.Equal(changes ? new[] { b, a } : [a, b], siblings.Take(2));
        Assert.Equal(nested ? new[] { parent, third } : [siblings[0], siblings[1], third], state.Roots);
        Assert.Equal(nested ? 2 : 3, siblings.Count);
        if (changes)
        {
            Assert.Collection(changesSeen,
                removed => { Assert.Equal(NotifyCollectionChangedAction.Remove, removed.Action); Assert.Same(source, removed.OldItems![0]); },
                added => { Assert.Equal(NotifyCollectionChangedAction.Add, added.Action); Assert.Same(source, added.NewItems![0]); });
            Assert.Same(source, Assert.Single(selections));
        }
        else
        {
            Assert.Empty(changesSeen);
            Assert.Empty(selections);
            Assert.Same(third, vm.SelectedNode);
        }
        Assert.False(a.IsExpanded);
        Assert.True(b.IsExpanded);
        Assert.True(parent.IsExpanded);
        Assert.Equal((0, 0, 0), (confirmations, saves, fileSteps));
        Assert.Null(vm.LastNodeAssetOperation);
        Assert.Equal(file, asset.AbsolutePath);
        Assert.Equal("original", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(Drop.Inside, false)]
    [InlineData(Drop.Before, false)]
    [InlineData(Drop.After, false)]
    [InlineData(Drop.Before, true)]
    [InlineData(Drop.After, true)]
    public async Task Move_ChangesParentAndReloadsAtTheRequestedPosition(Drop position, bool toRoot)
    {
        using var state = new State();
        var parent = new MediaNode("Parent") { IsExpanded = false };
        var source = state.Source;
        var target = state.Target;
        var third = new MediaNode("Third");
        state.Roots.Clear();
        state.Roots.Add(parent);
        state.Roots.Add(third);
        (toRoot ? parent.Children : state.Roots).Add(source);
        (toRoot ? state.Roots : parent.Children).Add(target);
        var destination = position == Drop.Inside ? parent : target;
        var before = toRoot ? "Parent/Old" : "Old";
        var after = toRoot ? "Old" : "Parent/Old";
        var file = state.Temp.CreateFile($"Library/{before}/Logo/Node_Logo_01.png", "logo");
        var logo = new MediaAsset { Type = AssetType.Logo, RelativePath = NodeAssetFolderHelper.RelativeLocation(file) };
        source.Assets.Add(logo);
        third.Assets.Add(new MediaAsset { Type = logo.Type, RelativePath = logo.RelativePath });
        var data = new MediaDataService();
        var vm = state.Main(third);
        var questions = new List<string>();
        var selections = new List<MediaNode?>();
        var saves = 0;

        var result = await vm.TryMoveNodeAsync(source, destination, position,
            message => { questions.Add(message); return Task.FromResult(true); }, selections.Add, async () =>
            {
                saves++;
                await data.SaveJsonAsync(data.Serialize(state.Roots));
                return true;
            });

        Assert.True(result);
        Assert.Equal(string.Format(Strings.Dialog_ConfirmMoveNodeAssetsFormat, source.Name), Assert.Single(questions));
        Assert.Same(source, Assert.Single(selections));
        Assert.Equal(1, saves);
        Assert.Equal(position == Drop.Inside, parent.IsExpanded);
        MediaNode[] order = position == Drop.Before ? [source, target] : [target, source];
        Assert.Equal(toRoot ? [parent, third, .. order] : new[] { parent, third }, state.Roots);
        Assert.Equal(toRoot ? [] : order, parent.Children);
        Assert.Same(logo, Assert.Single(source.Assets));
        Assert.Equal($"Library/{after}/Logo/Node_Logo_01.png", logo.RelativePath);
        var loaded = await data.LoadAsync();
        Assert.Equal(state.Roots.Select(n => n.Id), loaded.Select(n => n.Id));
        Assert.Equal(parent.Children.Select(n => n.Id), loaded[0].Children.Select(n => n.Id));
        var reloaded = Assert.Single(toRoot ? loaded : loaded[0].Children, node => node.Id == source.Id);
        Assert.Equal(logo.RelativePath, Assert.Single(reloaded.Assets).RelativePath);
        Assert.Equal("logo", File.ReadAllText(Assert.Single(reloaded.Assets).AbsolutePath));
        Assert.Equal(file, Assert.Single(loaded[1].Assets).AbsolutePath);
        Assert.Equal("logo", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(Drop.Inside, true, 0)]
    [InlineData(Drop.Inside, false, 0)]
    [InlineData(Drop.Before, false, 0)]
    [InlineData(Drop.After, false, 0)]
    [InlineData(Drop.Inside, false, 1)]
    [InlineData(Drop.Inside, false, 2)]
    [InlineData(Drop.Inside, false, 3)]
    public async Task Move_MergesInOrderOnlyAfterAllConfirmations(Drop position, bool matchParent, int rejectAt)
    {
        using var state = new State();
        var source = state.Source;
        var parent = state.Target;
        parent.Name = matchParent ? "OLD" : "Parent";
        parent.IsExpanded = false;
        var first = new MediaNode("o/ld");
        var second = new MediaNode("Old");
        var anchor = new MediaNode("Anchor");
        parent.Children.Add(first);
        parent.Children.Add(second);
        parent.Children.Add(anchor);
        var merge = matchParent ? parent : first;
        var destination = position == Drop.Inside ? parent : anchor;
        var third = new MediaNode("Third");
        state.Roots.Add(third);
        var child = new MediaNode("Child");
        source.Children.Add(child);
        var item = new MediaItem("Source game");
        source.Items.Add(item);
        var logo = state.AddAsset(source, "Logo", "Node_Logo_01.png");
        var cover = state.AddAsset(item, "Cover", "Game_Cover_01.png");
        var original = logo.AbsolutePath;
        var folder = matchParent ? "OLD" : "Parent/old";
        var existing = state.Temp.CreateFile($"Library/{folder}/Logo/Existing.png", "existing");
        var other = new MediaAsset { Type = AssetType.Logo, RelativePath = NodeAssetFolderHelper.RelativeLocation(existing) };
        merge.Assets.Add(other);
        var game = new MediaItem("Existing game");
        merge.Items.Add(game);
        merge.Children.Add(new MediaNode("Existing child"));
        var children = merge.Children.ToArray();
        var expectedQuestions = new[]
        {
            string.Format(Strings.Dialog_ConfirmMergeNodeFormat, merge.Name),
            string.Format(Strings.Dialog_ConfirmMoveNodeAssetsFormat, source.Name),
            string.Format(Strings.Dialog_ConfirmMergeNodeAssetsFormat, source.Name)
        };
        var questions = new List<string>();
        var selections = new List<MediaNode?>();
        var saves = 0;
        var vm = state.Main(third);
        var result = await vm.TryMoveNodeAsync(source, destination, position, message =>
        {
            questions.Add(message);
            return Task.FromResult(questions.Count != rejectAt);
        }, selections.Add, () => { saves++; return Task.FromResult(true); });

        Assert.Equal(expectedQuestions.Take(rejectAt == 0 ? 3 : rejectAt), questions);
        Assert.Equal(rejectAt == 0, result);
        Assert.False(parent.IsExpanded);
        Assert.Equal("existing", File.ReadAllText(existing));
        Assert.Empty(second.Items);
        Assert.Same(cover, Assert.Single(item.Assets));
        Assert.Equal("ours", File.ReadAllText(cover.AbsolutePath));
        Assert.Equal("ours", File.ReadAllText(logo.AbsolutePath));
        if (rejectAt != 0)
        {
            Assert.Empty(selections);
            Assert.Equal(0, saves);
            Assert.Null(vm.LastNodeAssetOperation);
            Assert.Equal([source, parent, third], state.Roots);
            Assert.Equal(children, merge.Children);
            Assert.Equal([game], merge.Items);
            Assert.Equal([other], merge.Assets);
            Assert.Equal([child], source.Children);
            Assert.Equal([item], source.Items);
            Assert.Equal([logo], source.Assets);
            Assert.Equal(original, logo.AbsolutePath);
            Assert.StartsWith("Library/Old/", cover.RelativePath);
            return;
        }
        Assert.Same(merge, Assert.Single(selections));
        Assert.Equal(1, saves);
        Assert.Equal([parent, third], state.Roots);
        Assert.Empty(source.Children);
        Assert.Empty(source.Items);
        Assert.Empty(source.Assets);
        Assert.Equal([.. children, child], merge.Children);
        Assert.Equal([game, item], merge.Items);
        Assert.Equal([other, logo], merge.Assets);
        Assert.StartsWith($"Library/{folder}/", logo.RelativePath);
        Assert.StartsWith($"Library/{folder}/", cover.RelativePath);
        Assert.False(File.Exists(original));
    }

    [Fact]
    public async Task Move_RefreshesIndicesAndPathsAfterTheFolderConfirmation()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Logo", "Node_Logo_01.png");
        var anchor = new MediaNode("Anchor");
        var sibling = new MediaNode("Another child");
        var root = new MediaNode("Another root");
        state.Target.Children.Add(anchor);
        state.Temp.CreateDirectory("Library", "Target", "Old");
        var confirmations = 0;
        var vm = state.Main();

        Assert.True(await vm.TryMoveNodeAsync(state.Source, anchor, Drop.Before, async _ =>
        {
            await Task.Yield();
            if (++confirmations == 2)
            {
                state.Roots.Insert(0, root);
                state.Target.Children.Insert(0, sibling);
                state.Target.Name = "Renamed";
            }
            return true;
        }, _ => { }, () => Task.FromResult(true)));

        Assert.Equal(2, confirmations);
        Assert.Equal([root, state.Target], state.Roots);
        Assert.Equal([sibling, state.Source, anchor], state.Target.Children);
        Assert.Equal("Library/Renamed/Old/Logo/Node_Logo_01.png", asset.RelativePath);
        Assert.Equal("ours", File.ReadAllText(asset.AbsolutePath));
    }

    [Fact]
    public async Task Move_DoesNotMergeIntoAReplacedNodeAfterConfirmation()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var collision = new MediaNode("Old");
        state.Target.Children.Add(collision);
        var replacement = new MediaNode("Old") { Id = collision.Id };
        var vm = state.Main();
        var questions = 0;

        Assert.False(await vm.TryMoveNodeAsync(state.Source, state.Target, Drop.Inside, async _ =>
        {
            await Task.Yield();
            questions++;
            state.Target.Children[0] = replacement;
            return true;
        }, _ => Assert.Fail("Unexpected selection"), () => throw new InvalidOperationException()));

        Assert.Equal(1, questions);
        Assert.Equal([state.Source, state.Target], state.Roots);
        Assert.Same(replacement, Assert.Single(state.Target.Children));
        Assert.Empty(collision.Assets);
        Assert.Empty(replacement.Assets);
        Assert.Same(asset, Assert.Single(state.Source.Assets));
        Assert.Equal("ours", File.ReadAllText(asset.AbsolutePath));
        Assert.Null(vm.LastNodeAssetOperation);
    }

    [Fact]
    public async Task Move_FailedSelectionRestoresExpansionSelectionAndPaths()
    {
        using var state = new State();
        var third = new MediaNode("Third");
        state.Roots.Add(third);
        state.Target.IsExpanded = false;
        var asset = state.AddAsset(state.Source, "Logo", "Node_Logo_01.png");
        var original = asset.RelativePath;
        var vm = state.Main(third);
        var selections = new List<MediaNode?>();
        var expanded = false;

        Assert.False(await state.Move(vm, select: node =>
        {
            selections.Add(node);
            if (node != state.Source) return;
            expanded = state.Target.IsExpanded;
            throw new IOException("Fixture selection failure");
        }, save: () => throw new InvalidOperationException()));

        Assert.True(expanded);
        Assert.Equal([state.Source, third], selections);
        Assert.False(state.Target.IsExpanded);
        Assert.Equal([state.Source, state.Target, third], state.Roots);
        Assert.Empty(state.Target.Children);
        Assert.Equal(original, asset.RelativePath);
        Assert.Equal("ours", File.ReadAllText(asset.AbsolutePath));
        Assert.False(File.Exists(state.Temp.GetPath("Library", "Target", "Old", "Logo", "Node_Logo_01.png")));
        Assert.True(vm.LastNodeAssetOperation!.RollbackComplete);
        Assert.Equal("NodeAssets.PathUpdateFailed", Assert.Single(state.Errors.Reports).Code);
    }

    [Fact]
    public async Task Move_WithChildAssetsPublishesTreeAndPathsAndSavesOnce()
    {
        using var state = new State();
        var child = new MediaNode("Child");
        state.Source.Children.Add(child);
        var full = state.Temp.CreateFile("Library/Old/Child/Logo/Child_Logo_01.png", "child");
        child.Assets.Add(new MediaAsset { Type = AssetType.Logo, RelativePath = NodeAssetFolderHelper.RelativeLocation(full) });
        var vm = state.Main();
        var saved = 0;
        var moved = await state.Move(vm, save: () =>
        {
            Assert.Equal("child", File.ReadAllText(full));
            saved++;
            return Task.FromResult(true);
        });
        Assert.True(moved);
        Assert.Equal(1, saved);
        Assert.DoesNotContain(state.Source, state.Roots);
        Assert.Contains(state.Source, state.Target.Children);
        Assert.Equal("Library/Target/Old/Child/Logo/Child_Logo_01.png", child.Assets[0].RelativePath);
        Assert.True(File.Exists(child.Assets[0].AbsolutePath));
        Assert.False(File.Exists(full));
        Assert.Empty(state.Errors.Reports);
    }

    [Fact]
    public async Task Move_AfterSaveRetainsAnOriginalReferencedOutsideTheMovedCategory()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var original = asset.AbsolutePath;
        state.Target.Assets.Add(new MediaAsset { Type = asset.Type, RelativePath = asset.RelativePath });

        Assert.True(await state.Move(state.Main()));

        Assert.NotEqual(original, asset.AbsolutePath);
        Assert.Equal("ours", File.ReadAllText(original));
        Assert.Equal("ours", File.ReadAllText(asset.AbsolutePath));
        await File.WriteAllTextAsync(asset.AbsolutePath, "independent");
        Assert.Equal("ours", File.ReadAllText(original));
    }

    [Fact]
    public async Task Move_InvalidTreeReturnsFalseAndReportsOnceWithoutAccessingRecursiveCallers()
    {
        using var state = new State();
        state.Source.Children.Add(state.Source);
        var vm = state.Main();
        Assert.False(await state.Move(vm));
        Assert.Contains(state.Source, state.Roots);
        Assert.Empty(state.Target.Children);
        Assert.Equal("NodeAssets.TraversalFailed", Assert.Single(state.Errors.Reports).Code);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Move_FileFailureReturnsFalseAndDiagnosesCompleteOrIncompleteRollback(bool blockRollback, bool failManifest)
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var vm = state.Main();
        vm.NodeAssetFileOperations = new NodeAssetFileOperations
        {
            MoveFile = (_, _) => throw new IOException("Fixture commit failed"),
            DeleteFile = path =>
            {
                if (blockRollback)
                {
                    if (failManifest) Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "recovery.json"));
                    throw new IOException("Fixture rollback blocked");
                }
                File.Delete(path);
            }
        };
        Assert.False(await state.Move(vm));
        var reportCount = state.Errors.Reports.Count;
        var noticeChanges = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.NodeAssetRecoveryMessage)) noticeChanges++;
        };
        vm.ShowNodeMoveRecoveryIfNeeded();
        vm.ShowNodeMoveRecoveryIfNeeded(); // Repeated presentation never creates duplicate notices/reports.
        Assert.Equal(reportCount, state.Errors.Reports.Count);
        Assert.Contains(state.Source, state.Roots);
        Assert.Empty(state.Target.Children);
        Assert.Equal(!blockRollback, vm.LastNodeAssetOperation!.RollbackComplete);
        if (blockRollback)
        {
            if (failManifest) Assert.Null(vm.LastNodeAssetOperation.RecoveryManifest);
            else Assert.NotNull(vm.LastNodeAssetOperation.RecoveryManifest);
            Assert.All(vm.LastNodeAssetOperation.RecoveryFiles,
                recovery => Assert.True(File.Exists(AppPaths.ResolveDataPath(recovery.RetainedPath))));
            var expected = new List<string> { "NodeAssets.MoveFailed", "NodeAssets.RollbackIncomplete" };
            if (failManifest) expected.Add("NodeAssets.CleanupFailed");
            Assert.Equal(expected, state.Errors.Reports.Select(report => report.Code));
            var location = vm.LastNodeAssetOperation.RecoveryManifest ?? vm.LastNodeAssetOperation.StagingDirectory!;
            Assert.False(Path.IsPathRooted(location));
            Assert.Contains(location, vm.NodeAssetRecoveryMessage);
            Assert.DoesNotContain(state.Temp.RootPath, vm.NodeAssetRecoveryMessage!);
            Assert.Equal(1, noticeChanges);
        }
        else
        {
            Assert.True(File.Exists(asset.AbsolutePath));
            Assert.Equal("NodeAssets.MoveFailed", Assert.Single(state.Errors.Reports).Code);
            Assert.Null(vm.NodeAssetRecoveryMessage);
            Assert.Equal(0, noticeChanges);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_UserCancellationCreatesNoRecoveryNoticeOrError(bool throwsCancellation)
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var vm = state.Main();
        vm.NodeAssetFileOperations = new NodeAssetFileOperations { MoveFile = (_, _) => Assert.Fail("Cancelled move touched files") };
        var moved = await vm.TryMoveNodeAsync(state.Source, state.Target, MainWindowViewModel.NodeDropPosition.Inside,
            _ => throwsCancellation ? Task.FromException<bool>(new OperationCanceledException()) : Task.FromResult(false),
            _ => Assert.Fail("Cancelled move changed selection"), () => throw new Exception("Cancelled move saved"));
        Assert.False(moved);
        vm.ShowNodeMoveRecoveryIfNeeded();
        Assert.Null(vm.LastNodeAssetOperation);
        Assert.Null(vm.NodeAssetRecoveryMessage);
        Assert.Empty(state.Errors.Reports);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.Contains(state.Source, state.Roots);
        Assert.Empty(state.Target.Children);
    }

    [Fact]
    public async Task Move_CommitThrowingAfterPublicationPreservesCompetingSourceAndShowsCriticalRecoveryLocation()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var original = asset.AbsolutePath;
        var vm = state.Main();
        var published = state.Temp.GetPath("Library", "Target", "Old", "Cover", "Game_Cover_01.png");
        var replacement = state.Temp.CreateFile("competing.png", "competing file");
        vm.NodeAssetFileOperations = new NodeAssetFileOperations { MoveFile = (source, target) =>
        {
            File.Move(source, target);
            if (target != published) return;
            File.Move(replacement, original, overwrite: true);
            throw new IOException("Fixture commit threw after moving");
        } };

        Assert.False(await state.Move(vm));
        vm.ShowNodeMoveRecoveryIfNeeded();

        Assert.False(vm.LastNodeAssetOperation!.RollbackComplete);
        Assert.Equal("competing file", File.ReadAllText(original));
        Assert.Equal("ours", File.ReadAllText(published));
        Assert.Contains(state.Source, state.Roots);
        Assert.Empty(state.Target.Children);
        Assert.Contains(vm.LastNodeAssetOperation.RecoveryManifest!, vm.NodeAssetRecoveryMessage);
        Assert.Equal(["NodeAssets.MoveFailed", "NodeAssets.RollbackIncomplete"], state.Errors.Reports.Select(report => report.Code));
        Assert.Equal(ErrorSeverity.Critical, state.Errors.Reports.Last().Severity);
        Assert.All(state.Errors.Notifications, Assert.Null);
    }

    [Fact]
    public async Task Move_CancellationOrRejectionAfterRecoveryDoesNotReuseStaleResultOrLoseNotice()
    {
        using var state = new State();
        state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var vm = state.Main();
        vm.NodeAssetFileOperations = new NodeAssetFileOperations
        {
            AfterFilesMoved = () => throw new IOException("Fixture publication failed"),
            DeleteFile = _ => throw new IOException("Fixture rollback blocked")
        };
        Assert.False(await state.Move(vm));
        vm.ShowNodeMoveRecoveryIfNeeded();
        var originalNotice = vm.NodeAssetRecoveryMessage;
        Assert.NotNull(originalNotice);
        var reports = state.Errors.Reports.Count;
        var changes = 0;
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.NodeAssetRecoveryMessage)) changes++;
        };

        Assert.False(await vm.TryMoveNodeAsync(state.Source, state.Target, MainWindowViewModel.NodeDropPosition.Inside,
            _ => Task.FromResult(false), _ => { }, () => Task.FromResult(true)));
        vm.ShowNodeMoveRecoveryIfNeeded();
        Assert.Null(vm.LastNodeAssetOperation);
        Assert.Equal(originalNotice, vm.NodeAssetRecoveryMessage);
        Assert.False(await state.Move(vm, target: state.Source));
        vm.ShowNodeMoveRecoveryIfNeeded();
        Assert.Null(vm.LastNodeAssetOperation);
        Assert.Equal(originalNotice, vm.NodeAssetRecoveryMessage);
        Assert.Equal(0, changes);
        Assert.Equal(reports, state.Errors.Reports.Count);
    }

    [Fact]
    public async Task Move_ProjectedDepthViolationIsRejectedBeforeFilesMove()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var target = state.Target;
        for (var index = 0; index < 256; index++)
        {
            var child = new MediaNode("n");
            target.Children.Add(child);
            target = child;
        }
        var vm = state.Main();
        var moves = 0;
        vm.NodeAssetFileOperations = new NodeAssetFileOperations { MoveFile = (_, _) => moves++ };
        Assert.False(await vm.TryMoveNodeAsync(state.Source, target, MainWindowViewModel.NodeDropPosition.Inside,
            _ => Task.FromResult(true), _ => { }, () => Task.FromResult(true)));
        Assert.Equal(0, moves);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.Contains(state.Source, state.Roots);
        var report = Assert.Single(state.Errors.Reports);
        Assert.Equal("NodeAssets.TraversalFailed", report.Code);
        Assert.Equal("MaximumDepthExceeded", report.Context!["FailureReason"]);
    }

    [Fact]
    public async Task Move_FailedCollectionPublicationRollsBackTreeFilesAndPaths()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        state.Target.Children.CollectionChanged += (_, args) =>
        {
            if (args.Action == NotifyCollectionChangedAction.Add) throw new IOException("Fixture collection failure");
        };
        var vm = state.Main();
        var saved = false;
        Assert.False(await state.Move(vm, save: () => { saved = true; return Task.FromResult(true); }));
        Assert.False(saved);
        Assert.Contains(state.Source, state.Roots);
        Assert.Empty(state.Target.Children);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.StartsWith("Library/Old/", asset.RelativePath);
        Assert.True(vm.LastNodeAssetOperation!.RollbackComplete);
        Assert.Equal("NodeAssets.PathUpdateFailed", Assert.Single(state.Errors.Reports).Code);
    }

    [Fact]
    public async Task Move_FailedSaveKeepsCompletedFilesystemAndLibraryMoveForRetry()
    {
        using var state = new State();
        var asset = state.AddAsset(state.Source, "Cover", "Game_Cover_01.png");
        var original = asset.AbsolutePath;
        var data = new MediaDataService();
        await data.SaveJsonAsync(data.Serialize(state.Roots));
        state.Temp.CreateDirectory("retromind_tree.tmp");
        var vm = state.Main();
        Assert.False(await state.Move(vm, save: async () =>
        {
            var error = await Record.ExceptionAsync(() => data.SaveJsonAsync(data.Serialize(state.Roots)));
            Assert.True(error is IOException or UnauthorizedAccessException);
            return false;
        }));
        Assert.True(vm.LastNodeAssetOperation!.Success);
        Assert.Contains(state.Source, state.Target.Children);
        Assert.StartsWith("Library/Target/Old/", asset.RelativePath);
        Assert.True(File.Exists(asset.AbsolutePath));
        var reloaded = Assert.Single(await data.LoadAsync(), node => node.Name == "Old");
        Assert.Equal(original, Assert.Single(reloaded.Assets).AbsolutePath);
        Assert.Equal("ours", File.ReadAllText(original));
        Assert.Empty(state.Errors.Reports); // Persistence owns its separate existing diagnosis/notice.

        Directory.Delete(state.Temp.GetPath("retromind_tree.tmp"));
        await data.SaveJsonAsync(data.Serialize(state.Roots));
        var retried = Assert.Single(await data.LoadAsync());
        var saved = Assert.Single(retried.Children);
        Assert.Equal(state.Source.Id, saved.Id);
        Assert.Equal(asset.RelativePath, Assert.Single(saved.Assets).RelativePath);
        Assert.Equal("ours", File.ReadAllText(Assert.Single(saved.Assets).AbsolutePath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Move_FailedMergeRestoresSourceAndTargetCollectionsAndLeavesOtherAssetsUntouched(bool sameFolder)
    {
        using var state = new State();
        var mergeTarget = sameFolder ? state.Target : new MediaNode("Old");
        if (sameFolder) state.Target.Name = "Old";
        else state.Target.Children.Add(mergeTarget);
        var child = new MediaNode("Child");
        state.Source.Children.Add(child);
        var item = new MediaItem("Game");
        state.Source.Items.Add(item);
        var asset = state.AddAsset(item, "Cover", "Game_Cover_01.png");
        var other = new MediaAsset { Type = AssetType.Cover, RelativePath = "Library/Other/Cover/foreign.png" };
        mergeTarget.Assets.Add(other);
        var vm = state.Main();
        var failed = false;
        Assert.False(await state.Move(vm, select: _ =>
        {
            if (!failed) { failed = true; throw new IOException("Fixture selection failed"); }
        }));
        Assert.Contains(state.Source, state.Roots);
        Assert.Equal([child], state.Source.Children);
        Assert.Equal([item], state.Source.Items);
        Assert.Empty(mergeTarget.Children);
        Assert.Empty(mergeTarget.Items);
        Assert.Equal([other], mergeTarget.Assets);
        Assert.Equal("Library/Other/Cover/foreign.png", other.RelativePath);
        Assert.True(File.Exists(asset.AbsolutePath));
        Assert.True(vm.LastNodeAssetOperation!.RollbackComplete);
    }

    private sealed class State : IDisposable
    {
        public TemporaryDirectory Temp { get; } = new();
        private readonly EnvironmentVariableScope _environment;
        public RecordingErrorService Errors { get; } = new();
        public MediaNode Source { get; } = new("Old");
        public MediaNode Target { get; } = new("Target");
        public ObservableCollection<MediaNode> Roots { get; }
        public State()
        {
            _environment = new(("APPIMAGE", Temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
            Roots = new() { Source, Target };
        }
        public MediaAsset AddAsset(object owner, string type, string name)
        {
            var full = Temp.CreateFile(Path.Combine("Library", "Old", type, name), "ours");
            var asset = new MediaAsset { Type = Enum.Parse<AssetType>(type), RelativePath = NodeAssetFolderHelper.RelativeLocation(full) };
            if (owner is MediaNode node) node.Assets.Add(asset);
            else ((MediaItem)owner).Assets.Add(asset);
            return asset;
        }
        public NodeSettingsViewModel Editor() => new(Source, Roots, new AppSettings(),
            new FileManagementService(AppPaths.LibraryRoot, Errors), ["Old"], Errors, _ => Task.FromResult(true));
        public MainWindowViewModel Main(MediaNode? selection = null)
        {
            var vm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
            typeof(MainWindowViewModel).GetField("_rootItems", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, Roots);
            typeof(MainWindowViewModel).GetField("_errorService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, Errors);
            typeof(MainWindowViewModel).GetField("_fileService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
                vm, new FileManagementService(AppPaths.LibraryRoot, Errors));
            typeof(MainWindowViewModel).GetField("_selectedNode", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, selection);
            return vm;
        }
        public Task<bool> Move(MainWindowViewModel vm, Func<Task<bool>>? save = null, Action<MediaNode?>? select = null, MediaNode? target = null) =>
            vm.TryMoveNodeAsync(Source, target ?? Target, MainWindowViewModel.NodeDropPosition.Inside, _ => Task.FromResult(true), select ?? (_ => { }),
                save ?? (() => Task.FromResult(true)));
        public void Dispose() { _environment.Dispose(); Temp.Dispose(); }
    }
}
