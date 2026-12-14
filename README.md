# Retromind

Built by human creativity, powered by artificial intelligence.
Dedicated to the digital spark that helped compile this reality.

 
Retromind is a Linux-first, portable media manager for organizing and launching your media library
(games, movies, books, comics, ...).

Built with **C#** + **Avalonia**.

## Website

Project homepage (GitHub Pages):

- <https://dark574.github.io/Retromind/>

## Status
IMPORTANT:

Retromind is still in early alpha, but regular updates are intended to preserve
existing libraries and settings. In most cases, updating is as simple as replacing
the AppImage. Data formats (`retromind_tree.json`, `app_settings.json`) may still
evolve, and exceptional releases can require a migration or manual adjustment.
Such changes will be documented in the release notes and `docs/CHANGELOG.md`.

Retromind is primarily developed and tested on CachyOS. The AppImage is built
on Debian 12 and requires glibc 2.36 or newer. Other Linux distributions are
expected to work, but have not all been tested yet. Reports and contributions
from users of other distributions are welcome.

Retromind remains a work in progress. Keeping a current backup is recommended,
especially before installing a new release.

## Key features

### Build your library

- **One library for more than games.** Organize games, movies, books, comics and other media in a flexible tree, with drag-and-drop editing and smart folder imports.
- **Rich metadata without losing control.** Scrape metadata and artwork and optional ScreenScraper videos from multiple providers, process whole categories in bulk, and decide which fields and images to keep.
- **Find what matters.** Use global search, favorites, saved filters, missing-media filters, an optional query language, interactive statistics and a read-only library health check.

### Launch everything from one place

- **A flexible Linux launch pipeline.** Start native applications, scripts and emulators, or combine Wine, Proton, UMU, wrappers and environment overrides while preserving portable paths.
- **Integrated game-library workflows.** Import Steam titles, manage Epic Games titles through the experimental bundled Legendary integration, download GE-Proton versions, reuse emulator profiles, and manage GOG offline installations, updates and DLCs through the experimental GOG integration.
- **Diagnostics you can actually share.** Retromind records the latest launch command, resolved runner, environment, output, runtime and exit result for easier troubleshooting.
- **Experimental achievement support.** View Steam achievements for imported games, or identify supported ROM and disc images through RetroAchievements with separate Casual and Hardcore summaries.

### Made for the couch

- **A controller-friendly BigMode.** Jump between recently played titles, favorites and the library from the Home screen, then return to the same selection after a game exits.
- **Fast navigation through large libraries.** Hold the D-pad, left stick or page buttons for progressively larger jumps, or choose a letter from the shared alphabet grid.
- **Media-rich, customizable themes.** Combine artwork, logos, music and video previews with runtime themes, system themes and optional artwork-derived accent colors.

### Portable and maintainable

- **Move the library, not every path.** Relative paths let a complete Retromind setup travel between Linux systems on an external drive; optional portable HOME/XDG isolation is available when needed.
- **Built-in safety nets.** Automatic and manual metadata backups, restore support, atomic persistence and library diagnostics help protect a growing collection.

## Screenshots

> Note: The screenshots are for demonstration purposes only.  
> All product names, logos, and brands shown are property of their respective owners.

### Desktop library

![Retromind desktop library](./docs/images/retromind-library.jpg)

- Library tree on the left (areas / categories)
- Cover grid in the center
- Details panel on the right

### BigMode (controller-friendly UI)

- Large, readable layout for couch / TV usage
- New categories use the Default theme with a multi-row cover grid, a large artwork or video preview, and layered transitions when moving between items
- Gamepad input support with freely assignable BigMode action buttons
- Design and add your own themes through AXAML files

Default controller layout:

| Input | Action |
| --- | --- |
| D-pad / left stick | Navigate |
| A / Cross | Select, open, or start |
| B / Circle | Back |
| X / Square | Details and achievements |
| Y / Triangle | BigMode Home screen |
| Guide / Home / PS | Exit BigMode |
| Start / Menu / Options | Open the system menu |
| L1 / LB | Previous page |
| R1 / RB | Next page |
| Unassigned | Open alphabet selection (optional) |
| Unassigned | Open search (optional) |
| Hold L1 + R1 | Request stopping the tracked game session; release and hold again to confirm a forced stop |

Open **Settings → Controls** to reassign the action buttons or either button of the game-stop combination by
pressing the desired button on the connected controller. Directional navigation remains fixed.
Short page presses jump ten entries in library and category lists. Holding a direction on the D-pad or left stick,
or holding an assigned page button, repeats navigation with progressively larger jumps. Repeats stop at the list
edge; release and press again to wrap. Small lists limit the jump size for more precise navigation.
This acceleration applies to library navigation. Home uses its existing pages, and the achievement browser moves
three rows per page action. Page Up and Page Down provide keyboard equivalents for page navigation.
The theme-independent system menu can resume BigMode, open alphabet selection or search, show the active controller layout,
return to the desktop library, or save and exit Retromind after confirmation.

Default keyboard layout:

| Key | Action |
| --- | --- |
| Arrow keys | Navigate |
| Enter / Space | Select, open, or start |
| Backspace | Back one library level or go back within the current overlay |
| Esc | Exit BigMode directly |
| I | Details and achievements |
| Home | BigMode Home screen |
| F10 | Open the system menu |
| Page Up / Page Down | Previous / next page |
| Unassigned | Open alphabet selection (optional) |
| Unassigned | Open search (optional) |

Every keyboard action can also be reassigned under **Settings → Controls**. Assignments use individual keys;
modifier combinations such as Ctrl+Key are not supported.

At the top library level and on Home, the Back action keeps BigMode open. Use the dedicated Exit action
or **Exit BigMode** in the system menu to return to the desktop.

Under **Settings → General → Appearance**, turn off **Restore last navigation position on startup** to open BigMode
at the top level of the library every time. Home remains available through its configured action.

#### BigMode search

Open **System menu → Search**, or assign **Open search** in **Settings → Controls**. It is unassigned by
default. Search covers the entire library, or the current category and its descendants. It uses the same
query syntax as desktop search and updates automatically after a 250-ms typing pause.

The shared overlay works with every theme. Its German QWERTZ / English QWERTY keyboard includes case,
numbers, punctuation, accented characters, space, backspace and clear. A physical keyboard can type directly;
Enter or Tab moves to results. Printable action bindings belong to text editing while the search field has focus.

| Existing action | In search (default controller assignment) |
| --- | --- |
| Directions | Move across keys or results; left/right in results moves five entries |
| Select (A / Cross) | Type the selected key, select a region, or **show** the selected result in its actual category |
| Details (X / Square) | Switch letters/symbols; in results, **start** the selected medium through the regular launcher |
| Home (Y / Triangle) | Switch keyboard/results |
| Previous page (LB / L1) | Delete a character; hold to repeat |
| Next page (RB / R1) | Switch entire-library/current-category scope |
| Back (B / Circle) | Results → keyboard; from keyboard, close search |

