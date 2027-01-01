using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.BigMode;

namespace Retromind.ViewModels;

public partial class BigModeViewModel
{
    private BigModeNavigationState? _libraryViewStateBeforeHome;
    private bool _updatingHomeSelection;
    private int _homeTransitionGeneration;

    public bool SupportsHome { get; private set; }
    public ObservableCollection<BigModeHomeSectionViewModel> HomeSections { get; private set; } = [];

    public string HomeTitle => "RETROMIND";
    public string HomeLabel => T("BigMode.Home.Title", "Home");
    public string HomeHintText => JoinHints(
        ActionHint(FormatInput(_settings.ControllerBindings.Home, _settings.KeyboardBindings.Home, Key.Home), NavigationTitle),
        ActionHint(FormatInput(_settings.ControllerBindings.Select, SelectKeys()), HostNavigationActionText));

    [ObservableProperty]
    private bool _isHomeActive;

    [ObservableProperty]
    private BigModeHomeSectionViewModel? _selectedHomeSection;

    [ObservableProperty]
    private BigModeHomeEntryViewModel? _selectedHomeEntry;

    partial void OnSelectedHomeSectionChanged(BigModeHomeSectionViewModel? value)
    {
        if (_updatingHomeSelection || !IsHomeActive || value == null)
            return;

        SelectHomeSection(value);
    }

    private void InitializeHome(bool startOnHome)
    {
        SupportsHome = _settings.EnableBigModeHomeScreen && _theme.SupportsHome;
        OnPropertyChanged(nameof(SupportsHome));

        if (!SupportsHome)
            return;

        RefreshHomeSections(preserveSelection: false);

        if (startOnHome && _settings.RestoreBigModeNavigationOnStartup)
            EnterHomeImmediately();
    }

    private void RefreshHomeSections(bool preserveSelection)
    {
        var previousSectionTitle = preserveSelection ? SelectedHomeSection?.Title : null;
        var previousItem = preserveSelection ? SelectedHomeEntry?.Item : null;
        var previousNode = preserveSelection ? SelectedHomeEntry?.Node : null;
        var previousKind = preserveSelection ? SelectedHomeEntry?.Kind : null;
        var previousLibraryNode = preserveSelection
            ? HomeSections.Select(section => section.LibraryNavigator)
                .FirstOrDefault(navigator => navigator != null)?.CurrentNode
            : null;

        foreach (var section in HomeSections)
            section.SelectionChanged -= OnHomeSectionSelectionChanged;

        HomeSections = BigModeHomeBuilder.Build(
            _rootNodes,
            _parentalFilterActive,
            T("Statistics.RecentlyPlayed", "Recently played"),
            T("Statistics.Favorites", "Favorites"),
            Strings.Media_Library,
            ThemeStrings.GameCountLabel,
            T("BigMode.Home.Library.Back", "Back"),
            T("BigMode.Home.Library.Open", "Open"),
            T("BigMode.Home.Library.Overview", "Overview"),
            previousLibraryNode);
        OnPropertyChanged(nameof(HomeSections));

        foreach (var section in HomeSections)
            section.SelectionChanged += OnHomeSectionSelectionChanged;

        var selectedSection = HomeSections.FirstOrDefault(section =>
                                  string.Equals(section.Title, previousSectionTitle, StringComparison.CurrentCulture))
                              ?? HomeSections.FirstOrDefault();
        var selectedEntry = selectedSection?.FindEntry(entry =>
                                entry.Kind == previousKind &&
                                ((previousItem != null && ReferenceEquals(entry.Item, previousItem)) ||
                                 (previousNode != null && ReferenceEquals(entry.Node, previousNode))))
                            ?? selectedSection?.Entries.FirstOrDefault();

        if (selectedSection != null && selectedEntry != null)
            selectedSection.RevealEntry(selectedEntry);

        SelectedHomeSection = selectedSection;
        SelectedHomeEntry = selectedEntry;
        if (selectedSection != null)
            selectedSection.SelectedEntry = selectedEntry;
    }

    private void EnterHomeImmediately()
    {
        CaptureLibraryViewState();
        IsHomeActive = true;
        ThemeContextNode = null;
        ApplyHomeEntry(SelectedHomeEntry);
    }

    [RelayCommand]
    private Task ToggleHomeAsync() => TransitionHomeAsync(forActivation: false);

