using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services;
using Retromind.Services.Stores;

namespace Retromind.Helpers;

public static class AppPaths
{
    private const string ThemeManifestFileName = ".retromind-theme.json";
    private const int DefaultThemeContentManifestVersion = 2;
    // Stock single-file Default from 0.2.4-alpha, including portable copies
    // whose manifest is missing or still uses file metadata.
    private const string PreviousDefaultThemeHash =
        "E284D171B54DF3BA692F237CFC208DE767F4E1C651B51D927F7F14D982AB7517";

    private const string SystemHostManifest = ".retromind-system-host.sha256";
    // Exact contents of the previously shipped root layouts. Legacy subthemes
    // are independent and can contain user edits even when this file is stock.
    private static readonly HashSet<string> LegacySystemHostHashes = new(StringComparer.OrdinalIgnoreCase)
    {
        "519104c38c7f6f374c142c50113355d62e980e9e6a2babf010d71008761b9994",
        "8b52ac673a0028b126575ad9fc1ed331f312e83f1153598fba2c2ce87b9feea2",
        "7583996ddcf0c7f16d14278342b6ab962013496e23370d76f503485288ea59bf",
        "199a4f6083231ce28c9f121160e09811772031c0c54bab855ad224b422220f00",
        "9b50b6f3edcedcc2c77be7a1c2ccd10d9808a655141e80626f9b68588a03de22",
        "e6a0ea422a74760dfb19699a41511ed55ec7af793552d89af7a0171fd11f2a09",
        "49cbcbcfa4816ede469e4d3da5c53a73d4e1a7f66cec4243e6860b32475dca4c",
        "f941e47cde2e90cd2a217461b524675c4db0063db1f5b7423263c6a3e2247933",
        "a9e8a3e4b5232e697e45261aa436ca64c325fc1d6208dd62c3cea2b2bb6e552b",
        "73c2d1863eb3117ccb9125b047144547ae8f520c4f389a70a3df8b981399b271",
        "053eea631c6c442109e0e71a6747196703ea68edd0c48d6dff65e6c1977fa34c",
        "ed9e6618020198fe5648cd4897bc71ec77f3e797e094bab190e457a4af03f19c"
    };

    private sealed class ThemeManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string? SourceHash { get; set; }
        public string? InstalledHash { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? InstalledContentHash { get; set; }
        public DateTime InstalledUtc { get; set; }
    }

    /// <summary>
    /// Writable "portable" root for app data (Library, JSON files, etc.).
    /// - AppImage: directory containing the AppImage file (ENV: APPIMAGE)
    /// - Standard checkout outputs: a separate development profile
    /// - Other builds: AppContext.BaseDirectory
    /// </summary>
    public static string DataRoot
    {
        get
        {
            var appImagePath = Environment.GetEnvironmentVariable("APPIMAGE");
            if (!string.IsNullOrWhiteSpace(appImagePath))
            {
                var dir = Path.GetDirectoryName(appImagePath);
                if (!string.IsNullOrWhiteSpace(dir))
                    return dir;
            }

            return DevelopmentDataRoot.Value ?? AppContext.BaseDirectory;
        }
    }

    private static readonly Lazy<string?> DevelopmentDataRoot = new(() => FindDevelopmentDataRoot(AppContext.BaseDirectory));

    internal static string? FindDevelopmentDataRoot(string applicationDirectory)
    {
        var projectOutput = new DirectoryInfo(applicationDirectory).Parent;
        var category = projectOutput?.Parent;
        var artifacts = category?.Parent;
        var work = artifacts?.Parent;
        var checkout = work?.Parent;
        if (projectOutput?.Name != "Retromind" || category?.Name is not ("bin" or "publish") ||
            artifacts?.Name != "dotnet" || work?.Name != ".build-work" || checkout == null ||
            !File.Exists(Path.Combine(checkout.FullName, "Retromind.csproj")))
            return null;

        return Path.Combine(checkout.FullName, ".retromind-dev");
    }

    public static string LibraryRoot => Path.Combine(DataRoot, "Library");
    
