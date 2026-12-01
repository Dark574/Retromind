using System;
using System.Collections.Generic;
using Retromind.Services.GameSystems;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Maps Retromind-owned game-system identifiers to IGDB platform IDs.
/// Provider-specific IDs deliberately stay outside the provider-neutral model.
/// </summary>
internal static class IgdbSystemCatalog
{
    private static readonly IReadOnlyDictionary<string, int[]> PlatformIds =
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["3do"] = [50],
            ["acorn.archimedes"] = [116],
            ["acorn.bbc-micro"] = [69],
            ["acorn.electron"] = [134],
            ["amstrad.cpc"] = [25],
            ["amstrad.gx4000"] = [506],
            ["android"] = [34],
            ["apple.ii"] = [75],
            ["apple.iigs"] = [115],
            ["apple.ios"] = [39],
            ["apple.macos"] = [14],
            ["arcade"] = [52],
            ["atari.2600"] = [59],
            ["atari.5200"] = [66],
            ["atari.7800"] = [60],
            ["atari.8-bit"] = [65],
            ["atari.jaguar"] = [62],
            ["atari.jaguar-cd"] = [410],
            ["atari.lynx"] = [61],
            ["atari.st"] = [63],
            ["bally.astrocade"] = [91],
            ["bandai.wonderswan"] = [57],
            ["bandai.wonderswan-color"] = [123],
            ["coleco.colecovision"] = [68],
            // IGDB uses a shared Commodore C64/128/MAX platform.
            ["commodore.128"] = [15],
            ["commodore.16"] = [93],
            ["commodore.64"] = [15],
            ["commodore.amiga"] = [16],
            ["commodore.amiga-cd32"] = [114],
            ["commodore.cdtv"] = [158],
            ["commodore.pet"] = [90],
            ["commodore.plus-4"] = [94],
            ["commodore.vic-20"] = [71],
            ["dragon.32-64"] = [153],
            ["epoch.cassette-vision"] = [375],
            ["epoch.super-cassette-vision"] = [376],
            ["fairchild.channel-f"] = [127],
            ["fujitsu.fm-7"] = [152],
            ["fujitsu.fm-towns"] = [118],
            ["gce.vectrex"] = [70],
            ["linux"] = [3],
            ["magnavox.odyssey-2"] = [133],
            ["mattel.intellivision"] = [67],
            ["microsoft.ms-dos"] = [13],
            ["microsoft.pc"] = [6, 13],
            ["microsoft.windows"] = [6],
            ["microsoft.xbox"] = [11],
            ["microsoft.xbox-360"] = [12],
            ["microsoft.xbox-one"] = [49],
            ["microsoft.xbox-series"] = [169],
            ["msx.msx"] = [27],
            ["msx.msx2"] = [53],
            ["nec.pc-8801"] = [125],
            ["nec.pc-9801"] = [149],
            ["nec.pc-engine"] = [86],
            ["nec.pc-engine-cd"] = [150],
            ["nec.pc-fx"] = [274],
            ["nec.supergrafx"] = [128],
            ["nintendo.3ds"] = [37],
            ["nintendo.64dd"] = [416],
            ["nintendo.famicom-disk-system"] = [51],
            ["nintendo.game-and-watch"] = [307],
            ["nintendo.game-boy"] = [33],
            ["nintendo.game-boy-advance"] = [24],
            ["nintendo.game-boy-color"] = [22],
            ["nintendo.gamecube"] = [21],
            ["nintendo.n64"] = [4],
            ["nintendo.nds"] = [20],
            ["nintendo.nes"] = [18],
            ["nintendo.new-3ds"] = [137],
            ["nintendo.pokemon-mini"] = [166],
            ["nintendo.snes"] = [19],
            ["nintendo.switch"] = [130],
            ["nintendo.switch-2"] = [508],
            ["nintendo.virtual-boy"] = [87],
            ["nintendo.wii"] = [5],
            ["nintendo.wii-u"] = [41],
            ["nokia.n-gage"] = [42],
            ["panic.playdate"] = [381],
            ["philips.cd-i"] = [117],
            ["sega.32x"] = [30],
            ["sega.dreamcast"] = [23],
            ["sega.game-gear"] = [35],
            ["sega.master-system"] = [64],
            ["sega.mega-drive"] = [29],
            ["sega.pico"] = [339],
            ["sega.saturn"] = [32],
            ["sega.sega-cd"] = [78],
            ["sega.sg-1000"] = [84],
            ["sharp.x1"] = [77],
            ["sharp.x68000"] = [121],
            ["sinclair.zx-spectrum"] = [26],
            ["sinclair.zx81"] = [373],
            ["snk.neo-geo"] = [80],
            ["snk.neo-geo-cd"] = [136],
            ["snk.neo-geo-pocket"] = [119],
            ["snk.neo-geo-pocket-color"] = [120],
            ["sony.playstation"] = [7],
            ["sony.playstation-2"] = [8],
            ["sony.playstation-3"] = [9],
            ["sony.playstation-4"] = [48],
            ["sony.playstation-5"] = [167],
            ["sony.ps-vita"] = [46],
            ["sony.psp"] = [38],
            ["tandy.trs-80-color-computer"] = [151],
            // IGDB does not distinguish the 4A from the rest of the TI-99 family.
            ["texas-instruments.ti-99-4a"] = [129],
            ["tiger.game-com"] = [379],
            ["watara.supervision"] = [415]
        };

    public static bool TryGetPlatformIds(
        string? gameSystemId,
        out IReadOnlyList<int> igdbPlatformIds)
    {
        var normalized = GameSystemCatalog.NormalizeId(gameSystemId);
        if (normalized != null &&
            PlatformIds.TryGetValue(normalized, out var platformIds))
        {
            igdbPlatformIds = platformIds;
            return true;
        }

        igdbPlatformIds = Array.Empty<int>();
        return false;
    }
}