    // Keep ownership local. A superseded shortcut or search result can abandon
    // its exit without touching a later transition. Null means no exit to use.
    private async Task<long?> TransitionHomeAsync(bool forActivation)
    {
        if (IsSearchOpen || _disposed != 0 || _isCloseRequestInProgress || !SupportsHome || _isLaunching)
            return null;

        ResetAttractIdleTimer();
        CloseAlphabetNavigation(resumePreview: false);
        CloseAchievementsOverlay();
        var generation = Interlocked.Increment(ref _homeTransitionGeneration);
        var activation = EndNavigationScroll(resumePreview: false);
        await PrepareForHomeTransitionAsync();

        if (generation != Volatile.Read(ref _homeTransitionGeneration))
            return null;

        if (forActivation && !IsCurrentActivation(activation, BigModeInputContext.Home))
        {
            // Preparation stopped playback even if the new input left the card unchanged.
            if (InputContext == BigModeInputContext.Home && !_isCloseRequestInProgress)
                TriggerPreviewPlaybackWithDebounce();
            return null;
        }

        if (IsHomeActive)
        {
            if (!RestoreLibraryViewState(forActivation ? activation : null))
                return null;
        }
        else
        {
            CaptureLibraryViewState();
            RefreshHomeSections(preserveSelection: true);
            IsHomeActive = true;
            ThemeContextNode = null;
            ApplyHomeEntry(SelectedHomeEntry);
        }

        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
        if (generation != Volatile.Read(ref _homeTransitionGeneration))
            return null;

        TriggerPreviewPlaybackWithDebounce();
        EnsureSecondaryBackgroundPlayingIfReady();
        return activation;
    }

    private async Task PrepareForHomeTransitionAsync()
    {
        CancelPreviewDebounce();
        StopVideo();
        StopSecondaryBackgroundVideo();
        await UiThreadHelper.YieldToDispatcherAsync(DispatcherPriority.Render);
    }

    private void CaptureLibraryViewState()
    {
        if (_libraryViewStateBeforeHome != null)
            return;

        FlushNavigationChanges();
        _libraryViewStateBeforeHome = _navigation.CaptureState();
    }

    private bool RestoreLibraryViewState(long? activation)
    {
        if (_libraryViewStateBeforeHome is { } state) _navigation.RestoreState(state);
        // RestoreState raises Changed synchronously. A binding can select another
        // Home card during that notification, before the library becomes active.
        if (activation != null && !IsCurrentActivation(activation, BigModeInputContext.Home))
            return false;
        _libraryViewStateBeforeHome = null;
        IsHomeActive = false;
        SynchronizeNavigation();
        return true;
    }

    private void OnHomeSectionSelectionChanged(
        BigModeHomeSectionViewModel section,
        BigModeHomeEntryViewModel? entry)
    {
        if (_updatingHomeSelection || entry == null)
            return;

        if (IsHomeActive) InvalidatePendingActivation();
        _updatingHomeSelection = true;
        try
        {
            foreach (var other in HomeSections)
            {
                if (!ReferenceEquals(other, section) && other.SelectedEntry != null)
                    other.SelectedEntry = null;
            }

            SelectedHomeSection = section;
            SelectedHomeEntry = entry;
            if (IsHomeActive)
                ApplyHomeEntry(entry);
        }
        finally
        {
            _updatingHomeSelection = false;
        }
    }

    private void ApplyHomeEntry(BigModeHomeEntryViewModel? entry)
    {
        _previewPaths.InvalidateSelection();
        SelectedHomeEntry = entry;
        SelectedCategory = entry?.Node;
        SelectedCategoryIndex = -1;

        if (entry?.Item != null)
        {
            IsGameListActive = true;
            SelectedItem = entry.Item;
            SelectedItemIndex = -1;
        }
        else
        {
            IsGameListActive = false;
            SelectedItem = null;
            SelectedItemIndex = -1;
        }

        NotifyHomeSelectionPropertiesChanged();
    }

    private void NotifyHomeSelectionPropertiesChanged()
    {
        OnPropertyChanged(nameof(ShowHostNavigation));
        OnPropertyChanged(nameof(IsNavigationEmpty));
        OnPropertyChanged(nameof(SystemMediaArtworkPath));
        OnPropertyChanged(nameof(SelectedYear));
        OnPropertyChanged(nameof(SelectedDeveloper));
        OnPropertyChanged(nameof(ActiveCategoryLogoPath));
        OnPropertyChanged(nameof(ActiveCategoryWallpaperPath));
        OnPropertyChanged(nameof(ActiveLogoPath));
        OnPropertyChanged(nameof(HasDisplayLogo));
        OnPropertyChanged(nameof(ActiveWallpaperPath));
        OnPropertyChanged(nameof(ActiveScreenshotFallbackPath));
        OnPropertyChanged(nameof(DynamicAccentArtworkPath));
        OnPropertyChanged(nameof(ActiveVideoPath));
        OnPropertyChanged(nameof(ActiveMarqueePath));
        RequestActiveBezelRefresh();
        OnPropertyChanged(nameof(ActiveControlPanelPath));
        TriggerPreviewPlaybackWithDebounce();
    }

