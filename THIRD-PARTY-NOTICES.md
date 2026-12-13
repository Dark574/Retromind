# Third-Party Notices

Retromind uses several third-party libraries and tools.  
Each of these components is licensed under its own terms, which are summarized below.

For full license texts, see the files in the `Licenses/` directory shipped with this project and its binary distributions (e.g. AppImage).

---

## Avalonia

**Component:** Avalonia UI  
**Website:** https://avaloniaui.net/  
**License:** MIT

Avalonia is a cross-platform .NET UI framework used for the Retromind desktop application.

See: `Licenses/Avalonia.MIT.txt`

---

## LibVLC / LibVLCSharp

**Components:**

- **LibVLCSharp**
    - Website: https://code.videolan.org/videolan/LibVLCSharp
    - License: LGPL-2.1-or-later

- **LibVLC (VLC engine)**
    - Website: https://www.videolan.org/vlc/
    - License: License: LGPL-2.1-or-later and other compatible licenses (including GPL-2.0-or-later for some modules)

Retromind uses LibVLCSharp as a .NET wrapper around LibVLC to enable video playback (e.g. preview videos, trailers).

See:

- `Licenses/LibVLCSharp.LGPL-2.1.txt`
- `Licenses/LibVLC.LGPL-2.1.txt` (and any additional license files bundled with the LibVLC distribution)

---

## CommunityToolkit.Mvvm

**Component:** CommunityToolkit.Mvvm (part of .NET Community Toolkit)  
**Repository:** https://github.com/CommunityToolkit/dotnet  
**License:** MIT

Used for MVVM helpers (ObservableObject, RelayCommand, IAsyncRelayCommand, etc.).

See: `Licenses/CommunityToolkit.Mvvm.MIT.txt`

---

## System.Text.Json and other .NET BCL components

Retromind relies on standard .NET runtime libraries provided by Microsoft (e.g. `System.*`).  
These are covered by the .NET Runtime and SDK licenses.

**Website:** https://dotnet.microsoft.com/  
**License:** see the official .NET license terms.

---

## Silk.NET.SDL

**Component:** Silk.NET.SDL  
**Repository:** https://github.com/dotnet/Silk.NET  
**License:** MIT

Used for SDL-based input handling (e.g., gamepad support in BigMode).

See: `Licenses/Silk.NET.MIT.txt`

---

## Sidplayfp (SID player)

**Component** Commodore 64 SID player
**Repository:** https://github.com/libsidplayfp/sidplayfp/
**License:** GNU GPL-2.0

Used for sid music playback.

See `Licenses/Sidplayfp.GPL-2.0.txt`

---

## rcheevos

**Component:** rcheevos `rhash` game-identification library

**Version:** 12.4.0

**Repository:** https://github.com/RetroAchievements/rcheevos

**License:** MIT

Retromind includes the `rhash` portion of rcheevos to generate the
system-specific hashes used for RetroAchievements game identification. The
vendored upstream source is built into `libretromind-rhash.so` and called
through a small Retromind-owned ABI wrapper.

See: `Licenses/rcheevos.MIT.txt`

---

## libchdr and bundled decoder components

**Component:** libchdr CHD reader

**Version:** 0.3.0

**Repository:** https://github.com/rtissera/libchdr

**License:** BSD-3-Clause

Retromind statically includes libchdr in `libretromind-rhash.so` so rcheevos
can generate official hashes directly from compressed CHD disc images. No
system libchdr or `chdman` installation is required.

See: `Licenses/libchdr.BSD-3-Clause.txt`

The vendored libchdr unity build also contains these decoder components:

- LZMA SDK 25.01 — public domain; see `Licenses/LZMA-SDK.Public-Domain.txt`
- miniz 3.1.1 — MIT or public domain; Retromind uses the MIT terms; see
  `Licenses/miniz.MIT.txt`
- Zstandard 1.5.7 decompressor — BSD-3-Clause; see
  `Licenses/Zstandard.BSD-3-Clause.txt`
- dr_flac 0.13.3 with selected upstream backports — MIT-0 or public domain;
  Retromind uses the MIT-0 terms; see `Licenses/dr_flac.MIT-0.txt`

The small CHD-to-rcheevos adapter follows the track/sector handling of
RetroArch's MIT-licensed CHD integration.

See: `Licenses/RetroArch.MIT.txt`

---

## Commodore 64 system theme artwork

The bundled C64 system theme contains the following artwork:

- `Themes/System/C64/Images/commodore-64-public-domain.png`
    - Original work by Evan-Amos
    - Public domain
    - Source: https://commons.wikimedia.org/wiki/File:Commodore-64-Computer-FL.png
- `Themes/System/C64/Images/commodore-1702-monitor-frame.png`
    - Adapted from `Commodore 1702 Video Monitor.jpg` by Shane Doucette
    - Licensed under Creative Commons Attribution-ShareAlike 2.0 Generic
    - Source: https://commons.wikimedia.org/wiki/File:Commodore_1702_Video_Monitor.jpg
    - License: https://creativecommons.org/licenses/by-sa/2.0/
    - The reference image was transformed into a straight-on monitor view; its
      background, cable and screen contents were removed, and transparent regions
      were prepared for use by the theme. The adapted monitor asset is distributed
      under the same CC BY-SA 2.0 license.

