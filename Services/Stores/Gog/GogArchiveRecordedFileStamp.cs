using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Gog;

// Only the installer-part stamp in a GOG package receipt has historical field presence.
[JsonConverter(typeof(GogArchiveRecordedFileStampConverter))]
internal readonly record struct GogArchiveRecordedFileStamp(FileStamp Stamp, bool HasMode)
{
    internal bool MatchesLocalObservation(FileStamp current) =>
        SameLocalIdentity(Stamp.Identity, current.Identity) &&
        (!HasMode || Stamp.Mode == current.Mode) &&
        (current with { Identity = Stamp.Identity, Mode = Stamp.Mode }) == Stamp;

    internal static bool SameLocalIdentity(EntryIdentity recorded, EntryIdentity current) =>
        (recorded with { MountId = current.MountId }) == current;
}

internal sealed class GogArchiveRecordedFileStampConverter : JsonConverter<GogArchiveRecordedFileStamp>
{
    public override GogArchiveRecordedFileStamp Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var element = document.RootElement;
        var stamp = element.Deserialize<FileStamp>(options);
        if (((int)stamp.Mode & ~0x0fff) != 0)
            throw new JsonException("Invalid GOG package receipt file mode.");

        return new(stamp, element.TryGetProperty(ModeName(options), out _));
    }

    public override void Write(Utf8JsonWriter writer, GogArchiveRecordedFileStamp value, JsonSerializerOptions options)
    {
        if (value.HasMode)
        {
            JsonSerializer.Serialize(writer, value.Stamp, options);
            return;
        }

        var mode = ModeName(options);
        writer.WriteStartObject();
        foreach (var property in JsonSerializer.SerializeToElement(value.Stamp, options).EnumerateObject())
            if (!property.NameEquals(mode))
                property.WriteTo(writer);
        writer.WriteEndObject();
    }

    private static string ModeName(JsonSerializerOptions options) =>
        options.PropertyNamingPolicy?.ConvertName(nameof(FileStamp.Mode)) ?? nameof(FileStamp.Mode);
}
