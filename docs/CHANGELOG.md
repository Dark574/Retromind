# Changelog

[Documentation index](documentation.md)

All notable changes to **Retromind** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),  
and this project (aims to) adhere to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

---

## [0.2.6-alpha] - unreleased

### Added

- The desktop help explains the 3D shelf, magnifier, packaging and shelf textures.
- Select 3D covers, spines and back covers from supported scrapers, and pick individual images before importing. IGDB now supplies game logos to the existing logo import option.
- Retromind picks up unassigned packaging images whose filenames match a single item. The library check lists ambiguous matches and mismatched image folders so you can resolve them in the media editor.
- Add original 3D box images, spines and back covers from the media editor. The shelf can show the original box art, and the magnifier lets you switch between the original and the rotatable model.
- Set or inherit 3D packaging for a category, an individual item, or a selection from the library or search. Preview the effective packaging before saving, see where each value comes from, and choose a shelf board and original box image preference for each category.
- The 3D shelf and cover magnifier automatically choose packaging by game system. In general appearance settings, preview and customize each system's packaging, format, color and thickness.
- Categories remember their own 2D or 3D view. General appearance settings include the default shelf board, custom board textures and shelf animation preferences.
- Switch a desktop library category to a 3D shelf and open a selected game's cover with the magnifier or Space to rotate and zoom it.
- Desktop covers can use library artwork and title graphics when an original cover is unavailable. The shelf and magnifier share the same packaging and show its spine and material details.
- Install downloadable itch.io HTML5 games from a download or the archive and open the installed page with Play in your default browser.
- Resize all three columns in Library check and read the complete selected finding in the dialog.
- Assign a local main-game installer to an existing library game when adding or editing it, or create a separate archive entry.
- Archive ZIP files containing local installers, choose their entry point and install offline with the original archive and adjacent files intact.
- Edit the file membership of an existing local installer package without deleting the original files. Change its game assignment and find related patches and expansions together.
- Install selected local expansions and patches after the main game's successful installation, with a confirmed target, execution order and individual recovery status.
- Review related GOG DLC installers when removing an older main-game installer. See why protected DLCs stay in the archive and select all safely replaced sets with a saved link to their predecessors.
- Find unrecorded files anywhere in the confirmed Game archive, see their paths and sizes, and open their folders without registering the files.
- Set up the Game archive from the first GOG or itch.io installation in a new profile. New profiles start with the archive off and the Download Manager on.
- Find separate Download Manager and Game archive guides in the built-in help.
- Install manually downloaded itch.io packages directly from their existing library entry when the store has no direct download. Open the store page, return to the same dialog, select a package and optionally enter its version or archive the file.
- Configure the Game archive and Download Manager independently. Existing archive files and queued orders are retained, and manually started itch.io installations show their own progress when the manager is disabled.
- Choose the base game, all matching DLC installers or individual DLCs when manually archiving a GOG game. Review already available and pending installer sets and the estimated remaining transfer before confirming.
- Archive GOG installers automatically when a new game has a free archive folder. Retry outstanding direct-install archives from the installation result or the game’s Store menu, with a specific failure reason and retained files available across restarts.
- Back up GOG, itch.io and local archive metadata together with the library and settings. The redesigned Metadata backups dialog shows complete and partial backups, lets you select recovery areas and review conflicts, and preserves the last usable archive backup when a medium is disconnected.
- Optionally remove a clearly superseded itch.io archive package after its verified replacement is saved. The independent setting preserves manually added packages, uncertain versions and sources still needed by an installation.
- Download confirmed itch.io archive updates directly from the Game archive using the existing Download Manager. Installed games show whether an update is already available for offline installation or still needs a download.
- Check all archived itch.io games or a selected product for updates, independently of installed games. See the affected package variants, filter available updates, cancel a check, and retain applicable results after restarting. Successfully archived updates clear their corresponding offer.
- Edit or reset the display version of an archived itch.io package. Installations linked to the exact package inherit its version and can retain an individual version override, including while the archive is disconnected. New packages use readable game and platform folders with the original package name where possible. Identical confirmed downloads reuse the existing archive generation, and larger collections support up to 16,384 packages.
- Import local installers, patches and expansions with a simpler form, suggested package names and versions, and optional game assignments. Related additional packages are grouped automatically and can be copied or moved to a suggested archive folder.
- Optionally associate local installers, patches and expansions with a game from GOG, itch.io, the local archive or your library. Find related local packages in the Game archive and choose a suitable existing installation when installing additional software.
- Manage ignored GOG installer files directly from the Game archive. Review their locations, sizes and states, search and select entries, remove exclusions together, or ignore additional local installer findings while retaining the files.
- Check all archived GOG games and DLCs for updates directly in the Game archive, or check a selected game family or DLC. Confirmed installer updates enter the existing Download Manager automatically. The comparison continues when the archive window is closed and successful results remain valid across restarts. The library still shows available updates to the installed game independently.
- GOG archive update results distinguish successful checks, missing comparison evidence and provider failures. See the cause of a failed check, filter for affected products and retry individual products or families.
- Check GOG installers with large checksum documents, including Stellaris, and see more specific checksum failure details in the game archive.
- Remove assigned GOG installers without a package receipt, historically modified installers and incomplete installer sets directly from the Game archive with one confirmation. Missing installers can be retired from the archive without a repair or store connection.
- Open the configured **Game archive** directly from the desktop title bar, including when its storage device is disconnected.
- Configure a single game archive folder under **Settings → Game archive**. Retromind creates fixed subfolders for GOG, itch.io and local installers. Existing archives remain at their previous locations until migration.
- Permanently delete individual local and itch.io archive packages from the Game archive, with offline confirmation, protection for shared files and safe resumption after an interruption. Local games can retain only their patches or expansions.
- Removing packages from large local and itch.io archives writes substantially less metadata. Interrupted historical GOG cleanup also uses the protected removal workspace, and filesystems that cannot perform safe moves report a clear restriction.
- Permanently delete a selected GOG installer from **Game archive**, including the last archived version. Review the affected files and their size, keep shared files and installed games, and resume an interrupted removal.
- Install patches, expansions and other additional software from the library context menu or the local game archive using an existing game's runner and installation folder. Review the installer outcome in the Download Manager while keeping the game's original launch configuration.
- Browse local Linux and Windows installers alongside GOG and itch.io in **Game archive**. Edit package details and assignments, check individual installers, and install the selected main-game version offline. The Download Manager can finish saving a library entry after an interruption.
- Install a selected GOG game version with local add-ons from **Game archive**, even while signed out. Select all available add-ons at once and confirm any versions whose compatibility is unknown together. The library records the installed archive version, and the Download Manager can resume unfinished installations.
- Opt in to automatic removal of future provider-verified GOG imports after a newer verified installer is durably published. The Game archive settings separate this permission from ordinary automatic cleanup.
- Install local Linux and Windows games from **Add media**, choose and test the installed start file, and run local add-ons in an existing game's setup. Direct file use can also copy an explicitly selected set of files and folders into the library.
- Check local GOG installer metadata from the archive overview. Filter by local stock separately from GOG updates. Complete verified installer sets show OK immediately after archiving or removing a predecessor, while missing files and concrete problems remain visible. The last full archive check and installer content checks have separate results.
- Browse the GOG installer archive in compact rows with separate GOG and local status. Review the selected installer, open its folder, and find its checks and cleanup actions next to collapsible details.
- Keep complete itch.io packages in a separate offline archive. Download packages directly from the itch.io catalogue or keep a package while installing the game, and browse saved versions without an account connection.
- Import existing itch.io packages while keeping your original files and folders. Install saved versions from the archive while offline, including games you have yet to add to your library.
- Uninstall itch.io games from the Store menu, the media editor or BigMode. Keep saves, mods and modified files by default, or confirm permanent removal of the entire game folder, including from older managed installations. An exclusively owned Wine or Proton prefix can be removed separately.
- Update or reinstall an itch.io game from its Store menu or the Download Manager. Choose available earlier builds or a local archive, and review conflicts with saves, mods and edited files before replacing the game.
- See available and unverified itch.io versions in the Download Manager's update search. Disable update checks for individual itch.io games.
- Download and install supported Linux and Windows itch.io games from the shared Download Manager. Package selection shows the available uploads and versions, and installed games use portable library paths.
- Filter the itch.io import list to show owned and bundle games only, while keeping your selections.
- Sign in to itch.io under Integrations to import or link owned and bundle titles. The picker shows ownership, unclaimed bundles, and free listings. When itch.io grants access to collection contents, you can filter by collection while keeping your selections across views.
- Sign in with a personal itch.io API key to include accessible public and private collections in the import picker. Integrations shows your current sign-in method.
- Pause Download Manager transfers while playing any tracked title or only titles selected in the media editor. Transfers resume when the last eligible game exits and the queue can run.
- Continue using a copied GOG archive by checking its installers offline and confirming updated file identities for matching sets. This invalidates copied removal approvals. After changing the archive path, automatic cleanup stays off until you enable it again.
- Set the GOG update check interval in Download Manager settings, from every three hours to every seven days.
- Review historical individual GOG removal permissions and revoke an imported installer’s permission in its archive details.
- Change or remove existing folder assignments from the archive overview. Create assignments through the import assistant and restore the previous manifest from archive recovery.
- Review detected executables in the GOG import assistant and ignore individual files or installer sets. Show and restore ignored entries for each archive.
- Check an installer generation from its archive details or start a full archive check directly from the Manage menu. The offline checks use recorded SHA-256 values, including for historical generations, and report missing, damaged, changed, and unreadable files.
- Keep all GOG installer versions by default. Enable automatic cleanup explicitly to permanently remove eligible superseded installers after their verified replacements are saved in the archive. Review confirmed removals, skipped files and interrupted cleanup in the archive overview.
- Find and queue updates for installed games and archived GOG installers together in Update Management from the Download Manager. Use the archive overview to review local findings, expand DLC groups, import existing sets or access archive maintenance.
- Check the confirmed GOG installer archive with the library check. Review missing or possibly changed installers and new candidates in the report or archive overview.
- Keep preparing GOG game installations while importing an existing archive. Unassigned folders require an explicit archive target, and unrelated downloads can finish while installer verification continues.
- Preview the space that could be reclaimed from superseded GOG installers and check a selected predecessor and replacement without changing archive files.
- Open the installer download dialog for a selected game or DLC from the archive overview, including products outside the local library. New installer generations and receipts are saved in the confirmed archive.
- Save new GOG installers directly in their assigned game folders with their original filenames. A filename collision puts the complete set in a readable version folder. Retry interrupted archiving from the Download Manager.
- Review and confirm GOG archive folder suggestions in bulk, then verify existing installers in the import assistant and resume using saved package receipts. Compare a single game or DLC with GOG from its context menu.
- Scan a GOG offline installer collection from the download manager, including games absent from the Retromind library. Review verified, incomplete, and unidentified installer files.
- Save, correct, and remove GOG product-to-folder assignments in the confirmed installer archive.
- Verify and take over existing GOG installer sets in place, with individual archive receipts and a confirmed recovery option for folder assignments.
- Browse registered GOG installer generations without scanning installer files, and check for updates on demand.
- Back up GOG installer archive assignments and receipts with Retromind metadata and restore selected missing entries separately.
- Recover a damaged GOG archive manifest from a complete metadata backup and keep the original for inspection.
- Restore a missing GOG archive marker from a metadata backup after confirming the verified target.


