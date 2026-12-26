using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Retromind.Views.Shelf;
using Retromind.ViewModels;

namespace Retromind.Views;

/// <summary>Lets the virtualizing panel recycle a row together with its tile controls.</summary>
public partial class CoverGridListBox : ListBox
{
    public static readonly StyledProperty<IDataTemplate?> TileTemplateProperty =
        AvaloniaProperty.Register<CoverGridListBox, IDataTemplate?>(nameof(TileTemplate));

    public IDataTemplate? TileTemplate
    {
        get => GetValue(TileTemplateProperty);
        set => SetValue(TileTemplateProperty, value);
    }

    public static readonly StyledProperty<bool> ShowShelfProperty =
        AvaloniaProperty.Register<CoverGridListBox, bool>(nameof(ShowShelf));

    public bool ShowShelf { get => GetValue(ShowShelfProperty); set => SetValue(ShowShelfProperty, value); }

    protected override Type StyleKeyOverride => typeof(ListBox);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ShowShelfProperty)
            ChangeShelfMode();
    }

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        if (item is ICoverGridRow && TileTemplate is not null)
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
        if (container is TileRowContainer row && item is ICoverGridRow mediaRow && TileTemplate is { } template)
            row.Prepare(mediaRow, template);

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
        private readonly UniformGrid _tiles = new() { Rows = 1 };
        internal IEnumerable<Control> Tiles => _tiles.Children;
        internal ICoverGridRow? RowItem { get; private set; }
        internal double? BoardProgress { get; set; }
        internal bool SpatialBoard { get; set; }

        protected override Type StyleKeyOverride => typeof(ListBoxItem);

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (this.FindAncestorOfType<CoverGridListBox>() is not { } grid)
                return;
            var progress = BoardProgress ?? (grid.ShowShelf ? 1 : 0);
            if (progress > 0 && _tiles.Children.Count > 0 &&
                _tiles.Children[0].FindDescendantOfType<ShelfBoxView>() is { } cover &&
                cover.TranslatePoint(default, this) is { } origin)
                ShelfDrawing.DrawBoard(context, Bounds.Width, cover.Bounds.Size, origin.Y,
                    ActualThemeVariant == ThemeVariant.Dark, progress, SpatialBoard);
        }

        internal void Prepare(ICoverGridRow row, IDataTemplate template)
        {
            RowItem = row;
            // Reserve the same column slots even in an incomplete last row.
            _tiles.Columns = row.ColumnCount;
            Content = _tiles;
            var children = _tiles.Children;
            while (children.Count > row.ItemCount)
                children.RemoveAt(children.Count - 1);

            for (var column = 0; column < row.ItemCount; column++)
            {
                var item = row.GetItem(column);
                if (column == children.Count)
                {
                    var tile = template.Build(item)
                        ?? throw new InvalidOperationException("The cover tile template must build a control.");
                    tile.DataContext = item;
                    children.Add(tile);
                }
                else
                {
                    children[column].DataContext = item;
                }
            }
        }

        internal void ClearTiles()
        {
            // Clear while bindings are active. The URL binding releases the
            // lease and cancels any old load before a tile can bind a new item.
            BoardProgress = null;
            RowItem = null;
            foreach (var tile in _tiles.Children)
                tile.DataContext = null;
        }
    }
}

public sealed class CoverGridTile : Border
{
    protected override Type StyleKeyOverride => typeof(Border);

    // The desktop artwork and its visibility bindings use the same resolution
    // of the current item's cover path.
    public static readonly StyledProperty<string?> CoverPathProperty =
        AvaloniaProperty.Register<CoverGridTile, string?>(nameof(CoverPath));

    public string? CoverPath { get => GetValue(CoverPathProperty); set => SetValue(CoverPathProperty, value); }

    public static readonly StyledProperty<bool> IsCurrentProperty =
        AvaloniaProperty.Register<CoverGridTile, bool>(nameof(IsCurrent));

    public bool IsCurrent
    {
        get => GetValue(IsCurrentProperty);
        set => SetValue(IsCurrentProperty, value);
    }

    public static readonly StyledProperty<bool> IsCoverlessProperty =
        AvaloniaProperty.Register<CoverGridTile, bool>(nameof(IsCoverless));

    public bool IsCoverless { get => GetValue(IsCoverlessProperty); set => SetValue(IsCoverlessProperty, value); }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsCurrentProperty)
            PseudoClasses.Set(":current", change.GetNewValue<bool>());
        else if (change.Property == IsCoverlessProperty)
            Classes.Set("coverless", change.GetNewValue<bool>());
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        if (e.Pointer.Type != PointerType.Touch && Classes.Contains("shelf"))
            this.FindDescendantOfType<ShelfBoxView>()?.SetHovered(true);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (e.Pointer.Type != PointerType.Touch && Classes.Contains("shelf"))
            this.FindDescendantOfType<ShelfBoxView>()?.SetHovered(false);
    }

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
