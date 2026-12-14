# Retromind

Built by human creativity, powered by artificial intelligence.
Dedicated to the digital spark that helped compile this reality.

Retromind is a Linux-first, portable media manager for organizing and launching games, movies, books, comics and
other media. Built with **C#** and **Avalonia**, it pairs a desktop library with a controller-friendly BigMode.

<a name="website"></a>[Download 0.2.5-alpha](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) ·
[Get started](docs/user/getting-started.md) · [Documentation](docs/documentation.md) ·
[Project website](https://dark574.github.io/Retromind/)

## Status

Retromind is in early alpha. Check the [update and backup guidance](docs/user/getting-started.md#update-the-appimage)
before replacing the AppImage.

**Upcoming in 0.2.6-alpha:** [itch.io and its offline archive](docs/integrations/itch-io.md), plus
[new GOG archive workflows](docs/integrations/gog.md#offline-installer-archive). See the
[unreleased changes](docs/CHANGELOG.md#026-alpha---unreleased) or the
[0.2.5-alpha documentation](https://github.com/Dark574/Retromind/tree/v0.2.5-alpha#readme).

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

The desktop puts the library tree (areas and categories) on the left, the cover grid in the center and item details on the right.

### BigMode

#### HorizontalRow theme with C64 media

![Retromind BigMode HorizontalRow theme with C64 media](./docs/images/retromind-bigmode-c64-horizontal-row.jpg)

#### Amiga system theme

![Retromind BigMode Amiga system theme](./docs/images/retromind-bigmode-amiga-system-theme.jpg)

#### Arcade theme

![Retromind BigMode Arcade theme](./docs/images/retromind-bigmode-arcade.jpg)

## Documentation

Browse the [documentation index](docs/documentation.md) by task, or go straight to a guide.

- <a name="requirements"></a><a name="appimage"></a>[AppImage requirements](docs/user/getting-started.md#version-and-system-requirements) ·
  <a name="source-builds"></a>[Source build requirements](docs/development/build-and-test.md#system-requirements) ·
  <a name="getting-started-first-run"></a>[First run](docs/user/getting-started.md#first-run)
- <a name="bigmode-controller-friendly-ui"></a>[BigMode controls](docs/user/bigmode.md#controller-and-keyboard-controls) ·
  <a name="bigmode-search"></a>[BigMode search](docs/user/bigmode.md#bigmode-search) ·
  <a name="alphabet-selection"></a>[Alphabet selection](docs/user/bigmode.md#alphabet-selection)
- <a name="configuration-portable"></a>[Portable configuration](docs/user/portable-library.md) ·
  <a name="metadata-backups"></a>[Metadata backups](docs/user/portable-library.md#metadata-backups) ·
  <a name="appimage-portable-homexdg-mode"></a>[Portable HOME/XDG](docs/user/portable-library.md#appimage-portable-home-and-xdg) ·
  <a name="portable-layout-on-usb-sticks--external-drives"></a><a name="native-games-on-the-stick"></a>[External drives](docs/user/portable-library.md#portable-layout-on-external-drives)
- <a name="wine-prefixes-and-portability"></a>[Wine prefixes](docs/user/launching-games.md#wine-prefixes-and-portability) ·
  <a name="wineproton-runner-version-management"></a><a name="1-configure-available-runner-versions"></a><a name="2-set-emulator-default-runner"></a><a name="3-optional-item-level-override"></a>[Wine and Proton runners](docs/user/launching-games.md#wine-and-proton-runner-versions) ·
  <a name="launch-arguments-placeholders"></a><a name="example-flatpak-mame-via-emulator-profile"></a><a name="example-wine--umu-wrappers"></a>[Launch argument placeholders and examples](docs/user/launching-games.md#launch-arguments-placeholders)
- <a name="libvlc-hardware-decoding-bigmode-previews"></a>[LibVLC hardware decoding](docs/user/video-and-display.md#libvlc-hardware-decoding) ·
  <a name="wayland--x11-note-vlc-video-embedding"></a>[Wayland and X11](docs/user/video-and-display.md#wayland-and-x11)
- <a name="sorttitle"></a>[SortTitle](docs/user/search-and-sorting.md#sorttitle) ·
  <a name="search-power-query"></a>[Power Query](docs/user/search-and-sorting.md#power-query)
- <a name="api-keys--secrets-scrapers"></a>[Scraper API keys and secrets](docs/integrations/scrapers.md#api-keys-and-secrets) ·
  <a name="scraper-metadata-coverage"></a>[Metadata coverage](docs/integrations/scrapers.md#scraper-metadata-coverage) ·
  <a name="where-to-get-api-keys"></a>[Get provider credentials](docs/integrations/scrapers.md#where-to-get-api-keys)
- <a name="steam-achievements-experimental"></a><a name="connect-the-steam-account"></a><a name="progress-and-hidden-achievements"></a>[Steam achievements](docs/integrations/achievements.md#steam-achievements-experimental) ·
  <a name="gog-achievements-experimental"></a>[GOG achievements](docs/integrations/achievements.md#gog-achievements-experimental) ·
  <a name="retroachievements-experimental"></a><a name="1-create-and-connect-an-account"></a><a name="2-assign-the-game-system"></a><a name="3-identify-games"></a><a name="4-view-and-refresh-progress"></a>[RetroAchievements](docs/integrations/achievements.md#retroachievements-experimental)
- <a name="epic-games-experimental"></a><a name="requirements-1"></a><a name="usage"></a>[Epic Games](docs/integrations/epic-games.md) ·
  <a name="gog-experimental"></a><a name="requirements-2"></a><a name="usage-1"></a><a name="update-workflow-experimental-baseline"></a>[GOG](docs/integrations/gog.md) ·
  [itch.io (Upcoming in 0.2.6-alpha)](docs/integrations/itch-io.md)
- <a name="build-appimage-portable-release-includes-vlc"></a><a name="build-requirements-host"></a><a name="build"></a>[Build an AppImage](docs/development/appimage.md#build) ·
  <a name="build--run"></a><a name="ide"></a><a name="cli"></a>[Build and run from source](docs/development/build-and-test.md#build-and-run) ·
  <a name="tests"></a>[Run tests](docs/development/build-and-test.md#tests)
- <a name="architecture"></a>[Architecture](docs/architecture.md) ·
  [GOG provider design](docs/gog-provider.md)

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

[GPL-3.0-only](COPYING).

### Third-party trademarks

Third-party product names and trademarks are used only to identify the systems and services
that Retromind supports. They remain the property of their respective owners.

“Super Nintendo Entertainment System” and “SNES” are trademarks of Nintendo. Retromind
is an independent project and is not affiliated with, sponsored by, or endorsed by Nintendo.

“PlayStation” is a trademark of Sony Interactive Entertainment. Retromind is an
independent project and is not affiliated with, sponsored by, or endorsed by Sony.
