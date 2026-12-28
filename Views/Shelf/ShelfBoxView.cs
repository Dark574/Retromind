using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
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
using Retromind.Services.GameSystems;
using Retromind.ViewModels;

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

    private enum Surface { Side, Box, SpineLogo }
    private static int _leases;
    private static int _animated;
    private static readonly Color DefaultAccent = Color.FromRgb(93, 171, 235);
    private static readonly IBrush DefaultSelection = SelectionBrush(DefaultAccent);
    private readonly AsyncImageHelper.BitmapLease?[] _images = new AsyncImageHelper.BitmapLease?[3];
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
    private MediaItem? _artRefreshTarget;
    private bool _showOriginalRequested;
    private bool _originalPending;
    private string? _originalPath;
    private bool _modelArtRequested;
    private Pose _pose = new(40, 0, 1);
    private Pose _start;
    private Pose _end;
    private long _started;
    private int _duration;
    private FormattedText? _title;
    private ShelfSpineTitle? _spineTitle;
    private Rect _spineLogoSource;
    private ShelfSpineEdges? _spineEdges;
    private ShelfPackageModel _package;
    private ShelfFrontArtwork? _front;
    private ShelfBackArtwork? _back;
    private IImage? _backCover;
    private Color _color;
    private (Color Color, IBrush? Brush) _selection;
    private double _flatOpacity = 1;
    private double? _modeProgress;
    private bool _spatialMode;
    private Rect _flatRect;
    private ShelfDrawing.OriginalBase? _originalBase;
    private ShelfArtwork? _editorArtwork;
    private ShelfBoardKind? _editorBoard;
    private Bitmap? _editorBoardTexture;

    private readonly record struct Pose(double Yaw, double Pitch, double Zoom);

    public ShelfBoxView() : this(AsyncImageHelper.AcquireShelfBitmapAsync) { }

    internal ShelfBoxView(Func<string, int?, bool, CancellationToken, Task<AsyncImageHelper.BitmapLease?>> acquire) => _acquire = acquire;

    internal IImage? FrontArtwork => FlatImage?.Source ?? _front?.Image;
    internal ShelfFrontKind? FrontKind => (FlatImage as ShelfFrontImage)?.Kind ?? _front?.Kind;
    internal bool IsDetail { get; init; }
    internal DesktopShelfPreferences? ShelfPreferences { get; init; }
    internal string? InitialOriginalPath { get; init; }
    internal bool ShowsOriginal { get; private set; }
    internal bool HasOriginal => ImageFor(Surface.Box) != null;
    internal bool WaitsForOriginal => _showOriginalRequested && _originalPending;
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
        StopAnimation();
        _showOriginalRequested = value;
        ShowsOriginal = value && HasOriginal;
        if (!ShowsOriginal && !WaitsForOriginal)
            EnsureModelArtwork();
        InvalidateVisual();
    }

    internal string? VisibleOriginalPath(MediaItem item) =>
        !IsDetail && Active && ReferenceEquals(_item, item) && _originalBase != null && IsEffectivelyVisible &&
        _shelfGrid?.IsShelfTileVisible(this) != false &&
        (_modeProgress is not { } progress || progress >= (_spatialMode ? .775 : .5))
            ? _originalPath : null;

    internal void Rotate(double yaw, double pitch)
    {
        if (ShowsOriginal || WaitsForOriginal)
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
        if (!ShowsOriginal && !WaitsForOriginal)
            AnimateTo(_pose with { Yaw = _pose.Yaw + 180 }, 350);
    }

    internal void ResetPose() => AnimateTo(ShowsOriginal || WaitsForOriginal
        ? _pose with { Zoom = 1 } : new(20, 10, 1), 160);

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
        _artRefreshTarget = null;
        StopAnimation();
        _modeProgress = null;
        UpdateFlatOpacity();
        _hasShelfPose = false;
        _hover = false;
        UpdateShelfPoseTracking();
        ShowsOriginal = false;
        _showOriginalRequested = next != null && IsDetail && InitialOriginalPath != null;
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
            UpdateColor();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MediaItem.Title) && _item != null)
        {
            _title = ShelfDrawing.Text(_item.Title, 23, 174, 95);
            _spineTitle = null;
        }

        if (e.PropertyName is nameof(MediaItem.PrimaryBox3DPath) or nameof(MediaItem.PrimaryCoverSpinePath) or
            nameof(MediaItem.PrimaryLogoPath) or nameof(MediaItem.HasTransientAssetPreviews) ||
            IsDetail && _editorArtwork == null && e.PropertyName == nameof(MediaItem.PrimaryCoverBackPath) ||
            FlatImage == null && (e.PropertyName is nameof(MediaItem.PrimaryCoverPath) or nameof(MediaItem.PrimaryWallpaperPath) or
            nameof(MediaItem.HasTransientAssetPreviews) or nameof(MediaItem.PrimaryScreenshotPath) or nameof(MediaItem.PrimaryLogoPath) ||
            e.PropertyName == nameof(MediaItem.Title) && FrontKind != ShelfFrontKind.Original))
            QueueArtRefresh();
        else if (IsDetail && _item != null && e.PropertyName is nameof(MediaItem.Description) or nameof(MediaItem.Developer) or
            nameof(MediaItem.Publisher) or nameof(MediaItem.ReleaseDate) or nameof(MediaItem.Genre) or nameof(MediaItem.Platform))
            UpdateColor();
        else if (e.PropertyName == nameof(MediaItem.Title))
            InvalidateVisual();
    }

    private void QueueArtRefresh()
    {
        if (_item is not { } binding || ReferenceEquals(_artRefreshTarget, binding))
            return;
        _artRefreshTarget = binding;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(binding, _artRefreshTarget))
                return;
            _artRefreshTarget = null;
            if (ReferenceEquals(binding, _item))
                RefreshArt();
        });
    }

    private void RefreshArt()
    {
        var generation = ++_loadGeneration;
        _originalBase = null;
        _originalPath = null;
        _modelArtRequested = false;
        _spineLogoSource = default;
        _spineEdges = null;
        _spineTitle = null;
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
        if (_front is { } front)
        {
            Interlocked.Add(ref _leases, -front.LeaseCount);
            front.Dispose();
            _front = null;
        }
        if (_back is { } back)
        {
            Interlocked.Add(ref _leases, -back.LeaseCount);
            back.Dispose();
            _back = null;
        }
        _backCover = null;
        ShowsOriginal = false;
        _originalPending = false;
        _artwork = ResolveArtwork();
        _title = null;
        InvalidateVisual();
        if (_item is not { } item || _artwork is not { } art)
        {
            OriginalAvailabilityChanged?.Invoke();
            return;
        }
        _package = ShelfPackageModel.Resolve(art);
        _title = ShelfDrawing.Text(item.Title, 23, 174, 95);
        UpdateColor();

        _originalPending = art.AllowOriginal && (art.Box != null || item.Assets.Any(asset => asset.Type == AssetType.Box3D));
        OriginalAvailabilityChanged?.Invoke();
        if (!_originalPending || IsDetail && !_showOriginalRequested)
            EnsureModelArtwork();
        if (_originalPending)
            _ = LoadOriginalAsync(LoadToken());

        async Task LoadOriginalAsync(CancellationToken token)
        {
            await LoadAsync(Surface.Box, AssetType.Box3D, art.Box, FrontWidth(), item, generation, token,
                ShelfSpineArtwork.HasVisibleArt, InitialOriginalPath);
            if (token.IsCancellationRequested || generation != _loadGeneration)
                return;
            _originalPending = false;
            ShowsOriginal = IsDetail && _showOriginalRequested && HasOriginal;
            if (!HasOriginal || IsDetail && !ShowsOriginal)
                EnsureModelArtwork();
            OriginalAvailabilityChanged?.Invoke();
            InvalidateVisual();
        }
    }

    private CancellationToken LoadToken() => (_load ??= new CancellationTokenSource()).Token;

    private int? FrontWidth() => IsDetail ? null : TopLevel.GetTopLevel(this)?.RenderScaling > 1.5 ? 500 : 300;

    private void EnsureModelArtwork()
    {
        if (_modelArtRequested || _item is not { } item || _artwork is not { } art)
            return;

        _modelArtRequested = true;
        var token = LoadToken();
        var generation = _loadGeneration;
        if (FlatImage == null)
            _ = LoadFrontAsync(item, FrontWidth(), token);
        if (IsDetail && _editorArtwork == null)
            _ = LoadBackAsync(item, art.Back, token);
        _ = LoadSpineAsync();

        async Task LoadSpineAsync()
        {
            if (art.Side != null || item.Assets.Any(asset => asset.Type == AssetType.CoverSpine))
                await LoadAsync(Surface.Side, AssetType.CoverSpine, art.Side, IsDetail ? null : 100, item, generation, token,
                    bitmap => ShelfSpineEdges.For(bitmap).HasArt);
            if (token.IsCancellationRequested || generation != _loadGeneration || ImageFor(Surface.Side) != null ||
                !ShelfSystemPackaging.IsGameModel(art.Kind))
                return;
            if (item.Assets.Any(asset => asset.Type == AssetType.Logo))
                await LoadAsync(Surface.SpineLogo, AssetType.Logo, null, IsDetail ? 600 : 300, item, generation, token,
                    bitmap => ShelfSpineArtwork.GetVisibleBounds(bitmap) != null);
        }
    }

    private ShelfArtwork? ResolveArtwork() => _item is { } item
        ? _editorArtwork ?? ShelfArtwork.For(item, ShelfPreferences ?? _shelfGrid?.ShelfPreferences, IsDetail)
        : null;

    internal void UpdateEditorPreview(ShelfArtwork? artwork, ShelfBoardKind? board = null, Bitmap? texture = null)
    {
        var usesEditorArtwork = _editorArtwork != null;
        _editorArtwork = artwork;
        _editorBoard = board;
        _editorBoardTexture = texture;
        if (usesEditorArtwork != (artwork != null) && _item != null)
            RefreshArt();
        else
            RefreshAppearance();
        InvalidateVisual();
    }

    internal void RefreshAppearance()
    {
        if (ResolveArtwork() is not { } artwork || artwork == _artwork)
            return;

        if (artwork.Box != _artwork?.Box || artwork.Side != _artwork?.Side || artwork.Back != _artwork?.Back ||
            artwork.AllowOriginal != _artwork?.AllowOriginal ||
            _artwork is { } previous && ShelfSystemPackaging.IsGameModel(previous.Kind) != ShelfSystemPackaging.IsGameModel(artwork.Kind))
        {
            RefreshArt();
            return;
        }

        _artwork = artwork;
        _package = ShelfPackageModel.Resolve(artwork);
        _spineTitle = null;
        InvalidateVisual();
    }

    private void UpdateColor()
    {
        if (_item is { } item)
        {
            _color = (FlatImage as ShelfFrontImage)?.CoverColor ?? _front?.Color ?? ShelfPalette.ForId(item.Id);
            _backCover = _back?.Create(item, _color);
        }
        InvalidateVisual();
    }

    private async Task LoadFrontAsync(MediaItem item, int? width, CancellationToken token)
    {
        ShelfFrontArtwork? art = null;
        try
        {
            art = await ShelfFrontArtwork.LoadAsync(item, width, _acquire, token);
            if (token.IsCancellationRequested)
                return;
            _front = art;
            Interlocked.Add(ref _leases, art.LeaseCount);
            art = null;
            UpdateColor();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { art?.Dispose(); }
    }

    private async Task LoadBackAsync(MediaItem item, string? path, CancellationToken token)
    {
        ShelfBackArtwork? art = null;
        try
        {
            art = await ShelfBackArtwork.LoadAsync(item, path, _acquire, token);
            if (token.IsCancellationRequested)
                return;
            _back = art;
            Interlocked.Add(ref _leases, art.LeaseCount);
            art = null;
            UpdateColor();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { art?.Dispose(); }
    }

    private async Task LoadAsync(Surface surface, AssetType type, string? path, int? width, MediaItem item,
        long generation, CancellationToken token, Func<Bitmap, bool> isUsable, string? preferredPath = null)
    {
        AsyncImageHelper.BitmapLease? lease = null;
        try
        {
            string? loadedPath = null;
            lease = await ShelfAssetImage.LoadAsync(item, type, path, width, _acquire, token, preferredPath, isUsable,
                candidate => loadedPath = candidate);
            if (lease == null || token.IsCancellationRequested || generation != _loadGeneration ||
                !ReferenceEquals(_item, item) || !_attached || !Active)
                return;
            if (surface == Surface.Box)
            {
                _originalPath = loadedPath;
                if (!IsDetail)
                    _originalBase = ShelfDrawing.GetOriginalBase(lease.Bitmap);
            }
            else if (surface == Surface.SpineLogo)
                _spineLogoSource = ShelfSpineArtwork.GetVisibleBounds(lease.Bitmap)!.Value;
            else if (surface == Surface.Side)
                _spineEdges = ShelfSpineEdges.For(lease.Bitmap);
            _images[(int)surface] = lease;
            Interlocked.Increment(ref _leases);
            lease = null;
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
        if (_editorBoard is { } board)
        {
            ShelfDrawing.DrawBoard(dc, size.Width, size, 0,
                ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark, 1, false, board, _editorBoardTexture);
            RenderShelf(dc, size, null, _title);
            return;
        }
        if (!IsDetail)
        {
            if (size.Width >= 1 && size.Height >= 1)
            {
                if (!_hasShelfPose)
                {
                    _pose = ShelfPose();
                    _hasShelfPose = true;
                }
                RenderShelf(dc, size, box, _title);
            }
            return;
        }
        dc.FillRectangle(Brushes.Transparent, new Rect(size));
        if (WaitsForOriginal)
            return;
        if (box != null && ShowsOriginal)
        {
            var width = size.Width * .87 * _pose.Zoom;
            var height = size.Height * .92 * _pose.Zoom;
            var fit = ShelfDrawing.Fit(box.Size, new((size.Width-width)/2, (size.Height-height)/2, width, height));
            dc.DrawImage(box, new Rect(box.Size), fit);
            return;
        }
        foreach (var face in ShelfGeometry.Project(_package, size, _pose.Yaw, _pose.Pitch, _pose.Zoom))
        {
            if (face.Side == ShelfFace.Left)
            {
                DrawSpine(dc, face, _title, _package.Size.X / _package.Size.Y, 1);
                continue;
            }
            var artwork = face.Side switch
            {
                ShelfFace.Front => FrontArtwork,
                ShelfFace.Back => _backCover,
                _ => null
            };
            ShelfDrawing.DrawFace(dc, face, _package, _color, artwork, _title, _package.Size.X / _package.Size.Y,
                frontKind: face.Side == ShelfFace.Front ? FrontKind : null);
        }
    }

    private void RenderShelf(DrawingContext dc, Size size, Bitmap? original, FormattedText title)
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

        var contact = _shelfGrid?.HasShelfBoard == false || _editorBoard == ShelfBoardKind.None
            ? 0 : ShelfDrawing.ContactOpacity(progress);
        var front = FrontArtwork;
        var package = _package.Size;
        var aspect = front?.Size ?? new Size(package.X, package.Y);
        var flat = _flatRect.Width > 0 && _flatRect.Height > 0
            ? _flatRect : ShelfDrawing.Fit(aspect, new Rect(size).Deflate(size.Width * .08));

        if (original != null && _originalBase is { } support)
        {
            var originalFit = ShelfGeometry.FitOriginal(size, original.Size, support.Bottom, support.Span, _pose.Zoom);
            var stand = originalFit.Y + originalFit.Height * support.Bottom;
            var foot = ShelfGeometry.Lerp(flat.Bottom, stand, progress);
            var center = ShelfGeometry.Lerp(flat.Center.X, size.Width / 2, progress);
            var blend = Math.Clamp((progress - .55) / .45, 0, 1);
            var height = ShelfGeometry.Lerp(flat.Height, originalFit.Height, progress);
            var width = height * originalFit.Width / originalFit.Height;
            var position = new Rect(center - width / 2, foot - height * support.Bottom, width, height);
            if (contact > 0)
                support.DrawShadow(dc, position, contact * blend);
            using (dc.PushOpacity(blend))
                dc.DrawImage(original, new Rect(original.Size), position);
            if (blend < 1 && front != null)
            {
                var fit = ShelfDrawing.Fit(front.Size, originalFit);
                var frontWidth = ShelfGeometry.Lerp(flat.Width, fit.Width, progress);
                var frontHeight = ShelfGeometry.Lerp(flat.Height, fit.Height, progress);
                var move = new Rect(center - frontWidth / 2, foot - frontHeight, frontWidth, frontHeight);
                using var opacity = dc.PushOpacity(1 - blend);
                dc.DrawImage(front, new Rect(front.Size), move);
            }
            return;
        }

        var box = ShelfGeometry.Upright(size, flat, _package, _pose.Yaw, _pose.Zoom, progress);
        ShelfDrawing.Shadow(dc, box, contact);
        if (box.Spine is { } spine)
            DrawSpine(dc, new(ShelfFace.Left, spine, 0, .74f), title, box.FrontAspect, progress);
        if (box.Front is { } projection)
            ShelfDrawing.DrawFace(dc, new(ShelfFace.Front, projection, 0, .95f), _package, _color,
                front, title, box.FrontAspect, progress, frontKind: FrontKind);
    }

    private void DrawSpine(DrawingContext dc, ShelfGeometry.Face face, FormattedText frontTitle, double frontAspect, double progress)
    {
        var original = ImageFor(Surface.Side);
        var logo = ImageFor(Surface.SpineLogo);
        if (original == null && logo == null && ShelfDrawing.AssemblyTitleVisible(face.Projection))
            _spineTitle ??= _shelfGrid?.SpineTitleFor(_item!.Title, _package) ??
                ShelfDrawing.SpineTitle(_item!.Title, _package);
        ShelfDrawing.DrawFace(dc, face, _package, _color, original, frontTitle, frontAspect, progress,
            logo, _spineLogoSource, _spineTitle, _spineEdges);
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
