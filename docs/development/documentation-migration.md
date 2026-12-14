# Documentation migration record

[Documentation index](../documentation.md)

Stage A reorganizes the documentation from the
[pre-migration README](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/README.md).
The Markdown on the development branch describes 0.2.6-alpha. The
[0.2.5-alpha README](https://github.com/Dark574/Retromind/tree/v0.2.5-alpha#readme) remains the reference for
the published release.

## README section mapping

| Previous main section | Current location | Content retained |
| --- | --- | --- |
| Website | [Project website](https://dark574.github.io/Retromind/) and [README](https://github.com/Dark574/Retromind#website) | GitHub Pages address. |
| Status | [README](https://github.com/Dark574/Retromind#status) and [Getting started](../user/getting-started.md#version-and-system-requirements) | Alpha and migration policy, settings and library file formats, CachyOS testing, Debian/glibc baseline, distribution coverage and backup guidance. |
| Key features | [README](https://github.com/Dark574/Retromind#key-features) | Library, metadata, search, launch diagnostics, stores, achievements, BigMode and portability highlights. |
| Screenshots | [README gallery](https://github.com/Dark574/Retromind#screenshots) and [BigMode guide](../user/bigmode.md) | Four images and their attribution, desktop panel layout, the default theme, both input maps, game-stop confirmation, reassignment, page sizes, hold acceleration, Home and Back, search and alphabet controls. |
| Requirements | [AppImage requirements](../user/getting-started.md#version-and-system-requirements) and [source requirements](build-and-test.md#system-requirements) | Architecture, glibc, display backends, bundled runtimes, .NET SDK, compiler, LibVLC, libarchive and RAR reader. |
| Getting started (first run) | [First run](../user/getting-started.md#first-run) and [source configuration](build-and-test.md#source-build-configuration) | Download and make executable, settings on first start, optional credentials, portable-root differences and update instructions. |
| Build AppImage (portable release, includes VLC) | [AppImage packaging](appimage.md) and [FUSE fallback](../user/getting-started.md#if-the-appimage-cannot-mount) | Build and maintenance commands, dependencies, secrets and their precedence, build inputs and pins, manifests, checksum and loader checks, cache behavior, reproducibility limits and release artifacts. |
| Build & Run | [Build and run](build-and-test.md#build-and-run) | IDE startup project, CLI commands and both direct BigMode starts. |
| Tests | [Tests](build-and-test.md#tests) and [Automated tests](../architecture.md#automated-tests) | Solution test command, isolated scratch directories, test location and risk-based scope. |
| Configuration (portable) | [Portable library](../user/portable-library.md), [LibVLC decoding](../user/video-and-display.md#libvlc-hardware-decoding) and [Wine/Proton launch](../user/launching-games.md#wine-prefixes-and-portability) | Runtime files and sample settings, backup triggers/retention/exclusions/restore, all decoding modes, HOME/XDG switches, external-drive layout, path migration, prefixes, all runner types and priority, and native game dependencies. |
| Launch arguments placeholders | [Launch arguments](../user/launching-games.md#launch-arguments-placeholders) | Four placeholders, profile/item combination, both MAME examples and the Wine/UMU wrapper example. |
| API keys / Secrets (Scrapers) | [Scraper guide](../integrations/scrapers.md) | Complete provider matrix, metadata and media retrieval rules, provider account steps and registration URLs, ScreenScraper ROM lookup and exception, quota behavior and keyring migration warnings. |
| Steam Achievements (Experimental) | [Steam achievements](../integrations/achievements.md#steam-achievements-experimental) | Account requirements, privacy, keyring fallback, hidden achievements, cache periods and refresh and process-watch behavior. |
| GOG Achievements (Experimental) | [GOG achievements](../integrations/achievements.md#gog-achievements-experimental) | Comet eligibility, linking, launch behavior, privacy, offline cache, refresh and log path. |
| RetroAchievements (Experimental) | [RetroAchievements](../integrations/achievements.md#retroachievements-experimental) | Account setup, inherited system assignment, three identification workflows, hashes and CHD, BigMode controls, offline cache, limitations and credits. |
| Wayland / X11 note (VLC video embedding) | [Wayland and X11](../user/video-and-display.md#wayland-and-x11) | Opt-in commands for AppImage and source, X11 fallback, `x11` and `auto` switches, video limitations and GOG WPE independence. |
| SortTitle | [SortTitle](../user/search-and-sorting.md#sorttitle) | Field priority, fallback and series ordering example. |
| Search (Power Query) | [Power Query](../user/search-and-sorting.md#power-query) | Full grammar, operators, supported fields and aliases, play evidence, custom fields and all query examples. |
| Epic Games (Experimental) | [Epic Games](../integrations/epic-games.md) | Legendary, account and browser flow, UMU, import/linking, install paths, prefixes, repair and DLCs, and authentication storage. |
| GOG (Experimental) | [GOG](../integrations/gog.md) | WPE/Secret Service requirements, browser fallback flag and manual callback, import, install and uninstall safety, portable paths, update triggers, in-place update and DLC rules, clean reinstall warning and fingerprint baseline. |
| Architecture | [Architecture](../architecture.md) and [GOG provider design](../gog-provider.md) | Existing technical references. |
| Contributing | [README](https://github.com/Dark574/Retromind#contributing) | Contribution guidelines and code of conduct. |
| Contact | [README](https://github.com/Dark574/Retromind#contact) | Issue tracker, discussions, private email and security reporting. |
| License | [README](https://github.com/Dark574/Retromind#license) | GPL-3.0-only and the complete third-party trademark text. |

The full dedication remains at the top of the README. The GitHub Pages home keeps the existing imagery and
layout. Its previous run commands now live in [Getting started](../user/getting-started.md#first-run),
[Video and display](../user/video-and-display.md#wayland-and-x11) and [Build and test](build-and-test.md#build-and-run).
The [itch.io guide](../integrations/itch-io.md) carries the user-facing update and replacement procedure that
was in the [Download Manager guide](../download-manager.md). The latter remains the reference for shared queue behavior.

## Intentional technical corrections and additions

| Topic | Change and implementation evidence |
| --- | --- |
| Portable launch paths | The old overview implied that every path inside the data root is automatically relative. The guide now specifies eligible launch paths and the required **Prefer portable launch paths** setting. The default is off and the launch-path editor uses that flag when deciding how to store a path. [Configuration default](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/Models/AppSettings.cs#L25) · [Editor path handling](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/ViewModels/EditMediaViewModel.cs#L1706) |
| GOG update check interval | The 24-hour cadence is the default. Upcoming 0.2.6-alpha adds user-selectable intervals from 3 hours to 7 days. [Download settings](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/Models/DownloadSettings.cs#L17) · [Settings control](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/ViewModels/SettingsViewModel.Downloads.cs#L69) |
| CLI and test scope | The contributing guide uses separate `dotnet restore` and `dotnet build` commands. The tests guide retains their risk focus and directs readers to the current coverage description. The former description of the suite's size was time-dependent. [Existing CI commands](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/.github/workflows/ci.yml) · [Automated tests](../architecture.md#automated-tests) |
| AppImage startup and source requirements | The existing FUSE fallback now has the concrete `APPIMAGE_EXTRACT_AND_RUN=1` command used in release checks. LibVLC and its plugins provide video playback. The Linux libarchive build requirement and itch.io RAR reader are marked for 0.2.6-alpha, alongside the pinned Butler distribution and its bundled notices. [Release startup checks](../release-checklist.md#standard-appimage-build) · [Butler pins](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/build/butler-version.env) · [RAR reader selection](https://github.com/Dark574/Retromind/blob/f7281aaed22d7e7bdefccc67e02f7317917f1c89/Services/Stores/Itch/ItchArchiveReader.cs#L32) |
| Release and archive scope | The published 0.2.5-alpha documentation is linked by tag. itch.io account, catalogue, installation, update, uninstall and archive workflows are marked for the unreleased 0.2.6-alpha, together with the expanded GOG archive controls and play-session transfer pausing. The itch.io archive browser lists published packages and their proofs. A package can be selected separately through the local-package installer. [Published release](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) · [Unreleased changes](../CHANGELOG.md#026-alpha---unreleased) · [itch.io archive contracts](../architecture.md#itchio-offline-archive) |

Link-only corrections point legacy website and release-checklist links at the relevant guides. The release
template now links to the documentation index. GOG provider references to source and tests use GitHub URLs so
they work from the documentation site, whose publishing root is `docs/`. Historical changelog entries and
research evidence retain their content.

## Files in this change

**Created**

- `docs/documentation.md`
- `docs/user/bigmode.md`, `docs/user/getting-started.md`, `docs/user/launching-games.md`,
  `docs/user/portable-library.md`, `docs/user/search-and-sorting.md`, `docs/user/video-and-display.md`
- `docs/integrations/achievements.md`, `docs/integrations/epic-games.md`, `docs/integrations/gog.md`,
  `docs/integrations/itch-io.md`, `docs/integrations/scrapers.md`
- `docs/development/appimage.md`, `docs/development/build-and-test.md`, `docs/development/documentation-migration.md`

**Updated**

- `README.md`, `CONTRIBUTING.md`
- `docs/index.md`, `docs/architecture.md`, `docs/download-manager.md`, `docs/themes.md`
- `docs/gog-provider.md`, `docs/gog-wpe-runtime.md`, `docs/comet-fork.md`
- `docs/CHANGELOG.md`, `docs/release-checklist.md`, `docs/RELEASE_TEMPLATE.md`

## Local verification

- Compared all 24 main sections with their destinations and checked all 68 old README heading IDs. The 52 named
  anchors cover moved or renamed headings. Unchanged headings supply the other 16. The known tracked deep links
  targeted `#configuration-portable` and `#build`. Repository history and a search for public links supplement
  the file scan. An exhaustive inventory of external bookmarks and links is unavailable.
- Compared all 22 fenced examples, all 45 rows from the four migrated tables, and all 14 Power Query examples.
  Verified the original dedication, complete trademark text, and historical changelog entries verbatim. The
  section mapping records where to find default values, options, limitations and safety warnings.
- Rendered 27 Markdown documents with `md2html --gfm` and simulated the published path layout for 25 GitHub Pages
  documents under `/Retromind/`. The internal targets, heading fragments, image references and backlinks resolve in
  both layouts. The current public Pages site confirms the `.html` routing. The release page confirms published
  0.2.5-alpha. The tagged README and source references were verified against local Git objects. This local preview
  does not run GitHub's hosted Jekyll pipeline.
- `git diff --check` passed. Only Markdown changed. The application, tests, build files and dependency files
  are outside the diff. Checksums matched all 18 ignored local documents, all three filehost research files,
  all five existing images and the Pages verification file.
- The working tree started clean and the Git index and HEAD stayed unchanged. The migration is ready for local
  review. The live rendering of these changes remains unverified until publication is approved.
