using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;

namespace Retromind.Services;

/// <summary>
/// Loads external .axaml theme files at runtime.
/// This enables user-created skins without recompiling the application.
/// </summary>
public static class ThemeLoader
{
    private sealed record CachedXaml(string Content, DateTime LastWriteTimeUtc);

    private const int MaxXamlCacheEntries = 40;
    internal const long MaxThemeXamlBytes = 1024 * 1024;

    private static readonly Dictionary<string, CachedXaml> XamlCache =
        new(FileSystemPathIdentity.Comparer);
    private static readonly Dictionary<string, LinkedListNode<string>> XamlCacheNodes =
        new(FileSystemPathIdentity.Comparer);
    private static readonly LinkedList<string> XamlLruList = new();
    private static readonly object XamlCacheLock = new();

    public static Theme LoadTheme(string filePath) => LoadThemeCore(filePath, showErrorView: true)!;

    internal static Theme? TryLoadTheme(string filePath) => LoadThemeCore(filePath, showErrorView: false);

    private static Theme? LoadThemeCore(string filePath, bool showErrorView)
    {
        if (!ThemePathResolver.TryResolveThemeFilePath(
                AppPaths.ThemesRoot,
                filePath,
                out var resolvedThemePath))
        {
            if (!showErrorView) return null;
            var errorView = CreateErrorView(Strings.Theme_Error_InvalidPath);
            return new Theme(errorView, new ThemeSounds(), AppPaths.DataRoot, primaryVideoEnabled: false, secondaryVideoEnabled: false);
        }

        filePath = resolvedThemePath;
        var themeDir = Path.GetDirectoryName(filePath);
        if (string.IsNullOrWhiteSpace(themeDir))
        {
            if (!showErrorView) return null;
            var errorView = CreateErrorView(string.Format(Strings.Theme_Error_FileNotFoundFormat, filePath));
            return new Theme(errorView, new ThemeSounds(), AppPaths.DataRoot, primaryVideoEnabled: false, secondaryVideoEnabled: false);
        }

        try
        {
            // At this point we have a valid theme file.
            // Store the base path on the view instance so multiple themes can coexist.
            
            var xamlContent = ReadXamlWithCache(filePath);

            // Parse the initial view instance for host usage.
            var view = AvaloniaRuntimeXamlLoader.Parse<Control>(xamlContent);
            if (view == null)
            {
                if (!showErrorView) return null;
                view = CreateErrorView(Strings.Theme_Error_LoadedNullOrInvalid);
            }
            ThemeProperties.SetThemeBasePath(view, themeDir);
            NormalizeThemeTypography(view, themeDir);

            var sounds = new ThemeSounds
            {
                Navigate = ThemeProperties.GetNavigateSound(view),
                Confirm = ThemeProperties.GetConfirmSound(view),
                Cancel = ThemeProperties.GetCancelSound(view)
            };
            
            var secondaryBackgroundVideoPath = ThemeProperties.GetSecondaryBackgroundVideoPath(view);
            
            var primaryEnabledRaw = ThemeProperties.GetPrimaryVideoEnabled(view);
            var secondaryEnabledRaw = ThemeProperties.GetSecondaryVideoEnabled(view);

            // Default behaviour if not specified:
            //  - Primary: enabled
            //  - Secondary: enabled when a background path is set, otherwise disabled
            var primaryEnabled = primaryEnabledRaw ?? true;
            var secondaryEnabled = secondaryEnabledRaw
                                   ?? (!string.IsNullOrWhiteSpace(secondaryBackgroundVideoPath));

            var videoSlotName = ThemeProperties.GetVideoSlotName(view);

            var themeName = ThemeProperties.GetName(view);
            var themeAuthor = ThemeProperties.GetAuthor(view);
            var themeVersion = ThemeProperties.GetVersion(view);
            var themeWebsiteUrl = ThemeProperties.GetWebsiteUrl(view);

            var attractEnabled = ThemeProperties.GetAttractModeEnabled(view);
            var attractIdleSeconds = ThemeProperties.GetAttractModeIdleSeconds(view);
            var attractSound = ThemeProperties.GetAttractModeSound(view);
            var supportsHome = ThemeProperties.GetSupportsHome(view);

            TimeSpan? attractInterval = null;
            if (attractEnabled && attractIdleSeconds > 0)
            {
                attractInterval = TimeSpan.FromSeconds(attractIdleSeconds);
            }

            // Factory that creates fresh view instances from the cached XAML string.
            // This is used for scenarios where the same theme needs to be instantiated
            // multiple times (e.g. system subthemes in BigMode).
            Control ViewFactory()
            {
                var fresh = AvaloniaRuntimeXamlLoader.Parse<Control>(xamlContent)
                            ?? CreateErrorView(Strings.Theme_Error_LoadedNullOrInvalid);
                ThemeProperties.SetThemeBasePath(fresh, themeDir);
                NormalizeThemeTypography(fresh, themeDir);
                return fresh;
            }
            
            return new Theme(
                view,
                sounds,
                themeDir,
                secondaryBackgroundVideoPath: secondaryBackgroundVideoPath,
                primaryVideoEnabled: primaryEnabled,
                secondaryVideoEnabled: secondaryEnabled,
                videoSlotName: videoSlotName,
                name: themeName,
                author: themeAuthor,
                version: themeVersion,
                websiteUrl: themeWebsiteUrl,
                attractModeEnabled: attractEnabled,
                attractModeIdleInterval: attractInterval,
                attractModeSoundPath: attractSound,
                supportsHome: supportsHome,
                viewFactory: ViewFactory,
                navigationPresentation: ThemeProperties.GetNavigationPresentation(view));
        }
        catch (Exception ex)
        {
            if (!showErrorView) return null;
            var errorView = CreateErrorView(string.Format(Strings.Theme_Error_LoadFailedFormat, ex.Message));
            return new Theme(errorView, new ThemeSounds(), AppPaths.DataRoot, primaryVideoEnabled: false,
                secondaryVideoEnabled: false);
        }
    }

