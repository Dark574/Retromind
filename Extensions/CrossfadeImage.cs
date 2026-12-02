using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Helpers;

namespace Retromind.Extensions;

public partial class CrossfadeImage : Grid
{
    public static readonly StyledProperty<string?> UrlProperty =
        AvaloniaProperty.Register<CrossfadeImage, string?>(nameof(Url));

    public static readonly StyledProperty<int?> DecodeWidthProperty =
        AvaloniaProperty.Register<CrossfadeImage, int?>(nameof(DecodeWidth));

    public static readonly StyledProperty<bool> DisableCacheProperty =
        AvaloniaProperty.Register<CrossfadeImage, bool>(nameof(DisableCache));

    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<CrossfadeImage, Stretch>(nameof(Stretch), Stretch.Uniform);

    public static readonly StyledProperty<HorizontalAlignment> ImageHorizontalAlignmentProperty =
        AvaloniaProperty.Register<CrossfadeImage, HorizontalAlignment>(nameof(ImageHorizontalAlignment), HorizontalAlignment.Stretch);

    public static readonly StyledProperty<int> FadeDurationMsProperty =
        AvaloniaProperty.Register<CrossfadeImage, int>(nameof(FadeDurationMs), 0);

    public static readonly StyledProperty<int> FadeDelayMsProperty =
        AvaloniaProperty.Register<CrossfadeImage, int>(nameof(FadeDelayMs), 0);

    public static readonly StyledProperty<int> LoadDelayMsProperty =
        AvaloniaProperty.Register<CrossfadeImage, int>(nameof(LoadDelayMs), 0);

    public static readonly StyledProperty<bool> FadeOutOnClearProperty =
        AvaloniaProperty.Register<CrossfadeImage, bool>(nameof(FadeOutOnClear));

    public static readonly StyledProperty<bool> RetainCurrentImageUntilLoadedProperty =
        AvaloniaProperty.Register<CrossfadeImage, bool>(
            nameof(RetainCurrentImageUntilLoaded),
            defaultValue: true);

    public static readonly DirectProperty<CrossfadeImage, bool> IsCurrentImageReadyProperty =
        AvaloniaProperty.RegisterDirect<CrossfadeImage, bool>(
            nameof(IsCurrentImageReady),
            image => image.IsCurrentImageReady);

    internal static readonly DirectProperty<CrossfadeImage, bool> CurrentImageFailedProperty =
        AvaloniaProperty.RegisterDirect<CrossfadeImage, bool>(nameof(CurrentImageFailed), image => image.CurrentImageFailed);

    private readonly Image _imageA;
    private readonly Image _imageB;
    private int _activeIndex;
    private int _loadGeneration;
    private int _imageAGeneration;
    private int _imageBGeneration;
    private string? _currentUrl;
    private CancellationTokenSource? _loadDelayCts;
    private bool _resumeLoadOnAttach;
    private bool _keepHomeSlots;
    private bool _isCurrentImageReady = true;
    private bool _currentImageFailed;
    private static readonly TimeSpan LoadHoldDelay = TimeSpan.FromMilliseconds(140);

    static CrossfadeImage()
    {
        UrlProperty.Changed.AddClassHandler<CrossfadeImage>((c, e) =>
            c.StartCrossfadeToUrl((string?)e.NewValue, forceReload: false));

        DecodeWidthProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c.StartCrossfadeToUrl(c.Url, forceReload: true));

        DisableCacheProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c.StartCrossfadeToUrl(c.Url, forceReload: true));

        StretchProperty.Changed.AddClassHandler<CrossfadeImage>((c, e) =>
            c.ApplyStretch((Stretch)e.NewValue!));

        ImageHorizontalAlignmentProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c._imageA.HorizontalAlignment = c._imageB.HorizontalAlignment = c.ImageHorizontalAlignment);

        FadeDurationMsProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c.UpdateTransitions());

        FadeDelayMsProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c.StartCrossfadeToUrl(c.Url, forceReload: true));

        LoadDelayMsProperty.Changed.AddClassHandler<CrossfadeImage>((c, _) =>
            c.StartCrossfadeToUrl(c.Url, forceReload: true));
    }

    public CrossfadeImage()
    {
        _imageA = CreateImage(0);
        _imageB = CreateImage(1);

        Children.Add(_imageA);
        Children.Add(_imageB);

        _imageA.PropertyChanged += OnInternalImagePropertyChanged;
        _imageB.PropertyChanged += OnInternalImagePropertyChanged;

        UpdateTransitions();
    }

    public string? Url
    {
        get => GetValue(UrlProperty);
        set => SetValue(UrlProperty, value);
    }

    public int? DecodeWidth
    {
        get => GetValue(DecodeWidthProperty);
        set => SetValue(DecodeWidthProperty, value);
    }

    public bool DisableCache
    {
        get => GetValue(DisableCacheProperty);
        set => SetValue(DisableCacheProperty, value);
    }

    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    public HorizontalAlignment ImageHorizontalAlignment
    {
        get => GetValue(ImageHorizontalAlignmentProperty);
        set => SetValue(ImageHorizontalAlignmentProperty, value);
    }

    public int FadeDurationMs
    {
        get => GetValue(FadeDurationMsProperty);
        set => SetValue(FadeDurationMsProperty, value);
    }

    public int FadeDelayMs
    {
        get => GetValue(FadeDelayMsProperty);
        set => SetValue(FadeDelayMsProperty, value);
    }

    /// <summary>
    /// Delays image loading until a rapidly changing URL has settled. This avoids
    /// decoding full-size artwork for transient carousel selections.
    /// </summary>
    public int LoadDelayMs
    {
        get => GetValue(LoadDelayMsProperty);
        set => SetValue(LoadDelayMsProperty, value);
    }

    public bool FadeOutOnClear
    {
        get => GetValue(FadeOutOnClearProperty);
        set => SetValue(FadeOutOnClearProperty, value);
    }

    /// <summary>
    /// Keeps the current image visible while a changed URL is delayed and loaded.
    /// Disable this for previews where showing artwork from the previous selection
    /// would be more misleading than briefly showing an empty surface.
    /// </summary>
    public bool RetainCurrentImageUntilLoaded
    {
        get => GetValue(RetainCurrentImageUntilLoadedProperty);
        set => SetValue(RetainCurrentImageUntilLoadedProperty, value);
    }

    /// <summary>
    /// Indicates that the image for the current URL has been decoded and applied.
    /// Empty URLs are considered ready because there is no image to wait for.
    /// </summary>
    public bool IsCurrentImageReady
    {
        get => _isCurrentImageReady;
        private set => SetAndRaise(IsCurrentImageReadyProperty, ref _isCurrentImageReady, value);
    }

    internal int PresentedImageVersion { get; private set; }
    internal bool CurrentImageFailed
    {
        get => _currentImageFailed;
        private set => SetAndRaise(CurrentImageFailedProperty, ref _currentImageFailed, value);
    }

    internal Image? PresentedImage => IsCurrentImageReady && !string.IsNullOrWhiteSpace(_currentUrl)
        ? GetActiveImage()
        : null;

    private bool HoldSceneArtwork => SceneMotion.GetLayer(this) != null && SceneMotion.GetMode(this) != SceneMotionMode.Off;

    protected override Size MeasureOverride(Size availableSize)
    {
        _imageA.Measure(availableSize);
        _imageB.Measure(availableSize);

        var active = _activeIndex == 0 ? _imageA : _imageB;
        var desired = UsesSlidingCrossfade
            ? new Size(Math.Max(_imageA.DesiredSize.Width, _imageB.DesiredSize.Width),
                Math.Max(_imageA.DesiredSize.Height, _imageB.DesiredSize.Height))
            : active.DesiredSize;

        var hasWidth = !double.IsNaN(Width);
        var hasHeight = !double.IsNaN(Height);

        var width = hasWidth ? Width : desired.Width;
        var height = hasHeight ? Height : desired.Height;

        if (!hasWidth && hasHeight && !double.IsInfinity(availableSize.Width))
            width = availableSize.Width;

        if (!double.IsInfinity(availableSize.Width))
            width = Math.Clamp(width, 0, availableSize.Width);
        if (!double.IsInfinity(availableSize.Height))
            height = Math.Clamp(height, 0, availableSize.Height);

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var bounds = new Rect(finalSize);
        _imageA.Arrange(bounds);
        _imageB.Arrange(bounds);
        return finalSize;
    }

    private static Image CreateImage(int zIndex)
    {
        var image = new Image
        {
            Opacity = 0,
            IsHitTestVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch
        };

        image.SetValue(Panel.ZIndexProperty, zIndex);
        return image;
    }

    private void ApplyStretch(Stretch stretch)
    {
        _imageA.Stretch = stretch;
        _imageB.Stretch = stretch;
    }

    private void PostToDispatcher(Action action)
    {
        if (CheckAccess()) action();
        else Dispatcher.Post(action);
    }

    private void StartCrossfadeToUrl(string? url, bool forceReload)
    {
        var urlChanged = !string.Equals(_currentUrl, url, StringComparison.Ordinal);
        if (!forceReload && !urlChanged)
            return;

        _currentUrl = url;
        var generation = ++_loadGeneration;
        _loadDelayCts?.Cancel();
        _loadDelayCts?.Dispose();
        _loadDelayCts = null;
        // Preserve decoded A/B images, including an outgoing fade. Only work
        // which has not produced a valid image belongs to the superseded request.
        AsyncImageHelper.CancelPendingLoad(_imageA);
        AsyncImageHelper.CancelPendingLoad(_imageB);
        IsCurrentImageReady = string.IsNullOrWhiteSpace(url);
        CurrentImageFailed = false;

        if (HoldSceneArtwork && !forceReload && !string.IsNullOrWhiteSpace(url) &&
            FileSystemPathIdentity.Equals(AsyncImageHelper.GetUrl(GetActiveImage()), url) &&
            AsyncImageHelper.GetIsLoaded(GetActiveImage()) &&
            (!UsesSlidingCrossfade || _incomingSceneFade != null || GetActiveImage().Opacity == 1))
        {
            if (IsSceneFadeRunning)
                ReleaseSceneSlotAfterFade(generation, _activeIndex);
            else
            {
                var unused = GetInactiveImage(out _);
                unused.Opacity = 0;
                AsyncImageHelper.SetUrl(unused, null);
                GetActiveImage().Opacity = 1;
            }
            IsCurrentImageReady = true;
            return;
        }

        if (urlChanged &&
            !string.IsNullOrWhiteSpace(url) &&
            !RetainCurrentImageUntilLoaded &&
            !HoldSceneArtwork)
        {
            ClearImagesImmediately();
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            if (UsesSlidingCrossfade)
                AfterSceneFade(generation, () => ClearSlidingCrossfade(generation));
            else
                BeginClearImages(generation);
            return;
        }

        var loadDelayMs = Math.Clamp(LoadDelayMs, 0, 10_000);
        if (loadDelayMs > 0)
        {
            _loadDelayCts = new CancellationTokenSource();
            _ = StartCrossfadeAfterDelayAsync(url, forceReload, generation, loadDelayMs, _loadDelayCts.Token);
            return;
        }

        StartCrossfadeToUrlCore(url, forceReload, generation);
    }

    private async Task StartCrossfadeAfterDelayAsync(
        string url,
        bool forceReload,
        int generation,
        int loadDelayMs,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(loadDelayMs, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        PostToDispatcher(() =>
        {
            if (cancellationToken.IsCancellationRequested || generation != _loadGeneration ||
                !string.Equals(_currentUrl, url, StringComparison.Ordinal))
            {
                return;
            }

            StartCrossfadeToUrlCore(url, forceReload, generation);
        });
    }

    internal void KeepHomeSlotsForSession()
    {
        _keepHomeSlots = true;
        foreach (var image in new[] { _imageA, _imageB })
        {
            AsyncImageHelper.RetainLeaseOnDetach(image);
            // Home already uses this inherited lane. Keep it while the parent is temporarily absent.
            image.SetValue(AsyncImageHelper.UseSerialDecodeProperty, true);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (!_keepHomeSlots)
        {
            CancelSceneCrossfade();
            _resumeLoadOnAttach = !string.IsNullOrWhiteSpace(Url);
            _loadDelayCts?.Cancel();
            _loadDelayCts?.Dispose();
            _loadDelayCts = null;
            ++_loadGeneration;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_resumeLoadOnAttach)
        {
            _resumeLoadOnAttach = false;
            _currentUrl = null;
            StartCrossfadeToUrl(Url, forceReload: false);
        }
    }

    private void StartCrossfadeToUrlCore(string url, bool forceReload, int generation)
    {
        if (generation != _loadGeneration)
            return;

        if (IsSceneFadeRunning)
        {
            AfterSceneFade(generation, () => StartCrossfadeToUrlCore(url, forceReload, generation));
            return;
        }

        EnsureImagesVisible();

        var target = GetInactiveImage(out var targetIndex);
        var old = GetActiveImage();

        if (targetIndex == 0)
            _imageAGeneration = generation;
        else
            _imageBGeneration = generation;

        UpdateTransitions();

        target.Opacity = 0;
        if (!UsesSlidingCrossfade)
            old.Opacity = 1;

        ApplyImageSettings(target);

        if (!forceReload &&
            string.Equals(AsyncImageHelper.GetUrl(target), url, StringComparison.Ordinal) &&
            AsyncImageHelper.GetIsLoaded(target))
        {
            // Target image already has the correct URL loaded: still crossfade for consistency.
            _ = ApplyLoadedImageAsync(target, targetIndex, generation);
            return;
        }

        AsyncImageHelper.SetUrl(target, url);
        if (!HoldSceneArtwork)
            ScheduleFallbackFadeOut(old, generation, targetIndex, ResolveFallbackHoldDelay());
    }

    private void BeginClearImages(int generation)
    {
        if (!FadeOutOnClear)
        {
            ClearImagesImmediately();
            return;
        }

        UpdateTransitions();
        _imageA.Opacity = 0;
        _imageB.Opacity = 0;

        var delayMs = (int)ResolveFadeDuration().TotalMilliseconds;
        if (delayMs <= 0)
        {
            ClearImagesImmediately();
            return;
        }

        _ = ClearImagesAfterFadeAsync(generation, delayMs);
    }

    private async Task ClearImagesAfterFadeAsync(int generation, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        PostToDispatcher(() =>
        {
            if (generation != _loadGeneration || !string.IsNullOrWhiteSpace(_currentUrl))
                return;

            // The animation clock may lag wall time while the UI is busy.
            if (_imageA.Opacity != 0 || _imageB.Opacity != 0)
            {
                _ = ClearImagesAfterFadeAsync(generation, 16);
                return;
            }

            ClearImagesImmediately();
        });
    }

    private void ClearImagesImmediately()
    {
        AsyncImageHelper.SetUrl(_imageA, null);
        AsyncImageHelper.SetUrl(_imageB, null);
        _imageA.Opacity = 0;
        _imageB.Opacity = 0;
        _imageA.IsVisible = false;
        _imageB.IsVisible = false;
        InvalidateMeasure();
    }

    private void ApplyImageSettings(Image target)
    {
        AsyncImageHelper.SetDecodeWidth(target, DecodeWidth);
        AsyncImageHelper.SetDisableCache(target, DisableCache);
    }

    private void OnInternalImagePropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not Image image)
            return;

        var loaded = e.Property == AsyncImageHelper.IsLoadedProperty && AsyncImageHelper.GetIsLoaded(image);
        var failed = e.Property == AsyncImageHelper.LoadFailedProperty && AsyncImageHelper.GetLoadFailed(image);
        if (!loaded && !failed)
            return;

        var generation = ReferenceEquals(image, _imageA) ? _imageAGeneration : _imageBGeneration;
        if (generation != _loadGeneration)
            return;

        var targetIndex = ReferenceEquals(image, _imageA) ? 0 : 1;
        if (loaded)
        {
            _ = ApplyLoadedImageAsync(image, targetIndex, generation);
        }
        else if (FileSystemPathIdentity.Equals(AsyncImageHelper.GetUrl(image), _currentUrl))
        {
            if (UsesSlidingCrossfade)
                AfterSceneFade(generation, () => ClearSlidingCrossfade(generation));
            else if (HoldSceneArtwork)
                GetActiveImage().Opacity = 0;
            CurrentImageFailed = true;
        }
    }

    private async void ScheduleFallbackFadeOut(Image old, int generation, int targetIndex, TimeSpan holdDelay)
    {
        try
        {
            await Task.Delay(holdDelay).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        PostToDispatcher(() =>
        {
            if (generation != _loadGeneration)
                return;

            if (_activeIndex == targetIndex)
                return;

            old.Opacity = 0;
        });
    }

    private async Task ApplyLoadedImageAsync(Image image, int targetIndex, int generation)
    {
        var delayMs = FadeDelayMs;
        if (delayMs > 0)
        {
            try
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
        }

        if (generation != _loadGeneration)
            return;

        var other = targetIndex == 0 ? _imageB : _imageA;

        void Present()
        {
            if (generation != _loadGeneration)
                return;

            if (UsesSlidingCrossfade)
                PresentSlidingCrossfade(image, other);
            else
            {
                image.Opacity = 1;
                other.Opacity = 0;
            }

            _activeIndex = targetIndex;
            PresentedImageVersion++;
            IsCurrentImageReady = true;
            if (UsesSlidingCrossfade)
                ReleaseSceneSlotAfterFade(generation, targetIndex);
            else
                ScheduleDeactivateInactiveImage(generation, targetIndex);
            InvalidateMeasure();
        }

        if (UsesSlidingCrossfade)
            Dispatcher.Post(Present, DispatcherPriority.Render);
        else
            PostToDispatcher(Present);
    }

    private TimeSpan ResolveFallbackHoldDelay()
    {
        var delayMs = FadeDelayMs;
        if (delayMs <= 0)
            return LoadHoldDelay;

        var hold = (int)LoadHoldDelay.TotalMilliseconds;
        var ms = Math.Max(delayMs, hold);
        return TimeSpan.FromMilliseconds(ms);
    }

    private Image GetActiveImage() => _activeIndex == 0 ? _imageA : _imageB;

    private Image GetInactiveImage(out int index)
    {
        if (_activeIndex == 0)
        {
            index = 1;
            return _imageB;
        }

        index = 0;
        return _imageA;
    }

    private void UpdateTransitions()
    {
        if (UsesSlidingCrossfade)
        {
            _imageA.Transitions = _imageB.Transitions = null;
            return;
        }

        var duration = ResolveFadeDuration();
        EnsureOpacityTransition(_imageA, duration);
        EnsureOpacityTransition(_imageB, duration);
    }

    private TimeSpan ResolveFadeDuration()
    {
        var ms = FadeDurationMs;
        if (ms <= 0)
        {
            var ancestor = this.GetVisualParent();
            UserControl? themeRoot = null;
            while (ancestor != null)
            {
                if (ancestor is UserControl uc)
                {
                    themeRoot = uc;
                    break;
                }
                ancestor = ancestor.GetVisualParent();
            }

            if (themeRoot != null)
                ms = ThemeProperties.GetFadeDurationMs(themeRoot);
        }

        if (ms <= 0)
            ms = 250;

        return TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 10000));
    }

    private static void EnsureOpacityTransition(Control target, TimeSpan duration)
    {
        var transitions = target.Transitions ?? new Transitions();
        target.Transitions = transitions;

        DoubleTransition? opacityTransition = null;
        foreach (var t in transitions)
        {
            if (t is DoubleTransition dt && Equals(dt.Property, Visual.OpacityProperty))
            {
                opacityTransition = dt;
                break;
            }
        }

        if (opacityTransition == null)
        {
            opacityTransition = new DoubleTransition
            {
                Property = Visual.OpacityProperty,
                Duration = duration,
                Easing = new CubicEaseOut()
            };
            transitions.Add(opacityTransition);
        }
        else
        {
            opacityTransition.Duration = duration;
            opacityTransition.Easing ??= new CubicEaseOut();
        }
    }

    private void EnsureImagesVisible()
    {
        _imageA.IsVisible = true;
        _imageB.IsVisible = true;
    }

    private void SetActiveVisibility(int activeIndex)
    {
        if (activeIndex == 0)
        {
            _imageA.IsVisible = true;
            _imageB.IsVisible = false;
        }
        else
        {
            _imageA.IsVisible = false;
            _imageB.IsVisible = true;
        }
    }

    private void ScheduleDeactivateInactiveImage(int generation, int activeIndex)
    {
        var duration = ResolveFadeDuration();
        var delayMs = (int)duration.TotalMilliseconds;
        if (delayMs <= 0)
        {
            HideInactiveImage(activeIndex);
            return;
        }

        _ = DeactivateInactiveAfterDelayAsync(generation, activeIndex, delayMs);
    }

    private async Task DeactivateInactiveAfterDelayAsync(int generation, int activeIndex, int delayMs)
    {
        try
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        PostToDispatcher(() =>
        {
            if (generation != _loadGeneration)
                return;

            if (_activeIndex != activeIndex)
                return;

            var active = activeIndex == 0 ? _imageA : _imageB;
            var inactive = activeIndex == 0 ? _imageB : _imageA;
            if (active.Opacity != 1 || inactive.Opacity != 0)
            {
                _ = DeactivateInactiveAfterDelayAsync(generation, activeIndex, 16);
                return;
            }

            HideInactiveImage(activeIndex);
        });
    }

    private void HideInactiveImage(int activeIndex)
    {
        SetActiveVisibility(activeIndex);
        // Retain the existing A/B lease: re-decoding uncached artwork measurably
        // delays a return to the previous title. Clear/detach still release it.
    }
}
