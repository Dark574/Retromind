using System;
using System.Collections.Generic;
using Retromind.Services.GameSystems;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Maps Retromind-owned game-system identifiers to the stable numeric IDs
/// published by ScreenScraper. Provider IDs deliberately stay outside the
/// provider-neutral game-system model.
/// </summary>
internal static class ScreenScraperSystemCatalog
{
    private static readonly IReadOnlyDictionary<string, int[]> SystemIds =
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["3do"] = [29],
            ["acorn.archimedes"] = [84],
            ["acorn.atom"] = [36],
            ["acorn.bbc-micro"] = [37],
            ["acorn.electron"] = [85],
            ["amstrad.cpc"] = [65],
            ["amstrad.gx4000"] = [87],
            ["android"] = [63],
            // The catalog includes IIGS aliases here even though IIGS has a dedicated ID.
            ["apple.ii"] = [86],
            ["apple.iigs"] = [217],
            ["apple.macos"] = [146],
            ["arcade"] = [75],
            ["atari.2600"] = [26],
            ["atari.5200"] = [40],
            ["atari.7800"] = [41],
            ["atari.8-bit"] = [43],
            ["atari.jaguar"] = [27],
            ["atari.jaguar-cd"] = [171],
            ["atari.lynx"] = [28],
            ["atari.st"] = [42],
            ["bally.astrocade"] = [44],
            ["bandai.wonderswan"] = [45],
            ["bandai.wonderswan-color"] = [46],
            ["coleco.colecovision"] = [48],
            // ScreenScraper groups Commodore 16 and Plus/4 under 99.
            ["commodore.16"] = [99],
            ["commodore.64"] = [66],
            ["commodore.amiga"] = [64],
            ["commodore.amiga-cd32"] = [130],
            ["commodore.cdtv"] = [129],
            ["commodore.pet"] = [240],
            ["commodore.plus-4"] = [99],
            ["commodore.vic-20"] = [73],
            ["dragon.32-64"] = [91],
            ["epoch.cassette-vision"] = [300],
            ["epoch.super-cassette-vision"] = [67],
            ["fairchild.channel-f"] = [80],
            ["fujitsu.fm-7"] = [97],
            ["fujitsu.fm-towns"] = [253],
            ["gce.vectrex"] = [102],
            ["linux"] = [145],
            ["magnavox.odyssey-2"] = [104],
            ["mattel.intellivision"] = [115],
            ["microsoft.ms-dos"] = [135],
            ["microsoft.pc"] = [135, 138],
            ["microsoft.windows"] = [138],
            ["microsoft.xbox"] = [32],
            ["microsoft.xbox-360"] = [33],
            ["microsoft.xbox-one"] = [34],
            ["msx.msx"] = [113],
            ["msx.msx2"] = [116],
            ["msx.msx2-plus"] = [117],
            ["msx.turbo-r"] = [118],
            ["nec.pc-8801"] = [221],
            ["nec.pc-9801"] = [208],
            ["nec.pc-engine"] = [31],
            ["nec.pc-engine-cd"] = [114],
            ["nec.pc-fx"] = [72],
            ["nec.supergrafx"] = [105],
            ["nintendo.3ds"] = [17],
            ["nintendo.64dd"] = [122],
            ["nintendo.famicom-disk-system"] = [106],
            ["nintendo.game-boy"] = [9],
            ["nintendo.game-boy-advance"] = [12],
            ["nintendo.game-boy-color"] = [10],
            ["nintendo.gamecube"] = [13],
            ["nintendo.n64"] = [14],
            ["nintendo.nds"] = [15],
            ["nintendo.nes"] = [3],
            ["nintendo.pokemon-mini"] = [211],
            ["nintendo.snes"] = [4],
            ["nintendo.switch"] = [225],
            ["nintendo.switch-2"] = [296],
            ["nintendo.virtual-boy"] = [11],
            ["nintendo.wii"] = [16],
            ["nintendo.wii-u"] = [18],
            ["nokia.n-gage"] = [30],
            ["philips.cd-i"] = [133],
            ["sega.32x"] = [19],
            ["sega.dreamcast"] = [23],
            ["sega.game-gear"] = [21],
            ["sega.master-system"] = [2],
            ["sega.mega-drive"] = [1],
            ["sega.pico"] = [250],
            ["sega.saturn"] = [22],
            ["sega.sega-cd"] = [20],
            ["sega.sg-1000"] = [109],
            ["sharp.x1"] = [220],
            ["sharp.x68000"] = [79],
            ["sinclair.zx-spectrum"] = [76],
            ["sinclair.zx81"] = [77],
            ["snk.neo-geo"] = [142],
            ["snk.neo-geo-cd"] = [70],
            ["snk.neo-geo-pocket"] = [25],
            ["snk.neo-geo-pocket-color"] = [82],
            ["sony.playstation"] = [57],
            ["sony.playstation-2"] = [58],
            ["sony.playstation-3"] = [59],
            ["sony.playstation-4"] = [60],
            ["sony.playstation-5"] = [284],
            ["sony.ps-vita"] = [62],
            ["sony.psp"] = [61],
            ["tandy.trs-80-color-computer"] = [144],
            ["texas-instruments.ti-99-4a"] = [205],
            ["tiger.game-com"] = [121],
            ["watara.supervision"] = [207]
        };

    public static bool TryGetSystemIds(string? gameSystemId, out IReadOnlyList<int> screenScraperSystemIds)
    {
        var normalized = GameSystemCatalog.NormalizeId(gameSystemId);
        if (normalized != null && SystemIds.TryGetValue(normalized, out var systemIds))
        {
            screenScraperSystemIds = systemIds;
            return true;
        }

        screenScraperSystemIds = Array.Empty<int>();
        return false;
    }
}
