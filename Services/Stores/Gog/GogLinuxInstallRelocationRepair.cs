using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Gog;

internal static partial class GogLinuxInstallRelocationRepair
{
    private const string MojoDirectory = ".mojosetup";
    private const string ManifestDirectory = ".mojosetup/manifest";

    [GeneratedRegex("\\broot\\s*=\\s*\"((?:[^\"\\\\]|\\\\[\"\\\\])*)\"")]
    private static partial Regex LuaRootRegex();

    // Skip comments, CDATA and processing instructions. Only capture plain file-entry text.
    [GeneratedRegex("""
        <!--.*?-->|<!\[CDATA\[.*?\]\]>|<\?.*?\?>|
        <(?<element>[^\s<>=!?/"'&]+)
        (?:[\x20\t\r\n]+(?<attribute>[^\s<>=!?/"'&]+)[\x20\t\r\n]*=[\x20\t\r\n]*
           (?:"(?<value>[^"<]*)"|'(?<value>[^'<]*)'))*
        [\x20\t\r\n]*(?:/>|>(?:(?<filePath>[^<]+)(?=</file[\x20\t\r\n]*>))?)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.Singleline)]
    private static partial Regex XmlMarkupRegex();

    [GeneratedRegex(@"&(?!#|[^\s&<>;]+;)")]
    private static partial Regex LiteralAmpersandRegex();

    internal static int RepairFromManifest(string installRoot) =>
        RepairFromManifest(StoreMutationSafety.CaptureInstallDirectory(installRoot, removeRoot: false), CancellationToken.None);

    internal static int RepairFromManifest(StoreDirectoryDeletionHelper.DirectoryIdentity install, CancellationToken ct) =>
        Repair(install, install.Path, null, ct);

    internal static int RepairInstallerOutput(StoreDirectoryDeletionHelper.DirectoryIdentity source, string destination,
        string installerRoot, CancellationToken ct) => Repair(source, destination, NormalizeRoot(installerRoot), ct);

    private static int Repair(StoreDirectoryDeletionHelper.DirectoryIdentity install, string destination,
        string? previousRoot, CancellationToken ct)
    {
        var tree = GogLinuxInstallTree.Inspect(install, ct, MojoDirectory, allowLinks: false);
        if (tree.Get(MojoDirectory) == null)
            return 0;
        tree.RequireSingleLinks();

        var files = new List<(string Name, GogLinuxInstallTree.Entry Entry, string Text, string? Root)>();
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, entry) in tree.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (!entry.Identity.IsRegularFile)
                continue;
            var extension = Path.GetExtension(name).ToLowerInvariant();
            var isManifest = Path.GetDirectoryName(name) == ManifestDirectory && extension is ".xml" or ".lua";
            if (!isManifest && extension != ".desktop")
                continue;

            tree.Verify(name, entry);
            var text = File.ReadAllText(tree.FullPath(name));
            var root = isManifest ? ReadManifestRoot(text, extension, tree.FullPath(name)) : null;
            if (root != null)
                roots.Add(root);
            files.Add((name, entry, text, root));
        }

        if (roots.Count == 0)
            throw new IOException($"No readable MojoSetup product manifest was found in '{tree.FullPath(ManifestDirectory)}'.");
        roots.Remove(destination);
        if (previousRoot != null && roots.Any(root => root != previousRoot))
            throw new IOException($"MojoSetup refers to an unexpected former game directory in '{install.Path}'.");
        if (roots.Count > 1)
            throw new IOException($"MojoSetup refers to conflicting former game directories in '{install.Path}'.");
        if (roots.Count == 0)
            return 0;

        var old = roots.Single();
        var changed = new List<(string Name, GogLinuxInstallTree.Entry Entry, string Original, string Updated, bool IsManifest)>();
        foreach (var (name, entry, text, root) in files)
        {
            ct.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(name).ToLowerInvariant();
            var candidates = extension switch
            {
                ".xml" => XmlPathSpellings(text, old),
                ".lua" => new[] { EscapeLua(old), old },
                _ => new[] { old }
            };
            var replacement = extension switch
            {
                ".xml" => SecurityElement.Escape(destination)!,
                ".lua" => EscapeLua(destination),
                _ => destination
            };
            var pattern = $"(?<![\\w/.-])(?:{string.Join('|', candidates.Distinct().Select(Regex.Escape))})(?=$|[/\\s\"'<>,;])";
            var updated = Regex.Replace(text, pattern, _ => replacement);
            if (updated != text)
            {
                if (extension is ".xml" or ".lua" && ReadManifestRoot(updated, extension, tree.FullPath(name)) != destination)
                    throw new IOException($"MojoSetup still references an unexpected directory in '{tree.FullPath(name)}'.");
                changed.Add((name, entry, text, updated, root != null));
            }
            else if (root == old)
                throw new IOException($"MojoSetup could not relocate the product root in '{tree.FullPath(name)}'.");
        }

        // Keep the former root available in the manifests until the dependent metadata has been updated.
        foreach (var (name, entry, original, updated, _) in changed.OrderBy(file => file.IsManifest))
        {
            ct.ThrowIfCancellationRequested();
            WriteAllTextAtomic(tree, name, entry, original, updated, ct);
        }
        return changed.Count;
    }

    private static string ReadManifestRoot(string text, string extension, string path)
    {
        try
        {
            if (extension == ".xml")
            {
                var roots = ParseXmlManifest(text).Descendants("product").Select(product => (string?)product.Attribute("root"))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if (roots is [string root])
                    return NormalizeRoot(root);
            }
            else
            {
                var matches = LuaRootRegex().Matches(text);
                if (matches.Count == 1)
                    return NormalizeRoot(matches[0].Groups[1].Value.Replace("\\\"", "\"", StringComparison.Ordinal)
                        .Replace("\\\\", "\\", StringComparison.Ordinal));
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or IOException)
        {
            throw new IOException($"Invalid MojoSetup product manifest '{path}'.", ex);
        }
        throw new IOException($"Could not determine the MojoSetup product root in '{path}'.");
    }

    private static XDocument ParseXmlManifest(string text)
    {
        try
        {
            return LoadXmlManifest(text);
        }
        catch (XmlException) when (text.Contains('&'))
        {
            // Some MojoSetup installers emit literal ampersands in attributes and file paths.
            // Leave reference-like text to the XML reader and normalize only the copy used to read the root.
            var escaped = XmlMarkupRegex().Replace(text, EscapeLiteralManifestAmpersands);
            if (escaped == text)
                throw;
            return LoadXmlManifest(escaped);
        }
    }

    private static XDocument LoadXmlManifest(string text)
    {
        using var source = new StringReader(text);
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        return XDocument.Load(reader);
    }

    private static string EscapeLiteralManifestAmpersands(Match tag)
    {
        StringBuilder? edited = null;
        var filePath = tag.Groups["filePath"];
        if (filePath.Success && tag.Groups["element"].ValueSpan.SequenceEqual("file"))
            Escape(filePath);

        var values = tag.Groups["value"].Captures;
        for (var index = values.Count - 1; index >= 0; index--)
            Escape(values[index]);
        return edited?.ToString() ?? tag.Value;

        // Apply replacements from right to left to keep the offsets in the original match.
        void Escape(Capture value)
        {
            if (value.ValueSpan.IndexOf('&') < 0)
                return;
            var escaped = LiteralAmpersandRegex().Replace(value.Value, "&amp;");
            if (escaped == value.Value)
                return;
            edited ??= new StringBuilder(tag.Value);
            edited.Remove(value.Index - tag.Index, value.Length).Insert(value.Index - tag.Index, escaped);
        }
    }

    private static IEnumerable<string> XmlPathSpellings(string text, string path)
    {
        yield return SecurityElement.Escape(path)!;
        yield return WebUtility.HtmlEncode(path);
        yield return path;

        // A manifest can spell its root with numeric references or a mix of escaped and literal characters.
        foreach (Match tag in XmlMarkupRegex().Matches(text))
        {
            if (!tag.Groups["element"].ValueSpan.SequenceEqual("product"))
                continue;
            var attributes = tag.Groups["attribute"].Captures;
            var values = tag.Groups["value"].Captures;
            for (var index = 0; index < attributes.Count; index++)
            {
                if (attributes[index].ValueSpan.SequenceEqual("root") && WebUtility.HtmlDecode(values[index].Value) == path)
                    yield return values[index].Value;
            }
        }
    }

    private static string NormalizeRoot(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            throw new IOException("A MojoSetup product root is not an absolute path.");
        var rooted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetPathRoot(rooted) == rooted)
            throw new IOException("A MojoSetup product root points to the filesystem root.");
        return rooted;
    }

    private static string EscapeLua(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("\"", "\\\"", StringComparison.Ordinal);

    private static void WriteAllTextAtomic(GogLinuxInstallTree tree, string relative, GogLinuxInstallTree.Entry entry,
        string original, string content, CancellationToken ct)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(relative)!, $".retromind-gog-{Guid.NewGuid():N}.tmp");
        GogLinuxInstallTree.Entry? tempEntry = null;
        try
        {
            tree.Verify(relative, entry);
            var mode = File.GetUnixFileMode(tree.FullPath(relative));
            tree.Verify(temporary, null);
            using (var stream = new FileStream(tree.FullPath(temporary), FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                tree.Remember(temporary);
                tempEntry = tree.Get(temporary);
                using var writer = new StreamWriter(stream, new UTF8Encoding(false));
                writer.Write(content);
            }

            tree.Verify(temporary, tempEntry);
            File.SetUnixFileMode(tree.FullPath(temporary), mode);
            tree.Verify(relative, entry);
            if (File.ReadAllText(tree.FullPath(relative)) != original)
                throw new IOException($"MojoSetup metadata changed during repair: '{tree.FullPath(relative)}'.");
            tree.Verify(temporary, tempEntry);
            tree.Verify(relative, entry);
            ct.ThrowIfCancellationRequested();
            if (!LinuxFileSystemHelper.TryRename(tree.FullPath(temporary), tree.FullPath(relative)))
                throw new IOException($"Could not publish MojoSetup metadata '{tree.FullPath(relative)}'.");
            tempEntry = null;
        }
        finally
        {
            if (tempEntry != null)
            {
                try
                {
                    tree.Verify(temporary, tempEntry);
                    File.Delete(tree.FullPath(temporary));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A changed temporary entry is not ours to unlink.
                }
            }
        }
    }
}
