using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.ViewModels;

public partial class BigModeViewModel
{
    public bool AreControlHintsVisible => InputContext is BigModeInputContext.Library or BigModeInputContext.Home;
    public bool ShowSystemMenuHint => AreControlHintsVisible && SystemMenuHintText.Length > 0;
    public string SystemMenuButtonText => SystemMenuHintText.Length > 0 ? SystemMenuHintText : SystemMenuTitle;
    public bool ShowAchievementsHint => AreControlHintsVisible && CanOpenAchievementsOverlay && AchievementsOverlayHintText.Length > 0;
    public string LibraryMenuHintsText => JoinHints(ShowAchievementsHint ? AchievementsOverlayHintText : "",
        ShowSystemMenuHint ? SystemMenuHintText : "");

    private Key[] SelectKeys() =>
    [
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.Select, Key.Enter),
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.AlternateSelect, Key.Space)
    ];

    private Key[] DirectionKeys() =>
    [
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.NavigateUp, Key.Up),
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.NavigateDown, Key.Down),
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.NavigateLeft, Key.Left),
        KeyboardBindingHelper.Resolve(_settings.KeyboardBindings.NavigateRight, Key.Right)
    ];

    private string NavigationInput(IEnumerable<Key> keys) => JoinInput(
        [T("BigMode_ControllerNavigateInput", "D-pad / left stick"), FormatInput([], keys)]);

    private static bool IsAssigned(ControllerButton button) => button != ControllerButton.Unassigned && Enum.IsDefined(button);

    private static string FormatInput(ControllerButton button, string? key, Key fallback) =>
        FormatInput(button, KeyboardBindingHelper.Resolve(key, fallback));

    private static string FormatInput(ControllerButton button, params Key[] keys) => FormatInput([button], keys);

    private static string FormatInput(IEnumerable<ControllerButton> buttons, IEnumerable<Key> keys, bool compact = true) =>
        JoinInput(buttons.Where(IsAssigned).Select(button => compact
                ? ControllerButtonDisplayHelper.FormatCompact(button) : ControllerButtonDisplayHelper.Format(button))
            .Concat(keys.Where(key => key != Key.None).Select(KeyboardBindingHelper.Format)));

    private static string JoinInput(IEnumerable<string> inputs) =>
        string.Join(" / ", inputs.Where(input => input.Length != 0).Distinct(StringComparer.Ordinal));

    private static string JoinHints(params string[] hints) => string.Join("    ", hints.Where(hint => hint.Length != 0));

    private static string ActionHint(string input, string action) => input.Length == 0 ? "" : $"{input} · {action}";
    private static string ActionButtonText(string input, string action) => input.Length == 0 ? action : ActionHint(input, action);

    private string NavigateLabel => T("BigMode_ControllerNavigate", "Navigate");
    private string BackLabel => T("Settings_ControllerBack", "Back");
    private string CloseHintLabel => T("BigMode_ControlClose", "Close");

    private string PreviousPageHint => ActionHint(FormatInput(_settings.ControllerBindings.PreviousPage,
        _settings.KeyboardBindings.PreviousPage, Key.PageUp), T("Settings_ControllerPreviousPage", "Previous page"));

    private string NextPageHint => ActionHint(FormatInput(_settings.ControllerBindings.NextPage,
        _settings.KeyboardBindings.NextPage, Key.PageDown), T("Settings_ControllerNextPage", "Next page"));

    private void NotifyControlHintVisibilityChanged()
    {
        OnPropertyChanged(nameof(AreControlHintsVisible));
        OnPropertyChanged(nameof(ShowSystemMenuHint));
        NotifyAchievementsHintChanged();
    }

    private void NotifyAchievementsHintChanged()
    {
        OnPropertyChanged(nameof(ShowAchievementsHint));
        OnPropertyChanged(nameof(LibraryMenuHintsText));
    }

    internal void RefreshControlHints()
    {
        OnPropertyChanged(nameof(SystemMenuHintText));
        OnPropertyChanged(nameof(SystemMenuButtonText));
        OnPropertyChanged(nameof(AchievementsOverlayHintText));
        OnPropertyChanged(nameof(LibrarySelectionHintText));
        OnPropertyChanged(nameof(LibraryHomeHintText));
        OnPropertyChanged(nameof(HomeHintText));
        OnPropertyChanged(nameof(SystemMenuControlsText));
        OnPropertyChanged(nameof(AchievementsOverlayControlsText));
        OnPropertyChanged(nameof(AlphabetControlsText));
        NotifyControlHintVisibilityChanged();
        UpdateSearchControls();
        if (IsSystemMenuOpen) RebuildControllerBindingOverview();
    }
}