### Changed

- The Linux AppImage takes less space while retaining the original image quality of its built-in themes.
- Original front covers fill the inner frame in the 3D shelf, magnifier and packaging preview while keeping the entire image visible.
- Improve the game archive column layout, keep download manager actions accessible in narrow windows, and move the parental lock control out of the library tree.
- Keep the game archive more responsive when opening large collections, searching, filtering and refreshing archive entries, with stable product and installer selections.
- Create, list and validate metadata backups much faster for large GOG installer archives, including automatic startup backups and recovery previews.
- Automatically remove superseded GOG installers after their verified replacements are saved in the archive, including archive-only downloads and DLCs. The optional imported-installer setting applies to future verified imports.
- Add local Linux and Windows installers, including multipart packages and patches, directly to the game archive. Register files in place, copy external installers while keeping the originals, or move unbound and ignored installers from a confirmed provider archive. Resume interrupted imports without creating duplicate packages.
- Decide whether to continue installing GOG add-ons when Retromind cannot verify their dependency on a skipped add-on. The decision applies to the selected installer versions in that job.
- Prepare and install GOG games and their installed add-ons together from the Download Manager. Resume partial updates from their confirmed components after a restart, retry individual installers offline and review skipped or cancelled add-ons in the download history.
- Resume a single GOG add-on installation from the game archive in the Download Manager after an interruption. If saving the library fails after the installer succeeds, save the result again without rerunning the installer.
- Open **Game archive** in the Download Manager to browse, filter and install GOG and itch.io packages from one list. Download, import and maintenance actions stay available for each provider, and opening the list works offline.
- Check the local GOG installer archive when you manually search for updates. The local and GOG offer results are shown separately in the Download Manager and saved for the archive overview.
- Keep GOG archive check results across restarts and remounts of the same archive. See when the last GOG comparison, local scan, or content check ran and distinguish historical, outdated, and unchecked results.
- See which phase of the Download Manager’s update search is running, how many games or archive products have been checked, and how long the search has been waiting for progress.
- Review interrupted GOG installer removals, including historical sets whose receipts lack file permissions. The archive displays whether a removal was confirmed, blocked, or completed.
- Show confirmed and uncertain GOG installer removals after an interruption. Keep unfinished installer sets and their verified replacements protected, and prevent archive recovery from reactivating old removal approvals.
- Keep verified GOG downloads in staging until the installer archive is durably saved. Retry archiving a completed installation directly from the Download Manager, including compatible packages archived by older Retromind builds, without reinstalling or downloading the installer again.
- Check and queue direct external HTTPS archives from the itch.io package picker. The browser and local archive options are still available for downloads that require interaction.
- Install a previously downloaded itch.io archive from the package picker, including packages from external hosts. The queue and media editor identify manually supplied packages.
- Choose between browser and personal API key sign-in for itch.io. Integrations explains which method can import collections and what account permissions it needs.
- Browse compact emulator profiles and adjust launch programs, Windows compatibility, disc playlists, and advanced options in separate settings sections. See the appropriate Wine or Proton version label and clearer guidance on launch arguments and portable folders.
- Optionally hide base games with complete local installer sets in the GOG download picker. See known missing parts and keep installers with unknown completeness available for selection.
- Keep customized column widths when reopening the GOG archive overview or import assistant.
- See which GOG archive recovery options are available, with dates for the previous archive state and the latest complete backup.
- Review cleanup candidates, installer history and automatic removal approvals directly in the GOG archive overview.
- Prepared GOG updates reuse verified archived installers. Historical installer approvals and interrupted removals remain available for review.
- GOG archive import preserves sequel, edition and DLC names when reading installer filenames, and keeps competing products visible in the picker. The archive overview shows fuller installer version labels when a GOG receipt lacks a version.
- Review open GOG import suggestions together in the import assistant.
- Browse GOG installers and owned DLCs as soon as you select a game, including when you open the dialog from an archive entry.
- Review GOG installer verification findings in a separate filterable table and copy the full report. The import assistant keeps a compact summary of the last run.
- Save selected GOG installer assignments and verify the affected sets in one action. The menu also lets you save assignments only or resume pending verifications.
- See and copy the local installer filenames and SHA-256 checksums in the archive overview, with exact file sizes and a total for multipart sets.
- See more of the installer list in the GOG archive overview. The archive path and product count sit directly above the filters, and assignments without a package receipt show as not yet verified.
- Review local installer proposals in a full-width table and choose GOG products in a separate dialog. The import assistant shows open assignments by default and offers to review them next to the button for finding folder suggestions.
- Verify and take over proven historical GOG installer sets with the regular import action. Historical sets retain their restricted management status.
- See when an adopted installer matched the current GOG offer and why individual installer sets could not be taken over.
- Select game and GOG installer updates together from one action in the Download Manager. The archive manager makes setup, status details, and product findings easier to find.
- Review local installer filenames and all parts in the GOG import assistant. Search the GOG library and assign, correct, or remove product links for individual installer sets, including DLCs that share a folder with the base game.
- Open GOG archive suggestions with a quick preview, check open cases separately, and resume interrupted checks from the last saved results. Confirming folder assignments leaves installer verification as a separate action.