Custom action assignments apply here too and appear in the contextual hints. Five result rows are visible;
all matches remain scrollable with category breadcrumbs and a range indicator. Browsing results leaves the
library selection and its playing preview untouched. Closing cancels pending work and removes search observation.

#### Alphabet selection

While browsing the library, open **System menu → Alphabet selection**, or assign the optional alphabet action
to a controller button or keyboard key under **Settings → Controls**. It is unassigned by default on both devices.
The alphabet entry is disabled on Home; enter the library first.

Use the D-pad, left stick or configured keyboard navigation keys to move through the compact grid. The current entry's group
is preselected. Confirm with your usual Select action to jump and close the grid, or use Back to cancel without
changing the library selection. Moving through the grid does not move the underlying library cursor.

Only groups present in the current visible list are selectable; missing groups are dimmed and skipped.
Accents and umlauts are grouped with their base letters (for example, Ä → A, Ö → O and É → E; ß → S).
Numbers, special characters and international writing systems have additional groups.
The jump selects the first matching entry in the existing visible order, including mixed category/media and
unsorted lists. Media grouping respects Sort Title and the leading-article sorting option. The list order stays
unchanged, and the grid works with shipped and external themes.

#### HorizontalRow theme with C64 media

![Retromind BigMode HorizontalRow theme with C64 media](./docs/images/retromind-bigmode-c64-horizontal-row.jpg)

#### Amiga system theme

![Retromind BigMode Amiga system theme](./docs/images/retromind-bigmode-amiga-system-theme.jpg)

#### Arcade theme

![Retromind BigMode Arcade theme](./docs/images/retromind-bigmode-arcade.jpg)

## Requirements

### AppImage

- Linux x86_64 with glibc 2.36 or newer
- X11/XWayland desktop session by default; native Wayland is available as an experimental opt-in

The AppImage is self-contained: a system-wide .NET runtime and LibVLC installation are not required.

### Source builds

Building on Linux requires the libarchive development headers (`libarchive-dev` on Debian or Ubuntu).
RAR validation in a source build uses a `7zz` or `7z` executable with RAR support. The AppImage bundles both readers.

- .NET SDK 10.0
- C compiler (`cc`, GCC or Clang) for the bundled rcheevos/libchdr hash library
- LibVLC runtime

## Getting started (first run)

