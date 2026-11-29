using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Views;

/// <summary>Lets the virtualizing panel recycle a row together with its tile controls.</summary>
public sealed class CoverGridListBox : ListBox
{
    public static readonly StyledProperty<IDataTemplate?> TileTemplateProperty =
        AvaloniaProperty.Register<CoverGridListBox, IDataTemplate?>(nameof(TileTemplate));

    public IDataTemplate? TileTemplate
    {
        get => GetValue(TileTemplateProperty);
        set => SetValue(TileTemplateProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        if (item is MediaItemRow && TileTemplate is not null)
        {
            recycleKey = typeof(TileRowContainer);
            return true;
        }

        return base.NeedsContainerOverride(item, index, out recycleKey);
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        ReferenceEquals(recycleKey, typeof(TileRowContainer))
            ? new TileRowContainer()
            : base.CreateContainerForItemOverride(item, index, recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        if (container is TileRowContainer row && item is MediaItemRow mediaRow && TileTemplate is { } template)
            row.Prepare(mediaRow.Items, template);

        base.PrepareContainerForItemOverride(container, item, index);
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        if (container is TileRowContainer row)
        {
            row.ClearTiles();
            row.DataContext = null;
        }

        base.ClearContainerForItemOverride(container);
    }

    private sealed class TileRowContainer : ListBoxItem
    {
        // ContentPresenter may detach this panel on clear. The row owns it across
        // lifetimes, and Avalonia's virtualizing panel owns the row recycle pool.
        private readonly StackPanel _tiles = new() { Orientation = Orientation.Horizontal };

        protected override Type StyleKeyOverride => typeof(ListBoxItem);

        internal void Prepare(IReadOnlyList<MediaItem> items, IDataTemplate template)
        {
            Content = _tiles;
            var children = _tiles.Children;
            while (children.Count > items.Count)
                children.RemoveAt(children.Count - 1);

            for (var column = 0; column < items.Count; column++)
            {
                if (column == children.Count)
                {
                    var tile = template.Build(items[column])
                        ?? throw new InvalidOperationException("The cover tile template must build a control.");
                    tile.DataContext = items[column];
                    children.Add(tile);
                }
                else
                {
                    children[column].DataContext = items[column];
                }
            }
        }

        internal void ClearTiles()
        {
            // Clear while bindings are active. The URL binding releases the
            // lease and cancels any old load before a tile can bind a new item.
            foreach (var tile in _tiles.Children)
                tile.DataContext = null;
        }
    }
}

internal sealed class CoverGridTile : Border
{
    protected override Type StyleKeyOverride => typeof(Border);

    internal bool AllowsDoubleTap { get; private set; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (e.ClickCount % 2 == 1)
            AllowsDoubleTap = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        base.OnPointerPressed(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        // Avalonia compares the hit control's identity for double taps.
        // The same control can now display a different title between presses.
        AllowsDoubleTap = false;
        base.OnDataContextChanged(e);
    }
}