### Fixed

- GOG sign-in works inside Retromind on Linux systems with compatible WPE WebKit. If the web process stops unexpectedly, you can continue in your browser. Retromind now also cleans up temporary sign-in files written after the dialog closes.
- Epic sign-in and downloads with the AppImage's bundled helper use an updated set of trusted certificates. [Local copies take precedence](integrations/epic-games.md).
- Switching previews in BigMode no longer plays both soundtracks throughout the visual transition.
- Navigator shows artwork again when a BigMode preview fails to start and no previous video is playing.
- BigMode picks up newly available preview videos and falls back when a video disappears as you select a game or category again.
- Quickly returning to the previous game in BigMode keeps its preview visible and playing, even if you return before the other video starts.
- You can retry an interrupted GOG download after the server rejects both the resume request and the automatic restart, even after reopening Retromind.
- Dropping a category back in its current position no longer triggers an unnecessary library save.
- GOG cleanup candidates and protection reasons now stay up to date when a problem in another archive folder appears or is resolved.
- The shelf magnifier opens smoothly from the selected cover, with the background dimming in step with it.
- Read fitted titles and local game logos on generated spines. Original spine artwork fills the surrounding strips with colors sampled from its edges.
- Open the magnifier from the 3D shelf in the view you see there, and switch between the 3D cover and the rotatable box using two dedicated controls.
- See the effective packaging defaults in game-system settings, including the shell color, and open the format list even when the editor needs a scrollbar.
- Desktop covers now slide onto the 3D shelf as its boards appear, and glide back into the cover grid. Boxes stay upright on each board as you point at them, select them, or zoom.
- Covers in the 3D shelf and magnifier use color-matched inserts when the artwork and case have different proportions.
- Retromind keeps an older GOG installer when GOG offers it again, including after an account switch or a failed later check. Restricted download offers no longer appear as confirmed updates.
- Retrying GOG DLC archiving waits for Retromind’s own background receipt check, avoiding a spurious “archive busy” error.
- Replace manual itch.io packages, including HTML5 games, with a compatible local file when the archive is offline. Reinstall an unlinked manual game from its existing library entry and choose the runner for a Windows package after its start file is known.
- Find archived itch.io browser games under the HTML5 platform filter. Keep pending archive packages out of the list of unrecorded files.
- Keep linked local installers in their archive groups without listing them as independent games in the installer editor. Restore only compatible assignments and get the exact missing BIN filename for an incomplete ZIP installer set.
- Store managed itch.io packages directly under the provider folder. A separate tool previews and moves older packages with a rollback journal.
- See matching installed and available version labels in GOG update checks for older installations, with an explanation of what the stored signature can verify.
- Explain why a GOG installation revision cannot be verified, including older installer signatures, unknown languages and missing provider checksums. Recover a missing installer language from an exact, previously verified archive fingerprint when available.
- Recognize duplicate identical GOG installer entries, report specific download restrictions and allow explicitly confirmed, locally checked archiving when provider checksums are unavailable.
- Identify prepared installation orders that block GOG archiving and reconcile outstanding archive retries when the exact installer has already been archived.
- Explain when multiple independently selected ignored installers need separate local imports, including files outside the visible part of the list.
- Automatically archive newly installed GOG DLCs beside an already assigned base game, including assignments limited to individual installer sets. Retry retained DLC installers without downloading or installing them again.
- Recognize ordered GOG version numbers with matching textual prefixes and suffixes, including explicit GOG revisions and release-candidate sequences. Protect installers when version formats, release channels or date-like labels make the order ambiguous. Existing installer pairs without a proven replacement relationship remain protected.
- Show local patches and other additional packages at the archive product when their linked library game is subsequently connected to GOG or itch.io. The original library link remains intact when changing or removing the store connection.
- Choose multiple DLC installers for an already fully archived GOG base game, with the remaining download size and existing or queued installers taken into account.
- Keep an older GOG or itch.io installer when a later successful provider check offers it again, including after a failed follow-up check. Retain the last usable itch.io metadata backup if the archive manifest disappears.
- Resume verified external copies into the local archive even when an already copied original changes. Preserve remaining copies during interrupted imports, and reject imports exceeding the archive's capacity before moving provider files.
- Repair incomplete GOG installer sets with an explicit download, reusing verified remaining parts and preserving changed or unrelated files. Report provider errors and cancellation when retrying direct-install archives.
- Respect the current HTTP resource, validator and length when reusing classic itch.io packages. Open the exact selected linked local package and show changes to explicitly cleared versions in backup previews.
- Improve responsiveness when many itch.io archive removals are deferred and avoid unnecessary download queue writes when a staging conflict is unchanged.

- Finish obsolete itch.io installer cleanup requests when the original managed location is confirmed absent, retry blocked cleanups independently and avoid repeated identical warnings.
- Game archive filters and details update when installer packages are verified, archived or removed. Resolved missing-receipt findings disappear automatically, remaining affected variants stay visible, and the main game retains its own details when only its DLCs match a filter.
- Clear archive searches directly in the search field, review relevant installer protection reasons in the selected installer, and use more of the Download Manager for the queue. Component-specific recovery remains available for incomplete installations.

- GOG archive cleanup recognizes more ordered version labels and explains when a retained installer has no confirmed replacement or an ambiguous version order. Historical file permissions are shown as additional information.
- Include large GOG archives with up to 15,000 products and additional installer generations in metadata backups, within the existing metadata size limits.
- Reconnect the original game archive at a new path in Settings when its previous location is unavailable. The existing provider identities remain in use and automatic GOG cleanup requires renewed consent.
- Removing an intermediate GOG installer version keeps earlier completed originals retired. If an old missing original registration remains, review and remove that individual registration from its local finding.
- Release completed GOG installer registrations and obsolete archive bindings when no longer needed, while retaining unfinished removals and individual approval decisions.
- Remove an older GOG installer after an abandoned update or an unsuccessful preflight check, including when a previously observed installer part is missing. Actual interrupted removals and installers needed by pending installations remain protected. A failed retry reports that the removal is still protected.
- Completed GOG archive transfers can finish after automatic cleanup approval changes or is disabled. Superseded installers remain protected until a valid removal authorization exists.
- Automatic GOG archive cleanup preserves the entire remaining installer set if any part fails verification, and safely resumes or returns protected files after an interruption.
- Opening a selected GOG archive installer waits for the removal preview to release the archive, avoiding a misleading busy error.
- Completed GOG updates no longer prevent deleting unrelated or unused archived installers. The archive now explains which operation still needs an installer and how to proceed.

- Completed GOG downloads and installations release eligible temporary installers after their last use, including after an interruption or restart, and keep the affected local archive status current. The Download Manager explains why protected downloads were kept, and the archive shows when removing an imported installer requires separate consent.
- GOG archive downloads record a verified replacement from the installer picker as well as from the update search. The archive overview shows archived variants and keeps the original GOG check date when it recognizes the completed update.
- Install a selected GOG offline installer directly from the archive, including older versions and add-ons for an existing game.

