using System;
using System.Collections.ObjectModel;
using Retromind.Helpers;
using Retromind.Models;
using Drop = Retromind.ViewModels.MainWindowViewModel.NodeDropPosition;

namespace Retromind.ViewModels;

internal sealed record NodeMovePlan(MediaNode? SourceParent, MediaNode? DestinationParent,
    int SourceIndex, int InsertIndex, MediaNode? MergeTarget, bool IsUnchanged)
{
    internal bool ParentChanged => !ReferenceEquals(SourceParent, DestinationParent);

    // Reordering siblings during a dialog can change indices without changing what was confirmed.
    internal bool SameAssignment(NodeMovePlan other) =>
        ReferenceEquals(SourceParent, other.SourceParent) &&
        ReferenceEquals(DestinationParent, other.DestinationParent) &&
        ReferenceEquals(MergeTarget, other.MergeTarget);
}

internal static class NodeMovePlanner
{
    internal static NodeMovePlan? Plan(ObservableCollection<MediaNode> roots, MediaNode? source,
        MediaNode? target, Drop position, out NodeAssetOperationResult traversal)
    {
        traversal = NodeAssetFolderHelper.ValidateTraversal(roots);
        if (!traversal.Success || source == null || target == null || ReferenceEquals(source, target))
            return null;

        var sourceChain = PathHelper.GetNodeChain(source, roots, matchById: true);
        var targetChain = PathHelper.GetNodeChain(target, roots, matchById: true);
        if (sourceChain.Count == 0 || !ReferenceEquals(sourceChain[^1], source) ||
            targetChain.Count == 0 || !ReferenceEquals(targetChain[^1], target) || IsChildOf(source, target))
            return null;

        var sourceParent = sourceChain.Count > 1 ? sourceChain[^2] : null;
        var targetParent = targetChain.Count > 1 ? targetChain[^2] : null;
        var inside = position == Drop.Inside;
        var destinationParent = inside ? target : targetParent;
        var parentChanged = !ReferenceEquals(sourceParent, destinationParent);
        var sourceGroup = sourceParent?.Children ?? roots;
        var destination = destinationParent?.Children ?? roots;
        var sourceIndex = sourceGroup.IndexOf(source);
        var targetIndex = (targetParent?.Children ?? roots).IndexOf(target);
        if (sourceIndex < 0 || targetIndex < 0)
            return null;

        var mergeTarget = inside || parentChanged ? FindCollision(source, inside ? target : null, destination) : null;
        var sameGroup = ReferenceEquals(sourceGroup, destination);
        var insertIndex = inside ? destination.Count : targetIndex + (position == Drop.Before ? 0 : 1);
        if (sameGroup && (inside || sourceIndex < targetIndex))
            insertIndex--;

        var unchanged = !parentChanged && (inside ||
            sameGroup && (position == Drop.Before ? sourceIndex == targetIndex : sourceIndex == targetIndex + 1));
        return new(sourceParent, destinationParent, sourceIndex, insertIndex, mergeTarget, unchanged);
    }

    private static MediaNode? FindCollision(MediaNode source, MediaNode? preferred, ObservableCollection<MediaNode> siblings)
    {
        var name = source.Name?.Trim();
        if (string.IsNullOrEmpty(name))
            return null;
        var segment = PathHelper.SanitizePathSegment(name);

        bool Matches(MediaNode candidate)
        {
            var other = candidate.Name?.Trim();
            return !ReferenceEquals(candidate, source) && !string.IsNullOrEmpty(other) &&
                   (string.Equals(name, other, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(segment, PathHelper.SanitizePathSegment(other), StringComparison.OrdinalIgnoreCase));
        }

        if (preferred != null && Matches(preferred))
            return preferred;
        foreach (var sibling in siblings)
            if (Matches(sibling))
                return sibling;
        return null;
    }

    internal static bool IsChildOf(MediaNode parent, MediaNode potentialChild)
    {
        foreach (var child in parent.Children)
            if (ReferenceEquals(child, potentialChild) || child.Id == potentialChild.Id || IsChildOf(child, potentialChild))
                return true;
        return false;
    }
}
