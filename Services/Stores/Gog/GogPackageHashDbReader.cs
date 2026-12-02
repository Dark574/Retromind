using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogPackageFileMetadata(GogPackageHashDb? HashDb = null, GogInnoFileList? InnoFiles = null,
    GogSupportCopies? ArchiveCopies = null, GogSupportCopies.Variant? ArchiveVariant = null)
{
    internal GogSupportCopies.Expectations ResolveSupport(ISet<string> required, IEnumerable<string> basePaths,
        CancellationToken ct) =>
        ArchiveCopies != null
            ? ArchiveCopies.Resolve(ArchiveVariant == null ? [] : [ArchiveVariant], required, basePaths, ct)
            : InnoFiles?.ResolveSupport(required, basePaths, ct) ?? GogSupportCopies.Expectations.Empty;
}

internal static class GogPackageHashDbReader
{
    private const int MaxHashDbBytes = 16 * 1024 * 1024;
    private const int MaxListingBytes = 16 * 1024 * 1024;
    private const int MaxCombinedInnoListingsBytes = 64 * 1024 * 1024;
    private static readonly string[] InnoOptions =
        ["--silent", "--no-extract-unknown", "--collisions=error", "--exclude-temp"];

    internal static async Task<GogPackageFileMetadata?> TryReadAsync(
        GogDownloadedInstallerPackage package, string installer, string gameId,
        Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(gameId) || !gameId.All(char.IsAsciiDigit))
            return null;

        var name = $"goggame-{gameId}.hashdb";
        var directory = Path.GetDirectoryName(installer)!;
        var stem = Path.GetFileNameWithoutExtension(installer);
        var parts = package.DownloadedFiles.Distinct(StringComparer.Ordinal)
            .Where(path => FileSystemPathIdentity.Equals(Path.GetDirectoryName(path), directory) &&
                IsCompanionPart(Path.GetFileName(path), stem))
            .ToArray();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            if (parts.Any(IsRar))
            {
                var archive = await TryReadRarAsync(parts, name, gameId, deadline.Token, ct).ConfigureAwait(false);
                if (archive != null)
                {
                    try
                    {
                        var bootstrap = await TryReadInnoAsync(installer, name, gameId, stem, parts, log, deadline.Token, ct,
                            supportOnly: true).ConfigureAwait(false);
                        if (archive.ArchiveCopies != null && bootstrap?.InnoFiles?.SupportCopies != null)
                            return archive with { ArchiveCopies = GogSupportCopies.Unreadable() };
                        return archive with { InnoFiles = bootstrap?.InnoFiles };
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException or Win32Exception)
                    {
                        // RAR HashDB checks remain available if the executable is not readable as Inno.
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        return archive with { ArchiveCopies = GogSupportCopies.Unreadable() };
                    }
                }
                return archive;
            }