- The GOG archive overview shows verified downloads and refreshes the affected local results after a successful archive operation.
- Remove an eligible older GOG installer directly from the archive overview. After confirmation, Retromind reads and verifies the installer and its replacement once before removing any files.
- Check a GOG installer and its replacement again after reconnecting the same ext4 archive. Previously archived packages can also be reused and pending archive confirmations retried after reconnecting the drive.
- Update native GOG Linux games whose MojoSetup manifests contain unescaped ampersands in file paths. Installer logs include the specific XML error when a manifest is invalid.
- GOG archive settings and the overview show when saved cleanup approval is inactive on the connected drive. Matching package receipts can be confirmed on disk after an interrupted metadata restore.
- Retry a GOG download after an abrupt exit even when its partial files cannot be verified. Retromind creates a separate download directory and shows where the earlier files were kept.
- Keep a shared GOG installer available until the other download jobs that rely on it have finished or been cancelled.
- The GOG import assistant shows each confirmed managed installer once when it represents a folder-only assignment. Version rows and independent folder assignments remain visible.
- The library check honors installer sets ignored in the GOG archive import assistant and continues to report other installers in the same folder.
- The GOG archive overview shows compact installer statuses and explains cleanup restrictions in the selected set’s details. It distinguishes missing historical file permissions from observed changes.
- GOG archives with older package receipts no longer report an installer as changed solely because its receipt predates recorded file permissions.
- Older GOG installer removal decisions and revocations are readable again. The archive identifies approvals that need fresh confirmation and explains when removal is blocked.
- The GOG archive check groups unambiguous installer parts into one verification finding. The import assistant lets you review extra BIN files and omits active rows for originals whose completed removal is recorded.
- The GOG import assistant no longer lists an empty parent folder as an open assignment when its package receipts already refer to complete, assigned installers in managed version folders.
- Confirming an itch.io import from a game context menu adds the selected titles to the displayed library category.
- Import manually downloaded itch.io packages with a title, platform and optional version, even without an itch.io account. Install them offline from the game archive and optionally edit their provider association later.
- itch.io downloads keep their pause and resume data under `State/Downloads/Itch`. Retromind checks space on the download and installation drives separately and clears temporary packages after a saved installation or final cancellation.
- Choose the itch.io installation folder before queueing a game, including on an external drive. The media editor shows the installed folder.
- Retromind automatically selects clear itch.io launch targets, including recognized scripts that prepare the game runtime. When there are several choices, the picker explains its recommendation.
- Resume paused itch.io downloads from the saved position when itch.io renews the download link for the same package.
- Install itch.io games from TAR, TAR.BZ2, TAR.XZ, 7z and supported single-volume RAR archives. The picker shows selectable Linux packages first and sorts recognized versions newest first, keeping historical uploads available.
- The itch.io package picker shows upload display names and explains why an upload is unavailable, including external hosts. Hosted ZIP and TAR.GZ packages with opaque filenames can be recognized by their contents.
- Import itch.io titles from the media area and game context menu, and switch an existing game's association between itch.io, GOG and Epic Games from the Store menu.
- The itch.io account status shows your username when your profile has no display name, including when restoring a saved session offline.
- Hide desktop windows such as the Download Manager and GOG archive while BigMode is open. Downloads and archive checks continue, and returning to the desktop restores the previously visible windows with their current selections.
- Keep GOG verification findings for each installer set when another set is rechecked. Resume verification for accessible sets and see which paths were skipped. Extra executables beside multipart installers appear separately and can be ignored.
- Preserve confirmed GOG installer removals when restoring archive metadata, even if the empty version folder was removed. Files added later at the same path remain visible and protected.
- Resume GOG archive cleanup after a restart or temporary archive interruption, even if the successful download was removed from the queue history. Each DLC keeps its own installation result.
- Keep ignored GOG installer sets out of resumed verification and prevent a new package receipt if the set is ignored before it is saved.
- Review original installers with unusual GOG version suffixes and readable installer variant labels, and see why individual sets are protected.
- In the Download Manager, actions for the selected game and for all downloads occupy separate rows that wrap independently. The GOG archive overview and import assistant keep their actions on one row when they fit.
- Allow eligible GOG installers to be cleaned up when the filesystem reuses an inode from a fully recorded removal. Cleanup details in an open archive overview refresh after archiving.
- Open GOG archive folders in the Linux desktop file manager from the AppImage and show when the folder or the file manager is unavailable.
- Remove empty managed version folders after successful GOG installer cleanup and retain the corresponding package receipts and cleanup history.
- Review superseded GOG installers after regular game and DLC updates. Newly verified downloads show when GOG was checked.
- GOG game and DLC installation dialogs follow the global automatic archiving setting. When it is disabled, you can archive installers for one installation. Prepared GOG downloads show when the installer is already in the archive.
- Retry regular GOG game downloads and updates with the current archive after confirming the change. Reuse download data that passes verification and replan archive orders for a different archive.
- Prevent a Linux startup crash when the desktop and Retromind load different HarfBuzz versions.
- Show a clearly identifiable installer filename version when GOG provides no version for an archived installer.
- Show owned GOG DLCs when you select their base game in the import assistant. Missing DLC information loads as you keep browsing.
- Recognize more historical GOG installer names and keep version numbers distinct from sequel numbers. Reviewing open assignments now uses registered base games and local filenames to suggest more DLCs stored in shared folders.
- Keep the GOG archive import suggestions available when GOG interrupts metadata requests.
- Show when missing GOG metadata prevents the archive import assistant from identifying an installer folder.
- Recognize valid GOG installer checksums in archive update checks when the provider serves the XML as a binary file.
- Find and verify GOG installers even when the catalog lists their size rounded to whole MiB.
- Copy the GOG sign-in link and complete sign-in in a separately opened browser if the system browser fails to open.
- report a game as started when launch logging or other follow-up preparation fails after the game launches
- keep Steam’s session stop tied to the confirmed game and count the first stop request only when its process is available
- release Comet when Retromind closes so GOG integration is available after restarting, even while a game is still running
- recheck the Windows prefix before a prepared GOG game starts after a cancelled close

### GOG archive compatibility

Before upgrading, create a metadata backup in 0.2.5-alpha and keep a separate copy of the entire GOG
installer archive. The backup covers your library and settings. It does not contain the installers.

0.2.6-alpha recognizes the older archive layout, including flat package markers and version 1 payload
records. It checks the available evidence before reusing installers. For managed packages it reads and
writes only version 6 receipts. It leaves unsupported receipts from development builds untouched.
The archive manifest uses version 2. New metadata backups use version 3 and can include archive metadata.

To roll back, restore the version 1 backup you made in 0.2.5-alpha and point that release at the
separate pre-upgrade archive copy before resuming downloads. 0.2.5-alpha cannot restore newer backups
and could overwrite installer files if both versions share the same archive.

---

## [0.2.5-alpha] - 2026-12-05

### Added
- search the library directly in BigMode with a shared German/English on-screen keyboard, category scope, scrollable results, and actions to show or start a match; open it from the system menu or an optional custom binding
- jump to a letter or international title group in BigMode through a shared alphabet grid, available from the system menu or a custom controller or keyboard assignment
- browse large BigMode libraries faster by holding a direction or page button, with progressive steps and predictable stops at list edges
- keep Windows user folders and game saves inside newly managed Wine and Proton prefixes, with the same profile for GOG setup, Winetricks and game launches
- show the planned Wine or Proton prefix, detected layout and external Windows profile folders in the launch log
- show a download icon in the library and search results when a GOG update is ready to install
- queue GOG and Epic updates in the desktop download manager, set daily download hours and a GOG speed limit, and archive GOG offline installers for later use
- pause and resume the entire download queue, with the pause remembered across restarts
- choose System Showcase in BigMode for a horizontal system shelf and a cinematic hardware presentation

