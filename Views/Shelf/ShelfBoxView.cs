using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Views.Shelf;

public sealed class ShelfBoxView : Control
{
    public static readonly StyledProperty<bool> ActiveProperty = AvaloniaProperty.Register<ShelfBoxView, bool>(nameof(Active));
    public static readonly StyledProperty<bool> SelectedProperty = AvaloniaProperty.Register<ShelfBoxView, bool>(nameof(Selected));
    public static readonly StyledProperty<IBrush?> AccentProperty = AvaloniaProperty.Register<ShelfBoxView, IBrush?>(nameof(Accent));
    public static readonly StyledProperty<Image?> FlatImageProperty = AvaloniaProperty.Register<ShelfBoxView, Image?>(nameof(FlatImage));
    public static readonly DirectProperty<ShelfBoxView, double> FlatOpacityProperty =
        AvaloniaProperty.RegisterDirect<ShelfBoxView, double>(nameof(FlatOpacity), view => view.FlatOpacity);
    public bool Active { get => GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public bool Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    public IBrush? Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }
    public Image? FlatImage { get => GetValue(FlatImageProperty); set => SetValue(FlatImageProperty, value); }
    public double FlatOpacity => _flatOpacity;

    private enum Surface { Front, Side, Back, Box, Screenshot, Logo }
    private static int _leases;
    private static int _animated;
    private static readonly Color DefaultAccent = Color.FromRgb(93, 171, 235);
    private static readonly IBrush DefaultSelection = SelectionBrush(DefaultAccent);
    private readonly AsyncImageHelper.BitmapLease?[] _images = new AsyncImageHelper.BitmapLease?[6];
    private readonly Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> _acquire;
    private CancellationTokenSource? _load;
    private MediaItem? _item;
    private ShelfArtwork? _artwork;
    private CoverGridListBox? _shelfGrid;
    private bool _attached;
    private bool _hover;
    private bool _hasShelfPose;
    private bool _animating;
    private bool _framePending;
    private long _loadGeneration;
    private Pose _pose = new(40, 0, 1);
    private Pose _start;
    private Pose _end;
    private long _started;
    private int _duration;
    private FormattedText? _title;
    private FormattedText? _description;
    private Color _color;
    private (Color Color, IBrush? Brush) _selection;
    private double _flatOpacity = 1;
    private double? _modeProgress;
    private bool _spatialMode;
    private Rect _flatRect;
    private ShelfDrawing.OriginalBase? _originalBase;

    private readonly record struct Pose(double Yaw, double Pitch, double Zoom);

    public ShelfBoxView() : this(AsyncImageHelper.AcquireShelfBitmapAsync) { }

    internal ShelfBoxView(Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire) => _acquire = acquire;

