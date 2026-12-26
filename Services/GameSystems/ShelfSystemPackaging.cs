using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Retromind.Models;

namespace Retromind.Services.GameSystems;

internal readonly record struct ShelfGamePackage(
    ShelfPackageKind Kind, ShelfPackageFormat Format = ShelfPackageFormat.Default,
    string? PlasticColor = null, double? Thickness = null);

internal static class ShelfSystemPackaging
{
    internal static IReadOnlyDictionary<string, ShelfGamePackage> Bundled { get; } = Build();

    internal static IReadOnlyList<ShelfPackageKind> Models { get; } = Array.AsReadOnly<ShelfPackageKind>(
    [
        ShelfPackageKind.Carton, ShelfPackageKind.BigBox, ShelfPackageKind.Jewel, ShelfPackageKind.Landscape,
        ShelfPackageKind.DoubleJewel, ShelfPackageKind.Dvd, ShelfPackageKind.BluRay, ShelfPackageKind.SmallPlastic,
        ShelfPackageKind.SlimPlastic, ShelfPackageKind.Cassette, ShelfPackageKind.Universal
    ]);

    private static readonly HashSet<ShelfPackageKind> GameModels = new(Models);

    internal static bool IsGameModel(ShelfPackageKind kind) => GameModels.Contains(kind);

    internal static ShelfGamePackage DefaultFor(string id) =>
        Bundled.TryGetValue(id, out var package) ? package : new(ShelfPackageKind.Universal);

    internal static ShelfGamePackage Resolve(string id, IReadOnlyDictionary<string, ShelfSystemPackagingOverride>? settings)
    {
        var defaults = DefaultFor(id);
        return (Bundled.ContainsKey(id) || GameSystemCatalog.Find(id) != null) &&
               settings?.TryGetValue(id, out var value) == true
            ? Apply(defaults, value)
            : defaults;
    }

    internal static ShelfGamePackage Apply(ShelfGamePackage defaults, ShelfSystemPackagingOverride? value)
    {
        if (value == null)
            return defaults;

        var kind = ShelfIds.Parse<ShelfPackageKind>(value.Kind);
        return new(
            kind is { } model && IsGameModel(model) ? model : defaults.Kind,
            ShelfIds.Parse<ShelfPackageFormat>(value.Orientation) ?? defaults.Format,
            value.UseModelColor ? null : ShelfIds.IsPlasticColor(value.PlasticColor) ? value.PlasticColor : defaults.PlasticColor,
            value.UseModelThickness ? null : IsThickness(value.Thickness) ? value.Thickness : defaults.Thickness);
    }

    internal static bool IsThickness(double? value) => value is >= .02 and <= .38;