Detailed asset credits are included in `Themes/System/C64/CREDITS.md`.

See: `Licenses/CC-BY-SA-2.0.html`

---

## GE-Proton (optional user download source)

**Component:** GE-Proton (GloriousEggroll Proton builds)  
**Repository:** https://github.com/GloriousEggroll/proton-ge-custom  
**Releases API (queried by Retromind):** https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases  
**License:** See upstream repository license and release assets.

Retromind can optionally fetch GE-Proton release metadata from GitHub and download user-selected release archives.
These binaries are provided by upstream and are not authored by Retromind.

See: `Licenses/GE-Proton.Notice.txt`

---

## Legendary

**Component:** Legendary command-line Epic Games client

**Repository and corresponding source:** https://github.com/legendary-gl/legendary

**Release source archives:** https://github.com/legendary-gl/legendary/releases

**License:** GPL-3.0-or-later

Retromind distributions may bundle Legendary as the backend for native Epic Games account, library, installation,
update, and launch integration. The AppImage builds a standalone executable from a checksum-pinned upstream source
revision and Legendary's own locked Python dependency graph. Legendary remains a separate executable and is invoked
through its documented command-line interface.

See `Licenses/Legendary.Notice.txt`. The complete GNU General Public License version 3 text is included in `COPYING`.
Version-specific Python and package license files are exported during the AppImage build and shipped below
`usr/share/doc/retromind/Licenses/Legendary-Bundle`.

---

## Comet

**Component:** Open-source implementation of GOG Galaxy's communication service

**Fork and corresponding source:** https://github.com/Dark574/comet

**Upstream repository:** https://github.com/imLinguin/comet

**Protocol source:** https://github.com/Yepoleb/gog_protocols

**Licenses:** Apache-2.0 (Comet), CC0-1.0 (protocol definitions)

Retromind distributions may bundle a separately executed Comet binary for GOG Galaxy features. The AppImage
build compiles it from checksum-pinned fork and protocol revisions, Comet's locked Rust dependency graph, and an
exact Rust builder-image digest. Retromind's fork adds validated credential delivery through standard input,
bounded to 16 KiB, so GOG tokens do not need to appear in process arguments or temporary files. It also restores
pending achievement, statistic, and leaderboard synchronization from the gameplay database after a restart.

The exact Comet and protocol license files are exported during the AppImage build and shipped below
`usr/share/doc/retromind/Licenses/Comet-Bundle`.

---

## GOG archive tools

The AppImage includes Debian Bookworm's [innoextract](https://constexpr.org/innoextract/) under the zlib license
and the upstream [7-Zip](https://www.7-zip.org/) standalone RAR reader under its LGPL, unRAR, and BSD terms.
Retromind invokes the separate executables to read package metadata for GOG installations.

See [GOG-Archive-Tools.Notice.txt](Licenses/GOG-Archive-Tools.Notice.txt). The AppImage ships the exact license
notices for both tools and their bundled libraries, along with the corresponding 7-Zip source archive, below
`usr/share/doc/retromind/Licenses`.

---

## itch.io Butler

The AppImage bundles the pinned official [Butler](https://github.com/itchio/butler) executable (MIT)
with [libc7zip](https://github.com/itchio/libc7zip) (MIT), its lib7zip wrapper (MPL 2.0), and
[7-Zip](https://www.7-zip.org/) (see the upstream LGPL, BSD and unRAR notices). The AppImage ships
license material and the native libraries' corresponding sources under
`usr/share/doc/retromind/Licenses/Butler-Bundle`. See `build/butler-version.env` for the pinned source
and official distribution checksums. Butler runs as a separate process over private pipes.
See [Butler.Notice.txt](Licenses/Butler.Notice.txt) for the linked Go module notices and their provenance.

---

## Other NuGet Packages

Retromind currently references additional NuGet packages such as:

- `Avalonia.Fonts.Inter`
- `Avalonia.Markup.Xaml.Loader`
- `Avalonia.Themes.Fluent`
- `LibVLCSharp.Avalonia`
- `System.Text.Json`
- `Tmds.DBus.Protocol`

The exact dependency graph can vary by platform and build configuration because of transitive packages (for example `Avalonia.X11`, `SkiaSharp`, `HarfBuzzSharp`, `Tmds.DBus.Protocol` and others).

Please consult the `Licenses/` directory and package metadata for the complete, version-specific third-party license information in your distribution.

---

## Store names

Retromind may display the names GOG, Steam, Epic Games, itch.io, and Heroic solely to identify the source of an imported game.
These names and associated trademarks belong to their respective owners. Retromind is not affiliated with or
endorsed by those owners. No third-party store logos or artwork are bundled for these labels.

---

## Build Tooling (Not distributed as part of the app)

The following tools may be used during development or for packaging, but are **not** distributed as part of the Retromind binaries:

- Docker
- appimagetool
- .NET SDK

These tools are governed by their own licenses and terms, which apply only when you use them directly.

---

## Notes

- Retromind itself is licensed under **GPL-3.0-only** (see `COPYING`).
- The licenses of third-party components do **not** change; they continue to apply to their respective code.
- If you redistribute modified versions of Retromind, ensure that you keep or update this notice file and include the required third-party license texts as mandated by each license.