    internal Bitmap? FrontArtwork => FlatImage?.Source as Bitmap ?? ImageFor(Surface.Front);
    internal bool IsDetail { get; init; }
    internal bool ShowsOriginal { get; private set; }
    internal bool HasOriginal => ImageFor(Surface.Box) != null;
    internal event Action? OriginalAvailabilityChanged;
    internal static (int Leases, int Animations) Usage => (Volatile.Read(ref _leases), Volatile.Read(ref _animated));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Rebind();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _attached = false;
        Rebind();
        _shelfGrid = null;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Rebind();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ActiveProperty)
        {
            Rebind();
            UpdateFlatOpacity();
        }
        else if (change.Property == FlatImageProperty && _item != null)
        {
            WatchFlatImage(change.GetOldValue<Image?>(), change.GetNewValue<Image?>());
            RefreshArt();
        }
        else if (change.Property == SelectedProperty && _attached && Active && !IsDetail)
            UseShelfPose();
        else if (change.Property == AccentProperty && Selected)
            InvalidateVisual();
    }

    internal void SetHovered(bool over)
    {
        if (_hover == over || IsDetail)
            return;
        _hover = over;
        UpdateShelfPoseTracking();
        if (Active && _item != null)
            UseShelfPose();
    }

    internal void BeginModeTransition(bool spatial, double progress)
    {
        StopAnimation();
        _spatialMode = spatial;
        // The flat Image stays arranged inside its original border even in 3D.
        // Both views fill the same grid; its origin is usable before the shelf's first arrange.
        var image = FlatImage;
        _flatRect = image?.Source is { } source && this.GetVisualParent() is { } parent &&
            image.TranslatePoint(default, parent) is { } origin
            ? ShelfDrawing.Fit(source.Size, new Rect(origin, image.Bounds.Size))
            : default;
        _modeProgress = progress;
    }

    internal void SetModeProgress(double progress)
    {
        // A pending frame can outlive a binding even if the same item comes back.
        if (_modeProgress == null)
            return;
        _modeProgress = progress;
        UpdateFlatOpacity();
        InvalidateVisual();
    }

    internal void EndModeTransition(bool complete)
    {
        if (_modeProgress == null)
            return;
        _modeProgress = null;
        UpdateFlatOpacity();
        if (complete)
            UseShelfPose();
        else
            ResetShelfPose();
        InvalidateVisual();
    }

    internal void ResetShelfPose()
    {
        _hover = false;
        StopAnimation();
        UpdateShelfPoseTracking();
        var pose = ShelfPose();
        if (pose != _pose)
        {
            _pose = pose;
            InvalidateVisual();
        }
    }

    // A fully entered hover still needs resetting on scroll after its frame
    // callback has stopped. Rebinding and detaching retire both kinds of state.
    private void UpdateShelfPoseTracking() =>
        _shelfGrid?.TrackShelfPose(this, _attached && _item != null && (_hover || _animating));

    private void UpdateFlatOpacity()
    {
        var opacity = _modeProgress is { } t ? (_spatialMode && t > 0 ? 0 : 1 - t) : Active ? 0 : 1;
        SetAndRaise(FlatOpacityProperty, ref _flatOpacity, opacity);
    }

    internal void ShowOriginal(bool value)
    {
        ShowsOriginal = value && HasOriginal;
        InvalidateVisual();
    }

    internal void Rotate(double yaw, double pitch)
    {
        if (ShowsOriginal)
            return;
        StopAnimation();
        _pose = _pose with { Yaw = Math.IEEERemainder(_pose.Yaw + yaw, 360), Pitch = Math.Clamp(_pose.Pitch + pitch, -80, 80) };
        InvalidateVisual();
    }

    internal void Zoom(double factor)
    {
        StopAnimation();
        _pose = _pose with { Zoom = Math.Clamp(_pose.Zoom * factor, .65, 2.8) };
        InvalidateVisual();
    }

    internal void Flip()
    {
        if (!ShowsOriginal)
            AnimateTo(_pose with { Yaw = _pose.Yaw + 180 }, 350);
    }

    internal void ResetPose() => AnimateTo(new(20, 10, 1), 160);

    private void Rebind()
    {
        var next = _attached && Active ? DataContext as MediaItem : null;
        if (ReferenceEquals(_item, next))
            return;
        if (_item != null)
        {
            _item.PropertyChanged -= OnItemChanged;
            WatchFlatImage(FlatImage, null);
        }
        _item = next;
        StopAnimation();
        _modeProgress = null;
        UpdateFlatOpacity();
        _hasShelfPose = false;
        _hover = false;
        UpdateShelfPoseTracking();
        ShowsOriginal = false;
        _pose = IsDetail ? new(20, 10, 1) : ShelfPose();
        if (_item != null)
        {
            if (!IsDetail)
                _shelfGrid ??= this.FindAncestorOfType<CoverGridListBox>();
            _item.PropertyChanged += OnItemChanged;
            WatchFlatImage(null, FlatImage);
        }
        RefreshArt();
    }

    private void WatchFlatImage(Image? previous, Image? next)
    {
        if (previous != null) previous.PropertyChanged -= OnFlatImageChanged;
        if (next != null) next.PropertyChanged += OnFlatImageChanged;
    }

    private void OnFlatImageChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Image.SourceProperty)
            InvalidateVisual();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaItem.PrimaryCoverPath) or nameof(MediaItem.HasTransientAssetPreviews) or
            nameof(MediaItem.Title) || IsDetail && e.PropertyName is nameof(MediaItem.PrimaryScreenshotPath) or
            nameof(MediaItem.PrimaryLogoPath) or nameof(MediaItem.Description))
            RefreshArt();
    }

    private void RefreshArt()
    {
        var generation = ++_loadGeneration;
        var hadOriginal = HasOriginal;
        _originalBase = null;
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        for (var index = 0; index < _images.Length; index++)
        {
            if (_images[index] is not { } old) continue;
            old.Dispose();
            Interlocked.Decrement(ref _leases);
            _images[index] = null;
        }
        if (hadOriginal)
        {
            ShowsOriginal = false;
            OriginalAvailabilityChanged?.Invoke();
        }
        _artwork = _item == null ? null : ShelfArtwork.For(_item);
        _title = null;
        _description = null;
        InvalidateVisual();
        if (_item is not { } item || _artwork is not { } art)
            return;
        _title = ShelfDrawing.Text(item.Title, 23, 174, 95);
        _description = IsDetail && !string.IsNullOrWhiteSpace(item.Description)
            ? ShelfDrawing.Text(item.Description, 14, 176, 76, bold: false) : null;
        _color = ShelfDrawing.Surface(item.Title);
        // No file work occurs during rendering. At most the realised tiles and the
        // current inspector issue requests, all through the existing shared cache.
        int? FrontWidth() => IsDetail ? null : TopLevel.GetTopLevel(this)?.RenderScaling > 1.5 ? 500 : 300;
        if (art.Box != null)
            Add(Surface.Box, art.Box, FrontWidth());
        if (FlatImage == null)
            Add(Surface.Front, item.PrimaryCoverPath, FrontWidth());
        Add(Surface.Side, art.Side, IsDetail ? null : 100);
        if (IsDetail)
        {
            Add(Surface.Back, art.Back, null);
            Add(Surface.Screenshot, item.PrimaryScreenshotPath, 700);
            if (string.IsNullOrWhiteSpace(item.PrimaryScreenshotPath))
                Add(Surface.Logo, item.PrimaryLogoPath, 400);
        }

        void Add(Surface surface, string? path, int? width)
        {
            if (!string.IsNullOrWhiteSpace(path))
                _ = LoadAsync(surface, path, width, item, generation, (_load ??= new CancellationTokenSource()).Token);
        }
    }

    private async Task LoadAsync(Surface surface, string path, int? width, MediaItem item, long generation, CancellationToken token)
    {
        AsyncImageHelper.BitmapLease? lease = null;
        try
        {
            lease = await _acquire(path, width, item.HasTransientAssetPreviews, token);
            if (lease == null || token.IsCancellationRequested || generation != _loadGeneration ||
                !ReferenceEquals(_item, item) || !_attached || !Active)
                return;
            if (surface == Surface.Box && !IsDetail)
                _originalBase = ShelfDrawing.GetOriginalBase(lease.Bitmap);
            _images[(int)surface] = lease;
            Interlocked.Increment(ref _leases);
            lease = null;
            if (surface == Surface.Box)
                OriginalAvailabilityChanged?.Invoke();
            InvalidateVisual();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { lease?.Dispose(); }
    }

    public override void Render(DrawingContext dc)
    {
        base.Render(dc);
        if (_item == null || _artwork == null || _title == null || !Active)
            return;
        var size = Bounds.Size;
        var box = ImageFor(Surface.Box);
        if (!IsDetail)
        {
            if (size.Width >= 1 && size.Height >= 1)
            {
                if (!_hasShelfPose)
                {
                    _pose = ShelfPose();
                    _hasShelfPose = true;
                }
                RenderShelf(dc, size, box, _artwork, _title);
            }
            return;
        }
        dc.FillRectangle(Brushes.Transparent, new Rect(size));
        if (box != null && ShowsOriginal)
        {
            var width = size.Width * .87 * _pose.Zoom;
            var height = size.Height * .92 * _pose.Zoom;
            var fit = ShelfDrawing.Fit(box.Size, new((size.Width-width)/2, (size.Height-height)/2, width, height));
            dc.DrawImage(box, new Rect(box.Size), fit);
            return;
        }
        foreach (var face in ShelfGeometry.Project(_artwork.Kind, size, _pose.Yaw, _pose.Pitch, _pose.Zoom))
        {
            var bitmap = face.Side switch
            {
                ShelfFace.Front => ImageFor(Surface.Front),
                ShelfFace.Back => ImageFor(Surface.Back),
                ShelfFace.Left or ShelfFace.Right => ImageFor(Surface.Side),
                _ => null
            };
            ShelfDrawing.DrawFace(dc, face, _artwork.Kind, _color, bitmap,
                ImageFor(Surface.Screenshot), ImageFor(Surface.Logo), _title, _description);
        }
    }

    private void RenderShelf(DrawingContext dc, Size size, Bitmap? original, ShelfArtwork art, FormattedText title)
    {
        var t = _modeProgress ?? 1;
        if (t <= 0)
            return;
        var progress = _modeProgress != null && !_spatialMode ? 1 : t;
        using var fade = dc.PushOpacity(_modeProgress != null && !_spatialMode ? t : 1);
        if (Selected)
        {
            using var highlight = dc.PushOpacity(progress);
            dc.DrawEllipse(GetSelectionBrush(), null, new(size.Width / 2, size.Height * .48), size.Width * .45, size.Height * .43);
        }

        var contact = ShelfDrawing.ContactOpacity(progress);
        var front = FrontArtwork;
        var package = ShelfGeometry.Dimensions(art.Kind);
        var aspect = front?.Size ?? new Size(package.X, package.Y);
        var flat = _flatRect.Width > 0 && _flatRect.Height > 0
            ? _flatRect : ShelfDrawing.Fit(aspect, new Rect(size).Deflate(size.Width * .08));

        if (art.Box != null)
        {
            var side = Math.Min(size.Width, size.Height);
            var destination = new Rect(0, 0, side * .84 * _pose.Zoom, side * .76 * _pose.Zoom);
            var support = _originalBase;
            var originalFit = original != null && support != null
                ? ShelfGeometry.FitOriginal(size, original.Size, support.Bottom, support.Span, _pose.Zoom)
                : default;
            var stand = support != null ? originalFit.Y + originalFit.Height * support.Bottom : ShelfGeometry.StandLine(size.Height);
            var foot = ShelfGeometry.Lerp(flat.Bottom, stand, progress);
            var center = ShelfGeometry.Lerp(flat.Center.X, size.Width / 2, progress);
            var blend = original != null && _originalBase != null ? Math.Clamp((progress - .55) / .45, 0, 1) : 0;
            if (original != null && support != null)
            {
                var height = ShelfGeometry.Lerp(flat.Height, originalFit.Height, progress);
                var width = height * originalFit.Width / originalFit.Height;
                var position = new Rect(center - width / 2, foot - height * support.Bottom, width, height);
                support.DrawShadow(dc, position, contact * blend);
                using var opacity = dc.PushOpacity(blend);
                dc.DrawImage(original, new Rect(original.Size), position);
            }
            if (blend < 1 && front != null)
            {
                var fit = ShelfDrawing.Fit(front.Size, destination);
                var width = ShelfGeometry.Lerp(flat.Width, fit.Width, progress);
                var height = ShelfGeometry.Lerp(flat.Height, fit.Height, progress);
                var move = new Rect(center - width / 2, foot - height, width, height);
                using var opacity = dc.PushOpacity(1 - blend);
                dc.DrawImage(front, new Rect(front.Size), move);
            }
            else if (original == null)
            {
                dc.DrawText(title, new Point(size.Width * .12, size.Height * .55));
            }
            return;
        }

        var box = ShelfGeometry.Upright(size, flat, aspect, art.Kind, _pose.Yaw, _pose.Zoom, progress);
        ShelfDrawing.Shadow(dc, box, contact);
        if (box.Spine is { } spine)
            ShelfDrawing.DrawFace(dc, new(ShelfFace.Left, spine, 0, .74f), art.Kind, _color,
                ImageFor(Surface.Side), null, null, title, null);
        if (box.Front is { } projection)
        {
            using var fallback = dc.PushOpacity(front == null ? progress : 1);
            ShelfDrawing.DrawUprightFront(dc, projection, front, _color, title, progress);
        }
    }

    private Bitmap? ImageFor(Surface surface) => _images[(int)surface]?.Bitmap;

    private IBrush GetSelectionBrush()
    {
        if (Accent is not ISolidColorBrush accent || accent.Color == DefaultAccent)
            return DefaultSelection;
        if (_selection.Brush == null || _selection.Color != accent.Color)
            _selection = (accent.Color, SelectionBrush(accent.Color));
        return _selection.Brush!;
    }

    private static IBrush SelectionBrush(Color color) => new RadialGradientBrush
    {
        GradientStops = [new(Color.FromArgb(78, color.R, color.G, color.B), 0), new(Colors.Transparent, 1)]
    }.ToImmutable();

    private Pose ShelfPose() => Selected ? new(0, 0, 1.065) :
        _hover && SceneMotion.GetMode(this) == SceneMotionMode.Full ? new(5, 0, 1.04) : new(40, 0, 1);

    private void UseShelfPose()
    {
        if (Active && _hasShelfPose && _modeProgress == null)
            AnimateTo(ShelfPose(), 180);
    }

    private void AnimateTo(Pose pose, int duration)
    {
        if (_pose == pose)
        {
            StopAnimation();
            return;
        }
        if (SceneMotion.GetMode(this) != SceneMotionMode.Full || TopLevel.GetTopLevel(this) is not { } root ||
            (_shelfGrid is { } grid && !grid.IsShelfTileVisible(this)))
        {
            StopAnimation();
            _pose = pose;
            InvalidateVisual();
            return;
        }
        _start = _pose;
        _end = pose;
        _duration = duration;
        _started = Stopwatch.GetTimestamp();
        if (!_animating)
        {
            _animating = true;
            Interlocked.Increment(ref _animated);
            UpdateShelfPoseTracking();
        }
        RequestFrame(root);
    }

    private void RequestFrame(TopLevel root)
    {
        if (_framePending)
            return;
        _framePending = true;
        root.RequestAnimationFrame(_ =>
        {
            _framePending = false;
            if (!_animating || !_attached)
                return;
            if (root is Window { WindowState: WindowState.Minimized })
            {
                _pose = _end;
                StopAnimation();
                return;
            }
            var progress = Math.Min(1, Stopwatch.GetElapsedTime(_started).TotalMilliseconds / _duration);
            var eased = 1 - Math.Pow(1 - progress, 3);
            _pose = new(Interpolate(_start.Yaw, _end.Yaw), Interpolate(_start.Pitch, _end.Pitch), Interpolate(_start.Zoom, _end.Zoom));
            InvalidateVisual();
            if (progress >= 1) StopAnimation();
            else RequestFrame(root);
            double Interpolate(double from, double to) => from + (to - from) * eased;
        });
    }

    private void StopAnimation()
    {
        if (!_animating) return;
        _animating = false;
        Interlocked.Decrement(ref _animated);
        UpdateShelfPoseTracking();
    }
}
