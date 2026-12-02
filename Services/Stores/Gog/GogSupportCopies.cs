using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogFileContent(long Size, string Algorithm, string Digest)
{
    internal static async Task<bool> MatchesAsync(FileInfo file, IEnumerable<GogFileContent> candidates,
        CancellationToken ct)
    {
        foreach (var group in candidates.Where(candidate => candidate.Size == file.Length)
                     .GroupBy(candidate => candidate.Algorithm))
        {
            await using var stream = file.OpenRead();
            var digest = group.Key switch
            {
                "MD5" => await MD5.HashDataAsync(stream, ct).ConfigureAwait(false),
                "SHA-1" => await SHA1.HashDataAsync(stream, ct).ConfigureAwait(false),
                _ => await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)
            };
            var hex = Convert.ToHexString(digest);
            if (group.Any(candidate => candidate.Digest == hex))
                return true;
        }

        return false;
    }
}

internal sealed record GogFileVerification(int Total, int Checked, int Direct, int Replacements,
    int Missing, int Mismatched, bool Uncertain, string? Failure = null)
{
    internal int Verified => Direct + Replacements;
    internal bool Complete => !Uncertain && Failure == null && Total > 0 && Total == Verified;

    internal string Describe() =>
        $"Checked {Checked} of {Total}; direct matches {Direct}; verified support copies {Replacements}; " +
        $"missing required {Missing}; unexplained discrepancies {Mismatched}; not checked {Total - Checked}; " +
        $"checked without confirmation {Checked - Verified - Missing - Mismatched}. " +
        (Failure != null ? "Verification stopped at the first required-file error."
            : Complete ? "Verification complete." : "Installation not fully verified.") +
        (Uncertain ? " The setup actions or required files could not be fully verified." : "");
}

internal sealed class GogSupportCopies
{
    internal const int MaximumScriptBytes = 256 * 1024;
    private const int MaximumActions = 128;
    private const int MaximumCopyEntries = 16384;
    private readonly List<Copy> _actions = [];
    private string? _scriptPath;
    internal bool Uncertain { get; private set; }
    internal bool HasCopies => _actions.Count > 0;
    internal static GogSupportCopies Unreadable() => new() { Uncertain = true };