1. Download the latest AppImage from the [GitHub Releases page](https://github.com/Dark574/Retromind/releases) and make it executable.
2. Start the AppImage. Retromind creates `app_settings.json` in the directory containing the AppImage.
3. Configure optional metadata providers and API credentials in the settings dialog.

To update, simply replace the AppImage file in the same directory. Check the release notes for any migration instructions.

Developers running from source can use the commands under “Build & Run”. In that case, the portable data
root is the application output directory. To preconfigure a source build, copy `app_settings.sample.json`
there as `app_settings.json` and adjust it before starting Retromind.

## Build AppImage (portable release, includes VLC)
This project ships a build script that creates a portable **AppImage** containing:
- a self-contained .NET build (no system .NET required)
- bundled **LibVLC + plugins** (video playback required)
- helper/runtime libraries exported from a Debian 12 (bookworm) build container
- a standalone Legendary executable built from checksum-pinned source for native Epic Games integration
- a standalone Comet executable built from checksum-pinned fork and protocol sources for the experimental GOG Galaxy integration
- a checksum-pinned, statically linked AppImage runtime
- embedded GitHub Releases update information and matching `.zsync` metadata for delta updates

Note: When using the AppImage, you do not need a system-wide VLC installation because LibVLC is bundled.
The Wayland/X11 note below still applies because it affects how video is embedded into the Avalonia window.

### Build requirements (host)
- Docker with the Buildx plugin (for the locked BuildKit/Bookworm build pipeline)
- `curl` (to download packaging tools when no verified cached copy exists)
- `sha256sum` (normally provided by GNU coreutils)

Updating the locked build environment additionally requires `jq` and a trusted host CA bundle
(`/etc/ssl/certs/ca-certificates.crt`, or an absolute path supplied through `SSL_CERT_FILE`);
normal AppImage builds do not require `jq`.

Verify that Buildx is available:

```bash
docker buildx version
```

On CachyOS and Arch Linux, install the plugin with:

```bash
sudo pacman -S docker-buildx
```

The generated AppImage does not depend on the host `libfuse2` userspace library. Normal execution still
requires Linux kernel FUSE support; AppImage's extract-and-run fallback remains available on systems where
mounting through FUSE is unavailable.

### Build
```
chmod +x build/AppRun build/build-appimage.sh 
./build/build-appimage.sh
```

Before starting Docker or clearing `.build-work`, the script prepares `appimagetool` and the Type-2 runtime.
Their pinned SHA-256 values identify persistent copies under `.build-cache/appimage-tools/`; every reuse
checks both the checksum and ELF header. Downloads are published atomically only after verification.
Once both tools are cached, this step needs no network connection. Other build steps can still need network
access. If a tool cannot be downloaded or verified, the build stops before Docker work begins and preserves
the preceding `.build-work` directory. The tool cache is excluded from Git and the Docker context and can be
deleted when no build is using it; the next build will download the pinned tools again.

Official builds provide Retromind's ScreenScraper application credentials through two environment variables.
They are passed to BuildKit as secrets and embedded in the resulting assembly without being written to the
repository or printed by the build script:

```bash
RETROMIND_SCREENSCRAPER_DEVELOPER_ID=... \
RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD=... \
./build/build-appimage.sh
```

For repeatable local builds, the values can instead be stored as individual files in the Git-ignored
`.build-secrets/` directory:

```text
.build-secrets/RETROMIND_SCREENSCRAPER_DEVELOPER_ID
.build-secrets/RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD
```

Each file contains only its value. Restrict the directory and files to the local user (`chmod 700 .build-secrets`
and `chmod 600 .build-secrets/*`). Explicit environment variables take precedence over these files. Debug builds
also read the local files at runtime when started with the repository root as their working directory; release
builds receive the values only through the AppImage build script and embed them in the assembly.

Both credentials are optional for local builds, but ScreenScraper is unavailable when neither embedded credentials,
runtime variables nor local Debug credentials are present. Never embed ScreenScraper's separate developer-debug
password.

The version is read from `InformationalVersion` in `Retromind.csproj`. The build creates the primary release assets:

- `dist/Retromind-<version>-x86_64.AppImage`
- `dist/Retromind-<version>-x86_64.AppImage.zsync`
- `dist/Retromind-<version>-x86_64.AppImage.manifest.tsv`

The tracked `build/appimage-environment.env` is the reviewed build-environment lock. It pins the Debian 12
Bookworm OCI digest, separate Debian and Debian Security snapshot imports, and the exact official .NET 10 SDK
archive with its SHA-512. The SDK archive contains the runtime used for publishing, so the downloaded SDK and
runtime are protected by the artifact checksum rather than only by a checksum of an installer script. Normal
builds neither resolve newer tags nor contact mutable Debian mirrors; they reuse these pins and the Docker cache.

Update the environment only as an explicit maintenance action:

```bash
./build/update-appimage-environment.sh
git diff -- build/appimage-environment.env
./build/build-appimage.sh
```

The update script first resolves and validates every candidate value, downloads and verifies the complete .NET
SDK archive, and tests the signed Bookworm snapshots in a disposable container. It keeps APT signature checking
enabled while disabling the expired `Valid-Until` check required by historical snapshots. The existing lock is
atomically replaced only after Debian 12, glibc 2.36, the FFmpeg 5 branch and all candidate values pass validation.
Snapshot package downloads use HTTPS. Before the first APT request, download retries are disabled to mitigate
CVE-2026-109518 in older base images. A shared upgrade gate requires both `apt` and `libapt-pkg6.0` to be at least
2.6.2 before further package installation or lock publication; old snapshots without the fix deliberately fail.
The disposable update container bootstraps HTTPS using the host CA bundle. Regular Docker builds copy the CA
bundle from the already pinned Rust base image into minimal Debian stages, preserving locked build inputs without
an initial HTTP package install or disabled TLS verification. All three package-installing AppImage stages use
the same upgrade gate. Offline regression tests are part of the C#/xUnit suite in
`tests/Retromind.Tests/Build`. After building the Release test project, run only these checks with
`dotnet test tests/Retromind.Tests/Retromind.Tests.csproj --configuration Release --no-build --no-restore --filter 'FullyQualifiedName~Retromind.Tests.Build.AppImage'`.
They require Linux, standard shell utilities (including `setsid`) and `jq`; downloads, package management and
Docker commands are replaced by local test doubles, so no actual AppImage build or network access is involved.
If any step fails, the old lock remains in place. Review and commit the lock change only after testing the resulting
AppImage. A tested AppImage is then the release artifact; the release process must upload that exact file rather
than rebuilding it.

Every build embeds `AppImageBuildManifest.tsv` under `usr/share/doc/retromind/` and writes the corresponding TSV
beside the AppImage. It records source revisions, actual builder facts and Debian package versions, ELF dependency
classification, and SHA-256 hashes of the native libraries actually placed in the AppDir. Only the external copy
contains the finished AppImage's SHA-256, avoiding a circular checksum. Debian package rows are explicitly scoped
to the `final-appimage-builder` stage; the separate Legendary and Comet build stages are identified by their source
and builder pins instead. The final AppDir is checked with the pinned Debian 12 glibc loader under the actual VLC
and bundled-helper library search profiles, including each ELF object's `RPATH`/`RUNPATH`. ELF `DT_NEEDED` entries
are treated as mandatory, while required host-provided glibc and compiler-runtime libraries are documented instead
of being reported as missing bundle files. This is not a complete analysis of libraries selected dynamically by
application-specific `dlopen()` calls. Optional helpers and intentionally omitted plugins are listed separately.

These mechanisms provide traceability and a reusable, locked environment. They do not by themselves make the
output bit-for-bit reproducible: build timestamps, compiler/tool behavior, downloaded source archives and signing
or packaging metadata can still affect bytes. The manifest explains what was used; the environment lock prevents
unrequested base/package/.NET movement; true reproducibility would additionally require controlling every input,
timestamp and nondeterministic build step and comparing independent builds.

The bundled Legendary source revision and build-tool version are maintained centrally in
`build/legendary-version.env`. Legendary's own `uv.lock` supplies the exact Python dependency versions and hashes.
To update Legendary, change the values in that file, rebuild the AppImage and verify the Epic integration.

The Retromind-specific Comet fork revision, protocol submodule, and exact Rust builder image are pinned in
`build/comet-version.env`. Comet's committed `Cargo.lock` supplies the Rust dependency versions and checksums.
Update these pins together, rebuild the AppImage, and verify the secure stdin credential contract before changing
the bundled Comet version. Runtime compatibility remains experimental and varies between games.

The script uses an isolated Buildx builder named `retromind-appimage-v2`. Its BuildKit configuration reserves a
separate cache for downloaded and compiled Comet dependencies. After every build attempt, including a failed or
interrupted one, the script removes its temporary export container and limits regular builder layers to 30 GB;
the separate dependency cache is not included in that limit. Obsolete Retromind builder images are removed after
a successful build. The regular-layer cache limit can be changed for a single build without affecting other
Docker builders:

```bash
RETROMIND_BUILDX_CACHE_LIMIT=10gb ./build/build-appimage.sh
```

This override controls only the final pruning pass. Automatic BuildKit GC retains the limits configured
when the builder was created from `build/buildkitd.appimage.toml`; increasing the override alone does not
raise that automatic limit. The current 30 GiB limit is unchanged. Nested `bin`/`obj` directories, including
local test outputs, are excluded from the Docker context to avoid filling it with generated files.

Docker caching is only an optimization. The committed OCI digest, snapshot timestamps and verified download
hashes are the persistent environment definition when caches are empty or moved to another machine. The
Dockerfile frontend is likewise pinned by OCI digest; Docker Engine and Buildx remain host tools and are part of
the documented reproducibility boundary.

After the first successful build with `retromind-appimage-v2`, the obsolete cache from the former builder can be
removed once with `docker buildx rm retromind-appimage`.

## Build & Run
### IDE

Open `Retromind.sln` in your preferred .NET-compatible IDE, select `Retromind` as the startup project, and build and run it.

### CLI
```bash
dotnet restore
dotnet run --project Retromind.csproj
```

Start directly in BigMode:
```bash
dotnet run --project Retromind.csproj -- --bigmode
```

Or (if you run the built app directly):
```bash
./Retromind --bigmode
```

## Tests

The automated test suite is intentionally small and risk-focused. It protects the GOG install/uninstall
directory boundary, Retromind's portable path contract, prefix-path handling, category-scoped metadata
suggestions, and deterministic search-query matching. The tests use isolated temporary directories under
`/tmp` and include Linux symbolic-link, case-sensitivity, path-containment, migration, library-relocation,
and played/not-played filter cases.

Run the complete solution test suite:

```bash
dotnet test Retromind.sln
```

The test project lives in `tests/Retromind.Tests/`. New tests should preferably target deterministic
business rules, persistence behavior, path safety, multi-disc recognition, and scraper matching rather
than Avalonia view details.

## Configuration (portable)
Retromind stores data under its portable data root for portability:
- AppImage: directory of the AppImage file (ENV: `APPIMAGE`)
- Otherwise: app base directory (build output folder)

Make sure the folder is writable.

Ignored runtime files (not committed):
- `Library/`
- `Backups/`
- `app_settings.json`
- `retromind_tree.json` (+ `.bak` / `.tmp`)

A sample settings file is provided:
- `app_settings.sample.json`

### Metadata backups

Retromind can create versioned ZIP backups under `Backups/` next to the AppImage. Each archive contains
`retromind_tree.json`, `app_settings.json`, and a checksum-protected manifest. Open
**Settings -> Misc -> Metadata backups** to create, restore, or delete backups.

Automatic backups can be enabled globally and configured separately for application startup, accepted bulk
metadata edits, bulk scraping, and backup restore. Startup backups are disabled by default; the other three
triggers are enabled by default. Manual backups remain available when automatic backups are disabled. The ten
newest valid startup, bulk-edit, and bulk-scrape backups are retained together. Damaged archives are marked
invalid and neither count toward this limit nor get deleted automatically. Manual backups and pre-restore safety
backups are never removed automatically. After a restore, Retromind closes so the preceding in-memory state
cannot overwrite the restored files.

Restore defaults to **Library only**, which keeps the target system's emulator profiles, runner paths,
scraper configuration, UI preferences, and parental-control password. **Library and settings** restores the
complete archived application configuration as well. Item protection flags belong to the library and are
therefore restored in either mode.

Metadata backups intentionally exclude `Library/`, games, artwork, videos, music, manuals, themes, portable
`Home/` data, external save files, and credentials stored in the host secret service. They are quick rollback
points, not a replacement for copying the complete portable Retromind directory to another drive.

### LibVLC hardware decoding (BigMode previews)

Retromind uses **LibVLC** for video previews in BigMode.  
The hardware decoding mode is configurable via `app_settings.json`:

```jsonc
"VlcHardwareDecodeMode": "none" // or "auto", "vaapi"
```

Supported values (depend on the host system / VLC build):

- `"none"`  
  Always use software decoding.  
  Safest default for unknown systems and portable AppImage builds.

- `"auto"`  
  Let VLC/FFmpeg pick a suitable hardware backend if available.  
  Good compromise on well-configured desktop systems.

- `"vaapi"`  
  Force VAAPI hardware decoding on compatible Linux systems (Intel/AMD iGPU).  
  Can noticeably reduce CPU usage and make high-resolution videos smoother,
  but may fail on systems with broken/incomplete VAAPI setups.

If the value is missing or invalid, Retromind falls back to `"none"`.

For the **AppImage**, `"none"` is recommended as default for maximum compatibility.  
On your own machine you can set `"vaapi"` in `app_settings.json` if VAAPI works
well (e.g. smoother BigMode videos, lower CPU load).

### AppImage portable HOME/XDG mode

Retromind can optionally redirect `HOME` and the `XDG_*` paths into a local
`Home/` folder next to the AppImage.

Important behavior:
- This setting affects the **Retromind AppImage process** itself.
- External launches (native apps, emulators, scripts, Steam/UMU/Proton wrappers) default to **host HOME/XDG** for compatibility.
- If you want portable child-process storage, set emulator/item overrides (`XDG_*`, optional `HOME`) explicitly.
- Portable mode is therefore **two-step**:
  1) Retromind itself is portable via `UsePortableHomeInAppImage`
  2) each launched tool/app is portable via emulator/item `XDG_*`/`HOME` overrides

