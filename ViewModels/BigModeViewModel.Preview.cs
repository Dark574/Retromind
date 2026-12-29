using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using Retromind.Helpers;
using Retromind.Services.BigMode;
using Retromind.Helpers.Video;
using Retromind.Models;

namespace Retromind.ViewModels;

// Optional substitute for native output. The session still owns playback scheduling,
// frame buffers, callbacks, transitions and teardown.
internal interface IBigModePreviewOutput
{
    bool Play(int index, string path, LibVlcVideoSurface surface);
    void Pause(int index);
    bool Resume(int index);
    void Stop(int index, bool dispose);
}

public partial class BigModeViewModel
{
    private static readonly string[] VideoExtensionOrder =
    [
        ".mp4",
        ".mkv",
        ".avi",
        ".mov",
        ".wmv",
        ".webm",
        ".m4v",
        ".mpg",
        ".mpeg"
    ];

    // --- Timing knobs ---
    private static readonly TimeSpan PreviewDebounceSmall = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan PreviewDebounceMedium = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan PreviewDebounceLarge = TimeSpan.FromMilliseconds(275);
    private static readonly TimeSpan PreviewDebounceHuge = TimeSpan.FromMilliseconds(350);
    private static readonly TimeSpan BezelDebounceDelay = TimeSpan.FromMilliseconds(140);

    private static readonly TimeSpan VideoFadeOutDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan VideoStartSettleDelay = TimeSpan.FromMilliseconds(75);
    private static readonly TimeSpan VideoStartTimeout = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan AudioStartFallbackDelay = TimeSpan.FromMilliseconds(100);
    
    // AppImage-specific: some bundled LibVLC builds can lose audio after Stop/Play cycles.
    private static readonly bool IsAppImage =
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPIMAGE"));
    
    // Cache limits (soft caps) to avoid unbounded growth in very large libraries.
    private const int MaxItemVideoCacheEntries = 10_000;
    private const int MaxNodeVideoCacheEntries = 2_000;

    // --- Preview state ---
    private DispatcherTimer? _previewDebounceTimer;
    private DispatcherTimer? _bezelDebounceTimer;
    private string? _pendingBezelPath;
    private string? _pendingBezelVideoPath;
    
    // One-time estimate of overall library size to tune debounce for huge collections.
    private int? _estimatedTotalItems;
    
    // Prevent old "play after render" tasks from starting late.
    private int _previewPlayGeneration;
    
    // Prevent old fade tasks from hiding the overlay after a new playback started.
    private int _overlayFadeGeneration;

    // Avoid duplicate restarts while a start is already pending for the same video.
    private string? _pendingPreviewVideoPath;
    private int _pendingPreviewGeneration;
    private int _pendingPreviewSurfaceIndex = -1;

    // One application-owned Media per slot, independent of the player's native reference.
    private Media? _currentPreviewMediaA;
    private Media? _currentPreviewMediaB;

    // Tracks the expected frame generation so we can hide stale frames until the first new frame arrives.
    private int _expectedPreviewFrameGeneration;
    private int _expectedPreviewSurfaceIndex = -1;
    private int _mainVideoFrameReadyGeneration;
    private int _audioFadeGeneration;
    private int _audioCrossfadeStartedGeneration;

    private int _activePreviewIndex = -1;
    private string? _presentedPreviewVideoPath;

    private bool _mainVideoHasFrameA;
    private bool _mainVideoHasFrameB;
    private bool _mainVideoIsPlayingA;
    private bool _mainVideoIsPlayingB;

    private bool _suspendPreviewDuringScroll;
    private bool _selectionVideoResolved;
    private MediaItem? _selectionVideoItem;
    private MediaNode? _selectionVideoNode;
    private bool _selectionVideoIsMedia;
    private string? _selectionVideoPath;
    // Counts/provides file probes in deterministic pipeline tests; production uses the filesystem.
    internal Func<string, bool>? PreviewFileExistsOverride { get; set; }
    private bool PreviewFileExists(string path) => (PreviewFileExistsOverride ?? File.Exists)(path);
    private bool _previewPausedForScroll;
    private string? _pausedPreviewVideoPath;
    private int _pausedPreviewIndex = -1;
    
    /// <summary>
    /// Forces the main MediaPlayer instance to be recreated on the next playback start.
    /// This is used as a defensive workaround for platform-specific LibVLC state glitches
    /// (e.g. when running inside an AppImage bundle).
    /// </summary>
    private bool _forceRecreateMediaPlayerNextTime;

    // ----------------------------
    // Entry points (host API)
    // ----------------------------

    partial void OnCanShowVideoChanged(bool value)
    {
        TriggerPreviewPlaybackWithDebounce();
    }
    
    /// <summary>
    /// Must be called by the host once the theme view is fully loaded/layouted.
    /// If LibVLC starts playback too early, it may create its own output window (platform-dependent).
    /// </summary>
    public void NotifyViewReady()
    {
        if (_disposed != 0)
            return;

        // The first time, we note: View is ready.
        var wasReady = _isViewReady;
        _isViewReady = true;

        // In any case: Try starting (or restarting) the preview
        // This way we catch timing issues where the first call is lost
        TriggerPreviewPlaybackWithDebounce();

        // play background video eventually
        EnsureSecondaryBackgroundPlayingIfReady();
        
        // Optional: an additional, slightly delayed repetition,
        // to ensure that layout/slot bounds are stable.
        if (!wasReady)
        {
            UiThreadHelper.Post(
                () =>
                {
                    TriggerPreviewPlaybackWithDebounce();
                    EnsureSecondaryBackgroundPlayingIfReady();
                },
                DispatcherPriority.Background);
        }
    }
    
    /// <summary>
    /// Must be called before swapping the theme view, otherwise LibVLC may detach and spawn its own output window.
    /// </summary>
    public async Task PrepareForThemeSwapAsync()
    {
        if (_disposed != 0)
            return;

        _isViewReady = false;

        // Cancel any pending debounce/play tasks.
        CancelPreviewDebounce();
        StopVideo();

        // Stop joins VLC's input thread. Let Avalonia process the resulting
        // visibility changes before reparenting the video controls.
        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
    }

    // ----------------------------
    // Event handlers / callbacks
    // ----------------------------
    
    private void OnPreviewEndReached(int index, MediaPlayer player)
    {
        var generation = Volatile.Read(ref _videoPlaybackGenerations[index]);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsCurrentVideoCallback(index, player, generation) ||
                !CanShowVideo || index != _activePreviewIndex ||
                string.IsNullOrEmpty(_currentPreviewVideoPath))
                return;

