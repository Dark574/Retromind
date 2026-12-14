# Retromind documentation

[Project website](https://dark574.github.io/Retromind/) · [GitHub repository](https://github.com/Dark574/Retromind)

**Published release** [0.2.5-alpha download and release notes](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) ·
[Documentation at the release tag](https://github.com/Dark574/Retromind/tree/v0.2.5-alpha#readme)

**Upcoming in 0.2.6-alpha** [itch.io integration and offline archive](integrations/itch-io.md) ·
[New GOG archive workflows](integrations/gog.md#offline-installer-archive) ·
[Unreleased changelog](CHANGELOG.md#026-alpha---unreleased)

## Getting started

- [Check AppImage requirements and run Retromind](user/getting-started.md#version-and-system-requirements)
- [Replace the AppImage when updating](user/getting-started.md#update-the-appimage)

## Managing your collection

- [Understand local imports and multi-disc grouping](architecture.md#import-and-metadata-flow)
- [Search the library and sort titles](user/search-and-sorting.md)
- [Add metadata, artwork and optional videos](integrations/scrapers.md#scraper-metadata-coverage)
- [Review library health](architecture.md#library-health-check) and [collection statistics](architecture.md#library-statistics)
- [Back up or restore metadata](user/portable-library.md#metadata-backups)

## Gaming & BigMode

- [Use BigMode with a controller or keyboard](user/bigmode.md#controller-and-keyboard-controls)
- [Find games from the sofa](user/bigmode.md#bigmode-search) or [jump to a letter](user/bigmode.md#alphabet-selection)
- [Configure launch arguments, Wine, Proton and UMU](user/launching-games.md)
- [Set up Steam, GOG or RetroAchievements progress](integrations/achievements.md)

## Stores & integrations

- [Epic Games](integrations/epic-games.md) and [GOG](integrations/gog.md)
- [itch.io](integrations/itch-io.md) · **Upcoming in 0.2.6-alpha**
- [Queue downloads and manage updates](download-manager.md)
- [Connect metadata providers and set up API keys](integrations/scrapers.md#api-keys-and-secrets)

## Portability

- [Move the library to another drive and keep relative paths](user/portable-library.md#portable-layout-on-external-drives)
- [Configure optional portable HOME and XDG directories](user/portable-library.md#appimage-portable-home-and-xdg)
- [Move Wine and Proton prefixes](user/launching-games.md#wine-prefixes-and-portability)

## Customization

- [Reassign BigMode controls](user/bigmode.md#controller-and-keyboard-controls)
- [Create BigMode themes with AXAML](themes.md)
- [Configure video previews and hardware decoding](user/video-and-display.md#libvlc-hardware-decoding)

## Troubleshooting

- [Start the AppImage without FUSE](user/getting-started.md#if-the-appimage-cannot-mount)
- [Choose X11 or experimental native Wayland](user/video-and-display.md#wayland-and-x11)
- [Inspect game launch diagnostics](architecture.md#launch-pipeline)
- [Use the browser fallback for GOG sign-in](integrations/gog.md#requirements)
- [Diagnose themes and missing video previews](themes.md#9-troubleshooting)
- [Report an issue](https://github.com/Dark574/Retromind/issues) or [start a discussion](https://github.com/Dark574/Retromind/discussions)

## For developers

- [Build from source and run tests](development/build-and-test.md)
- [Build the AppImage](development/appimage.md) and [check a release](release-checklist.md)
- [Application architecture](architecture.md) and [Download Manager internals](download-manager.md#runtime-and-storage)
- [GOG provider design](gog-provider.md), [WPE runtime compatibility](gog-wpe-runtime.md) and [Comet handoff](comet-fork.md)
- [itch.io account, catalog and package architecture](architecture.md#itchio-account-and-catalog) and
  [deferred external filehost investigation](research/itch-external-filehosts/Entscheidungsbericht.txt)
  ([size data](research/itch-external-filehosts/AppImage-Groessen.tsv), [transfer data](research/itch-external-filehosts/Transfermessungen.tsv)).
  The historical report is in German.
- [Contributing guidelines](https://github.com/Dark574/Retromind/blob/main/CONTRIBUTING.md) and
  [community code of conduct](https://github.com/Dark574/Retromind/blob/main/CODE_OF_CONDUCT.md)
- [Documentation migration record](development/documentation-migration.md)

## Releases & changelog

- [All releases](https://github.com/Dark574/Retromind/releases)
- [Changelog](CHANGELOG.md) and [GOG archive rollback compatibility](CHANGELOG.md#gog-archive-compatibility)
- [Release checklist](release-checklist.md) and [release notes template](RELEASE_TEMPLATE.md)
