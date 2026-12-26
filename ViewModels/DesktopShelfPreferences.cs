using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Retromind.Models;
using Retromind.Services.GameSystems;

namespace Retromind.ViewModels;

/// <summary>Resolves desktop presentation from the real tree, including mixed-category projections.</summary>
internal sealed class DesktopShelfPreferences(Func<IEnumerable<MediaNode>> roots, ShelfSettings? settings)
{
    private readonly Dictionary<MediaNode, MediaNode?> _parents = new();
    private readonly Dictionary<MediaItem, MediaNode> _owners = new();
    private ShelfSettings? _settings = settings;
    private bool _treeChanged = true;
    private bool _refreshPending;

    internal event Action? Changed;

    internal ShelfMotionKind? Motion => ShelfIds.Parse<ShelfMotionKind>(_settings?.Motion);

    internal void UpdateSettings(ShelfSettings? settings)
    {
        _settings = settings;
        NotifyChanged();
    }

    internal void NotifyTreeChanged()
    {
        _treeChanged = true;
        NotifyChanged();
    }

    internal void NotifyChanged()
    {
        if (_refreshPending)
            return;

        _refreshPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _refreshPending = false;
            Changed?.Invoke();
        });
    }

    internal (ShelfPackageKind? Kind, ShelfPackageFormat? Format, string? PlasticColor, double? Thickness, bool PreferOriginal)
        PackagingFor(MediaItem item, ShelfPackageKind fallbackKind = ShelfPackageKind.Carton)
    {
        EnsureTree();
        ShelfPackageKind? kind = null;
        ShelfPackageFormat? format = null;
        string? color = null;
        double? thickness = null;
        bool? preferOriginal = null;
        Apply(item.ShelfPackaging);
        foreach (var node in AncestorsOf(item))
        {
            Apply(node.ShelfPackaging);
            preferOriginal ??= node.ShelfPreferOriginal;
            if (kind != null && format != null && color != null && thickness != null && preferOriginal != null)
                break;
        }
        if (_settings?.AutomaticGamePackaging != false &&
            ShelfSystemPackaging.IsGameModel(kind ?? fallbackKind) &&
            (kind == null || format == null || color == null || thickness == null) &&
            GameSystemResolver.ResolveForItem(item, AncestorsOf(item)) is { } systemId)
        {
            var package = ShelfSystemPackaging.Resolve(systemId, _settings?.SystemPackaging);
            kind ??= package.Kind;
            format ??= package.Format;
            color ??= package.PlasticColor;
            thickness ??= package.Thickness;
        }
        return (kind, format, color, thickness, preferOriginal ?? true);

        void Apply(ShelfPackaging? value)
        {
            if (value == null)
                return;
            kind ??= ShelfIds.Parse<ShelfPackageKind>(value.Kind);
            format ??= ShelfIds.Parse<ShelfPackageFormat>(value.Orientation);
            if (color == null && ShelfIds.IsPlasticColor(value.PlasticColor))
                color = value.PlasticColor;
            if (thickness == null && value.Thickness is > 0 and { } chosen && double.IsFinite(chosen))
                thickness = chosen;
        }
    }

    private IEnumerable<MediaNode> AncestorsOf(MediaItem item)
    {
        for (var node = _owners.GetValueOrDefault(item); node != null; node = _parents.GetValueOrDefault(node))
            yield return node;
    }

    internal ShelfBoardPreference? BoardFor(MediaNode? node)
    {
        EnsureTree();
        for (; node != null; node = _parents.GetValueOrDefault(node))
            if (node.ShelfBoard is { } own && ShelfIds.Parse<ShelfBoardKind>(own.Kind) != null)
                return own;
        return _settings?.Board;
    }

    private void EnsureTree()
    {
        if (!_treeChanged)
            return;

        _parents.Clear();
        _owners.Clear();
        foreach (var node in roots())
            Index(node, null);
        _treeChanged = false;
    }

    private void Index(MediaNode node, MediaNode? parent)
    {
        if (!_parents.TryAdd(node, parent))
            return;

        foreach (var item in node.Items)
            _owners.TryAdd(item, node);
        foreach (var child in node.Children)
            Index(child, node);
    }
}