The recommended way to enable this mode is **Settings -> Misc -> Use portable HOME/XDG for AppImage**.
After confirmation, Retromind enables forced mode so existing host values are redirected as well.

For equivalent manual configuration in `app_settings.json`, set both values:

```json
"UsePortableHomeInAppImage": true,
"ForcePortableHomeInAppImage": true
```

Notes:
- Only applies when running as **AppImage**.
- Requires a **restart** to take effect.
- With `ForcePortableHomeInAppImage` set to `false`, only environment variables that are currently unset are redirected.
- New emulator profiles default to **Host** XDG context for compatibility.
- In emulator settings, you can use presets to quickly set portable `XDG_*` (and optional `HOME`) per profile.

Switching back to normal mode:
- Set `"UsePortableHomeInAppImage": false` and restart Retromind.
- Retromind and external launches will use the host defaults again (unless you set explicit per-emulator/per-item overrides).
- Existing files under `Retromind/Home/` are kept as-is; they are not deleted automatically.

### Portable layout on USB sticks / external drives

Retromind is designed to work well from a single portable folder (e.g. on a USB stick)
together with your ROMs and native games. The core idea:

- The directory that contains the Retromind binary/AppImage is treated as the **portable data root**.
- Any files *inside* this directory (or subdirectories) are stored as **relative paths** in the library.
- On another Linux system, as long as you copy/mount the entire directory tree, Retromind will
  resolve these relative paths correctly, regardless of the exact mountpoint or user name.

To enable relative launch paths, turn on **Prefer portable launch paths** in settings.
This will:
- store new imports under the data root as `LibraryRelative` paths
- migrate existing item launch paths during library saves
- normalize emulator settings paths (emulator executable, `XDG_*`, and known path-like env vars such as `HOME`/`DOTNET_CLI_HOME`/`PROTONPATH`) to data-root-relative values when possible

You can also trigger a one-time migration from the settings dialog.

A practical layout might look like this:

```text
Retromind/
├── Retromind-<version>-x86_64.AppImage
├── Library/
│   └── Prefixes/
├── ROMs/
│   ├── SNES/
│   └── PSX/
├── NativeGames/
└── Themes/
```

If you add ROMs or native games from anywhere *inside* the `Retromind/` folder:

- Retromind will detect that their absolute paths are under the portable root,
- convert them once to **library-relative** paths in the JSON database,
- and resolve them at runtime against the current AppImage directory.

This means:

- Moving the entire `Retromind/` folder to another machine or mounting it under a different path
  will **not** break those entries.
- Only data stored outside of `Retromind/` (e.g. `/home/user/Downloads/…`) is saved as an absolute path
  and depends on the original mountpoint.

### Wine prefixes and portability

When launching items that use Wine/Proton/UMU, Retromind can automatically create and
remember a **per-item Wine prefix** in the library:

- Prefixes are stored under `Library/Prefixes/…` (inside the portable root).
- The stored prefix path is **relative** to the library root.
- On another system, as long as the whole `Retromind/` folder moves together,
  the same prefixes will be reused.
- Broken absolute runtime links created internally by Proton are repaired against the currently selected Proton
  version before launch and before later GOG update/DLC installer runs.

Note:

- The prefix itself is portable within Retromind’s folder.
- Game saves/configs remain host-user specific by default.
- If needed, you can override `XDG_*` (and optionally `HOME`) per emulator/item.
- Even with overrides, full portability is launcher-dependent; some tools still rely on host state.

### Wine/Proton runner version management

Retromind supports managed Wine/Proton runtime versions and lets you select them on:

- emulator level (default for all items using that emulator)
- item level (optional override)

#### 1) Configure available runner versions

In **Settings -> Runner** you can:

- add external Wine/Proton directories manually
- download/install GE-Proton releases (stored under `Emulators/ProtonVersions` in the portable root)
- remove versions (with replacement selection when still in use)

GE-Proton source:

- Repository: https://github.com/GloriousEggroll/proton-ge-custom
- Releases API used by Retromind: https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases

Retromind does not claim ownership of GE-Proton. Names, trademarks, and licenses remain with their respective owners.
Thanks to GloriousEggroll and all contributors for maintaining and publishing GE-Proton.

#### 2) Set emulator default runner

In **Settings -> Emulators -> Advanced**:

- enable **Use per-game prefix (WINEPREFIX)** for the emulator profile
- set **Runner type** (`Auto`, `UmuProton`, `Wine`, `Generic`)
- choose **Default runner version**

Notes:

- If **Use per-game prefix (WINEPREFIX)** is disabled, emulator-level default runner selection is disabled.
- `Auto` keeps compatibility heuristics; explicit types (`UmuProton`/`Wine`) are recommended for fixed setups.

#### 3) Optional item-level override

In **Edit Item -> Prefix (Wine/Proton/UMU)**:

- select a per-item **Wine/Proton version** to override the emulator default
- leave it on **None** to inherit the emulator default
- the dialog shows which runner is currently inherited from the emulator

Effective priority:

1. Item runner version (if set)
2. Emulator default runner version
3. No explicit runner version (launcher/env behavior only)

### Native games on the stick

Native games that live under the `Retromind/` directory tree (e.g. `Retromind/NativeGames/MyGame/...`)
are resolved the same way as ROMs:

- Internally, Retromind stores their launch paths relative to the portable root.
- On a different Linux system, launching still works as long as:
  - the game files remain in the same relative position under `Retromind/`,
  - system-level dependencies (e.g. libraries, drivers) required by the game are available.

Game-specific saves/configs stored under the user’s home directory are not moved automatically;
they will behave like any regular native Linux game when run on a different machine.

## Launch arguments placeholders

When configuring emulator profiles or per-item launch arguments, Retromind supports a few simple placeholders that are expanded at launch time:

- `{file}`  
  Full path to the primary launch file (quoted when needed).
- `{fileDir}`  
  Directory of the primary launch file (no trailing slash).
- `{fileName}`  
  File name including extension (e.g. `cabal.zip`).
- `{fileBase}`  
  File name without extension (e.g. `cabal`).

These placeholders can be used in both:

- **Emulator profile arguments** (`EmulatorConfig.Arguments`)
- **Per-item arguments** (`MediaItem.LauncherArgs`), which are combined with the profile arguments.

### Example: Flatpak MAME via emulator profile

To launch the Flatpak MAME build using ROM short names derived from the file path:

- **Executable path**:  
  `flatpak`
- **Default arguments**:  
  `run org.mamedev.MAME {fileBase}`

With a ROM stored as:
```text
/run/media/…/MAME/NameOfROM.zip
```

Retromind expands `{fileBase}` to `NameOfROM` and starts:
```bash
flatpak run org.mamedev.MAME NameOfROM
```

Make sure the ROM directory is part of MAME’s `rompath`, or pass it explicitly:
```text
run org.mamedev.MAME -rompath "{fileDir}" {fileBase}
```

which yields, for the example above:
```bash
flatpak run org.mamedev.MAME -rompath "/run/media/…/MAME" NameOfROM 
```

### Example: Wine / UMU wrappers

For Wine-based games (e.g. via UMU) you can keep most logic in the emulator profile:
```text
umu-run --some-default-options {file} 
```

and use per-item arguments only for game-specific flags, e.g.:
```text
--use-special-mode 
```

Retromind combines profile + item arguments into a single command line while expanding the placeholders as described above.

## API keys / Secrets (Scrapers)
Retromind does **not** bundle personal user API keys. Providers that require personal credentials read them
from the scraper configuration in the settings dialog. Official builds do embed Retromind's application-level
ScreenScraper access, while an optional personal ScreenScraper account is configured separately by the user.
OpenLibrary does not require credentials, and the Google Books API key is optional.

Scraper API keys, passwords, and client secrets are stored in the current computer's system keyring. After a
successful migration they are no longer written to `app_settings.json` or new metadata backups. Scraper profiles,
usernames, client IDs, and preferences remain portable. After moving a portable Retromind library to another
computer, enter its scraper secrets again. Existing encrypted settings values are migrated automatically only
after Retromind has written and verified them in the keyring; if the keyring is unavailable, the legacy copy is
retained to prevent data loss. Older settings copies and backup archives can therefore still contain the former
reversibly encrypted values; delete those copies or rotate the affected credentials if they may have been exposed.

### Scraper metadata coverage

The table below shows which metadata fields are currently populated by each provider.
`Source` is populated for all providers.

| Provider | Description | ReleaseDate | Rating | Developer | Genre | Platform | Publisher | Series | ReleaseType | SortTitle | PlayMode | MaxPlayers | CustomFields |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| IGDB | yes | yes | yes | yes | yes | yes | yes | yes | yes | yes | yes | - | `IGDB.Slug` |
| TheGamesDB | yes | yes | yes | yes | yes | yes | yes | - | - | - | - | yes | - |
| TMDB | yes | yes | yes | - | - | - | - | - | yes | yes | - | - | - |
| OpenLibrary | - | yes | - | - | - | - | yes | yes | yes | yes | - | - | - |
| Google Books | yes | yes | - | - | - | - | yes | - | yes | yes | - | - | - |
| ComicVine | yes | - | - | - | - | - | yes | yes | yes | yes | - | - | `IssueNumber`, `StartYear` |
| SteamGridDB | - | - | - | - | - | - | - | - | - | - | - | - | - |
| ScreenScraper | yes | yes | yes | yes | yes | yes | yes | - | - | - | - | yes | - |
Notes:
- `CustomFields` are provider-specific key/value pairs and may vary by API response quality.
- Missing values are normal when the upstream provider does not return that field for a specific item.
- SteamGridDB is an artwork-focused provider and currently supplies cover, wallpaper and logo assets.
- ScreenScraper can additionally supply preview-video assets when they are available. Preview-video imports can be enabled separately in the scraper import settings and are supported by both manual and bulk scraping.
- ScreenScraper automatically attempts exact ROM identification during manual and bulk metadata searches when a
  supported technical game system and an existing primary game file are available. It sends the file size plus
  CRC32, MD5 and SHA-1 in one API request. A successful match avoids a separate title request; unknown ROMs fall
  back to a system-constrained title search, while unsupported or incomplete items use ordinary title search.
  ScreenScraper bulk jobs run sequentially to respect conservative account limits.
