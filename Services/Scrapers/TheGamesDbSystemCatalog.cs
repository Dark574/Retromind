using System;
using System.Collections.Generic;
using Retromind.Services.GameSystems;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Maps Retromind-owned game-system identifiers to TheGamesDB platform IDs.
/// Some Retromind systems correspond to multiple provider platforms.
/// </summary>
internal static class TheGamesDbSystemCatalog
{
    private static readonly IReadOnlyDictionary<string, int[]> PlatformIds =
        new Dictionary<string, int[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["3do"] = [25],
            ["acorn.archimedes"] = [4944],
            ["acorn.atom"] = [5014],
            ["acorn.bbc-micro"] = [5013],
            ["acorn.electron"] = [4954],
            ["amstrad.cpc"] = [4914],
            ["amstrad.gx4000"] = [4999],
            ["android"] = [4916],
            ["apple.ii"] = [4942],
            ["apple.ios"] = [4915],
            ["apple.macos"] = [37],
            ["arcade"] = [23],
            ["atari.2600"] = [22],
            ["atari.5200"] = [26],
            ["atari.7800"] = [27],
            // TheGamesDB catalogs the Atari 800 and Atari XE separately.
            ["atari.8-bit"] = [4943, 30],
            ["atari.jaguar"] = [28],
            ["atari.jaguar-cd"] = [29],
            ["atari.lynx"] = [4924],
            ["atari.st"] = [4937],
            ["bally.astrocade"] = [4968],
            ["bandai.wonderswan"] = [4925],
            ["bandai.wonderswan-color"] = [4926],
            ["coleco.colecovision"] = [31],
            ["commodore.128"] = [4946],
            ["commodore.16"] = [5006],
            ["commodore.64"] = [40],
            ["commodore.amiga"] = [4911],
            ["commodore.amiga-cd32"] = [4947],
            ["commodore.pet"] = [5008],
            ["commodore.plus-4"] = [5007],
            ["commodore.vic-20"] = [4945],
            ["dragon.32-64"] = [4952],
            ["epoch.cassette-vision"] = [4965],
            ["epoch.super-cassette-vision"] = [4966],
            ["fairchild.channel-f"] = [4928],
            ["fujitsu.fm-7"] = [4978],
            // The Marty entry also catalogs releases from before the console launched.
            ["fujitsu.fm-towns"] = [4932],
            ["gce.vectrex"] = [4939],
            ["magnavox.odyssey-2"] = [4927],
            ["mattel.intellivision"] = [32],
            ["microsoft.pc"] = [1],
            ["microsoft.xbox"] = [14],
            ["microsoft.xbox-360"] = [15],
            ["microsoft.xbox-one"] = [4920],
            // The Xbox Series X entry describes both Series models.
            ["microsoft.xbox-series"] = [4981],
            ["msx.msx"] = [4929],
            ["msx.msx2"] = [4929],
            ["nec.pc-8801"] = [4933],
            ["nec.pc-9801"] = [4934],
            ["nec.pc-engine"] = [34],
            ["nec.pc-engine-cd"] = [4955],
            ["nec.pc-fx"] = [4930],
            ["nintendo.3ds"] = [4912],
            ["nintendo.famicom-disk-system"] = [4936],
            ["nintendo.game-and-watch"] = [4950],
            ["nintendo.game-boy"] = [4],
            ["nintendo.game-boy-advance"] = [5],
            ["nintendo.game-boy-color"] = [41],
            ["nintendo.gamecube"] = [2],
            ["nintendo.n64"] = [3],
            ["nintendo.nds"] = [8],
            ["nintendo.nes"] = [7],
            ["nintendo.pokemon-mini"] = [4957],
            ["nintendo.snes"] = [6],
            ["nintendo.switch"] = [4971],
            ["nintendo.switch-2"] = [5021],
            ["nintendo.virtual-boy"] = [4918],
            ["nintendo.wii"] = [9],
            ["nintendo.wii-u"] = [38],
            ["nokia.n-gage"] = [4938],
            ["panic.playdate"] = [5016],
            ["philips.cd-i"] = [4917],
            ["sega.32x"] = [33],
            ["sega.dreamcast"] = [16],
            ["sega.game-gear"] = [20],
            ["sega.master-system"] = [35],
            ["sega.mega-drive"] = [18, 36],
            ["sega.pico"] = [4958],
            ["sega.saturn"] = [17],
            ["sega.sega-cd"] = [21],
            ["sega.sg-1000"] = [4949],
            ["sharp.x1"] = [4977],
            ["sharp.x68000"] = [4931],
            ["sinclair.zx-spectrum"] = [4913],
            ["sinclair.zx81"] = [5010],
            ["snk.neo-geo"] = [24],
            ["snk.neo-geo-cd"] = [4956],
            ["snk.neo-geo-pocket"] = [4922],
            ["snk.neo-geo-pocket-color"] = [4923],
            ["sony.playstation"] = [10],
            ["sony.playstation-2"] = [11],
            ["sony.playstation-3"] = [12],
            ["sony.playstation-4"] = [4919],
            ["sony.playstation-5"] = [4980],
            ["sony.ps-vita"] = [39],
            ["sony.psp"] = [13],
            ["tandy.trs-80-color-computer"] = [4941],
            ["texas-instruments.ti-99-4a"] = [4953],
            ["tiger.game-com"] = [4940],
            ["watara.supervision"] = [4959]
        };

    public static bool TryGetPlatformIds(
        string? gameSystemId,
        out IReadOnlyList<int> theGamesDbPlatformIds)
    {
        var normalized = GameSystemCatalog.NormalizeId(gameSystemId);
        if (normalized != null &&
            PlatformIds.TryGetValue(normalized, out var platformIds))
        {
            theGamesDbPlatformIds = platformIds;
            return true;
        }

        theGamesDbPlatformIds = Array.Empty<int>();
        return false;
    }
}
