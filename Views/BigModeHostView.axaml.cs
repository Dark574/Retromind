using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Helpers.Video;
using Retromind.Models;
using Retromind.Services;

namespace Retromind.Views;

public partial class BigModeHostView : UserControl
{
    private ContentPresenter _themePresenter = null!;
    private Grid _libraryPresentation = null!;
    private Border _themeSwapBackdrop = null!;
    private bool _themeSwapPending;
    private BigModeHomeView _homeView = null!;
    private Border _systemMenuHint = null!;
    private bool _themeProvidesSystemMenuHint;
    
    // When the active theme is a "system host" theme, this points to its
    // right-hand content placeholder (SystemLayoutHost).
    private ContentControl? _systemLayoutHost;

    // True while the active theme is the SystemHost theme (detected by presence
    // of a "SystemLayoutHost" ContentControl in the theme root).
    private bool _isSystemHostTheme;
    
    // Cache of loaded system subthemes (e.g. Themes/System/C64/theme.axaml).
    // Key = SystemPreviewThemeId / folder name ("Default", "C64", ...).
    // The cached Theme contains a factory that can create fresh view instances
    // on demand, so we never reuse the same UserControl across different parents.
    private readonly Dictionary<string, Theme> _systemThemeCache = new(StringComparer.OrdinalIgnoreCase);
    private const int SystemThemeCacheLimit = 20;
    private readonly Dictionary<string, LinkedListNode<string>> _systemThemeLruNodes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _systemThemeLru = new();
    private const int SystemLayoutCrossfadeMs = 180;
    private const int SystemVideoRevealFadeMs = 220;
    private const int InitialPresentationDelayMs = 250;
    private const int InitialPresentationFadeMs = 120;
    private const int PrimaryMediaSettleDelayMs = 90;
    private const int PrimaryMediaGateTimeoutMs = 2500;
    private int _systemLayoutTransitionGeneration;
    private int _initialPresentationGeneration;
    private int _viewReadyGeneration;
    private int _waitingSystemVideoGeneration;
    private int _waitingSystemVideoFrameRevision;
    private bool _waitingForSystemVideoFrame;
    private readonly List<CrossfadeImage> _primaryMediaGateImages = new();
    private Control? _primaryMediaGateRoot;
    private Retromind.ViewModels.BigModeViewModel? _primaryMediaGateViewModel;
    private int _primaryMediaGateGeneration;
    private bool _primaryMediaGateWaiting;
    private bool _primaryMediaGateCompletionScheduled;

    // Shared primary video control for the main preview channel.
    private readonly CrossfadeVideoSurfaceControl _primaryVideoControl;

    // Shared secondary video control for the background / B-roll channel.
    private readonly VideoSurfaceControl _secondaryVideoControl;
    private Theme? _activeTheme;
    
    // Track ViewModel notifications so we can react to the canonical selection
    // while the SystemHost theme is active.
    private INotifyPropertyChanged? _vmNotifications;
    
    // Track hooked list boxes so we can unhook on theme swap (avoid leaks)
    private readonly List<ListBox> _tunedListBoxes = new();

    // Global mouse-cursor idle behavior for BigMode (applies to all themes).
    private static readonly TimeSpan MouseCursorHideDelay = TimeSpan.FromSeconds(3);
    private static readonly Cursor HiddenCursor = new(StandardCursorType.None);
    private readonly DispatcherTimer _mouseCursorTimer = new() { Interval = MouseCursorHideDelay };
    private TopLevel? _cursorTopLevel;
    private Cursor? _cursorBeforeBigMode;
    private bool _isCursorHidden;

    public BigModeHostView()
    {
        InitializeComponent();

        _themeSwapBackdrop = this.FindControl<Border>("ThemeSwapBackdrop")
                             ?? throw new InvalidOperationException("ThemeSwapBackdrop not found in BigModeHostView.");
        _libraryPresentation = this.FindControl<Grid>("LibraryPresentation")
                               ?? throw new InvalidOperationException("LibraryPresentation not found in BigModeHostView.");
        _themePresenter = this.FindControl<ContentPresenter>("ThemePresenter")
                          ?? throw new InvalidOperationException("ThemePresenter control not found in BigModeHostView.");
        _homeView = this.FindControl<BigModeHomeView>("HomeView")
                    ?? throw new InvalidOperationException("HomeView control not found in BigModeHostView.");
        _systemMenuHint = this.FindControl<Border>("SystemMenuHint")
                          ?? throw new InvalidOperationException("SystemMenuHint control not found in BigModeHostView.");

        // Shared primary video control: main preview channel
        _primaryVideoControl = new CrossfadeVideoSurfaceControl
        {
            Stretch = Stretch.Uniform,
            IsHitTestVisible = false
        };

        // Bind video surface and basic visibility to the main preview properties.
        // We keep the bindings simple and let the theme handle additional styling.
        _primaryVideoControl.Bind(CrossfadeVideoSurfaceControl.SurfaceAProperty,
            new Binding("MainVideoSurfaceA"));
        _primaryVideoControl.Bind(CrossfadeVideoSurfaceControl.SurfaceBProperty,
            new Binding("MainVideoSurfaceB"));
        _primaryVideoControl.Bind(CrossfadeVideoSurfaceControl.ActiveIndexProperty,
            new Binding("MainVideoActiveSurfaceIndex"));
        _primaryVideoControl.Bind(CrossfadeVideoSurfaceControl.FadeDurationMsProperty,
            new Binding("VideoFadeDurationMs"));
        _primaryVideoControl.Bind(IsVisibleProperty,
            new Binding("IsVideoOverlayVisible"));
        
        // Shared secondary video control: background / B-roll channel.
        _secondaryVideoControl = new VideoSurfaceControl
        {
            Stretch = Stretch.Uniform
        };
        _secondaryVideoControl.Bind(VideoSurfaceControl.SurfaceProperty,
            new Binding("SecondaryVideoSurface"));
        _secondaryVideoControl.Bind(IsVisibleProperty,
            new Binding("SecondaryVideoHasContent"));
        
        // React when BigModeViewModel is swapped so we can subscribe to property changes.
        DataContextChanged += OnDataContextChanged;

        _mouseCursorTimer.Tick += OnMouseCursorTimerTick;
        AddHandler(PointerMovedEvent, OnBigModePointerMoved,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, OnBigModePointerReleased,
            RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        StartMouseCursorAutoHide();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        CancelPrimaryMediaGate();

        if (_vmNotifications != null)
            _vmNotifications.PropertyChanged -= OnViewModelPropertyChanged;

        _vmNotifications = DataContext as INotifyPropertyChanged;

        if (_vmNotifications != null)
            _vmNotifications.PropertyChanged += OnViewModelPropertyChanged;

        UpdateSystemMenuHintVisibility();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _initialPresentationGeneration++;
        _viewReadyGeneration++;
        StopMouseCursorAutoHide();
        CancelDynamicAccentUpdates();
        base.OnDetachedFromVisualTree(e);

        if (_vmNotifications != null)
        {
            _vmNotifications.PropertyChanged -= OnViewModelPropertyChanged;
            _vmNotifications = null;
        }

        UnhookThemeTuning();
    }

    public void RevealAfterInitialLayout()
    {
        var generation = ++_initialPresentationGeneration;
        _ = RevealAfterInitialLayoutAsync(generation);
    }

    private async Task RevealAfterInitialLayoutAsync(int generation)
    {
        await Task.Delay(InitialPresentationDelayMs).ConfigureAwait(false);

        await UiThreadHelper.InvokeAsync(() =>
        {
            if (generation != _initialPresentationGeneration || !this.IsAttachedToVisualTree())
                return;

            SetOpacityTransition(this, InitialPresentationFadeMs);
            IsHitTestVisible = true;
            Opacity = 1;
            Focus();
        }, DispatcherPriority.Render);
    }

    private void StartMouseCursorAutoHide()
    {
        _cursorTopLevel = TopLevel.GetTopLevel(this);
        if (_cursorTopLevel is null)
            return;

        _cursorBeforeBigMode = _cursorTopLevel.Cursor;
        ShowMouseCursor();
        RestartMouseCursorTimer();
    }

    private void StopMouseCursorAutoHide()
    {
        _mouseCursorTimer.Stop();

        if (_cursorTopLevel != null)
            _cursorTopLevel.Cursor = _cursorBeforeBigMode;

        _cursorTopLevel = null;
        _cursorBeforeBigMode = null;
        _isCursorHidden = false;
    }

    private void OnBigModePointerMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Mouse || _cursorTopLevel is null)
            return;