- assign and filter by 68 more game systems in the node and media editors and supported metadata providers
- choose whether BigMode restores the last navigation position or starts at the top of the library
- optionally include files without an extension when importing a ROM folder, including imports that select only those files

### Changed
- browse BigMode's redesigned Default theme with a cover grid, large media previews and layered transitions. New categories use this layout
- browse the desktop library with stronger cover selection outlines, clearer detail sections and grouped controls over the existing wallpaper
- resize desktop library and search covers smoothly with the mouse or in steps with the keyboard, with tighter row spacing and a more useful range of cover sizes
- use the same search field and title styling in the library and global search
- browse systems in the redesigned BigMode System Navigator with a vertical list and larger hardware previews for all included system themes
- keep GOG main-game and DLC offline installers together in a readable game folder for both queued downloads and manual installations, while continuing to recognize existing archives

### Fixed
- keep library edits and autosave working after choosing to stay open when saving on exit fails
- remember the current category and game when closing Retromind directly from BigMode with navigation restore enabled
- protect shared Wine and Proton prefixes and their saved games when uninstalling GOG or Epic games, including prefixes set through launch environment variables
- keep BigMode achievement and system-menu shortcuts clear of theme content and show the configured controls in the overlays
- keep BigMode open when pressing Back at the top of the library or on Home
- find games from ROM filenames with region or revision suffixes, and try shorter titles on empty game searches in the metadata dialog
- find more ScreenScraper results for games with subtitles, and recognize language tags and additional ROM formats in imported game titles
- distinguish ScreenScraper response, access and request-limit errors from empty search results
- skip unsupported systems and reject results from the wrong platform during automatic metadata import
- skip automatic metadata matches between the base game and a clearly labeled edition, or between different editions
- keep SteamGridDB artwork available for assigned systems, honor edited manual scraper searches and prevent automatic imports from mismatched beta, prototype or unlicensed releases
- reduce blank covers and stuttering when scrolling quickly through the library and search results
- release preview video resources before reopening BigMode and keep the window responsive while video playback shuts down
- keep BigMode keyboard input responsive after returning to the window, prevent interrupted alphabet holds from moving the library, and cancel search-result actions overtaken by newer navigation
- make Enter consistently reach BigMode search results with custom bindings and prevent held keys from repeatedly toggling search scope or keyboard layers
- reduce interface pauses during store searches in large portable libraries
- keep global search results and category counts current when media are edited, moved, removed or protected during a search
- restore BigMode video previews reliably after interrupted navigation or a failed playback resume, including opening menus, switching Home or achievements, losing focus and returning from a game
- keep a shared BigMode fallback video running when navigating between media without their own video, including while its first preview is still starting
- reduce repeated video-file checks and stop obsolete logo preloads while browsing BigMode libraries
- check Windows GOG game files with the AppImage's built-in archive tools, use Inno checksums when the GOG file manifest is unavailable, and retry confirmed incomplete installs interactively
- recognize files that GOG setup deliberately replaces or adds, so valid Windows installations can pass the integrity check
- report aborted GOG setups as incomplete and retain installer and Wine logs after download cleanup
- wrap the prefix help text in the media editor so it stays readable
- keep Windows templates and default profile folders inside newly created portable prefixes
- use the effective Wine or Proton prefix consistently for launch, setup and Winetricks, and prevent known starts from creating a second Windows tree or replacing custom UMU prefix links
- reuse GOG offline installers only for the matching revision and archive new versions alongside existing files if installer names collide
- allow manually starting downloaded GOG updates and reinstalling their DLCs while other queued downloads stay paused
- complete matching download-manager updates after manual GOG or Epic installation, update or repair, and clear stale installation notices
- show pending library saves after queued GOG installations and free reused download space after successful manual GOG installations
- save completed Epic installations without waiting for background update checks
- keep the yellow installation icon inside the cover, aligned with the blue update indicator
- show owned GOG DLCs referenced by the game even when GOG omits them from its detailed DLC list
- keep GOG DLC offline installers in the configured archive when the same checkbox used for the main game is checked
- preserve spaces and tabs inside quoted game launch arguments
- preserve the previous asset paths until the library saves a media or category move or a category rename
- keep selection music during launch checks, restore it after a failed start, and report unexpected launch errors
- refresh played, favourite, status and GOG update filters when the relevant game state changes
- keep original and shared artwork files when saving media edits, including when the library write fails
- align the launch preview with the actual command, wrapper order, working directory and configured environment
- refresh current GOG update filters and result counts when update availability changes
- check parental protection when a game is started, including when a search refresh is still pending
- keep the library and settings together when creating metadata backups and recover interrupted full restores before opening either file
- keep damaged libraries and settings protected across restarts, preserve valid fallback copies when disk space runs out, and use the recovered settings for portable HOME and XDG paths
- keep confirmed play counts and playtime when closing Retromind, while allowing running games to continue
- retry temporary library and settings save failures and show which changes still need to be saved
- clear download-manager save notices and release matching GOG DLC staging after the installation state is saved, including after reopening the DLC manager
- preserve current settings and runner registrations when runner changes and desktop saves overlap
- require all installer parts and validate the destination of authenticated GOG downlink requests
- download changed GOG installers through the queue and ask for installation approval again
- bound scraper image and video downloads and skip incomplete transfers
- continue importing Steam games from available libraries when a library disconnects or becomes unreadable
- save scraper artwork at its original resolution even after a smaller preview has been shown
- clear obsolete Epic update badges when Legendary confirms a queued game is already current
- pause automatic updates when excluding a game and resume those updates when including it again
- keep the latest settings when manual and delayed saves overlap
- restore resizing in the download manager and make its close button work after repeated opening clicks
- keep GOG installers selected for retention in the offline installer archive and clear staging after a successful installation
- free download staging space after successfully archiving GOG offline installers
- allow repair notices to be dismissed from the download manager after confirmation, keeping game files and downloads
- show the title text in the Cinematic theme only when no logo is available, avoiding duplicate titles
- no preview loading of images for videos/music/manuals in Media Editor
- keep recent settings changes when restoring only the library from a metadata backup
- skip invalid scraped ratings that could prevent the library from saving
- show a retry option when a category's media view fails to load
- retry GOG update checks sooner after temporary failures
- recognize older GOG installer fingerprints when checking games and DLCs for updates, avoiding false update notices for unchanged packages
- allow confirmed manual GOG updates in shared installation folders from the game menu or download manager and allow confirmed in-place reinstalls, with automatic updates, clean reinstalls and uninstalling blocked in shared folders
- launch Windows GOG installers through a shorter path when a long staging path would prevent Wine from starting them
- check the installer path and Wine prefix before removing existing game files for a clean Windows GOG reinstall
- handle unescaped ampersands in quoted values in Linux GOG MojoSetup manifests and repair moved installation paths that contain Unicode or XML-escaped characters

---

## [0.2.4-alpha] - 2026-11-16

### Added
- new Navigator BigMode theme with compact vertical library navigation, breadcrumbs, a fixed artwork/video preview and achievement progress
- new Cinematic BigMode theme with expansive artwork and video previews, a mixed category/media cover shelf, and a layout scaled for large screens
- select and download available ScreenScraper PDF manuals individually, including regional variants, with optional bulk import and automatic skipping of identical documents

### Changed
- use Navigator as the default BigMode theme for new settings and categories while preserving saved theme choices
- shorten the shared BigMode system-menu hint while continuing to show custom controller and keyboard assignments
- reduce redundant artwork loading and bound cached artwork memory while browsing BigMode libraries
- publish only the current `Retromind-<version>-x86_64.AppImage.zsync` update metadata; retire the legacy filename containing `linux`