    internal static GogSupportCopies Read(Stream stream, string gameId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (stream.Length is <= 0 or > MaximumScriptBytes)
            return Unreadable();

        try
        {
            using var document = JsonDocument.Parse(stream,
                new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (GetString(root, "productId") != gameId || !TryGet(root, "actions", JsonValueKind.Array, out var actions) ||
                actions.GetArrayLength() > MaximumActions)
                return Unreadable();

            var script = new GogSupportCopies { _scriptPath = $"goggame-{gameId}.script" };
            foreach (var entry in actions.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (!TryGet(entry, "install", JsonValueKind.Object, out var install))
                {
                    script.Uncertain = true;
                    continue;
                }

                switch (GetString(install, "action"))
                {
                    // These declarative actions write registry entries, compatibility databases or shortcuts.
                    case "installSDB" or "setRegistry" or "delRegistry" or "savePath" or "createShortcut":
                        break;
                    case "supportData" when TryReadCopy(entry, install, out var copy):
                        script._actions.Add(copy);
                        break;
                    default:
                        script.Uncertain = true;
                        break;
                }
            }
            return script;
        }
        catch (JsonException)
        {
            return Unreadable();
        }
    }

    private static bool TryReadCopy(JsonElement entry, JsonElement install, out Copy copy)
    {
        copy = null!;
        if (entry.EnumerateObject().Any(property => property.Name is not ("name" or "install" or "uninstall" or "languages")) ||
            install.EnumerateObject().Any(property => property.Name is not ("action" or "arguments")) ||
            !TryGet(install, "arguments", JsonValueKind.Object, out var args) ||
            args.EnumerateObject().Any(property => property.Name is not ("source" or "target" or "type" or "overwrite")) ||
            !TryGet(entry, "languages", JsonValueKind.Array, out var languages) ||
            languages.GetArrayLength() is 0 or > 64)
            return false;

        var type = GetString(args, "type")?.ToLowerInvariant();
        var source = ReadPath(GetString(args, "source"), "{supportDir}", allowRoot: type == "folder");
        var target = ReadPath(GetString(args, "target"), "{app}", allowRoot: type == "folder");
        if (type is not ("file" or "folder") || source == null || target == null ||
            !args.TryGetProperty("overwrite", out var overwrite) ||
            overwrite.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return false;

        var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var language in languages.EnumerateArray())
        {
            if (language.ValueKind != JsonValueKind.String ||
                language.GetString() is not { Length: > 0 and <= 32 } name ||
                name != "*" && !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
            selected.Add(name);
        }

        copy = new(source.Length == 0 ? "__support" : "__support/" + source,
            target, type == "folder", overwrite.GetBoolean(), selected);
        return true;
    }

    private static string? ReadPath(string? value, string root, bool allowRoot)
    {
        if (value == null || value.Length > 1024)
            return null;
        value = value.Replace('\\', '/');
        if (value.Equals(root, StringComparison.OrdinalIgnoreCase))
            return allowRoot ? string.Empty : null;
        if (!value.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            return null;
        var relative = value[(root.Length + 1)..];
        return relative.Contains('{') || relative.Contains('}') ? null : GogPackageHashDb.NormalizeRelativePath(relative);
    }

    internal bool MayReadSource(string path) => _actions.Any(action => action.Includes(path));

    internal Expectations Resolve(IReadOnlyList<Variant> variants, ISet<string> installed,
        IEnumerable<string> basePaths, CancellationToken ct)
    {
        var incomplete = Uncertain;
        if (!HasCopies)
            return new(new(StringComparer.Ordinal), incomplete);
        var known = variants.SelectMany(variant => variant.Paths).ToHashSet(StringComparer.Ordinal);
        known.IntersectWith(installed);
        var possible = variants.Where(variant => known.IsSubsetOf(variant.Paths)).ToArray();
        if (possible.Length == 0)
            return new(new(StringComparer.Ordinal), true);

        var destinations = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in basePaths)
            destinations.TryAdd(name, name);
        var combined = new Dictionary<string, FinalCopy>(StringComparer.Ordinal);
        var entries = 0;
        var observedScript = _scriptPath != null && installed.Contains(_scriptPath);
        var knownLanguages = variants.Select(variant => variant.Language).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var variant in variants)
            if (LanguageAliases.TryGetValue(variant.Language, out var alias))
                knownLanguages.Add(alias);

        foreach (var variant in possible)
        {
            ct.ThrowIfCancellationRequested();
            var plan = new Dictionary<string, FinalCopy>(StringComparer.Ordinal);
            foreach (var action in _actions)
            {
                ct.ThrowIfCancellationRequested();
                var applies = action.Languages.Contains("*") || action.Languages.Contains(variant.Language) ||
                              LanguageAliases.TryGetValue(variant.Language, out var alias) && action.Languages.Contains(alias);
                var unspecifiedLanguage = !applies && (variant.Language.Length == 0 ||
                    !action.Languages.IsSubsetOf(knownLanguages));
                if (!applies && !unspecifiedLanguage)
                    continue;

                var found = false;
                foreach (var (source, content) in variant.Sources)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!action.Includes(source))
                        continue;
                    found = true;
                    if (++entries > MaximumCopyEntries)
                        return new(new(StringComparer.Ordinal), true);
                    var target = action.Folder
                        ? (action.Target.Length == 0 ? "" : action.Target + "/") + source[(action.Source.Length + 1)..]
                        : action.Target;
                    if (GogInnoFileList.IsSetupSupportFile(target, "") ||
                        target.EndsWith(".hashdb", StringComparison.OrdinalIgnoreCase) ||
                        target.EndsWith(".script", StringComparison.OrdinalIgnoreCase) ||
                        destinations.TryGetValue(target, out var spelling) && spelling != target)
                    {
                        incomplete = true;
                        continue;
                    }
                    destinations.TryAdd(target, target);
                    plan.TryGetValue(target, out var previous);
                    if (!action.Overwrite && (installed.Contains(target) || previous is { KeepsOriginal: false }))
                        continue;
                    if (observedScript && installed.Contains(source) && !unspecifiedLanguage && action.Overwrite)
                        plan[target] = new([content], KeepsOriginal: false);
                    else
                        plan[target] = new([.. previous?.Contents ?? [], content],
                            KeepsOriginal: previous?.KeepsOriginal ?? true, Uncertain: true);
                }
                if (!found)
                    incomplete = true;
            }

            foreach (var (target, outcome) in plan)
            {
                if (combined.TryGetValue(target, out var existing))
                    combined[target] = new([.. existing.Contents, .. outcome.Contents],
                        existing.KeepsOriginal || outcome.KeepsOriginal, existing.Uncertain || outcome.Uncertain,
                        existing.LanguageCount + 1);
                else
                    combined.Add(target, outcome);
            }
        }

