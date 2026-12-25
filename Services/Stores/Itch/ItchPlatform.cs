using System;
using System.Collections.Generic;
using Retromind.Resources;

namespace Retromind.Services.Stores.Itch;

internal static class ItchPlatform
{
    internal const string Browser = "html";

    private static readonly string[] Platforms = ["linux", "windows", Browser];

    internal static IReadOnlyList<string> Values { get; } = Array.AsReadOnly(Platforms);
    internal static string[] Labels() => Array.ConvertAll(Platforms, Label);
    internal static int Index(string? platform) => Array.IndexOf(Platforms, platform);
    internal static string At(int index) => Platforms[index];

    internal static bool IsSupported(string? platform) => platform is "linux" or "windows" or Browser;

    internal static string Folder(string platform) => platform switch
    {
        "linux" => "Linux",
        Browser => "HTML5",
        _ => "Windows"
    };

    internal static string Label(string platform) => platform == Browser
        ? Strings.ResourceManager.GetString("Itch.Platform.Browser", Strings.Culture) ?? "HTML5 (browser)"
        : Folder(platform);
}