### Fixed
- allow GOG installations to be retried from the context menu after a cancelled or failed reinstall leaves the game folder without its launch executable
- prevent the first game in a newly opened BigMode category from briefly appearing in the previous theme
- make subcategories and directly contained media reachable together throughout BigMode, Home and System browsing, including Arcade and LivingRoom with Home disabled
- preserve mixed selections in nested search categories without accidentally including or excluding entire branches
- keep category artwork paths consistent during renames and moves, abort invalid category trees safely, preserve files when recovery is uncertain, and show a visible recovery notice after an incomplete drag-and-drop rollback
- show separate bulk-scraping totals for imports, missing matches, skipped items and failures, with accurate cancellation and provider-limit completion messages
- keep controller navigation consistent when using multiple controllers or combining the D-pad and stick, and release held directions on disconnect, focus loss and monitoring shutdown
- limit remote artwork downloads and reject excessive image dimensions to reduce memory spikes while browsing
- preserve existing multi-disc playlists when updates fail and fall back to the primary disc instead of launching an incomplete or outdated playlist
- keep metadata-import error messages readable below the results and explain when a manual download returns no valid PDF
- display scraped quotation marks, apostrophes, umlauts and other HTML-encoded characters correctly in metadata previews and imports across scraper providers

---

## [0.2.3-alpha] - 2026-11-01

### Added
- optionally synchronize achievements and completed playtime for linked GOG games and display GOG progress, rarity, unlock times, and privacy-safe hidden achievements in the desktop details and BigMode
- new PlayStation 2 system theme
- a separate Help window with practical guides for common workflows including nodes, emulators, Windows games, stores, metadata, portability, backups, and launch diagnostics

### Changed
- keep the last successful Steam and GOG achievement progress and downloaded icons available for offline viewing after restarting Retromind while avoiding repeated service requests during normal library browsing
- improve Linux display stability, HiDPI window sizing, native Wayland scrolling, and UI resource cleanup

### Fixed
- hide achievement panels in supported themes and desktop details until the selected game has confirmed achievements, including GOG and Steam titles with no achievements
- prevent GOG Windows installations from creating prefixes without their required C: and Z: drives, and keep cancellation responsive when Wine setup outlives the installer launcher
- explain Epic uninstall messages about a nonempty game folder when Retromind confirms that subsequent cleanup removed the folder successfully
- warn when assets cannot be fully restored after a failed item move, list the affected locations, and avoid deleting the only remaining copy during rollback
- keep Retromind-managed Wine and Proton prefixes portable when Wine assigns an external device to the previous games drive letter, and create portable prefix folder names consistently across filesystems
- keep complete context menus visible without unexpected scroll controls on X11
- refresh the context menu after a game is assigend to the GOG-Store
- keep node and per-game environment, working-directory, and XDG paths portable when editing launch settings
- keep usable ComicVine search results and available cover artwork when one of its comic resource searches fails temporarily
- keep copied Proton prefixes independent from the original Retromind installation when both locations remain available
- re-enable launch and Store actions promptly after a GOG game closes while Comet cleanup and playtime synchronization continue in the background, with a bounded grace period when exiting Retromind

---

## [0.2.2-alpha] - 2026-10-17

### Added
- import owned Epic Games titles directly through bundled Legendary without requiring Heroic Games Launcher
- install Epic Games titles directly through Retromind with install-location selection, free-space checks, progress output, and cancellation
- view Epic Games installation status and installed versions, check for and apply updates, and repair managed installations from the media editor
- manage owned Epic Games DLCs through Legendary, including installation, updates, and removal
- uninstall Retromind-managed Epic Games installations without removing their library items, media, or metadata
- install uninstalled GOG and Epic Games titles directly from their item context menus
- link existing library items to GOG or Epic Games, switch stores after uninstalling a managed copy, and migrate legacy Heroic entries without losing launch settings, media, or metadata
- display Steam achievement progress, unlock times and privacy-safe hidden achievements in the desktop details and BigMode
- automatically track imported Steam game sessions for playtime and achievement updates without requiring a manually configured process name
- download video assets through ScreenScraper
- randomly select among multiple videos when random playback is enabled
- filter game metadata searches by system with ScreenScraper, IGDB, and TheGamesDB
- access direct contact links and privacy-conscious diagnostic information from the Help tab

### Changed
- remove the obsolete Heroic/Epic path settings; Epic libraries are now imported directly through Legendary while existing Heroic launch entries remain usable
- include readable game titles in the prefix folder names of newly installed Epic Games titles
- make Epic Games installation, repair, and removal safer by protecting temporary credentials, preserving user environment overrides, rechecking managed paths immediately before changes, and retaining damaged installations for recovery
- remove Legendary registrations and exclusive Wine/Proton prefixes when uninstalling managed Epic Games titles while preserving shared prefixes, mods, saves, and other unrecognized files
- check available storage before downloading and installing GOG games, updates, and DLCs while accounting for reusable installer files
- protect GOG installations from oversized installer downloads and checksum metadata, and isolate temporary installer files from other users on Linux
- protect managed GE-Proton installs and removals against unsafe paths, untrusted release sources, oversized downloads and archives, and corrupted files
- reject malformed or oversized metadata-backup entries before they can consume excessive memory
- keep runtime theme files and assets inside their assigned theme folders and reject oversized theme definitions
- store scraper API keys, passwords, and client secrets in the system keyring; portable scraper profiles require their credentials to be entered again on each new computer
- organize item and category context menus consistently, with compact Store actions and direct access to imports and per-item searches
- import GOG games into any category through the regular picker instead of restricting categories to dedicated GOG nodes
- use Steam's quiet system-tray mode when launching imported Steam games on Linux to reduce unwanted client windows
- improve BigMode responsiveness on high-resolution displays, especially while rapidly browsing artwork-heavy libraries and playing previews
- load desktop cover grids faster while keeping BigMode artwork loading responsive
- make the Default BigMode cover transition smoother while preserving its clearly visible entrance
- give Prism descriptions more room by using the empty space below their metadata chips
- stop inheriting BigMode themes from parent categories; new categories start with the Default regular and system themes
- show the category game-system assignment under General instead of keeping a separate Integrations tab

### Fixed
- keep fallback logos in a stable position while browsing games in the desktop details panel
- prevent the Arcade theme from crashing while creating its logo rail and keep the layout stable while artwork is loading
- prevent the previous system's fallback artwork from flashing while switching BigMode system themes
- refresh replaced media previews immediately and restore live asset updates in the main view while editing
- keep global search scopes, search results, and media filters current when nested categories or edited items change
- recognize existing native Linux GOG offline installations when linking games, refresh Store actions immediately and retain their previous folder for later reinstalls
- display the GOG badge immediately after linking a library item to a GOG title
- preselect the currently configured Wine or Proton runner when updating or reinstalling a GOG game
- keep showing cached Steam achievement progress when downloading an updated response is interrupted
- preserve existing achievement credentials when updated integration settings cannot be saved completely and report failures when stored credentials cannot be removed
- prevent reused Linux process IDs from hiding newly started Steam games from automatic playtime tracking
- allow Retromind to close promptly while startup sorting or asset scanning is still running
- avoid rebuilding the current library view when toggling parental protection for a single item

---

## [0.2.1-alpha] - 2026-10-08

### Added
- customize BigMode controller and keyboard bindings, including page navigation and a confirmation-protected shortcut for stopping running games
- open a controller-operated system menu from any BigMode theme to review bindings or safely exit Retromind
- scrape ROM metadata and artwork with ScreenScraper using optional securely stored account credentials, exact file identification, localized title fallback and quota-aware bulk processing
- link existing library items to owned GOG games and safely bring recognized offline installations under Retromind management without losing their media or metadata