        return new(combined.ToDictionary(pair => pair.Key, pair =>
        {
            var outcome = pair.Value;
            var contents = outcome.Contents.Distinct().ToArray();
            var keepsOriginal = outcome.KeepsOriginal || outcome.LanguageCount < possible.Length;
            return new FinalCopy(contents, keepsOriginal, outcome.Uncertain || keepsOriginal || contents.Length != 1);
        }, StringComparer.Ordinal), incomplete);
    }

    private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["english"] = "en-US", ["german"] = "de-DE", ["french"] = "fr-FR", ["italian"] = "it-IT",
        ["spanish"] = "es-ES", ["russian"] = "ru-RU", ["polish"] = "pl-PL", ["brazilian"] = "pt-BR",
        ["chinese"] = "zh-CN", ["japanese"] = "ja-JP", ["korean"] = "ko-KR"
    };

    private static string? GetString(JsonElement obj, string property) =>
        TryGet(obj, property, JsonValueKind.String, out var value) ? value.GetString() : null;

    private static bool TryGet(JsonElement obj, string property, JsonValueKind kind, out JsonElement value)
    {
        value = default;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(property, out value) && value.ValueKind == kind;
    }

    private sealed record Copy(string Source, string Target, bool Folder, bool Overwrite, HashSet<string> Languages)
    {
        internal bool Includes(string path) => Folder
            ? path.StartsWith(Source + "/", StringComparison.Ordinal)
            : path == Source;
    }

    internal sealed record Variant(string Language, Dictionary<string, GogFileContent> Sources, ISet<string> Paths);

    internal sealed record FinalCopy(IReadOnlyList<GogFileContent> Contents, bool KeepsOriginal,
        bool Uncertain = false, int LanguageCount = 1);

    internal sealed record Expectations(Dictionary<string, FinalCopy> Files, bool Uncertain)
    {
        internal static Expectations Empty { get; } = new(new(StringComparer.Ordinal), false);
        internal bool Incomplete => Uncertain || Files.Values.Any(copy => copy.Uncertain);
    }

    internal enum Check { Direct, VerifiedCopy, PossibleCopy, Missing, Mismatch, Unreadable }

    internal static async Task<Check> CheckAsync(FileInfo? file, FinalCopy copy, CancellationToken ct)
    {
        if (file == null)
            return copy.KeepsOriginal ? Check.Direct : Check.Missing;

        try
        {
            if (await GogFileContent.MatchesAsync(file, copy.Contents, ct).ConfigureAwait(false))
                return copy.Uncertain ? Check.PossibleCopy : Check.VerifiedCopy;
            return copy.KeepsOriginal ? Check.Direct : Check.Mismatch;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Check.Unreadable;
        }
    }
}
