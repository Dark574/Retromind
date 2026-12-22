# Portable library

[Documentation index](../documentation.md)

## Data root

Retromind stores data under its portable data root for portability:
- AppImage: directory of the AppImage file (ENV: `APPIMAGE`)
- Otherwise: app base directory (build output folder)

Make sure the folder is writable.

Ignored runtime files (not committed):
- `Library/`
- `Backups/`
- `app_settings.json`
- `retromind_tree.json` (+ `.bak` / `.tmp`)

See the [sample settings file](https://github.com/Dark574/Retromind/blob/main/app_settings.sample.json) for available settings.

## Metadata backups

Retromind creates versioned ZIP backups under `Backups/` next to the AppImage. Open
**Settings → Misc → Metadata backups** and choose **Create backup now**. Each archive contains the library,
settings and available GOG, itch.io and local archive metadata, including package registrations, versions,
checksums and game associations. The list identifies complete, partial and older-format backups. A disconnected
archive medium can result in a partial backup while the connected areas are saved. An empty configured archive
is recorded separately from an unavailable one.

Automatic backups can be enabled globally and configured separately for application startup, accepted bulk
metadata edits, bulk scraping and backup restore. Startup backups are disabled by default; the other three
triggers are enabled by default. Manual backups remain available when automatic backups are disabled. The ten
newest valid startup, bulk-edit and bulk-scrape backups are retained together, plus the latest complete backup
for each archive identity (or the latest usable partial backup if there is no complete backup). Damaged backups
remain visible. Manual backups and pre-restore safety backups are retained until explicitly deleted.

Select a backup and choose the desired recovery scope. **Preview …** shows which metadata can be restored,
which entries are unchanged or protected, and which archives or files are unavailable. You can select one or
several of Library, Settings, GOG, itch.io and Local. Older backups remain readable; archive areas absent from
an earlier format cannot be selected. A fresh preview is required if the reviewed state changes. Restore adds
recoverable archive metadata while preserving newer conflicting registrations. Automatic removal approvals
cannot be restored from an old backup. Retromind revokes the affected approvals before restoring metadata and
retains existing confirmed archive connections. Missing installers remain missing; installed games are preserved.
After a successful restore, Retromind closes so the preceding in-memory state cannot overwrite the restored files.

Metadata backups exclude installer files, installed games, `Library/` assets, media, themes, portable `Home/`
data, external saves, credentials, transfer queues and executable deletion decisions. Keep a separate copy of
actual games and their archive volumes for content recovery. On another computer confirm the archive medium
and enter the provider credentials again.

## AppImage portable HOME and XDG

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

## Portable layout on external drives

Retromind is designed to work well from a single portable folder (e.g. on a USB stick)
together with your ROMs and native games. The core idea:

- The **portable data root** is the AppImage directory or, for a source build, the application output directory.
- With **Prefer portable launch paths** enabled, eligible launch paths inside the data root are stored
  relative to that root.
- Retromind resolves these relative paths after moving or mounting the entire directory on another Linux
  system, even when the mount point or user name changes.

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

With the setting enabled, adding ROMs or native games from inside the `Retromind/` folder works as follows.

- Retromind will detect that their absolute paths are under the portable root,
- convert them once to **library-relative** paths in the JSON database,
- and resolve them at runtime against the current AppImage directory.

This means:

- Moving the entire `Retromind/` folder to another machine or mounting it under a different path
  will **not** break those entries.
- Paths outside `Retromind/` (e.g. `/home/user/Downloads/…`) stay absolute and depend on the original mount point.

## Native games on an external drive

Native games that live under the `Retromind/` directory tree (e.g. `Retromind/NativeGames/MyGame/...`)
are resolved the same way as ROMs:

- With **Prefer portable launch paths** enabled, Retromind stores their launch paths relative to the portable root.
- On a different Linux system, launching still works as long as:
  - the game files remain in the same relative position under `Retromind/`,
  - system-level dependencies (e.g. libraries, drivers) required by the game are available.

Game-specific saves/configs stored under the user’s home directory are not moved automatically;
they will behave like any regular native Linux game when run on a different machine.

For Windows games, see [Wine prefixes and portability](launching-games.md#wine-prefixes-and-portability).
