# Download manager

[Documentation index](documentation.md)

Open the download manager from the button in the desktop title bar. An animated underline
shows when a job is active. Select a GOG or
Epic game before opening the window to add an update. GOG titles can also queue a Windows or
Linux offline installer for the archive. Use **Start now** to override the current download
window for one job. Select a pending update or a completed GOG offline installer and choose
**Install** to open the store installation flow. The archive download completes on its own and
installation always requires your approval. The existing store dialogs also handle separate DLC maintenance.

Open **Game archive** directly next to the Download Manager in the desktop title bar after configuring an archive.
The existing Download Manager entry opens the same window. The direct button remains available when the archive
medium is disconnected or automatic GOG archiving is disabled.

**Game archive** shows GOG, itch.io and local products together. Filter by source and select a product to see
its packages and installation actions. **Download…** and **Add…** open the selected provider's
workflow. **Manage** contains provider-specific checks and archive management.

GOG and Epic installation, update and maintenance actions from the game context menu or editor also
complete matching update jobs after success. GOG reuses verified installer files from queue staging or
the archive, including for a clean reinstall. Matching uses the store game, platform and installed version;
a different queued version or an offline-installer archive request stays in the list. Epic records the
target version when checking a queued update. Older unversioned update jobs can be completed by a successful
installation/update, while a repair alone does not establish that an unknown update target was installed.
Cancelled or failed manual operations do not dismiss pending jobs. If the installation succeeds but the
library cannot be saved, the completed job retains a notice that the library save is pending for both
manual and queued installations. GOG clears the installed revision after the library save and durable
publication to any requested archive. An active transfer keeps its staging until it finishes. If archiving
remains pending, the installation result records that the installer was kept for retry.

**Upcoming in 0.2.6-alpha.** For a completed GOG installation with an archive warning, select **Retry archiving** in the
Download Manager. Retromind can confirm an existing registered package locally or archive the
matching retained installer. The action does not start the game installer or transfer installer files
again. GOG metadata may still be needed when publishing a package for the first time. The queue
shows when the archive package is confirmed and whether the temporary installer files remain protected.
This action is available with **Keep all installer versions** and does not authorize removal of an
archived version.

**Pause all downloads** suspends active transfers and holds new jobs in the queue. Retromind
remembers the pause after a restart. **Resume download queue** restores normal scheduling and
keeps individually paused jobs paused. An installation
already in progress, including a combined Epic download and update, runs to completion.
You can explicitly start a downloaded GOG installer with **Install** while downloads stay paused.
Other queued transfers remain held. **Game and add-ons ready offline** means Retromind has verified
the installers for the game and its installed add-ons. The same row shows how many components
are ready and, during download, the transfer for the current component. Retromind can use the
verified archive or staging after a restart. Reconnect an unavailable archive and select **Install** again,
or confirm **Retry** to prepare the package online. The selected installer and its runtime may still
need external services. If an installation stops, expand **Installation components** for the saved
result of each component. Retry a failed component from its local installer, or explicitly download a
fresh copy of the same revision. A different offer requires a new plan. A save failure has a separate
action that saves an already applied result. A running installer can finish before the update ends.
Confirmed components stay installed and a resumed clean update continues from its saved main game.
Skip applies to DLCs and may leave dependent or unverified add-ons blocked. The history records deliberate
omissions and cancelled work. Starting an ordinary new download or an Epic update requires resuming the queue.

Excluding a game from automatic updates pauses its queued or active automatic download.
Removing the exclusion resumes jobs paused for this reason and queues any known update that
was skipped. Manually queued downloads and installations already in progress are unaffected.

