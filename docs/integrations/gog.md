# GOG

[Documentation index](../documentation.md)

The native GOG integration is currently **experimental**.
Please test it carefully and expect rough edges or breaking behavior between alpha releases.

## Requirements

- Linux desktop session with X11/XWayland, or native Wayland through the [experimental opt-in](../user/video-and-display.md#wayland-and-x11).
- Secret store support:
  - preferred: Secret Service (`secret-tool`, GNOME Keyring/KWallet/libsecret backend)
  - fallback: in-memory session storage (non-persistent)
- Embedded sign-in requires WPE WebKit with offscreen rendering on the host. WebView 12.1.2 supports
  both modern and legacy WPE APIs. Retromind uses the same WPE dialog on XWayland and native Wayland.
  - Sign in directly in the dialog. Retromind captures the redirect automatically and closes the dialog.
    Closing it yourself cancels sign-in. Retromind removes the temporary profile for that dialog
    and checks for files that WPE writes shortly after it closes.
  - If WPE is unavailable, the page fails to load or the web process exits unexpectedly, Retromind opens
    the system browser. Once the final GOG page loads, copy the URL from the address bar and paste it
    into Retromind. Keep this URL private. The AppImage can use this route even when WPE is installed
    if the host libraries are incompatible with the packaged runtime.
  - Set `RETROMIND_GOG_FORCE_BROWSER_LOGIN=1` to force this fallback for testing or troubleshooting.

## Usage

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

## Update workflow (Experimental baseline)

- Update checks are only performed for installed GOG-linked items.
- Checks are triggered automatically:
  - when selecting an installed GOG item in the UI
  - and by a background sweep (every 24 hours by default). **Upcoming in 0.2.6-alpha:** the Download Manager settings let you choose an interval from 3 hours to 7 days.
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

## Offline installer archive

[Retromind 0.2.5-alpha](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) can archive GOG offline installers and reuse them for installation. See the [Download Manager guide](../download-manager.md) for queue and installer settings.

**Upcoming in 0.2.6-alpha:** the archive adds a management view, installer import and folder assignments, offline integrity verification, generation history, recovery, and controlled cleanup of superseded installers. Configure the common root and GOG archive options under **Settings → Game archive**. See the [archive workflow and safeguards](../gog-provider.md#offline-installer-archive) and the [complete unreleased changes](../CHANGELOG.md#026-alpha---unreleased).

While Retromind is cleaning up the archive or installer downloads, wait before moving, editing, synchronizing or restoring files in those folders. Retromind captures and checks the selected regular files in a protected workspace before removal. Interrupted operations retain a recovery journal. Run older Retromind versions with their own data directory and installer archive so they cannot act on newer download or cleanup records. [Archive safeguards](../gog-provider.md#archive-audit-closeout-for-026-alpha)

**Before rolling back to 0.2.5-alpha**, use a separate installer folder and keep a metadata backup created with 0.2.5. See [GOG archive compatibility](../CHANGELOG.md#gog-archive-compatibility) for the receipt and backup format differences.

See [GOG achievements](achievements.md#gog-achievements-experimental) for the optional Comet integration and the [GOG provider design](../gog-provider.md) for implementation details.