    private static void NormalizeThemeTypography(Control view, string themeDir)
    {
        NormalizeFontSpec(view, ThemeProperties.GetTitleFontFamily(view), ThemeProperties.SetTitleFontFamily, themeDir);
        NormalizeFontSpec(view, ThemeProperties.GetBodyFontFamily(view), ThemeProperties.SetBodyFontFamily, themeDir);
        NormalizeFontSpec(view, ThemeProperties.GetCaptionFontFamily(view), ThemeProperties.SetCaptionFontFamily, themeDir);
        NormalizeFontSpec(view, ThemeProperties.GetMonoFontFamily(view), ThemeProperties.SetMonoFontFamily, themeDir);
    }

    private static void NormalizeFontSpec(
        Control view,
        string? spec,
        Action<AvaloniaObject, string?> setter,
        string themeDir)
    {
        if (string.IsNullOrWhiteSpace(spec))
            return;

        var hashIndex = spec.IndexOf('#', StringComparison.Ordinal);
        var pathPart = hashIndex >= 0 ? spec[..hashIndex] : spec;
        var familyPart = hashIndex >= 0 ? spec[hashIndex..] : string.Empty;

        if (!ThemeFontFamilyConverter.LooksLikeFontPath(pathPart))
            return;

        if (!ThemePathResolver.TryResolveThemeAssetPath(themeDir, pathPart, out var resolved))
        {
            setter(view, null);
            return;
        }

        setter(view, resolved + familyPart);
    }

    internal static string ReadXamlWithCache(string filePath)
    {
        var lastWriteUtc = File.GetLastWriteTimeUtc(filePath);

        lock (XamlCacheLock)
        {
            if (XamlCache.TryGetValue(filePath, out var cached) &&
                cached.LastWriteTimeUtc == lastWriteUtc)
            {
                TouchXamlCacheEntry(filePath);
                return cached.Content;
            }
        }

        string content;
        using (var stream = new FileStream(
                   filePath,
                   FileMode.Open,
                   FileAccess.Read,
                   FileShare.Read,
                   bufferSize: 4096,
                   FileOptions.SequentialScan))
        {
            if (stream.Length > MaxThemeXamlBytes)
            {
                var messageFormat = Strings.ResourceManager.GetString(
                                        "Theme_Error_FileTooLargeFormat",
                                        Strings.Culture)
                                    ?? "Theme AXAML exceeds the {0} KiB size limit.";
                throw new InvalidDataException(
                    string.Format(messageFormat, MaxThemeXamlBytes / 1024));
            }

            using var reader = new StreamReader(stream);
            content = reader.ReadToEnd();
        }

        lock (XamlCacheLock)
        {
            XamlCache[filePath] = new CachedXaml(content, lastWriteUtc);
            TouchXamlCacheEntry(filePath);
            TrimXamlCacheIfNeeded();
        }

        return content;
    }

    private static void TouchXamlCacheEntry(string key)
    {
        if (XamlCacheNodes.TryGetValue(key, out var node))
        {
            XamlLruList.Remove(node);
            XamlLruList.AddLast(node);
            return;
        }

        var newNode = XamlLruList.AddLast(key);
        XamlCacheNodes[key] = newNode;
    }

    private static void TrimXamlCacheIfNeeded()
    {
        while (XamlCache.Count > MaxXamlCacheEntries && XamlLruList.First != null)
        {
            var oldestNode = XamlLruList.First;
            var oldestKey = oldestNode!.Value;

            XamlLruList.RemoveFirst();
            XamlCacheNodes.Remove(oldestKey);
            XamlCache.Remove(oldestKey);
        }
    }

    private static Control CreateErrorView(string message)
    {
        var stackPanel = new StackPanel
        {
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Spacing = 20
        };

        stackPanel.Children.Add(new TextBlock
        {
            Text = message,
            FontSize = 20,
            Foreground = Brushes.Red,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MaxWidth = 800
        });

        var closeButton = new Button
        {
            Content = Strings.Button_Close,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            FontSize = 20,
            Padding = new Avalonia.Thickness(20, 10)
        };

        // This is used in BigMode: the host VM provides ForceExitCommand.
        closeButton.Bind(Button.CommandProperty, new Binding("ForceExitCommand"));

        stackPanel.Children.Add(closeButton);

        return stackPanel;
    }
}
