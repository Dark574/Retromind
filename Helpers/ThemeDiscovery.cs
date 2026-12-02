using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Services;

namespace Retromind.Helpers;

public static class ThemeDiscovery
{
    public const string DefaultThemePath = "Default/theme.axaml";
    public const string RootFallbackThemePath = "Navigator/theme.axaml";
    private const string FormerGalleryThemePath = "Gallery/theme.axaml";

    internal static bool IsFormerGalleryAssignment(string? assignedPath, string themesRoot) =>
        FileSystemPathIdentity.Equals(assignedPath, FormerGalleryThemePath) ||
        FileSystemPathIdentity.Equals(assignedPath, Path.Combine(themesRoot, "Gallery", "theme.axaml"));

    internal static string? ResolveThemeSelection(IEnumerable<string> availableThemes, string? assignedPath)
    {
        string? Find(string? candidate) =>
            availableThemes.FirstOrDefault(path => FileSystemPathIdentity.Equals(path, candidate));

        var exact = Find(assignedPath);
        if (exact != null)
            return exact;

        var themesRoot = AppPaths.ThemesRoot;
        if (ThemePathResolver.TryResolveThemeFilePath(themesRoot, assignedPath, out var fullPath))
            exact = Find(Path.GetRelativePath(themesRoot, fullPath).Replace(Path.DirectorySeparatorChar, '/'));

        return exact
            ?? (IsFormerGalleryAssignment(assignedPath, themesRoot) ? Find(DefaultThemePath) : null)
            ?? Find(RootFallbackThemePath)
            ?? Find(DefaultThemePath);
    }

    public static IReadOnlyList<string> GetAvailableThemePaths()
    {
        try
        {
            if (!Directory.Exists(AppPaths.ThemesRoot))
                return [];

            return Directory.EnumerateDirectories(AppPaths.ThemesRoot)
                .Select(directory => new
                {
                    RelativePath = Path.Combine(Path.GetFileName(directory), "theme.axaml")
                })
                .Where(theme => ThemePathResolver.TryResolveThemeFilePath(
                    AppPaths.ThemesRoot,
                    theme.RelativePath,
                    out _))
                .Select(theme => theme.RelativePath.Replace(Path.DirectorySeparatorChar, '/'))
                .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }
        catch
        {
            // Best effort: unavailable theme folders must not prevent opening an editor.
            return [];
        }
    }
}
