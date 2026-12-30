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
    void PostFrame(PreviewStart start, Action present);
    PreviewRelease Release(int index, bool dispose);
}

internal readonly record struct PreviewRelease(Action Stop, Action? DetachMedia = null,
    Action? DisposePlayer = null, Action? DetachEvents = null);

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
    
    private readonly BigModePreviewCoordinator _preview = new();
    internal BigModePreviewCoordinator Preview => _preview;

    // One callback registration per native start. Claimed under the diagnostics
    // lock. LibVLC itself supplies no generation on a new callback.
    private PreviewStart? _frameToCapture;

    // Prevent old fade tasks from hiding the overlay after a new playback started.
    private int _overlayFadeGeneration;

    // One application-owned Media per slot, independent of the player's native reference.
    private Media? _currentPreviewMediaA;
    private Media? _currentPreviewMediaB;
    private readonly bool[] _retirementFailed = new bool[2];

    private int _audioFadeGeneration;
    private int _audioCrossfadeStartedGeneration;

    private bool _selectionVideoResolved;
    private MediaItem? _selectionVideoItem;
    private MediaNode? _selectionVideoNode;
    private bool _selectionVideoIsMedia;
    private string? _selectionVideoPath;
    // Counts/provides file probes in deterministic pipeline tests; production uses the filesystem.
    internal Func<string, bool>? PreviewFileExistsOverride { get; set; }
    private bool PreviewFileExists(string path) => (PreviewFileExistsOverride ?? File.Exists)(path);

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
                !CanShowVideo || index != _preview.Display.Surface ||
                string.IsNullOrEmpty(_preview.TargetPath))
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
        var start = Volatile.Read(ref _frameToCapture);
        if (start == null || start.Surface != index) return;

        lock (_videoDiagnosticsLock)
        {
            if (_disposed != 0 || start.Generation != _preview.Generation || !ReferenceEquals(_frameToCapture, start) ||
                start.Generation != _videoPlaybackGenerations[index] || _videoPlaybackExpected[index] == 0)
                return;
            Volatile.Write(ref _frameToCapture, null);
        }

        void Present() => PresentFirstFrame(start, index);
        if (_previewOutput != null)
            _previewOutput.PostFrame(start, Present);
        else
            Dispatcher.UIThread.Post(Present, DispatcherPriority.Background);
    }

    private void PresentFirstFrame(PreviewStart start, int index)
    {
        var videoFadeMs = Math.Max(0, VideoFadeDurationMs);
        if (_disposed != 0 || !_isViewReady || _videoPlaybackExpected[index] == 0 ||
            _preview.FirstFrame(start, index, videoFadeMs > 0) is not { } transition)
            return;

        var previous = transition.Previous;
        var player = GetMediaPlayer(index);
        GetSurface(index).DisplayAspectRatio = LibVlcVideoSurface.GetDisplayAspectRatio(
            GetPreviewMedia(index)?.Tracks, player?.VideoTrack ?? -1);
        MediaPlayer = player;
        PresentPendingBezelForVideo(start.Path);
        IsVideoOverlayVisible = true;
        PublishPreview();

        var audioFadeMs = ResolveAudioFadeDurationMs(videoFadeMs);
        if (audioFadeMs == 0)
        {
            if (player != null) player.Volume = 100;
            Interlocked.CompareExchange(ref _audioCrossfadeStartedGeneration, start.Generation, 0);
        }
        else TryStartAudioCrossfadeOnce(previous, index, start.Generation, audioFadeMs);

        if (previous < 0) return;
        if (!transition.Fade)
            StopPreviewPlayer(previous);
        else
            _ = StopPreviewPlayerAfterDelayAsync(start, videoFadeMs);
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

    private void StopVideoIfPreviewPathChanged(string? targetVideoPath) =>
        ApplyPreviewChange(_preview.Select(targetVideoPath));

    private void ApplyPreviewChange(PreviewChange change)
    {
        if (change.Stop is int obsolete && !StopPreviewPlayer(obsolete) && change.Start != null)
            return;
        if (change.Pause is int index)
        {
            try
            {
                if (_previewOutput != null) _previewOutput.Pause(index);
                else GetMediaPlayer(index)?.Pause();
            }
            catch (Exception ex)
            {
                _ = ReportVideoPlaybackFailureAsync(index, "PausePreview", ex);
            }
        }

        // A no-media transition can leave audio unusable on bundled LibVLC builds.
        if (change.RecreatePlayer) _forceRecreateMediaPlayerNextTime = true;
        if (change.StopAll) StopVideo();
        else if (change.Resume is int resume) ResumePreviewPlayer(resume);
        else if (change.Start is { } start) SchedulePreviewStart(start);
        else PublishPreview();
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

        if (_preview.Scrolling)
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
        if (_disposed == 0 && !_preview.Scrolling && !_isLaunching && !IsAchievementsOverlayOpen && !IsAlphabetNavigationOpen && !IsSearchOpen)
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
            !FileSystemPathIdentity.Equals(_preview.Display.Path, targetVideoPath))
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
            var actions = _previewOutput.Release(index, disposePlayer);
            return VlcPlayerCleanup.Release(actions.Stop, actions.DetachMedia, actions.DisposePlayer,
                media, Report, actions.DetachEvents);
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

    private void PublishPreview()
    {
        var display = _preview.Display;
        MainVideoIsPlaying = display.Playing;
        MainVideoActiveSurfaceIndex = display.Surface;
        IsVideoVisible = display.Visible;
        MainVideoFrameRevision = display.Revision;
    }

    /// <summary>
    /// Ensures that the MediaPlayer for the given index is in a clean, usable state.
    /// </summary>
    private MediaPlayer EnsureMediaPlayerForIndex(int index, bool forceRecreate = false)
    {
        if (_preview.IsUnavailable(index))
            throw new InvalidOperationException("The previous player may still be using this surface.");

        var player = GetMediaPlayer(index);

        if (player is not null && (forceRecreate || player is VlcPreviewPlayer { EventsDisabled: true }))
        {
            ExpectVideoStop(index);
            if (!ReleaseVideoPlayer(index, player, TakePreviewMedia(index), "RecreatedPlayer", disposePlayer: true))
            {
                // All three operations failed. Do not retry Dispose on a possibly
                // partially released handle or free its buffer at session end.
                _retirementFailed[index] = true;
                _preview.StopFailed(index);
                PublishPreview();
                throw new InvalidOperationException("The previous preview player could not be stopped.");
            }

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
        return new PreviewPresentationState(
            HasTargetVideo: !string.IsNullOrWhiteSpace(targetPath),
            CanReuseCurrentFrame: _preview.CanReuse(targetPath),
            FrameRevision: _preview.Display.Revision);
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

        ApplyPreviewChange(_preview.Request(videoPath, CanShowVideo && _isViewReady && !_isLaunching));
    }

    private void SchedulePreviewStart(PreviewStart start)
    {
        Interlocked.Increment(ref _overlayFadeGeneration);
        IsVideoOverlayVisible = true;
        Volatile.Write(ref _audioCrossfadeStartedGeneration, 0);
        _ = StartPlaybackAfterRenderAsync(start);
        if (start.Previous >= 0)
            _ = FallbackStopOldAfterTimeoutAsync(start);
    }

    private async Task StartPlaybackAfterRenderAsync(PreviewStart start)
    {
        try
        {
            await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
            await Task.Delay(VideoStartSettleDelay).ConfigureAwait(false);
            await UiThreadHelper.InvokeAsync(() => StartPlaybackOnUiThread(start),
                DispatcherPriority.Render).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UiThreadHelper.Post(() => _preview.AfterRender(start, allowed: false), DispatcherPriority.Background);
            _ = ReportVideoPlaybackFailureAsync(start.Surface, "StartAfterRender", ex, start.Generation);
        }
    }

    private void StartPlaybackOnUiThread(PreviewStart start)
    {
        if (!UiThreadHelper.CheckAccess())
            throw new InvalidOperationException("Preview playback must be started on the UI thread.");

        if (!_preview.AfterRender(start, _disposed == 0 && _isViewReady && !_isLaunching))
            return;

        var targetIndex = start.Surface;
        var oldIndex = start.Previous;
        var generation = start.Generation;
        var videoPath = start.Path;
        BeginVideoPlayback(targetIndex, GetSurface(targetIndex).VideoPath, generation, playbackExpected: false);
        try
        {
            // (Re)create MediaPlayer if needed and ensure a clean state.
            var forceRecreate = _forceRecreateMediaPlayerNextTime;
            _forceRecreateMediaPlayerNextTime = false;

            var player = _previewOutput == null ? EnsureMediaPlayerForIndex(targetIndex, forceRecreate) : null;

            // Ensure the target surface is idle before reusing it.
            if ((_preview.IsPlaying(targetIndex) || GetPreviewMedia(targetIndex) != null) && !StopPreviewPlayer(targetIndex))
            {
                _preview.StartCompleted(start, false);
                return;
            }

            if (player != null)
            {
                var media = new Media(_libVlc!, new Uri(videoPath));
                SetPreviewMedia(targetIndex, media);
                player.Media = media;
                player.Mute = false;
                player.Volume = 0;
            }

            BeginVideoPlayback(targetIndex, videoPath, generation);
            var started = player?.Play() ?? _previewOutput!.Play(targetIndex, videoPath, GetSurface(targetIndex));
            _preview.StartCompleted(start, started);
            if (!started)
            {
                _ = ReportVideoPlaybackFailureAsync(targetIndex, "Play", generation: generation);
                StopPreviewPlayer(targetIndex);
                return;
            }

            // Start audio immediately on playback start to avoid long delays
            // when the first video frame takes time to arrive.
            var audioFadeMs = ResolveAudioFadeDurationMs(VideoFadeDurationMs);
            var fromPlayer = oldIndex is 0 or 1 ? GetMediaPlayer(oldIndex) : null;
            var hasFromPlaying = oldIndex >= 0 && _preview.IsPlaying(oldIndex);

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

            PublishPreview();

            // Defensive: keep the background channel alive after preview changes.
            EnsureSecondaryBackgroundPlayingIfReady();
        }
        catch (Exception ex)
        {
            _preview.StartCompleted(start, false);
            // Best-effort: preview must never crash the UI.
            GetSurface(targetIndex).VideoPath = videoPath;
            _ = ReportVideoPlaybackFailureAsync(targetIndex, "StartPreview", ex, generation,
                requirePlaybackExpected: false);
            if (GetPreviewMedia(targetIndex) != null)
                StopPreviewPlayer(targetIndex);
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

        _preview.Stop();
        CancelPreviewDebounce();
        PublishPreview();
        MainVideoHasContent = false;
        Volatile.Write(ref _audioCrossfadeStartedGeneration, 0);

        // AppImage workaround: force a fresh MediaPlayer on the next preview start
        // to avoid LibVLC losing audio after frequent Stop/Play cycles.
        if (IsAppImage)
            _forceRecreateMediaPlayerNextTime = true;
        
        var fadeGen = Interlocked.Increment(ref _overlayFadeGeneration);
        _ = HideOverlayAfterFadeAsync(fadeGen);

        StopPreviewPlayer(0);
        StopPreviewPlayer(1);

        // Main stop should not impact the background channel.
        EnsureSecondaryBackgroundPlayingIfReady();
    }

    private bool ResumePreviewPlayer(int index)
    {
        if (_previewOutput != null)
            return TryResumePausedPreview(() => _previewOutput.Resume(index));

        var player = GetMediaPlayer(index);
        if (player != null)
            return TryResumePausedPreview(() => player.Play());

        StopVideo();
        return false;
    }

    private bool TryResumePausedPreview(Func<bool> play)
    {
        var resumed = false;
        var index = _preview.Display.Surface;
        try
        {
            resumed = play();
            if (!resumed)
                _ = ReportVideoPlaybackFailureAsync(index, "ResumePreview");
        }
        catch (Exception ex)
        {
            _ = ReportVideoPlaybackFailureAsync(index, "ResumePreview", ex);
        }

        if (resumed) IsVideoOverlayVisible = true;
        ApplyPreviewChange(_preview.ResumeCompleted(resumed));
        return resumed;
    }

    private bool StopPreviewPlayer(int index)
    {
        if (_disposed != 0 || index is not (0 or 1) || _preview.IsUnavailable(index))
            return false;

        ExpectVideoStop(index);
        // VLC 3 Stop is synchronous. Cleanup belongs here, outside the VLC
        // thread, even if Stopped fired inline, is late, or was never emitted.
        var stopped = ReleaseVideoPlayer(index, GetMediaPlayer(index), TakePreviewMedia(index), "Preview");

        if (stopped) _preview.Stopped(index);
        else _preview.StopFailed(index);
        PublishPreview();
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
            if (_disposed != 0 || generation != _preview.Generation ||
                Volatile.Read(ref _frameToCapture)?.Generation != generation || _videoPlaybackExpected[toIndex] == 0)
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

            if (previewGen != _preview.Generation)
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

    private async Task StopPreviewPlayerAfterDelayAsync(PreviewStart start, int delayMs)
    {
        await Task.Delay(delayMs).ConfigureAwait(false);
        UiThreadHelper.Post(() =>
        {
            if (_preview.FadeCompleted(start) is int index)
                StopPreviewPlayer(index);
        }, DispatcherPriority.Background);
    }

    private async Task FallbackStopOldAfterTimeoutAsync(PreviewStart start)
    {
        await Task.Delay(VideoStartTimeout).ConfigureAwait(false);
        UiThreadHelper.Post(() => CompletePreviewTimeout(start), DispatcherPriority.Background);
    }

    internal void CompletePreviewTimeout(PreviewStart start)
    {
        if (_preview.FirstFrameTimeout(start) is int index)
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

        await UiThreadHelper.InvokeAsync(() =>
        {
            if (_disposed == 0 && generation == _overlayFadeGeneration && !_preview.Display.Visible)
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