    public void NavigateFromKeyboard(GamepadService.GamepadDirection direction)
    {
        if (_isLaunching)
            return;

        if (IsSearchOpen) { Search!.Navigate(direction); return; }
        if (IsAlphabetNavigationOpen) { NavigateAlphabet(direction); return; }

        if (IsSystemMenuOpen)
        {
            NavigateSystemMenu(direction);
            return;
        }

        if (IsAchievementsOverlayOpen)
        {
            NavigateAchievementsOverlay(direction);
            return;
        }

        if (IsHomeActive)
        {
            PlaySound(_theme.Sounds.Navigate);
            NavigateHome(direction);
            return;
        }

        if (_gridNavigationOwner != null)
        {
            ResetAttractIdleTimer();
            if (MoveGridSelection(direction, TimeSpan.Zero))
                PlaySound(_theme.Sounds.Navigate);
            return;
        }

        MoveLinearSelection(direction);
    }

    private void NavigateHome(GamepadService.GamepadDirection direction)
    {
        if (HomeSections.Count == 0)
            return;

        var sectionIndex = SelectedHomeSection == null
            ? 0
            : HomeSections.IndexOf(SelectedHomeSection);
        if (sectionIndex < 0)
            sectionIndex = 0;

        if (direction is GamepadService.GamepadDirection.Up or GamepadService.GamepadDirection.Down)
        {
            var delta = direction == GamepadService.GamepadDirection.Up ? -1 : 1;
            sectionIndex = (sectionIndex + delta + HomeSections.Count) % HomeSections.Count;
            SelectHomeSection(HomeSections[sectionIndex]);
            return;
        }

        var section = HomeSections[sectionIndex];
        if (section.Entries.Count == 0)
            return;

        var entryIndex = section.SelectedEntry == null ? 0 : section.Entries.IndexOf(section.SelectedEntry);
        if (entryIndex < 0)
            entryIndex = 0;

        var entryDelta = direction == GamepadService.GamepadDirection.Left ? -1 : 1;

        if (section.IsPaged &&
            ((entryDelta < 0 && entryIndex == 0) ||
             (entryDelta > 0 && entryIndex == section.Entries.Count - 1)))
        {
            section.MovePage(entryDelta, selectLastEntry: entryDelta < 0);
            return;
        }

        entryIndex = (entryIndex + entryDelta + section.Entries.Count) % section.Entries.Count;
        section.SelectedEntry = section.Entries[entryIndex];
    }

    private void SelectHomeSection(BigModeHomeSectionViewModel section)
    {
        var entry = section.SelectedEntry ?? section.Entries.FirstOrDefault();
        if (entry == null)
            return;

        if (!ReferenceEquals(section.SelectedEntry, entry))
            section.SelectedEntry = entry;
        else
            OnHomeSectionSelectionChanged(section, entry);
    }

    private bool NavigateHomeLibrary(BigModeHomeEntryViewModel entry)
    {
        var section = SelectedHomeSection;
        var navigator = section?.LibraryNavigator;
        if (section == null || navigator == null)
            return false;

        var changed = entry.Kind switch
        {
            BigModeHomeEntryKind.LibraryBack => navigator.GoBack(),
            BigModeHomeEntryKind.LibraryChild when entry.Node != null =>
                navigator.DrillInto(entry.Node),
            _ => false
        };
        if (!changed)
            return false;

        _updatingHomeSelection = true;
        try
        {
            section.SelectedEntry = null;
            section.RefreshLibraryEntries();
            var current = section.Entries.FirstOrDefault(candidate => candidate.IsLibraryCurrent)
                          ?? section.Entries.FirstOrDefault();
            section.SelectedEntry = current;
            SelectedHomeSection = section;
            SelectedHomeEntry = current;
        }
        finally
        {
            _updatingHomeSelection = false;
        }

        ApplyHomeEntry(SelectedHomeEntry);
        PlaySound(_theme.Sounds.Navigate);
        return true;
    }

    private void DisposeHome()
    {
        foreach (var section in HomeSections)
            section.SelectionChanged -= OnHomeSectionSelectionChanged;
    }

    private MediaNode? GetActiveItemSourceNode() =>
        IsHomeActive ? SelectedHomeEntry?.SourceNode : ThemeContextNode ?? CurrentNode;

    private async Task OpenHomeLibraryNodeAsync(MediaNode node)
    {
        var session = _navigation;
        var key = new BigModeNavigationKey(BigModeNavigationEntryKind.Node, node.Id);
        var activation = await TransitionHomeAsync(forActivation: true);
        if (!CanOpen()) return;

        // Refresh can synchronously publish a different cursor or input context.
        FlushNavigationChanges();
        if (CanOpen()) session.TryOpenNode(key, node);

        bool CanOpen() => ReferenceEquals(session, _navigation) &&
            IsCurrentActivation(activation, BigModeInputContext.Library);
    }
}