### Changed
- protect game folders and Wine/Proton prefixes shared with other library items from destructive GOG operations
- show the installed GOG version in the media editor when it is known
- improve Archive Atlas browsing in large libraries with smoother scrolling, clearer mode-specific details, readable long descriptions and better media fallbacks
- improve the Wheel theme with continuous carousels, stronger selected artwork and a unified media and detail presentation
- improve HorizontalRow with smoother artwork changes, screenshot fallbacks, clearer selection and more readable text
- give the System host and Default system subtheme consistent navigation, responsive artwork and video, scrolling descriptions and clearer game counts
- refresh the Default BigMode theme with better couch readability, distinct category and game views, reliable artwork and video fallbacks, smoother transitions and faster large-library browsing
- group the GOG media action directly behind the regular add-media action in main-view context menus
- continue first-run guidance into empty categories and open setup directly on the emulator tab
- make bulk scraping faster and more reliable by requesting only selected content and avoiding unnecessary use of provider quotas
- make large ROM-folder imports faster, show live scanning progress and allow cancellation before the library is changed

### Fixed
- keep managed Wine/Proton runner files intact when updated game assignments cannot be saved during removal
- keep Linux files and directories that differ only by letter case distinct during imports, runner and store configuration, theme and media loading, and Wine-prefix handling
- recover the last valid settings backup when the current settings file contains unusable data
- prevent GOG operations from unexpectedly losing authorization when the current sign-in is about to expire
- launch nested wrappers correctly when their executable paths or arguments contain spaces
- reject incomplete or damaged GOG offline-installer downloads instead of reusing them as complete files
- preserve the active theme when installing or updating a shipped theme fails
- leave media and node artwork unchanged when editing is cancelled
- keep the BigMode system-menu shortcut hint from obscuring metadata in the Arcade and LivingRoom themes
- prevent stale BigMode video frames and reliably start or resume previews when changing games, switching systems or returning from interrupted navigation
- play a selected category's own preview video independently of its contained games
- remember the previously selected category and each category's last selected game while navigating BigMode
- stop attract mode immediately on user input and restart its idle timer after returning from a game
- pause secondary BigMode background videos while a game is running
- remember the left navigation pane width between sessions
- recover the last valid library backup when the current library file contains unusable data
- keep saved libraries portable by excluding generated absolute asset paths
- show the correct RetroAchievements progress when rapidly changing the selected game
- avoid counting a cancelled game launch as a completed play session
- prevent simultaneous Retromind instances from overwriting the same portable library
- handle scraper quota exhaustion and recovery cleanly for TheGamesDB and ScreenScraper
- improve automatic book and comic matching when titles contain authors, subtitles, release years or issue names
- avoid incorrect automatic matches between related but distinct platforms

---

## [0.2.0-alpha] - 2026-09-29

### Added
- show resolved emulator paths and Wine versions
- Add per-game launch diagnostics
- add a configurable BigMode Home screen with recently played, favorites, and library rows across all shipped themes
- add unobtrusive getting-started help
- allow retaining manually downloaded GOG DLC installer packages for backup or reuse
- add a read-only library check for missing references, orphaned media and inconsistent entries

### Changed
- shorten settings tab labels and group backups and library maintenance under Data
- remove the redundant `linux` segment from AppImage filenames while preserving legacy update discovery
- publish a curated BigMode screenshot through the AppImage's AppStream metadata
- allow selecting which installed GOG DLCs are restored by a clean reinstall
- improve Prism carousel and background-loading performance and add smoother wallpaper crossfades
- synchronize Prism logo and wallpaper crossfades
- synchronize Prism preview cover, screenshot, and new-video fade durations with its wallpaper transition

### Fixed
- repair relocated Proton-prefix runtime links before launching games or installing later GOG updates and DLCs
- respect the leading-article sorting setting for explicit sort titles
- prevent stale cover or screenshot frames from appearing underneath the video preview after changing the selected BigMode item
- reveal BigMode after its initial layout and artwork setup pass to avoid a visible second rebuild
- keep installed GOG DLCs synchronized when updating or reinstalling their main game
- update all Prism game details when selecting a carousel cover with the mouse
- honor the GOG installer-retention choice for automatically reinstalled DLC packages
- restore live stdout/stderr forwarding for launched games while retaining early-failure diagnostics
- validate selected runners before launch
- restore BigMode focus after tracked game sessions
- avoid treating Steam, Heroic, and URI launcher handoffs as completed game sessions
- keep delegated store launches guarded while the external game is starting
- restore Home selection highlight and page favorites

---

## [0.1.9-alpha] - 2026-09-24

### Added
- make shortcut creation optional for GOG Wine/Proton installation
- configurable BigMode theme for the virtual library root
- experimental RetroAchievements integration for supported systems
- RetroAchievements progress summaries in BigMode themes
- controller-friendly RetroAchievements detail browser in BigMode
- added store badges on Game Covers
- new Nintendo Game Boy Advance and Sega Mega Drive system themes
- new cinematic Prism BigMode theme
- dynamic artwork-derived accent colors for opt-in BigMode themes
- install and update GOG DLCs
- playtime params are editable
- available GOG updates can now be checked manually
- search/filter for missing media items

### Changed
- make information dialogs copyable
- reorganized media editor launch settings
- reorganized settings editor launch settings
- removed global wrappers
- load RetroAchievements badge images only when the achievement list is expanded

### Fixed
- themed busy cursor on native Wayland
- ignore cue-referenced disc image files
- select newly imported GOG library item
- add RetroAchievements CHD hashing support
- preserve RetroAchievements identities in library snapshots
- symlink safety checks for GOG game uninstallation
- track structural changes as dirty

---

## [0.1.8-alpha] - 2026-09-14

### Added
- new arcade system theme
- Multiediting implemented
- opus audio support
- automatic backup/restore functionality for metadata and editor settings

### Changed
- Protect settings from overwrite after load failure
- centralized GOG media item state checks
- replaced the GOG WebKitGTK login with an embedded WPE dialog and system-browser fallback
- removed the old redundant global theme-path fallback

### Fixed
- correct selection when starting BigMode
- limit GOG update sweep to relevant items
- respect separate primary and secondary video settings
- store GOG Windows games as manual runner launches
- made GOG login cancellable and prevented unavailable embedded-browser runtimes from crashing the application

---

## [0.1.7-alpha] - 2026-09-02

### Added
- experimental native Wayland opt-in with X11 initialization fallback
- mass switching of proton versions
- drag & drop for items is now possible
- option to test launch items (without game time played counter)
- statistics for Library
- new system theme for Playstation 1
- user gets feedback when the game launch fails

### Changed
- updated Avalonia to 12.1.1 and Avalonia WebView to 12.1.0
- expand and unify item context menus
- stop music playback when encountering defect music files

### Fixed
- wayland starts in fullscreen
- cleaned up code and fixed a few small bugs

---

## [0.1.6-alpha] - 2026-08-26

### Added
- new System theme 'PC Games'
- text completion for custom fields, custom fields are shown before the item description
- new console system theme
- language support for texts in default system theme
- zsync metadata and embedded GitHub Releases update information for AppImage delta updates

### Changed
- removed Prefix architecture / selection is not used in Wine/Proton and misleading
- hardened GOG installer/ safety procedures for install/deinstall in system folders
- better name comparison for mass scraping
- unified save/abort handling for menus
- node names are now case sensitive
- use appimagetool 1.9.1 and static Type-2 runtime for build process

### Fixed
- theme sync didnt work correctly for system themes
- better error handling when saving data
- only load backup if the main file is missing/not readable/damaged
- a few small bugs and changes
- GOG installations are now portable when installed under dataroot

---

## [0.1.5-alpha] - 2026-06-25

### Added
- new system themes for the Commodore 64 and Amiga (more will follow soon)
- SteamGridDB as a new artwork scraper
- Added support for empty media entries without a launch file

### Changed
- Reworked the metadata and artwork import workflow with per-field selection
- Improved multi-disc filename detection and handling
- Improved GE-Proton runner management, sorting, registration and removal
- Improved video transitions when switching system themes

### Fixed
- crash when cancelling bulk scraping or opening the metadata dialog
- several smaller issues and removed unused code

