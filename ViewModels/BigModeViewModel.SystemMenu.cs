using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;

namespace Retromind.ViewModels;

public enum BigModeSystemMenuEntryKind
{
    Resume,
    ControllerBindings,
    ExitBigMode,
    ExitApplication,
    Alphabet,
    Search,
    ItchUninstall
}

public enum BigModeSystemMenuPage
{
    Main,
    ControllerBindings,
    ExitConfirmation
}

public sealed record BigModeSystemMenuEntryViewModel(
    BigModeSystemMenuEntryKind Kind,
    string Title,
    string Description,
    bool IsEnabled = true);

public sealed record BigModeControllerBindingInfoViewModel(string Action, string Input);

public partial class BigModeViewModel
{
    private bool _isApplicationExitRequested;

    [ObservableProperty]
    private bool _isSystemMenuOpen;

    partial void OnIsSystemMenuOpenChanged(bool value) => NotifyControlHintVisibilityChanged();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSystemMenuMainPage))]
    [NotifyPropertyChangedFor(nameof(IsControllerBindingsPage))]
    [NotifyPropertyChangedFor(nameof(IsExitConfirmationPage))]
    [NotifyPropertyChangedFor(nameof(SystemMenuControlsText))]
    private BigModeSystemMenuPage _systemMenuPage;

    [ObservableProperty]
    private BigModeSystemMenuEntryViewModel? _selectedSystemMenuEntry;

    [ObservableProperty]
    private int _selectedExitConfirmationIndex;

    public ObservableCollection<BigModeSystemMenuEntryViewModel> SystemMenuEntries { get; } = [];
    public ObservableCollection<BigModeControllerBindingInfoViewModel> ControllerBindingOverview { get; } = [];
    public ObservableCollection<string> ExitConfirmationOptions { get; } = [];

    public bool IsSystemMenuMainPage => SystemMenuPage == BigModeSystemMenuPage.Main;
    public bool IsControllerBindingsPage => SystemMenuPage == BigModeSystemMenuPage.ControllerBindings;
    public bool IsExitConfirmationPage => SystemMenuPage == BigModeSystemMenuPage.ExitConfirmation;

    public string SystemMenuTitle => T("BigMode_SystemMenuTitle", "System menu");
    public string SystemMenuHintText
    {
        get
        {
            var input = FormatInput(_settings.ControllerBindings.SystemMenu, _settings.KeyboardBindings.SystemMenu, Key.F10);
            return input.Length == 0 ? "" : $"{input} → {SystemMenuTitle}";
        }
    }
    public string ControllerBindingsTitle => T("BigMode_ControllerBindingsTitle", "Controller layout");
    public string ControllerBindingsHint => T(
        "BigMode_ControllerBindingsHint",
        "These assignments can be changed under Settings → Controls.");
    public string ExitConfirmationTitle => T("BigMode_ExitConfirmationTitle", "Exit Retromind?");
    public string ExitConfirmationText => T(
        "BigMode_ExitConfirmationText",
        "Retromind will save pending changes before closing.");
    public string SystemMenuControlsText
    {
        get
        {
            var controller = _settings.ControllerBindings;
            var keys = _settings.KeyboardBindings;
            Key[] back = [KeyboardBindingHelper.Resolve(keys.Back, Key.Back),
                KeyboardBindingHelper.Resolve(keys.ExitBigMode, Key.Escape)];
            if (IsControllerBindingsPage)
                return ActionHint(FormatInput([controller.Back, controller.Select], back.Concat(SelectKeys())), BackLabel);

            return JoinHints(ActionHint(NavigationInput(DirectionKeys()), NavigateLabel),
                ActionHint(FormatInput(controller.Select, SelectKeys()), T("BigMode_ControlSelect", "Select")),
                ActionHint(FormatInput(controller.Back, back), BackLabel));
        }
    }

    public event Func<Task>? RequestApplicationExit;
    internal Func<MediaItem?, Task>? RequestItchUninstall { get; init; }

    private void InitializeSystemMenu()
    {
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.Resume,
            T("BigMode_SystemMenuResume", "Resume"),
            T("BigMode_SystemMenuResumeHint", "Return to BigMode")));
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.Alphabet,
            AlphabetTitle,
            T("BigMode_AlphabetMenuHint", "Jump to a letter in the current list")));
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.Search,
            SearchMenuTitle,
            T("BigModeSearch_MenuHint", "Find media in the library")));
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.ControllerBindings,
            T("BigMode_SystemMenuController", "Controller layout"),
            T("BigMode_SystemMenuControllerHint", "Show the current assignments")));
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.ExitBigMode,
            T("BigMode_SystemMenuExitBigMode", "Exit BigMode"),
            T("BigMode_SystemMenuExitBigModeHint", "Return to the desktop library")));
        SystemMenuEntries.Add(new BigModeSystemMenuEntryViewModel(
            BigModeSystemMenuEntryKind.ExitApplication,
            T("BigMode_SystemMenuExitApplication", "Exit Retromind"),
            T("BigMode_SystemMenuExitApplicationHint", "Save and close the application")));

        ExitConfirmationOptions.Add(T("BigMode_ExitConfirmationCancel", "Cancel"));
        ExitConfirmationOptions.Add(T("BigMode_ExitConfirmationConfirm", "Exit Retromind"));
        SelectedSystemMenuEntry = SystemMenuEntries[0];
        RebuildControllerBindingOverview();
    }

    private void OnGamepadSystemMenu() => DispatchGamepadInput(ToggleSystemMenu);

    [RelayCommand]
    public void ToggleSystemMenu()
    {
        if (_disposed != 0 || _isLaunching || _isCloseRequestInProgress)
            return;

        if (IsSystemMenuOpen)
        {
            CloseSystemMenu();
            return;
        }

        ResetAttractIdleTimer();
        CloseSearch(resumePreview: false);
        CloseAlphabetNavigation(resumePreview: false);
        CloseAchievementsOverlay();
        EndNavigationScroll(resumePreview: true);
        RebuildControllerBindingOverview();
        for (var i = 0; i < SystemMenuEntries.Count; i++)
            if (SystemMenuEntries[i].Kind == BigModeSystemMenuEntryKind.Alphabet)
                SystemMenuEntries[i] = SystemMenuEntries[i] with { IsEnabled = !IsHomeActive };
        var uninstall = SystemMenuEntries.FirstOrDefault(entry => entry.Kind == BigModeSystemMenuEntryKind.ItchUninstall);
        if (uninstall != null)
            SystemMenuEntries.Remove(uninstall);
        if (IsGameListActive && RequestItchUninstall != null && DesktopItchWorkflow.HasUninstallAction(SelectedItem))
            SystemMenuEntries.Insert(3, new BigModeSystemMenuEntryViewModel(BigModeSystemMenuEntryKind.ItchUninstall,
                T("Itch.Uninstall.Action", "Uninstall itch.io game"), SelectedItem!.Title));
        SystemMenuPage = BigModeSystemMenuPage.Main;
        SelectedSystemMenuEntry = SystemMenuEntries.Count > 0 ? SystemMenuEntries[0] : null;
        SelectedExitConfirmationIndex = 0;
        IsSystemMenuOpen = true;
    }

    public bool CloseSystemMenu()
    {
        if (!IsSystemMenuOpen)
            return false;

        IsSystemMenuOpen = false;
        EndNavigationScroll(resumePreview: true);
        SystemMenuPage = BigModeSystemMenuPage.Main;
        SelectedExitConfirmationIndex = 0;
        ResetAttractIdleTimer();
        return true;
    }

    public void NavigateSystemMenu(GamepadService.GamepadDirection direction)
    {
        if (!IsSystemMenuOpen)
            return;

        if (SystemMenuPage == BigModeSystemMenuPage.ControllerBindings)
            return;

        PlaySound(_theme.Sounds.Navigate);

        if (SystemMenuPage == BigModeSystemMenuPage.ExitConfirmation)
        {
            SelectedExitConfirmationIndex = SelectedExitConfirmationIndex == 0 ? 1 : 0;
            return;
        }

        if (SystemMenuEntries.Count == 0)
            return;

        var index = SelectedSystemMenuEntry == null
            ? 0
            : SystemMenuEntries.IndexOf(SelectedSystemMenuEntry);
        if (index < 0)
            index = 0;

        var delta = direction is GamepadService.GamepadDirection.Up or GamepadService.GamepadDirection.Left
            ? -1
            : 1;
        for (var step = 1; step <= SystemMenuEntries.Count; step++)
        {
            var next = (index + delta * step + SystemMenuEntries.Count) % SystemMenuEntries.Count;
            if (!SystemMenuEntries[next].IsEnabled) continue;
            index = next;
            break;
        }
        SelectedSystemMenuEntry = SystemMenuEntries[index];
    }

    public void ActivateSystemMenuSelection()
    {
        if (!IsSystemMenuOpen)
            return;

        if (SystemMenuPage == BigModeSystemMenuPage.Main && SelectedSystemMenuEntry?.IsEnabled == false) return;

        PlaySound(_theme.Sounds.Confirm);

        if (SystemMenuPage == BigModeSystemMenuPage.ControllerBindings)
        {
            SystemMenuPage = BigModeSystemMenuPage.Main;
            return;
        }

        if (SystemMenuPage == BigModeSystemMenuPage.ExitConfirmation)
        {
            if (SelectedExitConfirmationIndex == 0)
            {
                SystemMenuPage = BigModeSystemMenuPage.Main;
                return;
            }

            RequestApplicationExitOnce();
            return;
        }

        switch (SelectedSystemMenuEntry?.Kind)
        {
            case BigModeSystemMenuEntryKind.Resume:
                CloseSystemMenu();
                break;
            case BigModeSystemMenuEntryKind.Search:
                OpenSearch();
                break;
            case BigModeSystemMenuEntryKind.Alphabet:
                OpenAlphabetNavigation();
                break;
            case BigModeSystemMenuEntryKind.ItchUninstall:
                CloseSystemMenu();
                if (RequestItchUninstall != null)
                    _ = RequestItchUninstall(SelectedItem);
                break;
            case BigModeSystemMenuEntryKind.ControllerBindings:
                SystemMenuPage = BigModeSystemMenuPage.ControllerBindings;
                break;
            case BigModeSystemMenuEntryKind.ExitBigMode:
                CloseSystemMenu();
                _ = RequestBigModeCloseAsync();
                break;
            case BigModeSystemMenuEntryKind.ExitApplication:
                SelectedExitConfirmationIndex = 0;
                SystemMenuPage = BigModeSystemMenuPage.ExitConfirmation;
                break;
        }
    }

    public bool HandleSystemMenuBack()
    {
        if (!IsSystemMenuOpen)
            return false;

        PlaySound(_theme.Sounds.Cancel);
        if (SystemMenuPage != BigModeSystemMenuPage.Main)
        {
            SystemMenuPage = BigModeSystemMenuPage.Main;
            return true;
        }

        CloseSystemMenu();
        return true;
    }

    private void RequestApplicationExitOnce()
    {
        if (_isApplicationExitRequested)
            return;

        _isApplicationExitRequested = true;
        var requestExit = RequestApplicationExit;
        if (requestExit == null)
        {
            _isApplicationExitRequested = false;
            return;
        }

        _ = RequestApplicationExitAsync(requestExit);
    }

    private async Task RequestApplicationExitAsync(Func<Task> requestExit)
    {
        try
        {
            await requestExit();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BigMode] Application exit request failed: {ex.Message}");
        }
        finally
        {
            _isApplicationExitRequested = false;
        }
    }

    private void RebuildControllerBindingOverview()
    {
        var bindings = _settings.ControllerBindings;
        var keys = _settings.KeyboardBindings;
        ControllerBindingOverview.Clear();
        ControllerBindingOverview.Add(new BigModeControllerBindingInfoViewModel(NavigateLabel, NavigationInput(DirectionKeys())));
        Add(T("Settings_ControllerPreviousPage", "Previous page"), bindings.PreviousPage, KeyboardBindingHelper.Resolve(keys.PreviousPage, Key.PageUp));
        Add(T("Settings_ControllerNextPage", "Next page"), bindings.NextPage, KeyboardBindingHelper.Resolve(keys.NextPage, Key.PageDown));
        Add(AlphabetTitle, bindings.Alphabet, KeyboardBindingHelper.Resolve(keys.Alphabet, Key.None));
        Add(SearchMenuTitle, bindings.Search, KeyboardBindingHelper.Resolve(keys.Search, Key.None));
        Add(T("Settings_ControllerSelect", "Select / start"), bindings.Select, SelectKeys());
        Add(BackLabel, bindings.Back, KeyboardBindingHelper.Resolve(keys.Back, Key.Back));
        Add(T("Settings_ControllerDetails", "Details / achievements"), bindings.Details, KeyboardBindingHelper.Resolve(keys.Details, Key.I));
        Add(T("Settings_ControllerHome", "Home screen"), bindings.Home, KeyboardBindingHelper.Resolve(keys.Home, Key.Home));
        Add(T("Settings_ControllerExitBigMode", "Exit BigMode"), bindings.ExitBigMode, KeyboardBindingHelper.Resolve(keys.ExitBigMode, Key.Escape));
        Add(SystemMenuTitle, bindings.SystemMenu, KeyboardBindingHelper.Resolve(keys.SystemMenu, Key.F10));
        var stop = IsAssigned(bindings.SessionStopFirst) && IsAssigned(bindings.SessionStopSecond) &&
                   bindings.SessionStopFirst != bindings.SessionStopSecond
            ? $"{ControllerButtonDisplayHelper.Format(bindings.SessionStopFirst)} + {ControllerButtonDisplayHelper.Format(bindings.SessionStopSecond)}"
            : KeyboardBindingHelper.Format(Key.None);
        ControllerBindingOverview.Add(new BigModeControllerBindingInfoViewModel(
            T("Settings_ControllerSessionStop", "Stop a running game"), stop));

        void Add(string action, ControllerButton button, params Key[] shortcuts)
        {
            var input = FormatInput([button], shortcuts, compact: false);
            ControllerBindingOverview.Add(new BigModeControllerBindingInfoViewModel(
                action, input.Length == 0 ? KeyboardBindingHelper.Format(Key.None) : input));
        }
    }
}
