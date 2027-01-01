using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed class DesktopBigModeSession
{
    private readonly AppSettings _settings;
    private readonly Func<Window?> _getWindow;
    private readonly Func<MediaItem, Task<LaunchResult?>> _playMedia;
    private readonly Func<Task<bool>> _syncDesktopSelection;
    private readonly Action<BigModeHostView> _restoreGameFocus;
    private readonly DesktopHeapTrim _heapTrim;
    private readonly Action<string, Exception>? _reportCleanupFailure;
    private Presentation? _presentation;
    private Task _closeTask = Task.CompletedTask;
    private TaskCompletionSource? _opening;
    private FailedOpening? _failedOpening;
    private bool _shutdownRequested;

    internal DesktopBigModeSession(
        AppSettings settings,
        Func<Window?> getWindow,
        Func<MediaItem, Task<LaunchResult?>> playMedia,
        Func<Task<bool>> syncDesktopSelection,
        Action<BigModeHostView>? restoreGameFocus = null,
        DesktopHeapTrim? heapTrim = null,
        Action<string, Exception>? reportCleanupFailure = null)
    {
        _settings = settings;
        _getWindow = getWindow;
        _playMedia = playMedia;
        _syncDesktopSelection = syncDesktopSelection;
        _restoreGameFocus = restoreGameFocus ?? RestoreGameFocus;
        _heapTrim = heapTrim ?? new DesktopHeapTrim(GlibcHeapTrim.Operation);
        _reportCleanupFailure = reportCleanupFailure;
    }

    internal BigModeHostView? Content => _presentation?.Host;
    internal bool IsOpen => _presentation != null;
    internal BigModeViewModel? ActiveViewModel => _presentation is { IsClosing: false } open ? open.ViewModel : null;
    internal event Action? ContentChanged;

    internal Task OpenAsync(Func<Theme, BigModeViewModel> createViewModel, Action? prepare = null) =>
        OpenAsync((theme, _) => createViewModel(theme), prepare);

    internal async Task OpenAsync(Func<Theme, Action<BigModeViewModel>, BigModeViewModel> createViewModel,
        Action? prepare = null, Action<Exception, bool>? onFailure = null)
    {
        if (IsOpen || _opening != null || _shutdownRequested)
            return;

        // Shutdown joins the lifetime of the attempt, not its exception. Publish
        // the gate before invoking any callback that could request shutdown.
        var opening = _opening = new(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var (generation, runningTrim) = _heapTrim.BeginSession();
            await runningTrim;
            if (_shutdownRequested)
                return;

            await OpenCoreAsync(createViewModel, prepare, generation);
        }
        catch (Exception ex) when (onFailure != null && ex is not OutOfMemoryException)
        {
            if (_failedOpening != null)
                _failedOpening.Report = showDesktop => onFailure(ex, showDesktop);
            else
                onFailure(ex, true);
        }
        finally
        {
            _opening = null;
            opening.SetResult();
        }
    }

    private async Task OpenCoreAsync(Func<Theme, Action<BigModeViewModel>, BigModeViewModel> createViewModel,
        Action? prepare, long generation)
    {
        var window = _getWindow();
        var desktopWindows = new List<DesktopWindow>();
        if (window != null)
            CaptureOwnedWindows(window, desktopWindows);

        // Hiding an owner also hides its dialogs and ends their modal session.
        if (desktopWindows.Any(item => item.Window.IsDialog))
            return;

        var previousWindowState = window?.WindowState ?? WindowState.Maximized;
        BigModeViewModel? viewModel = null;
        BigModeHostView? host = null;
        Presentation? presentation = null;

        try
        {
            prepare?.Invoke();
            // Hide children first. Avalonia clears ownership on Hide, so keep the original tree.
            for (var index = desktopWindows.Count - 1; index >= 0; index--)
                desktopWindows[index].Window.Hide();

            // BigMode opens at the virtual root, with its own theme setting.
            var initialThemePath = GetEffectiveThemePath(null);
            var initialTheme = ThemeLoader.LoadTheme(initialThemePath);
            viewModel = createViewModel(initialTheme, partial => viewModel = partial);
            host = new BigModeHostView
            {
                Focusable = true,
                Opacity = 0,
                IsHitTestVisible = false
            };
            host.DataContext = viewModel;
            var themeSwitcher = new BigModeThemeSwitcher(
                viewModel, host, initialThemePath, GetEffectiveThemePath, ThemeLoader.LoadTheme,
                viewModel.PrepareForThemeSwapAsync);
            presentation = new Presentation(viewModel, host, previousWindowState, themeSwitcher, generation, desktopWindows);
            var opened = presentation;

            viewModel.RequestPlay += item => PlayAsync(opened, item);
            viewModel.RequestApplicationExit += () => UiThreadHelper.InvokeAsync(() => _getWindow()?.Close());

            // Attach the host while hidden so fullscreen sizing and layout can settle before it is revealed.
            _presentation = opened;
            ContentChanged?.Invoke();
            host.SetThemeContent(initialTheme.View, initialTheme);
            host.RevealAfterInitialLayout();

            themeSwitcher.Refresh();
            viewModel.RequestClose += () => UiThreadHelper.InvokeAsync(() => CloseOnUiThread(opened, restoreDesktop: true));

            viewModel.InvalidatePreviewCaches(stopCurrentPreview: false);

            // Wayland confirms fullscreen asynchronously. Request it only after
            // the host has opened successfully, so rollback cannot race that request.
            if (window != null && previousWindowState != WindowState.FullScreen)
                window.WindowState = WindowState.FullScreen;
        }
        catch
        {
            try
            {
                if (presentation != null && ReferenceEquals(_presentation, presentation))
                {
                    // Use the normal retirement path for a host that was already published.
                    await CloseOnUiThread(presentation, restoreDesktop: false);
                }
                else
                {
                    if (presentation != null)
                        RunCleanupStep("BigMode theme switcher", presentation.ThemeSwitcher.Dispose);
                    try
                    {
                        if (viewModel != null)
                            await viewModel.DisposeAsync();
                    }
                    finally
                    {
                        if (host != null)
                            RunCleanupStep("BigMode theme host", host.RetireThemeContent);
                    }
                }
            }
            catch (Exception ex)
            {
                ReportCleanupFailure("BigMode rollback", ex);
            }
            finally
            {
                if (_shutdownRequested)
                    _failedOpening = new(window, previousWindowState, desktopWindows);
                else
                    RestoreDesktopWindows(window, previousWindowState, desktopWindows);
            }

            throw;
        }
    }

    internal Task PrepareForShutdown()
    {
        _shutdownRequested = true;
        _ = _heapTrim.CancelAndGetRunning();
        return _opening?.Task ?? _closeTask;
    }

    internal void ResumeAfterCancelledShutdown()
    {
        _shutdownRequested = false;
        if (_failedOpening is not { } failed) return;
        _failedOpening = null;
        RestoreDesktopWindows(failed.Window, failed.State, failed.Windows);
        failed.Report?.Invoke(true);
    }

    internal bool CaptureShutdownNavigation() => ActiveViewModel?.CaptureNavigationState() == true;

    internal Task ShutdownAsync() => UiThreadHelper.InvokeAsync(async () =>
    {
        _shutdownRequested = true;
        var runningTrim = _heapTrim.CancelAndGetRunning();
        try
        {
            if (_opening != null)
                await _opening.Task;
            var hidden = _presentation?.DesktopWindows ?? _failedOpening?.Windows;
            // Preserve the original diagnostic even on final shutdown, without opening a dialog.
            _failedOpening?.Report?.Invoke(false);
            _failedOpening = null;
            if (_presentation is { } presentation)
                await CloseOnUiThread(presentation, restoreDesktop: false);
            else
                await _closeTask;

            // Hiding a window detached it from its owner. Include failed openings.
            if (hidden != null)
                for (var index = hidden.Count - 1; index >= 0; index--)
                {
                    var child = hidden[index].Window;
                    if (child.PlatformImpl != null)
                        RunCleanupStep("BigMode hidden window close", child.Close);
                }
        }
        finally
        {
            await runningTrim;
        }
    });

    private Task CloseOnUiThread(Presentation presentation, bool restoreDesktop)
    {
        if (!ReferenceEquals(_presentation, presentation))
            return Task.CompletedTask;
        if (presentation.IsClosing)
            return presentation.CloseTask;
        if (restoreDesktop && _shutdownRequested)
            return Task.CompletedTask;

        presentation.IsClosing = true;
        return _closeTask = presentation.CloseTask = FinishCloseAsync(presentation, restoreDesktop);
    }

    private async Task FinishCloseAsync(Presentation presentation, bool restoreDesktop)
    {
        var viewModel = presentation.ViewModel;
        if (restoreDesktop)
            RunCleanupStep("BigMode navigation capture", () => viewModel.CaptureNavigationState());
        RunCleanupStep("BigMode theme switcher", presentation.ThemeSwitcher.Dispose);

        var teardownSucceeded = false;
        try
        {
            // Keep the original host until VLC has stopped and released its
            // resources. The worker never needs the UI thread to finish.
            await viewModel.DisposeAsync();
            teardownSucceeded = viewModel.VideoTeardownSucceeded;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ReportCleanupFailure("BigMode view model", ex);
        }

        _presentation = null;
        RunCleanupStep("BigMode content notification", () => ContentChanged?.Invoke());
        RunCleanupStep("BigMode theme host", presentation.Host.RetireThemeContent);
        if (!restoreDesktop)
            return;

        try
        {
            RestoreDesktopWindows(_getWindow(), presentation.PreviousWindowState, presentation.DesktopWindows);

            var synchronized = await _syncDesktopSelection();
            if (synchronized && teardownSucceeded && !_shutdownRequested && _presentation == null)
                _ = _heapTrim.Schedule(presentation.Generation);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CoreApp] Could not restore desktop selection: {ex}");
        }
    }

    private static void CaptureOwnedWindows(Window owner, List<DesktopWindow> windows)
    {
        foreach (var child in owner.OwnedWindows)
        {
            if (!child.IsVisible)
                continue;
            windows.Add(new(child, owner, child.Position, child.ClientSize, child.WindowState));
            CaptureOwnedWindows(child, windows);
        }
    }

    private void RestoreDesktopWindows(Window? mainWindow, WindowState previousWindowState,
        IReadOnlyList<DesktopWindow> windows)
    {
        if (mainWindow is { WindowState: WindowState.FullScreen } && previousWindowState != WindowState.FullScreen)
            RunCleanupStep("BigMode main window state", () => mainWindow.WindowState = previousWindowState);

        // Avalonia requires a visible owner when a child is shown again.
        foreach (var item in windows)
        {
            var child = item.Window;
            if (child.PlatformImpl == null || child.IsVisible || !item.Owner.IsVisible)
                continue;

            RunCleanupStep("BigMode desktop window restore", () =>
            {
                var showActivated = child.ShowActivated;
                child.SetCurrentValue(Window.ShowActivatedProperty, false);
                try
                {
                    if (item.State == WindowState.Normal)
                    {
                        child.Position = item.Position;
                        RestoreWindowSize(child, item.Size);
                    }
                    child.Show(item.Owner);
                    if (child.WindowState != item.State)
                        child.WindowState = item.State;
                    if (item.State == WindowState.Normal && child.WindowDecorations != WindowDecorations.Full &&
                        child.TryGetPlatformHandle()?.HandleDescriptor == "XID")
                        RestoreX11SizeAfterMapping(child, item.Size);
                }
                finally { child.SetCurrentValue(Window.ShowActivatedProperty, showActivated); }
            });
        }
    }

    private static void RestoreWindowSize(Window window, Size size)
    {
        if (!window.SizeToContent.HasFlag(SizeToContent.Width))
            window.SetCurrentValue(Window.WidthProperty, size.Width);
        if (!window.SizeToContent.HasFlag(SizeToContent.Height))
            window.SetCurrentValue(Window.HeightProperty, size.Height);
    }

    private static void RestoreX11SizeAfterMapping(Window window, Size size)
    {
        // X11 reports the client-side decoration adjustment after Show has returned.
        // Correct that first native resize and let subsequent user resizes through.
        window.Resized += Resized;
        window.PropertyChanged += VisibilityChanged;
        window.Closed += Closed;

        void Resized(object? sender, WindowResizedEventArgs args)
        {
            Stop();
            if (args.Reason == WindowResizeReason.Unspecified && window.IsVisible)
                RestoreWindowSize(window, size);
        }

        void VisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == Window.IsVisibleProperty && !window.IsVisible)
                Stop();
        }

        void Closed(object? sender, EventArgs args) => Stop();

        void Stop()
        {
            window.Resized -= Resized;
            window.PropertyChanged -= VisibilityChanged;
            window.Closed -= Closed;
        }
    }

    private void RunCleanupStep(string step, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCleanupFailure(step, ex); }
    }

    private void ReportCleanupFailure(string step, Exception exception)
    {
        try
        {
            if (_reportCleanupFailure != null)
                _reportCleanupFailure(step, exception);
            else
                Debug.WriteLine($"[CoreApp] {step} failed: {exception}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CoreApp] Cleanup reporting failed: {ex.GetType().Name}");
        }
    }

    private async Task PlayAsync(Presentation presentation, MediaItem item)
    {
        var result = await _playMedia(item);
        if (result?.WasSessionTracked != true)
            return;

        // Only a tracked session has a reliable game-end boundary for restoring focus.
        await UiThreadHelper.InvokeAsync(() =>
        {
            if (ReferenceEquals(_presentation, presentation) && !presentation.IsClosing)
                _restoreGameFocus(presentation.Host);
        }, DispatcherPriority.Input);
    }

    private void RestoreGameFocus(BigModeHostView host)
    {
        if (_getWindow() is not { } window)
            return;

        if (window.WindowState != WindowState.FullScreen)
            window.WindowState = WindowState.FullScreen;

        window.Activate();
        host.Focus();
    }

    /// <summary>
    /// Resolves the effective theme file path for a navigation context. A null
    /// context represents the virtual library root and uses its dedicated setting.
    /// Every real node uses only its own ThemePath; themes are never inherited.
    /// Missing or invalid assignments fall back to Navigator, then Default.
    /// </summary>
    private string GetEffectiveThemePath(MediaNode? startNode) =>
        ResolveEffectiveThemePath(
            startNode,
            _settings.RootBigModeThemePath,
            AppPaths.ThemesRoot);

    internal static string ResolveEffectiveThemePath(
        MediaNode? node,
        string? rootThemePath,
        string themesRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(themesRoot);

        var assignedThemePath = node == null ? rootThemePath : node.ThemePath;
        if (ThemePathResolver.TryResolveThemeFilePath(
                themesRoot,
                assignedThemePath,
                out var assignedFullPath))
        {
            return assignedFullPath;
        }

        if (ThemeDiscovery.IsFormerGalleryAssignment(assignedThemePath, themesRoot) &&
            ThemePathResolver.TryResolveThemeFilePath(themesRoot, ThemeDiscovery.DefaultThemePath, out var gallerySuccessor))
        {
            return gallerySuccessor;
        }

        if (!string.IsNullOrWhiteSpace(assignedThemePath))
            Debug.WriteLine($"[Theme] Assigned theme path is invalid or unavailable: '{assignedThemePath}'.");

        if (!ThemePathResolver.TryResolveThemeFilePath(
                themesRoot,
                ThemeDiscovery.RootFallbackThemePath,
                out var fallbackThemePath) &&
            !ThemePathResolver.TryResolveThemeFilePath(
                themesRoot,
                ThemeDiscovery.DefaultThemePath,
                out fallbackThemePath))
        {
            fallbackThemePath = Path.GetFullPath(
                Path.Combine(themesRoot, ThemeDiscovery.RootFallbackThemePath));
        }
        Debug.WriteLine($"[Theme] No valid local theme assigned, using fallback: {fallbackThemePath}");
        return fallbackThemePath;
    }

    private sealed record DesktopWindow(Window Window, Window Owner, PixelPoint Position, Size Size, WindowState State);

    private sealed record FailedOpening(Window? Window, WindowState State, IReadOnlyList<DesktopWindow> Windows)
    {
        internal Action<bool>? Report { get; set; }
    }

    private sealed record Presentation(BigModeViewModel ViewModel, BigModeHostView Host,
        WindowState PreviousWindowState, BigModeThemeSwitcher ThemeSwitcher, long Generation,
        IReadOnlyList<DesktopWindow> DesktopWindows)
    {
        internal bool IsClosing { get; set; }
        internal Task CloseTask { get; set; } = Task.CompletedTask;
    }
}
