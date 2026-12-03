using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal static partial class GogWindowsShortcutPolicy
{
    private const string WineMenuBuilderOverride = "winemenubuilder.exe=d";

    internal static void ApplyInstallerEnvironment(
        ProcessStartInfo startInfo,
        bool createDesktopShortcut,
        bool createStartMenuShortcuts)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        // Heroic also disables Wine's menu builder while running GOG setup.
        if (createDesktopShortcut || createStartMenuShortcuts)
            return;

        startInfo.Environment.TryGetValue("WINEDLLOVERRIDES", out var existing);
        if (existing?.Contains("winemenubuilder", StringComparison.OrdinalIgnoreCase) == true)
            return;

        startInfo.Environment["WINEDLLOVERRIDES"] = string.IsNullOrWhiteSpace(existing)
            ? WineMenuBuilderOverride
            : existing.TrimEnd(';') + ";" + WineMenuBuilderOverride;
    }

    internal sealed record ExportRoot(string Path, bool Recursive, StoreDirectoryDeletionHelper.DirectoryIdentity Anchor,
        HashSet<string> ExistingPaths, HashSet<LinuxFileSystemHelper.EntryIdentity> ExistingEntries);

    internal static IReadOnlyList<ExportRoot> CaptureExports(string prefix, bool createDesktopShortcut,
        bool createStartMenuShortcuts, IDictionary<string, string?> processEnvironment)
    {
        var roots = new List<ExportRoot>();
        if (!createDesktopShortcut)
        {
            var users = Path.Combine(prefix, "drive_c", "users");
            try
            {
                if (Directory.Exists(users) && !StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(users))
                {
                    foreach (var user in Directory.EnumerateDirectories(users))
                        Capture(Path.Combine(user, "Desktop"), recursive: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (!createStartMenuShortcuts)
        {
            var data = GetEnvironmentValue(processEnvironment, "XDG_DATA_HOME");
            var home = GetEnvironmentValue(processEnvironment, "HOME");
            if (string.IsNullOrWhiteSpace(data) && !string.IsNullOrWhiteSpace(home))
                data = Path.Combine(home, ".local", "share");
            if (!string.IsNullOrWhiteSpace(data) && Path.IsPathFullyQualified(data))
                Capture(Path.Combine(data, "applications", "wine"), recursive: true);
        }
        return roots;

        void Capture(string path, bool recursive)
        {
            try
            {
                if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path))
                    return;
                var existing = path;
                while (!Directory.Exists(existing))
                    existing = Path.GetDirectoryName(existing) ?? throw new IOException("No stable shortcut directory.");
                var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(existing);
                var paths = new HashSet<string>(StringComparer.Ordinal);
                var entries = new HashSet<LinuxFileSystemHelper.EntryIdentity>();
                foreach (var (file, entry) in EnumerateExports(path, recursive, anchor))
                {
                    paths.Add(file);
                    entries.Add(entry);
                }
                roots.Add(new(path, recursive, anchor, paths, entries));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static int RemoveUnwantedExports(IReadOnlyList<ExportRoot> before, string prefix, string installPath, string winePath)
    {
        var removed = 0;
        foreach (var root in before)
        {
            try
            {
                foreach (var (path, entry) in EnumerateExports(root.Path, root.Recursive, root.Anchor))
                {
                    if (root.ExistingPaths.Contains(path) || before.Any(item => item.ExistingEntries.Contains(entry)) || !entry.IsRegularFile)
                        continue;
                    var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
                    if (!IsUnchangedRegularFile(path, entry) || new FileInfo(path).Length > 64 * 1024 ||
                        !TargetsInstalledExecutable(File.ReadAllLines(path), prefix, installPath, winePath))
                        continue;
                    root.Anchor.Verify();
                    directory.Verify();
                    if (!IsUnchangedRegularFile(path, entry))
                        continue;
                    LinuxFileSystemHelper.Unlink(path);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Ambiguous or unreadable exports stay in place.
            }
        }
        return removed;
    }

    private static IEnumerable<(string Path, LinuxFileSystemHelper.EntryIdentity Identity)> EnumerateExports(
        string path, bool recursive, StoreDirectoryDeletionHelper.DirectoryIdentity anchor)
    {
        if (!Directory.Exists(path))
            yield break;
        anchor.Verify();
        StoreDirectoryDeletionHelper.RequireNoMountedEntries(path, includeRoot: anchor.Path != path);
        var pending = new Stack<string>();
        pending.Push(path);
        while (pending.TryPop(out var directory))
        {
            var identity = StoreDirectoryDeletionHelper.CaptureDirectory(directory);
            if (identity.Entry.MountId != anchor.Entry.MountId)
                throw new IOException("The Wine export directory crossed a mount boundary.");
            foreach (var child in Directory.EnumerateFileSystemEntries(directory))
            {
                identity.Verify();
                if (LinuxFileSystemHelper.ReadEntryIdentity(child) is not { } entry || entry.MountId != anchor.Entry.MountId)
                    throw new IOException("A Wine export entry changed.");
                if (entry.IsDirectory && recursive)
                    pending.Push(child);
                else if (Path.GetExtension(child) == ".desktop")
                    yield return (child, entry);
            }
        }
    }

    [GeneratedRegex("^Exec=env \"WINEPREFIX=([^\"]+)\" +(?:\"([^\"]+)\"|([^ \"\t]+)) +(?:\"([^\"]+)\"|([^ \"\t]+))(?: +.*)?$")]
    private static partial Regex DirectWineExport();

    private static bool TargetsInstalledExecutable(IEnumerable<string> lines, string prefix, string installPath, string winePath)
    {
        var commands = lines.Where(line => line.StartsWith("Exec=", StringComparison.Ordinal)).Take(2).ToArray();
        if (commands.Length != 1)
            return false;
        var match = DirectWineExport().Match(commands[0]);
        if (!match.Success || match.Groups[1].Value != prefix)
            return false;
        var wine = match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
        if (wine != "wine" && wine != winePath)
            return false;
        var executable = match.Groups[4].Success ? match.Groups[4].Value : match.Groups[5].Value;
        if (executable.StartsWith("Z:", StringComparison.OrdinalIgnoreCase) &&
            new DirectoryInfo(Path.Combine(prefix, "dosdevices", "z:")).LinkTarget == "/")
        {
            executable = "/" + executable[2..].Replace('\\', '/').TrimStart('/');
            while (executable.Contains("//", StringComparison.Ordinal)) executable = executable.Replace("//", "/", StringComparison.Ordinal);
        }
        return Path.IsPathFullyQualified(executable) && executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
               Path.GetFullPath(executable) == executable && StoreMutationSafety.Contains(installPath, executable) &&
               !StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(executable) &&
               LinuxFileSystemHelper.ReadEntryIdentity(executable) is { IsRegularFile: true };
    }

    private static bool IsUnchangedRegularFile(string path, LinuxFileSystemHelper.EntryIdentity expected) =>
        !StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path) &&
        LinuxFileSystemHelper.ReadEntryIdentity(path, out var links) == expected && links == 1;

    private static string? GetEnvironmentValue(
        IDictionary<string, string?>? processEnvironment,
        string name)
    {
        if (processEnvironment?.TryGetValue(name, out var value) == true &&
            !string.IsNullOrWhiteSpace(value))
        {
            return value;
        }

        return Environment.GetEnvironmentVariable(name);
    }
}
