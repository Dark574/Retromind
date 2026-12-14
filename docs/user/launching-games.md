# Launching games

[Documentation index](../documentation.md)

Retromind can launch native applications, scripts, emulators and games using Wine, Proton or UMU. Emulator profiles and individual items can supply wrappers and environment overrides. See [Portable library](portable-library.md#portable-layout-on-external-drives) for the portable path settings.

## Wine prefixes and portability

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

## Wine and Proton runner versions

Retromind supports managed Wine/Proton runtime versions and lets you select them on:

- emulator level (default for all items using that emulator)
- item level (optional override)

### Configure available runner versions

In **Settings -> Runner** you can:

- add external Wine/Proton directories manually
- download/install GE-Proton releases (stored under `Emulators/ProtonVersions` in the portable root)
- remove versions (with replacement selection when still in use)

GE-Proton source:

- Repository: https://github.com/GloriousEggroll/proton-ge-custom
- Releases API used by Retromind: https://api.github.com/repos/GloriousEggroll/proton-ge-custom/releases

Retromind does not claim ownership of GE-Proton. Names, trademarks, and licenses remain with their respective owners.
Thanks to GloriousEggroll and all contributors for maintaining and publishing GE-Proton.

### Set the emulator default runner

In **Settings -> Emulators -> Advanced**:

- enable **Use per-game prefix (WINEPREFIX)** for the emulator profile
- set **Runner type** (`Auto`, `UmuProton`, `Wine`, `Generic`)
- choose **Default runner version**

Notes:

- If **Use per-game prefix (WINEPREFIX)** is disabled, emulator-level default runner selection is disabled.
- `Auto` keeps compatibility heuristics; explicit types (`UmuProton`/`Wine`) are recommended for fixed setups.

### Set a per-item override

In **Edit Item -> Prefix (Wine/Proton/UMU)**:

- select a per-item **Wine/Proton version** to override the emulator default
- leave it on **None** to inherit the emulator default
- the dialog shows which runner is currently inherited from the emulator

Effective priority:

1. Item runner version (if set)
2. Emulator default runner version
3. No explicit runner version (launcher/env behavior only)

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
