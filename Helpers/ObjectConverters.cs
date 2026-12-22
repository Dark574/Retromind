using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.BigMode;
using Retromind.Services.Stores.Itch;

namespace Retromind.Helpers;

/// <summary>
/// Generic object/value converters used in XAML bindings.
/// These are intentionally small and reusable across themes.
/// </summary>
public static class ObjectConverters
{
    /// <summary>
    /// Returns true if the input value is not null.
    /// Useful for IsVisible bindings with nullable properties (e.g. dates, years).
    /// </summary>
    public static readonly IValueConverter IsNotNull =
        new FuncValueConverter<object?, bool>(value => value is not null);

    /// <summary>
    /// Returns true if the input value is null.
    /// </summary>
    public static readonly IValueConverter IsNull =
        new FuncValueConverter<object?, bool>(value => value is null);

    /// <summary>
    /// Returns the second binding's value only when the first binding is true.
    /// Otherwise returns null, e.g. to clear image buffers while artwork is hidden.
    /// </summary>
    public static readonly IMultiValueConverter WhenTrue =
        new FuncMultiValueConverter<object?, object?>(values =>
        {
            var entries = values?.Select(UnwrapValue).ToArray() ?? Array.Empty<object?>();
            return entries.Length >= 2 && entries[0] is true ? entries[1] : null;
        });