- **Known ScreenScraper limitation.** A title search for *Metroid: Zero Mission* may return only ROM hacks.
  In the manual metadata dialog, search for `Metroid` with the Game Boy Advance filter and choose the original release.
- Providers can expose optional preview and result-enrichment capabilities. The manual dialog loads
  lightweight result previews first and requests fuller data only for the selected result; bulk scraping
  enriches only an accepted match.
- TheGamesDB bulk searches use only the first probability-ranked result page, resolve supplemental names and artwork
  only for accepted matches, and reuse resolved names during the current session. The operation runs sequentially
  and stops when TheGamesDB reports that the configured key's request allowance has been exhausted.
- Manual scraping lets you choose individual changed metadata fields and media assets. Existing media is retained,
  and selected new media is added as another variant instead of replacing it.
- EmuMovies is currently not listed here because its API is being reworked.

### Where to get API keys

You need to create your own API keys on the respective provider pages:

- **TMDB (The Movie Database)**  
  Create a free account at:  
  https://www.themoviedb.org/  
  Then go to *Settings → API* in your profile and request an API key (v3 auth).
  Enter this key in the TMDB scraper configuration in Retromind.

- **IGDB (via Twitch Developer)**
  1. Create a Twitch Developer account:  
     https://dev.twitch.tv/
  2. In the Developer Console, create an application to obtain:
    - `Client ID`
    - `Client Secret`
  3. Enter both values in the IGDB scraper configuration in Retromind.

- **TheGamesDB**
  1. Create an account at <https://thegamesdb.net/>.
  2. Log in and obtain your key from <https://api.thegamesdb.net/key.php>.
  3. Enter the key in the TheGamesDB scraper configuration in Retromind.

- **SteamGridDB**
  1. Create an account at:
     https://www.steamgriddb.com/
  2. Generate a personal API key under *Preferences → API*:
     https://www.steamgriddb.com/profile/preferences/api
  3. Enter the key in the SteamGridDB scraper configuration in Retromind.

- **ComicVine**
  1. Create a ComicVine account.
  2. Log in and obtain your key from <https://comicvine.gamespot.com/api/>.
  3. Enter the key in the ComicVine scraper configuration in Retromind.

- **Google Books (optional)**  
  The Google Books API can be used without a key in many cases, but you may
  configure an API key to raise limits:  
  https://console.cloud.google.com/apis/library/books.googleapis.com  
  Create a project, enable the Books API, and create an API key. Enter it in
  the Google Books scraper configuration in Retromind.

- **ScreenScraper (recommended)**
  1. Create a personal account at <https://www.screenscraper.fr/>.
  2. Enter your ScreenScraper username and password in Retromind.

  Official Retromind builds already contain the separate application credentials approved for Retromind.
  A personal account is therefore not an application key, but it provides the user's own quota and makes access
  more reliable when anonymous API access is restricted. Both account fields must be entered together or both
  left empty.

Each user is responsible for their own API keys and must comply with the
respective provider terms of service.

## Steam Achievements (Experimental)

Retromind can show the achievement progress recorded by Steam for imported Steam games. Steam remains
responsible for unlocking and synchronizing achievements; Retromind only reads and presents the resulting
progress. The Steam App ID stored during library import provides the game identity automatically, so no
separate per-game identification is needed.

### Connect the Steam account

1. Make sure at least one Steam library path is configured under **Settings -> Integrations -> Steam**.
2. Register a personal Steam Web API key at <https://steamcommunity.com/dev/apikey>. Steam currently requires
   the Steam Mobile Authenticator before a personal key can be registered. If the form requests a domain for
   this local desktop integration, the Retromind project-page host is `dark574.github.io`.
3. Enable Steam achievements below the library paths in the same settings tab.
4. Select one of the locally detected Steam accounts, or enter its 17-digit SteamID64 manually.
5. Enter the Web API key, select **Test connection**, and save the settings.

The profile's game details must be accessible through the Steam Web API. If progress cannot be loaded, check
the account's Steam profile privacy settings. The API key is stored through the system keyring and is never
written to `app_settings.json`, the library, or metadata backups. When no persistent keyring is available,
the key remains available only for the current Retromind session.

### Progress and hidden achievements

Select an imported Steam game to see its completion summary in the desktop detail panel. Expand the list to
view titles, descriptions, icons, unlock state, and unlock time. The shared BigMode achievement browser is
available through the normal Details/Achievements control and can be disabled independently in the Steam
settings.

Locked hidden achievements reveal neither their title, description, nor icon. Retromind only shows how many
hidden achievements remain; their real information appears after Steam reports them as unlocked. Results are
kept in a short-lived memory cache to avoid repeated API calls while browsing, and the last successful progress is
stored locally for offline viewing after a restart. Achievement icons that have been displayed are cached there as
well. Normal library browsing reuses progress for one hour and the mostly static Steam achievement definitions for
30 days. Manual refreshes and completed tracked sessions still request the latest progress immediately. If a watch
process is configured, Retromind refreshes the
selected game's progress automatically after that process exits. Without process monitoring, launching through
Steam remains a delegated handoff without a reliable game-exit signal; use **Refresh** in the desktop details after
returning from the game.

## GOG Achievements (Experimental)

Retromind can show native GOG achievement progress and use the bundled Comet service to synchronize newly unlocked
achievements for compatible games. Sign in under **Settings → Integrations → GOG**, enable the experimental GOG
Galaxy services, and import the game from GOG or link an existing library item through **Store → Link to GOG
game**. Retromind then shows the progress, rarity, unlock times, and privacy-safe hidden achievements in the desktop
details and shared BigMode achievement browser.

The last successful progress response is stored in an account-separated local cache, so it remains available when
GOG cannot be reached after a restart. Cache paths contain a hash instead of the Galaxy user ID and no credentials
are written to the cache. Achievement icons that have been displayed are retained alongside it for offline use.
Normal library browsing reuses progress for one hour; use **Refresh** in the desktop details to request the latest
server state manually. Retromind also refreshes immediately after a completed tracked session.

Comet starts only while Retromind directly tracks an eligible GOG-linked game. Whether a title can unlock and
synchronize achievements depends on the Galaxy SDK included by that game; native Linux, Wine, Proton, and UMU
support therefore varies by title. A Comet startup or synchronization problem does not block the game launch.
Credential-redacted errors are retained in `Tools/Comet/Data/comet-errors.log` for diagnosis.

## RetroAchievements (Experimental)