    // Themes live in the portable data root so users can edit them next to the AppImage.
    public static string ThemesRoot => Path.Combine(DataRoot, "Themes");
    
    // --- path helpers for portable storage ---

    /// <summary>
    /// Ensures Themes exist in DataRoot (portable).
    /// Copies missing shipped Themes from AppContext.BaseDirectory.
    /// Also restores missing theme directories (directories containing theme.axaml)
    /// from shipped content.
    /// Updates shipped themes only if they remain unmodified locally.
    /// </summary>
    public static void EnsurePortableThemes()
    {
        try
        {
            var themes = StoreDirectoryDeletionHelper.PrepareDirectory(ThemesRoot);

            // Copy defaults shipped with the app (build output).
            var shippedThemesRoot = Path.Combine(AppContext.BaseDirectory, "Themes");
            if (!Directory.Exists(shippedThemesRoot))
                return;

            foreach (var entry in Directory.EnumerateFileSystemEntries(shippedThemesRoot))
            {
                var name = Path.GetFileName(entry);
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var target = Path.Combine(ThemesRoot, name);

                if (Directory.Exists(entry))
                {
                    if (name == "System")
                        EnsurePortableSystemHost(entry, target);
                    else if (name == "Default")
                        EnsurePortableDefaultTheme(entry, target);
                    else if (name != SystemResourceCatalog.DirectoryName || !Directory.Exists(target))
                        EnsurePortableThemeDirectory(entry, target);
                }
                else if (File.Exists(entry))
                {
                    if (StoreDirectoryDeletionHelper.ReadRegularChild(themes, target) != null)
                        continue;

                    File.Copy(entry, target, overwrite: false);
                }
            }

            EnsureShippedThemeDirectories(shippedThemesRoot);
            EnsureShippedSystemResources(shippedThemesRoot);
        }
        catch
        {
            // best-effort; themes must never break startup
        }
    }

