using System.Text.Json;

namespace Retromind.Services.Stores.Itch;

internal static class ItchJson
{
    internal static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    internal static string? Text(JsonElement value, string name)
    {
        var field = Field(value, name);
        return field.ValueKind == JsonValueKind.String ? field.GetString() : null;
    }

    internal static long Number(JsonElement value, string name)
    {
        var field = Field(value, name);
        return field.ValueKind == JsonValueKind.Number && field.TryGetInt64(out var number) ? number : 0;
    }

    internal static JsonElement[] Items(JsonElement value, string name)
    {
        var field = Field(value, name);
        if (field.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return [];
        if (field.ValueKind != JsonValueKind.Array)
            throw new ItchException(ItchFailure.Catalog);
        var items = new JsonElement[field.GetArrayLength()];
        var index = 0;
        foreach (var item in field.EnumerateArray())
            items[index++] = item;
        return items;
    }
}
