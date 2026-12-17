using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Retromind.Models;

internal sealed class GogArchiveColumnWidthsConverter : JsonConverter<double[]>
{
    public override double[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        // A malformed layout preference should not invalidate the user's other settings.
        using var entry = JsonDocument.ParseValue(ref reader);
        var root = entry.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() is not (4 or 5 or 6))
            return null;

        var widths = new double[root.GetArrayLength()];
        var index = 0;
        foreach (var value in root.EnumerateArray())
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var width) || !double.IsFinite(width))
                return null;
            widths[index++] = width;
        }
        return widths;
    }

    public override void Write(Utf8JsonWriter writer, double[] value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, options);
}
