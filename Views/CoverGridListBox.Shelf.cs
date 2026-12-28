using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class CoverGridListBox
{
    public static readonly DirectProperty<CoverGridListBox, bool> ShelfActiveProperty =
        AvaloniaProperty.RegisterDirect<CoverGridListBox, bool>(nameof(ShelfActive), list => list.ShelfActive);

    private static readonly SplineEasing ShelfEase = new() { X1 = .2, Y1 = .8, X2 = .2, Y2 = 1 };
    private readonly List<(TileRowContainer Row, ICoverGridRow Item)> _shelfRows = [];
    private readonly List<(ShelfBoxView View, MediaItem Item)> _shelfBoxes = [];
    private readonly List<ShelfBoxView> _movingShelfBoxes = [];
    private OrderedDictionary<(string Title, ShelfMaterial Material, float Aspect, string Culture), ShelfSpineTitle>? _spineTitles;
    private bool _shelfActive;
    private bool _shelfFramePending;
    private double _shelfProgress;
    private double _shelfStart;
    private double _shelfDuration;
    private long _shelfStarted;

    public bool ShelfActive => _shelfActive;

    public CoverGridListBox()
    {
        AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if ((_shelfRows.Count != 0 || _movingShelfBoxes.Count != 0) &&
                e.Source == Scroll && (e.OffsetDelta != default || e.ViewportDelta != default))
                CancelShelfMotion();
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (ShowShelf)
            LoadBoardTexture();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelShelfMotion();
        ReleaseBoardTexture();
        _spineTitles = null;
        base.OnDetachedFromVisualTree(e);
    }

    internal ShelfSpineTitle SpineTitleFor(string title, ShelfPackageModel package)
    {
        const int capacity = 192;
        var key = (title, package.Material, package.Size.Z / package.Size.Y, CultureInfo.CurrentUICulture.Name);
        var titles = _spineTitles ??= new();
        if (titles.TryGetValue(key, out var existing))
            return existing;

        var layout = ShelfDrawing.SpineTitle(title, package);
        if (titles.Count == capacity)
            titles.RemoveAt(0);
        titles.Add(key, layout);
        return layout;
    }

    private void ChangeShelfMode()
    {
        if (ShowShelf)
            LoadBoardTexture();
        var target = ShowShelf ? 1d : 0d;
        var motion = SceneMotion.GetMode(this);
        if (!IsLoaded || motion == SceneMotionMode.Off || _shelfProgress == target ||
            TopLevel.GetTopLevel(this) is not { } root ||
            Scroll is not ScrollViewer scroll || scroll.FindDescendantOfType<ScrollContentPresenter>() is not { } viewport)
        {
            SettleShelf(complete: false);
            return;
        }

        if (_shelfRows.Count == 0)
        {
            foreach (var row in GetRealizedContainers().OfType<TileRowContainer>())
            {
                if (row.RowItem is not { } rowItem || !InViewport(row, viewport)) continue;
                _shelfRows.Add((row, rowItem));
                foreach (var tile in row.Tiles)
                    if (InViewport(tile, viewport) && tile.DataContext is MediaItem item &&
                        tile.FindDescendantOfType<ShelfBoxView>() is { } box)
                        _shelfBoxes.Add((box, item));
            }
            if (_shelfRows.Count == 0)
            {
                SettleShelf(complete: false);
                return;
            }

            SetAndRaise(ShelfActiveProperty, ref _shelfActive, true);
            foreach (var (row, _) in _shelfRows)
                row.SpatialBoard = motion == SceneMotionMode.Full;
            foreach (var (box, _) in _shelfBoxes)
                box.BeginModeTransition(motion == SceneMotionMode.Full, _shelfProgress);
        }
        _shelfStart = _shelfProgress;
        _shelfDuration = (motion == SceneMotionMode.Reduced ? 100 : 240) * Math.Max(.35, Math.Abs(target - _shelfStart));
        _shelfStarted = Stopwatch.GetTimestamp();
        PaintShelfFrame();
        RequestShelfFrame(root);
    }

    private static bool InViewport(Control control, ScrollContentPresenter viewport) =>
        control.TranslatePoint(default, viewport) is { } origin &&
        new Rect(viewport.Bounds.Size).Intersects(new Rect(origin, control.Bounds.Size));

    internal bool IsShelfTileVisible(Control control) =>
        Scroll is ScrollViewer scroll && scroll.FindDescendantOfType<ScrollContentPresenter>() is { } viewport &&
        InViewport(control, viewport);

    private void RequestShelfFrame(TopLevel root)
    {
        if (_shelfFramePending)
            return;
        _shelfFramePending = true;
        root.RequestAnimationFrame(_ =>
        {
            _shelfFramePending = false;
            if (_shelfRows.Count == 0)
                return;
            var elapsed = Stopwatch.GetElapsedTime(_shelfStarted).TotalMilliseconds / _shelfDuration;
            if (elapsed >= 1 || root is Window { WindowState: WindowState.Minimized })
            {
                SettleShelf(complete: true);
                return;
            }
            _shelfProgress = ShelfGeometry.Lerp(_shelfStart, ShowShelf ? 1 : 0, ShelfEase.Ease(elapsed));
            PaintShelfFrame();
            RequestShelfFrame(root);
        });
    }

    private void PaintShelfFrame()
    {
        foreach (var (row, item) in _shelfRows)
        {
            if (!ReferenceEquals(row.RowItem, item)) continue;
            row.BoardProgress = _shelfProgress;
            row.InvalidateVisual();
        }
        foreach (var (box, item) in _shelfBoxes)
            if (ReferenceEquals(box.DataContext, item) && box.IsAttachedToVisualTree())
                box.SetModeProgress(_shelfProgress);
    }

    internal void CancelShelfMotion()
    {
        if (_shelfRows.Count != 0)
            SettleShelf(complete: false);
        while (_movingShelfBoxes.Count != 0)
        {
            var box = _movingShelfBoxes[^1];
            _movingShelfBoxes.RemoveAt(_movingShelfBoxes.Count - 1);
            box.ResetShelfPose();
        }
    }

    internal void TrackShelfPose(ShelfBoxView box, bool affectedByScroll)
    {
        if (!affectedByScroll)
            _movingShelfBoxes.Remove(box);
        else if (!_movingShelfBoxes.Contains(box))
            _movingShelfBoxes.Add(box);
    }

    private void SettleShelf(bool complete)
    {
        _shelfProgress = ShowShelf ? 1 : 0;
        SetAndRaise(ShelfActiveProperty, ref _shelfActive, ShowShelf);
        if (!ShowShelf)
            ReleaseBoardTexture();
        // Include cached and newly realised rows so that none retains a frame from
        // a different viewport or an earlier binding.
        foreach (var row in GetRealizedContainers().OfType<TileRowContainer>())
        {
            row.BoardProgress = null;
            row.InvalidateVisual();
        }
        foreach (var (box, item) in _shelfBoxes)
            if (ReferenceEquals(box.DataContext, item))
                box.EndModeTransition(complete);
        _shelfRows.Clear();
        _shelfBoxes.Clear();
    }
}
