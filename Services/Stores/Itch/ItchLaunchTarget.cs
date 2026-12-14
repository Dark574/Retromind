using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchLaunchTarget(string Path, string Directory, string[] Arguments)
{
    internal static IReadOnlyList<ItchLaunchTarget> Find(StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform)
    {
        root.Verify();
        var actions = ReadActions(root, platform).ToArray();
        if (actions.Length > 0)
            return actions;

        return System.IO.Directory.EnumerateFiles(root.Path, "*", SearchOption.AllDirectories)
            .Select(path => System.IO.Path.GetRelativePath(root.Path, path))
            .Where(path => !path.StartsWith(".", StringComparison.Ordinal))
            .Where(path => platform != "windows" || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Select(path => new ItchLaunchTarget(path, System.IO.Path.GetDirectoryName(path) ?? "", []))
            .Where(target => IsSafe(target, root, platform))
            .OrderBy(target => target.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static bool IsSafe(ItchLaunchTarget target, StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform)
    {
        try
        {
            if (target.Arguments == null || target.Arguments.Length > 40 ||
                target.Arguments.Any(arg => arg == null || arg.Length > 256 || arg.Any(char.IsControl) ||
                                            arg.Contains('{') || arg.Contains('}')))
                return false;
            static bool IsRelative(string path) => string.Join('/', ItchPackageExtractor.PathParts(path)) == path;
            if (!IsRelative(target.Path) || target.Directory != "" && !IsRelative(target.Directory))
                return false;
            var executable = System.IO.Path.Combine(root.Path, target.Path);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, System.IO.Path.GetDirectoryName(executable)!);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, System.IO.Path.Combine(root.Path, target.Directory));
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(executable)!);
            var identity = StoreDirectoryDeletionHelper.ReadRegularChild(parent, executable, singleLink: true);
            if (identity == null)
                return false;
            var name = System.IO.Path.GetFileName(executable);
            if (name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".so", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("install.exe", StringComparison.OrdinalIgnoreCase))
                return false;
            using var file = LinuxFileSystemHelper.OpenRegularFile(executable, FileMode.Open, FileAccess.Read, identity);
            Span<byte> header = stackalloc byte[64];
            var count = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (platform == "linux")
                return count >= 2 && header[..2].SequenceEqual("#!"u8) ||
                       count >= 20 && header[0] == 0x7f && header.Slice(1, 3).SequenceEqual("ELF"u8) &&
                       header[5] == 1 && !header.Slice(8, 2).SequenceEqual("AI"u8) &&
                       BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) is 3 or 62;

            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || count < 64 || !header[..2].SequenceEqual("MZ"u8))
                return false;
            var pe = BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
            if (pe < 64 || pe > file.Length - 24)
                return false;
            file.Position = pe;
            file.ReadExactly(header[..24]);
            return header[..4].SequenceEqual("PE\0\0"u8) &&
                   BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) is 0x14c or 0x8664 &&
                   (BinaryPrimitives.ReadUInt16LittleEndian(header[22..]) & 0x2000) == 0;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or ItchException)
        {
            return false;
        }
    }

    // The local path, platform and argument-array subset of itch manifests. It never grants
    // credentials to the program. Other action types are left to itch.io.
    private static IEnumerable<ItchLaunchTarget> ReadActions(StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform)
    {
        var path = System.IO.Path.Combine(root.Path, ".itch.toml");
        var identity = StoreDirectoryDeletionHelper.ReadRegularChild(root, path, singleLink: true);
        if (identity == null)
            yield break;
        using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, identity);
        if (file.Length > 65536)
            yield break;
        using var input = new StreamReader(file);
        foreach (var section in input.ReadToEnd().Split("[[actions]]", StringSplitOptions.None).Skip(1))
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            using var lines = new StringReader(section);
            while (lines.ReadLine() is { } line)
            {
                line = line.Trim();
                if (line.StartsWith('['))
                    break;
                var equals = line.IndexOf('=');
                if (equals > 0)
                    fields.TryAdd(line[..equals].Trim(), line[(equals + 1)..].Trim());
            }

            var target = ParseAction(fields, platform);
            if (target != null && IsSafe(target, root, platform))
                yield return target;
        }
    }

    private static ItchLaunchTarget? ParseAction(IReadOnlyDictionary<string, string> fields, string platform)
    {
        if (!fields.TryGetValue("path", out var path) || fields.ContainsKey("scope") || fields.GetValueOrDefault("sandbox") == "true")
            return null;
        try
        {
            if (fields.TryGetValue("platform", out var system) && JsonSerializer.Deserialize<string>(system) != platform)
                return null;
            var executable = JsonSerializer.Deserialize<string>(path);
            if (string.IsNullOrEmpty(executable))
                return null;
            var arguments = fields.TryGetValue("args", out var args)
                ? JsonSerializer.Deserialize<string[]>(args, new JsonSerializerOptions { AllowTrailingCommas = true })
                : [];
            return arguments == null ? null : new ItchLaunchTarget(
                string.Join('/', ItchPackageExtractor.PathParts(executable)), "", arguments);
        }
        catch (Exception ex) when (ex is JsonException or ItchException)
        {
            return null;
        }
    }
}
