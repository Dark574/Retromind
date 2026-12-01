using System;
using System.ComponentModel;
using System.Linq;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.SteamAchievements;

namespace Retromind.ViewModels;

public partial class BigModeViewModel
{
    private const int AchievementColumnCount = 6;

    private static readonly TimeSpan RetroAchievementsSelectionDelay =
        TimeSpan.FromMilliseconds(450);

    private DispatcherTimer? _retroAchievementsSelectionTimer;
    private MediaItem? _pendingRetroAchievementsItem;

    [ObservableProperty]
    private bool _isAchievementsOverlayOpen;

    partial void OnIsAchievementsOverlayOpenChanged(bool value) => NotifyControlHintVisibilityChanged();

    [ObservableProperty]
    private RetroAchievementsAchievementItemViewModel? _selectedAchievement;

    /// <summary>
    /// Selection-driven achievement state exposed to BigMode themes. The legacy
    /// property name remains available for third-party theme compatibility.
    /// </summary>
    public RetroAchievementsProgressViewModel RetroAchievementsProgress { get; }
    public RetroAchievementsProgressViewModel AchievementProgress => RetroAchievementsProgress;

    public bool CanOpenAchievementsOverlay =>
        !IsInAttractMode &&
        RetroAchievementsProgress.IsVisible &&
        RetroAchievementsProgress.HasAchievements;

    public string AchievementsOverlayTitle => RetroAchievementsProgress.Title;

    public string AchievementsOverlayHintText => ActionHint(FormatInput(_settings.ControllerBindings.Details,
        _settings.KeyboardBindings.Details, Key.I), T("BigMode_ControlAchievements", "Achievements"));

