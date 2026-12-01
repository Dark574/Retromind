using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Models;

namespace Retromind.Services.GameSystems;

/// <summary>
/// Stable Retromind-owned system identifiers. Display metadata such as
/// MediaItem.Platform remains independent from these technical identifiers.
/// </summary>
public static class GameSystemCatalog
{
    public static IReadOnlyList<GameSystemDefinition> All { get; } =
    [
        new("3do", "3DO Interactive Multiplayer"),
        new("acorn.archimedes", "Acorn Archimedes"),
        new("acorn.atom", "Acorn Atom"),
        new("acorn.bbc-micro", "BBC Micro"),
        new("acorn.electron", "Acorn Electron"),
        new("amstrad.cpc", "Amstrad CPC"),
        new("amstrad.gx4000", "Amstrad GX4000"),
        new("android", "Android"),
        new("apple.ii", "Apple II"),
        new("apple.iigs", "Apple IIGS"),
        new("apple.ios", "Apple iOS"),
        new("apple.macos", "Apple Mac OS / macOS"),
        new("arcade", "Arcade"),
        new("atari.2600", "Atari 2600"),
        new("atari.5200", "Atari 5200"),
        new("atari.7800", "Atari 7800"),
        new("atari.8-bit", "Atari 8-Bit (400/800/XL/XE)"),
        new("atari.jaguar", "Atari Jaguar"),
        new("atari.jaguar-cd", "Atari Jaguar CD"),
        new("atari.lynx", "Atari Lynx"),
        new("atari.st", "Atari ST / STE"),
        new("bally.astrocade", "Bally Astrocade"),
        new("bandai.wonderswan", "WonderSwan"),
        new("bandai.wonderswan-color", "WonderSwan Color"),
        new("coleco.colecovision", "ColecoVision"),
        new("commodore.128", "Commodore 128"),
        new("commodore.16", "Commodore 16"),
        new("commodore.64", "Commodore 64"),
        new("commodore.amiga", "Commodore Amiga"),
        new("commodore.amiga-cd32", "Commodore Amiga CD32"),
        new("commodore.cdtv", "Commodore CDTV"),
        new("commodore.pet", "Commodore PET"),
        new("commodore.plus-4", "Commodore Plus/4"),
        new("commodore.vic-20", "Commodore VIC-20"),
        new("dragon.32-64", "Dragon 32 / 64"),
        new("epoch.cassette-vision", "Epoch Cassette Vision"),
        new("epoch.super-cassette-vision", "Epoch Super Cassette Vision"),
        new("fairchild.channel-f", "Fairchild Channel F"),
        new("fujitsu.fm-7", "Fujitsu FM-7"),
        new("fujitsu.fm-towns", "Fujitsu FM Towns"),
        new("gce.vectrex", "Vectrex"),
        new("linux", "Linux"),
        new("magnavox.odyssey-2", "Magnavox Odyssey² / Philips Videopac G7000"),
        new("mattel.intellivision", "Intellivision"),
        new("microsoft.ms-dos", "PC (MS-DOS)"),
        new("microsoft.pc", "PC (DOS / Windows)"),
        new("microsoft.windows", "PC (Windows)"),
        new("microsoft.xbox", "Microsoft Xbox"),
        new("microsoft.xbox-360", "Microsoft Xbox 360"),
        new("microsoft.xbox-one", "Microsoft Xbox One"),
        new("microsoft.xbox-series", "Microsoft Xbox Series X/S"),
        new("msx.msx", "MSX"),
        new("msx.msx2", "MSX2"),
        new("msx.msx2-plus", "MSX2+"),
        new("msx.turbo-r", "MSX Turbo R"),
        new("nec.pc-8801", "NEC PC-8800-Serie"),
        new("nec.pc-9801", "NEC PC-9800-Serie"),
        new("nec.pc-engine", "PC Engine / TurboGrafx-16"),
        new("nec.pc-engine-cd", "PC Engine CD / TurboGrafx-CD"),
        new("nec.pc-fx", "NEC PC-FX"),
        new("nec.supergrafx", "NEC SuperGrafx"),
        new("nintendo.3ds", "Nintendo 3DS"),
        new("nintendo.64dd", "Nintendo 64DD"),
        new("nintendo.famicom-disk-system", "Nintendo Famicom Disk System"),
        new("nintendo.game-and-watch", "Nintendo Game & Watch"),
        new("nintendo.game-boy", "Nintendo Game Boy"),
        new("nintendo.game-boy-advance", "Nintendo Game Boy Advance"),
        new("nintendo.game-boy-color", "Nintendo Game Boy Color"),
        new("nintendo.gamecube", "Nintendo GameCube"),
        new("nintendo.n64", "Nintendo 64"),
        new("nintendo.nds", "Nintendo DS"),
        new("nintendo.nes", "Nintendo Entertainment System"),
        new("nintendo.new-3ds", "New Nintendo 3DS"),
        new("nintendo.pokemon-mini", "Nintendo Pokémon mini"),
        new("nintendo.snes", "Super Nintendo Entertainment System"),
        new("nintendo.switch", "Nintendo Switch"),
        new("nintendo.switch-2", "Nintendo Switch 2"),
        new("nintendo.virtual-boy", "Nintendo Virtual Boy"),
        new("nintendo.wii", "Nintendo Wii"),
        new("nintendo.wii-u", "Nintendo Wii U"),
        new("nokia.n-gage", "Nokia N-Gage"),
        new("panic.playdate", "Playdate"),
        new("philips.cd-i", "Philips CD-i"),
        new("sega.32x", "Sega 32X"),
        new("sega.dreamcast", "Sega Dreamcast"),
        new("sega.game-gear", "Sega Game Gear"),
        new("sega.master-system", "Sega Master System"),
        new("sega.mega-drive", "Sega Mega Drive / Genesis"),
        new("sega.pico", "Sega Pico"),
        new("sega.saturn", "Sega Saturn"),
        new("sega.sega-cd", "Sega CD / Mega-CD"),
        new("sega.sg-1000", "Sega SG-1000"),
        new("sharp.x1", "Sharp X1"),
        new("sharp.x68000", "Sharp X68000"),
        new("sinclair.zx-spectrum", "Sinclair ZX Spectrum"),
        new("sinclair.zx81", "Sinclair ZX81"),
        new("snk.neo-geo", "SNK Neo Geo"),
        new("snk.neo-geo-cd", "SNK Neo Geo CD"),
        new("snk.neo-geo-pocket", "SNK Neo Geo Pocket"),
        new("snk.neo-geo-pocket-color", "SNK Neo Geo Pocket Color"),
        new("sony.playstation", "Sony PlayStation"),
        new("sony.playstation-2", "Sony PlayStation 2"),
        new("sony.playstation-3", "Sony PlayStation 3"),
        new("sony.playstation-4", "Sony PlayStation 4"),
        new("sony.playstation-5", "Sony PlayStation 5"),
        new("sony.ps-vita", "Sony PlayStation Vita"),
        new("sony.psp", "Sony PlayStation Portable"),
        new("tandy.trs-80-color-computer", "Tandy TRS-80 Color Computer"),
        new("texas-instruments.ti-99-4a", "Texas Instruments TI-99/4A"),
        new("tiger.game-com", "Tiger Game.com"),
        new("watara.supervision", "Watara Supervision")
    ];

    public static GameSystemDefinition? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return All.FirstOrDefault(system =>
            string.Equals(system.Id, id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return Find(id)?.Id ?? id.Trim();
    }
}
