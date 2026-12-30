# Epic Games

[Documentation index](../documentation.md)

The native Epic Games integration is currently **experimental**.
Please test it carefully and expect rough edges or breaking behavior between alpha releases.
The official Retromind AppImage includes Legendary, so neither Heroic Games Launcher nor the Epic Games
Launcher is required.

## Requirements

- An Epic Games account and internet access for authentication and library operations.
- Retromind launches Epic Games titles with its own configured Wine or Proton runner; no runner setup in
  Heroic Games Launcher or the Epic Games Launcher is used.
- Proton launches require `umu-run` to be available in `PATH`.

## Usage

- Run **Import > Epic games** on any target category. Retromind opens the Epic Games sign-in in the system
  browser and asks for the displayed `authorizationCode` or complete JSON response when authentication is required.
- Use the picker to import selected owned games. Existing library items can also be linked to an Epic Games title
  without losing their media, metadata, user fields or play statistics.
- Install linked games through Retromind and choose the installation directory and Wine/Proton runner. Downloads
  are resumable and Retromind creates a game-specific prefix where required.
- Installed games can be updated, repaired, uninstalled and managed together with their owned DLCs. Repair verifies
  the installed files and downloads only missing or damaged data.
- Retromind keeps Legendary's configuration under `Tools/Legendary` in the portable data root. A local
  `Tools/Legendary/legendary` executable takes precedence over the AppImage's bundled copy, even after
  an update. To use the updated helper and its certificate bundle, close Retromind and rename just that
  executable to `legendary.backup` (choose an unused name). Leave the rest of the folder in place.
  Restart Retromind to use the bundled version. Epic authentication data stays out of normal settings
  and library backups.

See the [Download Manager guide](../download-manager.md#provider-behavior) for queueing, repair and automatic updates, and [AppImage packaging](../development/appimage.md#build) for the Legendary build pins.
