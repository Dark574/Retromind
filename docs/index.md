---
title: Retromind – Portable media frontend for Linux
description: Retromind is a Linux-first, portable media frontend for organizing and launching games, movies, books, comics and more.
---

Retromind is a **Linux-first**, portable media manager for organizing and launching your library of
games, movies, books, comics and more.

Built with **C#** and **Avalonia**, Retromind combines a desktop library interface with a
controller-friendly BigMode and is distributed as a portable **AppImage**.

---

## Status

Retromind is in early alpha. The published release is
[0.2.5-alpha](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha). See
[Getting started](user/getting-started.md) for compatibility, backup and migration guidance.

**Upcoming in 0.2.6-alpha:** [itch.io and its offline archive](integrations/itch-io.md) and
[new GOG archive workflows](integrations/gog.md#offline-installer-archive). See the
[unreleased changes](CHANGELOG.md#026-alpha---unreleased).

---

## Why Retromind?

### Build your library

- **One library for more than games.** Organize games, movies, books, comics and other media in a flexible tree, with drag-and-drop editing and smart folder imports.
- **Rich metadata without losing control.** Scrape metadata, artwork and optional ScreenScraper preview videos, process whole categories in bulk, and decide which fields and media to keep.
- **Find what matters.** Use global search, favorites, saved filters, missing-media filters, an optional query language, interactive statistics and a read-only library health check.

### Launch everything from one place

- **A flexible Linux launch pipeline.** Start native applications, scripts and emulators, or combine Wine, Proton, UMU, wrappers and environment overrides while preserving portable paths.
- **Integrated game-library workflows.** Import Steam, Epic and GOG titles, download GE-Proton versions, reuse emulator profiles, and manage installations through the experimental Epic and GOG integrations.
- **Diagnostics you can actually share.** Retromind records the latest launch command, resolved runner, environment, output, runtime and exit result for easier troubleshooting.
- **Experimental achievement support.** View Steam achievements for imported games, or identify supported ROM and disc images through RetroAchievements with separate Casual and Hardcore summaries.

### Made for the couch

- **A controller-friendly BigMode.** Jump between recently played titles, favorites and the library from the Home screen, then return to the same selection after a game exits.
- **Media-rich, customizable themes.** Combine artwork, logos, music and video previews with runtime themes, system themes and optional artwork-derived accent colors.

### Portable and maintainable

- **Move the library, not every path.** Relative paths let a complete Retromind setup travel between Linux systems on an external drive; optional portable HOME/XDG isolation is available when needed.
- **Built-in safety nets.** Automatic and manual metadata backups, restore support, atomic persistence and library diagnostics help protect a growing collection.

Retromind is open source under the GPL-3.0-only license and developed in public on GitHub.

Steam and RetroAchievements support has not yet been broadly tested across all account, privacy, system,
game-file, and emulator configurations. Compatibility reports are welcome while the integrations remain experimental.

### Portability

Keep the library, settings and themes together on a portable drive. The
[portable library guide](user/portable-library.md) covers relative paths, optional portable HOME/XDG and
the host dependencies of external games, emulators and launchers.

---

## Screenshots

> Note: The screenshots are for demonstration purposes only.  
> All product names, logos, and brands shown are property of their respective owners.

### Desktop library

![Retromind desktop library](./images/retromind-library.jpg)

### BigMode (controller-friendly UI)

#### HorizontalRow theme with C64 media

![Retromind BigMode HorizontalRow theme with C64 media](./images/retromind-bigmode-c64-horizontal-row.jpg)

#### Amiga system theme

![Retromind BigMode Amiga system theme](./images/retromind-bigmode-amiga-system-theme.jpg)

#### Arcade theme

![Retromind BigMode Arcade theme](./images/retromind-bigmode-arcade.jpg)

---

## Download

[Download the 0.2.5-alpha AppImage](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) or
[browse all releases](https://github.com/Dark574/Retromind/releases). Follow the
[first-run guide](user/getting-started.md#first-run) to start Retromind or open BigMode directly.

### AppImage requirements

See [system requirements](user/getting-started.md#version-and-system-requirements) and the
[FUSE fallback](user/getting-started.md#if-the-appimage-cannot-mount).

---

## Build from source

See [Build and test](development/build-and-test.md) for the developer setup or
[AppImage packaging](development/appimage.md) for portable builds. The [documentation index](documentation.md)
covers the library, BigMode, stores, portability and troubleshooting.

---

## Contributing

Contributions are welcome!

Please read:

- [CONTRIBUTING.md](https://github.com/Dark574/Retromind/blob/main/CONTRIBUTING.md)
- [CODE_OF_CONDUCT.md](https://github.com/Dark574/Retromind/blob/main/CODE_OF_CONDUCT.md)

before opening issues or pull requests.

Bug reports and feature requests can be submitted through the
[issue tracker](https://github.com/Dark574/Retromind/issues).

---

## License

Retromind is licensed under **GPL-3.0-only**.  
See the full license text here:

- [COPYING](https://github.com/Dark574/Retromind/blob/main/COPYING)