    internal static void EnsurePortableSystemHost(string shippedDir, string targetDir)
    {
        if (FileSystemPathIdentity.Equals(shippedDir, targetDir))
            return;

        try
        {
            if (IsThemeLink(Path.GetDirectoryName(targetDir)!) || IsThemeLink(targetDir))
                return;
            RecoverInterruptedThemeUpdate(targetDir);
            if (!Directory.Exists(targetDir))
            {
                EnsurePortableThemeDirectory(shippedDir, targetDir);
                if (!Directory.Exists(targetDir))
                    return;
            }

            var target = Path.Combine(targetDir, "theme.axaml");
            var source = Path.Combine(shippedDir, "theme.axaml");
            var marker = Path.Combine(targetDir, SystemHostManifest);
            if (IsThemeLink(target) || IsThemeLink(marker))
                return;

            var sourceHash = GetThemeXamlHash(source);
            if (sourceHash == null)
                return;
            var targetHash = GetThemeXamlHash(target);
            var installedHash = File.Exists(marker) && new FileInfo(marker).Length == 64
                ? File.ReadAllText(marker) : null;

            if (!string.Equals(targetHash, sourceHash, StringComparison.Ordinal))
            {
                if (File.Exists(target) && (targetHash == null ||
                    (!LegacySystemHostHashes.Contains(targetHash) &&
                     !string.Equals(targetHash, installedHash, StringComparison.Ordinal))))
                    return;

                WriteSystemHostFile(target, stream =>
                {
                    using var input = File.OpenRead(source);
                    input.CopyTo(stream);
                });
            }

            if (!string.Equals(installedHash, sourceHash, StringComparison.Ordinal))
                WriteSystemHostFile(marker, stream => stream.Write(Encoding.UTF8.GetBytes(sourceHash)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Theme updates stay best-effort, including write-protected profiles.
        }
    }

    private static string? GetThemeXamlHash(string path)
    {
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(path) ||
            LinuxFileSystemHelper.ReadEntryIdentity(path) is not { IsRegularFile: true })
            return null;
        using var stream = File.OpenRead(path);
        return stream.Length > ThemeLoader.MaxThemeXamlBytes ? null : Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool IsThemeLink(string path) => new FileInfo(path).LinkTarget != null;

    internal static void EnsurePortableDefaultTheme(string shippedDir, string targetDir)
    {
        if (FileSystemPathIdentity.Equals(shippedDir, targetDir))
            return;

        try
        {
            if (IsThemeLink(Path.GetDirectoryName(targetDir)!) || IsThemeLink(targetDir))
                return;
            RecoverInterruptedThemeUpdate(targetDir);

            var shippedHash = GetStandaloneThemeHash(shippedDir);
            if (shippedHash == null)
                return;

            if (!Directory.Exists(targetDir))
            {
                PublishPortableThemeDirectory(shippedDir, targetDir, shippedHash);
                return;
            }

            var targetHash = GetStandaloneThemeHash(targetDir);
            if (targetHash == null)
                return;
            var manifest = TryReadThemeManifest(targetDir);
            var verified = manifest?.SchemaVersion == DefaultThemeContentManifestVersion &&
                string.Equals(targetHash, manifest.InstalledHash, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetHash, manifest.SourceHash, StringComparison.OrdinalIgnoreCase);

            if (targetHash == shippedHash)
            {
                if (!verified)
                    WriteThemeManifestOrThrow(targetDir, shippedDir, shippedHash);
                return;
            }

            if (verified || targetHash == PreviousDefaultThemeHash)
                PublishPortableThemeDirectory(shippedDir, targetDir, shippedHash);
        }
        catch
        {
            // A portable theme update must not prevent startup.
        }
    }

    private static string? GetStandaloneThemeHash(string directory)
    {
        var files = Directory.EnumerateFileSystemEntries(directory);
        if (files.Any(path => IsThemeLink(path) || !File.Exists(path) ||
            Path.GetFileName(path) is not ("theme.axaml" or ThemeManifestFileName)))
            return null;

        return GetThemeXamlHash(Path.Combine(directory, "theme.axaml"));
    }

    private static void WriteSystemHostFile(string target, Action<Stream> write)
    {
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(target)!);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(root, target, write);
    }

    internal static void EnsurePortableThemeDirectory(string shippedDir, string targetDir)
    {
        try
        {
            RecoverInterruptedThemeUpdate(targetDir);

            if (!Directory.Exists(targetDir))
            {
                PublishPortableThemeDirectory(shippedDir, targetDir);
                return;
            }

            var manifest = TryReadThemeManifest(targetDir);
            if (!IsThemeManifestUsable(manifest))
            {
                if (!TryRecoverThemeManifest(targetDir, shippedDir))
                    return;

                manifest = TryReadThemeManifest(targetDir);
                if (!IsThemeManifestUsable(manifest))
                    return;
            }
            var verifiedManifest = manifest!;

            var targetHash = ComputeDirectoryHash(targetDir);
            if (!string.Equals(targetHash, verifiedManifest.InstalledHash, StringComparison.OrdinalIgnoreCase))
                return; // User modified the theme locally.

            var shippedHash = ComputeDirectoryHash(shippedDir);
            if (string.Equals(shippedHash, verifiedManifest.SourceHash, StringComparison.OrdinalIgnoreCase))
                return; // No shipped updates.

            // Metadata in older manifests cannot prove that the PNGs and layouts
            // still match the distributed files before a directory is replaced.
            if (StockThemeArtwork.GetPreviousContentHash(shippedDir) is { } previousContentHash &&
                !string.Equals(ComputeThemeContentHash(targetDir),
                    verifiedManifest.InstalledContentHash ?? previousContentHash, StringComparison.OrdinalIgnoreCase))
                return;

            PublishPortableThemeDirectory(shippedDir, targetDir);
        }
        catch
        {
            // best-effort; never break startup due to theme sync
        }
    }

    internal static (string TransactionDirectory, string StagingDirectory, string BackupDirectory)
        GetThemeUpdatePaths(string targetDir)
    {
        var normalizedTarget = Path.GetFullPath(targetDir);
        var keyBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedTarget));
        var key = Convert.ToHexString(keyBytes).ToLowerInvariant();
        var transactionDirectory = Path.Combine(ThemesRoot, ".retromind-theme-updates", key);
        return (
            transactionDirectory,
            Path.Combine(transactionDirectory, "staging"),
            Path.Combine(transactionDirectory, "backup"));
    }

    private static void PublishPortableThemeDirectory(string shippedDir, string targetDir, string? contentHash = null)
    {
        var paths = GetThemeUpdatePaths(targetDir);
        var themes = VerifyThemePaths(targetDir, paths);
        var transaction = StoreDirectoryDeletionHelper.PrepareDirectory(paths.TransactionDirectory);

        if (Directory.Exists(paths.StagingDirectory))
            StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(paths.StagingDirectory);

        CopyDirectoryRecursive(shippedDir, paths.StagingDirectory);
        WriteThemeManifestOrThrow(paths.StagingDirectory, shippedDir, contentHash);
        ValidatePreparedThemeOrThrow(paths.StagingDirectory, shippedDir, contentHash);

        var movedExistingTheme = false;
        try
        {
            themes.Verify();
            transaction.Verify();
            VerifyThemePaths(targetDir, paths);
            if (Directory.Exists(targetDir))
            {
                if (Directory.Exists(paths.BackupDirectory))
                    throw new IOException("A previous theme update backup is still present.");

                Directory.Move(targetDir, paths.BackupDirectory);
                movedExistingTheme = true;
            }

            var targetParent = Path.GetDirectoryName(targetDir);
            if (!string.IsNullOrWhiteSpace(targetParent))
                StoreDirectoryDeletionHelper.PrepareDirectory(targetParent);

            themes.Verify();
            transaction.Verify();
            VerifyThemePaths(targetDir, paths);
            Directory.Move(paths.StagingDirectory, targetDir);
        }
        catch
        {
            if (movedExistingTheme &&
                !Directory.Exists(targetDir) &&
                Directory.Exists(paths.BackupDirectory))
            {
                themes.Verify();
                transaction.Verify();
                VerifyThemePaths(targetDir, paths);
                Directory.Move(paths.BackupDirectory, targetDir);
            }

            throw;
        }

        themes.Verify();
        transaction.Verify();
        VerifyThemePaths(targetDir, paths);
        if (Directory.Exists(paths.BackupDirectory))
            StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(paths.BackupDirectory);

        CleanupThemeUpdateDirectory(paths.TransactionDirectory);
    }

    private static void RecoverInterruptedThemeUpdate(string targetDir)
    {
        var paths = GetThemeUpdatePaths(targetDir);
        var themes = VerifyThemePaths(targetDir, paths);
        if (!Directory.Exists(paths.TransactionDirectory))
            return;
        var transaction = StoreDirectoryDeletionHelper.CaptureDirectory(paths.TransactionDirectory);

        if (!Directory.Exists(targetDir) && Directory.Exists(paths.BackupDirectory))
        {
            var targetParent = Path.GetDirectoryName(targetDir);
            if (!string.IsNullOrWhiteSpace(targetParent))
                StoreDirectoryDeletionHelper.PrepareDirectory(targetParent);

            themes.Verify();
            transaction.Verify();
            VerifyThemePaths(targetDir, paths);
            Directory.Move(paths.BackupDirectory, targetDir);
        }
        else if (Directory.Exists(targetDir) && Directory.Exists(paths.BackupDirectory))
        {
            // The staging directory was already published before the previous process stopped.
            StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(paths.BackupDirectory);
        }

        if (Directory.Exists(paths.StagingDirectory))
            StoreDirectoryDeletionHelper.DeleteDirectoryTreeWithoutFollowingLinks(paths.StagingDirectory);

        CleanupThemeUpdateDirectory(paths.TransactionDirectory);
    }

    private static StoreDirectoryDeletionHelper.DirectoryIdentity VerifyThemePaths(string targetDir,
        (string TransactionDirectory, string StagingDirectory, string BackupDirectory) paths)
    {
        var root = StoreDirectoryDeletionHelper.PrepareDirectory(ThemesRoot);
        if (Path.GetFullPath(targetDir) == root.Path || StoreMutationSafety.Contains(
                Path.GetDirectoryName(paths.TransactionDirectory)!, targetDir))
            throw new IOException($"Invalid portable theme destination: '{targetDir}'.");
        foreach (var directory in new[] { targetDir, paths.StagingDirectory, paths.BackupDirectory })
        {
            StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, directory);
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(directory, includeRoot: true);
        }
        return root;
    }

    private static void CleanupThemeUpdateDirectory(string transactionDirectory)
    {
        if (Directory.Exists(transactionDirectory) &&
            !Directory.EnumerateFileSystemEntries(transactionDirectory).Any())
        {
            DeleteEmptyDirectory(transactionDirectory);
        }

        var transactionRoot = Path.GetDirectoryName(transactionDirectory);
        if (!string.IsNullOrWhiteSpace(transactionRoot) &&
            Directory.Exists(transactionRoot) &&
            !Directory.EnumerateFileSystemEntries(transactionRoot).Any())
        {
            DeleteEmptyDirectory(transactionRoot);
        }

        static void DeleteEmptyDirectory(string directory)
        {
            var identity = StoreDirectoryDeletionHelper.CaptureDirectory(directory);
            StoreDirectoryDeletionHelper.RequireNoMountedEntries(identity.Path, includeRoot: true);
            identity.Verify();
            Directory.Delete(identity.Path, recursive: false);
        }
    }

    private static void ValidatePreparedThemeOrThrow(string stagingDir, string shippedDir, string? contentHash)
    {
        if (!AreDirectoryContentsEquivalent(stagingDir, shippedDir))
            throw new IOException("Prepared theme content does not match the shipped theme.");

        var manifest = TryReadThemeManifest(stagingDir);
        if (!IsThemeManifestUsable(manifest))
            throw new IOException("Prepared theme manifest is missing or invalid.");

        var installedHash = contentHash == null ? ComputeDirectoryHash(stagingDir) : GetStandaloneThemeHash(stagingDir);
        if (!string.Equals(installedHash, manifest!.InstalledHash, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Prepared theme manifest does not match its content.");
    }

    private static bool IsThemeManifestUsable(ThemeManifest? manifest)
    {
        return manifest != null &&
               !string.IsNullOrWhiteSpace(manifest.SourceHash) &&
               !string.IsNullOrWhiteSpace(manifest.InstalledHash);
    }

    private static bool TryRecoverThemeManifest(string targetDir, string shippedDir)
    {
        try
        {
            if (!AreDirectoryContentsEquivalent(targetDir, shippedDir))
                return false;

            WriteThemeManifest(targetDir, shippedDir);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool AreDirectoryContentsEquivalent(string leftDir, string rightDir)
    {
        var leftFiles = GetRegularThemeFiles(leftDir)
            .Where(path => !FileSystemPathIdentity.Equals(Path.GetFileName(path), ThemeManifestFileName))
            .Select(path => Path.GetRelativePath(leftDir, path).Replace('\\', '/'))
            .OrderBy(path => path, FileSystemPathIdentity.Comparer)
            .ToArray();

        var rightFiles = GetRegularThemeFiles(rightDir)
            .Where(path => !FileSystemPathIdentity.Equals(Path.GetFileName(path), ThemeManifestFileName))
            .Select(path => Path.GetRelativePath(rightDir, path).Replace('\\', '/'))
            .OrderBy(path => path, FileSystemPathIdentity.Comparer)
            .ToArray();

        if (leftFiles.Length != rightFiles.Length)
            return false;

        for (var i = 0; i < leftFiles.Length; i++)
        {
            if (!FileSystemPathIdentity.Equals(leftFiles[i], rightFiles[i]))
                return false;

            var leftPath = Path.Combine(leftDir, leftFiles[i]);
            var rightPath = Path.Combine(rightDir, rightFiles[i]);
            if (!AreFilesEquivalent(leftPath, rightPath))
                return false;
        }

        return true;
    }

    private static bool AreFilesEquivalent(string leftPath, string rightPath)
    {
        if (StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(leftPath) ||
            StoreDirectoryDeletionHelper.ContainsSymbolicLinkInPath(rightPath) ||
            LinuxFileSystemHelper.ReadEntryIdentity(leftPath) is not { IsRegularFile: true } ||
            LinuxFileSystemHelper.ReadEntryIdentity(rightPath) is not { IsRegularFile: true })
            return false;
        var leftInfo = new FileInfo(leftPath);
        var rightInfo = new FileInfo(rightPath);
        if (leftInfo.Length != rightInfo.Length)
            return false;

        const int bufferSize = 81920;
        using var leftStream = new FileStream(leftPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize);
        using var rightStream = new FileStream(rightPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize);

        var leftBuffer = new byte[bufferSize];
        var rightBuffer = new byte[bufferSize];

        while (true)
        {
            var leftRead = leftStream.Read(leftBuffer, 0, leftBuffer.Length);
            var rightRead = rightStream.Read(rightBuffer, 0, rightBuffer.Length);

            if (leftRead != rightRead)
                return false;

            if (leftRead == 0)
                return true;

            for (var i = 0; i < leftRead; i++)
            {
                if (leftBuffer[i] != rightBuffer[i])
                    return false;
            }
        }
    }

    /// <summary>
    /// Restores missing nested theme directories and ensures every shipped directory
    /// containing its own theme.axaml has an independent update manifest. This is
    /// especially important for system subthemes under Themes/System/&lt;Id&gt;.
    /// Existing user-modified themes are left untouched.
    /// </summary>
    private static void EnsureShippedThemeDirectories(string shippedThemesRoot)
    {
        var shippedThemeFiles = Directory.GetFiles(shippedThemesRoot, "theme.axaml", SearchOption.AllDirectories);
        foreach (var shippedThemeFile in shippedThemeFiles)
        {
            var shippedThemeDir = Path.GetDirectoryName(shippedThemeFile);
            if (string.IsNullOrWhiteSpace(shippedThemeDir))
                continue;

            var relativeThemeDir = Path.GetRelativePath(shippedThemesRoot, shippedThemeDir);
            if (relativeThemeDir is "System" or "Default")
                continue; // Their root layouts are synchronized independently.
            var targetThemeDir = Path.Combine(ThemesRoot, relativeThemeDir);
            if (relativeThemeDir.StartsWith("System" + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                (IsThemeLink(Path.Combine(ThemesRoot, "System")) || IsThemeLink(targetThemeDir)))
                continue;
            EnsurePortableThemeDirectory(shippedThemeDir, targetThemeDir);
        }
    }

    internal static void EnsureShippedSystemResources(string shippedThemesRoot)
    {
        var sourceRoot = Path.Combine(shippedThemesRoot, SystemResourceCatalog.DirectoryName);
        var targetRoot = Path.Combine(ThemesRoot, SystemResourceCatalog.DirectoryName);
        if (!Directory.Exists(sourceRoot) || FileSystemPathIdentity.Equals(sourceRoot, targetRoot) ||
            IsThemeLink(ThemesRoot) || IsThemeLink(targetRoot))
            return;

        foreach (var source in Directory.EnumerateDirectories(sourceRoot))
        {
            var id = Path.GetFileName(source);
            var target = Path.Combine(targetRoot, id);
            if (SystemResourceCatalog.IsId(id) && File.Exists(Path.Combine(source, SystemResourceCatalog.FileName)) &&
                !IsThemeLink(target))
                EnsurePortableThemeDirectory(source, target);
        }
    }

    private static ThemeManifest? TryReadThemeManifest(string themeDir)
    {
        var manifestPath = Path.Combine(themeDir, ThemeManifestFileName);
        if (!File.Exists(manifestPath))
            return null;

        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(themeDir);
            if (StoreDirectoryDeletionHelper.ReadRegularChild(directory, manifestPath) == null)
                return null;
            var json = File.ReadAllText(manifestPath);
            return JsonSerializer.Deserialize<ThemeManifest>(json);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteThemeManifest(string themeDir, string shippedDir)
    {
        try
        {
            WriteThemeManifestOrThrow(themeDir, shippedDir);
        }
        catch
        {
            // best-effort
        }
    }

    private static void WriteThemeManifestOrThrow(string themeDir, string shippedDir, string? contentHash = null)
    {
        var shippedHash = contentHash ?? ComputeDirectoryHash(shippedDir);
        var installedHash = contentHash == null ? ComputeDirectoryHash(themeDir) : GetStandaloneThemeHash(themeDir);
        if (installedHash == null || (contentHash != null && installedHash != contentHash))
            throw new IOException("Prepared Default theme does not match the shipped content.");

        var manifest = new ThemeManifest
        {
            SchemaVersion = contentHash == null ? 1 : DefaultThemeContentManifestVersion,
            SourceHash = shippedHash,
            InstalledHash = installedHash,
            InstalledContentHash = StockThemeArtwork.GetPreviousContentHash(shippedDir) == null
                ? null : ComputeThemeContentHash(themeDir),
            InstalledUtc = DateTime.UtcNow
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        var manifestPath = Path.Combine(themeDir, ThemeManifestFileName);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(themeDir);
        StoreDirectoryDeletionHelper.WriteRegularChildAtomically(directory, manifestPath,
            stream => stream.Write(Encoding.UTF8.GetBytes(json)));
    }

    private static string ComputeDirectoryHash(string directory)
    {
        using var sha = SHA256.Create();
        var separator = new byte[] { 0 };
        var files = GetRegularThemeFiles(directory).ToArray();
        Array.Sort(files, FileSystemPathIdentity.Comparer);

        // Use file metadata to avoid hashing large theme assets at startup.
        foreach (var file in files)
        {
            if (FileSystemPathIdentity.Equals(Path.GetFileName(file), ThemeManifestFileName))
                continue;

            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            var info = new FileInfo(file);
            var signature = $"{relative}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            var signatureBytes = Encoding.UTF8.GetBytes(signature);
            sha.TransformBlock(signatureBytes, 0, signatureBytes.Length, null, 0);
            sha.TransformBlock(separator, 0, 1, null, 0);
        }

        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash ?? Array.Empty<byte>());
    }

    private static string ComputeThemeContentHash(string directory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in GetRegularThemeFiles(directory).Order(StringComparer.Ordinal))
        {
            var relative = Path.GetRelativePath(directory, file).Replace('\\', '/');
            if (relative == ThemeManifestFileName)
                continue;

            using var stream = File.OpenRead(file);
            hash.AppendData(Encoding.UTF8.GetBytes(relative + '\0'));
            hash.AppendData(SHA256.HashData(stream));
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static IEnumerable<string> GetRegularThemeFiles(string directory)
    {
        var root = StoreDirectoryDeletionHelper.CaptureDirectory(directory);
        var pending = new Stack<StoreDirectoryDeletionHelper.DirectoryIdentity>();
        pending.Push(root);
        while (pending.TryPop(out var dir))
        {
            dir.Verify();
            foreach (var path in Directory.EnumerateFileSystemEntries(dir.Path))
            {
                dir.Verify();
                if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { } entry || entry.MountId != root.Entry.MountId)
                    throw new IOException($"A theme entry changed or crossed a mount boundary: '{path}'.");
                if (entry.IsDirectory)
                    pending.Push(new(path, entry));
                else if (entry.IsRegularFile)
                    yield return path;
                else
                    throw new IOException($"A theme entry is linked or not a regular file: '{path}'.");
            }
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string targetDir)
    {
        var source = StoreDirectoryDeletionHelper.CaptureDirectory(sourceDir);
        var target = StoreDirectoryDeletionHelper.PrepareDirectory(targetDir);
        foreach (var path in Directory.EnumerateFileSystemEntries(source.Path))
        {
            source.Verify();
            target.Verify();
            var child = Path.Combine(target.Path, Path.GetFileName(path));
            if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { } entry ||
                entry.MountId != source.Entry.MountId || LinuxFileSystemHelper.ReadEntryIdentity(child) != null)
                throw new IOException($"A theme entry changed or crossed a mount boundary: '{path}'.");
            if (entry.IsDirectory)
                CopyDirectoryRecursive(path, child);
            else if (entry.IsRegularFile)
                File.Copy(path, child, overwrite: false);
            else
                throw new IOException($"A shipped theme entry is linked or not a regular file: '{path}'.");
        }
    }
    
    /// <summary>
    /// Resolves a stored path to an absolute path under DataRoot.
    /// If the input is already absolute, it is returned unchanged.
    /// </summary>
    public static string ResolveDataPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return DataRoot;

        return Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Combine(DataRoot, path));
    }

    /// <summary>
    /// Resolves a stored path to an absolute path and ensures it stays inside <see cref="DataRoot"/>.
    /// Intended for persisted "relative-to-DataRoot" content paths (assets/manuals/theme files).
    /// Returns false when the path escapes DataRoot (e.g. via "..") or is otherwise invalid.
    /// </summary>
    public static bool TryResolveDataPathInsideRoot(string? path, out string fullPath)
        => TryResolveDataPathInsideRoot(path, DataRoot, out fullPath);

    internal static bool TryResolveDataPathInsideRoot(string? path, string dataRoot, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var candidate = Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(dataRoot, path));

            if (!IsPathInsideDataRoot(candidate, dataRoot))
                return false;

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves a path below <see cref="DataRoot"/> for a filesystem mutation.
    /// In addition to lexical containment, every existing component below the
    /// trusted data root must be a real filesystem entry rather than a symbolic
    /// link or other reparse point.
    /// </summary>
    public static bool TryResolveDataPathForMutation(string? path, out string fullPath)
        => TryResolveDataPathWithoutLinks(path, DataRoot, out fullPath);

    internal static bool TryResolveDataPathWithoutLinks(string? path, string dataRoot, out string fullPath)
    {
        fullPath = string.Empty;
        if (!TryResolveDataPathInsideRoot(path, dataRoot, out var candidate))
            return false;

        try
        {
            var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
            var relativePath = Path.GetRelativePath(normalizedRoot, candidate);
            if (relativePath == ".")
            {
                fullPath = candidate;
                return true;
            }

            var currentPath = normalizedRoot;
            foreach (var component in relativePath.Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                currentPath = Path.Combine(currentPath, component);

                try
                {
                    if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                catch (FileNotFoundException)
                {
                    // A missing component means that no deeper component can exist yet.
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    break;
                }
            }

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Resolves a path like <see cref="TryResolveDataPathInsideRoot"/> and returns
    /// an empty string when resolution fails or escapes <see cref="DataRoot"/>.
    /// </summary>
    public static string ResolveDataPathInsideRootOrEmpty(string? path)
    {
        return TryResolveDataPathInsideRoot(path, out var fullPath)
            ? fullPath
            : string.Empty;
    }

    /// <summary>
    /// Returns true when <paramref name="candidatePath"/> is equal to DataRoot
    /// or located under DataRoot.
    /// </summary>
    public static bool IsPathInsideDataRoot(string candidatePath)
        => IsPathInsideDataRoot(candidatePath, DataRoot);

    private static bool IsPathInsideDataRoot(string candidatePath, string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        try
        {
            var normalizedRoot = Path.GetFullPath(dataRoot);
            var normalizedCandidate = Path.GetFullPath(candidatePath);

            var rootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;

            return FileSystemPathIdentity.Equals(normalizedCandidate, normalizedRoot) ||
                   normalizedCandidate.StartsWith(rootWithSeparator, FileSystemPathIdentity.Comparison);
        }
        catch
        {
            return false;
        }
    }
}
