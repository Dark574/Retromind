using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Retromind.Helpers;

// Exact counterparts for the stock PNG-to-WebP conversion. A local layout edit
// must still take precedence over a separately updated system definition.
internal static class StockThemeArtwork
{
    internal sealed record SystemFormats(string PngLayoutHash, string WebpLayoutHash, string[] Artwork)
    {
        internal bool MatchesLayout(string hash) =>
            StringComparer.OrdinalIgnoreCase.Equals(hash, PngLayoutHash) ||
            StringComparer.OrdinalIgnoreCase.Equals(hash, WebpLayoutHash);

        internal string? OtherImageFormat(string? path)
        {
            if (path == null)
                return null;

            var extension = Path.GetExtension(path);
            var basename = path[..^extension.Length];
            if (!Artwork.Contains(basename, StringComparer.Ordinal))
                return null;

            return extension switch
            {
                ".png" => basename + ".webp",
                ".webp" => basename + ".png",
                _ => null
            };
        }
    }

    private static readonly Dictionary<string, SystemFormats> Formats = new(StringComparer.Ordinal)
    {
["Amiga"] = new("0E23CBCB8C571AEAD66C3F1503CDFDB93E7A1AA8EE7F5526EC0F269399B267D8",
            "9FF96354A11CFA6653F1B4240DC1C801A0FBD45FC7243846680FA200D4183406", ["Images/amiga-1084-monitor-frame", "Images/amiga-500-keyboard"]),
        ["C64"] = new("A464F5733E23F089CA57B71CDB83EC60716DF43D3DD0CA69AF68CF414787A95A",
            "6D8F3A57D6AB4BF0B85D11EE8E186CC56DEEF8C007C53112470440319B06B044", ["Images/commodore-1702-monitor-frame", "Images/commodore-64-public-domain"]),
        ["GBA"] = new("17E77ED9DED20B56CF1BA9B436A6DF6A7BF04A56B380C2E40F194669E44E313D",
            "2FB596B8B139EDA056774817375D60E24E6AC5FA22FD190B443B1AAD00F33BB1", ["Images/gba-inspired-handheld-frame", "Images/gba-indigo-frame"]),
        ["MAME"] = new("A81491322A1D2D8D452739D4C3CFDA93C38A577F480CEF426FD615BA232D81CF",
            "D516AFE6F5400DDE0056428C7FE71C3B24D0A87F29CB9CB16B4F3BA44C5BCC2A", ["Images/arcade-cabinet-frame"]),
        ["MegaDrive"] = new("235BD343B3226C4F4301241BD130ACF6F225C3F03CF9EFA3518490C969949179",
            "2A693D8FD2B61A6E98BB05BC935867F710A09137DB009716EBD1AFCEB947C423", ["Images/mega-drive-inspired-console-controllers", "Images/mega-drive-inspired-crt-frame"]),
        ["PC"] = new("F52AA980CDDC7D658F47E4ED8525D30F7AEC498169E885AB94C07F75DB0585C1",
            "ADA289D98B0ACBFEAE2B7CD6FD772A2D08349F87D4425AD2FABF2DB5166FD277", ["Images/pc-modern-keyboard-mouse", "Images/pc-modern-monitor-frame", "Images/pc-modern-tower"]),
        ["PS1"] = new("0895FE56D25ACA287DF29A9A9701B600B8647A78CA8ED48F75E08C5F8CCD929C",
            "F23CA8A7429F3D741032271CC7EB9884F6469DD91894618B90806FB2866E1914", ["Images/ps1-inspired-console-controllers", "Images/ps1-inspired-crt-frame"]),
        ["PS2"] = new("751B57B7F02A829989F45573DF3494099AFFF91EA1BF67739EF634776FC45F6A",
            "087C2BE98B3344F23B0EF68D186DF5B786A867CFA70C5E476B0641208AAA4682", ["Images/ps2-inspired-console-controller"]),
        ["SNES"] = new("FB443E0A98C1A6DE6CCCB755BE5C8539791AB7EAA90958680723D4D6F3BA44C8",
            "71790AB2F98C98FCD3E8336A899CDBA9D7C0ED431048A64DDDD9EACCD6A16C5B", ["Images/snes-inspired-console-controllers", "Images/snes-inspired-crt-frame"]),
    };

