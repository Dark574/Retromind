using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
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
    private bool _opening;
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

    internal async Task OpenAsync(Func<Theme, BigModeViewModel> createViewModel, Action? prepare = null)
    {
        if (IsOpen || _opening || _shutdownRequested)
            return;

        _opening = true;
        try
        {
            var (generation, runningTrim) = _heapTrim.BeginSession();
            await runningTrim;
            if (_shutdownRequested)
                return;

            prepare?.Invoke();
            await OpenCoreAsync(createViewModel, generation);
        }
        finally
        {
            _opening = false;
        }
    }

    private async Task OpenCoreAsync(Func<Theme, BigModeViewModel> createViewModel, long generation)
    {
        var window = _getWindow();
        var previousWindowState = window?.WindowState ?? WindowState.Maximized;
        BigModeViewModel? viewModel = null;
        BigModeHostView? host = null;
        Presentation? presentation = null;

        try
        {
            if (window != null && previousWindowState != WindowState.FullScreen)
                window.WindowState = WindowState.FullScreen;

            // BigMode opens at the virtual root, with its own theme setting.
            var initialThemePath = GetEffectiveThemePath(null);
            var initialTheme = ThemeLoader.LoadTheme(initialThemePath);
            viewModel = createViewModel(initialTheme);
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
            presentation = new Presentation(viewModel, host, previousWindowState, themeSwitcher, generation);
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
                    presentation?.ThemeSwitcher.Dispose();
                    try
                    {
                        if (viewModel != null)
                            await viewModel.DisposeAsync();
                    }
                    finally
                    {
                        host?.RetireThemeContent();
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[CoreApp] BigMode rollback failed: {ex}");
            }
            finally
            {
                if (window is { WindowState: WindowState.FullScreen } && previousWindowState != WindowState.FullScreen)
                    window.WindowState = previousWindowState;
            }

            throw;
        }
    }

    internal Task PrepareForShutdown()
    {
        _shutdownRequested = true;
        _ = _heapTrim.CancelAndGetRunning();
        return _closeTask;
    }

    internal void ResumeAfterCancelledShutdown() => _shutdownRequested = false;

    internal bool CaptureShutdownNavigation() => ActiveViewModel?.CaptureNavigationState() == true;

    internal Task ShutdownAsync() => UiThreadHelper.InvokeAsync(async () =>
    {
        _shutdownRequested = true;
        var runningTrim = _heapTrim.CancelAndGetRunning();
        try
        {
            await (_presentation is { } presentation
                ? CloseOnUiThread(presentation, restoreDesktop: false)
                : _closeTask);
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
            var window = _getWindow();
            if (window is { WindowState: WindowState.FullScreen } &&
                presentation.PreviousWindowState != WindowState.FullScreen)
                window.WindowState = presentation.PreviousWindowState;

            var synchronized = await _syncDesktopSelection();
            if (synchronized && teardownSucceeded && !_shutdownRequested && _presentation == null)
                _ = _heapTrim.Schedule(presentation.Generation);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[CoreApp] Could not restore desktop selection: {ex}");
        }
    }

    private void RunCleanupStep(string step, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { ReportCleanupFailure(step, ex); }
    }

    private void ReportCleanupFailure(string step, Exception exception)
    {
        if (_reportCleanupFailure != null)
            _reportCleanupFailure(step, exception);
        else
            Debug.WriteLine($"[CoreApp] {step} failed: {exception}");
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

    private sealed record Presentation(BigModeViewModel ViewModel, BigModeHostView Host,
        WindowState PreviousWindowState, BigModeThemeSwitcher ThemeSwitcher, long Generation)
    {
        internal bool IsClosing { get; set; }
        internal Task CloseTask { get; set; } = Task.CompletedTask;
    }
}