**Upcoming in 0.2.6-alpha.** The shared queue handles itch.io downloads, explicit replacements and offline
archive jobs. **Search for updates** includes installed itch.io games. See the itch.io guide for
[version evidence and update options](integrations/itch-io.md#check-for-updates-or-reinstall),
[installation](integrations/itch-io.md#install-a-package) and [archiving](integrations/itch-io.md#offline-archive).

**Upcoming in 0.2.6-alpha.** The Download Manager setting for active gameplay can pause transfers during any
tracked game or only during games selected in the media editor. Transfers resume when the last eligible game
exits and the queue can run.
For upcoming GOG archive management and format compatibility, see the [GOG guide](integrations/gog.md#offline-installer-archive).

If other library entries use a GOG game's folder, Retromind blocks its automatic update.
Choose **Retry** to prepare the update manually, then choose **Install**. Retromind lists the other
entries and asks for confirmation before modifying the folder. The same confirmation is available
when starting the update from the game entry or reinstalling into the existing folder with
**Clean install** turned off. Approval applies to that operation and any installed DLCs reapplied
with it. Confirmation can cover games from different packages. Clean installation and uninstall
remain blocked in shared folders. Category assets and Wine/Proton prefixes in the target folder
remain protected.

The **Download manager** tab in Settings offers three automatic update modes. **Disabled** is the
default. Switching to an active mode immediately queues known GOG and Epic base-game updates and
requests a check for missing revisions. The daily window uses local time and may cross midnight.
Equal start and end times allow downloads throughout the day. A global numeric speed limit applies to GOG HTTP transfers. A value of
zero allows full speed.

## Optional archive and Download Manager

In **Settings → Download manager**, enable the Game archive and Download Manager independently.
Both are enabled by default for existing profiles. Disabling the Game archive preserves the
configured paths, files and metadata. New installations do not archive downloads automatically,
and automatic archive removals stop. Pending archive download orders pause until the archive is
enabled and the order is resumed. Enabling it again does not restore revoked cleanup approvals.
The additional-software installation action opens the local installer picker directly when the archive is disabled.

| Game archive | Download Manager | Installation behavior |
| --- | --- | --- |
| Disabled | Disabled | No automatic archiving. Explicit itch.io installations show their own progress. |
| Disabled | Enabled | No automatic archiving. itch.io installation and update orders are visible in the queue. |
| Enabled | Disabled | Archive actions remain available. Explicit itch.io installations show their own progress. |
| Enabled | Enabled | The regular archive and queue interfaces are available. |

GOG and Epic retain their existing interactive installation dialogs and progress displays, including
with the Download Manager enabled. The queue remains responsible for managed updates, prepared
installer sets, archive downloads and recovery. With its primary interface disabled, outstanding
orders remain accessible from the desktop title bar. Explicit itch.io installation requests may
run outside the configured download time window and while the general queue is paused. Existing
paused orders, automatic update settings, and game-activity and installation safety rules continue
to apply to their respective operations.

## Game archive settings

In **Settings → Game archive**, choose one archive folder and confirm the target. Save the settings
before using it. The default is `Spielearchiv` relative to Retromind's data directory. External absolute
paths are also supported. The three fixed subfolders are `GOG`, `itch.io` and `Lokal`, independent of
the interface language. You can organize files freely inside each folder. Setup preserves existing
files and can run without any store accounts. Opening or editing settings does not create folders.
Copy existing installers into the appropriate subfolder and use **Game archive → Add…** to register
them. Keep installed games, their prefixes and the archive separate. GOG's automatic archiving,
automatic cleanup and separate approval for imported originals are in this tab. After confirmation,
GOG installation and DLC dialogs offer the existing one-time archiving choice when automatic archiving
is off. It applies to the selected game or DLCs, including DLCs reinstalled with the game. Temporary
installer staging remains available for retry when an explicitly requested archive publication fails.

If a confirmed drive is missing, reconnect it to use the archive again. A foreign drive at the same
path is protected. An ext filesystem binding can identify the original directory after a remount.
The availability of safe removal depends on the mounted filesystem and driver. For example, the
verified NTFS-3g configuration lacks the required no-replace rename. Initializing new metadata can
also require that operation. Retromind reports the restriction and preserves existing installer files.
Existing independently configured archives stay at their previous locations until a future migration.

When adding a local main-game installer, select **Link to an existing game…** to choose a library
entry, or **Create a new local game** to give the installer its own archive entry. Select an existing
archive group to add another version to that group. Use **Edit…** on the installer to add, change
or remove the link later. Retromind updates the archive registration and leaves installed games and
installer files in place.

Both queued GOG downloads and manual installations use one readable archive folder per base game,
for example `Spielearchiv/GOG/My_Game (123)/`. Main-game and DLC installer files are stored
directly together in that folder when their names are distinct. If filenames match and contents differ,
the incoming package goes into its own folder inside `Versions/` with its original filenames.
Editing the library title does not create a second archive folder.

When manually downloading a GOG base game from the archive, choose the main game alone, all eligible
DLCs, or an individual selection. The default is the main game alone. The summary distinguishes confirmed
local packages, outstanding orders, and packages requiring downloads. Sizes are estimates based on the
provider’s verified file metadata. This archive action does not request installation or authorize cleanup.

## Runtime and storage

`DownloadManagerService` owns ordering, duplicate detection, cancellation, waiting states and transitions.
It runs one job at a time. It sleeps until a queue change, a local window boundary or a blocked-job
retry. A start override applies to the individual job. A pause or cancellation waits for the active
transfer to unwind before the next job starts. Cancelling a queued installation returns it to its
pending state. Closing the window stops and awaits queue activity
before the existing final library save. In-progress installations ask the user to leave Retromind open
until the current operation finishes. The game launch and store workflows share their operation guard
with queued installation, covering game sessions that Retromind can still track.

`State/downloads.json` sits under Retromind's data directory and uses atomic replacements. It stores
the global pause and the jobs, including library item and store game IDs, provider, operation, a
hashed update revision and job state. Older job lists load with the global pause off. The store resolves
authorization and download URLs at execution. Restart returns an interrupted transfer to the queue.
An interrupted critical installation becomes **Repair required**. The repair action uses Legendary's
repair pipeline for Epic or opens the existing GOG reinstall workflow. **Remove from list** asks for
confirmation before dismissing a repair notice and preserves the game files and downloads.

GOG stages offline installer files by product, platform and revision.
The download queue uses `State/Downloads/Gog`.
The archive groups packages by base-game ID, using the library title for a readable folder name.
Retromind validates the requested package after matching the product, platform and revision.
Hidden `.retromind-gog-*` files provide that association for flat archives. Keep them with the
installers when backing up the archive for reuse in Retromind. Version folders and the old
`<product>/<platform>/<revision>` layout identify the package through their paths.
Flat files without a marker are preserved. Retromind can register them after comparing them with a
verified download. If the contents differ, Retromind archives the verified package under `Versions/`.
After a queued package is durably published, its completed installer files are removed from queue staging.
Removing a queue entry keeps files that are protected for a pending archive operation.
[Durable publication and retry](gog-provider.md#durable-publication-and-retained-staging)
Later installation reuses the archive through a writable staging directory for the installer and its logs.
Existing archived files are preserved. The archive destination is checked against symlinks,
managed staging, the library and the current installation. The existing GOG disk-space assessment
accounts for staged bytes. An archive or installation on another filesystem gets a separate check.
The installer size provides a conservative estimate of space needed to install GOG games. Legendary
still makes its own patch-specific disk-space check. Neither queue wait states nor storage estimates
trigger removal of files to make space.

## Provider behavior

- GOG shares the existing update sweep, HTTP transfer, checksums, resume and installer workflow.
  Older update notices without a target revision are checked at startup or when enabling automatic
  updates, subject to retry deadlines.
  Queued downloads can complete while the game is running. GOG installers may need license approval,
  a compatible setup program, Wine interaction, executable selection or DLC reapplication. The
  update waits for explicit installation of the version prepared by the queue. If the available
  package has changed or the local payload cannot be verified, the job returns to the regular download
  schedule and requires fresh approval. The installed version is recorded after installation succeeds.
- Epic checks its managed titles from a shared Legendary catalog snapshot. **Download and install**
  can apply an update after checking authentication, registration, disk space and the install
  directory's ownership marker. **Download only** displays an approval-required job. Legendary
  0.21.1 constructs the downloader against the install directory and starts its file writer with or
  without the no-install flag. The flag governs registration and prerequisites. Worker-count tuning
  is available, and this version exposes no dependable MB/s cap. [Pinned Legendary CLI](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/cli.py#L910-L1048)
  [Pinned downloader](https://github.com/legendary-gl/legendary/blob/42f6bdeadde3a9526dc8eb713763476999ac217b/legendary/core.py#L1482-L1488)
- A Legendary update can write game files throughout the transfer. Once it starts, it runs to
  completion across a time-window boundary. Retromind supervises the update's private Linux process
  group with a pipe tied to its own process lifetime. Parent-pipe closure terminates the group. A
  third-party installer started interactively can launch an independent terminal or Wine process.
  After a forced exit, the recovery state identifies the install for repair.
- GOG and Epic DLC checks and DLC installations continue through their dedicated dialogs. The queue
  automatically stages GOG base-game updates and can apply Epic base-game updates.

## GOG Galaxy depot investigation

`heroic-gogdl` v1.3.0 is a candidate for an optional Windows-game depot backend. The CLI exposes
`info`, `update` and `repair`. The implementation selects Galaxy V1 or V2 depots for supported builds,
and V2 can reuse existing chunks or request patches. Its Linux platform route invokes a native GOG
installer manager. A Linux host can run the tool for Windows games, while the Windows depot path
requires a matching Windows build in the GOG catalog. [CLI](https://github.com/Heroic-Games-Launcher/heroic-gogdl/blob/v1.3.0/gogdl/cli.py)
[Platform routing](https://github.com/Heroic-Games-Launcher/heroic-gogdl/blob/v1.3.0/gogdl/dl/managers/manager.py#L63-L128)

V2 compares manifests and checks file chunks by MD5 for repair. The catalog reports build IDs,
version names, languages, dependencies and owned DLC IDs. Updates and DLC selection depend on the
backend's stored manifest and platform/language. Retromind's existing offline version and installer
fingerprint only identify the installer. An adoption path would need to verify the existing files
against an exact depot build and record its manifest, language, DLCs and ownership before the first
patch. A separate managed depot installation is the safer first integration. [V2 manifest, repair and DLC handling](https://github.com/Heroic-Games-Launcher/heroic-gogdl/blob/v1.3.0/gogdl/dl/managers/v2.py)

A future adapter would need to isolate helper state under the Retromind data root and integrate
authentication with Retromind's credential storage. It would also need to verify support for
resume, path containment, disk-space estimates and critical shutdown against real installations.
The upstream CLI expects an authentication configuration file. The release packages a Python
backend with native xdelta support. An AppImage build would need reproducibly pinned dependencies,
native compatibility and the notices and corresponding-source distribution required by the
upstream GPL-3.0 license. No gogdl code or package is distributed with this feature.
[Upstream packaging and authentication](https://github.com/Heroic-Games-Launcher/heroic-gogdl/tree/v1.3.0#readme)
[Upstream license](https://github.com/Heroic-Games-Launcher/heroic-gogdl/blob/v1.3.0/LICENSE)
