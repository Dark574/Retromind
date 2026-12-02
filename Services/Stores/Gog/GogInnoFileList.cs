using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Gog;

internal sealed class GogInnoFileList
{
    private readonly Dictionary<string, List<GogFileContent>> _files = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _spellings = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GogSupportCopies.Variant> _variants = [];
    private readonly HashSet<GogFileContent?> _scripts = [];
    internal GogSupportCopies? SupportCopies { get; set; }
    internal bool HasScript => _scripts.Any(script => script != null);
    internal GogFileContent? CommonScript => _scripts.Count == 1 ? _scripts.Single() : null;

    internal int Count => _files.Count;

    internal void AddLanguage(StreamReader reader, string hashDbName, string language = "",
        CancellationToken ct = default)
    {
        var spellings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var sources = new Dictionary<string, GogFileContent>(StringComparer.Ordinal);
        GogFileContent? script = null;
        var scriptName = Path.ChangeExtension(hashDbName, ".script");
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            // In silent mode an explicit directory has a trailing slash and no size.
            if (line.EndsWith('/'))
                continue;

            var fields = line.Split(' ', 4);
            if (fields.Length != 4 ||
                !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                throw new InvalidDataException("Unexpected entry in the Inno file list.");
            }

            // --dump preserves the destination constant for ordinary Inno files. GOG Galaxy
            // files reconstructed by innoextract already have package-relative paths.
            var rawPath = fields[3].Replace('\\', '/');
            var inApp = rawPath.StartsWith("{app}/", StringComparison.OrdinalIgnoreCase);
            var relative = inApp ? rawPath[6..] : rawPath;
            if (!inApp && rawPath.StartsWith('{'))
                continue;
            var path = GogPackageHashDb.NormalizeRelativePath(relative);
            if (path == null || path.Contains('{') || path.Contains('}'))
                throw new InvalidDataException("Unsafe destination in the Inno file list.");

            if (!spellings.Add(path))
                throw new InvalidDataException("Duplicate destination in the Inno file list.");
            if (!path.StartsWith("__support/", StringComparison.Ordinal) && IsSetupSupportFile(path, hashDbName))
                continue;

            var entry = ReadContent(size, fields[1], fields[2]);
            paths.Add(path);
            if (path.StartsWith("__support/", StringComparison.Ordinal))
            {
                sources.Add(path, entry);
                continue;
            }
            if (path.Equals(scriptName, StringComparison.OrdinalIgnoreCase))
                script = entry;
            if (_spellings.TryGetValue(path, out var spelling) && spelling != path)
                throw new InvalidDataException("Ambiguous destination casing in the Inno file list.");
            _spellings.TryAdd(path, path);
            if (!_files.TryGetValue(path, out var variants))
                _files.Add(path, [entry]);
            else if (!variants.Contains(entry))
                variants.Add(entry);
        }
        _scripts.Add(script);
        _variants.Add(new(language, sources, paths));
    }

    private static GogFileContent ReadContent(long size, string algorithm, string digest)
    {
        var length = algorithm switch { "MD5" => 32, "SHA-1" => 40, "SHA-256" => 64, _ => 0 };
        if (length == 0 || digest.Length != length || !digest.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid or unsupported checksum in the Inno file list.");
        return new(size, algorithm, digest.ToUpperInvariant());
    }

    internal void AddTemporarySupport(StreamReader reader, string language, CancellationToken ct)
    {
        var variant = _variants.Single(entry => entry.Language == language);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            if (line.EndsWith('/'))
                continue;
            var fields = line.Split(' ', 4);
            if (fields.Length != 4 ||
                !long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var size))
                throw new InvalidDataException("Unexpected entry in the Inno support file list.");
            var rawPath = fields[3].Replace('\\', '/');
            if (rawPath.StartsWith("app/__support/", StringComparison.Ordinal))
                rawPath = rawPath[4..];
            if (!rawPath.StartsWith("__support/", StringComparison.Ordinal))
                continue;
            var path = GogPackageHashDb.NormalizeRelativePath(rawPath);
            if (path == null || path.Contains('{') || path.Contains('}') || !known.Add(path))
                throw new InvalidDataException("Unsafe or duplicate destination in the Inno support file list.");
            var file = ReadContent(size, fields[1], fields[2]);
            if (variant.Sources.TryGetValue(path, out var existing) && existing != file)
                throw new InvalidDataException("Ambiguous support file in the Inno file list.");
            variant.Sources.TryAdd(path, file);
            variant.Paths.Add(path);
        }
    }

    internal GogSupportCopies.Expectations ResolveSupport(ISet<string> required, IEnumerable<string> basePaths,
        CancellationToken ct) => SupportCopies?.Resolve(_variants, required, basePaths, ct)
        ?? GogSupportCopies.Expectations.Empty;

    internal async Task<GogFileVerification> ValidateAsync(
        string installPath, string windowsDestination, string setupLog, CancellationToken ct)
    {
        var root = Path.GetFullPath(installPath);
        var required = ReadInstalledDestinations(windowsDestination, setupLog, ct);
        var support = ResolveSupport(required, _files.Keys, ct);
        var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
        var paths = _files.Keys.Union(support.Files.Keys, StringComparer.Ordinal).ToArray();
        var checkedCount = 0;
        var direct = 0;
        var copies = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            checkedCount++;
            var file = GogPackageHashDb.GetRegularFile(root, path, directories);
            if (support.Files.TryGetValue(path, out var copy))
            {
                switch (await GogSupportCopies.CheckAsync(file, copy, ct).ConfigureAwait(false))
                {
                    case GogSupportCopies.Check.VerifiedCopy: copies++; continue;
                    case GogSupportCopies.Check.PossibleCopy:
                    case GogSupportCopies.Check.Unreadable: continue;
                    case GogSupportCopies.Check.Missing: return Missing("Required GOG support copy is missing or is not a regular file");
                    case GogSupportCopies.Check.Mismatch:
                        return Mismatch("Required GOG support copy has the wrong size or checksum");
                }
            }
            if (!_files.TryGetValue(path, out var variants))
                continue;
            if (file == null)
            {
                if (required.Contains(path) && IsKnownMissingFile(root, path, directories))
                    return Missing("Required package file is missing");
                continue;
            }

            try
            {
                if (await GogFileContent.MatchesAsync(file, variants, ct).ConfigureAwait(false))
                    direct++;
                else if (required.Contains(path))
                    return Mismatch("Required package file has the wrong size or checksum");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A read failure does not establish that the file is corrupt.
            }

            GogFileVerification Missing(string message) =>
                new(paths.Length, checkedCount, direct, copies, 1, 0, support.Incomplete, $"{message}: '{path}'.");
            GogFileVerification Mismatch(string message) =>
                new(paths.Length, checkedCount, direct, copies, 0, 1, support.Incomplete, $"{message}: '{path}'.");
        }

        return new(paths.Length, checkedCount, direct, copies, 0, 0, support.Incomplete);
    }

    internal static bool IsSetupSupportFile(string path, string hashDbName)
    {
        // GOG can stage setup helpers in these directories under {app} and remove them after use.
        if (path.Equals(hashDbName, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("__redist/", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("__support/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Inno's generated uninstaller files are not part of the game payload.
        return path.Length == 12 && path.StartsWith("unins", StringComparison.OrdinalIgnoreCase) &&
               char.IsAsciiDigit(path[5]) && char.IsAsciiDigit(path[6]) && char.IsAsciiDigit(path[7]) &&
               (path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".msg", StringComparison.OrdinalIgnoreCase));
    }

    internal static HashSet<string> ReadInstalledDestinations(string windowsDestination, string setupLog, CancellationToken ct)
    {
        var installed = new HashSet<string>(StringComparer.Ordinal);
        var prefix = windowsDestination.TrimEnd('\\') + '\\';
        try
        {
            var inFileEntry = false;
            string? path = null;
            foreach (var line in File.ReadLines(setupLog))
            {
                ct.ThrowIfCancellationRequested();
                var separator = line.IndexOf("   ", StringComparison.Ordinal);
                if (separator < 0)
                    continue;
                var message = line[(separator + 3)..];
                if (message.StartsWith("-- ", StringComparison.Ordinal))
                {
                    inFileEntry = message == "-- File entry --";
                    path = null;
                }
                else if (inFileEntry && message.StartsWith("Dest filename: ", StringComparison.Ordinal))
                {
                    var destination = message[15..];
                    path = destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                        ? GogPackageHashDb.NormalizeRelativePath(destination[prefix.Length..])
                        : null;
                }
                else if (path != null && message == "Successfully installed the file.")
                {
                    installed.Add(path);
                    path = null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            installed.Clear();
        }

        return installed;
    }

    private static bool IsKnownMissingFile(string root, string relativePath, Dictionary<string, bool> directories)
    {
        // Check each parent before looking at attributes of its child. An inaccessible path
        // or a symbolic link cannot prove that a required file is missing.
        var parent = root;
        foreach (var segment in relativePath.Split('/'))
        {
            if (!GogPackageHashDb.IsRealDirectory(parent, directories))
                return false;
            parent = Path.Combine(parent, segment);
            try { _ = File.GetAttributes(parent); }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        return false;
    }

}
