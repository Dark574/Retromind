using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Media;
using Retromind.Helpers;

namespace Retromind.Services;

internal sealed record SystemResources(
    string Name, SystemSceneSize Surface, SystemSceneRect Screen, Stretch VideoStretch,
    Color Accent, Color Ambient, IReadOnlyList<SystemHardwareImage> Hardware,
    string? Logo = null, string? Background = null, string? Description = null,
    IReadOnlyList<SystemFrameLayer>? Frame = null)
{
    internal static SystemResources Default { get; } = new(
        string.Empty, new(1440, 810), new(0, 0, 1440, 810), Stretch.UniformToFill,
        Color.Parse("#91D8CF"), Color.Parse("#254D57"), []);
}

internal sealed record SystemSceneSize(int Width, int Height);
internal sealed record SystemSceneRect(int X, int Y, int Width, int Height, int Radius = 0);
internal sealed record SystemHardwareImage(string Path, SystemSceneRect Bounds, bool InFrontOfScreen);
internal sealed record SystemFrameLayer(SystemSceneRect Bounds, Color? Fill, Color? Stroke, int StrokeThickness);

internal static class SystemResourceCatalog
{
    internal const string DirectoryName = "SystemResources";
    internal const string FileName = "system.json";
    private const int MaxDefinitionBytes = 32 * 1024;
    private const int MaxAxis = 4096;
    private const int MaxLayers = 12;

    private sealed record Definition(
        int Version, string? Name, SystemSceneSize? Surface, SystemSceneRect? Screen,
        string? VideoStretch, string? Accent, string? Ambient, Layer?[]? Hardware,
        string? Logo, string? Background, string? Description, string? LegacyLayoutSha256, FrameLayer?[]? Frame);

    private sealed record Layer(string? Path, SystemSceneRect? Bounds, bool InFrontOfScreen);
    private sealed record FrameLayer(SystemSceneRect? Bounds, string? Fill, string? Stroke, int StrokeThickness);

    internal static bool IsId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id is not "." and not ".." &&
        id.IndexOfAny(['/', '\\', '\0', ':']) < 0 && !Path.IsPathRooted(id);

    internal static SystemResources? Load(string themesRoot, string id)
    {
        if (!IsId(id) || !ThemePathResolver.TryResolveThemeFilePath(
                themesRoot, Path.Combine(DirectoryName, id, FileName), out var file))
            return null;

        var resourceRoot = Path.GetDirectoryName(file)!;
        var legacyRoot = Path.Combine(themesRoot, "System", id);
        try
        {
            // Reading up to one byte beyond the limit also handles files modified during the read.
            using var stream = File.OpenRead(file);
            if (stream.Length is <= 0 or > MaxDefinitionBytes)
                return null;
            var bytes = new byte[MaxDefinitionBytes + 1];
            var count = stream.ReadAtLeast(bytes, bytes.Length, false);
            if (count > MaxDefinitionBytes)
                return null;
            var definition = JsonSerializer.Deserialize<Definition>(bytes.AsSpan(0, count));
            var stockFormats = StockThemeArtwork.GetSystemFormats(id, definition?.LegacyLayoutSha256);
            if (definition is not { Version: 1, Surface: { } surface, Screen: { } screen } ||
                surface.Width is <= 0 or > MaxAxis || surface.Height is <= 0 or > MaxAxis ||
                !Fits(screen, surface) ||
                !Enum.TryParse<Stretch>(definition.VideoStretch, out var stretch) ||
                stretch is not (Stretch.Uniform or Stretch.UniformToFill or Stretch.Fill) ||
                !Color.TryParse(definition.Accent, out var accent) ||
                !Color.TryParse(definition.Ambient, out var ambient) ||
                (definition.Hardware?.Length ?? 0) + (definition.Frame?.Length ?? 0) > MaxLayers ||
                IsCustomizedLayout(themesRoot, id, definition.LegacyLayoutSha256, stockFormats))
                return null;

            var hardware = new List<SystemHardwareImage>();
            foreach (var layer in definition.Hardware ?? [])
            {
                if (layer is not { Bounds: { } bounds } || !Fits(bounds, surface))
                    return null;

                var path = ResolveAsset(layer.Path, resourceRoot, themesRoot, legacyRoot) ??
                           ResolveAsset(stockFormats?.OtherImageFormat(layer.Path), resourceRoot, themesRoot, legacyRoot);
                if (path == null)
                    return null;
                hardware.Add(new(path, bounds, layer.InFrontOfScreen));
            }

            var frame = new List<SystemFrameLayer>();
            foreach (var layer in definition.Frame ?? [])
            {
                if (layer is not { Bounds: { } bounds } || !Fits(bounds, surface) ||
                    !TryParseOptionalColor(layer.Fill, out var fill) ||
                    !TryParseOptionalColor(layer.Stroke, out var stroke) ||
                    (fill is null && stroke is null) ||
                    layer.StrokeThickness < 0 || layer.StrokeThickness > Math.Min(bounds.Width, bounds.Height) / 2 ||
                    (stroke is null) != (layer.StrokeThickness == 0))
                    return null;
                frame.Add(new(bounds, fill, stroke, layer.StrokeThickness));
            }

            return new(definition.Name ?? id, surface, screen, stretch, accent, ambient, hardware,
                ResolveAsset(definition.Logo, resourceRoot, themesRoot, legacyRoot),
                ResolveAsset(definition.Background, resourceRoot, themesRoot, legacyRoot),
                definition.Description, frame);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool TryParseOptionalColor(string? value, out Color? color)
    {
        color = null;
        if (value is null)
            return true;
        if (!Color.TryParse(value, out var parsed))
            return false;
        color = parsed;
        return true;
    }

    private static bool Fits(SystemSceneRect bounds, SystemSceneSize surface) =>
        bounds.X >= 0 && bounds.Y >= 0 &&
        bounds.Width > 0 && bounds.Width <= surface.Width - bounds.X &&
        bounds.Height > 0 && bounds.Height <= surface.Height - bounds.Y &&
        bounds.Radius >= 0 && bounds.Radius <= Math.Min(bounds.Width, bounds.Height) / 2;

    private static string? ResolveAsset(string? path, string resourceRoot, string themesRoot, string legacyRoot)
    {
        if (ThemePathResolver.TryResolveThemeAssetPath(resourceRoot, path, out var resolved))
            return resolved;

        // Shipped layouts can reuse images from their own legacy system folder. Check
        // the complete path from ThemesRoot as well, including the legacy parent.
        return ThemePathResolver.TryResolveThemeAssetPath(legacyRoot, path, out resolved) &&
               ThemePathResolver.TryResolveThemeFilePath(themesRoot, resolved, out _)
            ? resolved : null;
    }

    private static bool IsCustomizedLayout(string themesRoot, string id, string? expectedHash,
        StockThemeArtwork.SystemFormats? stockFormats)
    {
        if (string.IsNullOrEmpty(expectedHash) || !ThemePathResolver.TryResolveThemeFilePath(
                themesRoot, Path.Combine("System", id, "theme.axaml"), out var path))
            return false;

        using var stream = File.OpenRead(path);
        if (stream.Length > ThemeLoader.MaxThemeXamlBytes)
            return true;

        var actualHash = Convert.ToHexString(SHA256.HashData(stream));
        return !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase) &&
               stockFormats?.MatchesLayout(actualHash) != true;
    }
}
