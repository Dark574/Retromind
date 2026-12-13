using System;
using System.Linq;

namespace Retromind.Services.Stores.Itch;

internal enum ItchCollectionMode { None, All, Selected }

internal sealed record ItchCollectionPreference(ItchCollectionMode Mode, long[] Ids)
{
    internal static ItchCollectionPreference Disabled { get; } = new(ItchCollectionMode.None, []);

    internal ItchCollectionPreference Normalize() => Enum.IsDefined(Mode)
        ? this with { Ids = (Ids ?? []).Where(id => id > 0).Distinct().Order().ToArray() }
        : Disabled;
}