The RetroAchievements integration is currently **experimental** and has not yet been broadly tested across
the many supported systems, game-file formats, and emulator configurations. Existing functionality should
be usable, but identification or progress display may still expose compatibility gaps. Test reports are welcome.

Retromind can identify compatible game files through RetroAchievements and show the configured user's
achievement progress, badges, points, unlock times, and separate Casual/Hardcore summaries in the desktop
detail panel. BigMode themes can additionally provide a compact progress summary; this can be disabled
independently in the RetroAchievements settings.

Retromind does not unlock achievements itself. Achievement unlocking is handled by a compatible emulator
with RetroAchievements enabled. Configure the same RetroAchievements account in the emulator if you want
the progress shown by Retromind to reflect your gameplay.

### 1. Create and connect an account

1. Create an account at <https://retroachievements.org/>.
2. While signed in, open the account control panel and copy the **Web API key** from its **Keys** section:
   <https://retroachievements.org/controlpanel.php>
3. In Retromind, open **Settings -> Integrations -> RetroAchievements**.
4. Enable the integration and enter your username and Web API key.
5. Select **Test connection**, then save the settings.

Use the Web API key, not an emulator password, Connect API token, or another API credential. The official
[RetroAchievements API guide](https://api-docs.retroachievements.org/getting-started.html) also explains where
to find this key and recommends treating it like a password.

When a system keyring is available, Retromind stores the key there. It is never written to
`app_settings.json`, the library, metadata backups, or the RetroAchievements cache. Without an available
keyring, the key remains available only for the current Retromind session.

### 2. Assign the game system

RetroAchievements identification needs the technical game system in addition to the ROM/disc file:

1. Right-click the category containing the games and open **Settings**.
2. Under **Integrations**, select the correct **Game system** and save.

The assignment is inherited by child categories and games unless they override it. It is independent of the
free-text platform metadata and the selected emulator. Only systems supported by Retromind's bundled
RetroAchievements hashing library are eligible; the mass-identification menu is disabled for unsupported
system assignments.

### 3. Identify games

There are three supported workflows:

- **Single game:** Open **Edit media -> General**, select or inherit the game system, then choose
  **Identify game** in the RetroAchievements section. Save the media entry to retain the match.
- **Existing category:** Right-click the category and choose **Search RetroAchievements (All)...**. The scan
  includes descendant categories, skips games already identified, and retains completed matches if canceled.
- **ROM folder import:** When importing through **Import -> Local folder (ROMs)**, identification runs
  automatically if the integration is configured and the target category has a supported game system.

Identification uses the game file's system-specific RetroAchievements hash rather than its filename. A
compatible dump is therefore required; a correct title alone is not sufficient. Disc images in CHD format
are supported through the bundled decoder.

### 4. View and refresh progress

Select an identified game to see its progress in the right-hand detail panel. The achievement list can be
expanded to show badges, descriptions, points, unlock state, and unlock time. The Default and Prism BigMode themes
show a compact Casual/Hardcore summary after the selection has settled. With the default controls, press
**X / Square** on a controller or **I** on the keyboard to open the detailed achievement browser. Navigate badges
with the D-pad or arrow keys and close it with **X / Square**, **B / Circle**, Backspace, or **Esc**. These inputs
follow their assignments under **Settings → Controls**. Badge images are downloaded lazily when
the detailed view is opened. Retromind refreshes the selected game after a normally tracked play session;
**Refresh** can also be used manually in the desktop view.

Successful progress responses and badge images are cached locally. If RetroAchievements is temporarily
unavailable, Retromind can display the latest cached progress and marks it as cached data. The cache is stored
under `Cache/RetroAchievements` in the portable data root, or under
`Home/.cache/retromind/RetroAchievements` when portable AppImage HOME is enabled.

Thanks to the RetroAchievements team and community for providing the achievement database, Web API, artwork,
and rcheevos library that make Retromind's RetroAchievements integration possible.

## Wayland / X11 note (VLC video embedding)
Retromind uses X11/XWayland by default. Avalonia 12.1's native Wayland backend is available as an
**experimental opt-in**:

```bash
./Retromind-<version>-x86_64.AppImage --avalonia-platform=wayland
```

For source builds, pass the Retromind argument after the `dotnet run` separator:

```bash
dotnet run --project Retromind.csproj -- --avalonia-platform=wayland
```

When Wayland is requested, Retromind uses Avalonia's Wayland initialization fallback and starts with X11
if the native backend cannot be initialized. Omit the option or pass `--avalonia-platform=x11` to select
X11 explicitly. `--avalonia-platform=auto` intentionally keeps the stable X11 default; Wayland always
requires an explicit opt-in.

The Wayland backend is still classified as experimental by Avalonia. Retromind also depends on native
integration for **LibVLC video embedding**, so this path needs additional real-world testing. The embedded
GOG login uses WPE WebKit's offscreen renderer and is independent of the selected Avalonia X11/Wayland backend.

Source: <https://docs.avaloniaui.net/docs/platform-specific-guides/linux#wayland>

## SortTitle
- Retromind sorts media entries by `SortTitle` attribute if it is set.
- If `SortTitle` is empty, Retromind falls back to `Title`.
- This is useful for series ordering (for example: `Series 001 - ...`, `Series 002 - ...`).

## Search (Power Query)
- Available in both search fields: global search and local node search.
- Plain text terms search title by default.
- Field terms: `key:value` or `key=value`.
- Metadata and media completeness terms: `has:<field>` and `missing:<field>`.
- Year comparisons: `year:>=YYYY`, `year:>YYYY`, `year:<=YYYY`, `year:<YYYY` (or exact `year:YYYY` / `year=YYYY`).
- Logical operators: `AND`, `OR`, `NOT`, and parentheses `(` `)`.
- Space between terms is treated as `AND`.
- In mixed queries, plain terms still search title (example: `zelda AND platform:switch`).
- Use quotes for values with spaces (example: `developer:"Treasure Co. Ltd."`).

Supported keys (aliases included):
- `title`, `sorttitle`, `description`/`notes`, `developer`, `publisher`, `platform`, `source`
- `genre`, `series`, `releasetype`, `playmode`, `players`/`maxplayers`
- `status`/`state`, `year`, `date`/`released`, `tag`/`tags`, `id`, `favorite`, `played`/`started`, `store`, `gogupdate`
- Media fields: `cover`, `wallpaper`, `logo`, `video`, `marquee`, `music`, `banner`, `bezel`, `controlpanel`, `manual`, `screenshot`
- `played:true` matches an item when it has a launch count, recorded play time, or a last-played timestamp;
  `played:false` matches items without any of that play evidence.
- Custom fields:
  - `cf:<text>` searches custom field keys and values.
  - `cfk:<text>` searches only custom field keys.
  - `cfv:<text>` searches only custom field values.
  - `cf.<fieldname>:<text>` searches a specific custom field key (example: `cf.rating:5`).

Examples:
- `zelda` -> title-only search
- `platform:snes AND developer:nintendo`
- `maxplayers:2 AND status:completed`
- `year=1998 favorite=true`
- `status:incomplete AND played:true`
- `status:incomplete AND played:false`
- `year:>=1995 AND year:<2000`
- `missing:genre OR missing:developer`
- `missing:logo OR missing:music`
- `has:genre AND NOT genre:unknown`
- `store:gog AND gogupdate:true` (or the shorthand `has:gogupdate`)
- `(genre:platformer OR genre:metroidvania) AND NOT missing:rating`
- `cf.rating:5`
- `zelda AND platform:switch`

## Epic Games (Experimental)

The native Epic Games integration is currently **experimental**.
Please test it carefully and expect rough edges or breaking behavior between alpha releases.
The official Retromind AppImage includes Legendary, so neither Heroic Games Launcher nor the Epic Games
Launcher is required.

### Requirements

- An Epic Games account and internet access for authentication and library operations.
- Retromind launches Epic Games titles with its own configured Wine or Proton runner; no runner setup in
  Heroic Games Launcher or the Epic Games Launcher is used.
- Proton launches require `umu-run` to be available in `PATH`.

### Usage

- Run **Import > Epic games** on any target category. Retromind opens the Epic Games sign-in in the system
  browser and asks for the displayed `authorizationCode` or complete JSON response when authentication is required.
- Use the picker to import selected owned games. Existing library items can also be linked to an Epic Games title
  without losing their media, metadata, user fields or play statistics.
- Install linked games through Retromind and choose the installation directory and Wine/Proton runner. Downloads
  are resumable and Retromind creates a game-specific prefix where required.
- Installed games can be updated, repaired, uninstalled and managed together with their owned DLCs. Repair verifies
  the installed files and downloads only missing or damaged data.
- Retromind keeps Legendary and its configuration below `Tools/Legendary` inside the portable data root. Epic
  authentication data is not written to Retromind's normal settings or library backups.

## GOG (Experimental)

The native GOG integration is currently **experimental**.
Please test it carefully and expect rough edges or breaking behavior between alpha releases.

### Requirements

- Linux desktop session with X11/XWayland, or native Wayland through the experimental opt-in described above.
- Secret store support:
  - preferred: Secret Service (`secret-tool`, GNOME Keyring/KWallet/libsecret backend)
  - fallback: in-memory session storage (non-persistent)
- For embedded OAuth login dialogs: a compatible host WPE WebKit runtime with the legacy libwpe/FDO API
  required by WebView 12.1.1. Modern WPE packages alone may not satisfy this; see the
  [WPE runtime compatibility analysis](docs/gog-wpe-runtime.md).
  - WebKitGTK is not required for GOG authentication.
  - If WPE WebKit is unavailable, Retromind falls back to system browser login with manual callback URL input.
  - Only in this fallback flow: after GOG finishes loading its final callback page, copy the URL from the
    browser address bar and paste it into Retromind.
  - Set `RETROMIND_GOG_FORCE_BROWSER_LOGIN=1` to force this fallback for testing or troubleshooting.

### Usage

- Run **Import > GOG games** on any target node.
- Use the picker dialog to select individual titles, or choose all filtered titles to import the complete
  owned library. Games already present in the target node are not added again.

- Install a linked title without a launch configuration by using its main **Install** action. Retromind
  downloads the selected Linux or Windows installer, supports resumable downloads, runs the installer,
  and derives a launch configuration where possible.

- Uninstall actions remove an installation only when the directory passes the path-safety policy and
  contains a matching Retromind ownership marker. Files outside the owned install directory are not
  treated as disposable application data.
- With **Prefer portable launch paths** enabled, GOG installations inside Retromind store their install root
  relative to the portable data root. Existing and deliberately external absolute install paths remain
  supported.

### Update workflow (Experimental baseline)

- Update checks are only performed for installed GOG-linked items.
- Checks are triggered automatically:
  - when selecting an installed GOG item in the UI
  - and by a background sweep (currently every 24 hours)
- If an update is detected, Retromind shows:
  - an update badge in the media details
  - an **Update** action button (same panel as install/reinstall actions)
- Running **Update** installs the current main-game package in place. It never deletes the existing game folder
  and does not offer the destructive **Clean install** option.
- After an update, Retromind automatically reinstalls every DLC previously installed through Retromind with its
  current package for the selected platform. Owned but uninstalled DLCs are not added. Failed or unavailable DLCs
  do not stop the remaining DLCs and keep the GOG update indicator active. The installer's staging-data choice
  applies to both the main-game package and every automatically reinstalled DLC package.
- Use **Reinstall** when you deliberately want a clean installation. Its optional **Clean install** mode deletes
  the contents of the Retromind-managed game folder, including mods and other files stored there, after an explicit confirmation.
  A separate Wine/Proton prefix and its Winetricks changes are preserved. A collapsed checklist lets you choose
  which previously installed DLCs are restored afterwards; all are selected by default. Without **Clean install**,
  Retromind forces all installed DLCs to be reapplied because deselected DLC files would otherwise remain in place.
- Important baseline note:
  - reliable version/signature comparison requires an install fingerprint from Retromind.
  - If a title was installed outside Retromind or before this metadata existed, run one reinstall via Retromind to establish the baseline.

## Architecture
See [`docs/architecture.md`](docs/architecture.md).
For native GOG provider status and design notes, see [`docs/gog-provider.md`](docs/gog-provider.md).

## Contributing

Contributions are welcome!  
Before opening issues or pull requests, please have a look at:

- [`CONTRIBUTING.md`](CONTRIBUTING.md) – contribution guidelines
- [`CODE_OF_CONDUCT.md`](CODE_OF_CONDUCT.md) – expected behavior in the project community

## Contact

- Bug reports and feature requests: [GitHub Issues](https://github.com/Dark574/Retromind/issues)
- Questions and general discussion: [GitHub Discussions](https://github.com/Dark574/Retromind/discussions)
- Private contact: [retromind.project@proton.me](mailto:retromind.project@proton.me)
- Security vulnerabilities: [private vulnerability reporting](https://github.com/Dark574/Retromind/security/advisories/new)

## License
GPL-3.0-only (see `COPYING`).

### Third-party trademarks

Third-party product names and trademarks are used only to identify the systems and services
that Retromind supports. They remain the property of their respective owners.

“Super Nintendo Entertainment System” and “SNES” are trademarks of Nintendo. Retromind
is an independent project and is not affiliated with, sponsored by, or endorsed by Nintendo.

“PlayStation” is a trademark of Sony Interactive Entertainment. Retromind is an
independent project and is not affiliated with, sponsored by, or endorsed by Sony.
