using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogDetectedLaunchInfo(
    string ExecutablePath,
    string? LaunchArguments,
    string? WorkingDirectory,
    string InstallRoot);

internal sealed record GogLocalLaunchMetadata(
    GogDetectedLaunchInfo? Product, GogDetectedLaunchInfo? Legacy, bool HasConflictingMetadata);

/// <summary>
/// Resolves an installed GOG game's launch configuration from installer metadata,
/// account play tasks, or conservative filesystem heuristics.
/// </summary>
public sealed class GogLaunchDetectionService
{
    internal GogLocalLaunchMetadata DetectFromLocalMetadata(
        string selectedInstallPath,
        string storeGameId,
        GogInstallPlatform platform)
    {
        if (string.IsNullOrWhiteSpace(selectedInstallPath) || !Directory.Exists(selectedInstallPath))
            return new(null, null, false);

        var candidates = new List<GogDetectedLaunchInfo>();
        var legacyCandidates = new List<GogDetectedLaunchInfo>();
        var hasForeignMetadata = false;

        foreach (var infoFile in EnumerateFilesSafe(selectedInstallPath, "goggame-*.info"))
        {
            if (IsInsideInstallerStaging(infoFile))
                continue;
            var fileId = Path.GetFileNameWithoutExtension(infoFile)["goggame-".Length..];
            var namedId = fileId.Length > 0 && fileId.All(char.IsAsciiDigit) ? fileId : null;
            var parsed = TryParseLaunchInfoFromGogInfoFile(infoFile, platform);
            var productId = parsed?.GameId ?? parsed?.RootGameId ?? namedId;
            // A DLC can name the base game as rootGameId while its own gameId differs.
            if (productId != null && productId != storeGameId ||
                parsed?.RootGameId is { } rootId && rootId != storeGameId ||
                namedId != null && namedId != storeGameId)
            {
                hasForeignMetadata = true;
                continue;
            }
            if (parsed?.LaunchInfo is { } info)
                (productId == null ? legacyCandidates : candidates).Add(info);
            else if (parsed?.Ambiguous == true)
                hasForeignMetadata = true;
        }

        var matching = candidates.Distinct().Take(2).ToArray();
        var legacy = legacyCandidates.Distinct().Take(2).ToArray();
        var conflicts = hasForeignMetadata || matching.Length > 1 || legacy.Length > 1;
        return new(matching.Length == 1 ? matching[0] : null,
            !conflicts && legacy.Length == 1 ? legacy[0] : null, conflicts);
    }

    internal GogDetectedLaunchInfo? DetectFromPlayTasks(
        string installRoot,
        GogInstallPlatform platform,
        IReadOnlyList<GogPlayTaskInfo> playTasks,
        bool allowPathFallback = true)
        => DetectFromPlayTasks(installRoot, platform, playTasks, allowPathFallback, out _);

    internal static GogDetectedLaunchInfo? DetectFromPlayTasks(
        string installRoot, GogInstallPlatform platform, IReadOnlyList<GogPlayTaskInfo> playTasks,
        bool allowPathFallback, out bool ambiguous)
    {
        ambiguous = false;
        if (string.IsNullOrWhiteSpace(installRoot) || !Directory.Exists(installRoot) || playTasks.Count == 0)
            return null;

        var primary = new List<GogDetectedLaunchInfo>();
        var other = new List<GogDetectedLaunchInfo>();
        foreach (var task in playTasks)
        {
            if (string.IsNullOrWhiteSpace(task.Path))
                continue;

            var executablePath = ResolveExecutablePath(installRoot, task.Path, platform, allowPathFallback);
            if (string.IsNullOrWhiteSpace(executablePath) || IsInsideInstallerStaging(executablePath) ||
                !File.Exists(executablePath))
                continue;

            if (platform == GogInstallPlatform.Windows &&
                !executablePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var workingDirectory = ResolveWorkingDirectory(installRoot, task.WorkingDirectory)
                                   ?? Path.GetDirectoryName(executablePath);
            (task.IsPrimary ? primary : other).Add(new GogDetectedLaunchInfo(
                executablePath,
                task.Arguments,
                workingDirectory,
                installRoot));
        }

        var matches = (primary.Count == 0 ? other : primary).Distinct().Take(2).ToArray();
        ambiguous = matches.Length > 1;
        return matches.Length == 1 ? matches[0] : null;
    }

    internal GogDetectedLaunchInfo? DetectFromFilesystem(
        string? title,
        string installRoot,
        GogInstallPlatform platform)
    {
        if (string.IsNullOrWhiteSpace(installRoot) || !Directory.Exists(installRoot))
            return null;

        return platform == GogInstallPlatform.Windows
            ? DetectWindowsLaunchByFilesystem(title, installRoot)
            : DetectLinuxLaunchByFilesystem(title, installRoot);
    }

    internal GogDetectedLaunchInfo PreferLinuxStartScript(
        GogDetectedLaunchInfo launchInfo,
        string selectedInstallPath)
    {
        if (string.IsNullOrWhiteSpace(selectedInstallPath) || !Directory.Exists(selectedInstallPath))
            return launchInfo;

        var directCandidates = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(launchInfo.InstallRoot))
            directCandidates.Add(Path.Combine(launchInfo.InstallRoot, "start.sh"));
        directCandidates.Add(Path.Combine(selectedInstallPath, "start.sh"));

        var preferred = directCandidates
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.Ordinal)
            .FirstOrDefault(path => File.Exists(path) && !IsInsideInstallerStaging(path));