---

## [0.1.4-alpha] - 2026-06-06

### Added
- you can now save search terms for quick reuse
- metadata autocomplete

### Changed
- removed Heroic GOG import functionality, since GOG is now supported natively
- only the x86_64 release of GE-Proton is now offered

### Fixed
- several small bugs

---

## [0.1.3-alpha] - 2026-06-01

### Added
- GOG integration (experimental):
    Update, deinstall and cancel installation of GOG titles directly in Retromind.
    Previously only Heroic‑based imports were supported.
    This implementation is currently experimental, so expect bugs.
    See the README for setup requirements and usage instructions.

### Changed
- small improvements to the search functionality

---

## [0.1.2-alpha] - 2026-05-18

### Added
- native GOG support, previous versions only supported GOG through Heroic import.
This implementation is currently experimental, so expect bugs.
See the README for setup requirements and usage instructions
- improved and more logical library sorting
- pressing Esc can now deselect the current item

### Fixed
- several smaller bugs and internal cleanup

---

## [0.1.1-alpha] - 2026-05-03

### Added
- management for wine and proton versions, download and refresh of GE-Proton releases

### Changed
- dynamic custom field handling and year comparison for search function

### Fixed
- a few small bug fixes and changes

---

## [0.1.0-alpha] - 2026-03-21

### Added
- Scraper support for the new metadata (if available)
- Scrapers are now configurable in the settings

### Changed
- separate metadata tab in edit medium dialog for cleaner menus

### Fixed
- included SDL2 library in AppImage, reworked build process to only use Debian 12 bookworm libraries
- a few small bugs

---

## [0.0.9-alpha] - 2026-04-10

### Added
- emulator-level XDG/HOME override logic in Emulator Settings (standard is that all emulators use system home/Xdg)
- Screenshot as a new media asset type for media items
- parental controls
- an explicit Tmds.DBus.Protocol dependency to address the transitive security issue in Avalonia.FreeDesktop:
GHSA-xrw6-gwf8-vvr9
- metadata fields: Release Type, Max Players, Publisher, Series, Play Mode, Source, Sort Title, Custom Fields

### Fixed
- AppImage environment sanitization (DocumentService and Winetricks are now included).

---

## [0.0.8-alpha] - 2026-03-06

### Added
- new scraper TheGamesDB
- scraper language selection where available
- support for XDG environment variable overrides in Emulators

### Changed
- manual metadata search dialog reworked (more results and richer info)

### Fixed
- included SDL2 library in AppImage, reworked build process to only use Debian 12 bookworm libraries
- a few small bugs

---

## [0.0.7-alpha] - 2026-03-12

### Added
- Heroic/Epic integration.
- Node settings can now apply a default emulator to existing items, including subcategories.
- Support for .cbz files in manuals.
- New HorizontalRow theme.
- Deferred startup warmup for faster initial loading.

### Changed
- Random music is now selected on each media-item selection (when randomization is active and multiple music files are available).
- BigMode key handling was reworked and optimized.

### Fixed
- Effective default emulator resolution now works correctly in subnodes with inherited settings.
- Several memory leaks were removed, plus many smaller fixes.

### Removed
- EmuMovies scraper is temporarily disabled until the new API is rolled out.

---

## [0.0.6-alpha] - 2026-02-25

### Added
- added: new theme LivingRoom

### Changed
- changed: music files and manuals keep their original name now in the ui
- improved: performance in themes
- changed: updated Avalonia to 11.3.11

### Fixed
- fixed: crash after switching in themes between items with movies
- fixed: Comic Vine scraper now works

also a lot of small fixes and changes

---

## [0.0.5-alpha] - 2026-02-13

### Added
- added Crossfade for Wallpapers and Logos in the CoreApp
- added Crossfade for Wallpapers/Logos/Covers/Videos in BigMode (depending on used theme)
- added possibility to set portable Home/XDG usage in Settings
- added possibility to manually set steam and Heroic/GOG folders, hardened automatic import
- added possibility to set fallback Logos/wallpapers/videos through Node Settings

### Changed
- changed User Settings, added miscellaneous tab

### Fixed
- fixed a few bugs regarding theme settings in the Tree (System theme can now be set on root, Drag/Drop now takes duplicates into account)

---

## [0.0.4-alpha] - 2026-02-11

### Added
- „XDG‑Overrides for native titles“ + Working‑Directory‑Default

### Changed
- updated inheritance logic in Nodes/Emulators for env. variables and wrappers and made it more clear now
- optimized edit media dialog settings, made it simpler to set an emulator

### Fixed
- fixed bugs in Arcade-Theme (no sound in videos, centered logo view works now)
- added missing dependency in AppImage (bundled libidn for libvlccore)
- fixed a few small bugs

---

## [0.0.3-alpha] - 2026-01-30

### Added
- Added the ability to create 32‑bit / 64‑bit Wine/Proton prefixes
- Added Winetricks integration

### Changed
- Massive memory optimizations

### Fixed
- Fixed a large number of bugs
- Optimized and fixed the search function/view

---

## [0.0.2-alpha] - 2026-01-07

### Added
- Use relative paths internally when creating Wine prefixes.
- Allow changing the primary executable in media settings.
- Add wrapper support for emulators and native programs.
- Add per-item environment overrides.
- Allow marking items as favorites.
- Allow attaching documents/manuals to media items.

### Changed
- Optimized themes for better usability on smaller screens.
- Cleaned up themes.
- Some small changes to the ui.

### Fixed
- Correct handling of profiles when switching emulator/native.
- Theme cleanup after switchting between themes in BigMode.

---

## [0.0.1] - 2025-01-01

### Added
- Initial **BigMode** implementation with:
    - Arcade theme (cabinet + logo rail + per-item video preview).
    - System host theme with right-hand system layout slot (`SystemLayoutHost`).
    - Default system layout sub-theme (system video preview on the right).
- Node settings:
    - Per-node artwork (logo, wallpaper, video) based on `MediaNode.Assets`.
    - Per-node BigMode theme selection (`ThemePath`).
    - Per-node system preview theme selection (`SystemPreviewThemeId`).
- LibVLC-based video preview pipeline:
    - Main preview channel (`MainVideoSurface`) for per-item/system videos.
    - Secondary background channel (`SecondaryVideoSurface`) for theme-level videos.
- Gamepad navigation in BigMode (up/down/left/right/select/back).
- Attract mode support (idle timer that spins through games after inactivity).

### Changed
- (none yet)

### Fixed
- (none yet)

---

## Versioning

- `0.0.x` – early alpha versions, APIs and themes may change at any time.
- Once the project stabilizes, versions will move to `1.0.0`, `2.0.0`, etc.

---

[Unreleased]: https://github.com/Dark574/Retromind/compare/v0.2.5-alpha...HEAD
[0.2.5-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha
[0.2.4-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.4-alpha
[0.2.3-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.3-alpha
[0.2.2-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.2-alpha
[0.2.1-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.1-alpha
[0.2.0-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.2.0-alpha
[0.1.9-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.9-alpha
[0.1.8-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.8-alpha
[0.1.7-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.7-alpha
[0.1.6-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.6-alpha
[0.1.5-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.5-alpha
[0.1.4-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.4-alpha
[0.1.3-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.3-alpha
[0.1.2-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.2-alpha
[0.1.1-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.1-alpha
[0.1.0-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.1.0-alpha
[0.0.9-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.9-alpha
[0.0.8-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.8-alpha
[0.0.7-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.7-alpha
[0.0.6-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.6-alpha
[0.0.5-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.5-alpha
[0.0.4-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.4-alpha
[0.0.3-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.3-alpha
[0.0.2-alpha]: https://github.com/Dark574/Retromind/releases/tag/v0.0.2-alpha
[0.0.1]: https://github.com/Dark574/Retromind/releases/tag/v0.0.1