            // Replay the current preview video from the beginning.
            var operation = "StopPreviewLoop";
            ExpectVideoStop(index);
            try
            {
                player.Stop();
                operation = "LoopPreview";
                BeginVideoPlayback(index, GetSurface(index).VideoPath, generation);
                if (!player.Play())
                    _ = ReportVideoPlaybackFailureAsync(index, operation);
            }
            catch (Exception ex)
            {
                if (operation == "StopPreviewLoop")
                    _ = ReportVideoIssueAsync("Video.StopFailed", operation, index, ex);
                else
                    _ = ReportVideoPlaybackFailureAsync(index, operation, ex);
            }

            // Defensive: ensure the background channel keeps running.
            EnsureSecondaryBackgroundPlayingIfReady();
        }, DispatcherPriority.Background);
    }

    private void OnMainVideoFrameReadyA() => OnMainVideoFrameReady(0);

    private void OnMainVideoFrameReadyB() => OnMainVideoFrameReady(1);

    private void OnMainVideoFrameReady(int index)
    {
        var expected = Volatile.Read(ref _expectedPreviewFrameGeneration);
        if (expected == 0 || Volatile.Read(ref _mainVideoFrameReadyGeneration) != 0 ||
            index != Volatile.Read(ref _expectedPreviewSurfaceIndex))
            return;

        lock (_videoDiagnosticsLock)
        {
            if (_disposed != 0 || expected != _previewPlayGeneration ||
                expected != _expectedPreviewFrameGeneration || index != _expectedPreviewSurfaceIndex ||
                expected != _videoPlaybackGenerations[index] || _videoPlaybackExpected[index] == 0 ||
                _mainVideoFrameReadyGeneration != 0)
                return;
            Volatile.Write(ref _mainVideoFrameReadyGeneration, expected);
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed != 0 || !_isViewReady || expected != _previewPlayGeneration ||
                expected != _expectedPreviewFrameGeneration || _videoPlaybackExpected[index] == 0)
                return;

            if (index == 0)
                _mainVideoHasFrameA = true;
            else
                _mainVideoHasFrameB = true;

            var oldIndex = _activePreviewIndex;
            _activePreviewIndex = index;
            var player = GetMediaPlayer(index);
            GetSurface(index).DisplayAspectRatio = LibVlcVideoSurface.GetDisplayAspectRatio(
                GetPreviewMedia(index)?.Tracks, player?.VideoTrack ?? -1);
            MainVideoActiveSurfaceIndex = index;
            MediaPlayer = player;
            _presentedPreviewVideoPath = _currentPreviewVideoPath;
            PresentPendingBezelForVideo(_presentedPreviewVideoPath);
            IsVideoOverlayVisible = true;
            IsVideoVisible = true;
            MainVideoFrameRevision++;

            var videoFadeMs = Math.Max(0, VideoFadeDurationMs);
            var audioFadeMs = ResolveAudioFadeDurationMs(videoFadeMs);

            if (audioFadeMs == 0)
            {
                var newPlayer = GetMediaPlayer(index);
                if (newPlayer != null)
                    newPlayer.Volume = 100;

                Interlocked.CompareExchange(ref _audioCrossfadeStartedGeneration, expected, 0);
            }
            else
            {
                TryStartAudioCrossfadeOnce(oldIndex, index, expected, audioFadeMs);
            }

            if (videoFadeMs == 0)
            {
                StopPreviewPlayer(oldIndex);
                return;
            }

            _ = StopPreviewPlayerAfterDelayAsync(oldIndex, expected, videoFadeMs);
        }, DispatcherPriority.Background);
    }

    // ReSharper disable once UnusedMember.Local
    partial void OnThemeContextNodeChanged(MediaNode? value)
    {
        if (_synchronizingNavigation) return;
        _ = value;
        
        CancelPreviewDebounce();
        OnPropertyChanged(nameof(ActiveLogoPath));
        OnPropertyChanged(nameof(ActiveWallpaperPath));
        OnPropertyChanged(nameof(ActiveScreenshotFallbackPath));
        OnPropertyChanged(nameof(DynamicAccentArtworkPath));
        OnPropertyChanged(nameof(ActiveVideoPath));
        OnPropertyChanged(nameof(ActiveMarqueePath));
        RequestActiveBezelRefresh();
        OnPropertyChanged(nameof(ActiveControlPanelPath));
        // Home keeps the underlying library list untouched. Reapplying fallback
        // overrides to that hidden list can emit thousands of item notifications
        // in large libraries and serves no visual purpose on the dashboard.
        if (IsGameListActive && !IsHomeActive)
            ApplyNodeFallbackOverrides();
        TriggerPreviewPlaybackWithDebounce();
    }

    private void OnSelectedItemChanged(MediaItem? value)
    {
        if (_synchronizingNavigation) return;
        if (!IsHomeActive && _navigation != null)
        {
            if (value != null) _navigation.TrySelect(new BigModeNavigationKey(BigModeNavigationEntryKind.MediaItem, value.Id));
            return;
        }
        SelectedItemIndex = IsHomeActive ? -1 : SelectionIndexHelper.Resolve(Items, value, SelectedItemIndex);

        // Stop preview only when the target video actually changes.
        var targetVideoPath = ResolvePreviewVideoPath();
        StopVideoIfPreviewPathChanged(targetVideoPath);

        // Selection changed -> update counters before triggering preview logic.
        UpdateGameCounters();
        UpdateCircularItems();
        UpdateWheelItems();
        
        // Notify dependent computed properties used by themes.
        OnPropertyChanged(nameof(SelectedYear));
        OnPropertyChanged(nameof(SelectedDeveloper));
        OnPropertyChanged(nameof(ActiveLogoPath));
        OnPropertyChanged(nameof(HasDisplayLogo));
        OnPropertyChanged(nameof(ActiveWallpaperPath));
        OnPropertyChanged(nameof(ActiveScreenshotFallbackPath));
        OnPropertyChanged(nameof(DynamicAccentArtworkPath));
        OnPropertyChanged(nameof(ActiveVideoPath));
        OnPropertyChanged(nameof(ActiveMarqueePath));
        RequestActiveBezelRefresh();
        OnPropertyChanged(nameof(ActiveControlPanelPath));

        ScheduleRetroAchievementsProgress(value);
        
        TriggerPreviewPlaybackWithDebounce();
    }

    private void OnSelectedCategoryChanged(MediaNode? value)
    {
        if (_synchronizingNavigation) return;
        if (!IsHomeActive && _navigation != null)
        {
            if (value != null) _navigation.TrySelect(new BigModeNavigationKey(BigModeNavigationEntryKind.Node, value.Id));
            return;
        }
        SelectedCategoryIndex = IsHomeActive ? -1 : SelectionIndexHelper.Resolve(CurrentCategories, value, SelectedCategoryIndex);

        UpdateWheelCategories();

        // Stop preview only when the target video actually changes.
        var targetVideoPath = ResolvePreviewVideoPath();
        StopVideoIfPreviewPathChanged(targetVideoPath);

        OnPropertyChanged(nameof(DynamicAccentArtworkPath));
        TriggerPreviewPlaybackWithDebounce();
    }
    
    partial void OnIsGameListActiveChanged(bool value)
    {
        if (_synchronizingNavigation) return;
        _ = value;
        CancelPreviewDebounce();

        StopVideo();
        
        // View mode changed (categories vs. games) -> counters may need to reset.
        UpdateGameCounters();
        UpdateCircularItems();
        UpdateWheelItems();
        UpdateWheelCategories();

        OnPropertyChanged(nameof(ActiveLogoPath));
        OnPropertyChanged(nameof(HasDisplayLogo));
        OnPropertyChanged(nameof(ActiveWallpaperPath));
        OnPropertyChanged(nameof(ActiveScreenshotFallbackPath));
        OnPropertyChanged(nameof(DynamicAccentArtworkPath));
        OnPropertyChanged(nameof(ActiveVideoPath));
        OnPropertyChanged(nameof(ActiveMarqueePath));
        RequestActiveBezelRefresh();
        OnPropertyChanged(nameof(ActiveControlPanelPath));

        ScheduleRetroAchievementsProgress(value ? SelectedItem : null);
        
        TriggerPreviewPlaybackWithDebounce();
    }

    partial void OnIsSystemViewActiveChanged(bool value)
    {
        _ = value;
        // Switching between normal category views and System Host view can change
        // the preview source strategy for category mode (fallback-gated vs. always node video).
        TriggerPreviewPlaybackWithDebounce();
    }

    private void StopVideoIfPreviewPathChanged(string? targetVideoPath)
    {
        // The direction press precedes selection. Re-evaluate after each move:
        // only a different effective video needs to be paused/canceled.
        if (_suspendPreviewDuringScroll)
            PausePreviewForScroll();

        if (FileSystemPathIdentity.Equals(_currentPreviewVideoPath, targetVideoPath))
            return;

        // A theme selection can return to the presented clip without a scroll
        // release. Retire the other start before its queued first frame wins.
        if (!_suspendPreviewDuringScroll && _activePreviewIndex is 0 or 1 &&
            _expectedPreviewSurfaceIndex is 0 or 1 && _expectedPreviewSurfaceIndex != _activePreviewIndex &&
            _expectedPreviewFrameGeneration == _previewPlayGeneration &&
            !string.IsNullOrEmpty(targetVideoPath) &&
            FileSystemPathIdentity.Equals(_presentedPreviewVideoPath, targetVideoPath))
        {
            CancelUnpresentedPreview();
            _pausedPreviewIndex = _activePreviewIndex;
            ResumePreviewPlayer();
            return;
        }

        // The frame currently presented belongs to the previous selection. Themes
        // that gate their video slot with IsVideoVisible can now show the new
        // screenshot until the first frame of the new preview is ready.
        IsVideoVisible = false;

        if (string.IsNullOrEmpty(targetVideoPath))
            StopVideo();
    }
    
    // ----------------------------
    // Debounce / scheduling
    // ----------------------------
    
    /// <summary>
    /// Debounced entry point. Safe to call frequently (scrolling / key repeat).
    /// Schedules the work on the UI thread without allocating extra thread-pool tasks.
    /// </summary>
    private void TriggerPreviewPlaybackWithDebounce()
    {
        if (_disposed != 0 || IsAlphabetNavigationOpen || IsSearchOpen)
            return;
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(TriggerPreviewPlaybackWithDebounce, DispatcherPriority.Background);
            return;
        }

        // Keep content visibility state in sync even before playback starts
        // (e.g. initial BigMode enter before NotifyViewReady) to avoid brief
        // wallpaper flashes when the first selection has a video.
        var targetVideoPath = CanShowVideo ? ResolvePreviewVideoPath() : null;
        MainVideoHasContent = CanShowVideo && !string.IsNullOrEmpty(targetVideoPath);

        if (!_isViewReady || _isLaunching)
            return;

        if (_suspendPreviewDuringScroll)
            return;

        // Theme capability: if video is not allowed, ensure preview is stopped.
        if (!CanShowVideo)
        {
            StopVideo();
            return;
        }

        EnsurePreviewDebounceTimer();

        var delay = GetAdaptivePreviewDebounceDelay();

        // One-shot timer: reset interval and enable
        _previewDebounceTimer!.Interval = delay;
        _previewDebounceTimer.IsEnabled = true;
    }
    
    private void EnsurePreviewDebounceTimer()
    {
        if (_previewDebounceTimer != null)
            return;

        _previewDebounceTimer = new DispatcherTimer
        {
            IsEnabled = false
        };

        _previewDebounceTimer.Tick += OnPreviewDebounceTimerTick;
    }

    private void OnPreviewDebounceTimerTick(object? sender, EventArgs e)
    {
        // One-shot timer behavior
        if (_previewDebounceTimer != null)
            _previewDebounceTimer.IsEnabled = false;

        // Recheck missing/sibling files at the settled playback boundary. Negative
        // results are shared only within a selection, never across navigation.
        _selectionVideoResolved = false;
        if (_disposed == 0 && !_suspendPreviewDuringScroll && !_isLaunching && !IsAchievementsOverlayOpen && !IsAlphabetNavigationOpen && !IsSearchOpen)
            TriggerPreviewPlayback();
    }

    private void CancelPreviewDebounce()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(CancelPreviewDebounce, DispatcherPriority.Background);
            return;
        }

        if (_previewDebounceTimer != null)
            _previewDebounceTimer.IsEnabled = false;
    }

    private void DisposePreviewDebounceTimer()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(DisposePreviewDebounceTimer, DispatcherPriority.Background);
            return;
        }

        if (_previewDebounceTimer != null)
        {
            _previewDebounceTimer.Tick -= OnPreviewDebounceTimerTick;
            _previewDebounceTimer.Stop();
            _previewDebounceTimer.IsEnabled = false;
            _previewDebounceTimer = null;
        }
    }

    private void RequestActiveBezelRefresh()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(RequestActiveBezelRefresh, DispatcherPriority.Background);
            return;
        }

        // No active game selection -> clear immediately and stop pending updates.
        if (!IsGameListActive || SelectedItem == null)
        {
            CancelActiveBezelDebounce();
            ClearPendingBezel();
            SetActiveBezelPathResolved(null);
            return;
        }

        EnsureActiveBezelDebounceTimer();
        _bezelDebounceTimer!.Interval = BezelDebounceDelay;
        _bezelDebounceTimer.IsEnabled = true;
    }

    private void EnsureActiveBezelDebounceTimer()
    {
        if (_bezelDebounceTimer != null)
            return;

        _bezelDebounceTimer = new DispatcherTimer
        {
            IsEnabled = false
        };

        _bezelDebounceTimer.Tick += OnActiveBezelDebounceTimerTick;
    }

    private void OnActiveBezelDebounceTimerTick(object? sender, EventArgs e)
    {
        if (_bezelDebounceTimer != null)
            _bezelDebounceTimer.IsEnabled = false;

        var bezelPath = ResolveArtworkForSelection(AssetType.Bezel);
        var targetVideoPath = CanShowVideo ? ResolvePreviewVideoPath() : null;

        if (!string.IsNullOrWhiteSpace(targetVideoPath) &&
            !FileSystemPathIdentity.Equals(_presentedPreviewVideoPath, targetVideoPath))
        {
            _pendingBezelPath = bezelPath;
            _pendingBezelVideoPath = targetVideoPath;
            return;
        }

        ClearPendingBezel();
        SetActiveBezelPathResolved(bezelPath);
    }

    private void PresentPendingBezelForVideo(string? presentedVideoPath)
    {
        if (string.IsNullOrWhiteSpace(_pendingBezelVideoPath) ||
            !FileSystemPathIdentity.Equals(_pendingBezelVideoPath, presentedVideoPath))
        {
            return;
        }

        var bezelPath = _pendingBezelPath;
        ClearPendingBezel();
        SetActiveBezelPathResolved(bezelPath);
    }

    private void ClearPendingBezel()
    {
        _pendingBezelPath = null;
        _pendingBezelVideoPath = null;
    }

    private void CancelActiveBezelDebounce()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(CancelActiveBezelDebounce, DispatcherPriority.Background);
            return;
        }

        if (_bezelDebounceTimer != null)
            _bezelDebounceTimer.IsEnabled = false;
    }

    private void DisposeActiveBezelDebounceTimer()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(DisposeActiveBezelDebounceTimer, DispatcherPriority.Background);
            return;
        }

        if (_bezelDebounceTimer != null)
        {
            _bezelDebounceTimer.Tick -= OnActiveBezelDebounceTimerTick;
            _bezelDebounceTimer.Stop();
            _bezelDebounceTimer.IsEnabled = false;
            _bezelDebounceTimer = null;
        }
    }

    private void SetActiveBezelPathResolved(string? value)
    {
        if (FileSystemPathIdentity.Equals(ActiveBezelPath, value))
            return;

        ActiveBezelPath = value;
        OnPropertyChanged(nameof(ActiveBezelPath));
    }

    private TimeSpan GetAdaptivePreviewDebounceDelay()
    {
        // Primary heuristic: current visible list size (this is what the user is scrolling).
        var currentListCount = IsGameListActive ? Items.Count : CurrentCategories.Count;

        // Secondary heuristic: overall library size (one-time estimated; avoids too short debounce on huge collections).
        _estimatedTotalItems ??= EstimateTotalItemCountSoftCap(_rootNodes, softCap: 100_000);

        // Use the larger signal.
        var size = Math.Max(currentListCount, _estimatedTotalItems.Value);

        return size switch
        {
            <= 2_000 => PreviewDebounceSmall,
            <= 10_000 => PreviewDebounceMedium,
            <= 30_000 => PreviewDebounceLarge,
            _ => PreviewDebounceHuge
        };
    }

    private static int EstimateTotalItemCountSoftCap(System.Collections.Generic.IEnumerable<MediaNode> nodes, int softCap)
    {
        var total = 0;

        void Walk(System.Collections.Generic.IEnumerable<MediaNode> level)
        {
            foreach (var n in level)
            {
                if (n.Items is { Count: > 0 })
                {
                    total += n.Items.Count;
                    if (total >= softCap)
                        return;
                }

                if (n.Children is { Count: > 0 })
                {
                    Walk(n.Children);
                    if (total >= softCap)
                        return;
                }
            }
        }

        Walk(nodes);
        return Math.Min(total, softCap);
    }

    // ----------------------------
    // Playback
    // ----------------------------

    private MediaPlayer? GetMediaPlayer(int index) =>
        index == 0 ? _mediaPlayerA : _mediaPlayerB;

    private void SetMediaPlayer(int index, MediaPlayer? player)
    {
        if (index == 0)
            _mediaPlayerA = player;
        else
            _mediaPlayerB = player;
    }

    private LibVlcVideoSurface GetSurface(int index) =>
        index == 0 ? _videoSurfaceA : _videoSurfaceB;

    private Media? GetPreviewMedia(int index) =>
        index == 0 ? _currentPreviewMediaA : _currentPreviewMediaB;

    private void SetPreviewMedia(int index, Media? media)
    {
        if (index == 0)
            _currentPreviewMediaA = media;
        else
            _currentPreviewMediaB = media;
    }

    private Media? TakePreviewMedia(int index)
    {
        var media = GetPreviewMedia(index);
        SetPreviewMedia(index, null);
        return media;
    }

    private bool ReleaseVideoPlayer(int index, MediaPlayer? player, Media? media,
        string context, bool disposePlayer = false, Action? cleanupFailed = null)
    {
        void Report(string operation, Exception ex)
        {
            cleanupFailed?.Invoke();
            _ = ReportVideoIssueAsync(operation == "Stop" ? "Video.StopFailed" : "Video.ResourceCleanupFailed",
                operation + context, index, ex);
        }

        if (_previewOutput != null)
        {
            _previewOutput.Stop(index, disposePlayer);
            return true;
        }

        var events = disposePlayer ? player as VlcPreviewPlayer : null;
        events?.DisableEvents();

        var nativePlayer = player is { NativeReference: var handle } && handle != IntPtr.Zero ? player : null;
        return VlcPlayerCleanup.Release(
            nativePlayer == null ? null : nativePlayer.Stop,
            nativePlayer != null && (media != null || disposePlayer) ? () => nativePlayer.Media = null : null,
            nativePlayer != null && disposePlayer ? nativePlayer.Dispose : null,
            media, Report, events == null ? null : () => events.DetachEvents(Report));
    }

    private int GetInactivePreviewIndex()
    {
        if (_activePreviewIndex is 0 or 1)
            return _activePreviewIndex == 0 ? 1 : 0;

        return 0;
    }

    private void UpdateMainVideoIsPlaying()
    {
        MainVideoIsPlaying = _mainVideoIsPlayingA || _mainVideoIsPlayingB;
    }

    /// <summary>
    /// Ensures that the MediaPlayer for the given index is in a clean, usable state.
    /// </summary>
    private MediaPlayer EnsureMediaPlayerForIndex(int index, bool forceRecreate = false)
    {
        var player = GetMediaPlayer(index);

        if (player is not null && (forceRecreate || player is VlcPreviewPlayer { EventsDisabled: true }))
        {
            ExpectVideoStop(index);
            if (!ReleaseVideoPlayer(index, player, TakePreviewMedia(index), "RecreatedPlayer", disposePlayer: true))
                throw new InvalidOperationException("The previous preview player could not be stopped.");

            player = null;
            SetMediaPlayer(index, null);
        }

        if (player is null)
        {
            player = CreateMediaPlayerForSurface(_libVlc!, GetSurface(index), index);
            SetMediaPlayer(index, player);
        }
        else
        {
            if (player.Volume <= 0)
                player.Volume = 100;

            player.Mute = false;
        }

        return player;
    }

    /// <summary>
    /// Starts preview playback for the current selection. Must run on the UI thread.
    /// </summary>
    private void TriggerPreviewPlayback()
    {
        var videoPath = ResolvePreviewVideoPath();
        
        // Main channel: Derive content flag from path and mode
        MainVideoHasContent = CanShowVideo && !string.IsNullOrEmpty(videoPath);

        PlayPreviewForPath(videoPath);
    }

    private string? ResolvePreviewVideoPath()
    {
        var item = IsHomeActive ? SelectedHomeEntry?.Item : SelectedItem;
        var isMedia = IsHomeActive ? item != null : IsGameListActive;
        var node = IsHomeActive
            ? (isMedia ? SelectedHomeEntry?.SourceNode : SelectedHomeEntry?.Node)
            : (isMedia ? ThemeContextNode ?? CurrentNode : SelectedCategory);
        if (_selectionVideoResolved && ReferenceEquals(item, _selectionVideoItem) &&
            ReferenceEquals(node, _selectionVideoNode) && isMedia == _selectionVideoIsMedia)
            return _selectionVideoPath;

        _selectionVideoItem = item;
        _selectionVideoNode = node;
        _selectionVideoIsMedia = isMedia;
        _selectionVideoPath = isMedia ? ResolveItemVideoPath(item, node) : ResolveNodeVideoPath(node);
        _selectionVideoResolved = true;
        return _selectionVideoPath;
    }

    /// <summary>
    /// Supplies the system-layout host with presentation state without changing
    /// playback. A reused node fallback remains ready because its effective path
    /// is identical to the currently displayed preview.
    /// </summary>
    internal PreviewPresentationState GetPreviewPresentationState()
    {
        var targetPath = CanShowVideo ? ResolvePreviewVideoPath() : null;
        var activeSurfaceHasFrame = MainVideoActiveSurfaceIndex switch
        {
            0 => _mainVideoHasFrameA,
            1 => _mainVideoHasFrameB,
            _ => false
        };

        var canReuseCurrentFrame =
            !string.IsNullOrWhiteSpace(targetPath) &&
            FileSystemPathIdentity.Equals(_presentedPreviewVideoPath, targetPath) &&
            activeSurfaceHasFrame;

        return new PreviewPresentationState(
            HasTargetVideo: !string.IsNullOrWhiteSpace(targetPath),
            CanReuseCurrentFrame: canReuseCurrentFrame,
            FrameRevision: MainVideoFrameRevision);
    }

    private string? ResolveItemVideoPath(MediaItem? item, MediaNode? node)
    {
        if (item == null) return null;

        if (_itemVideoPathCache.TryGetValue(item.Id, out var cached))
            return cached;

        if (_itemVideoPathCache.Count > MaxItemVideoCacheEntries)
            _itemVideoPathCache.Clear();
        
        string? videoPath = null;
        var hasItemVideo = false;

        var relativeVideoPath = item.GetPrimaryAssetPath(AssetType.Video);
        if (!string.IsNullOrEmpty(relativeVideoPath))
        {
            var candidate = AppPaths.ResolveDataPathInsideRootOrEmpty(relativeVideoPath);
            if (!string.IsNullOrWhiteSpace(candidate) && PreviewFileExists(candidate))
            {
                videoPath = candidate;
                hasItemVideo = true;
            }
        }

        // Fallback: use the launch file if it is already a video; otherwise try
        // a same-name video next to the launch file (local file path only).
        if (videoPath == null)
        {
            var primary = item.GetPrimaryLaunchPath();

            if (!string.IsNullOrWhiteSpace(primary) &&
                Path.IsPathRooted(primary) &&
                PreviewFileExists(primary))
            {
                try
                {
                    var primaryExt = Path.GetExtension(primary);
                    if (!string.IsNullOrEmpty(primaryExt) &&
                        VideoExtensionOrder.Contains(primaryExt, StringComparer.OrdinalIgnoreCase))
                    {
                        videoPath = primary;
                    }
                    else
                    {
                        var dir = Path.GetDirectoryName(primary);
                        var name = Path.GetFileNameWithoutExtension(primary);
                        if (dir != null)
                        {
                            foreach (var ext in VideoExtensionOrder)
                            {
                                var candidate = Path.Combine(dir, name + ext);
                                if (PreviewFileExists(candidate))
                                {
                                    videoPath = candidate;
                                    hasItemVideo = true;
                                    break;
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // best-effort only
                }
            }
        }

        if (videoPath == null && node != null && node.IsFallbackEnabled(AssetType.Video))
            videoPath = ResolveNodeVideoPath(node);

        if (hasItemVideo)
        {
            _itemVideoPathCache[item.Id] = videoPath;
        }
        else
        {
            _itemVideoPathCache.Remove(item.Id);
        }
        return videoPath;
    }

    private string? ResolveNodeVideoPath(MediaNode? node)
    {
        if (node == null) return null;

        if (_nodeVideoPathCache.TryGetValue(node.Id, out var cached))
            return cached;

        if (_nodeVideoPathCache.Count > MaxNodeVideoCacheEntries)
            _nodeVideoPathCache.Clear();
        
        string? videoPath = null;

        var videoAsset = node.GetPrimaryAssetPath(AssetType.Video);
        if (!string.IsNullOrEmpty(videoAsset))
        {
            var candidate = AppPaths.ResolveDataPathInsideRootOrEmpty(videoAsset);
            if (!string.IsNullOrWhiteSpace(candidate) && PreviewFileExists(candidate))
                videoPath = candidate;
        }

        _nodeVideoPathCache[node.Id] = videoPath;
        return videoPath;
    }

    private void PlayPreviewForPath(string? videoPath)
    {
        if (_disposed != 0)
            return;

        if (!CanShowVideo || !_isViewReady || _isLaunching)
        {
            StopVideo();
            return;
        }

        if (string.IsNullOrEmpty(videoPath))
        {
            // No video available for the current selection. We mark the current
            // player instance as "suspect" so that the next playback start will
            // recreate the MediaPlayer from scratch. This is a defensive
            // workaround for platform-specific LibVLC issues in bundled runtimes
            // (e.g. AppImage), where reusing the same player across "no-media"
            // transitions can sometimes leave the audio output in a bad state
            _forceRecreateMediaPlayerNextTime = true;

            StopVideo();
            return;
        }

        if (FileSystemPathIdentity.Equals(_currentPreviewVideoPath, videoPath))
        {
            if ((_mainVideoIsPlayingA || _mainVideoIsPlayingB) ||
                FileSystemPathIdentity.Equals(_pendingPreviewVideoPath, videoPath))
                return;
        }

        _currentPreviewVideoPath = videoPath;

        // Cancel pending delayed overlay hides from previous stop/scroll actions.
        Interlocked.Increment(ref _overlayFadeGeneration);

        // Ensure the overlay exists while we switch to the next surface.
        IsVideoOverlayVisible = true;

        var gen = Interlocked.Increment(ref _previewPlayGeneration);
        Volatile.Write(ref _audioCrossfadeStartedGeneration, 0);
        Volatile.Write(ref _mainVideoFrameReadyGeneration, 0);
        Volatile.Write(ref _expectedPreviewFrameGeneration, gen);

        var oldIndex = _activePreviewIndex;
        var targetIndex = GetInactivePreviewIndex();
        Volatile.Write(ref _expectedPreviewSurfaceIndex, targetIndex);

        _pendingPreviewVideoPath = videoPath;
        _pendingPreviewSurfaceIndex = targetIndex;
        Volatile.Write(ref _pendingPreviewGeneration, gen);

        _ = StartPlaybackAfterRenderAsync(videoPath, gen, targetIndex, oldIndex);
        _ = FallbackStopOldAfterTimeoutAsync(oldIndex, targetIndex, gen);
    }

    private async Task StartPlaybackAfterRenderAsync(string videoPath, int generation, int targetIndex, int oldIndex)
    {
        try
        {
            await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
            await Task.Delay(VideoStartSettleDelay).ConfigureAwait(false);
            await UiThreadHelper.InvokeAsync(
                () => StartPlaybackOnUiThread(videoPath, generation, targetIndex, oldIndex),
                DispatcherPriority.Render).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Preview startup is fire-and-forget. A closing dispatcher or a
            // playback failure must therefore not surface as an unobserved task.
            UiThreadHelper.Post(() => ClearPendingPreviewStart(generation), DispatcherPriority.Background);
            _ = ReportVideoPlaybackFailureAsync(targetIndex, "StartAfterRender", ex, generation);
        }
    }

    private void StartPlaybackOnUiThread(string videoPath, int generation, int targetIndex, int oldIndex)
    {
        if (!UiThreadHelper.CheckAccess())
            throw new InvalidOperationException("Preview playback must be started on the UI thread.");

        if (generation != Volatile.Read(ref _previewPlayGeneration))
        {
            ClearPendingPreviewStart(generation);
            return;
        }

        if (_disposed != 0 || !_isViewReady || _isLaunching)
        {
            ClearPendingPreviewStart(generation);
            return;
        }

        if (!FileSystemPathIdentity.Equals(_currentPreviewVideoPath, videoPath))
        {
            ClearPendingPreviewStart(generation);
            return;
        }

        if (targetIndex != Volatile.Read(ref _pendingPreviewSurfaceIndex))
        {
            ClearPendingPreviewStart(generation);
            return;
        }

        BeginVideoPlayback(targetIndex, GetSurface(targetIndex).VideoPath, generation, playbackExpected: false);
        try
        {
            // (Re)create MediaPlayer if needed and ensure a clean state.
            var forceRecreate = _forceRecreateMediaPlayerNextTime;
            _forceRecreateMediaPlayerNextTime = false;

            var player = _previewOutput == null ? EnsureMediaPlayerForIndex(targetIndex, forceRecreate) : null;

            // Ensure the target surface is idle before reusing it.
            var targetIsPlaying = targetIndex == 0 ? _mainVideoIsPlayingA : _mainVideoIsPlayingB;
            if ((targetIsPlaying || GetPreviewMedia(targetIndex) != null) && !StopPreviewPlayer(targetIndex))
                return;

            if (player != null)
            {
                var media = new Media(_libVlc!, new Uri(videoPath));
                SetPreviewMedia(targetIndex, media);
                player.Media = media;
                player.Mute = false;
                player.Volume = 0;
            }

            Volatile.Write(ref _mainVideoFrameReadyGeneration, 0);
            BeginVideoPlayback(targetIndex, videoPath, generation);
            if (!(player?.Play() ?? _previewOutput!.Play(targetIndex, videoPath, GetSurface(targetIndex))))
            {
                _ = ReportVideoPlaybackFailureAsync(targetIndex, "Play", generation: generation);
                StopPreviewPlayer(targetIndex);
                return;
            }

            // Start audio immediately on playback start to avoid long delays
            // when the first video frame takes time to arrive.
            var audioFadeMs = ResolveAudioFadeDurationMs(VideoFadeDurationMs);
            var fromPlayer = oldIndex is 0 or 1 ? GetMediaPlayer(oldIndex) : null;
            var hasFromPlaying = oldIndex == 0 ? _mainVideoIsPlayingA : oldIndex == 1 && _mainVideoIsPlayingB;

            if (audioFadeMs == 0 || fromPlayer == null || !hasFromPlaying)
            {
                if (player != null)
                    player.Volume = 100;
                Interlocked.CompareExchange(ref _audioCrossfadeStartedGeneration, generation, 0);
            }
            else
            {
                TryStartAudioCrossfadeOnce(oldIndex, targetIndex, generation, audioFadeMs);
            }

            _ = StartAudioFallbackAfterDelayAsync(oldIndex, targetIndex, generation);

            if (targetIndex == 0)
                _mainVideoIsPlayingA = true;
            else
                _mainVideoIsPlayingB = true;

            UpdateMainVideoIsPlaying();

            // Defensive: keep the background channel alive after preview changes.
            EnsureSecondaryBackgroundPlayingIfReady();
        }
        catch (Exception ex)
        {
            // Best-effort: preview must never crash the UI.
            GetSurface(targetIndex).VideoPath = videoPath;
            _ = ReportVideoPlaybackFailureAsync(targetIndex, "StartPreview", ex, generation,
                requirePlaybackExpected: false);
            if (GetPreviewMedia(targetIndex) != null)
                StopPreviewPlayer(targetIndex);
        }
        finally
        {
            ClearPendingPreviewStart(generation);
        }
    }

    private void StopVideo()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(StopVideo, DispatcherPriority.Background);
            return;
        }

        if (_disposed != 0)
            return;

        Interlocked.Increment(ref _previewPlayGeneration);

        CancelPreviewDebounce();

        ClearPendingPreviewStart();
        ClearPausedPreviewState();
        IsVideoVisible = false;

        // Main channel: Reset status
        MainVideoHasContent = false;
        Volatile.Write(ref _expectedPreviewFrameGeneration, 0);
        Volatile.Write(ref _expectedPreviewSurfaceIndex, -1);
        Volatile.Write(ref _mainVideoFrameReadyGeneration, 0);
        Volatile.Write(ref _audioCrossfadeStartedGeneration, 0);

        // AppImage workaround: force a fresh MediaPlayer on the next preview start
        // to avoid LibVLC losing audio after frequent Stop/Play cycles.
        if (IsAppImage)
            _forceRecreateMediaPlayerNextTime = true;
        
        var fadeGen = Interlocked.Increment(ref _overlayFadeGeneration);
        _ = HideOverlayAfterFadeAsync(fadeGen);

        MainVideoActiveSurfaceIndex = -1;
        _activePreviewIndex = -1;
        _presentedPreviewVideoPath = null;

        StopPreviewPlayer(0);
        StopPreviewPlayer(1);

        _currentPreviewVideoPath = null;

        // Main stop should not impact the background channel.
        EnsureSecondaryBackgroundPlayingIfReady();
    }

    private void CancelUnpresentedPreview()
    {
        Interlocked.Increment(ref _previewPlayGeneration);
        if (_expectedPreviewSurfaceIndex != _activePreviewIndex)
            StopPreviewPlayer(_expectedPreviewSurfaceIndex);
        ClearPendingPreviewStart();
        _currentPreviewVideoPath = _presentedPreviewVideoPath;
    }

    private void PausePreviewForScroll()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(PausePreviewForScroll, DispatcherPriority.Background);
            return;
        }

        if (_previewPausedForScroll)
            return;

        var targetVideoPath = ResolvePreviewVideoPath();
        var activePlayerIsPlaying = _activePreviewIndex switch
        {
            0 => _mainVideoIsPlayingA,
            1 => _mainVideoIsPlayingB,
            _ => false
        };
        // Play() has already returned, but its first-frame notification may be
        // queued behind controller input. The pending-start fields have been
        // cleared by then, so this is a distinct phase from a render-waiting start.
        var startingPlayerIsPlaying = _expectedPreviewSurfaceIndex switch
        {
            0 => _mainVideoIsPlayingA,
            1 => _mainVideoIsPlayingB,
            _ => false
        };
        var awaitingFirstFrame = _expectedPreviewSurfaceIndex != _activePreviewIndex &&
                                 _expectedPreviewFrameGeneration == _previewPlayGeneration &&
                                 startingPlayerIsPlaying;
        if (!string.IsNullOrEmpty(targetVideoPath) &&
            FileSystemPathIdentity.Equals(_currentPreviewVideoPath, targetVideoPath) &&
            (FileSystemPathIdentity.Equals(_pendingPreviewVideoPath, targetVideoPath) ||
             awaitingFirstFrame ||
             (activePlayerIsPlaying && FileSystemPathIdentity.Equals(_presentedPreviewVideoPath, targetVideoPath))))
        {
            // Shared node fallbacks must keep their playback position, including
            // a first start that is still waiting for render/the initial frame.
            return;
        }

        _previewPausedForScroll = true;
        // A start already waiting for render must not begin behind a held direction.
        if (_pendingPreviewVideoPath != null ||
            (_expectedPreviewSurfaceIndex is 0 or 1 && _expectedPreviewSurfaceIndex != _activePreviewIndex))
        {
            CancelUnpresentedPreview();
        }
        _pausedPreviewVideoPath = _presentedPreviewVideoPath;
        _pausedPreviewIndex = _activePreviewIndex;

        if (_pausedPreviewIndex is 0 or 1)
        {
            var player = GetMediaPlayer(_pausedPreviewIndex);
            _previewOutput?.Pause(_pausedPreviewIndex);
            if (player != null)
            {
                try
                {
                    player.Pause();
                }
                catch (Exception ex)
                {
                    _ = ReportVideoPlaybackFailureAsync(_pausedPreviewIndex, "PausePreview", ex);
                }
            }
        }
    }

    private bool TryResumePausedPreviewForCurrentSelection()
    {
        if (!_previewPausedForScroll)
            return false;

        _previewPausedForScroll = false;

        var targetVideoPath = ResolvePreviewVideoPath();
        if (string.IsNullOrEmpty(targetVideoPath) ||
            string.IsNullOrEmpty(_pausedPreviewVideoPath) ||
            !FileSystemPathIdentity.Equals(targetVideoPath, _pausedPreviewVideoPath))
        {
            ClearPausedPreviewState();
            return false;
        }

        return ResumePreviewPlayer();
    }

    private bool ResumePreviewPlayer()
    {
        if (_previewOutput != null && _pausedPreviewIndex is 0 or 1)
            return TryResumePausedPreview(() => _previewOutput.Resume(_pausedPreviewIndex));

        var player = _pausedPreviewIndex is 0 or 1 ? GetMediaPlayer(_pausedPreviewIndex) : null;
        if (player == null)
        {
            StopVideo();
            return false;
        }

        return TryResumePausedPreview(() => player.Play());
    }

    // Keep native playback injectable at this narrow boundary so failure and
    // restart state can be verified without constructing a VLC player.
    private bool TryResumePausedPreview(Func<bool> play)
    {
        var resumed = false;
        try
        {
            resumed = play();
            if (!resumed)
                _ = ReportVideoPlaybackFailureAsync(_pausedPreviewIndex, "ResumePreview");
        }
        catch (Exception ex)
        {
            _ = ReportVideoPlaybackFailureAsync(_pausedPreviewIndex, "ResumePreview", ex);
        }

        if (!resumed)
        {
            // Clear playing flags and the current/pending paths together. Merely
            // returning false would let PlayPreviewForPath mistake the failed
            // player for an already running preview of the same path.
            StopVideo();
            return false;
        }

        ClearPausedPreviewState();
        IsVideoOverlayVisible = true;
        IsVideoVisible = true;
        return true;
    }

    private void ClearPausedPreviewState()
    {
        _previewPausedForScroll = false;
        _pausedPreviewVideoPath = null;
        _pausedPreviewIndex = -1;
    }

    private void ClearPendingPreviewStart(int generation)
    {
        if (generation != Volatile.Read(ref _pendingPreviewGeneration))
            return;

        _pendingPreviewVideoPath = null;
        _pendingPreviewSurfaceIndex = -1;
    }

    private void ClearPendingPreviewStart()
    {
        _pendingPreviewVideoPath = null;
        _pendingPreviewSurfaceIndex = -1;
        Volatile.Write(ref _pendingPreviewGeneration, 0);
    }

    private bool StopPreviewPlayer(int index)
    {
        if (_disposed != 0 || index is not (0 or 1))
            return false;

        ExpectVideoStop(index);
        // VLC 3 Stop is synchronous. Cleanup belongs here, outside the VLC
        // thread, even if Stopped fired inline, is late, or was never emitted.
        var stopped = ReleaseVideoPlayer(index, GetMediaPlayer(index), TakePreviewMedia(index), "Preview");

        if (index == 0)
        {
            _mainVideoIsPlayingA = false;
            _mainVideoHasFrameA = false;
        }
        else
        {
            _mainVideoIsPlayingB = false;
            _mainVideoHasFrameB = false;
        }

        UpdateMainVideoIsPlaying();

        if (index == _activePreviewIndex && !_mainVideoHasFrameA && !_mainVideoHasFrameB)
        {
            _activePreviewIndex = -1;
            _presentedPreviewVideoPath = null;
            MainVideoActiveSurfaceIndex = -1;
        }

        return stopped;
    }

    private void StartAudioCrossfade(int fromIndex, int toIndex, int generation, int durationMs)
    {
        var fromPlayer = fromIndex is 0 or 1 ? GetMediaPlayer(fromIndex) : null;
        var toPlayer = toIndex is 0 or 1 ? GetMediaPlayer(toIndex) : null;

        if (toPlayer is { Volume: < 0 })
            toPlayer.Volume = 0;

        var fadeGen = Interlocked.Increment(ref _audioFadeGeneration);
        _ = CrossfadeAudioAsync(fromPlayer, toPlayer, durationMs, fadeGen, generation);
    }

    private void TryStartAudioCrossfadeOnce(int fromIndex, int toIndex, int generation, int durationMs)
    {
        if (Interlocked.CompareExchange(ref _audioCrossfadeStartedGeneration, generation, 0) != 0)
            return;

        StartAudioCrossfade(fromIndex, toIndex, generation, durationMs);
    }

    private async Task StartAudioFallbackAfterDelayAsync(int fromIndex, int toIndex, int generation)
    {
        if (!IsAppImage)
            return;

        var delayMs = (int)Math.Max(0, AudioStartFallbackDelay.TotalMilliseconds);
        if (delayMs == 0)
            return;

        try
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        UiThreadHelper.Post(() =>
        {
            if (_disposed != 0 || generation != _previewPlayGeneration ||
                _mainVideoFrameReadyGeneration == generation || _videoPlaybackExpected[toIndex] == 0)
                return;

            var audioFadeMs = ResolveAudioFadeDurationMs(VideoFadeDurationMs);
            if (audioFadeMs == 0)
            {
                if (GetMediaPlayer(toIndex) is { } player)
                    player.Volume = 100;

                Interlocked.CompareExchange(ref _audioCrossfadeStartedGeneration, generation, 0);
                return;
            }

            TryStartAudioCrossfadeOnce(fromIndex, toIndex, generation, audioFadeMs);
        }, DispatcherPriority.Background);
    }

    private static int ResolveAudioFadeDurationMs(int videoFadeMs)
    {
        _ = videoFadeMs;
        // Audio fade has caused noticeable delays on some LibVLC builds.
        // Keep it immediate for consistent UX.
        return 0;
    }

    private async Task CrossfadeAudioAsync(MediaPlayer? fromPlayer, MediaPlayer? toPlayer, int durationMs, int fadeGen, int previewGen)
    {
        if (durationMs <= 0)
        {
            if (toPlayer != null)
                toPlayer.Volume = 100;
            if (fromPlayer != null)
                fromPlayer.Volume = 0;
            return;
        }

        var steps = Math.Clamp(durationMs / 30, 4, 60);
        var stepDelay = Math.Max(1, durationMs / steps);

        for (var i = 0; i <= steps; i++)
        {
            if (fadeGen != Volatile.Read(ref _audioFadeGeneration))
                return;

            if (previewGen != Volatile.Read(ref _previewPlayGeneration))
                return;

            var t = (double)i / steps;
            if (fromPlayer != null)
                fromPlayer.Volume = (int)Math.Round(100 * (1.0 - t));
            if (toPlayer != null)
                toPlayer.Volume = (int)Math.Round(100 * t);

            try
            {
                await Task.Delay(stepDelay);
            }
            catch
            {
                return;
            }
        }
    }

    private async Task StopPreviewPlayerAfterDelayAsync(int index, int generation, int delayMs)
    {
        if (index is not (0 or 1))
            return;

        try
        {
            await Task.Delay(delayMs).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        UiThreadHelper.Post(() => CompleteDelayedPreviewStop(index, generation, index),
            DispatcherPriority.Background);
    }

    private async Task FallbackStopOldAfterTimeoutAsync(int oldIndex, int targetIndex, int generation)
    {
        if (oldIndex is not (0 or 1) || targetIndex is not (0 or 1))
            return;

        try
        {
            await Task.Delay(VideoStartTimeout).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        UiThreadHelper.Post(() => CompleteDelayedPreviewStop(oldIndex, generation, targetIndex),
            DispatcherPriority.Background);
    }

    private void CompleteDelayedPreviewStop(int index, int generation, int protectedActiveIndex)
    {
        if (_disposed == 0 && generation == _previewPlayGeneration && _activePreviewIndex != protectedActiveIndex)
            StopPreviewPlayer(index);
    }

    private async Task HideOverlayAfterFadeAsync(int generation)
    {
        try
        {
            await Task.Delay(VideoFadeOutDelay).ConfigureAwait(false);
        }
        catch
        {
            return;
        }

        if (generation != Volatile.Read(ref _overlayFadeGeneration))
            return;

        if (IsVideoVisible)
            return;

        await UiThreadHelper.InvokeAsync(() =>
        {
            if (_disposed == 0 && generation == _overlayFadeGeneration && !IsVideoVisible)
                IsVideoOverlayVisible = false;
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Read-only handshake state used while the SystemHost swaps system subthemes.
    /// </summary>
    internal readonly record struct PreviewPresentationState(
        bool HasTargetVideo,
        bool CanReuseCurrentFrame,
        int FrameRevision);
}