        if (string.IsNullOrWhiteSpace(preferred))
        {
            var scripts = EnumerateFilesSafe(selectedInstallPath, "start.sh")
                .Where(path => File.Exists(path) && !IsInsideInstallerStaging(path)).Take(2).ToArray();
            if (scripts.Length == 1)
                preferred = scripts[0];
        }

        if (string.IsNullOrWhiteSpace(preferred) || FileSystemPathIdentity.Equals(preferred, launchInfo.ExecutablePath))
            return launchInfo;

        return new GogDetectedLaunchInfo(
            preferred,
            null,
            Path.GetDirectoryName(preferred),
            selectedInstallPath);
    }

    private static GogDetectedLaunchInfo? DetectLinuxLaunchByFilesystem(string? title, string installRoot)
    {
        var startScript = Path.Combine(installRoot, "start.sh");
        if (!File.Exists(startScript))
        {
            var scripts = EnumerateFilesSafe(installRoot, "start.sh")
                .Where(path => !IsInsideInstallerStaging(path)).Take(2).ToArray();
            if (scripts.Length > 1)
                return null;
            startScript = scripts.SingleOrDefault();
        }
        if (!string.IsNullOrWhiteSpace(startScript))
        {
            return new GogDetectedLaunchInfo(
                startScript,
                null,
                Path.GetDirectoryName(startScript),
                installRoot);
        }

        var candidates = new List<string>();
        foreach (var pattern in new[] { "*.sh", "*.x86_64", "*.x86", "*.AppImage" })
        {
            candidates.AddRange(
                EnumerateFilesSafe(installRoot, pattern)
                    .Where(path => File.Exists(path) && !IsInsideInstallerStaging(path)));
        }

        var normalizedTitle = NormalizeForComparison(title);
        var best = SelectUniqueBest(candidates, path => ScoreLinuxExecutable(path, normalizedTitle));

        return string.IsNullOrWhiteSpace(best)
            ? null
            : new GogDetectedLaunchInfo(best, null, Path.GetDirectoryName(best), installRoot);
    }

    private static GogDetectedLaunchInfo? DetectWindowsLaunchByFilesystem(string? title, string installRoot)
    {
        var normalizedTitle = NormalizeForComparison(title);
        var best = SelectUniqueBest(EnumerateFilesSafe(installRoot, "*.exe")
            .Where(File.Exists)
            .Where(path => !IsInsideInstallerStaging(path)), path => ScoreWindowsExecutable(path, normalizedTitle));

        return string.IsNullOrWhiteSpace(best)
            ? null
            : new GogDetectedLaunchInfo(best, null, Path.GetDirectoryName(best), installRoot);
    }

    private static string? SelectUniqueBest(IEnumerable<string> paths, Func<string, int> score)
    {
        var ranked = paths.Distinct(FileSystemPathIdentity.Comparer)
            .Select(path => (Path: path, Score: score(path)))
            .Where(entry => entry.Score > int.MinValue)
            .OrderByDescending(entry => entry.Score)
            .Take(2).ToArray();
        return ranked.Length == 0 || ranked.Length == 2 && ranked[0].Score == ranked[1].Score
            ? null : ranked[0].Path;
    }

    private static int ScoreWindowsExecutable(string path, string normalizedTitle)
    {
        var fileName = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains("unins", StringComparison.Ordinal) ||
            fileName.Contains("uninstall", StringComparison.Ordinal) ||
            fileName.Contains("setup", StringComparison.Ordinal) ||
            fileName.Contains("install", StringComparison.Ordinal) ||
            fileName.Contains("vcredist", StringComparison.Ordinal) ||
            fileName.Contains("dxsetup", StringComparison.Ordinal))
        {
            return int.MinValue;
        }

        var score = 0;
        var normalizedFileName = NormalizeForComparison(fileName);
        if (!string.IsNullOrWhiteSpace(normalizedTitle) &&
            normalizedFileName.Contains(normalizedTitle, StringComparison.Ordinal))
        {
            score += 8;
        }

        var normalizedPath = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).ToLowerInvariant();
        if (normalizedPath.Contains($"{Path.DirectorySeparatorChar}game{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            score += 3;
        if (normalizedPath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            score += 2;
        if (fileName.Contains("launcher", StringComparison.Ordinal))
            score += 1;
        if (normalizedPath.Contains("support", StringComparison.Ordinal) ||
            normalizedPath.Contains("redist", StringComparison.Ordinal) ||
            normalizedPath.Contains("directx", StringComparison.Ordinal))
        {
            score -= 10;
        }

        return score;
    }

    private static int ScoreLinuxExecutable(string path, string normalizedTitle)
    {
        var fileName = Path.GetFileName(path).ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(fileName) ||
            fileName.Contains("uninstall", StringComparison.Ordinal) ||
            fileName.Contains("installer", StringComparison.Ordinal))
        {
            return int.MinValue;
        }

        var score = fileName.Equals("start.sh", StringComparison.Ordinal) ? 8 : 0;
        var normalizedFileName = NormalizeForComparison(Path.GetFileNameWithoutExtension(fileName));
        if (!string.IsNullOrWhiteSpace(normalizedTitle) &&
            normalizedFileName.Contains(normalizedTitle, StringComparison.Ordinal))
        {
            score += 6;
        }

        var normalizedPath = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar).ToLowerInvariant();
        if (normalizedPath.Contains($"{Path.DirectorySeparatorChar}game{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            score += 2;
        if (normalizedPath.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            score += 1;

        return score;
    }

    private static (string? GameId, string? RootGameId, GogDetectedLaunchInfo? LaunchInfo, bool Ambiguous)? TryParseLaunchInfoFromGogInfoFile(
        string infoFilePath,
        GogInstallPlatform platform)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(infoFilePath));
            var root = json.RootElement;
            var gameId = GetJsonString(root, "gameId");
            var rootGameId = GetJsonString(root, "rootGameId");
            if (!root.TryGetProperty("playTasks", out var playTasks) || playTasks.ValueKind != JsonValueKind.Array)
                return (gameId, rootGameId, null, false);

            var infoFolder = Directory.GetParent(infoFilePath)?.FullName;
            if (string.IsNullOrWhiteSpace(infoFolder))
                return null;

            var installRoot = infoFolder;
            if (string.Equals(Path.GetFileName(installRoot), "game", StringComparison.OrdinalIgnoreCase))
                installRoot = Directory.GetParent(installRoot)?.FullName ?? installRoot;

            var launchInfo = DetectFromPlayTasks(installRoot, platform, GogPlayTaskParser.Parse(playTasks),
                allowPathFallback: platform == GogInstallPlatform.Linux, out var ambiguous);
            return (gameId, rootGameId, launchInfo, ambiguous);
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveExecutablePath(
        string installRoot,
        string relativeExecutable,
        GogInstallPlatform platform,
        bool allowPathFallback)
    {
        if (string.IsNullOrWhiteSpace(relativeExecutable))
            return null;

        var normalizedRelative = relativeExecutable
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        if (LooksLikeWindowsAbsolutePath(relativeExecutable))
        {
            normalizedRelative = relativeExecutable[2..]
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else if (Path.IsPathRooted(normalizedRelative))
        {
            return TryResolvePathInsideRoot(installRoot, normalizedRelative, expectDirectory: false);
        }

        normalizedRelative = normalizedRelative.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var direct = TryCombineInsideRoot(installRoot, normalizedRelative);
        if (direct == null)
            return null;

        var resolvedDirect = ResolveRelativePathCaseInsensitive(
            installRoot,
            normalizedRelative,
            expectDirectory: false);
        if (!string.IsNullOrWhiteSpace(resolvedDirect))
            return resolvedDirect;
        if (!allowPathFallback)
            return null;

        if (platform == GogInstallPlatform.Linux)
        {
            var relativeBelowGame = Path.Combine("game", normalizedRelative);
            return ResolveRelativePathCaseInsensitive(installRoot, relativeBelowGame, expectDirectory: false)
                   ?? TryCombineInsideRoot(installRoot, relativeBelowGame);
        }

        var fileName = Path.GetFileName(normalizedRelative);
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            var byFileName = EnumerateFilesSafe(installRoot, fileName)
                .OrderByDescending(candidate =>
                    string.Equals(
                        NormalizeRelativePathForComparison(Path.GetRelativePath(installRoot, candidate)),
                        NormalizeRelativePathForComparison(normalizedRelative),
                        StringComparison.OrdinalIgnoreCase))
                .ThenBy(candidate => candidate.Length)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(byFileName))
                return byFileName;
        }

        return direct;
    }

    private static string? ResolveWorkingDirectory(string installRoot, string? relativeWorkingDirectory)
    {
        if (string.IsNullOrWhiteSpace(relativeWorkingDirectory))
            return null;

        var normalized = relativeWorkingDirectory
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

        if (LooksLikeWindowsAbsolutePath(relativeWorkingDirectory))
        {
            normalized = relativeWorkingDirectory[2..]
                .Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar)
                .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        else if (Path.IsPathRooted(normalized))
        {
            return TryResolvePathInsideRoot(installRoot, normalized, expectDirectory: true);
        }

        normalized = normalized.TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return ResolveRelativePathCaseInsensitive(installRoot, normalized, expectDirectory: true)
               ?? TryCombineInsideRoot(installRoot, normalized);
    }

    private static string? ResolveRelativePathCaseInsensitive(
        string root,
        string relativePath,
        bool expectDirectory)
    {
        try
        {
            var expectedPath = TryCombineInsideRoot(root, relativePath);
            if (expectedPath == null)
                return null;

            if (expectDirectory ? Directory.Exists(expectedPath) : File.Exists(expectedPath))
                return expectedPath;

            var fullRoot = Path.GetFullPath(root);
            var current = fullRoot;
            var segments = Path.GetRelativePath(fullRoot, expectedPath)
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                if (!Directory.Exists(current))
                    return null;

                var match = Directory.EnumerateFileSystemEntries(current)
                    .FirstOrDefault(entry =>
                        string.Equals(Path.GetFileName(entry), segment, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(match))
                    return null;

                current = match;
            }

            return expectDirectory
                ? Directory.Exists(current) ? current : null
                : File.Exists(current) ? current : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryResolvePathInsideRoot(string root, string candidatePath, bool expectDirectory)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var fullCandidate = Path.GetFullPath(candidatePath);
            if (!IsSubPathOfOrEqual(fullCandidate, fullRoot))
                return null;

            return expectDirectory
                ? Directory.Exists(fullCandidate) ? fullCandidate : null
                : File.Exists(fullCandidate) ? fullCandidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryCombineInsideRoot(string root, string relativePath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(root);
            var fullCandidate = Path.GetFullPath(Path.Combine(fullRoot, relativePath));
            return IsSubPathOfOrEqual(fullCandidate, fullRoot) ? fullCandidate : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSubPathOfOrEqual(string path, string potentialParentPath)
    {
        if (FileSystemPathIdentity.Equals(path, potentialParentPath))
            return true;

        var parentWithSeparator = Path.EndsInDirectorySeparator(potentialParentPath)
            ? potentialParentPath
            : potentialParentPath + Path.DirectorySeparatorChar;
        return path.StartsWith(parentWithSeparator, FileSystemPathIdentity.Comparison);
    }

    private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern)
    {
        try
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                MatchCasing = MatchCasing.CaseInsensitive,
                AttributesToSkip = 0
            };
            return Directory.EnumerateFiles(root, pattern, options).ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsInsideInstallerStaging(string path)
        => path.IndexOf(".retromind-gog-installers", FileSystemPathIdentity.Comparison) >= 0;

    private static string NormalizeForComparison(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var chars = value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray();
        return chars.Length == 0 ? string.Empty : new string(chars);
    }

    private static string NormalizeRelativePathForComparison(string path)
        => path
            .Replace('\\', '/')
            .Replace(Path.DirectorySeparatorChar, '/')
            .TrimStart('/');

    private static bool LooksLikeWindowsAbsolutePath(string path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.Length >= 3 &&
           char.IsLetter(path[0]) &&
           path[1] == ':' &&
           (path[2] == '\\' || path[2] == '/');

    private static string? GetJsonString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
            return null;

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }
}