    private static IReadOnlyDictionary<string, ShelfGamePackage> Build()
    {
        var packages = new Dictionary<string, ShelfGamePackage>(StringComparer.Ordinal);

        void Add(ShelfPackageKind kind, ShelfPackageFormat format, string? color, double? thickness, string ids)
        {
            foreach (var id in ids.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                packages.Add(id, new(kind, format, color, thickness));
        }

        Add(ShelfPackageKind.BigBox, ShelfPackageFormat.Default, null, null,
            "acorn.archimedes apple.ii apple.iigs apple.macos atari.st commodore.amiga fujitsu.fm-7 " +
            "fujitsu.fm-towns microsoft.ms-dos microsoft.pc nec.pc-8801 nec.pc-9801 sharp.x1 " +
            "sharp.x68000");
        Add(ShelfPackageKind.BluRay, ShelfPackageFormat.Default, "#166439", null,
            "microsoft.xbox-series");
        Add(ShelfPackageKind.BluRay, ShelfPackageFormat.Default, "#19743D", null,
            "microsoft.xbox-one");
        Add(ShelfPackageKind.BluRay, ShelfPackageFormat.Default, "#1D53A4", null,
            "sony.playstation-5");
        Add(ShelfPackageKind.BluRay, ShelfPackageFormat.Default, "#2056AD", null,
            "sony.playstation-4");
        Add(ShelfPackageKind.BluRay, ShelfPackageFormat.Default, "#C4CFD4", null,
            "sony.playstation-3");
        Add(ShelfPackageKind.Carton, ShelfPackageFormat.Default, null, null,
            "amstrad.gx4000 atari.2600 atari.5200 atari.7800 atari.8-bit atari.jaguar bally.astrocade " +
            "coleco.colecovision commodore.128 commodore.64 commodore.vic-20 epoch.cassette-vision " +
            "epoch.super-cassette-vision fairchild.channel-f gce.vectrex magnavox.odyssey-2 " +
            "mattel.intellivision msx.msx2-plus msx.turbo-r nintendo.nes sega.32x sega.sg-1000 " +
            "tandy.trs-80-color-computer texas-instruments.ti-99-4a");
        Add(ShelfPackageKind.Carton, ShelfPackageFormat.Default, null, 0.11,
            "bandai.wonderswan bandai.wonderswan-color tiger.game-com watara.supervision");
        Add(ShelfPackageKind.Carton, ShelfPackageFormat.Default, null, 0.12,
            "atari.lynx sega.game-gear");
        Add(ShelfPackageKind.Cassette, ShelfPackageFormat.Default, "#AAB7BE", 0.085,
            "nokia.n-gage");
        Add(ShelfPackageKind.Cassette, ShelfPackageFormat.Portrait, null, null,
            "acorn.atom acorn.bbc-micro acorn.electron amstrad.cpc commodore.16 commodore.pet " +
            "commodore.plus-4 dragon.32-64 sinclair.zx-spectrum sinclair.zx81");
        Add(ShelfPackageKind.DoubleJewel, ShelfPackageFormat.Default, "#99A4AD", null,
            "nintendo.64dd");
        Add(ShelfPackageKind.DoubleJewel, ShelfPackageFormat.Default, null, null,
            "sega.sega-cd");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#1399C6", null,
            "nintendo.wii-u");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#214B98", null,
            "sony.playstation-2");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#222327", 0.18,
            "snk.neo-geo");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#237842", null,
            "microsoft.xbox");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#252628", 0.135,
            "sega.mega-drive");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#25262B", 0.13,
            "sega.saturn");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#27292D", 0.135,
            "sega.master-system");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#292A31", null,
            "nintendo.gamecube");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#31353D", null,
            "microsoft.windows");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#83B94B", null,
            "microsoft.xbox-360");
        Add(ShelfPackageKind.Dvd, ShelfPackageFormat.Default, "#F3F4F2", null,
            "nintendo.wii");
        Add(ShelfPackageKind.Jewel, ShelfPackageFormat.Default, "#3575B4", 0.105,
            "sega.dreamcast");
        Add(ShelfPackageKind.Jewel, ShelfPackageFormat.Default, null, null,
            "3do atari.jaguar-cd commodore.amiga-cd32 commodore.cdtv nec.pc-engine nec.pc-engine-cd " +
            "nec.pc-fx nec.supergrafx philips.cd-i snk.neo-geo-cd");
        Add(ShelfPackageKind.Jewel, ShelfPackageFormat.Default, null, 0.09,
            "sony.playstation");
        Add(ShelfPackageKind.Jewel, ShelfPackageFormat.Portrait, null, null,
            "nintendo.famicom-disk-system");
        Add(ShelfPackageKind.Landscape, ShelfPackageFormat.Default, null, null,
            "nintendo.n64 nintendo.snes sega.pico");
        Add(ShelfPackageKind.Landscape, ShelfPackageFormat.Default, null, 0.1,
            "nintendo.game-and-watch");
        Add(ShelfPackageKind.SlimPlastic, ShelfPackageFormat.Default, "#B9C1C9", 0.075,
            "sony.psp");
        Add(ShelfPackageKind.SlimPlastic, ShelfPackageFormat.Default, "#D4DBDE", null,
            "nintendo.switch");
        Add(ShelfPackageKind.SlimPlastic, ShelfPackageFormat.Default, "#DA2533", null,
            "nintendo.switch-2");
        Add(ShelfPackageKind.SmallPlastic, ShelfPackageFormat.Default, "#1963A8", 0.075,
            "sony.ps-vita");
        Add(ShelfPackageKind.SmallPlastic, ShelfPackageFormat.Default, "#303337", 0.12,
            "snk.neo-geo-pocket snk.neo-geo-pocket-color");
        Add(ShelfPackageKind.SmallPlastic, ShelfPackageFormat.Default, "#343940", 0.125,
            "msx.msx msx.msx2");
        Add(ShelfPackageKind.SmallPlastic, ShelfPackageFormat.Default, "#C3CDD3", 0.12,
            "nintendo.nds");
        Add(ShelfPackageKind.SmallPlastic, ShelfPackageFormat.Default, "#F0F1EE", 0.075,
            "nintendo.3ds nintendo.new-3ds");
        Add(ShelfPackageKind.Universal, ShelfPackageFormat.Default, null, null,
            "android apple.ios arcade linux panic.playdate");
        Add(ShelfPackageKind.Universal, ShelfPackageFormat.Square, null, null,
            "nintendo.game-boy nintendo.game-boy-advance nintendo.game-boy-color nintendo.virtual-boy");
        Add(ShelfPackageKind.Universal, ShelfPackageFormat.Square, null, 0.09,
            "nintendo.pokemon-mini");
        return new ReadOnlyDictionary<string, ShelfGamePackage>(packages);
    }
}
