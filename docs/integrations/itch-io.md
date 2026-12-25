# itch.io

[Documentation index](../documentation.md)

**Upcoming in 0.2.6-alpha.** The experimental itch.io integration is available in development builds. The
[published 0.2.5-alpha release](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) predates the integration.

## Sign in

Open **Settings → Integrations → itch.io** and choose one of the two account sign-in methods.

- **Sign in with browser** opens itch.io in your system browser and returns to Retromind over a temporary local
  callback. The browser grants limited account permissions. These allow the owned and bundle catalogue to load.
  itch.io denies access to the contents of both public and private collections with these permissions.
- **Sign in with a personal API key** enables import from accessible public collections and your own private
  collections. Create a key in [itch.io API key settings](https://itch.io/user/settings/api-keys). Personal keys
  grant broad access to your account. Enter the key in the masked field and treat it like a password.

Retromind restores the account and sign-in method after a restart. A cached profile can still identify the account
offline. Local sign-out removes the account from this computer and lets you switch methods or accounts.
For server-side revocation, revoke the app authorization or delete the personal API key in
[itch.io account settings](https://itch.io/user/settings).
The AppImage bundles the helper. Sign-in data stays in a private host workspace outside the portable library and
metadata backups. Sign in again after moving to another computer.

## Import or link games

Use **Import itch.io titles…** from the target category or media context menu. To link an existing library item,
use its **Store** menu. The picker starts on **All games** and merges owned games, bundle titles and accessible
collection entries by itch.io game ID. It preserves all retrieved collection memberships and your selections
while you change filters.
**Owned and bundled games only** excludes results found solely in collections. Choosing all displayed entries selects
eligible rows in the current view. Confirming imports only marked entries. Removing a game from an itch.io
collection leaves any imported library item in place.

| Catalogue evidence | What it means |
| --- | --- |
| Owned or claimed | The account has a download key or equivalent ownership evidence. |
| In a bundle, unclaimed | The account has the bundle. Open the title on itch.io to claim it yourself if needed. |
| Free | A free package can be available without a download key, including for a game found only in a collection. Access still depends on the selected upload. |
| In a collection | The account saved the listing. A paid game without separate ownership evidence remains unowned. |

Retromind never purchases or claims titles or edits collections. With a personal API key, Retromind follows the
collection pages that Butler makes available. Butler 15.32.0 limits collection refreshes to 2,000 games per
collection. The picker reports possible truncation at that limit.

## Install a package

**Upcoming in 0.2.6-alpha.** When no direct package is available, Retromind offers a manual download
dialog for the existing library item. Open the itch.io page and leave the dialog open while
downloading. Select the local package, check its platform and installation destination, and
optionally supply a display version. If the archive is enabled and configured, choose whether to
save the package there too. No upload or build identifier is required for this manually supplied
file. Retromind verifies the file and keeps its provider association without pretending the
manual file was verified by itch.io.

1. Open **Install** on a linked entry and select the package, platform and version. The picker
   prefers selectable native Linux packages and sorts recognizable versions newest first within each group. Earlier
   and unsupported packages remain visible, with a reason when a package cannot be used.
2. Confirm the full game folder before queueing. Retromind suggests an unused folder below `Library/itchio`.
   You can choose a different parent, including another drive. With **Prefer portable launch paths** on, destinations
   inside the data root can move with the library. An unavailable or changed drive holds the job for that target.
3. The [Download Manager](../download-manager.md) stages the download and checks available space separately on the
   download and installation drives. The archive is verified and extracted before Retromind publishes the installation.
   Review the launch target when there are several options. The media editor shows the installed folder.
   For a manual Windows package, select the Wine or Proton runner once Retromind has found the Windows start file.
   See [Wine and Proton runner versions](../user/launching-games.md#wine-and-proton-runner-versions) for Windows launch setup.

Choose **HTML5 (Browser)** for a downloadable browser game. For a manual download, select the file
in the installation dialog. For an archived package, open the game archive and select **Install…**
on that package. If Retromind finds multiple start files, select the game's HTML page by its relative
path. It installs the whole folder, including resources used by the page. Select **Play** to open
the installed page in your default browser. A project with only an online page opens through
**Open on itch.io**.

This works for games that can run from a local file. A game that needs a web server may not
load from disk. Some games save in the browser. Use the same browser and installation folder
when possible. Retromind does not move browser saves to a different profile or location.

Supported package formats are ZIP, TAR, TAR.GZ/TGZ, TAR.BZ2/TBZ2, TAR.XZ/TXZ, 7z and supported single-volume RAR.
Encrypted archives and multipart RAR packages are rejected. Wharf downloads use complete builds. The queue resumes a partial
transfer only when it can verify that the source still serves the same package representation.

For an external upload, try the HTTPS download action or open the listing on itch.io. Filehoster pages that require
login, waiting or interaction use the browser flow. MEGA and Workupload have no dedicated Retromind client. You can
also select **Install local package** for an archive you already downloaded. Confirm the game, upload, optional build
and platform. Retromind checks the actual file contents, leaves the original in place, and records the installation
as manually supplied. The local SHA-256 describes the file used. Your selection provides the association with the
itch.io upload. See the [deferred filehost investigation](../research/itch-external-filehosts/Entscheidungsbericht.txt).

## Check for updates or reinstall

Use **Search for updates** in the Download Manager. Retromind checks the recorded upload on the same platform and
release channel. Wharf checks use confirmed build numbers within the channel or a confirmed parent-build
relationship. Classic checks can identify a changed representation with a comparable size or strong HTTP
validator on the same resource. Classic representation changes leave the software version order unknown.

Older classic receipts may lack enough evidence. Manually supplied packages and external downloads show an
unverified provider version. Removed uploads, offline checks and missing access are reported separately.
Retromind does not download the archive to check for an update. A provably newer release shows an update
badge and identifies whether the package is already in your archive or needs a download.
To skip a game in manual and scheduled checks, select it before opening the Download Manager and enable
**Disable update checks for this game**. When automatic updates are enabled, the shared
**GOG and itch.io update check interval** also controls the itch.io sweep.

Open **Update or reinstall** from the Store menu or the update results and explicitly choose a complete package.
The picker offers compatible classic uploads, available authorized history for the installed Wharf upload, and
local archives. A proven newer compatible archive package can be selected and installed offline. Confirm a
possible rollback, a different classic upload or an unverified local version in the picker.
Use **Install local package…** to select a replacement ZIP you already have. This also works for a manually
installed game when the archive is off or its drive is disconnected. After uninstalling a manually added game,
choose **Install** on its library entry to use a local file again.
Retromind preserves the game path, runner, prefix and launch options. If the saved executable or working directory
would be missing, choose a compatible package or adjust those settings.
For browser games, Retromind keeps the start page if the new package still contains it. If the path
changes, choose an available start page before the old installation is replaced.

Retromind prepares the package beside the game and exchanges the directories after checking for a running game.
It carries forward saves, mods and edited originals. For conflicting paths, you can keep the existing files, use
the package files or cancel. Older receipts leave all existing files protected as user data. See
[replacement and recovery](../architecture.md#itchio-package-replacement-and-recovery) for details.

## Uninstall

Use **Uninstall itch.io game** from the Store menu, media editor or BigMode. Wait for the game and competing
installation operations to finish first.

- **Remove game files** is the default. It removes only unchanged originals that match the installation receipt.
  Modified and additional files remain. With a legacy or unverified receipt, you can clear the installed status
  and keep the files.
- **Uninstall completely** permanently removes the verified game directory, including saves and mods stored inside.
  Review the full path and explicitly confirm the loss. An older receipt can qualify if it proves the folder
  belongs to this installation.

Either mode offers prefix removal only for an exclusively owned Wine or Proton prefix. The option starts unchecked.
The library entry, store link and runner settings remain. Retromind preserves external source archives and offline
archive packages. When eligible, the same folder can be used again with the remaining files treated as user data.
If removal was interrupted, choose the uninstall action again to continue the saved plan.

## Offline archive

Use **Search for updates** in Game archive and choose **itch.io (check only)** or
**itch.io (check and download)**. The latter queues eligible archive downloads for all archived games.
The product context menu also supports checking and downloading individual updates. When several variants
qualify, choose the package you want. Previously confirmed archive generations stay available. A successful
archive download can make an update available for offline installation in the main library.


**Upcoming in 0.2.6-alpha.** Open **Settings → Game archive** to confirm the shared archive root. Its fixed `itch.io` folder
keeps itch.io packages. An existing independently configured archive stays available until migration.
The archive identity stays tied to each queued order.
To archive an accessible catalogue package without installing it, choose **Download… → itch.io**.
The game can be absent from your Retromind library. For a regular installation, select **Also save the package in
the itch.io archive** in the package dialog. The archive picker also supports **Archive a local package…**.

Retromind keeps complete, verified local files in separate package generations. The archive records the local SHA-256
and provenance, such as a classic upload, full Wharf build, external download or manual association. Any available
strong HTTP validator describes a specific remote representation. It is separate from the local SHA-256.
A new file under the same itch.io upload ID can have its own archived generation.

### Import packages you already have

Choose **Add… → Import existing itch.io packages** and select one or more complete archives. Retromind checks the actual
archive format. Review the suggested game title and platform, and optionally enter a version. Choose an existing
archive game to group packages, or select an accessible itch.io game and an optional upload variant. You can import
a new game without an account or catalogue entry. A manual assignment does not establish ownership or verify the
provider version. The version you enter is used for display.

Packages already on the archive volume inside the archive folder keep their existing paths. Retromind copies
files selected outside the archive and keeps their originals. An import with the same bytes and association
reuses the existing record. A conflicting association or a changed file at a registered path stops the import.
To keep multiple versions, import each version from a different file and select the existing archive game.
Use **Edit provider association…** on a manually imported package to add, change or remove its optional
itch.io association. Confirm grouping with an existing product when prompted. The package and existing
installation retain their identities.

### Install from the archive

Select an itch.io product in **Game archive** to see its archived packages, platforms, versions and local
availability. Select a package and choose **Install offline…**. Choose a library category if the game has no entry yet. You can also choose an archive
generation during a regular installation or reinstallation. Older versions stay selectable, with the usual
confirmation for a downgrade and the usual protections for saves, mods and other user changes.

The archive installation works without a connection or active itch.io account. Retromind reads the archive
file in place and verifies its SHA-256 before publication. Keep the selected archive volume connected until
the installation finishes. Fresh downloads still require access to the upload.

For the durable receipts, publication rules and limits, see the [archive architecture](../architecture.md#itchio-offline-archive).


### Display versions and archive folders

Select an itch.io package in the Game archive and edit its display version. Installations with
the exact same archive generation and package digest inherit changes to that version. The
media editor can save an individual version or restore the inherited value. The last known
version remains available while the archive is detached. Older installations without a
matching receipt retain their individual information. Save a blank archive version to restore
the original provider version, build information or the unknown-version label. In the media editor's
Metadata tab you can edit the installed game's version independently, even when the archive is disconnected.
The installation receipt records the package version and generation. Display labels are independent of update
ordering and package removal authorization.

Managed packages use `itch.io/<game>/<platform>/<version or Package>/<filename>`. The original
filename is retained where the recognized archive format and filesystem allow it. Conflicting names receive
a numeric suffix. Files registered in place keep their paths. A confirmed duplicate download for the
same variant keeps its original generation and path. The archive accepts up to 16,384 packages within its
64 MiB metadata limit.
For existing managed packages saved under `itch.io/Games`, close Retromind and follow the
[one-time archive migration guide](../../build/itch-archive-migration.md).


To check archived itch.io packages for updates, open the game archive and choose **Check for updates**
→ **itch.io (check only)**. This checks all assigned archive variants, including hidden and uninstalled games.
A product can also be checked through its context menu. The result is displayed per variant and survives
reopening when the archive and account context still match. Use the existing update and platform filters
to find available updates. A manually imported package without a confirmed upload remains usable offline.
The check does not queue downloads or change the installed-game update indicator.

Choose **itch.io (check and download)** to queue confirmed archive updates. Enable **Automatically remove
superseded itch.io packages after successful archiving** in the Game archive settings if you want to free
space when a new release is conclusively identified as the successor of a previously downloaded package.
The option starts disabled, is independent of the GOG setting and applies to future authorized downloads.
Existing extracted installations retain their files and version information. Sources still needed by an
installation or download stay protected. Manually added packages, classic uploads with unclear version
order and possible rollbacks remain available for explicit manual removal. Identical confirmed package
bytes reuse the existing archive generation.

### Metadata backups

The shared [Metadata backups dialog](../user/portable-library.md#metadata-backups) includes itch.io archive
registrations, immutable receipts, provider associations, manual display versions and confirmed observations.
Choose itch.io independently of library and settings when restoring. Only metadata of recoverable packages on
the confirmed archive medium is applied. Existing newer or conflicting registrations stay protected. A restore
cannot recreate missing installer files; it discards historic cleanup authority and requires a fresh approval
for future automatic removal of superseded packages.
