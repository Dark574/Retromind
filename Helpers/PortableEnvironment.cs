using System;
using System.IO;
using Retromind.Models;

namespace Retromind.Helpers;

public static class PortableEnvironment
{
    internal static string? GetPortableCacheRoot(bool enabled)
    {
        if (!enabled || !IsRunningFromAppImage())
            return null;

        return !string.IsNullOrWhiteSpace(AppPaths.DataRoot)
            ? Path.Combine(AppPaths.DataRoot, "Home", ".cache")
            : null;
    }

    internal static void ApplyPortableXdgPaths(AppSettings settings)
    {
        // AppImage-specific behavior: only apply if running from an AppImage.
        if (!IsRunningFromAppImage() || !settings.UsePortableHomeInAppImage)
            return;

        var dataRoot = AppPaths.DataRoot;
        if (string.IsNullOrWhiteSpace(dataRoot))
            return;

        var homeRoot = Path.Combine(dataRoot, "Home");
        var xdgConfig = Path.Combine(homeRoot, ".config");
        var xdgData = Path.Combine(homeRoot, ".local", "share");
        var xdgCache = Path.Combine(homeRoot, ".cache");
        var xdgState = Path.Combine(homeRoot, ".local", "state");
        var dotnetHome = Path.Combine(homeRoot, ".dotnet");

        CreateDirectorySafe(xdgConfig);
        CreateDirectorySafe(xdgData);
        CreateDirectorySafe(xdgCache);
        CreateDirectorySafe(xdgState);
        CreateDirectorySafe(dotnetHome);

        if (settings.ForcePortableHomeInAppImage)
        {
            SetAlways("HOME", homeRoot);
            SetAlways("XDG_CONFIG_HOME", xdgConfig);
            SetAlways("XDG_DATA_HOME", xdgData);
            SetAlways("XDG_CACHE_HOME", xdgCache);
            SetAlways("XDG_STATE_HOME", xdgState);
            SetAlways("DOTNET_CLI_HOME", dotnetHome);
        }
        else
        {
            SetIfMissing("HOME", homeRoot);
            SetIfMissing("XDG_CONFIG_HOME", xdgConfig);
            SetIfMissing("XDG_DATA_HOME", xdgData);
            SetIfMissing("XDG_CACHE_HOME", xdgCache);
            SetIfMissing("XDG_STATE_HOME", xdgState);
            SetIfMissing("DOTNET_CLI_HOME", dotnetHome);
        }
    }

    private static bool IsRunningFromAppImage()
    {
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        var appDir = Environment.GetEnvironmentVariable("APPDIR");
        return !string.IsNullOrWhiteSpace(appImage) || !string.IsNullOrWhiteSpace(appDir);
    }

    private static void SetIfMissing(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            return;

        var existing = Environment.GetEnvironmentVariable(key);
        if (!string.IsNullOrWhiteSpace(existing))
            return;

        Environment.SetEnvironmentVariable(key, value);
    }

    private static void SetAlways(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            return;

        Environment.SetEnvironmentVariable(key, value);
    }

    private static void CreateDirectorySafe(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path))
                Directory.CreateDirectory(path);
        }
        catch
        {
            // Best-effort: never block startup if the path can't be created.
        }
    }
}
