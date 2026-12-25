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
    public bool Active { get => GetValue(ActiveProperty); set => SetValue(ActiveProperty, value); }
    public bool Selected { get => GetValue(SelectedProperty); set => SetValue(SelectedProperty, value); }
    public IBrush? Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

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
    private bool _attached;
    private bool _hover;
    private bool _animating;
    private bool _framePending;
    private long _loadGeneration;
    private Pose _pose = new(26, 7, 1);
    private Pose _start;
    private Pose _end;
    private long _started;
    private int _duration;
    private FormattedText? _title;
    private FormattedText? _description;
    private Color _color;
    private (Color Color, IBrush? Brush) _selection;

    private readonly record struct Pose(double Yaw, double Pitch, double Zoom);

    public ShelfBoxView() : this(AsyncImageHelper.AcquireShelfBitmapAsync) { }

    internal ShelfBoxView(Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire) => _acquire = acquire;

    internal Bitmap? FrontArtwork => ImageFor(Surface.Front);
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
            Rebind();
        else if (change.Property == SelectedProperty && _attached && Active && !IsDetail)
            UseShelfPose(160);
        else if (change.Property == AccentProperty && Selected)
            InvalidateVisual();
    }

    internal void SetHovered(bool over)
    {
        if (_hover == over || IsDetail)
            return;
        _hover = over;
        if (Active && _item != null)
            UseShelfPose(120);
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
            _item.PropertyChanged -= OnItemChanged;
        _item = next;
        StopAnimation();
        _hover = false;
        ShowsOriginal = false;
        _pose = IsDetail ? new(20, 10, 1) : ShelfPose();
        if (_item != null)
            _item.PropertyChanged += OnItemChanged;
        RefreshArt();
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
        _load = new CancellationTokenSource();
        var token = _load.Token;
        // No file work occurs during rendering. At most the realised tiles and the
        // current inspector issue requests, all through the existing shared cache.
        int? frontWidth = IsDetail ? null : TopLevel.GetTopLevel(this)?.RenderScaling > 1.5 ? 500 : 300;
        Add(Surface.Box, art.Box, frontWidth);
        Add(Surface.Front, item.PrimaryCoverPath, frontWidth);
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
                _ = LoadAsync(surface, path, width, item, generation, token);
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
        if (IsDetail)
            dc.FillRectangle(Brushes.Transparent, new Rect(size));
        var box = ImageFor(Surface.Box);
        if (!IsDetail)
        {
            if (Selected)
                dc.DrawEllipse(GetSelectionBrush(), null, new(size.Width / 2, size.Height*.52), size.Width * .45, size.Height * .46);
            ShelfDrawing.Shadow(dc, size, _artwork.Kind, box != null);
        }
        if (box != null && (!IsDetail || ShowsOriginal))
        {
            var width = size.Width * .87 * (IsDetail ? _pose.Zoom : Math.Min(1.065, _pose.Zoom));
            var height = size.Height * (IsDetail ? .92 : .80) * _pose.Zoom;
            var fit = ShelfDrawing.Fit(box.Size, new((size.Width-width)/2, (size.Height-height)/2, width, height));
            if (!IsDetail)
                fit = fit.WithY(ShelfGeometry.StandLine(size.Height) - fit.Height);
            dc.DrawImage(box, new Rect(box.Size), fit);
            return;
        }
        foreach (var face in ShelfGeometry.Project(_artwork.Kind, size, _pose.Yaw, _pose.Pitch, _pose.Zoom, !IsDetail))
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

    private Pose ShelfPose() => Selected ? new(5, 6, 1.065) :
        _hover && SceneMotion.GetMode(this) == SceneMotionMode.Full ? new(15, 7, 1.04) : new(26, 7, 1);

    private void UseShelfPose(int duration) => AnimateTo(ShelfPose(), duration);

    private void AnimateTo(Pose pose, int duration)
    {
        if (SceneMotion.GetMode(this) != SceneMotionMode.Full || TopLevel.GetTopLevel(this) is not { } root)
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
    }
}