    public string AchievementsOverlayControlsText => JoinHints(
        ActionHint(NavigationInput(DirectionKeys()), T("BigMode_ControlSelectAchievement", "Select achievement")),
        PreviousPageHint, NextPageHint,
        ActionHint(FormatInput([_settings.ControllerBindings.Back, _settings.ControllerBindings.Details],
            [KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.Back, Key.Back),
             KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.ExitBigMode, Key.Escape),
             KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.Details, Key.I)]), CloseHintLabel));

    private void InitializeRetroAchievementsOverlay()
    {
        RetroAchievementsProgress.PropertyChanged += OnRetroAchievementsProgressPropertyChanged;
    }

    private void ScheduleRetroAchievementsProgress(MediaItem? item)
    {
        CancelPendingRetroAchievementsSelection();

        // Clear stale progress immediately so a theme never shows the previous
        // game's achievement state while the new selection is settling.
        _ = RetroAchievementsProgress.SelectItemAsync(null);

        if (!ShouldShowAchievementsInBigMode(item) ||
            !IsGameListActive ||
            IsInAttractMode ||
            item == null)
            return;

        _pendingRetroAchievementsItem = item;
        _retroAchievementsSelectionTimer ??= CreateRetroAchievementsSelectionTimer();
        _retroAchievementsSelectionTimer.Interval = RetroAchievementsSelectionDelay;
        _retroAchievementsSelectionTimer.Start();
    }

    private DispatcherTimer CreateRetroAchievementsSelectionTimer()
    {
        var timer = new DispatcherTimer();
        timer.Tick += OnRetroAchievementsSelectionTimerTick;
        return timer;
    }

    private void OnRetroAchievementsSelectionTimerTick(object? sender, EventArgs e)
    {
        _retroAchievementsSelectionTimer?.Stop();

        var item = _pendingRetroAchievementsItem;
        _pendingRetroAchievementsItem = null;
        if (item == null ||
            !IsGameListActive ||
            IsInAttractMode ||
            !ReferenceEquals(SelectedItem, item))
        {
            return;
        }

        _ = RetroAchievementsProgress.SelectItemAsync(item);
    }

    partial void OnIsInAttractModeChanged(bool value)
    {
        OnPropertyChanged(nameof(CanOpenAchievementsOverlay));
        NotifyAchievementsHintChanged();

        if (!value)
            return;

        CloseAchievementsOverlay();
        CancelPendingRetroAchievementsSelection();
        _ = RetroAchievementsProgress.SelectItemAsync(null);
    }

    public void ToggleAchievementsOverlay()
    {
        if (IsAchievementsOverlayOpen)
        {
            CloseAchievementsOverlay();
            return;
        }

        OpenAchievementsOverlay();
    }

    public void OpenAchievementsOverlay()
    {
        if (IsSearchOpen) return;
        if (!CanOpenAchievementsOverlay)
            return;

        CloseAlphabetNavigation(resumePreview: false);
        ResetAttractIdleTimer();
        EndNavigationScroll(resumePreview: false);
        CancelPreviewDebounce();
        StopVideo();

        SelectedAchievement = RetroAchievementsProgress.AchievementItems.FirstOrDefault();
        IsAchievementsOverlayOpen = true;
        RetroAchievementsProgress.EnsureAchievementBadgesLoaded();
    }

    public bool CloseAchievementsOverlay()
    {
        if (!IsAchievementsOverlayOpen)
            return false;

        IsAchievementsOverlayOpen = false;
        SelectedAchievement = null;
        EndNavigationScroll(resumePreview: false);
        if (!IsInAttractMode)
            TriggerPreviewPlaybackWithDebounce();
        return true;
    }

    public void NavigateAchievementsOverlay(GamepadService.GamepadDirection direction)
    {
        if (!IsAchievementsOverlayOpen)
            return;

        var achievements = RetroAchievementsProgress.AchievementItems;
        if (achievements.Count == 0)
            return;

        var currentIndex = -1;
        if (SelectedAchievement != null)
        {
            for (var index = 0; index < achievements.Count; index++)
            {
                if (!ReferenceEquals(achievements[index], SelectedAchievement))
                    continue;

                currentIndex = index;
                break;
            }
        }
        if (currentIndex < 0)
            currentIndex = 0;

        var nextIndex = direction switch
        {
            GamepadService.GamepadDirection.Left =>
                (currentIndex - 1 + achievements.Count) % achievements.Count,
            GamepadService.GamepadDirection.Right =>
                (currentIndex + 1) % achievements.Count,
            GamepadService.GamepadDirection.Up => Math.Max(0, currentIndex - AchievementColumnCount),
            GamepadService.GamepadDirection.Down => Math.Min(achievements.Count - 1, currentIndex + AchievementColumnCount),
            _ => currentIndex
        };

        SelectedAchievement = achievements[nextIndex];
    }

    private void OnRetroAchievementsProgressPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RetroAchievementsProgressViewModel.Title))
            OnPropertyChanged(nameof(AchievementsOverlayTitle));

        if (e.PropertyName is not (nameof(RetroAchievementsProgressViewModel.IsVisible) or
            nameof(RetroAchievementsProgressViewModel.HasAchievements) or
            nameof(RetroAchievementsProgressViewModel.AchievementItems)))
        {
            return;
        }

        OnPropertyChanged(nameof(CanOpenAchievementsOverlay));
        NotifyAchievementsHintChanged();

        if (!CanOpenAchievementsOverlay)
        {
            CloseAchievementsOverlay();
            return;
        }

        if (IsAchievementsOverlayOpen &&
            (SelectedAchievement == null ||
             !RetroAchievementsProgress.AchievementItems.Contains(SelectedAchievement)))
        {
            SelectedAchievement = RetroAchievementsProgress.AchievementItems.FirstOrDefault();
        }
    }

    public void RefreshAchievementsAfterTrackedSession(MediaItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (!IsGameListActive ||
            !ShouldShowAchievementsInBigMode(item) ||
            IsInAttractMode ||
            !ReferenceEquals(SelectedItem, item))
        {
            return;
        }

        CancelPendingRetroAchievementsSelection();
        _ = RetroAchievementsProgress.SelectItemAsync(item, forceRefresh: true);
    }

    private void CancelPendingRetroAchievementsSelection()
    {
        _pendingRetroAchievementsItem = null;
        _retroAchievementsSelectionTimer?.Stop();
    }

    private bool ShouldShowAchievementsInBigMode(MediaItem? item)
    {
        if (item == null)
            return false;

        var steamSettings = _settings.SteamAchievements;
        if (steamSettings != null &&
            steamSettings.Enabled &&
            SteamAppIdResolver.TryGetAppId(item, out _))
        {
            return steamSettings.ShowInBigMode;
        }

        if (_settings.EnableGogGalaxyIntegration &&
            GogMediaItemStateHelper.TryGetGameId(item) != null)
        {
            return true;
        }

        var retroAchievementsSettings = _settings.RetroAchievements;
        return retroAchievementsSettings != null &&
               retroAchievementsSettings.ShowInBigMode &&
               retroAchievementsSettings.Enabled &&
               item.RetroAchievementsGame?.GameId is > 0;
    }

    private void DisposeRetroAchievementsProgress()
    {
        IsAchievementsOverlayOpen = false;
        SelectedAchievement = null;
        RetroAchievementsProgress.PropertyChanged -= OnRetroAchievementsProgressPropertyChanged;

        if (_retroAchievementsSelectionTimer != null)
        {
            _retroAchievementsSelectionTimer.Stop();
            _retroAchievementsSelectionTimer.Tick -= OnRetroAchievementsSelectionTimerTick;
            _retroAchievementsSelectionTimer = null;
        }

        _pendingRetroAchievementsItem = null;
        RetroAchievementsProgress.Dispose();
    }
}