            return await TryReadInnoAsync(installer, name, gameId, stem, parts, log, deadline.Token, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log("[Package files] Reading the GOG package manifest timed out.");
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
                                   Win32Exception or DecoderFallbackException or NotSupportedException)
        {
            log($"[Package files] Could not read the GOG package manifest: {ex.Message}");
            return null;
        }
    }

    private static async Task<GogPackageFileMetadata?> TryReadRarAsync(string[] parts, string name,
        string gameId, CancellationToken ct, CancellationToken callerToken)
    {
        var sevenZip = AppImageToolResolver.ResolveBundledExecutable("7zz") ??
                       EnvironmentPathHelper.TryFindExecutableInCurrentPath("7zz") ??
                       EnvironmentPathHelper.TryFindExecutableInCurrentPath("7z");
        if (sevenZip == null)
            return null;

        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        var archiveFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        string? hashDbArchive = null;
        foreach (var part in parts)
        {
            if (!IsRar(part))
                return null;

            using var listing = await ReadToolOutputAsync(sevenZip,
                ["l", "-slt", "-ba", "-sccUTF-8", "--", part], MaxListingBytes, ct).ConfigureAwait(false);
            using var reader = new StreamReader(listing, new UTF8Encoding(false, true));
            if (ReadArchiveInventory(reader, name, sizes, part, archiveFiles))
            {
                if (hashDbArchive != null)
                    throw new InvalidDataException("The GOG package contains more than one matching HashDB.");
                hashDbArchive = part;
            }
        }

        if (hashDbArchive == null)
            return null;

        using var hashDb = await ReadToolOutputAsync(sevenZip,
            ["x", "-so", $"-ir!{name}", "--", hashDbArchive], MaxHashDbBytes, ct).ConfigureAwait(false);
        if (hashDb.Length != sizes[name])
            throw new InvalidDataException("Extracted GOG HashDB size does not match the package archive.");

        var manifest = GogPackageHashDb.Read(hashDb, name, sizes, allowArchiveRootMarker: true);
        if (manifest == null)
            return null;

        var scriptName = Path.ChangeExtension(name, ".script");
        if (!archiveFiles.TryGetValue(scriptName, out var scriptArchive))
            return new(HashDb: manifest);

        var sources = new Dictionary<string, GogFileContent>(StringComparer.Ordinal);
        var variant = new GogSupportCopies.Variant("", sources, sizes.Keys.ToHashSet(StringComparer.Ordinal));
        if (sizes[scriptName] is <= 0 or > GogSupportCopies.MaximumScriptBytes)
            return new(manifest, ArchiveCopies: GogSupportCopies.Unreadable(), ArchiveVariant: variant);

        try
        {
            using var script = await ReadRarMemberAsync(scriptName, scriptArchive, GogSupportCopies.MaximumScriptBytes)
                .ConfigureAwait(false);
            var copies = GogSupportCopies.Read(script, gameId, ct);
            var remaining = MaxCombinedInnoListingsBytes;
            foreach (var (path, size) in sizes)
            {
                if (!copies.MayReadSource(path))
                    continue;
                var limit = Math.Min(remaining, MaxListingBytes);
                if (size > limit)
                    return new(manifest, ArchiveCopies: GogSupportCopies.Unreadable(), ArchiveVariant: variant);
                using var payload = await ReadRarMemberAsync(path, archiveFiles[path], limit).ConfigureAwait(false);
                remaining -= (int)payload.Length;
                var digest = await SHA256.HashDataAsync(payload, ct).ConfigureAwait(false);
                sources.Add(path, new(size, "SHA-256", Convert.ToHexString(digest)));
            }
            return new(manifest, ArchiveCopies: copies, ArchiveVariant: variant);
        }
        catch (Exception ex) when (IsSupportMetadataFailure(ex, callerToken))
        {
            return new(manifest, ArchiveCopies: GogSupportCopies.Unreadable(), ArchiveVariant: variant);
        }

        async Task<MemoryStream> ReadRarMemberAsync(string path, string archive, int limit)
        {
            var result = await ReadToolOutputAsync(sevenZip, ["x", "-so", "-spd", "--", archive, "game/" + path],
                limit, ct).ConfigureAwait(false);
            if (result.Length == sizes[path])
                return result;
            result.Dispose();
            throw new InvalidDataException("GOG archive member size does not match the inventory.");
        }
    }

    private static async Task<GogPackageFileMetadata?> TryReadInnoAsync(
        string installer, string name, string gameId, string stem, string[] parts, Action<string> log, CancellationToken ct,
        CancellationToken callerToken, bool supportOnly = false)
    {
        var innoextract = AppImageToolResolver.ResolveBundledExecutable("innoextract") ??
                          EnvironmentPathHelper.TryFindExecutableInCurrentPath("innoextract");
        if (innoextract == null)
        {
            if (!supportOnly)
                log("[Package files] innoextract is not available in PATH.");
            return null;
        }

        // Inno opens companion files by name. An undeclared neighbor must not influence the result.
        var sourceDirectory = Path.GetDirectoryName(installer)!;
        if (Directory.EnumerateFiles(sourceDirectory).Any(path =>
                IsCompanionPart(Path.GetFileName(path), stem) && !parts.Contains(path, StringComparer.Ordinal)))
        {
            return null;
        }

        var scriptName = Path.ChangeExtension(name, ".script");
        if (supportOnly)
        {
            // Only inspect the bootstrap when it has a GOG script of its own.
            using var scripts = await ReadToolOutputAsync(innoextract,
                ["--silent", "--no-extract-unknown", "--exclude-temp", "--collisions=rename", "--list-sizes", "--include", "/" + scriptName,
                    "--include", "/app/" + scriptName, "--", installer], MaxListingBytes, ct).ConfigureAwait(false);
            if (scripts.Length == 0)
                return null;
        }

        async Task<GogPackageHashDb?> ReadHashDbAsync(string[] options, Dictionary<string, long> sizes)
        {
            try
            {
                return await TryReadInnoHashDbAsync(innoextract, installer, name, options, sizes, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or DecoderFallbackException)
            {
                log($"[Package files] Inno HashDB could not be read: {ex.Message}");
                return null;
            }
        }

        using var languageOutput = await ReadToolOutputAsync(innoextract,
            [.. InnoOptions, "--list-languages", "--", installer], MaxListingBytes, ct).ConfigureAwait(false);
        using var languageReader = new StreamReader(languageOutput, new UTF8Encoding(false, true));
        var languages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (languageReader.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var language = line.Split(' ', 2)[0];
            if (language.Length == 0 || !language.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                throw new InvalidDataException("Unexpected language in the Inno language list.");

            languages.Add(language);
            if (languages.Count > 64)
            {
                throw new InvalidDataException("The Inno language list exceeds the supported size.");
            }
        }

        var candidates = languages.Count == 0 ? [""] : languages.ToArray();
        var variants = candidates.Select(language => language.Length == 0
            ? InnoOptions : [.. InnoOptions, "--language", language]).ToArray();
        var scriptFound = supportOnly;
        GogPackageHashDb? common = null;
        for (var i = 0; !supportOnly && i < variants.Length; i++)
        {
            using var inventory = await ReadToolOutputAsync(innoextract,
                [.. variants[i], "--list-sizes", "--", installer], MaxListingBytes, ct).ConfigureAwait(false);
            var sizes = ReadInnoInventory(inventory, ct);
            scriptFound |= sizes.ContainsKey(scriptName) || sizes.ContainsKey("app/" + scriptName);
            var current = await ReadHashDbAsync(variants[i], sizes).ConfigureAwait(false);
            if (i == 0)
                common = current;
            else if (current == null || !common!.HasSameEntries(current))
                common = null;
            if (common == null)
                break;
        }
        if (common != null && !scriptFound)
            return new(HashDb: common);

        var fileList = new GogInnoFileList();
        var remainingBytes = MaxCombinedInnoListingsBytes;
        try
        {
            for (var i = 0; i < variants.Length; i++)
            {
                using var listing = await ReadToolOutputAsync(innoextract,
                    [.. variants[i], "--dump", "--list-sizes", "--list-checksums", "--", installer],
                    Math.Min(MaxListingBytes, remainingBytes), ct).ConfigureAwait(false);
                remainingBytes -= (int)listing.Length;
                using var reader = new StreamReader(listing, new UTF8Encoding(false, true));
                fileList.AddLanguage(reader, name, candidates[i], ct);
            }
        }
        catch (Exception ex) when ((common != null || supportOnly) && IsSupportMetadataFailure(ex, callerToken))
        {
            log($"[Package files] GOG support declarations could not be verified: {ex.Message}");
            fileList.SupportCopies = GogSupportCopies.Unreadable();
            return new(common, fileList);
        }

        if (scriptFound || fileList.HasScript)
        {
            try
            {
                fileList.SupportCopies = await ReadInnoScriptAsync(innoextract, installer, scriptName, gameId,
                    variants[0], fileList.CommonScript, ct).ConfigureAwait(false);
                if (fileList.SupportCopies.HasCopies)
                {
                    for (var i = 0; i < variants.Length; i++)
                    {
                        using var listing = await ReadToolOutputAsync(innoextract,
                            [.. variants[i].Where(option => option != "--exclude-temp"), "--list-sizes",
                                "--list-checksums", "--include", "/app/__support", "--include", "/__support", "--", installer],
                            Math.Min(MaxListingBytes, remainingBytes), ct).ConfigureAwait(false);
                        remainingBytes -= (int)listing.Length;
                        using var reader = new StreamReader(listing, new UTF8Encoding(false, true));
                        fileList.AddTemporarySupport(reader, candidates[i], ct);
                    }
                }
            }
            catch (Exception ex) when (IsSupportMetadataFailure(ex, callerToken))
            {
                log($"[Package files] GOG support declarations could not be verified: {ex.Message}");
                fileList.SupportCopies = GogSupportCopies.Unreadable();
            }
        }
        return supportOnly || common != null || fileList.Count > 0 ? new(common, fileList) : null;
    }

    private static bool IsSupportMetadataFailure(Exception ex, CancellationToken callerToken) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or DecoderFallbackException or Win32Exception
        || ex is OperationCanceledException && !callerToken.IsCancellationRequested;

    private static Dictionary<string, long> ReadInnoInventory(Stream listing, CancellationToken ct)
    {
        using var reader = new StreamReader(listing, new UTF8Encoding(false, true));
        var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            ct.ThrowIfCancellationRequested();
            // Innoextract lists explicit directories without a size, even with --list-sizes.
            if (line.EndsWith('/') && GogPackageHashDb.NormalizeRelativePath(line[..^1]) != null)
                continue;

            var separator = line.IndexOf(' ');
            if (separator <= 0 ||
                !long.TryParse(line.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var size))
            {
                throw new InvalidDataException("Unexpected entry in the Inno Setup archive inventory.");
            }

            var path = GogPackageHashDb.NormalizeRelativePath(line[(separator + 1)..]);
            if (path != null && !sizes.TryAdd(path, size))
                throw new InvalidDataException("Duplicate path in the Inno Setup archive inventory.");
        }
        return sizes;
    }

    private static async Task<GogSupportCopies> ReadInnoScriptAsync(string tool, string installer, string name,
        string gameId, string[] options, GogFileContent? expected, CancellationToken ct)
    {
        if (expected is not { Size: > 0 and <= GogSupportCopies.MaximumScriptBytes })
            return GogSupportCopies.Unreadable();

        var output = Directory.CreateTempSubdirectory("retromind-gog-script-").FullName;
        try
        {
            using var extracted = await ReadToolOutputAsync(tool, [.. options, "--extract", "--include", "/" + name,
                "--include", "/app/" + name, "--output-dir", output, "--", installer], MaxListingBytes, ct)
                .ConfigureAwait(false);
            var paths = new[] { name, "app/" + name };
            var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
            var files = paths.Select(path => GogPackageHashDb.GetRegularFile(output, path, directories))
                .OfType<FileInfo>().ToArray();
            if (files.Length != 1 || !await GogFileContent.MatchesAsync(files[0], [expected], ct).ConfigureAwait(false))
                return GogSupportCopies.Unreadable();

            using var stream = files[0].OpenRead();
            return GogSupportCopies.Read(stream, gameId, ct);
        }
        finally
        {
            GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(output);
        }
    }

    private static async Task<GogPackageHashDb?> TryReadInnoHashDbAsync(
        string innoextract, string installer, string name, string[] options,
        Dictionary<string, long> sizes, CancellationToken ct)
    {
        if (!sizes.TryGetValue(name, out var expectedSize) || expectedSize is <= 0 or > MaxHashDbBytes ||
            sizes.Keys.Any(path => path != name && path.Split('/').Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        // innoextract can write a single selected entry, but cannot stream it to stdout.
        var output = Directory.CreateTempSubdirectory("retromind-hashdb-").FullName;
        try
        {
            using var extractLog = await ReadToolOutputAsync(innoextract,
                [.. options, "--extract", "--include", name, "--output-dir", output, "--", installer],
                MaxListingBytes, ct).ConfigureAwait(false);
            var file = new FileInfo(Path.Combine(output, name));
            if (file.LinkTarget != null || !file.Exists || file.Length != expectedSize)
                throw new InvalidDataException("Extracted GOG HashDB does not match the Inno Setup archive inventory.");

            using var hashDb = file.OpenRead();
            return GogPackageHashDb.Read(hashDb, name, sizes);
        }
        finally
        {
            GogInstallDirectorySafety.DeleteDirectoryTreeWithoutFollowingLinks(output);
        }
    }

    private static bool IsCompanionPart(string fileName, string stem)
    {
        if (!fileName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            return false;

        var name = fileName.AsSpan(0, fileName.Length - 4);
        if (name.Equals(stem, StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.Length <= stem.Length + 1 || name[stem.Length] != '-' ||
            !name.StartsWith(stem, StringComparison.OrdinalIgnoreCase))
            return false;

        foreach (var digit in name[(stem.Length + 1)..])
        {
            if (!char.IsAsciiDigit(digit))
                return false;
        }

        return true;
    }

    private static bool IsRar(string path)
    {
        using var archive = File.OpenRead(path);
        Span<byte> header = stackalloc byte[7];
        return archive.ReadAtLeast(header, header.Length, false) == header.Length &&
               header[..6].SequenceEqual("Rar!\x1a\x07"u8) && header[6] is 0 or 1;
    }

    private static bool ReadArchiveInventory(
        StreamReader reader, string name, Dictionary<string, long> sizes, string archive,
        Dictionary<string, string> archiveFiles)
    {
        string? path = null;
        long length = -1;
        var file = false;
        var hashDb = false;
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0)
            {
                AddEntry();
                path = null;
                length = -1;
                file = false;
            }
            else if (line.StartsWith("Path = ", StringComparison.Ordinal))
            {
                if (path != null)
                    throw new InvalidDataException("Ambiguous path in the GOG archive inventory.");
                path = line[7..].Replace('\\', '/');
            }
            else if (line.StartsWith("Size = ", StringComparison.Ordinal))
            {
                if (!long.TryParse(line.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out length))
                    throw new InvalidDataException("Invalid file size in the GOG archive inventory.");
            }
            else if (line == "Folder = -")
            {
                file = true;
            }
        }

        AddEntry();
        return hashDb;

        void AddEntry()
        {
            if (!file || path == null)
                return;

            if (Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                if (hashDb || path != "game/" + name || length is <= 0 or > MaxHashDbBytes)
                    throw new InvalidDataException("Unexpected or duplicate HashDB in the GOG archive.");
                hashDb = true;
            }

            if (path.StartsWith("game/", StringComparison.Ordinal))
            {
                var relative = GogPackageHashDb.NormalizeRelativePath(path[5..]);
                if (relative == null || length < 0 || !sizes.TryAdd(relative, length))
                    throw new InvalidDataException("Invalid or duplicate game file in the GOG archive inventory.");
                archiveFiles.Add(relative, archive);
            }
        }
    }

    private static async Task<MemoryStream> ReadToolOutputAsync(
        string executable, IReadOnlyList<string> arguments, int limit, CancellationToken ct)
    {
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        HostProcessEnvironmentSanitizer.Sanitize(start);
        AppImageToolResolver.ConfigureBundledToolEnvironment(start, executable);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException("Could not start the archive reader.");
        process.StandardInput.Close();
        using var output = new MemoryStream();
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            var buffer = new byte[16 * 1024];
            var source = process.StandardOutput.BaseStream;
            int size;
            while ((size = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
            {
                if (output.Length + size > limit)
                    throw new InvalidDataException("GOG archive metadata exceeds the supported size.");
                output.Write(buffer, 0, size);
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new InvalidDataException($"Archive reader exited with code {process.ExitCode}.");

            return new MemoryStream(output.GetBuffer(), 0, (int)output.Length, writable: false);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { /* Process exited before the kill. */ }
            }
        }
    }
}