    /// <summary>Compares a bound media tile with the current item, including search projections.</summary>
    public static readonly IMultiValueConverter MediaTileIsCurrent =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            using var entries = values.GetEnumerator();
            return entries.MoveNext() && UnwrapValue(entries.Current) is MediaItem tile &&
                   entries.MoveNext() && UnwrapValue(entries.Current) is MediaItem current &&
                   AreSameItem(tile, current);
        });

    public static readonly IMultiValueConverter NavigationTileIsCurrent =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            using var entries = values.GetEnumerator();
            return entries.MoveNext() && UnwrapValue(entries.Current) is BigModeNavigationEntry tile &&
                   entries.MoveNext() && UnwrapValue(entries.Current) is BigModeNavigationEntry current &&
                   tile.Key == current.Key;
        });

    public static readonly IMultiValueConverter FirstNonBlankPath =
        new FuncMultiValueConverter<object?, string?>(values =>
        {
            foreach (var value in values)
                if (UnwrapValue(value) is string path && !string.IsNullOrWhiteSpace(path))
                    return path;
            return null;
        });

    /// <summary>Returns the first input only when no higher-priority artwork path is available.</summary>
    public static readonly IMultiValueConverter FallbackArtworkPath =
        new FuncMultiValueConverter<object?, string?>(values =>
        {
            using var paths = values.GetEnumerator();
            if (!paths.MoveNext() || UnwrapValue(paths.Current) is not string fallback)
                return null;
            while (paths.MoveNext())
                if (UnwrapValue(paths.Current) is string path && !string.IsNullOrWhiteSpace(path))
                    return null;
            return fallback;
        });

    /// <summary>
    /// Returns whether the current media item belongs to a transient multi-selection.
    /// Bindings order: current item, selection state, selection version.
    /// </summary>
    public static readonly IMultiValueConverter MultiSelectionContains =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            var entries = values?.Select(UnwrapValue).ToArray() ?? Array.Empty<object?>();
            return entries.Length >= 2 &&
                   entries[0] is MediaItem item &&
                   entries[1] is MediaMultiSelectionState selection &&
                   selection.Contains(item);
        });

    /// <summary>
    /// Returns a cover glow shadow for selected items.
    /// Bindings order: IsSelected, SelectedGlowOpacity, SelectedGlowRadius, AccentColor.
    /// </summary>
    public static readonly IMultiValueConverter SelectedCoverGlow =
        new FuncMultiValueConverter<object?, BoxShadows?>(values =>
        {
            var entries = values?.Select(UnwrapValue).ToArray() ?? Array.Empty<object?>();
            if (entries.Length == 0 || entries[0] is not bool isSelected || !isSelected)
                return null;

            var strength = Math.Clamp(ToDouble(entries, 1, 0.35), 0.0, 1.0);
            if (strength <= 0.0001)
                return null;

            var radius = Math.Clamp(ToDouble(entries, 2, 26.0), 0.0, 120.0);
            var accent = ToColor(entries, 3, Color.Parse("#4BA3FF"));

            var blueAlpha = (byte)Math.Clamp(Math.Round(180 + (75 * strength)), 0, 255);
            var darkAlpha = (byte)Math.Clamp(Math.Round(120 + (56 * strength)), 0, 255);

            var innerBlur = Math.Max(1.0, radius);
            var innerSpread = Math.Max(0.0, radius * 0.31);
            var outerBlur = Math.Max(2.0, radius * 2.75);
            var outerSpread = Math.Max(0.0, radius * 0.92);

            var blueColor = Color.FromArgb(blueAlpha, accent.R, accent.G, accent.B);
            var darkColor = Color.FromArgb(darkAlpha, 0, 0, 0);

            var shadow = string.Create(CultureInfo.InvariantCulture,
                $"0 0 {innerBlur:0.##} {innerSpread:0.##} {blueColor}, 0 0 {outerBlur:0.##} {outerSpread:0.##} {darkColor}");

            return BoxShadows.Parse(shadow);
        });

    /// <summary>Returns true when the item's store reports an available update.</summary>
    public static readonly IValueConverter StoreUpdateBadgeVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.HasAnyUpdateAvailable(item) ||
                   EpicMediaItemStateHelper.HasUpdateAvailable(item) ||
                   item != null && ItchUpdateTarget.Capture(item) != null &&
                   !CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields) &&
                   item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreUpdateAvailable) == "true";
        });

    public static readonly IValueConverter StoreUpdateBadgeTooltip =
        new FuncValueConverter<MediaItem?, string>(item =>
            item != null && ItchUpdateTarget.Capture(item) != null && item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreItchArchivedUpdate) == "true"
                ? Strings.ResourceManager.GetString("Itch.Update.ArchivedAvailable", Strings.Culture) ?? "Update in archive, ready to install"
                : item != null && ItchUpdateTarget.Capture(item) != null
                    ? Strings.ResourceManager.GetString("Itch.Update.DownloadRequired", Strings.Culture) ?? "Update available, download required"
                    : Strings.ResourceManager.GetString("Store.Update.BadgeTooltip", Strings.Culture) ?? "Game update available");

    public static readonly IMultiValueConverter GogInstallationReadyBadgeVisible =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            var inputs = values.Take(2).Select(UnwrapValue).ToArray();
            return inputs is [MediaItem item, IReadOnlySet<(string, string?)> pending] &&
                   GogMediaItemStateHelper.TryGetGameId(item) is { } gameId &&
                   (pending.Contains((item.Id, gameId)) || pending.Contains((item.Id, null)));
        });

    /// <summary>
    /// Returns true for games with an available install or replacement action.
    /// </summary>
    public static readonly IValueConverter StoreInstallMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.CanInstallWithRetromind(item) ||
                   EpicMediaItemStateHelper.CanInstallWithRetromind(item) ||
                   Retromind.ViewModels.DesktopItchWorkflow.ShouldOfferInstall(item) ||
                   Retromind.ViewModels.DesktopItchWorkflow.CanReplace(item);
        });

    public static readonly IValueConverter ItchUninstallMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(Retromind.ViewModels.DesktopItchWorkflow.HasUninstallAction);

    public static readonly IValueConverter StoreInstallMenuTitle =
        new FuncValueConverter<MediaItem?, string>(item => Retromind.ViewModels.DesktopItchWorkflow.CanReplace(item)
            ? DownloadStrings.ItchReplace : Strings.Button_Install);

    public static readonly IValueConverter StoreMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            if (item == null)
                return false;

            var providerId = StoreProviderBadgeHelper.GetProviderId(item);
            return providerId == null ||
                   string.Equals(providerId, StoreProviderBadgeHelper.GogProviderId, StringComparison.Ordinal) ||
                   string.Equals(providerId, StoreProviderBadgeHelper.EpicProviderId, StringComparison.Ordinal) ||
                   string.Equals(providerId, StoreProviderBadgeHelper.ItchProviderId, StringComparison.Ordinal);
        });

    public static readonly IValueConverter StoreLinkItchMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
            item != null && StoreProviderBadgeHelper.GetProviderId(item) == null);

    public static readonly IValueConverter StoreSwitchToItchMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
            StoreProviderBadgeHelper.GetProviderId(item) is StoreProviderBadgeHelper.GogProviderId or StoreProviderBadgeHelper.EpicProviderId);

    public static readonly IValueConverter StoreLinkGogMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
            item != null && StoreProviderBadgeHelper.GetProviderId(item) == null);

    public static readonly IValueConverter StoreSwitchToGogMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
            StoreProviderBadgeHelper.GetProviderId(item) is StoreProviderBadgeHelper.EpicProviderId or StoreProviderBadgeHelper.ItchProviderId);

    public static readonly IValueConverter StoreLinkEpicMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            if (item == null)
                return false;

            var providerId = StoreProviderBadgeHelper.GetProviderId(item);
            return providerId == null ||
                   (string.Equals(
                        providerId,
                        StoreProviderBadgeHelper.EpicProviderId,
                        StringComparison.Ordinal) &&
                    !StoreGameIdentityHelper.HasStoredIdentity(item));
        });

    public static readonly IValueConverter StoreSwitchToEpicMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
            StoreProviderBadgeHelper.GetProviderId(item) is StoreProviderBadgeHelper.GogProviderId or StoreProviderBadgeHelper.ItchProviderId);

    public static readonly IValueConverter StoreLinkChangeSeparatorVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            var providerId = StoreProviderBadgeHelper.GetProviderId(item);
            return StoreGameIdentityHelper.HasStoredIdentity(item) &&
                   (string.Equals(
                        providerId,
                        StoreProviderBadgeHelper.GogProviderId,
                        StringComparison.Ordinal) ||
                    string.Equals(
                        providerId,
                        StoreProviderBadgeHelper.EpicProviderId,
                        StringComparison.Ordinal));
        });

    /// <summary>
    /// Returns true when store badges are enabled and the media item can be
    /// associated with one of the supported stores.
    /// Bindings order: current media item, global show-store-badges setting.
    /// </summary>
    public static readonly IMultiValueConverter StoreBadgeVisible =
        new FuncMultiValueConverter<object?, bool>(values =>
        {
            var entries = values?.Select(UnwrapValue).ToArray() ?? Array.Empty<object?>();

            return entries.Length >= 2 &&
                entries[0] is string { Length: > 0 } &&
                entries[1] is true;
        });

    public static readonly IValueConverter StoreBadgeText =
        new FuncValueConverter<string?, string?>(
            StoreProviderBadgeHelper.GetBadgeText);

    public static readonly IValueConverter StoreBadgeToolTip =
        new FuncValueConverter<string?, string?>(
            StoreProviderBadgeHelper.GetToolTip);

    /// <summary>
    /// Returns true only for installed GOG-linked media items.
    /// Used to show/hide context-menu actions that require an existing installation.
    /// </summary>
    public static readonly IValueConverter GogInstalledMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.IsInstalled(item) &&
                   GogMediaItemStateHelper.IsRetromindManagedInstallation(item);
        });

    /// <summary>
    /// Returns true for installed GOG items whose update state does not already
    /// contain an available main-game or DLC update.
    /// </summary>
    public static readonly IValueConverter GogUpdateCheckMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.IsInstalled(item) &&
                   !GogMediaItemStateHelper.HasAnyUpdateAvailable(item);
        });

    /// <summary>
    /// Returns true only for installed GOG-linked media items.
    /// Used to show/hide the "Uninstall" context-menu entry.
    /// </summary>
    public static readonly IValueConverter GogUninstallMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.CanUninstall(item);
        });
    
    /// <summary>
    /// Returns true for installed GOG-linked media items that have an available update.
    /// Used to show/hide dedicated GOG update actions in context menus.
    /// </summary>
    public static readonly IValueConverter GogUpdateMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return GogMediaItemStateHelper.HasUpdateAvailable(item);
        });

    public static readonly IValueConverter EpicInstalledMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(EpicMediaItemStateHelper.IsRetromindManagedInstallation);

    public static readonly IValueConverter EpicUninstallMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(EpicMediaItemStateHelper.CanUninstall);

    public static readonly IValueConverter EpicUpdateCheckMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(item =>
        {
            return EpicMediaItemStateHelper.CanCheckUpdates(item) &&
                   !EpicMediaItemStateHelper.HasUpdateAvailable(item);
        });

    public static readonly IValueConverter EpicUpdateMenuVisible =
        new FuncValueConverter<MediaItem?, bool>(EpicMediaItemStateHelper.HasUpdateAvailable);


    private static bool AreSameItem(object? current, object? selected)
    {
        if (ReferenceEquals(current, selected))
            return true;

        if (current is MediaItem currentItem && selected is MediaItem selectedItem)
            return string.Equals(currentItem.Id, selectedItem.Id, StringComparison.Ordinal);

        return false;
    }

    private static object? UnwrapValue(object? value)
    {
        if (value == null)
            return null;

        var extracted = BindingNotification.ExtractValue(value);
        return ReferenceEquals(extracted, AvaloniaProperty.UnsetValue) ? null : extracted;
    }

    private static double ToDouble(IReadOnlyList<object?> values, int index, double fallback)
    {
        if (index < 0 || index >= values.Count)
            return fallback;

        return values[index] switch
        {
            double d => d,
            float f => f,
            int i => i,
            long l => l,
            decimal m => (double)m,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => fallback
        };
    }

    private static Color ToColor(IReadOnlyList<object?> values, int index, Color fallback)
    {
        if (index < 0 || index >= values.Count)
            return fallback;

        var value = values[index];
        if (value is Color c)
            return c;

        if (value is string s && !string.IsNullOrWhiteSpace(s))
            return Color.TryParse(s, out var parsed) ? parsed : fallback;

        return fallback;
    }

}
