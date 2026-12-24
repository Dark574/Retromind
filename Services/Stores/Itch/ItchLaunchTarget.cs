using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal enum ItchExecutableKind { Unknown, Elf, Windows, Script, Html }

internal sealed record ItchLaunchTarget(string Path, string Directory, string[] Arguments,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Browser = false)
{
    [JsonIgnore] internal ItchExecutableKind Kind { get; init; }
    [JsonIgnore] internal bool Executable { get; init; }
    [JsonIgnore] internal bool Helper { get; init; }
    [JsonIgnore] internal bool Blocked { get; init; }
    [JsonIgnore] internal bool Declared { get; init; }
    [JsonIgnore] internal bool InProviderAnalysis { get; init; }
    [JsonIgnore] internal string? ActionName { get; init; }
    [JsonIgnore] internal string? Wraps { get; init; }

    internal static IReadOnlyList<ItchLaunchTarget> Find(StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform,
        IReadOnlyList<ItchLaunchHint>? hints = null, CancellationToken cancellationToken = default, bool includeBrowser = false)
    {
        root.Verify();
        var browserOnly = platform == ItchPlatform.Browser;
        var (actions, restricted) = ItchLaunchManifest.Read(root, platform);
        if (includeBrowser && !browserOnly)
        {
            var browser = ItchLaunchManifest.Read(root, ItchPlatform.Browser);
            restricted.UnionWith(browser.Restricted.Where(IsHtmlPath));
            actions = [..actions, ..browser.Actions.Where(action => IsHtmlPath(action.Path) &&
                !actions.Any(existing => existing.Path == action.Path))];
        }
        actions = actions.Where(action => !restricted.Contains(action.Path)).ToArray();
        var declared = actions.Select(Inspect).Where(target => target != null).OfType<ItchLaunchTarget>().ToArray();
        var declaredPaths = declared.Select(target => target.Path).ToHashSet(StringComparer.Ordinal);
        var scanned = System.IO.Directory.EnumerateFiles(root.Path, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                MaxRecursionDepth = 32
            })
            .Select(path => System.IO.Path.GetRelativePath(root.Path, path))
            .Where(path => !path.StartsWith('.') && !restricted.Contains(path) && !declaredPaths.Contains(path))
            .Where(path => IsHtmlPath(path) ? browserOnly || includeBrowser :
                !browserOnly && (platform != "windows" || path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            .Select(path => new ItchLaunchTarget(path, System.IO.Path.GetDirectoryName(path) ?? "", []))
            .Select(Inspect).OfType<ItchLaunchTarget>();
        var candidates = declared.Concat(scanned).ToArray();

        var binaries = candidates.Where(target => target.Kind == ItchExecutableKind.Elf && target.Executable && !target.Helper)
            .Select(target => target.Path).ToHashSet(StringComparer.Ordinal);
        var toProbe = candidates.Where(target => target.Kind == ItchExecutableKind.Script && !target.Helper)
            .OrderBy(target => Depth(target.Path)).ThenBy(target => target.Path, StringComparer.Ordinal).Take(128);
        var wrapped = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var script in toProbe)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (ItchShellLaunchProbe.FindWrappedExecutable(root, script) is { } binary && binaries.Contains(binary))
                    wrapped[script.Path] = binary;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ItchException)
            {
                // The script remains a manual candidate when its behavior cannot be established.
            }
        }

        var wrappedPrograms = wrapped.Values.ToHashSet(StringComparer.Ordinal);
        return candidates.Select(target => target with { Wraps = wrapped.GetValueOrDefault(target.Path) })
            .OrderBy(target => target.Blocked).ThenBy(target => target.Helper)
            .ThenByDescending(target => target.Declared && target.ActionName == "play")
            .ThenByDescending(target => target.Declared)
            .ThenByDescending(target => target.Wraps != null)
            .ThenBy(target => wrappedPrograms.Contains(target.Path))
            .ThenByDescending(target => target.InProviderAnalysis)
            .ThenBy(target => target.Kind == ItchExecutableKind.Script)
            .ThenByDescending(target => target.Browser && IsIndex(target.Path))
            .ThenBy(target => Depth(target.Path))
            .ThenBy(target => target.Path, StringComparer.OrdinalIgnoreCase).ToArray();

        ItchLaunchTarget? Inspect(ItchLaunchTarget target)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var html = IsHtmlPath(target.Path);
            if (html && (!includeBrowser && !browserOnly || IsDocumentation(target.Path, target.ActionName)))
                return null;
            var kind = InspectFile(target with { Browser = html }, root, platform, out var size, out var executable, scanBrowser: true);
            if (kind == ItchExecutableKind.Unknown)
                return null;
            var blocked = IsExcluded(target.Path);
            // Match the declared type to the local file; metadata alone never makes a file executable.
            var hint = hints?.FirstOrDefault(candidate => candidate.Path == target.Path && (candidate.Size <= 0 || candidate.Size == size) &&
                (kind == ItchExecutableKind.Elf && candidate.Flavor == "linux" ||
                 kind == ItchExecutableKind.Windows && candidate.Flavor == "windows" ||
                 kind == ItchExecutableKind.Script && candidate.Flavor is "script" or "shell" ||
                 kind == ItchExecutableKind.Html && candidate.Flavor == ItchPlatform.Browser));
            return target with
            {
                Kind = kind, Browser = html, Executable = executable, Blocked = blocked, InProviderAnalysis = hint != null,
                Helper = blocked || hint?.Helper == true || IsHelper(target.Path, target.ActionName)
            };
        }
    }

    internal static ItchLaunchTarget? AutomaticChoice(IReadOnlyList<ItchLaunchTarget> targets)
    {
        var playable = targets.Where(target => !target.Helper).ToArray();
        var declared = playable.Where(target => target.Declared).ToArray();
        if (declared.Length != 0)
            return declared.Length == 1 ? declared[0] : null;
        var wrapped = playable.Where(target => target.Wraps != null).Select(target => target.Wraps).ToHashSet(StringComparer.Ordinal);
        playable = playable.Where(target => !wrapped.Contains(target.Path)).Take(2).ToArray();
        return playable.Length == 1 ? playable[0] : null;
    }

    private static bool IsHtmlPath(string path) =>
        System.IO.Path.GetExtension(path).Equals(".html", StringComparison.OrdinalIgnoreCase) ||
        System.IO.Path.GetExtension(path).Equals(".htm", StringComparison.OrdinalIgnoreCase);

    private static bool IsIndex(string path) =>
        System.IO.Path.GetFileNameWithoutExtension(path).Equals("index", StringComparison.OrdinalIgnoreCase);

    private static bool IsDocumentation(string path, string? action)
    {
        if (action is "manual" or "help" or "license" or "documentation" or "forums") return true;
        var parts = path.ToLowerInvariant().Split('/');
        return parts.SkipLast(1).Any(part => part is "doc" or "docs" or "documentation" or "help" or "manual" or "licenses") ||
            parts[^1].Split('-', '_', '.', ' ')[0] is "readme" or "manual" or "help" or "license" or "licence" or "changelog" or "credits";
    }

    private static bool LooksPlayableHtml(Stream file, bool declared)
    {
        const int inspectionBytes = 32 * 1024;
        var buffer = new byte[inspectionBytes];
        var text = Encoding.UTF8.GetString(buffer, 0, file.ReadAtLeast(buffer, inspectionBytes, throwOnEndOfStream: false));
        if (!(text.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("<html", StringComparison.OrdinalIgnoreCase) || text.TrimStart('\ufeff', ' ', '\r', '\n', '\t').StartsWith("<script", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (declared || IsInteractive(text)) return true;
        if (!file.CanSeek || file.Length <= inspectionBytes) return false;
        file.Position = Math.Max(inspectionBytes, file.Length - inspectionBytes);
        return IsInteractive(Encoding.UTF8.GetString(buffer, 0,
            file.ReadAtLeast(buffer, inspectionBytes, throwOnEndOfStream: false)));

        static bool IsInteractive(string html) => html.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
            html.Contains("<canvas", StringComparison.OrdinalIgnoreCase);
    }

    private static int Depth(string path) => path.Count(character => character == '/');

    private static bool IsExcluded(string path)
    {
        var name = System.IO.Path.GetFileName(path);
        return name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) ||
               name.StartsWith("setup", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("install.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsHelper(string path, string? action)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        var prefix = name.Split('-', '_', '.', ' ')[0];
        return action is "editor" or "manual" or "forums" ||
               prefix is "crashpad" or "crashreporter" or "crashhandler" or "updater" or "redist" or "vcredist" or "dxsetup" ||
               name.StartsWith("unitycrashhandler", StringComparison.Ordinal);
    }

    internal static bool IsSafe(ItchLaunchTarget target, StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform) =>
        !string.IsNullOrEmpty(target.Path) && !IsExcluded(target.Path) &&
        (!target.Browser || !IsDocumentation(target.Path, null)) &&
        InspectFile(target, root, platform, out _, out _) != ItchExecutableKind.Unknown;

    internal static ItchExecutableKind InspectFile(ItchLaunchTarget target, StoreDirectoryDeletionHelper.DirectoryIdentity root,
        string platform, out long size, out bool executableMode, bool requireExeExtension = true, bool scanBrowser = false)
    {
        size = 0;
        executableMode = false;
        try
        {
            if (target.Arguments == null || target.Arguments.Length > 40 ||
                target.Arguments.Any(arg => arg == null || arg.Length > 256 || arg.Any(char.IsControl) || arg.Contains('{') || arg.Contains('}')))
                return ItchExecutableKind.Unknown;
            static bool IsRelative(string path) => string.Join('/', ItchPackageExtractor.PathParts(path)) == path;
            if (string.IsNullOrEmpty(target.Path) || target.Directory == null || !IsRelative(target.Path) || target.Directory != "" && !IsRelative(target.Directory))
                return ItchExecutableKind.Unknown;
            var executable = System.IO.Path.Combine(root.Path, target.Path);
            var cwd = System.IO.Path.Combine(root.Path, target.Directory);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, System.IO.Path.GetDirectoryName(executable)!);
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, cwd);
            if (!System.IO.Directory.Exists(cwd))
                return ItchExecutableKind.Unknown;
            var parent = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(executable)!);
            var identity = StoreDirectoryDeletionHelper.ReadRegularChild(parent, executable, singleLink: true);
            if (identity == null)
                return ItchExecutableKind.Unknown;
            var name = System.IO.Path.GetFileName(executable);
            if (name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) || name.Contains(".so", StringComparison.OrdinalIgnoreCase))
                return ItchExecutableKind.Unknown;
            using var file = LinuxFileSystemHelper.OpenRegularFile(executable, FileMode.Open, FileAccess.Read, identity);
            size = file.Length;
            if (target.Browser)
                return target.Arguments.Length == 0 && IsHtmlPath(target.Path) && LooksPlayableHtml(file, target.Declared || !scanBrowser)
                    ? ItchExecutableKind.Html : ItchExecutableKind.Unknown;
            if (platform == "linux")
                executableMode = (File.GetUnixFileMode(file.SafeFileHandle) &
                    (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
            return InspectExecutable(file, file.Length, platform, name, requireExeExtension);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
        {
            return ItchExecutableKind.Unknown;
        }
    }

    internal static ItchExecutableKind InspectExecutable(Stream file, long length, string platform, string name, bool requireExeExtension = true)
    {
            Span<byte> header = stackalloc byte[64];
            var count = file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            if (platform == "linux")
            {
                if (count >= 2 && header[..2].SequenceEqual("#!"u8))
                    return ItchExecutableKind.Script;
                if (count >= 20 && header[0] == 0x7f && header.Slice(1, 3).SequenceEqual("ELF"u8) &&
                    header[5] == 1 && !header.Slice(8, 2).SequenceEqual("AI"u8) &&
                    BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) is 2 or 3 &&
                    BinaryPrimitives.ReadUInt16LittleEndian(header[18..]) is 3 or 62)
                    return ItchExecutableKind.Elf;
                return ItchExecutableKind.Unknown;
            }

            if (platform != "windows" || requireExeExtension && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                count < 64 || !header[..2].SequenceEqual("MZ"u8))
                return ItchExecutableKind.Unknown;
            var pe = BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
            if (pe < 64 || pe > length - 24)
                return ItchExecutableKind.Unknown;
            if (file.CanSeek)
                file.Position = pe;
            else
            {
                // A compressed entry is forward-only. Bound header inspection to avoid
                // expanding an installer merely to discover its executable type.
                if (pe > 1024 * 1024) return ItchExecutableKind.Unknown;
                var remaining = (int)pe - count;
                Span<byte> skip = stackalloc byte[4096];
                while (remaining > 0)
                {
                    var read = Math.Min(remaining, skip.Length);
                    file.ReadExactly(skip[..read]);
                    remaining -= read;
                }
            }
            file.ReadExactly(header[..24]);
            return header[..4].SequenceEqual("PE\0\0"u8) && BinaryPrimitives.ReadUInt16LittleEndian(header[4..]) is 0x14c or 0x8664 &&
                   (BinaryPrimitives.ReadUInt16LittleEndian(header[22..]) & 0x2000) == 0 ? ItchExecutableKind.Windows : ItchExecutableKind.Unknown;
    }
}
