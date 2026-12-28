using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.GameSystems;

namespace Retromind.ViewModels;

internal enum ShelfSourceKind { Model, Medium, Category, GameSystem, Global }

internal readonly record struct ShelfSource(ShelfSourceKind Kind, string? Name = null);

internal readonly record struct ShelfResolvedValue<T>(T Value, ShelfSource Source);

internal readonly record struct ShelfPackagingResolution(
    ShelfResolvedValue<ShelfPackageKind?> Model,
    ShelfResolvedValue<ShelfPackageFormat?> Orientation,
    ShelfResolvedValue<string?> Color,
    ShelfResolvedValue<double?> Depth,
    ShelfResolvedValue<bool> Original,
    bool UseModelColor,
    bool UseModelThickness)
{
    internal ShelfPackageKind? Kind => Model.Value;
    internal ShelfPackageFormat? Format => Orientation.Value;
    internal string? PlasticColor => Color.Value;
    internal double? Thickness => Depth.Value;
    internal bool PreferOriginal => Original.Value;
}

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

    internal IReadOnlyList<ShelfTexture> Textures => _settings?.Textures ?? [];

    internal ShelfPackagingResolution PackagingFor(MediaItem item, ShelfPackageKind fallbackKind = ShelfPackageKind.Carton)
        => PackagingFor(item, fallbackKind, item.ShelfPackaging, item.GameSystemId);

    internal ShelfPackagingResolution PackagingFor(
        MediaItem item, ShelfPackageKind fallbackKind, ShelfPackaging? draft, string? gameSystemId)
    {
        EnsureTree();
        return Resolve(draft, null, new(ShelfSourceKind.Medium), gameSystemId, _owners.GetValueOrDefault(item), fallbackKind);
    }

    internal ShelfPackagingResolution PackagingFor(MediaNode node, ShelfCategoryEdit draft, string? gameSystemId)
    {
        EnsureTree();
        return Resolve(draft.Packaging, draft.PreferOriginal, new(ShelfSourceKind.Category, node.Name),
            gameSystemId, _parents.GetValueOrDefault(node), ShelfPackageKind.Carton);
    }

    private ShelfPackagingResolution Resolve(ShelfPackaging? own, bool? original, ShelfSource source, string? gameSystemId,
        MediaNode? parent, ShelfPackageKind fallbackKind)
    {
        ShelfResolvedValue<ShelfPackageKind?> model = default;
        ShelfResolvedValue<ShelfPackageFormat?> format = default;
        ShelfResolvedValue<string?> color = default;
        ShelfResolvedValue<double?> thickness = default;
        ShelfResolvedValue<bool>? preferOriginal = original is { } preferred ? new(preferred, source) : null;
        var useModelColor = false;
        var useModelThickness = false;
        Apply(own, source);

        for (var node = parent; node != null; node = _parents.GetValueOrDefault(node))
        {
            var category = new ShelfSource(ShelfSourceKind.Category, node.Name);
            Apply(node.ShelfPackaging, category);
            if (node.ShelfPreferOriginal is { } useOriginal)
                preferOriginal ??= new(useOriginal, category);
            if (model.Value != null && format.Value != null && HasColor() && HasThickness() && preferOriginal != null)
                break;
        }

        if (_settings?.AutomaticGamePackaging != false &&
            ShelfSystemPackaging.IsGameModel(model.Value ?? fallbackKind) &&
            (model.Value == null || format.Value == null || !HasColor() || !HasThickness()) &&
            GameSystemResolver.ResolveForIdentity(gameSystemId, ChainFrom(parent)) is { } systemId)
        {
            var package = ShelfSystemPackaging.Resolve(systemId, _settings?.SystemPackaging);
            var system = new ShelfSource(ShelfSourceKind.GameSystem, GameSystemCatalog.Find(systemId)?.DisplayName ?? systemId);
            if (model.Value == null)
                model = new(package.Kind, system);
            if (format.Value == null)
                format = new(package.Format, system);
            if (!HasColor() && package.PlasticColor != null)
                color = new(package.PlasticColor, system);
            if (!HasThickness() && package.Thickness != null)
                thickness = new(package.Thickness, system);
        }

        return new(model, format, color, thickness, preferOriginal ?? new(true, default), useModelColor, useModelThickness);

        bool HasColor() => useModelColor || color.Value != null;
        bool HasThickness() => useModelThickness || thickness.Value != null;

        void Apply(ShelfPackaging? value, ShelfSource from)
        {
            if (value == null)
                return;
            if (model.Value == null && ShelfIds.Parse<ShelfPackageKind>(value.Kind) is { } kind)
                model = new(kind, from);
            if (format.Value == null && ShelfIds.Parse<ShelfPackageFormat>(value.Orientation) is { } orientation)
                format = new(orientation, from);
            if (!HasColor() && (value.UseModelColor || ShelfIds.IsPlasticColor(value.PlasticColor)))
            {
                useModelColor = value.UseModelColor;
                color = new(useModelColor ? null : value.PlasticColor, from);
            }
            if (!HasThickness() && (value.UseModelThickness || value.Thickness is > 0 and { } chosen && double.IsFinite(chosen)))
            {
                useModelThickness = value.UseModelThickness;
                thickness = new(useModelThickness ? null : value.Thickness, from);
            }
        }
    }

    private IEnumerable<MediaNode> ChainFrom(MediaNode? node)
    {
        for (; node != null; node = _parents.GetValueOrDefault(node))
            yield return node;
    }

    internal ShelfBoardPreference? BoardFor(MediaNode? node) => BoardWithSource(node).Value;

    internal ShelfResolvedValue<ShelfBoardPreference?> BoardWithSource(MediaNode? node)
        => ResolveBoard(node, node?.ShelfBoard);

    internal ShelfResolvedValue<ShelfBoardPreference?> ResolveBoard(MediaNode? node, ShelfBoardPreference? draft)
    {
        EnsureTree();
        if (node != null && IsBoard(draft))
            return new(draft, new(ShelfSourceKind.Category, node.Name));

        for (var parent = node == null ? null : _parents.GetValueOrDefault(node); parent != null; parent = _parents.GetValueOrDefault(parent))
            if (IsBoard(parent.ShelfBoard))
                return new(parent.ShelfBoard, new(ShelfSourceKind.Category, parent.Name));

        return IsBoard(_settings?.Board) ? new(_settings!.Board, new(ShelfSourceKind.Global)) : default;

        static bool IsBoard(ShelfBoardPreference? value) => ShelfIds.Parse<ShelfBoardKind>(value?.Kind) != null;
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
