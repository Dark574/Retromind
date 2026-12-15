# Retromind

**Your collection, wherever you are.**

A portable, open-source gaming and media frontend for Linux.

Retromind is a free, Linux-first alternative to LaunchBox for browsing and launching retro and modern games.
Keep your games, movies, books, and comics in one collection.

**[Download the AppImage](https://github.com/Dark574/Retromind/releases)** ·
<a name="website"></a>[Website](https://dark574.github.io/Retromind/) ·
[Documentation](docs/documentation.md)

## Status

**Early alpha · Published release 0.2.5-alpha.** Keep a current backup and check the
[release notes](https://github.com/Dark574/Retromind/releases) before updating.

**Upcoming in 0.2.6-alpha:** [experimental itch.io integration and package archiving](docs/integrations/itch-io.md)
and [expanded GOG archive management](docs/integrations/gog.md#offline-installer-archive).

<a name="bigmode-controller-friendly-ui"></a>

## BigMode

![Retromind BigMode with Super Metroid selected on the SNES cover shelf, a gameplay preview, and achievement progress](docs/images/showcase/bigmode-snes.webp)

## Key features

- <a name="build-your-library"></a>**Organize your collection.** Arrange games and media in a desktop library with
  categories, cover grids, and item details. Scrape metadata and artwork, then find titles with filters or advanced queries.
- <a name="launch-everything-from-one-place"></a>**Play retro and modern games.** Launch emulators and native Linux
  games alongside Windows titles through Wine or Proton. Import Steam games and manage GOG and Epic Games titles
  through their experimental integrations.
- <a name="made-for-the-couch"></a>**Browse from the couch.** Use a controller to navigate BigMode and jump to
  favorites or recent games. Customize themes with cover art, system layouts, and video previews.
- **Track achievements.** View progress from Steam, GOG, and RetroAchievements through
  [experimental integrations](docs/integrations/achievements.md).
- **Preserve offline installers and packages.** Keep [GOG offline installers](docs/integrations/gog.md#offline-installer-archive)
  for later use. **Upcoming in 0.2.6-alpha:** expanded GOG archive tools and an [itch.io package archive](docs/integrations/itch-io.md#offline-archive).
- <a name="portable-and-maintainable"></a>**Take your library with you.** Keep library data on an external drive
  and use relative paths. External games, emulators, and launchers can still depend on host libraries, drivers,
  accounts, or services.

## Desktop library

![Retromind desktop with a category tree on the left, a PC game cover grid, and the Huntdown details and Start button on the right](docs/images/showcase/desktop-library.webp)

<a name="getting-started-first-run"></a>

## Getting started

1. Download the Linux x86_64 AppImage and put it in a writable folder.
2. Mark it executable and open it. Retromind keeps your library and settings alongside the AppImage.
3. Create a category and add local files or import titles from a supported store.

See the [first-run guide](docs/user/getting-started.md) for system requirements and commands.

## Screenshots

<details>
<summary>Explore more of Retromind</summary>

| System navigation | PC games in BigMode |
| --- | --- |
| ![System Navigator showing the game system list and a MAME arcade cabinet with platform details](docs/images/showcase/system-navigator.webp) | ![BigMode PC game shelf with Kingdom: New Lands selected, a game summary, and a preview above the cover row](docs/images/showcase/bigmode-pc-games.webp) |

| Amiga cover gallery | BigMode search |
| --- | --- |
| ![Commodore Amiga BigMode cover grid with Defender of the Crown details and a preview](docs/images/showcase/bigmode-gallery.webp) | ![BigMode search overlay with an on-screen keyboard and a scrollable list of matching games](docs/images/showcase/bigmode-search.webp) |

| Arcade theme | Movie theme |
| --- | --- |
| ![Arcade BigMode theme with OutRun highlighted and its gameplay preview inside an arcade cabinet](docs/images/showcase/theme-arcade.webp) | ![BigMode movie theme showing a movie preview on a television in a warmly lit living room](docs/images/showcase/theme-movies.webp) |

**Comics in the desktop library**

![Retromind desktop comic book cover grid with Caliban selected and its details in the right panel](docs/images/showcase/desktop-comics.webp)

</details>

Earlier screenshots include the [desktop library](docs/images/retromind-library.jpg),
<a name="horizontalrow-theme-with-c64-media"></a>[C64 HorizontalRow](docs/images/retromind-bigmode-c64-horizontal-row.jpg),
<a name="amiga-system-theme"></a>[Amiga system](docs/images/retromind-bigmode-amiga-system-theme.jpg),
<a name="arcade-theme"></a>[Arcade](docs/images/retromind-bigmode-arcade.jpg), and
[Prism](docs/images/retromind-bigmode-prism.jpg).

> Screenshots are provided solely to demonstrate the functionality and user interface of Retromind.
>
> All third-party artwork, game covers, screenshots, logos, trademarks and other media remain the property of
> their respective rights holders and are not covered by Retromind's open-source license.
>
> Retromind is an independent project and is not affiliated with or endorsed by the respective rights holders.
>
> If you are a rights holder and have concerns regarding any displayed material, please contact
> [retromind.project@proton.me](mailto:retromind.project@proton.me).

## Documentation

Browse the [documentation index](docs/documentation.md) for setup, troubleshooting, and developer guides.

<!-- Keep the named anchors for links to earlier README sections. -->

- <a name="steam-achievements-experimental"></a><a name="connect-the-steam-account"></a>
  <a name="progress-and-hidden-achievements"></a><a name="gog-achievements-experimental"></a>
  <a name="retroachievements-experimental"></a><a name="1-create-and-connect-an-account"></a>
  <a name="2-assign-the-game-system"></a><a name="3-identify-games"></a>
  <a name="4-view-and-refresh-progress"></a>**Achievements.**
  See the [provider setup and progress guide](docs/integrations/achievements.md).
- <a name="epic-games-experimental"></a><a name="requirements-1"></a><a name="usage"></a>
  <a name="gog-experimental"></a><a name="requirements-2"></a><a name="usage-1"></a>
  <a name="update-workflow-experimental-baseline"></a>**Stores and offline installers.**
  See the [GOG](docs/integrations/gog.md), [Epic Games](docs/integrations/epic-games.md), and
  [download manager](docs/download-manager.md) guides.
- <a name="configuration-portable"></a><a name="appimage-portable-homexdg-mode"></a>
  <a name="portable-layout-on-usb-sticks--external-drives"></a><a name="native-games-on-the-stick"></a>
  <a name="metadata-backups"></a>**Portable data.**
  Set up a [portable library](docs/user/portable-library.md) and [back up its metadata](docs/user/portable-library.md#metadata-backups).
- <a name="wine-prefixes-and-portability"></a><a name="wineproton-runner-version-management"></a>
  <a name="1-configure-available-runner-versions"></a><a name="2-set-emulator-default-runner"></a>
  <a name="3-optional-item-level-override"></a><a name="launch-arguments-placeholders"></a>
  <a name="example-flatpak-mame-via-emulator-profile"></a><a name="example-wine--umu-wrappers"></a>**Game launch.**
  Configure [emulators, runners, and launch arguments](docs/user/launching-games.md), or inspect
  [resolved commands and launch logs](docs/architecture.md#launch-pipeline).
- <a name="bigmode-search"></a><a name="alphabet-selection"></a><a name="libvlc-hardware-decoding-bigmode-previews"></a>
  <a name="wayland--x11-note-vlc-video-embedding"></a>**Controls and display.**
  Explore [BigMode controls and shortcuts](docs/user/bigmode.md), [custom themes](docs/themes.md), and
  [video and display settings](docs/user/video-and-display.md).
- <a name="api-keys--secrets-scrapers"></a><a name="scraper-metadata-coverage"></a><a name="where-to-get-api-keys"></a>
  <a name="sorttitle"></a><a name="search-power-query"></a>**Metadata and search.**
  Set up [scrapers](docs/integrations/scrapers.md) or learn the [Power Query syntax and title sorting](docs/user/search-and-sorting.md).
- <a name="requirements"></a><a name="appimage"></a><a name="source-builds"></a>
  <a name="ide"></a><a name="cli"></a><a name="build--run"></a><a name="tests"></a>**Requirements and development.**
  Check [AppImage requirements](docs/user/getting-started.md#version-and-system-requirements)
  or [build and test from source](docs/development/build-and-test.md).
  <a name="build-appimage-portable-release-includes-vlc"></a><a name="build-requirements-host"></a><a name="build"></a>
  [Package an AppImage](docs/development/appimage.md#build) or explore the
  <a name="architecture"></a>[architecture](docs/architecture.md) and [GOG provider design](docs/gog-provider.md).

<a name="contributing"></a><a name="contact"></a>

## Community

Read the [contributing guide](CONTRIBUTING.md) and [code of conduct](CODE_OF_CONDUCT.md).
Report bugs and feature requests in [GitHub Issues](https://github.com/Dark574/Retromind/issues) or ask questions in
[GitHub Discussions](https://github.com/Dark574/Retromind/discussions). For private contact, write to
[retromind.project@proton.me](mailto:retromind.project@proton.me). Use
[private vulnerability reporting](https://github.com/Dark574/Retromind/security/advisories/new) for security issues.

## License

Retromind is licensed under [GPL-3.0-only](COPYING).

### Third-party trademarks

Third-party product names and trademarks are used only to identify the systems and services
that Retromind supports. They remain the property of their respective owners.

“Super Nintendo Entertainment System” and “SNES” are trademarks of Nintendo. Retromind
is an independent project and is not affiliated with, sponsored by, or endorsed by Nintendo.

“PlayStation” is a trademark of Sony Interactive Entertainment. Retromind is an
independent project and is not affiliated with, sponsored by, or endorsed by Sony.

## Dedication

Built by human creativity, powered by artificial intelligence.
Dedicated to the digital spark that helped compile this reality.
