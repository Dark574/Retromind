using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.LocalArchive;

internal enum LocalArchiveGameKind { Invalid, Gog, Itch, Local, Library }

internal readonly record struct LocalArchiveGameKey(LocalArchiveGameKind Kind, Guid? Archive, string Id);

// An optional presentation relationship. The package's registration, receipt,
// installation revision and actual installation target have their own identities.
[JsonConverter(typeof(LocalArchiveGameLinkConverter))]
internal sealed record LocalArchiveGameLink
{
    private LocalArchiveGameLink(LocalArchiveGameKey key, string? titleHint = null)
    {
        Key = key;
        TitleHint = titleHint;
    }

    internal LocalArchiveGameKey Key { get; }
    internal string? TitleHint { get; }
    internal static readonly LocalArchiveGameLink Invalid = new(new LocalArchiveGameKey(LocalArchiveGameKind.Invalid, null, ""));
    internal bool IsValid => Key.Kind != LocalArchiveGameKind.Invalid;

    internal static LocalArchiveGameLink? TryCreate(LocalArchiveGameKind kind, Guid? archive, string? id, string? title = null)
    {
        if (!LocalArchiveManifest.IsLabel(id, 256) || !LocalArchiveManifest.OptionalLabel(title, 256))
            return null;
        switch (kind)
        {
            case LocalArchiveGameKind.Library:
                if (archive != null) return null;
                // Library IDs have always been strings. Compare their existing IDs exactly.
                break;
            case LocalArchiveGameKind.Gog:
                if (archive is null || archive == Guid.Empty || !GogInstallService.IsArchiveProductId(id)) return null;
                break;
            case LocalArchiveGameKind.Itch:
                if (archive is null || archive == Guid.Empty ||
                    !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number <= 0 ||
                    id != number.ToString(CultureInfo.InvariantCulture)) return null;
                break;
            case LocalArchiveGameKind.Local:
                if (archive is null || archive == Guid.Empty || !Guid.TryParseExact(id, "N", out var product) ||
                    product == Guid.Empty) return null;
                id = product.ToString("N");
                break;
            default:
                return null;
        }
        return new(new(kind, archive, id!), title);
    }
}

// A damaged optional relationship must not hide an otherwise valid package or
// turn into a different game's identity. Preserve an explicit invalid marker
// until the user clears or replaces it. Invalid manifest JSON still fails normally.
internal sealed class LocalArchiveGameLinkConverter : JsonConverter<LocalArchiveGameLink>
{
    public override LocalArchiveGameLink Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var value = document.RootElement;
        if (value.ValueKind != JsonValueKind.Object || !ReadString("kind", out var kindText) ||
            !Enum.TryParse<LocalArchiveGameKind>(kindText, ignoreCase: true, out var kind) ||
            !string.Equals(kindText, kind.ToString(), StringComparison.OrdinalIgnoreCase) || !ReadString("id", out var id) ||
            !ReadString("titleHint", out var title))
            return LocalArchiveGameLink.Invalid;
        Guid? archive = null;
        if (value.TryGetProperty("archive", out var archiveValue))
        {
            if (archiveValue.ValueKind != JsonValueKind.String || !archiveValue.TryGetGuid(out var parsed))
                return LocalArchiveGameLink.Invalid;
            archive = parsed;
        }
        return LocalArchiveGameLink.TryCreate(kind, archive, id, title) ?? LocalArchiveGameLink.Invalid;

        bool ReadString(string name, out string? text)
        {
            text = null;
            if (!value.TryGetProperty(name, out var property)) return true;
            if (property.ValueKind != JsonValueKind.String) return false;
            text = property.GetString();
            return !string.IsNullOrEmpty(text);
        }
    }

    public override void Write(Utf8JsonWriter writer, LocalArchiveGameLink value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", (value.IsValid ? value.Key.Kind : LocalArchiveGameKind.Invalid).ToString().ToLowerInvariant());
        if (value.IsValid)
        {
            if (value.Key.Archive is { } archive) writer.WriteString("archive", archive);
            writer.WriteString("id", value.Key.Id);
            if (value.TitleHint != null) writer.WriteString("titleHint", value.TitleHint);
        }
        writer.WriteEndObject();
    }
}
