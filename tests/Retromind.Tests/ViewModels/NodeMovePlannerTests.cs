using System.Collections.ObjectModel;
using Retromind.Models;
using Retromind.ViewModels;
using Drop = Retromind.ViewModels.MainWindowViewModel.NodeDropPosition;

namespace Retromind.Tests.ViewModels;

public sealed class NodeMovePlannerTests
{
    [Theory]
    [InlineData(0, 1, Drop.Before, 0)]
    [InlineData(1, 0, Drop.After, 1)]
    [InlineData(0, 1, Drop.After, 1)]
    [InlineData(1, 0, Drop.Before, 0)]
    [InlineData(0, 2, Drop.Before, 1)]
    [InlineData(0, 2, Drop.After, 2)]
    [InlineData(2, 0, Drop.After, 1)]
    [InlineData(2, 0, Drop.Before, 0)]
    public void SiblingIndicesReferToTheListAfterRemoval(int from, int to, Drop position, int expected)
    {
        MediaNode[] nodes = [new("same"), new("same"), new("same")];
        var roots = new ObservableCollection<MediaNode>(nodes);
        roots.CollectionChanged += (_, _) => Assert.Fail("Planning changed the collection");
        var plan = Plan(roots, nodes[from], nodes[to], position);
        Assert.Equal(from, plan.SourceIndex);
        Assert.Equal(expected, plan.InsertIndex);
        Assert.Equal(from == expected, plan.IsUnchanged);
        Assert.False(plan.ParentChanged);
        Assert.Null(plan.MergeTarget);
        Assert.Equal(nodes, roots);
    }

    [Theory]
    [InlineData(Drop.Inside)]
    [InlineData(Drop.Before)]
    [InlineData(Drop.After)]
    public void FirstMatchingChildWinsUnlessDroppedInsideAMatchingParent(Drop position)
    {
        var source = new MediaNode(" Game ONE ");
        var parent = new MediaNode("Parent") { IsExpanded = false };
        var first = new MediaNode("g/ame__one");
        var second = new MediaNode("Game One");
        parent.Children.Add(new MediaNode("  "));
        parent.Children.Add(first);
        parent.Children.Add(second);
        ObservableCollection<MediaNode> roots = [source, parent];
        var target = position == Drop.Inside ? parent : second;
        var plan = Plan(roots, source, target, position);
        Assert.True(plan.ParentChanged);
        Assert.Same(parent, plan.DestinationParent);
        Assert.Same(first, plan.MergeTarget);
        parent.Name = "game ONE";
        Assert.Same(position == Drop.Inside ? parent : first, Plan(roots, source, target, position).MergeTarget);
        Assert.False(parent.IsExpanded);
        Assert.Equal(" Game ONE ", source.Name);
        Assert.Equal(3, parent.Children.Count);
    }

    [Theory]
    [InlineData(Drop.Before, 1)]
    [InlineData(Drop.After, 2)]
    public void MovingToRootUsesTheRootGroup(Drop position, int insertIndex)
    {
        var source = new MediaNode("Old");
        var parent = new MediaNode("Parent");
        var target = new MediaNode("Anchor");
        var collision = new MediaNode("old ");
        parent.Children.Add(source);
        ObservableCollection<MediaNode> roots = [parent, target, collision];
        var plan = Plan(roots, source, target, position);
        Assert.Same(parent, plan.SourceParent);
        Assert.Null(plan.DestinationParent);
        Assert.True(plan.ParentChanged);
        Assert.Same(collision, plan.MergeTarget);
        roots.Remove(collision);
        var move = Plan(roots, source, target, position);
        Assert.Null(move.MergeTarget);
        Assert.Equal(insertIndex, move.InsertIndex);
        Assert.False(plan.SameAssignment(move));
    }

    [Fact]
    public void InsideIgnoresEmptyNamesAndExcludesTheSource()
    {
        var parent = new MediaNode("Unknown");
        var source = new MediaNode("   ");
        parent.Children.Add(new MediaNode(""));
        ObservableCollection<MediaNode> roots = [parent, source];
        var plan = Plan(roots, source, parent, Drop.Inside);
        Assert.Null(plan.MergeTarget);
        Assert.True(plan.ParentChanged);
        Assert.Equal(1, plan.InsertIndex);
        roots.Remove(source);
        parent.Children.Add(source);
        source.Name = "Child";
        plan = Plan(roots, source, parent, Drop.Inside);
        Assert.Null(plan.MergeTarget);
        Assert.True(plan.IsUnchanged);
        Assert.False(plan.ParentChanged);
    }

    [Fact]
    public void RejectsSelfDescendantsAndDetachedObjectsEvenWithMatchingIds()
    {
        var source = new MediaNode("Source");
        var target = new MediaNode("Target");
        var child = new MediaNode("Child");
        var leaf = new MediaNode("Leaf");
        source.Children.Add(child);
        child.Children.Add(leaf);
        ObservableCollection<MediaNode> roots = [source, target];
        foreach (var position in Enum.GetValues<Drop>())
        {
            Assert.Null(NodeMovePlanner.Plan(roots, source, source, position, out _));
            Assert.Null(NodeMovePlanner.Plan(roots, source, leaf, position, out _));
            Assert.Null(NodeMovePlanner.Plan(roots, new("Clone") { Id = source.Id }, target, position, out _));
            Assert.Null(NodeMovePlanner.Plan(roots, source, new("Clone") { Id = target.Id }, position, out _));
            Assert.Null(NodeMovePlanner.Plan(roots, null, target, position, out _));
            Assert.Null(NodeMovePlanner.Plan(roots, source, null, position, out _));
        }
    }

    [Theory]
    [InlineData("cycle", "CycleOrSharedReference")]
    [InlineData("shared", "CycleOrSharedReference")]
    [InlineData("missing", "MissingNode")]
    [InlineData("deep", "MaximumDepthExceeded")]
    public void InvalidTreesAreDiagnosedBeforeRecursiveLookup(string kind, string reason)
    {
        var source = new MediaNode("Source");
        var target = new MediaNode("Target");
        ObservableCollection<MediaNode> roots = [source, target];
        if (kind == "deep")
        {
            var node = target;
            for (var i = 0; i < 257; i++)
            {
                var child = new MediaNode("Folder");
                node.Children.Add(child);
                node = child;
            }
        }
        else if (kind == "missing") roots.Add(null!);
        else source.Children.Add(kind == "shared" ? target : source);

        Assert.Null(NodeMovePlanner.Plan(roots, source, target, Drop.Inside, out var failure));
        Assert.False(failure.Success);
        Assert.Equal(reason, failure.FailureReason);
    }

    private static NodeMovePlan Plan(ObservableCollection<MediaNode> roots, MediaNode source, MediaNode target, Drop position) =>
        Assert.IsType<NodeMovePlan>(NodeMovePlanner.Plan(roots, source, target, position, out _));
}