    // Published 0.2.5-alpha content, independent of portable file timestamps.
    private static readonly Dictionary<string, string> PreviousContentHashes = new(StringComparer.Ordinal)
    {
        ["Arcade"] = "2ABE51D2C9AB060B3DD45488E8F24F7AB5AD4864D9FBCC1A3B25520C78845BCF",
        ["LivingRoom"] = "0B405484B146A4F2A5C1A4AEC81CB1181E4BBACBAB97FAC1E75BFF84DAC0BF82",
        ["System/Amiga"] = "7F2A99833C25413E92F98732E16A66A97C5E63C188434332F54D783F01853E40",
        ["System/C64"] = "D76E17A1EC781D06B0A9EFAF2F27A870CCEA941CDB1A4B73564512F67EC95ED9",
        ["System/GBA"] = "5D6A0B7AC2092410DF7CC36D23B5CE8FB9EFF833AF689F706E075D562EEA91DB",
        ["System/MAME"] = "587F2E17206DE3303F2E0D48F5E029905997F4F3FF6E01025B82811B432CC9A9",
        ["System/MegaDrive"] = "345B492C4793900FC1836BF85C26DEC1401ACB0D8303EBAA63042804BDA87058",
        ["System/PC"] = "56A364633E3EC0758EF35CC6422BD01842F70EA06E8637470291BF14B7EAD3B7",
        ["System/PS1"] = "6CA177B7F0EEBC4C553D13B03896659AA12D4D8382EB32EB71E2CDA9735C93A4",
        ["System/PS2"] = "989E0441C724A16024F6A3D6ABB2CBC182AB0DB4FF9E99796331EE2B0B902CC5",
        ["System/SNES"] = "359ED7A31A6A772FF9329E922C994E0D5455AF794120DE8F97042B79066029D2",
        ["SystemResources/Amiga"] = "E9ED99DE5BBA5B0DF38DB866AD250FBC7A029DF58A16D6B94A6DC45EB8F88366",
        ["SystemResources/C64"] = "2549C0E84C13B0FA2215EBD19BD94AADCC120B4BE1E3AA383FA34C7098CF1463",
        ["SystemResources/GBA"] = "9E69968CDF003281BD71099715D6928A8DB6D76278BFB2CE99095BD3B1FA910A",
        ["SystemResources/MAME"] = "11291814A41A07411B4C43A70DB33A560F44B3F325AF5416BC204B04E0E22823",
        ["SystemResources/MegaDrive"] = "74E29BC0720BC2E9D877242BFBF4A7B0B2C4C23F35D17F9F0B37329C00B7718F",
        ["SystemResources/PC"] = "0E719C6F193EC6EEA0E974CE8E81E1D70BD9431E72219739E10AF441C068C073",
        ["SystemResources/PS1"] = "5FCF63835C20AF6F41E8A517FCC04BD501AB8AFB79258784017A84FBAD0F9412",
        ["SystemResources/PS2"] = "3F26420DAE39F197EE33CB6253EB148E44160D6134F209918D1E9A0E3CB89130",
        ["SystemResources/SNES"] = "34B701FC0DFF6364727D74C4ECAF0ADDE00E70072F87AD112E5FD65A9EB44A21",
    };

    internal static SystemFormats? GetSystemFormats(string id, string? definitionLayoutHash) =>
        definitionLayoutHash != null && Formats.TryGetValue(id, out var formats) &&
        formats.MatchesLayout(definitionLayoutHash) ? formats : null;

    internal static string? GetPreviousContentHash(string shippedDir)
    {
        var parent = Path.GetDirectoryName(shippedDir);
        var name = Path.GetFileName(shippedDir);
        var parentName = Path.GetFileName(parent);
        var relative = parentName switch
        {
            "Themes" => name,
            "System" or "SystemResources" when Path.GetFileName(Path.GetDirectoryName(parent!)) == "Themes" =>
                parentName + "/" + name,
            _ => null
        };
        return relative != null ? PreviousContentHashes.GetValueOrDefault(relative) : null;
    }
}
