using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Services;

namespace Retromind.Helpers;

public sealed class SystemThemeOption
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
}

public static class SystemThemeDiscovery
{
    public const string DefaultThemeId = "Default";

    public static List<SystemThemeOption> GetAvailableSystemThemes()
    {
        var themesRoot = AppPaths.ThemesRoot;
        var ids = EnumerateIds(themesRoot, SystemResourceCatalog.DirectoryName, SystemResourceCatalog.FileName)
            .Concat(EnumerateIds(themesRoot, "System", "theme.axaml"))
            .Distinct(FileSystemPathIdentity.Comparer);

        var options = new List<SystemThemeOption>();
        foreach (var id in ids)
        {
            if (FileSystemPathIdentity.Equals(id, DefaultThemeId))
                continue;
            var resources = SystemResourceCatalog.Load(themesRoot, id);
            var legacy = resources == null ? ThemeLoader.TryLoadTheme(Path.Combine("System", id, "theme.axaml")) : null;
            options.Add(new SystemThemeOption { Id = id, DisplayName = resources?.Name ?? legacy?.Name ?? id });
        }

        options.Sort((first, second) =>
            StringComparer.CurrentCultureIgnoreCase.Compare(first.DisplayName, second.DisplayName));
        var defaultResources = SystemResourceCatalog.Load(themesRoot, DefaultThemeId);
        var defaultLegacy = defaultResources == null
            ? ThemeLoader.TryLoadTheme(Path.Combine("System", DefaultThemeId, "theme.axaml"))
            : null;
        options.Insert(0, new SystemThemeOption
        {
            Id = DefaultThemeId,
            DisplayName = defaultResources?.Name ?? defaultLegacy?.Name ?? DefaultThemeId
        });
        return options;
    }

    private static string[] EnumerateIds(string themesRoot, string parent, string file)
    {
        try
        {
            return Directory.GetDirectories(Path.Combine(themesRoot, parent))
                .Select(Path.GetFileName)
                .OfType<string>()
                .Where(id => SystemResourceCatalog.IsId(id) && ThemePathResolver.TryResolveThemeFilePath(
                    themesRoot, Path.Combine(parent, id, file), out _))
                .ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