        if (_isCursorHidden)
            ShowMouseCursor();

        RestartMouseCursorTimer();
    }

    private void OnBigModePointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased ||
            DataContext is not Retromind.ViewModels.BigModeViewModel { IsHomeActive: true } vm ||
            e.Source is not Visual source)
        {
            return;
        }

        var container = source as ListBoxItem
                        ?? source.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (container?.DataContext is not Retromind.ViewModels.BigModeHomeEntryViewModel entry ||
            entry.Kind == Retromind.ViewModels.BigModeHomeEntryKind.MediaItem)
        {
            return;
        }

        // ListBox selection is completed by the time the release bubbles to
        // the host. Defer activation once so bindings can publish that entry.
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.IsHomeActive && ReferenceEquals(vm.SelectedHomeEntry, entry))
                vm.PlayCurrentCommand.Execute(null);
        }, DispatcherPriority.Input);
    }

    private void OnHostLibraryDoubleTapped(object? sender, TappedEventArgs args)
    {
        if (DataContext is Retromind.ViewModels.BigModeViewModel vm && vm.ShowHostNavigation)
        {
            args.Handled = true;
            vm.PlayCurrentCommand.Execute(null);
        }
    }

    private void OnMouseCursorTimerTick(object? sender, EventArgs e)
    {
        _mouseCursorTimer.Stop();
        HideMouseCursor();
    }

    private void RestartMouseCursorTimer()
    {
        if (_cursorTopLevel is null)
            return;

        _mouseCursorTimer.Stop();
        _mouseCursorTimer.Start();
    }

    private void HideMouseCursor()
    {
        if (_cursorTopLevel is null || _isCursorHidden)
            return;

        _cursorTopLevel.Cursor = HiddenCursor;
        _isCursorHidden = true;
    }

    private void ShowMouseCursor()
    {
        if (_cursorTopLevel is null)
            return;

        _cursorTopLevel.Cursor = _cursorBeforeBigMode;
        _isCursorHidden = false;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        var isSelectionChange = e.PropertyName == nameof(Retromind.ViewModels.BigModeViewModel.SelectedEntry);
        var vm = DataContext as Retromind.ViewModels.BigModeViewModel;

        if (e.PropertyName is nameof(Retromind.ViewModels.BigModeViewModel.IsHomeActive)
            or nameof(Retromind.ViewModels.BigModeViewModel.IsSystemMenuOpen)
            or nameof(Retromind.ViewModels.BigModeViewModel.IsSearchOpen))
        {
            UpdateSystemMenuHintVisibility();
        }

        // The outgoing theme keeps live bindings, but must not build previews,
        // reparent video or start selection effects for the incoming location.
        if (_themeSwapPending) return;

        if (e.PropertyName == nameof(Retromind.ViewModels.BigModeViewModel.IsHomeActive) &&
            _themePresenter.Content is Control activeThemeRoot &&
            _activeTheme != null)
        {
            if (_isSystemHostTheme && vm?.IsHomeActive == true)
            {
                _systemLayoutTransitionGeneration++;
                _waitingForSystemVideoFrame = false;
            }

            AttachPrimaryVideoToSlot(activeThemeRoot, _activeTheme);

            if (_isSystemHostTheme && vm?.IsHomeActive == false)
                UpdateSystemLayoutForSelection(animateTransition: false);
        }

        if (e.PropertyName == nameof(Retromind.ViewModels.BigModeViewModel.MainVideoFrameRevision))
        {
            TryRevealSystemVideoAfterFrameReady();
            TryCompletePrimaryMediaGate();
        }

        // System Host previews follow the canonical selection after projections are synchronized.
        if (_isSystemHostTheme && isSelectionChange && vm?.IsHomeActive != true)
            UpdateSystemLayoutForSelection();

        // The theme presenter is hidden on Home. Avoid animating and repainting
        // its potentially expensive visual tree for Home shortcut selection.
        if (vm?.IsHomeActive == true)
            return;

        if (!isSelectionChange)
            return;

        if (_themePresenter.Content is Control currentThemeRoot)
        {
            if (vm != null)
                StartPrimaryMediaGate(currentThemeRoot, vm);

            AnimateVisualSlots(currentThemeRoot);
            RequestSelectionArtifactRepaint(currentThemeRoot);
            RequestDynamicAccentUpdate(currentThemeRoot);
        }

        // For SystemHost, also animate/repaint the right-hand system layout.
        if (_isSystemHostTheme && _systemLayoutHost?.Content is Control systemRoot)
        {
            AnimateVisualSlots(systemRoot);
            RequestSelectionArtifactRepaint(systemRoot);
        }
    }

    private static void AnimateVisualSlots(Control themeRoot)
    {
        ThemeTransitionHelper.AnimatePrimaryVisual(themeRoot);
        ThemeTransitionHelper.AnimateSecondaryVisual(themeRoot);
        ThemeTransitionHelper.AnimateBackgroundVisual(themeRoot);
    }

    private void StartPrimaryMediaGate(
        Control themeRoot,
        Retromind.ViewModels.BigModeViewModel viewModel)
    {
        CancelPrimaryMediaGate(releaseWaitingAnimation: false);

        var primaryName = ThemeProperties.GetPrimaryVisualElementName(themeRoot);
        var primaryVisual = themeRoot.FindControl<Control>(primaryName);
        if (primaryVisual == null ||
            !ThemeProperties.GetWaitForPreviewMediaBeforeEnter(primaryVisual))
        {
            ThemeProperties.SetPreviewMediaReady(themeRoot, true);
            return;
        }

        var generation = _primaryMediaGateGeneration;
        _primaryMediaGateRoot = themeRoot;
        _primaryMediaGateViewModel = viewModel;
        _primaryMediaGateWaiting = true;
        ThemeProperties.SetPreviewMediaReady(themeRoot, false);

        Dispatcher.UIThread.Post(
            () => InitializePrimaryMediaGate(generation),
            DispatcherPriority.Render);
        _ = ReleasePrimaryMediaGateAfterTimeoutAsync(generation);
    }

    private void InitializePrimaryMediaGate(int generation)
    {
        if (!IsPrimaryMediaGateCurrent(generation) || _primaryMediaGateRoot == null)
            return;

        foreach (var image in _primaryMediaGateRoot
                     .GetVisualDescendants()
                     .OfType<CrossfadeImage>()
                     .Where(ThemeProperties.GetContributesToPreviewMediaReadiness))
        {
            image.PropertyChanged += OnPrimaryMediaGateImagePropertyChanged;
            _primaryMediaGateImages.Add(image);
        }

        TryCompletePrimaryMediaGate();
    }

    private void OnPrimaryMediaGateImagePropertyChanged(
        object? sender,
        AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == CrossfadeImage.IsCurrentImageReadyProperty ||
            e.Property == CrossfadeImage.UrlProperty ||
            e.Property == IsVisibleProperty)
        {
            TryCompletePrimaryMediaGate();
        }
    }

    private void TryCompletePrimaryMediaGate()
    {
        if (!_primaryMediaGateWaiting ||
            _primaryMediaGateCompletionScheduled ||
            _primaryMediaGateRoot == null ||
            _primaryMediaGateViewModel == null)
        {
            return;
        }

        var artworkReady = _primaryMediaGateImages
            .Where(image => image.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(image.Url))
            .All(image => image.IsCurrentImageReady);
        var videoState = _primaryMediaGateViewModel.GetPreviewPresentationState();
        var videoReady = !videoState.HasTargetVideo || videoState.CanReuseCurrentFrame;

        if (!artworkReady || !videoReady)
            return;

        _primaryMediaGateCompletionScheduled = true;
        var generation = _primaryMediaGateGeneration;
        _ = CompletePrimaryMediaGateAfterSettleAsync(generation);
    }

    private async Task CompletePrimaryMediaGateAfterSettleAsync(int generation)
    {
        await Task.Delay(PrimaryMediaSettleDelayMs).ConfigureAwait(false);
        UiThreadHelper.Post(() =>
        {
            if (!IsPrimaryMediaGateCurrent(generation))
                return;

            _primaryMediaGateCompletionScheduled = false;
            TryCompletePrimaryMediaGateNow();
        }, DispatcherPriority.Render);
    }

    private void TryCompletePrimaryMediaGateNow()
    {
        if (!_primaryMediaGateWaiting ||
            _primaryMediaGateRoot == null ||
            _primaryMediaGateViewModel == null)
        {
            return;
        }

        var artworkReady = _primaryMediaGateImages
            .Where(image => image.IsEffectivelyVisible && !string.IsNullOrWhiteSpace(image.Url))
            .All(image => image.IsCurrentImageReady);
        var videoState = _primaryMediaGateViewModel.GetPreviewPresentationState();
        if (!artworkReady || (videoState.HasTargetVideo && !videoState.CanReuseCurrentFrame))
            return;

        ReleasePrimaryMediaGate();
    }

    private async Task ReleasePrimaryMediaGateAfterTimeoutAsync(int generation)
    {
        await Task.Delay(PrimaryMediaGateTimeoutMs).ConfigureAwait(false);
        UiThreadHelper.Post(() =>
        {
            if (IsPrimaryMediaGateCurrent(generation))
                ReleasePrimaryMediaGate();
        });
    }

    private bool IsPrimaryMediaGateCurrent(int generation) =>
        _primaryMediaGateWaiting && generation == _primaryMediaGateGeneration;

    private void ReleasePrimaryMediaGate()
    {
        var root = _primaryMediaGateRoot;
        ClearPrimaryMediaGateSubscriptions();
        _primaryMediaGateWaiting = false;
        _primaryMediaGateCompletionScheduled = false;
        _primaryMediaGateRoot = null;
        _primaryMediaGateViewModel = null;

        if (root != null)
            ThemeProperties.SetPreviewMediaReady(root, true);
    }

    private void CancelPrimaryMediaGate(bool releaseWaitingAnimation = true)
    {
        _primaryMediaGateGeneration++;
        var root = _primaryMediaGateRoot;
        ClearPrimaryMediaGateSubscriptions();
        _primaryMediaGateWaiting = false;
        _primaryMediaGateCompletionScheduled = false;
        _primaryMediaGateRoot = null;
        _primaryMediaGateViewModel = null;

        if (releaseWaitingAnimation && root != null)
            ThemeProperties.SetPreviewMediaReady(root, true);
    }

    private void ClearPrimaryMediaGateSubscriptions()
    {
        foreach (var image in _primaryMediaGateImages)
            image.PropertyChanged -= OnPrimaryMediaGateImagePropertyChanged;

        _primaryMediaGateImages.Clear();
    }

    private void RequestSelectionArtifactRepaint(Control root)
    {
        // The extra invalidation passes are a workaround for stale compositor
        // snapshots produced by the host-managed selection effects. Themes that
        // render their own selection state (for example Prism) already trigger
        // the required redraws through their bindings and must not pay for three
        // full-tree repaint passes on every navigation step.
        var hostManagedLists = root
            .GetVisualDescendants()
            .OfType<ListBox>()
            .Where(ThemeProperties.GetUseHostSelectionEffects)
            .ToArray();

        if (hostManagedLists.Length == 0)
            return;

        void InvalidatePass()
        {
            root.InvalidateVisual();

            foreach (var lb in hostManagedLists)
            {
                lb.InvalidateVisual();

                // With a virtualized list only the realized containers can leave
                // composition artifacts. Iterating every library index on each
                // selection made large carousels needlessly expensive.
                foreach (var item in lb.GetVisualDescendants().OfType<ListBoxItem>())
                    item.InvalidateVisual();
            }

            if (VisualRoot is Visual visualRoot)
                visualRoot.InvalidateVisual();
        }

        // Run one immediate and two render-tick invalidations to flush stale composition snapshots.
        InvalidatePass();
        Dispatcher.UIThread.Post(InvalidatePass, DispatcherPriority.Render);
        Dispatcher.UIThread.Post(InvalidatePass, DispatcherPriority.Background);
    }
    
    internal void BeginThemeSwap()
    {
        _themeSwapPending = true;
        ++_viewReadyGeneration;
        ++_systemLayoutTransitionGeneration;
        _waitingForSystemVideoFrame = false;
        CancelPrimaryMediaGate();
        // Keep layout/virtualization intact while VLC settles. Gate the common
        // ancestor so specialized host navigation cannot flash either.
        _themeSwapBackdrop.IsVisible = true;
        _libraryPresentation.Opacity = 0;
        _libraryPresentation.IsHitTestVisible = false;
    }

    internal void CompleteThemeSwap()
    {
        _themeSwapPending = false;
        _libraryPresentation.Opacity = 1;
        _themeSwapBackdrop.IsVisible = false;
        _libraryPresentation.IsHitTestVisible = true;
    }

    public void SetThemeContent(Control themeRoot, Theme theme)
    {
        var previousRoot = _themePresenter.Content as Control;
        try
        {
            InstallThemeContent(themeRoot, theme);
        }
        finally
        {
            ReleaseRetiredRoot(previousRoot);
        }
    }

    internal void RetireThemeContent()
    {
        _homeView.RetireWallpaper();
        ++_viewReadyGeneration;
        ++_systemLayoutTransitionGeneration;
        // The overlay is off the visual tree. Keep its internal ancestry
        // intact: removing the presenter child here changes inherited decode
        // options on descendants whose detach handlers already ran.
        if (_themePresenter.Content is Control root && !root.IsAttachedToVisualTree() &&
            (root.GetVisualParent() is not { } parent || ReferenceEquals(parent, _themePresenter)))
        {
            root.DataContext = null;
        }

        _activeTheme = null;
        _systemLayoutHost = null;
    }

    private void ReleaseRetiredRoot(Control? root)
    {
        // ContentPresenter removes the previous child synchronously. Check
        // ownership after the change so reparented or reused roots keep their context.
        if (root != null &&
            !ReferenceEquals(_themePresenter.Content, root) &&
            root.Parent == null && root.GetVisualParent() == null &&
            !root.IsAttachedToVisualTree())
        {
            root.ClearValue(DataContextProperty);
        }
    }

    private void InstallThemeContent(Control themeRoot, Theme theme)
    {
        var viewReadyGeneration = ++_viewReadyGeneration;
        UnhookThemeTuning();
        _activeTheme = theme;

        // Ensure bindings in the theme root resolve to the BigModeViewModel
        themeRoot.DataContext = DataContext;
        themeRoot.UseLayoutRounding = true;

        _themeProvidesSystemMenuHint = ThemeProperties.GetProvidesSystemMenuHint(themeRoot);
        UpdateSystemMenuHintVisibility();

        _themePresenter.Content = themeRoot;
        InitializeDynamicAccent(themeRoot);

        // Reset previous SystemHost-specific content when switching away
        if (!_isSystemHostTheme && _systemLayoutHost != null)
        {
            _systemLayoutHost.Content = null;
        }
        
        // Detect whether this theme is the "System Host" theme by checking for
        // a named content placeholder "SystemLayoutHost" in the visual tree
        _systemLayoutHost = themeRoot.FindControl<ContentControl>("SystemLayoutHost");
        _isSystemHostTheme = _systemLayoutHost != null;
        _systemLayoutTransitionGeneration++;
        _waitingForSystemVideoFrame = false;

        var vm = DataContext as Retromind.ViewModels.BigModeViewModel;

        // Theme-based video capability (no more slot-based shutdown)
        if (vm != null)
        {
            vm.IsSystemViewActive = _isSystemHostTheme;

            // Base capability from outer theme
            vm.CanShowVideo = theme.PrimaryVideoEnabled;
            vm.VideoFadeDurationMs = ThemeProperties.GetVideoFadeDurationMs(themeRoot);
            _primaryVideoControl.RetainPreviousSurfaceDuringFade =
                ThemeProperties.GetVideoRetainPreviousFrameDuringFade(themeRoot);
        }
        
        // Apply theme tuning (selection UX, spacing, typography, animation timings)
        ApplyThemeTuning(themeRoot);

        // Apply video stretch mode if the theme explicitly sets it.
        ApplyVideoStretchMode(themeRoot);

        // Primary video slot (main preview).
        AttachPrimaryVideoToSlot(themeRoot, theme);

        // Secondary video slot (background / B-roll), if configured by the theme.
        AttachSecondaryVideoToSlot(themeRoot);
        
        // Initial visual animations for the newly set theme
        AnimateVisualSlots(themeRoot);
        RequestSelectionArtifactRepaint(themeRoot);

        // If this is the SystemHost theme, initialize the right-hand system layout
        // immediately for the current canonical selection
        if (_isSystemHostTheme && vm?.IsHomeActive != true)
        {
            UpdateSystemLayoutForSelection(animateTransition: false);
        }
        else
        {
            SetPrimaryVideoPresentationVisible(visible: true, animate: false);
        }
        
        // Layout settles asynchronously; schedule VM "view ready" after render ticks.
        if (vm != null)
            _ = NotifyViewReadyAfterRenderAsync(vm, themeRoot, viewReadyGeneration);

    }

    private void UpdateSystemMenuHintVisibility()
    {
        if (_systemMenuHint is null)
            return;

        _systemMenuHint.IsVisible = DataContext is Retromind.ViewModels.BigModeViewModel vm &&
                                    !vm.IsSystemMenuOpen && !vm.IsSearchOpen &&
                                    (vm.IsHomeActive || !_themeProvidesSystemMenuHint);
    }

    /// <summary>
    /// Attaches the shared primary video control to the active theme's video slot.
    /// Uses Theme.PrimaryVideoEnabled and Theme.VideoSlotName to decide whether and where
    /// to place the control. This avoids creating multiple controls bound to
    /// the same primary video surfaces.
    /// </summary>
    private void AttachPrimaryVideoToSlot(Control themeRoot, Theme theme)
    {
        // Only attach primary video when the theme explicitly enables it
        if (!theme.PrimaryVideoEnabled)
            return;

        if (DataContext is not Retromind.ViewModels.BigModeViewModel)
            return;

        var isHomeActive = DataContext is Retromind.ViewModels.BigModeViewModel { IsHomeActive: true };
        var slotName = isHomeActive ? "HomeVideoSlot" : theme.VideoSlotName;
        if (string.IsNullOrWhiteSpace(slotName))
            return;

        var slot = isHomeActive
            ? _homeView.FindControl<Control>(slotName)
            : themeRoot.FindControl<Control>(slotName);
        if (slot is null)
            return;

        DetachFromParent(_primaryVideoControl);
        AttachToSlot(slot, _primaryVideoControl);
    }

    /// <summary>
    /// Attaches the shared secondary video control to the active theme's
    /// secondary video slot (if any). The slot name is provided via
    /// ThemeProperties.SecondaryVideoSlotName on the theme root.
    /// </summary>
    private void AttachSecondaryVideoToSlot(Control themeRoot)
    {
        if (DataContext is not Retromind.ViewModels.BigModeViewModel)
            return;

        var slotName = ThemeProperties.GetSecondaryVideoSlotName(themeRoot);
        if (string.IsNullOrWhiteSpace(slotName))
            return;

        var slot = themeRoot.FindControl<Control>(slotName);
        if (slot is null)
            return;

        DetachFromParent(_secondaryVideoControl);
        AttachToSlot(slot, _secondaryVideoControl);
    }

    /// <summary>
    /// Helper to detach a control from its current parent, if any.
    /// Supports Panel, ContentControl and Decorator.
    /// </summary>
    private static void DetachFromParent(Control control)
    {
        var parent = control.Parent;
        switch (parent)
        {
            case Panel oldPanel:
                oldPanel.Children.Remove(control);
                break;
            case ContentControl oldContent:
                if (ReferenceEquals(oldContent.Content, control))
                    oldContent.Content = null;
                break;
            case Decorator decorator:
                if (ReferenceEquals(decorator.Child, control))
                    decorator.Child = null;
                break;
        }
    }

    /// <summary>
    /// Helper to attach a control to a generic slot. Supports Panel,
    /// ContentControl and Decorator (e.g. Border).
    /// </summary>
    private static void AttachToSlot(Control slot, Control child)
    {
        switch (slot)
        {
            case Panel panel:
                panel.Children.Clear();
                panel.Children.Add(child);
                break;
            case ContentControl cc:
                cc.Content = child;
                break;
            case Decorator decorator:
                decorator.Child = child;
                break;
        }
    }

    private void ApplyVideoStretchMode(Control themeRoot)
    {
        // Only override the current stretch when the theme explicitly sets it.
        if (!themeRoot.IsSet(ThemeProperties.VideoStretchModeProperty))
            return;

        var raw = ThemeProperties.GetVideoStretchMode(themeRoot);
        if (string.IsNullOrWhiteSpace(raw))
            return;

        if (!TryParseStretch(raw, out var stretch))
            return;

        _primaryVideoControl.Stretch = stretch;
    }

    private static bool TryParseStretch(string raw, out Stretch stretch)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "fill":
                stretch = Stretch.Fill;
                return true;
            case "uniform":
                stretch = Stretch.Uniform;
                return true;
            case "uniformtofill":
                stretch = Stretch.UniformToFill;
                return true;
            default:
                stretch = Stretch.Uniform;
                return false;
        }
    }

    /// <summary>
    /// Updates the right-hand system layout (SystemLayoutHost) when the SystemHost
    /// theme is active. Selects and loads the per-system subtheme based on the
    /// current node's SystemPreviewThemeId.
    ///
    /// The Theme itself (metadata + cached XAML) is reused from _systemThemeCache,
    /// but a fresh view instance is created on each call via Theme.CreateView().
    /// This keeps category switching fast while avoiding "already has a visual parent"
    /// crashes from reusing the same UserControl instance.
    /// </summary>
    private void UpdateSystemLayoutForSelection(bool animateTransition = true)
    {
        if (!_isSystemHostTheme || _systemLayoutHost is null)
            return;

        if (DataContext is not Retromind.ViewModels.BigModeViewModel vm)
            return;

        var generation = ++_systemLayoutTransitionGeneration;
        _ = RunSystemLayoutUpdateSafelyAsync(vm, generation, animateTransition);
    }

    private async Task RunSystemLayoutUpdateSafelyAsync(
        Retromind.ViewModels.BigModeViewModel vm,
        int generation,
        bool animateTransition)
    {
        try
        {
            await UpdateSystemLayoutForSelectionAsync(vm, generation, animateTransition);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BigModeHost] System layout transition failed: {ex.Message}");

            if (generation == _systemLayoutTransitionGeneration && _systemLayoutHost is not null)
                _systemLayoutHost.Opacity = 1;
        }
    }

    private async Task UpdateSystemLayoutForSelectionAsync(
        Retromind.ViewModels.BigModeViewModel vm,
        int generation,
        bool animateTransition)
    {
        if (!_isSystemHostTheme || _systemLayoutHost is null)
            return;

        if (vm.SelectedEntry is Retromind.Services.BigMode.BigModeMediaNavigationEntry)
        {
            // Reuse the media view within a level; selection updates bindings and
            // the existing video pipeline. Never replace the library projections.
            if (_systemLayoutHost.Content is not BigModeMediaPreviewView mediaView)
            {
                SetPrimaryVideoPresentationVisible(visible: false, animate: false);
                mediaView = new BigModeMediaPreviewView { DataContext = vm };
                _systemLayoutHost.Content = mediaView;
                PruneDetachedTunedListBoxes();
                AttachPrimaryVideoToSlot(mediaView, new Theme(mediaView, new ThemeSounds(),
                    _activeTheme!.BasePath, primaryVideoEnabled: _activeTheme.PrimaryVideoEnabled, secondaryVideoEnabled: false));
            }
            _systemLayoutHost.Opacity = 1;
            vm.CanShowVideo = _activeTheme!.PrimaryVideoEnabled;
            vm.VideoFadeDurationMs = ThemeProperties.GetVideoFadeDurationMs(_activeTheme.View);
            _primaryVideoControl.RetainPreviousSurfaceDuringFade =
                ThemeProperties.GetVideoRetainPreviousFrameDuringFade(_activeTheme.View);
            ConfigureSystemVideoPresentationGate(vm, generation);
            return;
        }

        PreserveOutgoingVideoSlotDuringSystemTransition(animateTransition);

        var node = vm.SelectedCategory;
        if (node is null)
        {
            if (animateTransition && _systemLayoutHost.Content != null)
            {
                SetOpacityTransition(_systemLayoutHost, SystemLayoutCrossfadeMs);
                _systemLayoutHost.Opacity = 0;
                await Task.Delay(SystemLayoutCrossfadeMs);

                if (generation != _systemLayoutTransitionGeneration)
                    return;
            }

            SetPrimaryVideoPresentationVisible(visible: false, animate: false);
            _systemLayoutHost.Content = null;
            _systemLayoutHost.Opacity = 1;
            PruneDetachedTunedListBoxes();
            vm.CanShowVideo = false;
            return;
        }

        // Resolve system preview theme id with a safe default
        // The id corresponds to a folder under Themes/System (e.g. "Default", "C64")
        var id = string.IsNullOrWhiteSpace(node.SystemPreviewThemeId)
            ? SystemThemeDiscovery.DefaultThemeId
            : node.SystemPreviewThemeId;
        
        if (!TryCreateSystemSubtheme(id, vm, out var systemTheme, out var subView))
        {
            SetPrimaryVideoPresentationVisible(visible: false, animate: false);
            _systemLayoutHost.Content = null;
            _systemLayoutHost.Opacity = 1;
            PruneDetachedTunedListBoxes();
            vm.CanShowVideo = false;
            return;
        }

        // Keep each subtheme bound to the node it represents. During the
        // crossfade the old view therefore retains its previous texts and
        // artwork instead of immediately adopting the new live selection.
        ThemeProperties.SetSystemPreviewNode(subView, node);

        // Gate the shared video before it is reparented so no frame from the
        // previous system can appear in the new bezel.
        SetPrimaryVideoPresentationVisible(visible: false, animate: false);

        Control? oldContent = null;
        Grid? crossfadeLayer = null;
        if (animateTransition && _systemLayoutHost.Content is Control currentContent)
        {
            oldContent = currentContent;
            crossfadeLayer = new Grid
            {
                ClipToBounds = true
            };

            subView.Opacity = 0;
            _systemLayoutHost.Content = null;
            crossfadeLayer.Children.Add(oldContent);
            crossfadeLayer.Children.Add(subView);
            _systemLayoutHost.Content = crossfadeLayer;
        }
        else
        {
            _systemLayoutHost.Content = subView;
        }

        _systemLayoutHost.Opacity = 1;
        ApplyThemeTuning(subView);

        AnimateVisualSlots(subView);
        RequestSelectionArtifactRepaint(subView);

        // When we are inside the SystemHost theme, the per-system subtheme
        // can define its own primary video slot. Attach the shared primary
        // video control here so the system view uses the main channel.
        AttachPrimaryVideoToSlot(subView, systemTheme);

        // Attach the secondary video control to the system subtheme, if it exposes
        // a secondary video slot name (e.g. via SecondaryVideoSlotName)
        AttachSecondaryVideoToSlot(subView);

        // The active system subtheme owns the primary video slot and therefore
        // determines whether the shared preview channel may be used.
        vm.CanShowVideo = systemTheme.PrimaryVideoEnabled;
        vm.VideoFadeDurationMs = ThemeProperties.GetVideoFadeDurationMs(subView);
        _primaryVideoControl.RetainPreviousSurfaceDuringFade =
            ThemeProperties.GetVideoRetainPreviousFrameDuringFade(subView);

        ConfigureSystemVideoPresentationGate(vm, generation);

        if (crossfadeLayer is not null && oldContent is not null)
        {
            SetOpacityTransition(oldContent, SystemLayoutCrossfadeMs);
            SetOpacityTransition(subView, SystemLayoutCrossfadeMs);
            oldContent.Opacity = 0;
            subView.Opacity = 1;

            await Task.Delay(SystemLayoutCrossfadeMs);

            if (generation != _systemLayoutTransitionGeneration)
                return;

            crossfadeLayer.Children.Remove(subView);
            _systemLayoutHost.Content = subView;
            PruneDetachedTunedListBoxes();
        }
    }

    private void PreserveOutgoingVideoSlotDuringSystemTransition(bool animateTransition)
    {
        if (!animateTransition || _systemLayoutHost?.Content == null)
            return;

        // The Default system layout collapses its video slot as soon as the VM
        // hides the old preview. Keep the outgoing aperture opaque until that
        // layout has faded away, otherwise its logo/wallpaper flashes through
        // while the shared video control is moved to the incoming subtheme.
        if (_primaryVideoControl.Parent is not Control outgoingSlot)
            return;

        outgoingSlot.IsVisible = true;
        if (outgoingSlot is Border border)
            border.Background = Brushes.Black;
    }

    private bool TryCreateSystemSubtheme(
        string id,
        Retromind.ViewModels.BigModeViewModel vm,
        out Theme systemTheme,
        out Control subView)
    {
        if (!_systemThemeCache.TryGetValue(id, out systemTheme!))
        {
            try
            {
                var relativePath = System.IO.Path.Combine("System", id, "theme.axaml");
                systemTheme = ThemeLoader.LoadTheme(relativePath);
            }
            catch
            {
                if (string.Equals(
                        id,
                        SystemThemeDiscovery.DefaultThemeId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    subView = null!;
                    return false;
                }

                try
                {
                    var fallbackPath = System.IO.Path.Combine(
                        "System",
                        SystemThemeDiscovery.DefaultThemeId,
                        "theme.axaml");
                    systemTheme = ThemeLoader.LoadTheme(fallbackPath);
                }
                catch
                {
                    subView = null!;
                    return false;
                }
            }

            _systemThemeCache[id] = systemTheme;
            TouchSystemThemeCache(id);
            TrimSystemThemeCacheIfNeeded();
        }
        else
        {
            TouchSystemThemeCache(id);
        }

        // Theme metadata/XAML is cached, while each visual gets a fresh instance.
        subView = systemTheme.CreateView();
        subView.DataContext = vm;
        return true;
    }

    private void ConfigureSystemVideoPresentationGate(
        Retromind.ViewModels.BigModeViewModel vm,
        int generation)
    {
        var state = vm.GetPreviewPresentationState();
        if (!state.HasTargetVideo)
        {
            _waitingForSystemVideoFrame = false;
            return;
        }

        if (state.CanReuseCurrentFrame)
        {
            _waitingForSystemVideoFrame = false;
            _primaryVideoControl.SnapToActiveSurface();
            SetPrimaryVideoPresentationVisible(visible: true, animate: false);
            return;
        }

        _waitingForSystemVideoFrame = true;
        _waitingSystemVideoGeneration = generation;
        _waitingSystemVideoFrameRevision = state.FrameRevision;
    }

    private void TryRevealSystemVideoAfterFrameReady()
    {
        if (!_isSystemHostTheme ||
            !_waitingForSystemVideoFrame ||
            _waitingSystemVideoGeneration != _systemLayoutTransitionGeneration ||
            DataContext is not Retromind.ViewModels.BigModeViewModel vm)
        {
            return;
        }

        var state = vm.GetPreviewPresentationState();
        if (!state.HasTargetVideo)
        {
            _waitingForSystemVideoFrame = false;
            return;
        }

        if (!state.CanReuseCurrentFrame ||
            state.FrameRevision <= _waitingSystemVideoFrameRevision)
        {
            return;
        }

        _waitingForSystemVideoFrame = false;
        _primaryVideoControl.SnapToActiveSurface();
        SetPrimaryVideoPresentationVisible(visible: true, animate: true);
    }

    private void SetPrimaryVideoPresentationVisible(bool visible, bool animate)
    {
        SetOpacityTransition(_primaryVideoControl, animate ? SystemVideoRevealFadeMs : 0);
        _primaryVideoControl.Opacity = visible ? 1 : 0;
    }

    private static void SetOpacityTransition(Control target, int durationMs)
    {
        target.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = OpacityProperty,
                Duration = TimeSpan.FromMilliseconds(Math.Max(0, durationMs)),
                Easing = new CubicEaseOut()
            }
        };
    }

    private void TouchSystemThemeCache(string key)
    {
        if (_systemThemeLruNodes.TryGetValue(key, out var node))
        {
            _systemThemeLru.Remove(node);
            _systemThemeLru.AddLast(node);
            return;
        }

        var newNode = _systemThemeLru.AddLast(key);
        _systemThemeLruNodes[key] = newNode;
    }

    private void TrimSystemThemeCacheIfNeeded()
    {
        while (_systemThemeCache.Count > SystemThemeCacheLimit && _systemThemeLru.First != null)
        {
            var oldestNode = _systemThemeLru.First;
            var oldestKey = oldestNode!.Value;

            _systemThemeLru.RemoveFirst();
            _systemThemeLruNodes.Remove(oldestKey);
            _systemThemeCache.Remove(oldestKey);
        }
    }
    
    private void UnhookThemeTuning()
    {
        CancelPrimaryMediaGate();

        foreach (var lb in _tunedListBoxes)
        {
            lb.SelectionChanged -= OnListBoxSelectionChanged;
            lb.ContainerPrepared -= OnListBoxContainerPrepared;
        }

        _tunedListBoxes.Clear();
    }

    private void PruneDetachedTunedListBoxes()
    {
        for (var i = _tunedListBoxes.Count - 1; i >= 0; i--)
        {
            var listBox = _tunedListBoxes[i];
            if (listBox.IsAttachedToVisualTree())
                continue;

            listBox.SelectionChanged -= OnListBoxSelectionChanged;
            listBox.ContainerPrepared -= OnListBoxContainerPrepared;
            _tunedListBoxes.RemoveAt(i);
        }
    }

    private void ApplyThemeTuning(Control themeRoot)
    {
        PruneDetachedTunedListBoxes();

        // Read tuning values from theme root (attached properties).
        var selectedScale = ThemeProperties.GetSelectedScale(themeRoot);
        var unselectedOpacity = ThemeProperties.GetUnselectedOpacity(themeRoot);
        var selectedGlowOpacity = ThemeProperties.GetSelectedGlowOpacity(themeRoot);
        var selectedGlowRadius = ThemeProperties.GetSelectedGlowRadius(themeRoot);
        var circularWindowSize = ThemeProperties.GetCircularWindowSize(themeRoot);
        var circularLogoPreloadCount = ThemeProperties.GetCircularLogoPreloadCount(themeRoot);

        var fadeMs = ThemeProperties.GetFadeDurationMs(themeRoot);
        var moveMs = ThemeProperties.GetMoveDurationMs(themeRoot);

        var panelPadding = ThemeProperties.GetPanelPadding(themeRoot);
        var headerSpacing = ThemeProperties.GetHeaderSpacing(themeRoot);

        var titleFontSize = ThemeProperties.GetTitleFontSize(themeRoot);
        var bodyFontSize = ThemeProperties.GetBodyFontSize(themeRoot);
        var captionFontSize = ThemeProperties.GetCaptionFontSize(themeRoot);

        var titleFontFamily = ThemeFontFamilyConverter.ResolveFontFamily(
            ThemeProperties.GetTitleFontFamily(themeRoot));
        var bodyFontFamily = ThemeFontFamilyConverter.ResolveFontFamily(
            ThemeProperties.GetBodyFontFamily(themeRoot));
        var captionFontFamily = ThemeFontFamilyConverter.ResolveFontFamily(
            ThemeProperties.GetCaptionFontFamily(themeRoot));
        var monoFontFamily = ThemeFontFamilyConverter.ResolveFontFamily(
            ThemeProperties.GetMonoFontFamily(themeRoot));

        var accent = ThemeProperties.GetAccentColor(themeRoot);

        if (DataContext is Retromind.ViewModels.BigModeViewModel vm)
        {
            vm.CircularLogoPreloadCount = circularLogoPreloadCount;
            vm.CircularWindowSize = circularWindowSize;
        }
        
        // Selection UX: apply to ALL ListBoxes in the theme visual tree.
        // We use ContainerPrepared + SelectionChanged so it works with virtualization.
        foreach (var lb in themeRoot.GetVisualDescendants())
        {
            if (lb is not ListBox listBox)
                continue;

            if (ThemeProperties.GetUseHostListGuardrails(listBox))
            {
                // BigMode is controller/keyboard driven; disable pointer hit-testing on nav lists
                // to avoid pointerover-related stale visuals on some compositors.
                listBox.IsHitTestVisible = false;
                listBox.UseLayoutRounding = true;
                listBox.ClipToBounds = true;
                listBox.Focusable = false;
                EnsureListViewportBackground(listBox);
            }

            // Themes can explicitly disable the generic host effect.
            if (!ThemeProperties.GetUseHostSelectionEffects(listBox))
                continue;

            if (!_tunedListBoxes.Contains(listBox))
            {
                listBox.SelectionChanged += OnListBoxSelectionChanged;
                listBox.ContainerPrepared += OnListBoxContainerPrepared;
                _tunedListBoxes.Add(listBox);
            }

            // Apply current selection state for realized containers.
            ApplySelectionVisuals(listBox, selectedScale, unselectedOpacity, selectedGlowOpacity, selectedGlowRadius, fadeMs, moveMs, accent);
        }

        // Spacing/Padding: opt-in via classes (theme authors can just add Classes="rm-panel"/"rm-header")
        foreach (var v in themeRoot.GetVisualDescendants())
        {
            if (v is not Control c)
                continue;

            if (c.Classes.Contains("rm-panel"))
            {
                // Prefer Border.Padding when possible; fallback to Margin.
                if (c is Border border)
                {
                    border.Padding = panelPadding;
                }
                else
                {
                    c.Margin = panelPadding;
                }
            }

            if (c is StackPanel sp && sp.Classes.Contains("rm-header"))
            {
                sp.Spacing = headerSpacing;
            }
        }

        // Typography defaults: opt-in via classes (rm-title/rm-body/rm-caption/rm-mono)
        foreach (var v in themeRoot.GetVisualDescendants())
        {
            if (v is not TextBlock tb)
                continue;

            if (tb.Classes.Contains("rm-title"))
            {
                tb.FontSize = titleFontSize;
                if (titleFontFamily != null)
                    tb.FontFamily = titleFontFamily;
            }
            else if (tb.Classes.Contains("rm-body"))
            {
                tb.FontSize = bodyFontSize;
                if (bodyFontFamily != null)
                    tb.FontFamily = bodyFontFamily;
            }
            else if (tb.Classes.Contains("rm-caption"))
            {
                tb.FontSize = captionFontSize;
                if (captionFontFamily != null)
                    tb.FontFamily = captionFontFamily;
            }
            else if (tb.Classes.Contains("rm-mono"))
            {
                if (monoFontFamily != null)
                    tb.FontFamily = monoFontFamily;
            }
        }
    }

    private void OnListBoxContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (sender is not ListBox listBox)
            return;

        if (!TryResolveTuningRoot(listBox, out var themeRoot))
            return;

        var selectedScale = ThemeProperties.GetSelectedScale(themeRoot);
        var unselectedOpacity = ThemeProperties.GetUnselectedOpacity(themeRoot);
        var selectedGlowOpacity = ThemeProperties.GetSelectedGlowOpacity(themeRoot);
        var selectedGlowRadius = ThemeProperties.GetSelectedGlowRadius(themeRoot);
        var fadeMs = ThemeProperties.GetFadeDurationMs(themeRoot);
        var moveMs = ThemeProperties.GetMoveDurationMs(themeRoot);
        var accent = ThemeProperties.GetAccentColor(themeRoot);

        // Ensure newly realized container gets the correct visuals.
        ApplySelectionVisuals(listBox, selectedScale, unselectedOpacity, selectedGlowOpacity, selectedGlowRadius, fadeMs, moveMs, accent);

    }

    private void OnListBoxSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not ListBox listBox)
            return;

        if (!TryResolveTuningRoot(listBox, out var themeRoot))
            return;

        var selectedScale = ThemeProperties.GetSelectedScale(themeRoot);
        var unselectedOpacity = ThemeProperties.GetUnselectedOpacity(themeRoot);
        var selectedGlowOpacity = ThemeProperties.GetSelectedGlowOpacity(themeRoot);
        var selectedGlowRadius = ThemeProperties.GetSelectedGlowRadius(themeRoot);
        var fadeMs = ThemeProperties.GetFadeDurationMs(themeRoot);
        var moveMs = ThemeProperties.GetMoveDurationMs(themeRoot);
        var accent = ThemeProperties.GetAccentColor(themeRoot);

        ApplySelectionVisuals(listBox, selectedScale, unselectedOpacity, selectedGlowOpacity, selectedGlowRadius, fadeMs, moveMs, accent);

    }

    private bool TryResolveTuningRoot(ListBox listBox, out Control themeRoot)
    {
        if (HasLocalTuningProps(listBox))
        {
            themeRoot = listBox;
            return true;
        }

        foreach (var ancestor in listBox.GetVisualAncestors())
        {
            if (ancestor is not Control control)
                continue;

            if (!HasLocalTuningProps(control))
                continue;

            themeRoot = control;
            return true;
        }

        if (_themePresenter.Content is Control fallback)
        {
            themeRoot = fallback;
            return true;
        }

        themeRoot = null!;
        return false;
    }

    private static bool HasLocalTuningProps(AvaloniaObject obj)
    {
        return obj.IsSet(ThemeProperties.NameProperty) ||
               obj.IsSet(ThemeProperties.SelectedScaleProperty) ||
               obj.IsSet(ThemeProperties.UnselectedOpacityProperty) ||
               obj.IsSet(ThemeProperties.SelectedGlowOpacityProperty) ||
               obj.IsSet(ThemeProperties.SelectedGlowRadiusProperty) ||
               obj.IsSet(ThemeProperties.FadeDurationMsProperty) ||
               obj.IsSet(ThemeProperties.MoveDurationMsProperty) ||
               obj.IsSet(ThemeProperties.AccentColorProperty);
    }

    private static void ApplySelectionVisuals(
        ListBox listBox,
        double selectedScale,
        double unselectedOpacity,
        double selectedGlowOpacity,
        double selectedGlowRadius,
        int fadeMs,
        int moveMs,
        Color? accentColor)
    {
        var fadeDuration = TimeSpan.FromMilliseconds(Math.Clamp(fadeMs, 0, 5000));
        var moveDuration = TimeSpan.FromMilliseconds(Math.Clamp(moveMs, 0, 5000));
        var highlight = accentColor.HasValue
            ? Color.FromArgb(0x5A, accentColor.Value.R, accentColor.Value.G, accentColor.Value.B)
            : Color.FromArgb(0x5A, 0x3E, 0x8F, 0xBD);
        var selectedBrush = new SolidColorBrush(highlight);
        var unselectedBrush = ResolveUnselectedRowBackground(listBox);

        // Walk realized containers only (virtualization-friendly).
        for (int i = 0; i < listBox.ItemCount; i++)
        {
            if (listBox.ContainerFromIndex(i) is not ListBoxItem item)
                continue;

            var isSelected = item.IsSelected;
            item.UseLayoutRounding = true;

            // Enforce deterministic selection visuals at local-value precedence.
            // This prevents stale pointer/focus style overlays from showing a second marker.
            // Always paint a real row fill for unselected items. On some Linux compositors,
            // fully transparent rows can leave stale highlight pixels.
            item.Background = isSelected ? selectedBrush : unselectedBrush;
            item.BorderBrush = Brushes.Transparent;
            item.BorderThickness = new Thickness(0);

            // Base values
            item.Opacity = isSelected ? 1.0 : Math.Clamp(unselectedOpacity, 0.0, 1.0);
            item.RenderTransformOrigin = RelativePoint.Center;

            // Apply scaling only when explicitly requested (> 1), otherwise keep text crisp.
            var normalizedSelectedScale = Math.Clamp(selectedScale, 0.1, 4.0);
            var applyScale = normalizedSelectedScale > 1.001;
            if (!applyScale)
            {
                item.RenderTransform = null;
            }
            else
            {
                // Ensure transform exists
                if (item.RenderTransform is not ScaleTransform st)
                {
                    st = new ScaleTransform(1, 1);
                    item.RenderTransform = st;
                }

                var scale = isSelected ? normalizedSelectedScale : 1.0;
                st.ScaleX = scale;
                st.ScaleY = scale;
            }

            // Selected glow as a subtle drop shadow on the whole container
            if (isSelected && selectedGlowOpacity > 0.001)
            {
                var glowColor = accentColor ?? Colors.Gold;

                item.Effect = new DropShadowEffect
                {
                    Color = glowColor,
                    BlurRadius = Math.Clamp(selectedGlowRadius, 0.0, 96.0),
                    OffsetX = 0,
                    OffsetY = 0,
                    Opacity = Math.Clamp(selectedGlowOpacity, 0.0, 1.0)
                };
            }
            else
            {
                item.Effect = null;
            }

            // Transitions: keep them small and predictable.
            item.Transitions = new Transitions
            {
                new DoubleTransition { Property = OpacityProperty, Duration = fadeDuration, Easing = new CubicEaseOut() },
                new TransformOperationsTransition { Property = Visual.RenderTransformProperty, Duration = moveDuration, Easing = new CubicEaseOut() }
            };
        }
    }

    private async Task NotifyViewReadyAfterRenderAsync(
        Retromind.ViewModels.BigModeViewModel viewModel,
        Control themeRoot,
        int generation)
    {
        try
        {
            // Wait a few real dispatcher passes so the theme is fully built
            // before LibVLC starts playback.
            await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
            await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
            await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);

            if (generation != _viewReadyGeneration ||
                !this.IsAttachedToVisualTree() ||
                !ReferenceEquals(DataContext, viewModel) ||
                !ReferenceEquals(_themePresenter.Content, themeRoot))
            {
                return;
            }

            viewModel.NotifyViewReady();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BigModeHost] View-ready scheduling failed: {ex.Message}");
        }
    }

    private static IBrush ResolveUnselectedRowBackground(ListBox listBox)
    {
        foreach (var ancestor in listBox.GetVisualAncestors())
        {
            ISolidColorBrush? solid = ancestor switch
            {
                Border { Background: ISolidColorBrush b } when b.Color.A > 0 => b,
                Panel { Background: ISolidColorBrush p } when p.Color.A > 0 => p,
                TemplatedControl { Background: ISolidColorBrush t } when t.Color.A > 0 => t,
                _ => null
            };

            if (solid == null)
                continue;

            // Keep the theme hue but force a meaningful alpha to overwrite stale pixels.
            var c = solid.Color;
            return new SolidColorBrush(Color.FromArgb(0x44, c.R, c.G, c.B));
        }

        return new SolidColorBrush(Color.FromArgb(0x44, 0x20, 0x23, 0x2A));
    }

    private static void EnsureListViewportBackground(ListBox listBox)
    {
        if (listBox.Background is ISolidColorBrush ownBg && ownBg.Color.A >= 0x30)
            return;

        foreach (var ancestor in listBox.GetVisualAncestors())
        {
            ISolidColorBrush? solid = ancestor switch
            {
                Border { Background: ISolidColorBrush b } when b.Color.A > 0 => b,
                Panel { Background: ISolidColorBrush p } when p.Color.A > 0 => p,
                TemplatedControl { Background: ISolidColorBrush t } when t.Color.A > 0 => t,
                _ => null
            };

            if (solid == null)
                continue;

            var c = solid.Color;
            listBox.Background = new SolidColorBrush(Color.FromArgb(0x66, c.R, c.G, c.B));
            return;
        }

        listBox.Background = new SolidColorBrush(Color.FromArgb(0x66, 0x20, 0x23, 0x2A));
    }

}
