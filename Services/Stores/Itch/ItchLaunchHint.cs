using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Retromind.Services.Stores.Itch;

// dash launch analysis describes files in an upload. It can rank a candidate after extraction,
// but it never authorizes paths or supplies command-line arguments.
internal sealed record ItchLaunchHint(string Path, string Flavor, long Size, bool Helper)
{
    internal bool IsSafe()
    {
        if (string.IsNullOrEmpty(Path) || Path.Length > 2048 || Path.IndexOfAny(['?', '#']) >= 0 || Size < 0 ||
            Flavor is not ("linux" or "windows" or "script" or "shell" or ItchPlatform.Browser))
            return false;
        try { return string.Join('/', ItchPackageExtractor.PathParts(Path)) == Path; }
        catch (ItchException) { return false; }
    }

    internal static ItchLaunchHint[]? Parse(JsonElement upload)
    {
        var targets = ItchJson.Field(upload, "launchTargets");
        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() > 128)
            return null;
        var hints = new List<ItchLaunchHint>();
        // Leave space for the package hash and length in the bounded package receipt.
        var remaining = 14 * 1024;
        foreach (var target in targets.EnumerateArray())
        {
            var hint = new ItchLaunchHint(ItchJson.Text(target, "path") ?? "", ItchJson.Text(target, "flavor") ?? "",
                ItchJson.Number(target, "size"), ItchJson.Text(target, "helper") is { Length: > 0 });
            if (!hint.IsSafe())
                continue;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(hint).Length + 1;
            if (bytes > remaining)
                continue;
            hints.Add(hint);
            remaining -= bytes;
        }
        return hints.Count == 0 ? null : hints.ToArray();
    }
}
