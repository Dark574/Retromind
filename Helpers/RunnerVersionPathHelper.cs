using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Retromind.Models;

namespace Retromind.Helpers;

/// <summary>
/// Resolves and validates paths stored by Retromind runner definitions.
/// Free-form PROTONPATH/WINE environment overrides are intentionally outside
/// this contract because UMU also accepts aliases such as "GE-Proton".
/// </summary>
public static partial class RunnerVersionPathHelper
{
    public static string? ResolveExecutablePath(RunnerVersionKind kind, string? configuredPath)
    {
        var resolvedPath = ResolveConfiguredPath(configuredPath);
        if (resolvedPath == null)
            return null;

        if (File.Exists(resolvedPath))
            return kind == RunnerVersionKind.Wine ? resolvedPath : null;

        if (!Directory.Exists(resolvedPath))
            return null;

        if (kind == RunnerVersionKind.Wine)
        {
            var binWine = Path.Combine(resolvedPath, "bin", "wine");
            if (File.Exists(binWine))
                return binWine;

            var rootWine = Path.Combine(resolvedPath, "wine");
            return File.Exists(rootWine) ? rootWine : null;
        }

        var proton = Path.Combine(resolvedPath, "proton");
        var toolManifest = Path.Combine(resolvedPath, "toolmanifest.vdf");
        try
        {
            return IsExecutable(proton) && IsProtonManifest(toolManifest) &&
                   (HasWineRuntime(resolvedPath, "files") || HasWineRuntime(resolvedPath, "dist"))
                ? proton : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool HasWineRuntime(string runner, string layout)
    {
        var binaries = Path.Combine(runner, layout, "bin");
        return IsExecutable(Path.Combine(binaries, "wineserver")) &&
               (IsExecutable(Path.Combine(binaries, "wine")) || IsExecutable(Path.Combine(binaries, "wine64")));
    }

    private static bool IsExecutable(string path)
    {
        if (!File.Exists(path))
            return false;
        if (!OperatingSystem.IsLinux())
            return new FileInfo(path).Length > 0;
        if (!LinuxFileSystemHelper.IsRegularFile(path) || Access(path, 1) != 0)
            return false;
        using var file = OpenRunnerFile(path);
        Span<byte> header = stackalloc byte[4];
        var read = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        return read == header.Length && (header[..2].SequenceEqual("#!"u8) ||
            header.SequenceEqual("\u007fELF"u8));
    }

    private static FileStream OpenRunnerFile(string path)
    {
        if (!OperatingSystem.IsLinux())
            return File.OpenRead(path);
        var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        return LinuxFileSystemHelper.OpenRegularFile(target, FileMode.Open, FileAccess.Read,
            LinuxFileSystemHelper.ReadEntryIdentity(target));
    }

    private static bool IsProtonManifest(string path)
    {
        const int maximumLength = 64 * 1024;
        if (!File.Exists(path) || OperatingSystem.IsLinux() && !LinuxFileSystemHelper.IsRegularFile(path))
            return false;
        using var input = OpenRunnerFile(path);
        if (input.Length is 0 or > maximumLength)
            return false;
        using var reader = new StreamReader(input);
        var content = new char[maximumLength + 1];
        var count = reader.ReadBlock(content, 0, content.Length);
        if (count > maximumLength)
            return false;
        var manifest = ManifestBlock().Match(RemoveComments().Replace(new string(content, 0, count), ""));
        if (!manifest.Success)
            return false;
        var entries = ManifestEntry().Matches(manifest.Groups["body"].Value).ToArray();
        return entries.Count(entry => entry.Groups["key"].Value == "version") == 1 &&
               entries.Any(entry => entry.Groups["key"].Value == "version" &&
                   int.TryParse(entry.Groups["value"].Value, out var version) && version > 0) &&
               entries.Count(entry => entry.Groups["key"].Value == "commandline") == 1 &&
               entries.Any(entry => entry.Groups["key"].Value == "commandline" &&
                   entry.Groups["value"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                       is ["/proton" or "./proton" or "proton", "%verb%", ..]);
    }

    [GeneratedRegex(@"\A\s*""manifest""\s*\{(?<body>[^{}]*)\}\s*\z")]
    private static partial Regex ManifestBlock();

    [GeneratedRegex(@"(?m)^\s*""(?<key>[^""\r\n]+)""\s*""(?<value>[^""\r\n]*)""")]
    private static partial Regex ManifestEntry();

    [GeneratedRegex(@"(?m)^\s*//[^\r\n]*")]
    private static partial Regex RemoveComments();

    [LibraryImport("libc", EntryPoint = "access", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Access(string path, int mode);

    public static string? ResolveConfiguredPath(string? configuredPath)
    {
        var trimmedPath = configuredPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmedPath))
            return null;

        try
        {
            if (Path.IsPathRooted(trimmedPath))
                return Path.GetFullPath(trimmedPath);

            return AppPaths.TryResolveDataPathInsideRoot(trimmedPath, out var resolvedPath)
                ? resolvedPath
                : null;
        }
        catch
        {
            return null;
        }
    }
}
