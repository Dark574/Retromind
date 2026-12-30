# Retromind Architecture (high-level)

[Documentation index](documentation.md)

This document describes the current development branch. **Unreleased in 0.2.6-alpha:** the
[itch.io integration](#itchio-account-and-catalog), [itch.io offline archive](#itchio-offline-archive) and
[new GOG archive workflows](gog-provider.md#offline-installer-archive). For the published version, see
[architecture at the 0.2.5-alpha tag](https://github.com/Dark574/Retromind/blob/v0.2.5-alpha/docs/architecture.md).

## Tech stack
- UI: Avalonia (`12.x`) with MVVM (`CommunityToolkit.Mvvm`)
- Language/runtime: C# on `.NET 10` (`net10.0`)
- DI: `Microsoft.Extensions.DependencyInjection`
- Video preview pipeline: `LibVLCSharp` (BigMode)
- Audio/SFX helpers: external players (`ffplay`, `sidplayfp`) via services

## Runtime profile and startup
- `Program.Main` configures runtime behavior before Avalonia starts:
  - `--bigmode` startup mode
  - Linux defaults to X11/XWayland; `--avalonia-platform=wayland` opts into Avalonia's experimental native
    Wayland backend with X11 initialization fallback, while `x11` and `auto` retain the stable X11 path
  - under the data root's instance lock, completes any pending full metadata restore before loading settings
  - uses the validated primary, backup, or genuine first-start settings for AppImage HOME/XDG redirection
  - initializes LibVLC for the desktop session (`Core.Initialize()`)
- Release AppImages use checksum-pinned official `appimagetool` and static Type-2 runtime artifacts, removing
  the host `libfuse2` dependency. Their versioned filename, embedded GitHub Releases update information, and
  matching `.zsync` metadata are produced together and must not be renamed after the build. Release artifacts
  use `Retromind-<version>-x86_64.AppImage` and its matching `.zsync` and `.manifest.tsv` files.
- `App.OnFrameworkInitializationCompleted` then:
  - synchronizes portable themes (`AppPaths.EnsurePortableThemes()`)
  - uses the exact settings instance selected during startup
  - builds final DI container
  - creates `MainWindow` and triggers async `MainWindowViewModel.LoadData()`
  - falls back to the visible maximized desktop when direct BigMode startup cannot continue after a library-load failure
  - suppresses native Wayland server-side decoration negotiation before the first surface is created,
    then keeps the startup surface transparent until the compositor confirms the requested
    maximized/fullscreen state; together these prevent a brief decorated normal-window flash
- When settings are unrecoverable, the existing metadata backup window opens in recovery mode without
  initializing the regular desktop, media or provider services. An unresolved full restore blocks startup
  and reports the transaction path and the recovery error.

## Repository map (logical)
- `Views/`: Avalonia views, including host-level behavior (`BigModeHostView`)
- `ViewModels/`: orchestration and state; large view models such as `MainWindowViewModel` and
  `SettingsViewModel` are split into partial files by concern
- `Models/`: persisted domain and settings (`MediaNode`, `MediaItem`, `AppSettings`, etc.)
- `Services/`: persistence, launcher, import/store import, scraping, audio, themes
- `Helpers/`: portability, path safety, converters, environment sanitizers, UI helpers
- `Extensions/`: `ThemeProperties` attached-property surface for runtime themes
- `Themes/`: shipped editable runtime themes
- `Resources/`: localized strings
- `tests/Retromind.Tests/`: xUnit tests for deterministic, high-risk application behavior

## Main UI architecture (desktop mode)
Main window is a layered shell:
1. Background/wallpaper layer
2. Three-column working layout:
   - left: tree (`RootItems`, `SelectedNode`)
   - center: active content VM (`SelectedNodeContent`, usually `MediaAreaViewModel`)
   - right: details for selected media item
3. Full-screen overlay slot (`FullScreenContent`) used by BigMode host

`MainWindowViewModel` is the core orchestrator:
- owns tree/content selection, command wiring, persistence triggers, and lifecycle cleanup
- delegates the BigMode overlay lifecycle to `DesktopBigModeSession`. The session manages the host,
  theme switcher, and window state. Closing keeps the current presentation until the awaitable VLC
  teardown finishes on a worker. A second open request cannot create another session during cleanup.
  Normal window shutdown joins the same close task. The session restores focus after a tracked launch
  if it is still active and restores the desktop selection after BigMode closes.
- delegates the center view lifecycle to `DesktopContentSession`, which owns the active node or search
  view, its event subscriptions, and cancelable media load requests. Opening search, changing nodes, or
  disposing the session prevents an old request from publishing over the current view
- a current media view failure clears the old content and enables retry in the center pane. The session
  reports `Desktop.MediaViewLoadFailed` once per failed attempt with the loading phase, exception type,
  and category ID when it is a GUID. The media view result is independent of library load and save state.
- uses `DesktopMediaProjectionBuilder` to snapshot library collections on the UI thread, collect and sort
  items, and plan artwork and music selection. The session applies the plan on the UI thread only after checking
  that the request is still current and the main window still has its node selected
- resolves the return category and synchronizes resulting selection, actions, audio, and achievement presentation.
  The session retains per-node item bookmarks, shared search text and favorites, and the last global search scope
- opens the library-statistics dialog and translates its navigation/filter requests back into the existing
  node-content or global-search workflows
- coordinates explicit item moves between nodes through a single-selection tree or tile-to-tree drag-and-drop;
  both paths share the same confirmation and move transaction, while inherited launch settings are resolved
  from the new parent without copying node defaults onto the item

The desktop library and search use the same cover grid container lifecycle. Avalonia's
`VirtualizingStackPanel` virtualizes the existing row projections, and each recyclable
row keeps its tile controls. Before the row enters the framework pool, the grid clears
the row and tile data contexts. This releases the current image lease and any active item
menu scope while the tile may still be attached. Each view owns its own tile template
and input handling. The view models keep their existing selection and row projections.

## Persistence model
Persisted app/library data is portable under `AppPaths.DataRoot` (AppImage directory or app base directory).
Secrets that use the shared host credential abstraction (currently scraper credentials, the GOG refresh token,
and the RetroAchievements and Steam Web API keys) are stored through `ISecretStore`, not in `DataRoot`.

### Library (`retromind_tree.json`)
- service: `MediaDataService`
- writes and flushes the temporary primary before publishing it by rename. The old primary becomes a
  fallback only after a separate staged copy has been flushed and published. Backup failure leaves a
  prior fallback intact and allows the primary write to complete.
- IO is serialized with `SemaphoreSlim`
- `LibraryChangeTracker` owns versioned dirty tracking and debounced saves
- Desktop startup rescans each node through the shared asset scanner using captured item prefixes and folder names.
  The worker enumerates files once per node. Background-priority dispatcher callbacks apply up to 500 items
  at a time after checking cancellation, library version, node membership and current item and asset state.
  Original 3D box images, spines and back covers use additive reconciliation. One snapshot contains
  the library-wide references and all candidate prefixes, including new items in the target category.
  Scanning resolves category folders and validates the managed file type, portable path and exact
  prefix on a worker. It keeps existing assignments and skips files with more than one candidate.
  Explicit editor removals retain the dismissed relative paths with the saved item, including when a
  second item or a failed cleanup leaves the original file in place.
- complete library-save pipelines are serialized so snapshot serialization cannot reorder writes
- bound collections are snapshotted on the UI thread and serialized in the background
- dirty state is cleared only after a successful write; save failures remain dirty and are surfaced to the user
- a valid empty primary library is authoritative; the backup is used only when the primary file is missing,
  unreadable, or invalid
- if neither primary nor backup can be loaded, their presence, any matching quarantine file or a
  legacy rollback file protects the store across restarts. Startup keeps the library untracked, and
  its save service rejects ordinary writes. A successful load or authorized restore enables use of
  the store while keeping any older quarantine files available.

### Settings (`app_settings.json`)

The settings service applies the initial archive-off and Download-Manager-on defaults only for a new
profile. The serialized archive switches retain their historical defaults on read. A new profile's pending
archive hint is cleared after the first visible GOG or itch.io installation notice or an explicit archive setting
change. The reminder only offers configuration, and archive publication still follows the chosen installation options.
- service: `SettingsService`
- same atomic temp/backup strategy with serialized IO
- debounced saves carry cancellation through the write gate; once a write starts, its atomic
  temp/backup/replace transaction completes before a restore can proceed
- corrupt or structurally unusable settings are quarantined under unique names. A validated `.bak` can
  repair the primary using a flushed copy and atomic rename. The next ordinary write preserves that
  fallback even if quarantine or primary repair failed.
- save failures propagate to the caller and are surfaced to the user
- scraper profile metadata remains portable, while runtime-only API keys, passwords, and client secrets are
  hydrated from the host keyring by `ScraperCredentialService`
- legacy `EncryptedApiKey`, `EncryptedPassword`, and `EncryptedClientSecret` settings fields are read only for
  migration and removed from both the primary settings file and `.bak` after the durable keyring write was verified;
  they remain intact in live settings while migration is pending because the keyring failed; newly created
  metadata backups omit those fields even while migration is pending
- the settings dialog edits a detached working copy; **Save** commits it, while Cancel or closing the
  window discards it
- title sorting remains a live preview while the dialog is open and is restored if the dialog closes
  without saving
- `DesktopSettingsWorkflow` builds the settings dialog and handles its runner confirmations, save result,
  credential completion or rollback, and achievement-cache migration. The main window connects actions that
  affect the desktop, such as the sort preview and closing after a metadata restore.

### Explicit save results and callers

`DesktopPersistenceCoordinator` coordinates explicit saves, the settings debounce, and the final flush.
Settings snapshots and direct runner changes share one save pipeline. Runner changes read and patch
the persisted settings and publish the corresponding change to live settings before the next desktop
snapshot is taken.
The main window view model supplies settings snapshots on the UI thread and handles dialogs and the
window lifecycle. Library change tracking and writes remain with `LibraryChangeTracker`.

`MainWindowViewModel.SaveData()` returns `true` only when the tracked library is clean after its save
and the current settings snapshot was written without an outstanding save failure or a newer settings
edit. A clean, tracked library needs no further write. `LibraryChangeTracker.SaveIfDirtyAsync()` itself
returns `Task`, not a persistence acknowledgement: it may skip clean/stale work or an unavailable snapshot.
The coordinator therefore also checks tracking and dirty state. A library-load failure, an untracked
library, or `SettingsService.HasLoadFailure` prevents a full-success result; the existing protections
against overwriting unreadable data remain in force. Healthy stores may still be saved independently.
Skipping a protected store does not fabricate a write exception or another dialog; startup already
explains the load failure.

This is not an atomic transaction across the two files. A library failure stops that explicit attempt
before settings are written; settings can fail after the library was successfully saved. Internally,
the settings-dialog completion also receives `SettingsSaved`, which confirms the actual settings write
independently of full success. Credential changes are completed when that write occurred, avoiding a
credential rollback that would contradict already-persisted settings. Existing credential rollback
handling remains in place when settings were not written.

Callers distinguish durable completion from applied in-memory or filesystem work:

- Media moves, category moves between parents and category renames stage the new asset paths with the old
  paths still available. Once the current library snapshot is confirmed, cleanup checks live references and
  the replacement files before releasing originals. Failed saves retain both paths, and a later save
  persists the applied model. Reordering within one parent retains its debounced-save behavior.
- Imports, ordinary edits, statistics and bulk edits retain their applied changes on a failed save.
  They rely on the central persistence notice rather than claiming durable success or adding dialogs.
  Shelf packaging edits are staged separately on the detached library snapshot under the same save
  sequencer. A successful atomic library write publishes the shelf fields as a single refresh. A
  rejected shelf edit keeps its previous live values and has a dedicated result in the desktop dialog.
  When artwork is imported, removed, or renamed in the media editor, the detached publication includes
  the prepared asset references, packaging and metadata together. A failed library write discards the
  prepared copies and restores the artwork and packaging drafts. If the previous library file cannot
  be restored after a publication error, the editor reports recovery and retains both sets of files.
- Existing deletion and runner-removal gates still require confirmed persistence before subsequent
  destructive work. Runner-assignment replacement and achievement identification keep their existing
  explicit unsaved-change feedback.
- GOG/Epic installation, update and repair callbacks retain their physical-success boolean contract so
  the media editor reloads the actual launch configuration. They replace their ordinary completion text
  with a localized pending-save message when persistence fails. GOG installer staging is retained in that
  case. DLC batches stop further installations after such a failure, retain applied state and staging,
  and do not report an all-success result. GOG uninstall suppresses its success dialog on save failure
  while still acknowledging the completed physical uninstall. Epic uninstall retains its separate
  `StateSaved` result and existing deletion gate.

Library save failures retain dirty state and version. The library timer and settings debounce retry
transient IO failures after 2, 5 and 15 seconds. A new edit takes ownership of that store's save
schedule. Success cancels redundant work. A desktop notice shows which store could not be saved and
offers an explicit metadata save. The full metadata restore has a separate recovery journal and blocks
ordinary writes through the same persistence gates.

Store installation completion depends on the library publication independently of settings. A new
installation receipt identifies the applied revision and stored installation location for an item,
provider product and platform. The queue checks the receipt against a snapshot that was actually
published, including during startup recovery. An unconfirmed receipt keeps the save notice visible.
An applied repair preserves an outstanding update to a different revision. The desktop DLC workflow
retains pending saves beyond the lifetime of a dialog and releases only staging tied to the published
DLC state and the original installation. A later workflow selecting the same staging path revokes
earlier cleanup rights. Offline-archive and incomplete-installation staging stays available.

Normal shutdown blocks new process starts and suspends the save debounces. Once session statistics
publication is frozen, the final flush makes up to three passes to reach a stable library and settings
version. The dispatcher captures BigMode navigation before each final settings write and checks it
again at the seal. A new navigation state advances the settings version. The library sequencer and
dispatcher confirm both versions before stopping tracking and committing to exit. If preparation or
save fails before that point, the user can stay open with tracking intact, resume retries and apply
any deferred session completions. A restart after metadata restore skips the flush. Irreversible
cleanup starts after the exit decision, logs individual resource failures and continues releasing
independent resources. BigMode shutdown does not change settings during that cleanup.

### Secret storage and cache boundaries
- `ISecretStore` is shared by store authentication and account integrations. On Linux the composite
  implementation prefers the host Secret Service and falls back to session-only memory when persistent
  storage is unavailable
- scraper credentials require the persistent `IPersistentSecretStore` boundary: edits fail visibly when the host
  keyring is unavailable instead of falling back to session-only memory. Moving the portable data to a different
  host preserves scraper profiles but requires the secrets to be entered again
- after legacy migration, scraper credentials join the GOG refresh token and RetroAchievements and Steam Web API
  keys in being excluded from `app_settings.json` and metadata backups; all of them are also excluded from
  `retromind_tree.json` and integration caches
- integration caches contain replaceable non-secret data. RetroAchievements catalog, progress, and badge caches,
  plus Steam and GOG progress and achievement-image caches, may follow portable-HOME migrations, while the
  corresponding credentials always remain in the host secret store or session memory

#### Secret-store outcomes and session fallback

The original `ISecretStore` availability/read/write/delete methods remain available. Additive
`SetWithStatusAsync(key, value, ct)` returns a per-write `SecretStorageStatus`: `Persistent` confirms a
successful durable-backend write, `SessionOnly` means only the current process retains the new value,
and `Failed` means the write could not be completed. Cancellation propagates instead of returning `Failed`.
`Unknown` makes no durability promise and also represents an absent/not-yet-observed value. Default interface
implementations preserve existing implementers: only `IPersistentSecretStore` implies persistence;
other legacy implementations return `Unknown`. `InMemorySecretStore` explicitly reports `SessionOnly`.
`GetStorageStatus(key)` is a snapshot of the last observed value/outcome, not a fresh backend probe or a
guarantee that an entry exists. The per-write result should be used for decisions about that write.
`IsAvailableAsync()` still means that some backend is usable; it never promises durable storage.

`CompositeSecretStore` serializes operations and tracks authoritative session overrides by `SecretKey`.
When a primary write fails or the primary is unavailable, the new value remains in the existing in-memory
fallback and is returned ahead of any older persisted value, even after the primary becomes available again.
Reads never migrate credentials. Only a later explicit write attempts persistence again; successful primary
writes invalidate the session override and clean up the stale fallback. A cleanup failure is diagnosed, but
the stale fallback is no longer eligible for reads. `sessionOnly: true` intentionally bypasses the primary
entirely and reports a diagnostic rather than a primary-store failure. This mode is an explicit constructor
policy, not a new UI setting; its deletes affect only session data and make no claim about the bypassed backend.
The fallback is owned by the composite and must not be mutated independently.

Deletion of the persistent entry must be confirmed: an unavailable or failing primary cannot silently return
success. Fallback deletion is still attempted, and a per-key in-memory tombstone prevents stale credentials
from reappearing in this instance, even if either deletion failed. The caller receives a sanitized exception
and can explicitly retry deletion or replace the value. Pre-canceled operations do not mutate state; expected
cancellation is neither diagnosed as a backend fault nor converted into fallback writes.

GOG login and token rotation use the per-write result; successful authentication is allowed with a session-only
refresh token, exposed separately through `GogAuthService.RefreshTokenStorageStatus`. Authentication/refresh
success does not imply persistence. Both-backend write failure is handled as a failed credential save.
GOG sign-out with `forgetPersistentToken: false` retains its existing meaning: clear the active OAuth session
while keeping the stored credential available; only `true` requests deletion of both token and cache identity.
Steam and RetroAchievements account services expose `ApiKeyStorageStatus`; their existing settings status
fields explicitly label session-only keys on save and reopen, in English and German, without new dialogs.
Read failures reuse the existing read-error status. Existing settings rollback continues to use the same
secret-store boundary. Scraper migration still requires the direct `IPersistentSecretStore` and verified
read-back before removing legacy credentials; no session fallback qualifies for that migration.

The composite receives `IErrorService` through DI and reports `SecretStore.PrimaryWriteFailed`,
`SecretStore.PrimaryReadFailed`, and `SecretStore.PrimaryAvailabilityFailed` (`Warning`),
`SecretStore.PrimaryDeleteFailed` and fallback availability/write/read/delete failures (`Error`), plus
`SecretStore.FallbackCleanupFailed` and deliberate `SecretStore.SessionOnly` (`Diagnostic`). Context is restricted
to operation, a fixed failure reason, and an exit code when available. Keys, service/account identifiers, values,
backend exception messages/stacks/types, arguments, stdin, stdout, and stderr are never sent to diagnostics.
Logging failures cannot alter credential outcomes. No notification callback is supplied.

`SecretServiceSecretStore` retains trusted host/bundled `secret-tool` discovery and environment sanitization.
Availability checks only locate the executable and do not unlock/probe a wallet. Failed reads and deletes now
throw when the command cannot start instead of pretending that an entry is absent/deleted. Command failures
expose only fixed messages and numeric exit metadata, without raw output or inner exceptions. Lookup/clear exit
code 1 with empty stderr retains the existing missing-entry meaning. Output pipes drain before stdin is written;
the ten-second timeout covers input, process waiting, and output reads. Cancellation/failure terminates the owned
process tree and observes pipe tasks, with a bounded final exit wait.

Limits: session overrides and deletion tombstones do not survive restart. After a failed persistent write an
older durable credential may still exist, and after a failed delete it may become readable on restart. No
automatic transfer, persistent reconciliation journal, or backend repair is performed. A canceled/timed-out
command might already have changed the keyring before termination; cancellation cannot roll back that external
commit. The component does not coordinate independent keyring writers or multiple application instances.
The existing settings rollback is value-based, not an atomic transaction across the keyring and memory.
If a previous durable value could not be read, a later rollback cannot reconstruct it; keyring availability
changes during a multi-key settings save therefore remain a reconciliation limitation.

#### GOG token activation boundary

`GogAuthService` stages OAuth responses locally. Refresh and interactive login accept a new active token only
after `StoreRefreshTokenAsync` confirms `Persistent` or `SessionOnly`; `Unknown` is rejected along with `Failed`.
Refresh returns `false` on a rejected write, while interactive login throws a fixed, credential-free exception.
The previous active token and cached account profile remain unchanged on failure or cancellation. If that
previous access token still has time remaining, `GetAuthStateAsync` may continue to report its original expiry;
the rejected candidate is never returned by a later access-token lookup. The existing 30-second refresh buffer
and account-info fallback remain in effect.

Optional gameplay-identity storage and, for login, account-info retrieval complete before activation. Cancellation
propagates and is checked again immediately before the commit. Nothing awaited/fallible follows token activation.
Login prepares the profile in a local variable and clears any previous profile when the new account-info lookup
falls back. Refresh invalidates the cached profile if the token's user ID changes. Best-effort identity-write
failure alone still does not reject an otherwise saved session.

A service-local semaphore serializes refresh, OAuth code exchange/activation, sign-out, and the full Comet
credential snapshot. The interactive browser/callback wait remains outside this gate. Concurrent refresh callers
recheck the active token after acquiring it and reuse a committed token instead of rotating the same refresh token
in parallel. Sign-out cannot be overwritten by a refresh that was already in progress. Gameplay credentials use
one immutable committed token snapshot. Comet checks that the stored refresh token matches the committed token
before combining it with the access token, user ID, and profile; a mismatched pair is unavailable rather than mixed.

`IErrorService` is injected into the auth service. `GogAuth.TokenStorageFailed` (`Error`) diagnoses a failed or
unconfirmed write by a store without its own reporting, including `Unknown`. Reports contain only the fixed
operation (`Refresh`/`SignIn`), storage status, and an OAuth-response-received flag. No exception, token, OAuth code,
client secret, user ID, or server response enters this report. When the registered `CompositeSecretStore` returns
`Failed`, its backend reports already describe that failure and no duplicate auth report is emitted. Diagnostic
output cannot change the result or activate a rejected token. Expected cancellation is not logged as a failure;
no dialogs are added.

This is an in-memory activation boundary, not an OAuth/keyring rollback transaction. An OAuth refresh may already
have invalidated the old refresh token server-side. Keeping the old local token does not guarantee another refresh
will work; interactive sign-in may be necessary. Likewise, storage can commit before cancellation or an account-info
request is canceled. Such a new refresh token may remain stored while the old session (or no session) remains active.
The service never overwrites it with an old refresh token or automatically retries the failed operation. A later
normal refresh can use whichever token the store actually retained. Neither server rotation nor independent
keyring writers are coordinated across multiple Retromind processes.

### Versioned metadata backups (`Backups/`)
- service: `MetadataBackupService`; UI: `MetadataBackupViewModel` / `MetadataBackupView`
- `DesktopMetadataBackupCoordinator` coordinates metadata snapshots, backup triggers and restore,
  including rollback. The main window handles the dialogs and closes after a successful restore.
- the library snapshot and detached settings JSON are captured in one dispatcher turn. The library is
  serialized in the worker. Backup and restore reject an active multi-step runner change.
- each ZIP contains serialized snapshots of `retromind_tree.json` and `app_settings.json` plus a manifest
  with format version, Retromind version, creation reason, and SHA-256 checksums
- archives are written to a temporary file, fully reopened and validated, and only then published
- automatic backups have a master switch and separate triggers for startup, accepted bulk metadata edits,
  bulk scraping, and restore; startup defaults off while the mutation-related triggers default on
- manual and pre-restore backups are retained until explicitly deleted; the ten newest valid startup,
  bulk-edit, and bulk-scrape backups are retained together
- listing and retention fully validate archive contents and checksums off the UI thread; invalid archives
  remain visible and are neither counted toward retention nor deleted automatically. Restore validates
  again independently of any earlier listing
- format 3 includes independently versioned and checksummed GOG, itch.io and local archive sections when
  available. The [archive format table](#archive-and-queue-formats) lists the versions accepted at each
  layer. The GOG manifest store captures the exact volume marker, directory binding, manifest and
  in-scope installer metadata with a shared lease before ZIP publication. Automatic rotation retains
  the last complete ZIP per provider and archive ID, or the latest usable partial section if no complete
  section exists, in addition to the ten automatic backups. Archive-only restore requires a confirmed
  current medium and an explicit selection of missing entries. Library and settings restore use the
  existing transaction and preserve an existing live archive binding.
  The archive section is bounded to 32,768 metadata files, 128 MiB of metadata and an 8 MiB index.
  The writer budgets the encoded JSON path length, preserving the index limit without the former
  sixfold estimate for every path.
  A missing marker can be restored separately after confirmation, with a matching configured archive ID,
  a valid surviving manifest and a matching directory binding. The ext filesystem binding can confirm a
  remount. Otherwise the recorded unique Linux mount, boot and directory identities must still match.
  Marker recovery requires the keep-all retention setting in the running and persisted profile before
  publishing the marker without replacing any existing directory entry.
  A restored V6 receipt can retain confirmed and uncertain file outcomes as non-executable
  `RemovalHistory`. Backup capture strips replacement authority, import consent and active cleanup
  progress from the ZIP copy and preserves the live receipts. Restore also strips action state and clears
  the source directory identity on rewritten receipts. Negative protection decisions are merged by key
  with those already on the medium.
  A receipt for an entirely removed managed generation can be restored
  into the confirmed product directory when its generation directory is gone. Files that appear again at
  recorded paths are treated as new local findings.
- itch.io and Local use one version-1 ZIP envelope each. Their canonical manifests already contain the
  registrations and file/receipt metadata, avoiding duplicate per-file ZIP indices. The envelopes contain
  the confirmed marker ID, observed directory/filesystem binding and capture time; itch.io also identifies
  missing or unconfirmed separate receipts. The 64 MiB manifest and provider package limits remain intact.
  The additional envelope budgets are 2 MiB for itch.io and 1 MiB for Local. GOG's own file/index/byte
  budgets remain independent. Metadata readers validate the section schema, hashes, counts and paths.
  Empty configured archives, disconnected or unconfirmed media, partial and legacy sections have distinct
  summaries. Shared provider leases and a before/after central metadata and transfer observation across the
  capture window protect against mixed snapshots. ZIP compression takes place after the archive lease is released.
- Itch.io backup manifests exclude Cleanup, active and completed removal journals. Local backup manifests
  exclude active and completed removal state and do not capture transfer journals. Provider check caches and
  staging are excluded. Already confirmed observations, manual origin, associations, display version and game
  links remain in their normal record format. Legacy settings credentials and all executable cleanup consents
  are scrubbed from newly created ZIPs. No password is restored from a backup.
- The shared preview selects Library, Settings, GOG, itch.io and Local independently. The entire ZIP is
  revalidated before writing. Provider-specific reviews are repeated under existing exclusive leases; current
  registrations, later metadata edits, missing payloads and mismatching files are protected. Restoring a missing
  itch.io receipt only republishes the immutable receipt at its verified path. Restoring a missing registration
  uses current file evidence and targeted hashes where that evidence is insufficient. New or restored local
  game links retain their presentation-only semantics. The restore never writes installer bytes.
- Missing/damaged itch.io and local manifests can be explicitly rebuilt on the matching confirmed medium if
  every actual file is accounted for by the backup and no active journal or unknown schema blocks the operation.
  Unknown additional files block the emergency review; damaged originals are preserved under a quarantine name.
  New receipt metadata is published before its registration and the central manifest is committed atomically.
  If the user restores itch.io metadata that changes the archive, the live itch.io cleanup consent is durably
  revoked before any provider write. Restored manifests never carry an old predecessor authorization.
- the manifest is limited to 64 KiB and each library/settings JSON entry retains a 512 MiB compatibility
  ceiling. Entry streams must end at their declared size and are rejected on the first trailing byte instead
  of being copied without a bound. Listing, retention, and post-write validation hash and parse entries without
  materializing JSON strings; restore materializes the two strings sequentially. The 512 MiB ceiling remains a
  deliberately generous compatibility bound, not a target size for normal libraries
- when its trigger is enabled, an accepted bulk edit or started bulk scrape requires a successful pre-change
  backup before any item is mutated
- restore validates both archive integrity and the actual library/settings serialization contracts, optionally
  creates a configured pre-restore safety backup when the current state is valid, and writes through the
  existing persistence gates
- a settings restore scope drains active writes and rejects all regular settings saves before capturing
  the pre-restore state, including direct runner-registration saves. Restore and rollback writes remain
  available; failure releases the block, while success retains it until the application restarts
- the library save sequencer stays locked from the initial flush through restoration and tracking shutdown.
  A full restore also holds both IO gates while writing a prepared directory with the two new files,
  any original files and a journal containing the transaction ID, original presence and SHA-256 digests.
  Renaming the directory to `.retromind-restore` publishes that intent before either primary changes.
  On a handled failure the journal is renamed to record rollback before applying the originals.
  Both directions can resume from any recorded primary version. An unknown version or invalid journal
  blocks use of the data root. A verified, synchronized pair allows the journal to be retired as one
  directory before cleanup. Existing `.bak` and legacy rollback files are kept.
- library-only restore commits the current settings while regular saves are blocked and before writing
  the library. A failed settings write aborts the restore. Settings files protected after a load failure
  are skipped so the library can still be recovered independently.
- restore defaults to the library only. The settings area restores `app_settings.json` independently or as
  part of the existing two-file transaction with the library. It preserves current confirmed archive bindings,
  local parental-control credentials and unmigrated matching local scraper secrets, and revokes restored
  deletion authority. Item protection flags belong to the library model.
- a shared multi-area restore commits each selected archive on its own confirmed filesystem. The small durable
  area-progress record in the profile contains selected/completed areas and the backup name, without executable
  restore authority. On interruption, startup and the backup dialog request a fresh review of current state;
  already committed areas remain consistent and can be verified idempotently. The existing library/settings
  journal provides atomic recovery of that file pair. There is no cross-filesystem atomicity promise.
- after restore, normal shutdown persistence is skipped because the in-memory models still contain the
  preceding state; Retromind closes and loads the restored files on its next start
- metadata backups intentionally exclude `Library/`, themes, portable HOME data, runners, games, media,
  external saves, and host-secret-store credentials; full portable-folder copies remain the disaster backup

### Archive and queue formats

The published 0.2.5-alpha inputs include the original GOG archive paths and layouts, the V1 volume
marker and profile binding, flat markers, V1 installer payloads, the download queue, and format-1
library/settings ZIPs. The queue reader also accepts its older array representation. Earlier managed GOG
receipts, manifest V1, and GOG backup index versions before V3 were development formats. The ZIP container
and its GOG index have independent versions.

| Format | Purpose | Current writes | Accepted input and rejection | Implementation |
| --- | --- | --- | --- | --- |
| GOG volume marker V1 | Confirms the configured archive medium. | A 32-byte ASCII GUID in `.retromind-gog-archive-volume-v1` and a profile binding `v1:<id>:<mount depth>`. | Only a valid V1 binding and matching marker confirm the configured medium. Invalid binding or marker data leave it unverified. Missing and different media have separate outcomes. | [GogArchiveVolume](../Services/Stores/Gog/GogArchiveVolume.cs) |
| Flat GOG installer marker | Identifies a legacy package by product, platform and revision. | The legacy flat publisher can still write an empty `.retromind-gog-<product>-<platform>-<revision>` file. Managed publication writes a package receipt. | Inventory recognizes empty files with a valid product, supported platform and 64 hex digits. It also recognizes the matching key in a legacy `Versions` directory name. Invalid names or nonempty files supply no flat-marker evidence to inventory. A marker alone supplies no managed cleanup consent. | [GogInstallerArchive](../Services/Stores/Gog/GogInstallerArchive.cs), [GogArchiveInventory.Receipts](../Services/Stores/Gog/GogArchiveInventory.Receipts.cs) |
| GOG installer payload V1 | Records prepared or historical installer filenames, sizes and local SHA-256 digests. | JSON `Version: 1` in `.retromind-gog-payload-v1-<package revision>.json` when local payload evidence is needed. | Callers require version 1 and validate the package binding and relevant file evidence. An invalid or unsupported payload cannot confirm reuse or historical verification. Backup validation rejects an invalid indexed payload. | [GogInstallerPayload](../Services/Stores/Gog/GogInstallerPayload.cs), [GogArchiveInventory.Receipts](../Services/Stores/Gog/GogArchiveInventory.Receipts.cs), [GogArchiveManifestStore.Backup](../Services/Stores/Gog/GogArchiveManifestStore.Backup.cs) |
| Download queue | Persists jobs, pause state and pending handoffs. | Unversioned JSON object with `Jobs`, `IsPaused` and optional pending state. | Accepts a valid state object or a valid legacy job array, which loads unpaused. There is no version field. Malformed or invalid state and unknown object members fail loading and put the manager in persistence failure. | [DownloadQueueStore](../Services/Downloads/DownloadQueueStore.cs), [DownloadManagerService](../Services/Downloads/DownloadManagerService.cs) |
| Metadata backup ZIP | Backs up library/settings and optional archive sections. | `backup-manifest.json` with `formatVersion: 3` and checksums. | Accepts format 1 (published library/settings only), 2 (GOG section when present) and 3 (optional independent provider sections). Each section must pass its own current validation. Invalid or unsupported ZIPs cannot be restored or counted toward automatic retention. | [MetadataBackupService](../Services/MetadataBackupService.cs), [published V1 backup test](../tests/Retromind.Tests/Services/MetadataProviderBackupTests.cs) |
| GOG backup section V3 | Captures metadata on the confirmed archive for selective restore and emergency recovery. | `gog-archive/index.json` with `version: 3`, directory binding and a checksummed file index including the volume marker. | Accepts only index V3 with a valid binding, checksums and in-scope metadata, including a V2 manifest and V6 managed receipts. Flat markers and V1 payloads can be included as historical metadata. Invalid or unsupported indexed data invalidate the ZIP. Live capture can skip unsafe or unreadable metadata and report a partial section. | [MetadataBackupService.Archive](../Services/MetadataBackupService.Archive.cs), [GogArchiveManifestStore.Backup](../Services/Stores/Gog/GogArchiveManifestStore.Backup.cs) |
| GOG archive manifest V2 | Registers product assignments, installer sets, ignored imports and whether the suppression document is required. | `schemaVersion: 2` for the ordinary manifest. The removal executor can temporarily write its separate journal schema. | The ordinary decoder accepts only V2. A different integer gives `UnsupportedVersion`, and absent or invalid schema fields give `Damaged`. A valid backup of a damaged manifest can be offered for explicit recovery. The removal/recovery path recognizes its temporary schema. | [GogArchiveManifest](../Services/Stores/Gog/GogArchiveManifest.cs), [GogArchiveManifestStore](../Services/Stores/Gog/GogArchiveManifestStore.cs), [GogArchiveManifestStore.RemovalJournal](../Services/Stores/Gog/GogArchiveManifestStore.RemovalJournal.cs) |
| Managed GOG package receipt V6 | Records generation identity, provenance, verification, and any replacement or removal state. | `schemaVersion: 6`. | Only V6 is read. Other integer schemas, including development versions 2–5, give `UnsupportedVersion`. An absent or invalid schema field gives `Damaged`. A V6 body still has to pass archive, path, identity and evidence checks. Rejected receipts are protected from conversion, overwrite and automatic cleanup. | [GogArchivePackageReceipt](../Services/Stores/Gog/GogArchivePackageReceipt.cs), [GogArchiveManifestStore.Packages](../Services/Stores/Gog/GogArchiveManifestStore.Packages.cs), [receipt reader tests](../tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCleanupRestoreTests.cs) |

## Central error output

`IErrorService` is singleton infrastructure for classification, durable diagnostics, and optional user
notifications. `ErrorService` has no dependency on store, scraper, launcher, or file-management services.
It never decides whether an operation should abort, retry, roll back, recover, or allow shutdown. Those
decisions and exception propagation remain with the calling service or UI orchestrator. There is no
global exception handler, automatic exception swallowing for business operations, or result hierarchy.

### Public contract and classification

- `IErrorService.Report(ErrorReport error, Func<Task>? notifyUser = null)` writes one diagnostic record
  and optionally schedules the supplied notification on the Avalonia UI thread through `UiThreadHelper`.
  Notifications are explicit; severity alone never opens a dialog. The callback owns its localized
  presentation, window selection, and any UI-specific reset behavior.
- `ErrorReport` is an output-only record with a stable `Code`, caller-selected `Severity`, originating
  `Component`, understandable/localizable `Message`, optional `Exception`, optional `CorrelationId`,
  optional string dictionary `Context`, and optional `SensitiveValues` for known credentials in free text.
  It does not change library/settings serialization contracts. Exception output includes inner exceptions
  and available stack traces; arbitrary `Exception.Data` objects are not serialized.
- `ErrorSeverity.Diagnostic`: technical information useful for investigation, without a user action.
- `ErrorSeverity.Warning`: a limitation or degraded behavior that may need attention.
- `ErrorSeverity.Error`: the requested operation failed.
- `ErrorSeverity.Critical`: a serious failure threatening continued application operation or data integrity.
  Even critical severity performs no automatic recovery or shutdown.

### Storage, retention, and sensitive data

DI resolves the directory with `Path.Combine(AppPaths.DataRoot, "Logs", "Exceptions")`, preserving the
existing AppImage/data-root rules. It is created lazily. `Logs/Launch/` and `LaunchLogService` remain
unchanged. Central records are UTF-8 JSON Lines in `Logs/Exceptions/errors.jsonl`, with UTC timestamps.
Writes and rotation are synchronous and serialized inside the singleton, with no background queue to drain
at shutdown. A nonempty file rotates before an append would exceed 1 MiB. The three newest archives are
`errors.jsonl.1` through `.3`, with `.1` the newest; older archives are replaced. Constructor parameters
allow a different byte threshold and archive count (including zero). A single record may exceed a custom
threshold smaller than the record; the next append rotates it. Individual records are limited to 64 KiB;
oversized reports retain shortened core fields, omit context, and include `Truncated: true`.
New Unix log files are created with owner-only read/write permissions.

Redaction happens before JSON serialization and before truncation, across the message, exception chain,
code, component, correlation ID, context keys, and context values. The existing `LaunchSecretRedactor`
sensitive-name policy and command-argument redaction are reused without changing launch logs. Additional
handling covers JSON/key-value credentials, authentication and cookie headers, Bearer/Basic credentials,
and URL userinfo. Sensitive context keys have their values replaced, and those original values plus
explicit `SensitiveValues` are also removed wherever they occur in free text. This helper is static
infrastructure, not a dependency on the launcher service.

Callers must avoid request payloads and credentials in diagnostic context. Pattern matching cannot
identify an arbitrary unlabeled secret: supply it through `SensitiveValues` when free text may contain it.
Those values are used only for redaction and are never serialized. Logging/redaction/rotation failures
and dispatcher/notification failures are contained strictly inside the output boundary, never recursively
reported or printed with potentially sensitive exception details, and do not replace the original failure
or prevent an independently requested notification.

### Persistence, audio, video, and Winetricks integration

`DesktopPersistenceCoordinator` reports
`Persistence.SaveFailed` with severity `Error`, the existing localized `Persistence.SaveFailedFormat`
message, the original exception, and `Operation=Save` context. Its existing atomic notification gate
permits only one notice while a persistence failure remains unresolved. The main window view model
shows the dialog. Library failures are diagnosed
by the tracker event, without a duplicate report from the explicit-save catch. Separate library/settings
failure state prevents a successful write to one store from clearing the other store's failure. Settings
completion also checks edit and failure generations so an older success cannot clear a newer failure.
The gate resets after both stores are healthy, tracked and clean. Each actual failed attempt is still
logged, including attempts whose notice is suppressed. Missing dialog owners and failed dialogs retain
their existing presentation-gate reset without clearing the underlying failure state. No extra
logging-failure dialog is shown.

During the final flush, existing suppression prevents persistence-error dialogs; failure still returns
`false`, skips cleanup, resumes launcher operation, and lets `MainWindow` own the existing
exit-without-saving decision. The final settings-save catch and other error paths have not been migrated.

`AudioService` receives `IErrorService` through constructor injection and reports audio failures only to
the central diagnostic log by default, without a notification callback or dialogs:

- `Audio.StartFailed` (`Warning`): the player could not be started, including a null process result.
- `Audio.ProcessFailed` (`Warning`): the current player exits unexpectedly with a nonzero exit code.
- `Audio.StopFailed` (`Diagnostic`): stopping, waiting during stop, or disposing the player fails.

All audio reports use component `AudioService` and include the operation and player type (`ffplay` or
`sidplayfp`), plus the file path or exit code where relevant. Failures captured under `_processLock` are
reported after releasing it so synchronous central log writes never run under the process lock. Exit
monitoring also begins outside the start lock, including for a process that has already exited. Cleanup
finishes before reporting, and even an error-service implementation that throws cannot interrupt cleanup.
Player selection, arguments, playback ordering, cancellation, and playback-ID guards remain owned by
`AudioService`; missing files retain their existing treatment, intentional stops and superseded playback
do not produce unexpected-exit reports, and failures never trigger automatic retries. A narrow internal
process adapter permits deterministic regression tests without starting audio players.

`BigModeViewModel` receives the same `IErrorService` from `MainWindowViewModel` when BigMode is created.
The existing preview and background players remain in the view model; no video service is introduced.
Video diagnostics use `Video.PlaybackFailed` (`Warning`), `Video.StopFailed` (`Diagnostic`), and
`Video.ResourceCleanupFailed` (`Diagnostic`). Reports include operation, surface index (0/1 for preview
A/B, 2 for the independent background channel, -1 for shared teardown), video path when available, and
the original exception. Native format failures also record the requested width and height. There are
no notification callbacks or dialogs. `Helpers/Video/VideoDiagnostics` only builds reports and dispatches
them to the central service on a worker; it adds no log sink, retries, playback policy, or service boundary.
Its guarded tasks keep synchronous log writes off VLC callbacks and the UI thread and out of buffer/media
locks. These best-effort output tasks are not awaited by playback or native teardown; abrupt application
exit can therefore interrupt a pending diagnostic write.

BigMode observes failed `Play()` returns and `EncounteredError` events as well as existing exception
paths. Diagnostic state tracks expected stops, current preview generation, player identity, and a single
playback-failure notice per attempt, independently of the existing crossfade state. Theme/view switches,
superseded starts, launch transitions, disposal, and cancellation do not become unexpected-playback reports.
Actual exceptions from stopping or releasing resources are still diagnostic failures, including at shutdown.
`LibVlcVideoSurface` reports native format/allocation and frame-listener failures; `VideoSurfaceControl`
reports bitmap/render failures through its LibVLC surface. The originating component is retained in the report.

Native setup validates dimensions before conversion or allocation: width and height must be positive and
at most 16,384 pixels, and tightly packed BGRA data must fit the 256 MiB per-frame budget. Byte arithmetic
uses unsigned 64-bit intermediates. Invalid dimensions, a null format pointer, and allocation failure return
0, with zero pitch/lines and no published frame; managed setup exceptions never cross the native callback.
Success returns one allocated picture buffer. Pixel-plane pointers are aligned to 32 bytes, while the
original allocation is retained for freeing. The tightly packed row layout is unchanged; padded pitches
and line counts are recommendations rather than requirements of the
[LibVLC 3 callback contract](https://videolan.videolan.me/vlc-3.0/group__libvlc__media__player.html).
Disposal and format setup check surface lifetime under the same lock. Normal native cleanup frees the
buffer without disposing the reusable surface. Bitmap sizing takes a width/height snapshot under that lock
so a concurrent format change cannot combine dimensions from different frames; renderer byte arithmetic
is checked as well. Native callback pointers are still trusted inputs from VLC;
arbitrary invalid non-null pointers or native decoder/driver crashes cannot be recovered by managed logging.

Each player slot owns its assigned managed `Media` wrapper. VLC retains its own native reference when
the wrapper is assigned. Playback changes release the tracked wrapper after stopping and detaching the
media on the player-owning thread. This removes both the pending list and the extra retaining
`MediaPlayer.Media` getter. Replay retains the current wrapper. The secondary channel can also keep its
prepared media for resume. `Stopped` does not own cleanup.

Closing first invalidates delayed starts, fades and frame notifications on the UI thread. The VM hands
player and media ownership to one awaitable worker task. Stop, detach, player disposal and release of
the application's wrapper are attempted independently. Surfaces are released after native input has
quiesced. The AppImage stop/start workaround still recreates the target preview player. Delayed
stops recheck the preview generation on the UI thread, and queued loop requests verify player identity
and playback generation before touching VLC.
The former lifetime check outside the buffer lock also allowed a format callback already waiting for that
lock to allocate after disposal; a coordinated callback/dispose regression test confirms the corrected
ordering without real playback. Native error events carry no media-generation ID: guards reject known stale
generations and replaced players, but attributing an event emitted only after reuse of the same player still
depends on VLC's event ordering. No such late-error misattribution has been reproduced.

Winetricks result categories, diagnostic codes, and cancellation behavior are described under
[Winetricks results and diagnostics](#winetricks-results-and-diagnostics).

Future callers should first perform their own business error handling, then report a stable code,
appropriate severity, component, understandable message, and useful non-secret operation/correlation data:

```csharp
errorService.Report(new ErrorReport(
    "Component.OperationFailed",
    ErrorSeverity.Error,
    nameof(MyService),
    "The requested operation could not be completed.",
    exception,
    CorrelationId: operationId));
```

UI orchestrators may supply `notifyUser` when user feedback is needed and own any duplicate-notification
policy. Business services can report without UI dependencies. Reporting does not consume an exception or
change the caller's return/throw/recovery policy; no additional services are migrated automatically.

## Path and portability contract
- persisted file paths are expected to be DataRoot-relative when possible
- with portable launch paths enabled, every emulator, node, and item save normalizes known single-path
  environment overrides inside DataRoot; item working-directory and XDG paths follow the same rule
- path resolution for general runtime assets/documents uses `AppPaths.ResolveDataPathInsideRootOrEmpty`;
  runtime themes use the stricter `ThemePathResolver` boundary described below
- escaping `DataRoot` is intentionally blocked (`TryResolveDataPathInsideRoot`)
- generic Linux filesystem identity and node asset-directory operations are case-sensitive
- this boundary is central for portable use and for avoiding accidental absolute-path drift
- provider-specific Windows metadata may use a case-insensitive, segment-by-segment fallback only after
  containment in the selected install root has been established
- GOG and Epic `Store.InstallPath` values inside DataRoot are stored DataRoot-relative when portable paths are
  enabled; the shared resolver also supports legacy and intentionally external absolute paths
- Wine/Proton prefix paths are resolved centrally against `LibraryRoot`; relative and absolute inputs are
  canonicalized before launcher, GOG, or Winetricks operations consume them
- destructive store operations have an additional ownership boundary: GOG install directories must not
  be dangerous roots, must not traverse symbolic links, and must contain a matching
  `.retromind-install.json` marker before recursive deletion
- the explicit legacy GOG linking workflow may establish that marker for an unmarked offline installation
  only when its `goggame-<id>.info` matches the selected owned game, the item's launch file is contained in
  that directory, and no other item references the same install root; linking itself preserves item assets
  and metadata
- GOG and Epic uninstall may remove a separate prefix under `Library/Prefixes` when its V2 compatibility
  root has an owner marker for the item and an independent library reference check clears the target.
  The owner marker is published with a newly provisioned V2 prefix. Existing V2, legacy, and external
  prefixes retain their paths and layout. A missing or unverified game directory blocks uninstall and
  preserves install metadata. Store tree deletions check mount boundaries, including bind mounts, and
  verify the directory identity before mutation. The desktop captures effective launch and reference
  inputs on the UI thread and checks the filesystem in a worker using the current library revision.
- moving an item between nodes stages its referenced assets and rolls back the staged files and collection
  assignment if publication fails. Desktop item and category relocations use hard links where supported and
  fall back to copies. A failed or interrupted save can leave an extra path. A linked source and destination
  share in-place changes made by an external program until the source is released. An incomplete filesystem
  rollback retains conflicting or sole remaining files and surfaces their locations
- media-editor and node-settings artwork changes remain detached until Save. Media-editor imports and
  renamed files are copied first. Original paths stay in place during the library write. Cleanup runs only
  after the current library snapshot is confirmed and checks the complete live tree for remaining item and
  category references. Failed or superseded saves can leave unreferenced originals for the library health check.

### Asset import and editor transactions

`FileManagementService` receives the singleton `IErrorService` through DI. Single imports and
`PrepareAssetTransactionAsync` share a local copy routine: create a unique `.retromind-asset-<guid>.tmp`
file with `CreateNew` in the destination directory, copy and flush all bytes, close both streams, then
publish with `File.Move(..., overwrite: false)`. An existing destination, including one created during the
copy, is preserved and the import fails. Only a temporary file actually created by that attempt is cleaned
up in `finally`, including partial-copy and publication failures. Temporary names do not match the asset
scanner's naming convention. Existing counters, title/ID and Manual/Music display prefixes, DataRoot-relative
references, single-import null results, and editor exception handling remain unchanged.
Renaming uses the existing best-effort image-cache invalidation helper so cache/render initialization failures
cannot prevent the underlying filesystem rename.

All mutation destinations use `AppPaths.TryResolveDataPathForMutation`; staging, publication, rollback, and
cleanup revalidate containment and symbolic-link/reparse-point components. Selected source files may remain
external and are read only, as before. These are managed path checks, not descriptor-relative filesystem
operations: a concurrent external replacement of path components between validation and IO remains a race.

`PreparedAssetTransaction` retains its quarantine-until-commit contract for callers supplying immediate
deletions. The media editor uses it to stage new copies and keeps original files in place until the
library save completes. Rollback removes imports before
restoring originals, never overwrites a conflicting original path, and removes only successful steps from
its pending work. If a step fails, `Rollback()` reports and throws an aggregate exception, keeps the transaction
unfinished and its remaining quarantine intact, and permits a later explicit `Rollback()` retry. `Commit()`
is rejected after rollback has started, preventing recursive cleanup from destroying recovery files.
`Dispose()` attempts rollback only if none was attempted yet; after a failed explicit/disposal rollback it
neither silently retries nor emits a duplicate report. Successfully completed steps are not repeated on retry.
Commit and successful rollback remain complete even if final quarantine-directory cleanup fails.

Diagnostic codes are `FileManagement.AssetImportFailed` and `FileManagement.AssetRollbackFailed` (`Error`),
`FileManagement.AssetRenameFailed` (`Warning`), and `FileManagement.AssetCleanupFailed` (`Diagnostic`). Reports
include the operation, asset type (or `Multiple` for a mixed transaction), relevant source/target or quarantine
paths, and the exception, using central redaction. There are no notification callbacks or new dialogs. The
failure is reported where handled; wrapper exceptions and `Dispose()` do not report it again, and failures
inside diagnostic output cannot affect file cleanup or the caller's result.

Recovery limits: filesystem permissions or device failures can also prevent temporary-file cleanup; the
remaining path is diagnosed. Quarantine remaining after a failed preparation or after application exit must
be recovered manually; there is no persistent transaction journal or automatic startup recovery. Atomic
publication does not promise recovery from power loss, and transactions remain single-owner objects rather
than a cross-process locking protocol. General item-move staging and rollback are unchanged.

### Category asset rename/move and recovery

Both desktop category drop paths use `MainWindowViewModel.TryMoveNodeAsync`.
[NodeMovePlanner](../ViewModels/NodeMovePlanner.cs) validates the tree and the actual source and
target instances, resolves parents and name collisions, and computes the insertion index after removal.
A drop at the current sibling position leaves the tree and selection untouched. Dropping inside a
matching category gives that category priority over a matching child. The view model asks about a
merge first, then a parent change, then an existing asset folder if the filesystem check requires it.
After confirmation it resolves the plan again, rejects a changed assignment and uses current indices
and paths. The view model owns publication, selection, expansion, recovery and saving.

`NodeAssetFolderHelper` returns an explicit `NodeAssetOperationResult`. `UpdateAssetPathsRecursive` no longer
silently discards traversal failures: it validates the complete subtree and prepares all path changes before
changing references. The traversal rejects cycles, shared node references, missing nodes and depth greater
than 256. Both category callers also validate their library roots before using recursive path/parent helpers;
move confirmations are followed by renewed validation before file work. Changed collections/names/references
are checked against the prepared snapshot before paths are published. Moves also validate the projected
destination depth, so an otherwise valid source and destination cannot create an excessively deep tree.

The two UI callers use `MoveAndUpdateAssetPaths`, keeping the existing move plan and unique staging directory
while extending its compensation boundary through path publication and the category rename/assignment itself.
The plan covers descendants even when the top category has no asset folders. It retains existing filename
reservation/renumbering and portable `DataRoot`-relative references. Prepared updates include node/item assets
and active selections; unrelated prefixes/active choices are preserved. UI collection/merge snapshots restore
the known source changes if category publication fails, without discarding unexpected concurrent entries.

Failure behavior is explicit:

- Validation/preparation failure aborts before moving files or publishing paths.
- File-stage/commit failure uses the existing reverse staging/commit rollback. Publication and restoration use
  non-overwriting `File.Move`; competing source/target files are preserved. Mutation, rollback and cleanup keep
  the existing root-containment and symbolic-link checks, including validation of individual source files.
  Attempted staging/commit steps and confirmed returns are tracked separately. A move that throws can already
  have changed the filesystem: an existing original path alone never confirms restoration. An unconfirmed
  commit target is retained for manual inspection, even if the original path is vacant. If staging still holds
  the confirmed original, that file is restored without touching the uncertain target. Such ambiguous cases
  conservatively set `RollbackComplete=false`; recovery mappings include surviving candidate locations, not
  a guarantee that each candidate belongs to this operation. A restoration that throws after moving likewise
  records its surviving source location without claiming a confirmed rollback.
- A path or category publication failure restores attempted metadata changes and rolls the files back. A path
  changed to an unexpected third value is preserved and marked for manual recovery rather than overwritten.
- If restoration cannot finish, `Success=false`, `RollbackComplete=false`, recovery file mappings, and
  `MetadataRecoveryRequired` describe what remains. Best effort writes
  `Library/.retromind_asset_move_staging/<operation-id>/recovery.json` with relative original/retained file
  mappings and before/after/current reference values. This is recovery evidence, not a startup replay journal.
  Recovery directories are never recursively deleted. A failed manifest write is itself diagnosed; remaining
  files and the explicit incomplete result are still preserved.
- Cleanup removes only empty directories and runs after successful publication using the prepared old-folder
  list, so merged/cleared nodes do not hide descendant cleanup work. Cleanup failure alone keeps `Success=true`.

`NodeSettingsViewModel` receives the existing `IErrorService` explicitly from the main-window caller; the main
window already owns it. Neither helpers nor operation results hold a global static error service. The service-
layer `NodeAssetDiagnostics` formatter receives the instance as an argument and reports at the handling caller:
`NodeAssets.TraversalFailed`, `NodeAssets.MoveFailed`, and `NodeAssets.PathUpdateFailed` are `Error`;
`NodeAssets.RollbackIncomplete` is a separate `Critical` report; grouped `NodeAssets.CleanupFailed` is
`Diagnostic`. Reports from one result share a correlation ID, include operation/node ID, fixed phase/reason,
relative source/target/staging prefixes, counts and a bounded recovery preview/manifest location. Raw exception
messages/stacks, credentials and absolute data-root paths are excluded. Main failures are reported once;
rollback/cleanup reports describe separate failed recovery steps. Output failures cannot change the result.
There are no notification callbacks or new modal dialogs.

Rename keeps the existing error text; incomplete recovery appends a nonmodal recovery location and prevents
another Save in that editor instance. Its prepared editor-import transaction is completed without deleting
imports when category recovery is incomplete: imported files may be the only remaining copies at recovery
locations. Such edits/references may remain in memory and require inspection. Ordinary complete rollbacks
still restore the original asset list and undo pending editor imports. A main-window category move returns
`false` on asset/metadata failure and exposes the last operation result for diagnostics. Both category drag/drop
paths inspect this result: incomplete rollback displays a persistent, wrapped, nonmodal recovery notice with
the `DataRoot`-relative manifest path, or staging location when manifest creation fails. Presentation does not
report the failure again. Each move clears its previous operation result; ordinary rejection and cancelled
confirmation create no new recovery notice and preserve any earlier unresolved notice. Notices are not proof
that manual recovery has completed and are not persisted across application restarts. Reordering within a
parent uses the debounced library save. A later `SaveData()` failure after a successful category operation still
returns `false` while retaining the correct filesystem/model move and dirty state for a save retry; persistence
owns its existing notice, without a duplicate node-asset failure report.

Recovery limits: successful rollback can leave empty target directories. Incomplete rollback can retain files
in staging or the destination, competing files at original paths, and partially restored references/category
assignments. These are flagged and documented by the manifest/central diagnostics, with no automatic repair,
destructive cleanup or persisted global operation block. Manual recovery must be resolved before further
category operations, including after reopening/restarting. Manifest writing can also fail on a damaged or
unwritable filesystem. Managed path checks and compensation do not provide cross-process file-identity locks,
power-loss/crash recovery, or an atomic transaction with library persistence; a process crash during movement
can leave staging files without a recovery manifest. The library format is unchanged.

## Theme subsystem
Themes are external runtime XAML loaded through `ThemeLoader`:
- resolves theme files against portable `ThemesRoot` and theme assets against their individual theme directory;
  rooted asset paths, traversal outside these roots, and symbolic-link/reparse-point components are rejected
- limits each runtime AXAML document to 1 MiB before parsing
- parses theme XAML at runtime and applies theme base path per view instance
- caches XAML text with LRU to reduce repeated file IO/parse overhead
- exposes theme metadata, visual tuning, selection effects, typography, video options, attract-mode options, etc. via `ThemeProperties` attached properties
- optionally derives a cached two-color accent palette from the active artwork; analysis is debounced during navigation and only themes that opt in through `DynamicAccentEnabled` receive host-updated colors
- user-visible runtime-theme text is exposed through localized `ThemeStrings` resource properties

Runtime AXAML is a trusted extension boundary rather than a sandboxed data format. Avalonia may resolve public
.NET types from loaded assemblies and invoke their constructors while materializing a theme. Retromind currently
ships all available themes itself and has no external theme distributor; if external themes are introduced, they
must be treated like executable extensions and obtained only from trusted sources unless the format is replaced
or constrained by a separately audited allowlist model.

### Portable theme sync/update at startup
`AppPaths.EnsurePortableThemes()` implements best-effort shipped-theme sync:
- first-time copy of missing top-level themes
- manifest-based update gate via `.retromind-theme.json`
- validated staging and same-filesystem directory swaps keep the active theme intact until a complete replacement is ready;
  an interrupted swap restores its backup before the next synchronization attempt
- manifest recovery when file is missing/corrupt but theme content still matches shipped version
- restoration of missing theme directories (any directory containing `theme.axaml`)
- local theme modifications are preserved (no forced overwrite when hashes differ)

## Image loading and cache

Desktop media and search views share `MediaItemContextMenu` and its view-owned controller.
The menu actions remain in one XAML definition. Each view creates its menu only on the first item
context request and reuses that tree. An explicit scope supplies the current item, command owner and
optional library node, preserving live store-state bindings across the popup boundary. Closing clears
the scope and its temporary target/selection/layout subscriptions. Recycling, hiding the target row,
changing selection or entering multi-select closes the item menu. The list owns the popup, so a cached
popup does not retain a removed tile as its placement target. The library's separate area menu remains
independent. Commands and application workflows stay in the existing view models and services.

`AsyncImageHelper` owns asynchronous bitmap loading, downsampling, cancellation, and its shared LRU cache.
Cache entries are reference-counted while controls display them. The cache has hard limits of 200 entries
and 128 MiB of decoded pixel storage (width × height × 4 bytes). Both limits include pinned entries. LRU
eviction only disposes unused entries; when pinned entries prevent admission, the result remains uncached
and is released after its final consumer. The byte budget excludes object overhead, GPU resources, codec
working memory and uncached live images; it is not a total process-memory limit.
Desktop views use a small bounded parallel decode lane
so the visible grid can populate promptly, while the BigMode host opts its complete visual subtree into a
separate serial lane that keeps rapidly superseded carousel artwork from competing for CPU time.

Cacheable visible loads and local preloads share an in-flight operation by the existing source/DecodeWidth
key. Each consumer owns an independent disposable lease, including when cache admission fails. A shared
result pins its cache entry until its final consumer releases it. Invalidating a source marks both retained
entries and matching in-flight operations; a pre-invalidation decode cannot repopulate the cache or satisfy
new requests. Existing consumers can finish using their bitmap. Native decodes already in progress finish
before a replacement for the same key starts. Completed/abandoned operations leave the in-flight table.
`DisableCache=True` continues to use independently owned, uncached bitmaps.

`CrossfadeImage` cancels superseded load-delay timers and unfinished internal image requests immediately,
while preserving decoded outgoing images and existing fade timings. Detach invalidates pending generations;
reattach resumes loading. Image completions are applied through the control's owning dispatcher.
Once the effective opacity transitions settle, only the current generation may hide the outgoing image.
Clear waits for both animated opacities to reach zero; a superseding selection invalidates its cleanup.
The existing two A/B image leases remain bounded until replacement, explicit clear or detach. Releasing
an uncached outgoing image at every completed fade was measured separately and rejected because returning
to the previous title required decoding again and delayed artwork readiness. Cache and preload ownership
are unchanged. Wall time alone does not prove a transition completed.

Video controls subscribe to frames only while attached. Captured surface generations reject
notifications and queued copies from replaced or detached surfaces. A newly allocated bitmap is not
drawn until a frame copy succeeds, including after output-size changes. Frame coalescing and copying
otherwise retain the existing pipeline; native playback ownership and stop barriers remain in the
view model's established VLC cleanup path. Additional presentation playback-epoch state was measured
separately and is not adopted after failing its PSS acceptance comparison.
Video bitmap storage retains the original bounded slot lifetime: at most one compatible BGRA8888/Premul
bitmap per existing A/B slot, plus the independent background control. Stop, fade-out or temporary hiding
alone do not evict reusable storage. Output-size changes, surface replacement and detach dispose the old
bitmap. Full BigMode removal detaches these controls. There is no global pool or additional retention timer.
The UI owns copy/replacement/disposal; Avalonia's recorded drawing commands retain their own platform-bitmap
references until rendering finishes. Native VLC callback-buffer ownership and the AppImage audio workaround
remain unchanged. Never-attached controls do not subscribe to frames or allocate presentation pixels.

HTTP image loads have a 32 MiB encoded-body limit. A larger `Content-Length` is rejected before reading;
missing or misleading headers cannot bypass the streaming counter. A pooled 64 KiB buffer reads at most
one byte beyond the limit, and that byte is never appended to the bounded `MemoryStream`. Downloads use the
shared operation's cancellation token for cacheable requests, or the image-switch token for uncached
requests. Canceling one cacheable consumer only cancels its wait; the shared operation is canceled once
its last waiter leaves. Responses/network streams are disposed before decode, and download buffers
are disposed on success, failure and cancellation. HTTP download concurrency across different keys remains
unrestricted by this helper. Desktop decoding remains limited to four operations and BigMode decoding to one.

Before pixel decoding, the already available SkiaSharp `SKCodec.Info` API inspects the source dimensions
through a non-owning managed-stream wrapper. Both source and requested output must have positive dimensions,
at most 16,384 pixels per side, and at most 32 Mi pixels (33,554,432 pixels) in total. Target-height arithmetic
uses `long`, including for extreme aspect ratios/upscaling. The existing Avalonia `DecodeToWidth` path remains
unchanged after validation. The metadata probe is inside the corresponding decode gate, applies to HTTP,
local loading and local preloading, and does not request pixels or enumerate animation frames.
See [SKCodec.Info](https://learn.microsoft.com/en-us/dotnet/api/skiasharp.skcodec.info) and the pinned
[Avalonia decoder](https://github.com/AvaloniaUI/Avalonia/blob/12.1.4/src/Skia/Avalonia.Skia/ImmutableBitmap.cs).

The attached-property helper resolves the existing singleton `IErrorService` from application DI, as it already
does for `HttpClient`; it creates no second logger. `Image.DownloadTooLarge` and `Image.DimensionsExceeded`
are warnings; other load/decode failures use `Image.LoadFailed` (`Diagnostic`). Expected caller cancellation and
missing local files remain silent. Reports contain fixed messages, operation, failure type, numeric limits and
a SHA-256 source identifier, never the source URL, query parameters, local path, or raw exception text/stack.
The same source/code is reported at most once per five minutes while retained in a separate, FIFO-bounded
256-key suppression table. Eviction can allow another report; this does not cache failures or prevent retries.
No notification callback is supplied, and diagnostic failures cannot escape image loading. Failed loads leave
the existing placeholder/`IsLoaded` behavior intact. LRU keys, reference counts, invalidation and bitmap ownership
are unchanged.

Limits: these are per-image limits rather than a total process-memory budget. Concurrent downloads and
completed HTTP buffers waiting for a decode gate can accumulate across requests. Temporary managed-array
growth, native encoded copies, codec metadata/intermediate pixel buffers, cached and displayed bitmaps also
consume memory. The LRU bounds decoded pixels by count and bytes, but does not account for these other allocations.
Local encoded file size is not capped.
Header inspection/native decoding is not a sandbox and cannot be interrupted once
inside the codec; cancellation is checked before/after native work. Concurrent external changes to a local file
are not locked out across the probe/decode boundary. Very slow HTTP bodies remain pending until completion,
failure or cancellation; no new streaming timeout or global memory-budget framework is introduced.

## BigMode architecture
BigMode is an overlay workflow with clear host/VM split:

### Host (`BigModeHostView`)
- theme root attachment/swapping (`SetThemeContent`)
- shared, theme-independent Home presentation for every opted-in root theme
- shared video control attachment to theme-defined slots
- `BigModeThemeSwitcher` coordinates root-theme replacement on the UI thread using the application's
  existing path resolver. Theme ownership is published before incoming selection/list notifications;
  the host gates the outgoing library presentation while VLC stops and the existing render pass completes.
  Only the latest pending request may install/reveal a theme; closing disposes the switcher and invalidates
  pending requests. Navigation within the same theme does not gate the view or interrupt playback
- theme-independent system menu presentation, including the live controller-binding overview and application-exit confirmation
- shared control hints resolve the active assignments and overlay context. Theme roots can opt into rendering
  their own shortcuts, while the host reserves a footer for library fallbacks and Home uses its own footer
- system-host mode with per-system subtheme loading (`Themes/System/<id>/theme.axaml`)
- each subtheme instance receives a fixed `SystemPreviewNode`, keeping the outgoing
  theme's node-specific bindings stable throughout the crossfade
- subtheme cache with LRU
- shipped system themes currently include Default, C64, Amiga, PC, SNES, PS1, PS2, GBA, Mega Drive, and MAME variants
- theme guardrails/tuning for list behavior and selection visuals
- global cursor idle hide/show behavior (mouse-only)

### ViewModel (`BigModeViewModel`)
- one `BigModeNavigationSession` for location, mixed entries, selection, history and persisted restore;
  category/item properties are presentation projections
- receives semantic controller actions from `GamepadService`; action-button assignments and the two-button
  tracked-session stop gesture live in `AppSettings.ControllerBindings`, while D-pad/left-stick navigation stays fixed
- routes BigMode key events through semantic actions backed by `AppSettings.KeyboardBindings`; bindings are stored as
  readable Avalonia key names, use safe defaults for missing/invalid values, and intentionally exclude modifier chords
- page-navigation actions jump bounded chunks in library lists and the achievement grid, while Home reuses its
  native page model where available; library controller holds progressively increase the jump size and stop at
  list edges, while fresh page presses retain the established boundary-then-wrap behavior
- owns system-menu state and selection; application shutdown is requested through an event so the main window retains
  its normal final-save and close-failure workflow
- the virtual library root uses `AppSettings.RootBigModeThemePath`; its selected top-level node remains
  preview content only, so the root theme is never inherited into that node
- new settings default to Navigator at the library root and new categories select Default; saved root and
  category assignments remain intact
- every real library node resolves only its own `ThemePath`; missing or invalid values use Navigator (or the
  Default theme if Navigator is unavailable) and never inherit a normal or System Host theme from a parent
  node. `SystemPreviewThemeId` follows the same local
  rule and independently falls back to its Default system subtheme
- node-aware artwork resolution and fallback overrides (logo/marquee etc.)
- wallpaper-aware screenshot fallback for themes that must avoid decoding two full-screen backgrounds for one selection
- supplies the current selection and source category to a session-local `BigModePreviewPathResolver`
  and passes its effective path to the `BigModePreviewCoordinator`. The coordinator owns playback
  transitions, start validity, presentation, main audio handoff and video overlay visibility. The VM
  schedules evaluations, executes player actions and projects the results onto the theme bindings
- owns both main players, media references, scheduling, bezels and the separate background
  channel. The VM reports video failures to `IErrorService`. Native frame allocation and callback safety
  remain in `LibVlcVideoSurface`, and bitmap presentation remains in `VideoSurfaceControl`. Error reporting
  never performs playback recovery or changes crossfade generations
- attract mode (theme-driven idle navigation)
- selection processing validates existing item/category indices against the current source and selected
  object before falling back to a linear lookup; counters and carousel helpers reuse valid indices
- circular carousel windows retain overlapping item containers during one-step navigation instead of rebuilding every card
- circular and wheel windows are activated by reading their existing collection or wheel-selection-index
  properties, so unused windows are not built. Usage resets on root theme replacement; the next binding
  read repopulates the same collection instance. Existing theme bindings need no new metadata
- root themes can opt into a non-persisted Home dashboard through `ThemeProperties.SupportsHome`; the user-facing
  `AppSettings.EnableBigModeHomeScreen` switch must also be enabled. Its recent,
  favorite, and library shortcuts retain their real source nodes for inherited artwork and launch behavior.
  The Library row uses a temporary instance of the same navigation session, without mutating the tree
  or the regular library cursor.
  Y/Triangle or the keyboard Home key toggles Home against an untouched library navigation snapshot, while direct
  BigMode startup opens Home and an explicit desktop item selection keeps the established library start position
  when startup position restoration is enabled. Disabling it starts at the virtual library root. The saved
  BigMode bookmark is retained for re-enabling, while desktop selection continues to synchronize on exit.
- mirrors final BigMode selection back into core app settings on exit

The desktop owns the shared controller service. Each BigMode session subscribes for its own lifetime,
owns its timers and playback resources, and uses the attached host's render notification to start previews.
`DesktopBigModeSession` keeps the closing presentation reserved until `DisposeAsync` has awaited
`VideoTeardown`. It then detaches the host and restores the desktop windows and selection.
`BigModeSessionIntegrationTests` exercises this path through `EnterBigModeCommand` in an isolated
portable profile. Its internal output substitute controls player calls and frame delivery through the
real surfaces. Native decoding, audio output and compositor behavior require separate desktop checks.

### Mixed-library navigation (Stages A and B)

`Services/BigMode/` owns the UI-independent navigation contract. Production BigMode uses exactly one
`BigModeNavigationSession` as its library cursor. The old navigation/title/path stacks and the exclusive
category-versus-item navigation branches have been removed. Media activation still requests the existing
application launch path; no launcher, emulator, wrapper, or portable asset-path semantics changed.

- `BigModeNavigationEntry` is a typed `(Kind, Id)` reference to an actual node or media item. Media entries
  retain their indexed `SourceNode`; node entries retain their actual parent. Read-only presentation getters
  use the live model and existing asset resolver. Only bound/realized rows subscribe to model/owner property
  changes; removing the last listener releases those subscriptions. No synthetic library objects are used.
- `BigModeVisibilityPolicy` owns protection and visibility rules. Empty nodes remain visible. Otherwise
  visible direct media or visible descendants keep a node visible. Protected items cannot be selected,
  revealed or activated while the filter is enabled.
- `BigModeLibrarySnapshot` indexes ownership, identity, visibility and subtree media counts iteratively in
  O(nodes + items). IDs must be unique within each kind; a node and item can share a string ID. Cycles/repeated
  nodes are rejected. Snapshots are rebuilt only at explicit edit/filter boundaries, never per selection.
- `BigModeNavigationFrame` owns a read-only list of visible direct child nodes followed by direct media,
  preserving each original order, plus a typed selection and validated index. A dictionary resolves stale
  index hints. Selection changes retain the frame/list; unchanged refreshes retain the list as well.
- `BigModeNavigationSession` owns frames, per-location selection memory, wrap selection, activation, Back,
  direct open/reveal, capture/restore and refresh. Node activation opens that real node; media activation
  returns a request containing the real media/owner. Back stays at the virtual root and leaves Home open.
  The explicit exit action bypasses history. Restore validates every parent-child edge and recovers the deepest valid visible prefix. Refresh
  preserves surviving keys and truncates invalid history after removals/moves/identity edits.
- `BigModeLibraryObserver` observes collections, collection replacements, identities and protection. The VM
  coalesces edits on the UI dispatcher and calls Refresh/Rebind once; input flushes pending edits before
  selecting/activating. Subscriptions are rebound after edits and removed on disposal. Model name/artwork
  notifications update presentation without topology rebuilds. `MediaNode.Id`, `Children` and `Items` now
  notify replacement/identity changes; their serialized property names, types and tree structure are unchanged.
- `BigModeNavigationPersistence` maps the session bookmark to versioned `AppSettings.BigModeNavigation` and
  migrates legacy path/selected-ID/mode settings. Selection retains its kind, ID and index hint. Legacy fields
  are mirrored for compatibility. Desktop selection records intent in the existing desktop IDs and, when
  position restoration is active, invalidates the old bookmark without tree traversal. Session entry resolves
  actual ownership through the index. When enabled, startup validation uses the same restore contract,
  so a mixed frame's direct media selection remains valid. Startup and exit-sync
  selection notifications do not overwrite the bookmark. Final state mirrors
  the real selected media owner (or selected node) back to desktop settings.

`BigModeViewModel.Library` adapts this contract to bindings. `NavigationEntries`, `SelectedEntry` and
`SelectedEntryIndex` are the canonical presentation interface. `CurrentCategories`, `Items`, `SelectedCategory`,
`SelectedItem` and their indices are projections for existing details/carousels. `IsGameListActive` describes
selected-entry presentation, not a separate navigation location. Legacy selection setters route into the
session; list-reset nulls cannot erase a valid canonical selection. Projection lists change only when the
frame's entry list changes; ordinary selection updates neither library membership nor topology. Carousel
windows remain demand-driven and preserve Phase 1 recycling; `WheelEntries` extends that mechanism to both
entry kinds without activating the old category/media windows.

Context boundaries:

- `CurrentNode` is the opened library node (`null` at virtual root).
- `ThemeContextNode` is its theme owner; marking entries within that frame does not change it. The application
  still resolves the owner's local theme, never its parent's theme. Home temporarily presents the root context.
- `SelectedCategory` is the selected child node; `SelectedItem` is the selected media, never both.
- Media artwork/video use the actual source owner. Node previews use the selected node; System subtheme
  instances retain their fixed `SystemPreviewNode` throughout outgoing transitions.

`ThemeProperties.NavigationPresentation` declares presentation capabilities, not navigation rules:

| Presentation | Shipped themes | Navigation surface |
| --- | --- | --- |
| `MixedEntries` | Default, Prism, Cinematic, HorizontalRow, ArchiveAtlas, Navigator | One mixed virtualized list using existing row/card layouts |
| `MixedEntries` | Wheel | Mixed bounded/repeating wheel using the existing WheelPanel |
| `MediaItemsOnly` | Arcade, LivingRoom | Existing media scenes plus a host-owned structural browser on node/mixed levels |
| `NodeBrowser` | System | Mixed browser; fixed system presentation for nodes and host media preview for media |
| `LegacySeparate` (default) | Existing external themes without metadata | Existing projections plus host structural access |

The host browser uses the same entries/cursor and works with Home disabled. It introduces no portal/fake
node. All visible library entries therefore remain reachable regardless of the selected theme. System Host
never clears or overwrites navigation projections to impose a visual mode. Its ten presentations (Default,
Amiga, C64, GBA, MAME, MegaDrive, PC, PS1, PS2, SNES) contain no separate navigation logic.

Home's library row uses a temporary session with identical visibility/entry/activation rules, indexed subtree
counts and mixed direct media cards. Favorites/recent shortcuts retain actual owners. Entering Home captures
the complete normal-library bookmark; leaving restores it. Topology/filter edits refresh both views. Attract
Mode uses precomputed direct-media positions, never opens nodes or starts media, and invalidates delayed
work on user selection, location changes, edits, filter changes, overlays and theme replacement.

Core tests retain deep-tree and complete root-driven reachability checks. Integration tests exercise the
production VM adapter and actual runtime theme XAML on the managed Avalonia dispatcher without native
VLC/SDL. They cover mixed projections, input/pages, Home, Attract cancellation, persistence, observation,
theme capabilities, System Host media previews and large-frame collection/window stability. Visual fades,
real playback/gamepad input and AppImage behavior require manual Linux verification.

### Controller input and lifecycle

`GamepadService` keeps the left-stick X/Y edge states and D-pad direction bits separately for each SDL
controller instance ID (`Which` on input/removal events). The existing inclusive center zone of
`-15000..15000` and 10 ms polling delay are unchanged. A direction is active when any stick or D-pad source
on any controller holds it. The unchanged `OnDirectionStateChanged(direction, pressed)` event reports only
aggregate transitions: one press for the first source and one release for the last source. Unchanged axis
positions and duplicate D-pad events produce no additional direction events. Direct axis reversals release
the old direction before pressing the new one. Opposing directions can remain active independently; BigMode
keeps its existing most-recent-direction repeat policy rather than introducing conflict arbitration.

Device removal drops that instance's direction, trigger and session-stop states and releases only directions
that no remaining source holds. `StopMonitoring()` clears all input state, rejects late UI input, and releases
all published directions. Both UI disable and re-enable reset source state; disabled navigation events are
not retained/replayed. Only fresh SDL motion/button events after activation can start a new direction hold.
`MainWindow` continues to route window activation through `SetGamepadUiInputEnabled`.

The input-state lock also protects trigger edges, session-stop holds, focus generations and the notification
queue. A single synchronous drainer invokes callbacks in order outside that lock, so subscribers can change
focus or request a stop, including from another thread, without waiting on the state lock. Focus/stop changes
invalidate queued old-generation presses/actions. Releases are delivered only for directions whose press was
published. An already executing callback finishes before its queued releases; input-state changes do not wait
for that subscriber. Subscriber exceptions are contained at the event-output boundary so the queue can continue.
Semantic page edges use the same queue and lifecycle rules as directions. Their sources retain the mapped
action at press time, aggregate across controller instances and release on button/trigger release, device
removal, focus reset or monitoring stop. BigMode subscribes only to `OnPageStateChanged`; the retained
`OnPreviousPage`/`OnNextPage` one-shot events cannot cause a second BigMode action. The existing binding
priority remains authoritative, including trigger assignments. No bindings or configuration switches change.

The polling loop owns native handle cleanup and its token disposal in `finally`, including on unexpected loop
exit. Ordinary stops await this cleanup when no callback is in flight; callback-overlapping stops cancel and
leave final cleanup to the loop to avoid joining a task that is waiting for that callback. A requested restart
waits for the previous loop and is invalidated by a later stop. BigMode always posts controller callbacks at
the same dispatcher input priority, even when a lifecycle release originates on the UI thread, so a release
cannot overtake an already queued polling-thread press and leave repeat navigation active.

Button capture, configurable action mapping, per-controller trigger edge detection and the background
two-button session-stop gesture remain in place. Session-stop timing still uses the monotonic system clock,
requires both configured buttons on the same controller for two seconds, emits once per hold, and rearms after
a release. Focus transitions, removal and stop clear those holds. Internal event processing and an injectable
`TimeProvider` allow deterministic tests without SDL hardware; a separate dispatcher test checks UI ordering.
Actual physical-controller hotplugging and desktop focus behavior still need a manual Linux check.

BigMode ends interrupted navigation through `EndNavigationScroll`: menu/Home/achievement transitions,
launch/close and input loss clear the repeat owner, keyboard holds and preview suspension together.
Direction callbacks carry a VM input generation so already queued presses cannot restart an interrupted
hold. Repeat timing remains 350 ms initially and 80 ms thereafter. The most recent direction or page press
owns this single timer; switching owners resets the monotonic hold timestamp and initial delay. Releasing
an older input does not stop the newer one, and releasing the owner never reactivates a still-held older
input. Keyboard holds are tracked separately so one source cannot resume the preview
while another is still scrolling. Window deactivation resets both sources through the main window model.
The main window forwards actual activation/deactivation to `NotifyWindowFocusChanged`, separately from
ordinary context/input loss. A real window-focus boundary clears pressed/blocked keyboard state because
KeyUp may have occurred in another application; key-downs while inactive are consumed. Repeated activation
notifications do not clear the hold protection of an open overlay. Reactivation synchronizes only keyboard
state, preserving fresh controller presses already accepted by the input bridge. Ordinary overlay changes still consume
held keys until KeyUp. No old navigation repeat is replayed when the window regains focus.

**Main preview lifetime**

The UI thread delivers selection, scroll, permission, playback result, first frame, fade, timeout and
shutdown events to the coordinator. It has no dispatcher, clock, file access or player references.
It distinguishes the requested path from the surface and path actually presented. A render request
carries an immutable `PreviewStart` with its generation, path, target slot and previous slot. Returning
from `Play()` successfully marks the slot as playing and allows immediate audio handoff.
A matching first frame advances the display
revision once and chooses an immediate cut or a deferred stop after the theme fade. If the first frame
takes too long, the 900 ms timeout from the request retires the previous player and still allows
the incoming frame.

The VM prepares the incoming player at volume 0. Once playback succeeds, the coordinator directs
the VM to silence the previous main player before raising the new one to 100. The previous player
can keep supplying frames. A failed start leaves the previous volume alone. Returning before the
first frame stops the incoming player and restores the retained player's volume on successful
resume. Scrolling across different paths can pause playback until release. A shared path keeps its
player, volume and frame revision. The first accepted frame reapplies the volume. A handoff
also schedules an early retry after 12 ms for audio streams still opening at Play. The AppImage
keeps its 100 ms retry even on a fresh start. Both retries require the current, playing start
and its still unclaimed frame registration when the dispatcher runs them.

`IsVideoVisible` tracks frame presentation. The host binds the shared video control to
`IsVideoOverlayVisible` so it can be present while a frame is pending or fading out. A queued
hide runs after 250 ms only for the same stop generation in the open session. A failed start
without a remaining player or loss of both surfaces releases the overlay and clears
`MainVideoHasContent` so themes can show artwork.

The VM arms a single first-frame registration under the playback diagnostics lock before calling
`Play()`. A native callback claims it once and queues the captured start for UI processing. The
coordinator checks the session's current start by identity, generation, phase and surface. The same
identity protects render, fade and timeout work when a slot is reused. A fresh LibVLC `FrameReady`
callback carries no start identifier. Disarming before stop protects queued work. A callback arriving
after rearming the same surface cannot by itself identify the producer.

The VM takes its own media reference once. For the main players, `VlcPlayerCleanup` treats a successful
synchronous stop or media detach as sufficient to reuse the surface. If neither succeeds, the coordinator
excludes that slot for the rest of the session, including preview resets and forced player replacement.
With one usable surface a transition requires stopping that player first and skips the crossfade. With
neither available, main previews stay off until the next session. The background channel is independent.

Session shutdown invalidates pending work and hands the players and surfaces to asynchronous VM teardown.
Final player disposal can also end access to the buffer. Removing event handlers cannot. Cleanup errors
are reported separately from buffer safety. If stop, media detach and player disposal all fail, the
buffer stays with VLC's format cleanup. A failed final retirement during forced replacement is never
retried on a potentially partially disposed player. Reopening creates new players and surfaces.

Beginning a scroll cancels pending preview debounce work. A shared node fallback keeps its position
during render wait, between play and first frame, and after presentation. A changed path pauses the
presented player and cancels an unpresented start. Releasing the last input resumes a matching player.
Returning directly to the presented path before debounce restores the unpaused frame's visibility
without another start or revision. Once a different start is pending, direct theme selection cancels
that start and restores visibility after a successful resume. A missing player or failed
resume clears the main preview before a debounced retry. Achievement, Home and launch transitions
retain their existing stop and restart boundaries.

Main preview file selection belongs to `BigModePreviewPathResolver`. A category shows its own video
regardless of its fallback switch. Media try the assigned video, a supported local launch video, then
a same-name video beside an existing local launch file in `VideoExtensionOrder`. Only then can the
source category supply its video if fallback is enabled. Assigned assets stay inside the data root.
Home uses the entry's source node. Search results start resolving only on navigation to the result.

The resolver shares the result (including absence) for the current item, source node and selection
kind. Navigation invalidates that snapshot. Only successful assigned or neighboring item paths and
successful category paths survive across selections, keyed separately by ID. Neither a launch video
nor a category fallback enters the item cache. As before, a miss clears the corresponding dictionary
if it already exceeds 10,000 items or 2,000 categories. Changing library levels clears item paths.
Observed edits invalidate the affected owner even when it is off screen. A structural or queued
presentation refresh can clear both dictionaries. Explicit invalidation also clears the coordinator's
target and optionally stops playback. A new session starts with empty caches.

The fast path may still use a previous hit after an external file change. Scroll release and the
playback timer recheck the selected sources synchronously in priority order, including cached hits.
There is no background polling. After playback settles, a file-only change needs another evaluation
or explicit invalidation. Replacing bytes at the same path does not force a running player to reload.
The coordinator still compares effective paths with `FileSystemPathIdentity` and can restore a hidden
frame if a recheck returns to the presented video.

Circular-logo preloads have a cancelable lookahead lifetime. New consumers join overlapping shared image
operations before the preceding batch is canceled, preserving visible consumers and overlapping lookahead.
Leaving the presentation, changing theme, input/context interruption and disposal cancel obsolete batches.
Cancellation can prevent queued decodes but cannot interrupt a native decode already in progress; shared
image leases and the existing image cache count/byte budgets remain authoritative.

### Library controller acceleration (Stage 2)

`Helpers/BigModeScrollProfile` centralizes timing and the two step profiles. The VM uses
`TimeProvider.GetTimestamp/GetElapsedTime` (injectable for tests); wall-clock changes and missed timer
ticks neither accelerate the clock nor cause catch-up navigation. Durations start with the processed
press, including the initial delay. Only the final target goes through `BigModeNavigationSession.TrySelect`,
so skipped categories/media do not publish selections, resolve previews or start preloads. Repeat ticks
do not play navigation sounds. The initial direction/page press retains its existing sound behavior.

| Held since press | Direction step |
| --- | --- |
| < 1 second | 1 |
| 1–< 2 seconds | 2 |
| 2–< 3 seconds | 5 |
| 3–< 5 seconds | 10 |
| 5–< 8 seconds | 20 |
| >= 8 seconds | 40 |

| Held since press | Page step |
| --- | --- |
| < 2 seconds | 10 |
| 2–< 3 seconds | 20 |
| 3–< 5 seconds | 30 |
| 5–< 7 seconds | 40 |
| >= 7 seconds | 50 |

Direction steps are additionally capped at `max(1, visibleCount / 10)` (integer division). Lists below
20 entries therefore keep one-entry directional repeats. Repeated pages retain a ten-entry minimum
profile, with acceleration capped at `max(10, visibleCount / 10)`. Both profiles clamp each repeated target
to the current first/last visible entry and stay there until a new press or the list changes. Fresh
direction presses still wrap by one; fresh pages still jump ten and reach the edge before wrapping on
a subsequent press. Empty lists perform no selection; one-entry lists remain stable.

Pending collection/protection edits are flushed before computing a repeated target. Refresh/filter changes
reset acceleration against the current visible list, without increasing timer frequency. Changing the
opened node consumes the hold through `EndNavigationScroll` after applying the final incoming selection
and before building its preloads, so a paused preview is resumed or restarted against the correct target.
Selecting a category within the same mixed frame does not consume the hold. Menu/Home/achievement
transitions, focus/input loss, launch and close share that cleanup.
Page holds suspend/resume previews exactly like direction holds, including shared fallback preservation
and the failed-resume recovery path. A late tick without an owner leaves independent keyboard holds intact.

Acceleration and page repeats apply only to the library. Home and achievements retain their existing
directional repeat steps and one-shot page behavior; the system menu retains its one-shot navigation.
No theme metadata, XAML, cache budgets, input assignments or visible settings are added.

### Alphabet navigation and modal input (Stage 4)

The shared `BigModeHostView` owns a compact seven-column alphabet grid above every library theme. Its
896-unit panel scales down with a `Viewbox` on smaller screens; it uses the system menu's opaque dark
surface, blue selection and dimmed disabled cells, with no animation, title preview or counts. Themes
need no new metadata, bindings or controller logic. Alphabet navigation is library-only; the system menu
disables its entry on Home. It is also available through the configurable `Alphabet` action in the
existing Controls settings and layout overview. Both controller and keyboard defaults are unassigned.

`BigModeAlphabetIndex` builds 37 cells in one pass over the current frame's **visible** entries, retaining
only the first target index/key per group. It never sorts the frame, visits descendants or reads assets.
Media keys reuse `MediaSortHelper.GetPrimarySortKey` (SortTitle before Title, the same locale-aware
leading-article rule); category keys use their names, matching their existing name/manual ordering.
Repeated and non-contiguous groups always jump to the first occurrence in the actual visible order,
including in mixed and non-alphabetical lists. Accents and umlauts fold into A–Z, with ß→S, Æ→A,
Œ/Ø→O, Ł→L, Ð/Đ→D and Þ→T. Unicode numbers share `0–9`; empty, punctuation and symbol prefixes share
`#`. Greek, Cyrillic, Han, kana, Hangul, Arabic, Hebrew and Devanagari each have one compact group;
other Unicode letters remain reachable through `…`. This is grouping, not transliteration or searching.

Horizontal movement wraps through available cells in display order. Vertical movement skips empty
rows and chooses the closest available column in the next row (leftmost on ties), wrapping at grid
edges. The current entry's effective group is preselected. Empty lists show a disabled grid and can be
canceled. Grid input only changes the overlay's selection. Confirm flushes pending edits, rebuilds if
needed and validates the target via the existing key/index selection API; only that target is selected.
A removed group cannot silently turn a confirm into a jump to another group.

One index is cached for the current frame. Entry-list replacement, observed Name/Title/SortTitle changes
and article-rule changes invalidate it; open, navigation and confirm also check the current culture/rule.
Updates are coalesced on the UI dispatcher. Topology/protection edits retain the existing explicit
snapshot refresh boundary, so parental filtering is authoritative. Ordinary grid movement neither
rescans the frame nor traverses the library. Input cleanup precedes target publication, preserving
the target's new preload batch. Cancel changes no library selection; preview debounce resumes normally,
retaining the same fallback path/player and the Stage 1 failed-resume recovery behavior.

`BigModeInputContext` names Library, Home, Achievements, Alphabet, Search and SystemMenu without introducing
an overlay framework. SystemMenu has priority and dismisses Search/Alphabet; Alphabet is opened only in the
library (including from SystemMenu), and existing achievements must be closed first. Direction, page,
select, back and exit routing share this ownership and the existing navigation input generation.
Opening/closing contexts consume the current holds through `EndNavigationScroll`: repeat owners stop,
pending SDL UI actions are invalidated while their held sources remain consumed until release, and
held keyboard keys are blocked until key-up. SDL action buttons now publish once per physical hold;
direction/page aggregation, source thresholds and stop-session behavior remain unchanged. All queued
controller actions, including the main window's global exit route, capture the VM generation/session.
Alphabet consumes unmapped keyboard input too, preventing underlying list type-ahead or shortcuts.

New controller `Unassigned = -1` preserves every previous numeric button value. Keyboard storage uses
an explicit `Unassigned` marker, keeping legacy missing/invalid/`None` fallback behavior intact. The
existing capture/conflict-swap/save/reset workflow handles the optional action; swapping an occupied
binding into an unassigned row explicitly unassigns the displaced action instead of restoring its default.

Alphabet direction holds use the existing 350/80 ms repeat timer with one cell per tick. After navigating,
the press handler rechecks input generation and Alphabet ownership before arming repeat: a dirty-library
flush can remove the open category and close the grid. Such an old press cannot start library repeat.
Library acceleration profiles remain unchanged. Page, launch, Home and achievement actions cannot leak into
the library from the grid. Focus/input loss and controller removal end holds without choosing a target;
BigMode teardown closes the overlay. Attract Mode and its delayed work are suppressed while Alphabet
is open, and closing starts a fresh idle interval. Search extends this shared context as described below.

## Search architecture
Global search uses a dedicated `SearchAreaViewModel`:
- debounced, cancelable background evaluation
- scope selection by node IDs
- parental-filter-aware visibility
- row grouping for large virtualized result grids
- search text and favorites are shared with the node view through `DesktopContentSession`; status and year remain
  local to the views that expose them
- saved search terms persist their associated favorites-only state as part of the saved filter behavior
- structured query matching includes `played:true` and `played:false` (alias: `started`); play evidence is
  defined centrally by `MediaPlayStateHelper` as a launch count, recorded play time, or last-played timestamp
- store-aware query fields expose normalized GOG, Steam, and Epic identities through `store:`, while
  `gogupdate:true` and its `has:gogupdate` shorthand match GOG items with either a main-game or DLC update
  without exposing internal `Store.*` custom fields in the filter builder
- media completeness queries use the existing `has:` / `missing:` syntax for every supported item asset type;
  presence is based on stored asset references and deliberately avoids filesystem access during filtering

Search evaluation is shared through `Services/Search` (Stage 5):

- `LibrarySearchQuery` freezes the request's matcher and favorite, status and year filters. The existing
  `SearchQueryMatcher` remains the only parser and matching engine; its value adapter also accepts immutable
  `MediaSearchDocument` rows. Node-view live matching retains the same semantics.
- `LibrarySearchSnapshot.Capture` runs on the model-owning/UI thread, once after the desktop's unchanged
  250 ms debounce. Null scope means the entire forest; selected category IDs include descendants, and an
  empty scope means no categories. Each row carries frozen item/owner IDs and opaque live references for
  UI use. Workers never inspect the referenced models. Natural-sort keys and culture are frozen as well.
- Search values use read-only columns; only fields required by the query/filters are copied. Tags and asset
  references use flat values and per-row offsets to avoid per-item collection allocations. Query-specific
  snapshots reject evaluation with another query object. A full snapshot can explicitly be requested by
  omitting the query. Neither form is a persistent index or a cache retained between requests.
- Store search captures the raw provider field, launcher arguments and flat immutable file references
  (kind, path, index), plus the portable root context. Primary-file selection, ordinary relative-path
  resolution and fallback recognition run in the worker through `StoreProviderBadgeHelper`. Its live and
  frozen overloads share provider normalization and Steam/Heroic matching. Lexical root containment and
  host path casing match the existing portable path contract; no media files are probed. The frozen
  resolver never reads the current environment, working directory or live `MediaItem`. Windows paths
  that are rooted but not fully qualified freeze their process-dependent resolution during capture.
- `LibrarySearchEvaluator` provides synchronous and cancelable asynchronous evaluation with the existing
  ID deduplication and natural display ordering. It owns no query, results, cancellation source, selection,
  UI counters or subscriptions. Independent consumers may evaluate concurrently without canceling each other.
  An optional match callback over frozen values lets the desktop compute its own subtree counters, retaining
  counting before ID deduplication and starting counter paths at the selected scope root.
- `LibrarySearchChangeObserver` watches observable structure, search-relevant item values, tags and asset
  paths for one consumer. Structural subscriptions are reconciled after debounce and before capture. The
  desktop immediately increments its revision and replaces/cancels its request on changes. Publication on
  the UI thread requires the same request, revision, uncanceled token and a live view model; disposal also
  cancels and detaches subscriptions. Each request disposes its own cancellation source after completion.
- The snapshot applies item protection and accepts a consumer-specific effective node-visibility policy
  that excludes whole subtrees. Desktop preserves its existing protected-item rule and scope-dialog tree
  visibility. BigMode must supply its effective policy and use its own request/revision and selection state;
  it must not invoke the desktop counter callback. Lock changes require a new capture. Search hits are not
  launch authorization: revalidate current visibility/existence at reveal or launch, as before. Frozen item
  IDs can feed `BigModeNavigationSession.TryReveal`, and owner IDs identify the actual category.

The model-owning thread must serialize edits and capture. Ordinary observable metadata changes and explicit
editor `RefreshResults` calls invalidate requests. In-place mutations of non-observable dictionaries/file
lists or asset types must use the existing explicit editor refresh; observing these silent writes would
require changing model contracts. Result rows, bulk selection, selected item, counters and scroll requests
remain in `SearchAreaViewModel`; BigMode owns an independent temporary context.

### BigMode search and on-screen keyboard

`BigModeSearchViewModel` owns query, captured category scope, results, stable selected item ID, debounce,
cancellation and revision for one open overlay. It attaches `LibrarySearchChangeObserver` lazily before the
first nonempty capture and fully detaches it on close. Library/protection changes immediately clear unsafe
rows and invalidate in-flight publications before the next debounced capture. Node-name changes also refresh
category breadcrumbs. Completed request tasks are released so their async frames cannot retain snapshots.
Closing releases results and keyboard keys; normal BigMode retains no additional search observer.

`BigModeViewModel.Search` coordinates this context with the existing navigation session and regular
`PlayCurrent` path. Confirm shows a result using `TryReveal`; Details starts it. Both revalidate current
object identity, actual owner, visibility and protection, including after leaving Home asynchronously.
A separate result-activation generation rejects a request overtaken by newer navigation, selection,
context changes or input loss, even when the final context is Library again. Home row selection bindings
also invalidate pending actions, so pointer selection is covered before the library cursor is restored. Controller presses invalidate
at receipt, before dispatch, so a higher-priority Home continuation cannot overtake already received input;
old queued callbacks still obey the existing navigation-generation guard. Capture follows the synchronous
start of the activation's own Home transition. While Home is still active, a newer intent also invalidates
that exact owned Home-transition generation, preventing an obsolete exit from restoring the library.
Compare-exchange ownership ensures neither cleanup nor cancellation can affect a subsequent transition.
Home restores its saved cursor while still active and does not invalidate its own transition; later library
cursor changes do. Releasing confirmation is not a new
intent. Final visibility/identity checks and the regular launch path remain authoritative.
Search rows contain frozen display text, type geometry and an opaque item identity; they never trigger
artwork or video requests and changing the search selection never moves the library cursor. Scope defaults
to the entire library; optional category scope includes descendants of the category captured at opening.

`BigModeSearchView` lives in `BigModeHostView`, independent of theme contracts. Two columns show a localized
10×5 keyboard and a virtualized result list with a five-row viewport, scrollbar and range label. View code
only manages native focus, pointer gestures and scroll offsets. Query editing remains in the view model;
physical keyboard text/caret/selection use the native TextBox. Printable bindings and editing keys belong
to that TextBox while focused, preventing global actions while typing. Enter/Tab moves to results regardless
of the configured Select binding; other focus regions retain semantic bindings. Search scope, symbol layer
and case toggles accept only the first keyboard KeyDown of a hold. Navigation, backspace and native text
editing remain repeatable; tracking runs once when delegating from native text to semantic routing.

The existing shared input priority is System menu > Search > Alphabet > Achievements > Home > Library.
Opening/closing or changing search focus consumes held inputs and discards queued SDL actions through the
existing navigation generation. One existing repeat timer handles directions or repeated PreviousPage
(backspace); NextPage switches scope once, Home switches keyboard/results and Details switches keyboard
layers outside results. The Search binding is optional and defaults to explicitly unassigned in both
existing binding settings. Native typing, default library bindings and acceleration profiles are unchanged.
Attract navigation and pending preview transitions pause during search; an already playing preview continues.
Actual library/protection edits stop obsolete preview video/audio while search defers new playback; an
identical shared fallback continues across those edits.
Cancel resumes the normal preview path; confirming a result changes only the final library target.

Observation remains per active consumer. Neither `LibraryChangeTracker.DirtyVersion` nor the coalesced
`BigModeNavigationSession.LibraryVersion` covers all searchable metadata. No shared observer service, index
or persistent search cache is introduced. Silent in-place non-observable model mutations still require the
existing explicit editor refresh, as on desktop; UI model edits and snapshot capture must remain serialized.

Reproduce BigMode synthetic phase measurements with
`DOTNET_TieredCompilation=0 RETROMIND_SEARCH_BENCHMARK=1 dotnet test tests/Retromind.Tests/Retromind.Tests.csproj -c Release --filter FullyQualifiedName~BigModeSearchPerformanceTests --logger "console;verbosity=detailed"`.
The 5,000/10,000/50,000-item fixtures measure UI snapshot capture, worker evaluation, production result
publication, allocations and observer attach/dispose separately. They also verify burst debounce and
collectibility of closed contexts, rows and snapshots while the source library stays alive. They exclude
native SDL/VLC and rendered controls; cold observer attachment and broad-result publication remain relevant
UI-thread costs for practical acceptance on large libraries.

Search parity, scope/owner, protection, concurrent-worker and stale-publication regressions live in the search
service and search-view-model tests. Reproduce the synthetic 10,000/50,000-item Release measurements with
`DOTNET_TieredCompilation=0 RETROMIND_SEARCH_BENCHMARK=1 dotnet test tests/Retromind.Tests/Retromind.Tests.csproj -c Release --filter FullyQualifiedName~LibrarySearchPerformanceTests --logger "console;verbosity=detailed"`.
They report capture/evaluation time and allocations separately, compare the former per-category UI-handoff
pipeline, and exercise cancellation. Pipeline measurements exclude the unchanged debounce, result rendering
and desktop counter application; observer attachment/disposal is measured separately. These in-memory
fixtures are not an end-to-end UI or slow-drive benchmark, and absolute timing is hardware/GC dependent.
Consistency has a measurable upfront cost: the Stage 5 comparison improved broad 50,000-item title searches
but still showed slower selective metadata queries and higher allocations than the previous live-model
pipeline. Query-specific columns, flat nested values and reused observer delegates reduce this cost;
they do not establish performance neutrality. Include capture, observer setup and UI responsiveness in
practical acceptance tests before treating the performance requirement as satisfied.

The search-scope dialog uses `SearchScopeNode` tri-state selection: a parent is checked only when all children
are checked, unchecked only when all are unchecked, and indeterminate for every other combination, including
indeterminate children. Restoration computes descendants before their parent; an explicitly selected category
selects its entire subtree. Recursive select/clear synchronizes descendants even when the parent value already
matches. Clicking an indeterminate checkbox still clears its subtree. Selected IDs retain the existing compact
representation (a checked ancestor covers descendants); category-name filtering changes visibility only.

`SearchAreaViewModel` receives the existing `IErrorService` from the main window and creates the scope dialog.
The dialog builds a separate wrapper tree iteratively, rejects missing nodes, cycles/shared node references
and depths above 256, and publishes it only after the entire forest is built and initialized. Invalid hierarchies
or unexpected build failures produce one `SearchScope.BuildFailed` (`Error`) report with a fixed reason and
exception type, without category names, raw exceptions or notification callbacks. The existing dialog shows an
inline error, disables Apply and tree commands, and retains the original selected IDs; cancellation remains
available. Ordinary checked/unchecked/indeterminate states produce no diagnostics. This is dialog-local
validation, not library repair or a global search-tree guard. Once built, the wrapper structure is a snapshot;
concurrent library hierarchy edits are not mirrored into an open scope dialog.

## Library statistics
`LibraryStatisticsViewModel` calculates statistics on demand from the existing media tree; there is no
separate statistics database or persisted aggregate state.

- scope defaults to the entire visible library and can be changed to any selectable category including its
  descendants; categories are identified by their full tree path
- protected items remain part of every aggregate and ranking while parental filtering is active, but direct
  navigation from protected ranking entries is disabled until the lock is opened
- summary values cover item count, total play time, launches, favorites, and play status
- rankings show the ten most-played and ten most-recently played items and can navigate back to the real item
- distributions group the ten largest values by category, platform, genre, release year, or status
- clickable summary cards reuse the normal filters rather than maintaining a second filtering implementation;
  category scope stays in `MediaAreaViewModel`, while library-wide results use `SearchAreaViewModel`
- “In progress” and “Never started” combine the normal `Incomplete` status with `played:true` or
  `played:false`, using the same `MediaPlayStateHelper` definition as the displayed counts
- the media editor exposes launch count, total play time, and last-played time in a collapsed statistics
  section. Changes remain staged until the editor is saved; resetting all three values removes the same play
  evidence used by statistics and `played:` searches

## Library health check

`LibraryHealthService` performs a read-only, cancelable comparison of the loaded library tree with
the filesystem. It reports missing or invalid asset references, missing launch files, duplicate identities or
asset references, and unreferenced files in the immediate managed asset folders of existing nodes.
The packaging matcher is shared with reconciliation. Ambiguous filenames and conflicting file types have
their own findings. For a locked library, protected candidates still participate in matching while their
identities and protected-only references are omitted from the report.

The orphan scan deliberately does not recurse indiscriminately through `Library/`: game installations, Wine/Proton
prefixes, GOG staging data, themes, caches, and backups are outside its scope. Shared asset paths remain live as long
as at least one node or item references them. The settings **Data** tab opens the report dialog; scanning and copying
the report never mutates JSON or deletes files.

The report window owns its three adjustable widths through `LibraryHealthViewModel`. The table
header and virtualized rows use the same widths and share horizontal scrolling. The active filter
publishes a single result list. Rescans and filters keep the current widths until the window closes.
The selected finding supplies the wrapped detail view and the report retains the original fields.

The same dialog checks the confirmed GOG offline installer archive independently of the library tree.
The check uses the archive manifest, package receipts and installer file metadata. It reports missing
or possibly changed installers and unrecorded candidates, including directories with no assignment.
Candidate findings respect the import assistant's file-level exclusions. Explicit installer bindings
and package receipts take precedence, and the same safety checks apply to excluded filenames.
The archive overview can start the same archive-only check on demand. The library health service shares
the latest attempt and the last complete check with the overview. Explicit local checks record observations
in the portable profile under `State/GogArchiveChecks`. The overview restores these observations
after confirming the archive marker and root continuity. Current managed set presence and concrete
local findings determine the product's local status independently of the last complete check.
Only previous scopes containing actual findings are revalidated for display. If such a scope has
changed, the existing scoped inventory check can evaluate it again using local metadata. A complete
registered set can be OK without a separate content check. Missing expected parts, concrete problems,
unavailable media and insufficient evidence retain distinct states. A previous successful full check's
timestamp is preserved independently. Cleanup, staging and publication still require their own current
operational checks. The overview uses the existing import and verification flows for candidate actions.
The local check makes no provider requests and hashes no installer files.
Successful archive operations reuse their completed content checks with observations of the final files.
They refresh local metadata in the affected product folders and preserve the date of the last complete check.
Unchanged findings and ignored-file evidence keep their original archive binding until independently
revalidated. An intentionally removed installer and unrelated non-installer files do not create a
product-wide historical warning. Replaced ignored files remain identifiable through their saved evidence.
See [archive status and filters](gog-provider.md#status-filters-and-local-check-results).

The archive overview can run an explicitly started offline integrity check for the selected installer
generation or the whole registered archive from the Manage menu. It compares current files with the
SHA-256 values and file metadata in current V6 receipts. A shared file path is hashed once and
compared against every receipt that lists it. The check uses handle-relative reads, validates the
confirmed medium during the run, and checks for changed archive metadata before reporting completion.
Short shared leases protect the metadata observations while independent downloads can keep working.
The check distinguishes matching SHA-256 values with changed file identities. After explicit confirmation,
it can update complete unshared sets using the observations from that check. The update rechecks their file
stamps under the archive lease and atomically writes each receipt. It preserves provider evidence and completed
removal history, and revokes copied original approvals before recording new file identities.
See the [GOG archive contracts and audit closeout](gog-provider.md#offline-installer-archive).

The same profile state retains completed provider observations by product and variant and content
observations by installer generation. A snapshot binds these observations to the confirmed archive
identity and the observed mount. Provider results also bind to the account fingerprint and the
relevant receipts. Successful archive comparisons remain valid while their identity is applicable.
The overview evaluates receipt-dependent diagnostics against the current assigned installer sets and
the relevant variant evidence. A previously missing receipt ceases to be a current finding when the
affected set has provider evidence or has been removed. Other unproven variants retain their findings.
Publication notifications identify the affected archive folders, allowing the existing scoped inventory
and local observation refresh to retain the remaining archive projection. Table rows, filters and details
use the resulting variant statuses, including the main game's own details when displayed as a DLC group.

`GogArchiveOverviewBuilder` projects captured GOG evidence into product and installer rows, families,
local findings, statuses, totals and languages. It can also prepare detached table rows. A partial
projection reuses unchanged product rows and retains the previous local findings. The inventory view
model captures archive and account inputs, chooses synchronous work or a worker for more than 1,000
manifest assignments plus account products, and checks cancellation and freshness before applying the
result. It owns filters, selection and the bound lists. The builder requires no archive or provider access.

The overview preserves the successful time and separately presents a later failed attempt and its
classified diagnostic. It does not request new provider
data or read installer contents to restore these results. The independently replaceable profile
documents contain display evidence only. Archive authorization, verification and recovery continue
using their own current handles, package receipts and approval documents.

## Import and metadata flow
- `ImportService`: recursive local file import with multi-disc grouping/labeling
- `ScrapedMetadataApplier` applies the field selection and existing-data policy shared by manual and bulk
  scraping.
- `ScrapedAssetImporter` downloads and imports the selected artwork, videos, and PDF manuals for both
  flows. The view model passes the import policy and handles dialogs, bulk outcomes, and persistence.
- `MultiDiscFileNameHelper`: shared recognition for separated `Disk`, `Disc`, `CD`, `Side`, `Part`, and
  `Scen` filename forms; `LauncherService` can consume generated playlists for grouped media
- game-system assignments use stable provider-neutral identifiers, are inherited from node to item, and remain
  separate from free-text platform metadata and emulator configuration
- `GameFileFingerprintService` calculates CRC32, MD5, and SHA-1 in one cancelable sequential file read for
  integrations such as ScreenScraper; these raw file checksums are intentionally not treated as the
  system-specific hash required by RetroAchievements
- ScreenScraper keeps its numeric platform IDs in a provider-specific catalog instead of leaking them into the
  provider-neutral game-system model. The initial manual query and bulk lookup first perform an exact ROM lookup
  for an existing primary file and a supported system. Editing the manual query searches by title with the selected
  filter. An unknown ROM also falls back to a title search with that filter. The manual filter allows an explicit
  all-systems search. For providers with a system filter, assigned systems with missing mappings or ambiguous
  groupings are skipped in bulk. Where providers supply platform IDs, bulk checks them against the provider catalog
  before scoring or importing any candidate, including ROM matches. Providers without a system filter and games
  without a system assignment use ordinary title search. Bulk title matching checks tagged beta, prototype and
  unlicensed releases before scoring. Query cleanup leaves library titles intact. A manual search may try at most two shorter
  phrases after a valid empty result. ScreenScraper bulk jobs process one item at a
  time, and requests from one ScreenScraper profile are additionally serialized so concurrent dialogs also respect
  a one-thread account. Provider responses for exhausted concurrency, daily-request, or daily-no-match allowances
  stop the current bulk job instead of issuing further requests that cannot succeed
- bulk scraping derives a per-item enrichment request from the configured import fields, existing-data policy, and
  already stored artwork. Providers with selective enrichment use it to avoid optional metadata or artwork calls
  whose results would not be applied; manual scraping still enriches the selected result completely so every value
  remains available for explicit selection
- ScreenScraper selects a front, original box image, spine and back by explicit role and prefers the same
  region and release when available. TheGamesDB accepts front/back only with the corresponding boxart side.
  IGDB requests logos only for a selected game, with the existing logo policy controlling bulk enrichment.
- `RetroAchievementsHashService` maps provider-neutral game-system identifiers to the console IDs from the
  pinned rcheevos version and generates official system-specific hashes through the bundled
  `libretromind-rhash.so`; compressed CHD disc images are decoded by the statically bundled libchdr adapter,
  without requiring `chdman` or a system libchdr installation. Unsupported systems fail explicitly instead
  of falling back to a raw MD5
- `RetroAchievementsGameCatalogService` resolves those hashes against the system game list from the Web API;
  the large public responses are indexed in memory and cached for seven days. When AppImage portable HOME is
  enabled, the cache lives below `Home/.cache/retromind/RetroAchievements`; otherwise it remains below
  `Cache/RetroAchievements` in `DataRoot`. Successfully saving a change to the portable-HOME setting merges
  the cache into its new location, switches all running RetroAchievements cache services to that location, and
  retains the newer file when both locations contain the same system catalog.
  Stale-cache fallback and a refresh backoff cover temporary outages, and API keys are never written to this cache
- `RetroAchievementsGameIdentificationService` composes secret lookup, rcheevos hashing, and catalog resolution
  into one operation; a successfully calculated hash without a catalog entry is represented as a normal no-match
  result rather than an exception
- the media editor can stage this identification without mutating the library; saving persists the game ID,
  console ID, system ID, hash, and provider title on `MediaItem`, while canceling or changing the staged game
  system/launch file discards the staged assignment
- GOG- and Epic-linked items expose their supported installation and maintenance actions in dedicated media-editor
  sections, including the stored installed version. These store operations reuse the MainWindow workflows and
  persist immediately; after success, the editor reloads only the affected launch configuration so staged metadata
  remains intact and cannot overwrite store-generated launch settings on a later save
- the media editor can assign storeless items to an owned GOG or Epic Games title and switch an item between those
  providers. A switch replaces only internal `Store.*` state and preserves launch settings, media, metadata, and
  user-defined fields. Retromind-managed installations must be uninstalled first so their owned game directory,
  prefix, and backend registration cannot become associated with the wrong provider. Legacy Heroic/Epic launch
  entries can receive a structured Epic identity without replacing their existing external launch configuration;
  users may then install a separately managed Legendary copy from the same editor
- GOG main-game updates and explicit reinstalls snapshot the DLCs installed through Retromind before running the
  offline installer, then reapply those installed DLCs with their current same-platform packages in the shared
  cancelable progress flow. Updates are always in-place and cannot request directory cleanup; explicit reinstalls
  retain the clean-install option and its ownership/path-safety confirmation. Cleanup affects the contents of the
  managed game folder but not a separate Wine/Proton prefix. Clean reinstalls may restore a user-selected subset
  of the previously installed DLCs, while updates and in-place reinstalls always reapply all of them because omitted
  payloads would otherwise remain on disk. Each successful DLC is persisted independently, while unavailable or
  failed DLCs keep the aggregate update indicator active; owned but uninstalled DLCs are never added implicitly
- a node action can run the same identification pipeline sequentially across that node and its descendants, while
  local-folder ROM imports invoke it automatically for their new items when the target node has an effective game
  system. Already identified or incomplete items are skipped, individual failures do not stop a batch, and
  cancellation retains completed matches. A batch reads the Web API key once and reuses it for every candidate
- `RetroAchievementsApiClient` uses the stable account ULID with the official game-info-and-user-progress
  endpoint to retrieve typed achievement definitions, casual/hardcore unlock timestamps, and summary progress;
  these user-specific responses are kept separate from the long-lived public game-catalog cache
- `RetroAchievementsProgressService` prefers that stable ULID over the mutable username, coalesces concurrent
  requests through a fixed set of synchronization gates, and keeps up to 128 recently used progress snapshots in
  memory with a five-minute freshness window. Every successful response is also written atomically
  below `RetroAchievements/Progress/<SHA-256 user>/game-<id>.json`; neither the API key nor the plain account
  identifier is persisted there. The cache follows portable-HOME migrations. Callers may force a refresh after
  gameplay; when a refresh encounters a temporary API failure, the last memory or disk snapshot is returned with
  its original timestamp and an explicit fallback flag
- `RetroAchievementsProgressViewModel` owns the cancelable selection-driven loading state for the desktop media
  details. Desktop selections are briefly debounced so rapidly skipped games do not start short-lived HTTP requests;
  explicit refreshes remain immediate. Identified games show achievement and hardcore summaries plus the ordered
  achievement definitions with points, description, casual/hardcore state, and unlock time. The view exposes an
  explicit refresh action and labels persisted fallback data when the service is temporarily unavailable. After a
  regular tracked game session, the still-selected game's progress is refreshed automatically; test launches and
  untracked launcher handoffs do not trigger that refresh. Badge paths are loaded lazily when the detailed
  achievement list is first expanded, use bounded concurrency, and are cancelled when the selected game changes;
  unavailable images leave the remaining achievement card intact. The detailed achievement-card list is collapsed
  by default, retains its state across refreshes of the same game, and collapses again when the selected game changes
  - The shared `IsVisible` presentation contract requires an enabled, eligible provider and a loaded snapshot
    with a positive achievement count. Prism, Default, desktop details and existing theme bindings therefore
    hide the entire section until achievements are known, including valid zero-achievement cached results.
    Eligibility remains separate so invisible sections still load, in-flight and empty results are reused,
    and explicit/session refreshes remain possible. A selection change clears old data before activating the
    new provider; late responses cannot make another game's section appear. Refreshing the same known set
    retains its display until a new result arrives. Load failures retain their diagnostic status; without a
    previously known set the panel stays hidden, while a failed refresh of known data keeps its existing status UI.
- BigMode owns a separate `RetroAchievementsProgressViewModel` so its selection cannot overwrite desktop detail
  state. Identified selections are debounced before loading, stale progress is cleared immediately, and Attract
  Mode never starts progress requests. Themes consume the compact summary through
  `BigModeViewModel.RetroAchievementsProgress`; the host view owns the theme-independent achievement browser and
  routes controller/keyboard input to it while it is open. Badge images stay lazy until either that browser or the
  desktop achievement list is opened. A tracked game session refreshes the active BigMode instance instead of
  duplicating the desktop refresh
- `RetroAchievementsBadgeService` downloads the official unlocked and locked achievement PNGs on demand, validates
  their size and PNG signature, and publishes them atomically below `RetroAchievements/Badges`. Concurrent requests
  share a bounded set of synchronization gates, failures do not affect progress data, and the persistent badge cache
  follows the existing portable-HOME cache migration
- Steam achievement progress uses the store App ID already persisted by Steam imports. The Steam API client combines
  the localized game schema with account-specific unlock state while keeping the personal Web API key in the request
  header. Locked hidden achievements are stripped of title, description, and artwork before they reach presentation
  or cache state; only their remaining count is exposed. A bounded one-hour memory cache with up to 512 recently
  used games coalesces browsing requests. Localized public achievement schemas are cached separately for 30 days,
  so routine progress refreshes normally require only the account-specific endpoint. Every successful response is
  also written atomically to an account-separated JSON cache, allowing a
  valid stale response to be shown after a restart when Steam is unavailable. Imported Steam games on Linux are
  tracked automatically by their exact App ID unless a manual watch process is configured; after the detected game
  processes exit, the still-selected game's progress is force-refreshed
- GOG achievement progress uses the structured store game ID and the Galaxy `user_id` from the current OAuth token
  to query GOG's gameplay API. The access token is sent only in the authorization header, response bodies are
  limited to 4 MiB while streaming, and locked hidden achievements have their title, description, and artwork
  removed before reaching presentation state. A bounded one-hour account-specific memory cache with up to 512
  recently used games coalesces browsing requests. Every successful response is also written atomically to an
  account-separated JSON cache,
  allowing a valid stale response to be shown after a restart when GOG is unavailable. The non-secret Galaxy
  `user_id` is retained through the existing secret-store boundary so the correct account cache can be selected
  before an online token refresh. Progress is force-refreshed after a tracked game session and remains available
  only while the experimental Galaxy integration is enabled
- Steam and GOG progress caches live below `Cache/StoreAchievements` or the matching portable-HOME cache root.
  Account directory names contain SHA-256 hashes rather than Steam or Galaxy IDs, cache documents contain no
  credentials or plain account IDs, and cache files follow the existing link-safe portable-HOME migration.
  Achievement artwork is fetched lazily when its list is opened, limited to 2 MiB, checked for a supported image
  signature, and atomically retained in provider-specific image directories. Image filenames contain SHA-256 URL
  hashes rather than remote URL text; failed artwork downloads never affect the cached progress data. Directly
  cached images update their last-use timestamp at most weekly and are removed after 180 days without use
- the existing achievement presentation model is shared by RetroAchievements, Steam, and GOG. Provider-neutral progress,
  list expansion, refresh, and BigMode navigation remain common, while RetroAchievements adds points and Hardcore
  state, Steam adds hidden-achievement state, and GOG adds rarity. Historical RetroAchievements property/type names
  remain available so third-party runtime themes do not break
- `StoreImportService`: Steam import via `steamapps` manifest scan (`appmanifest_*.acf`). Epic imports load the
  owned library through the native Legendary provider. New imports persist the provider-neutral identity fields
  `Store.ProviderId` and `Store.GameId` on the `MediaItem`
- `StoreProviderBadgeHelper` resolves GOG, Steam, and Epic cover labels from that structured identity. For
  Steam/Heroic items created before the fields existed, it falls back to their command and launch URI without
  mutating library data. `AppSettings.ShowStoreBadges` controls presentation only; moving an item between
  ordinary nodes retains its store identity
- Native store-provider integration under `Services/Stores/` resolves providers through a case-insensitive
  `StoreProviderRegistry`. Every provider exposes a stable ID, display name, and capability flags; account and
  owned-library contracts extend that common identity so multiple providers can coexist without ambiguous DI
  registrations. GOG currently supplies those contracts through `GogProvider`, while its installer-specific services
  remain separate. Store identity and management state belong to each `MediaItem`, never to the containing node
- `DesktopGogWorkflow` and `DesktopEpicWorkflow` own the desktop dialogs and provider-specific flows for
  sign-in, import, linking, install, updates, DLCs and uninstall. Epic also prepares authenticated
  launches and handles the managed uninstall that precedes library-item deletion. Both use the same
  desktop operation guard, persistence and selection callbacks. The main window owns command bindings,
  library selection after import, and the call to the launcher with the prepared arguments.
- `GogInstallerSelector` reads GOG product JSON in memory for installation and the owned DLC catalog.
  The language-independent platform list contains Linux and Windows once each when available.
  OS names match case-insensitively without trimming. A single nonblank downlink qualifies a group.
  With a language request the normalized exact match wins over `neutral`. Without one, `en` and
  `en-us` share first place. Ties keep provider order regardless of version. The selected JSON
  element belongs to the caller's document. The selector only needs `GogJsonValueReader` and
  the language normalization in `GogInstallerFingerprint` to read and rank groups.
- `GogInstallService` owns the document, authentication, HTTP and cancellation. It builds packages
  and DLC metadata, validates the selected parts, resolves links and checksums, and handles reuse
  of checked offers. A broken part fails package resolution without trying a lower-ranked group.
  Reuse still checks the language argument supplied to the resolver. Offer uniqueness and archive
  comparison consider the full variant list, including incomplete groups. These checks trim OS
  names. Choosing the entry file from downloaded files remains a separate step.
- For GOG base-game installs, reinstalls and updates, `GogInstallPreparation` derives the platform
  choices and dialog defaults from the operation, optional queue payload and existing prepared plan.
  The desktop workflow supplies the path and runner preferences, obtains online platforms only without
  a plan, and checks legacy archive availability only when the settings leave it undecided.
  After confirmation the workflow reads the current V2 scope and target again before resolving the
  saved path. Preparation checks these values against the plan and the chosen path, rejects a clean
  install with retained components, and applies the dialog's retention and DLC choices in library order.
  A repair without a payload still uses the queue's archive authorization. The workflow retains source
  access, mode and start checkpoints, installation and publication. Local archive orders, including
  standalone V3 DLCs, use `ExecuteLocalArchiveInstallAsync` separately.
- The desktop download workflow binds the central queue to library IDs, store workflows, settings,
  and the existing game-session guard. `DownloadManagerService` owns queue transitions, timing,
  cancellation and recovery. The download view displays snapshots and submits commands.
  The Download Manager checks installed games through their existing provider checkers. The Game archive
  has its own global and product-scoped GOG update action. It runs in the desktop download workflow,
  survives archive window closure, persists completed comparisons and adds confirmed variant replacements
  to the existing queue as they are found. Archive orders do not request installation.
  Exact, URL-free provider observations are shared with installed-game checks. The archived and installed
  revisions are evaluated independently. The profile's archive check store preserves the date and identity
  of the last successful observation when later requests fail, and re-evaluates it against the current
  receipts after publication and predecessor retirement. Successful offer observations do not expire
  solely with age. Local metadata and content checks remain independent.
  Explicit archive checks classify each product's outcome independently from its variant updates and
  accepted queue jobs. A missing provider-verified receipt is a local comparison limitation and
  does not trigger a product request solely for that product. Request-stage and HTTP-status diagnostics
  are stored in the existing offer observation without response bodies or signed links.
  The archive checksum reader accepts correctly named GOG XML documents served as binary/octet-stream
  under the same bounded checksum-document size as the ordinary installer resolver. It retains the
  declared-length, distinct-link, response-header and XML parser guards. The catalog size is a
  discovery hint; the exact size and whole-file MD5 in the checksum document establish provider identity.
  Structured checksum diagnostics retain field and byte-count information without storing a response body.
  Identical repeated catalog parts with a valid file identity are normalized before offer comparison,
  adoption and download preparation. Conflicting entries still invalidate the offer. An explicitly
  selected manual download with an unambiguous HTTPS source and missing provider checksum evidence
  can publish a locally checked receipt. Local SHA-256 evidence remains distinct from provider
  verification and supplies neither a successful provider observation nor automatic cleanup authority.
  A subsequent explicit provider verification can establish independent provider evidence in place.
  An archived update can become a manually installable managed queue entry with the same queue identity
  after all sources required by the existing installed family have been confirmed. The prepared plan
  pins those sources and uses the existing offline installation and recovery workflow.
  The installer picker, update search, and managed game downloads use the same publication lifecycle.
  New queue entries identify this policy with `PublicationBased`. An explicit variant update pins
  its observed predecessor, and an implicit download requires an unambiguous active variant tip.
  The product, parent, platform, language, installer group, provider digests and ordered version
  evidence must agree. Rollbacks, identical bytes and ambiguous relationships retain both packages.
  Known settled generation links keep intentionally retained older versions distinct from the active tip.
  An independently queued download can reuse the exact package already published by the game update,
  even after the original pinned predecessor has been retired.
  A [V6 managed receipt](#archive-and-queue-formats) records origin, directory layout, package, payload
  and generation identities, and when and how the files were verified.
  [GogArchiveReceiptValidator](../Services/Stores/Gog/GogArchiveReceiptValidator.cs) checks the recorded
  evidence, publication layout and removal state against the expected archive ID, assignment path and
  receipt filename. It shares assignment and path rules with the store through `GogArchiveStructure`.
  The manifest store reads and decodes JSON, classifies errors, verifies the live archive under the
  appropriate lease and controls publication, cleanup authorization and recovery. A structurally valid
  receipt alone grants no permission to remove files. Provider evidence records GOG
  checksums alongside local file sizes, SHA-256 digests and filesystem observations. Locally checked
  downloads and historical V1 payloads use restricted evidence. An omitted or null mode means unknown.
  A recorded numeric zero means mode `0000`. Unknown modes remain unknown on restore and require
  content verification when the recorded observations are insufficient for automatic cleanup.
  The pending receipt captures the exact predecessor's generation, package and payload identities in
  one `Replacement` record. The link can exist without cleanup permission. When authorized, it also
  records the current cleanup consent and operation ID, and the imported-installer consent where
  applicable. The successor must be durably published before the operation can run. Installation
  outcomes and library entries are independent of this authorization.
  The V2 manifest can require a checksummed suppression document. Revoked, consumed and held decisions
  persist by product and installer path. A missing required or invalid suppression document blocks
  automatic cleanup. Backup captures these decisions, and restore merges the keys into the live set.
  Restored receipts retain their verification evidence and any removal history without reactivating cleanup.
  [GogArchiveCleanupPreviewBuilder](../Services/Stores/Gog/GogArchiveCleanupPreviewBuilder.cs) derives
  candidates, protection reasons and reclaimable bytes from one archive snapshot, the effective settings,
  suppression decisions and observed rollbacks. A partial inventory refresh reuses local presence
  observations and recomputes these decisions across the merged archive. The store supplies observations,
  measures elapsed time and rechecks authorization under the lease. Automatic cleanup uses the receipts
  reconciled during recovery and the rollback observations already collected for that run.
  Manual deletion of an assigned GOG installer uses a selection-specific local removal plan,
  including installers without a package receipt. The inventory shares a reference index across
  selections. The plan records the current file and parent identities, mount evidence, exact
  membership and actual queue usage without opening installer contents. Earlier file evidence
  describes differences in the confirmation. The current selection supplies the manual authority.
  An incomplete selection lists its missing parts; a wholly absent selection on the confirmed
  medium can retire its metadata. The shared archive root has its own confirmed directory and
  volume identity. For older marker-only GOG configurations, an available recorded source
  directory identity still guards against a copied archive marker. No lease
  spans the confirmation dialog. After confirmation the store reserves queue access, acquires the
  archive lease without waiting and recomputes the exact scope. Shared files stay in place.
  The provider-neutral removal executor pins each exclusive object, moves all parts into a private
  directory on the same filesystem and verifies the entire set before the first unlink. The GOG
  store journals each intent and result in a temporary manifest schema. Ordinary readers reject it.
  The inventory can resume after fresh confirmation or finish an already proven metadata-only step.
  A lost unlink result permits returning surviving files while keeping the registration for review.
  For an unregistered installer the journal stores its exact manifest assignment and confirmed
  file observations. It does not create an installer receipt. The final manifest retires exclusive
  bindings and the temporary journal. The inventory refreshes
  affected owner directories. Automatic cleanup uses the same physical executor after establishing the
  complete replacement and predecessor identities. A matching complete provider verification stamp
  on the confirmed medium reuses its recorded digests. Historical incomplete stamps require a
  full content check before the executor pins the current entries. The replacement's receipt directory
  is synchronized under the archive lease before deletion, including after interrupted publication.
  The existing GOG part journal holds the temporary
  workspace progress until the metadata commit. Restart reconciles both names and held identity
  evidence using the common recovery comparison. Revoked or uncertain operations can return proven
  surviving files without renewing their deletion authority. An explicit retry of a known generation requires
  a recorded completion and confirmed absence before reporting success. The scheduler reserves the selected
  queue source under the archive lease without waiting. The current automatic path uses the same usage checks
  as manual removal, including external local sources. Real pending staging and installation consumers retain
  installer on disk. A direct replacement remains protected while it supplies evidence for an eligible
  earlier removal. The existing scheduler retries after the actual source is released or on restart.
  Publication proofs acknowledged durably in the same handoff no longer need the
  source. A pending installation can be associated with a separately verified replacement by its exact
  provider and payload identity. The passive removal
  preview releases its short exclusive lease before local installation preparation begins.
  Direct-archive recovery recognizes a durable publication of the exact pending installer even
  while another prepared order holds the staging source. The queue acknowledges the publication
  and retains the shared physical source until its last consumer releases it.
  The initial overview establishes the reference index, and receipt writes during a controlled
  operation recheck the selected source and replacement and their possible owner directories.
  Numeric non-increasing versions and equal-content renames cannot authorize automatic removal.
  The manual family removal dialog uses that same index and the unfiltered persisted family.
  Each additional selection requires its own compatible complete replacement and unused source.
  Unknown ordering requires a matching current provider observation and separate individual selection.
  Confirmation covers the selected family; execution revalidates each exact plan and replacement,
  using the existing individual removal journal and stopping at the first changed or failed scope.

  Local and itch.io manual archive removal reuse the same executor, reference index,
  queue reservation and confirmation. A selected local package can span several
  confirmed parent directories. The common executor captures these parts in flat
  named slots in one private workspace, then deletes the entire prepared remainder.
  Each provider keeps one bounded, checksummed removal journal in its existing metadata
  directory (local archive) or root (itch.io). All step publications are atomic and synced
  while the existing writer lease is held. The journal binds the original manifest stamp,
  volume, exact selection and workspace. The ordinary manifest is published once at retirement
  with the completed operation identifier. A restart can recognise that commit and retire
  only the journal. Ordinary writers reject an incomplete operation; an independently changed
  manifest is protected. Local schema 3 and itch.io schema 4 prevent older development writers
  from ignoring the separate journal. An existing ordinary older manifest is upgraded under
  the writer lease before the first separate journal is published. Unreleased embedded-removal
  schemas are rejected; they cannot authorize further deletion.
  Local references are counted across product boundaries, and a product may consist
  entirely of additional packages. The last package retirement removes its empty
  active product registration. Historical installation references remain in the library.
  Local imports and explicit verification retain current object and parent stamps;
  earlier exact ext filesystem observations can still identify an unchanged file.
  A local main installer can link to a library item by its stable ID. A compatible existing
  archive group can collect its variants. The link can also stay in its original group or
  create a new group. The writer checks the preview, archive identity and active references.
  It publishes the package link and group changes together without moving any installer files.
  The local import dialog also copies selected external files or moves unbound files from a confirmed
  provider archive. All three entry paths use the same local package registration and preserve the
  selected relative structure. A copy calculates its SHA-256 evidence as it writes the private
  package directory. A same-mount move uses no-replace descriptor-relative renames, followed by
  the ordinary local content check. The new package directory is published atomically without
  replacing existing files. The local writer lease protects one bounded, checksummed transfer
  intent until registration. For a provider move the provider writer lease validates its own
  claims and a small operation marker protects the source after interruption. Recovery checks
  the exact archive identities, filesystem bindings and member observations before resuming or
  returning the captured files. Only durable local registration authorizes removing the exact
  transferred GOG ignore paths. Retained provider receipts and unrelated ignores are unchanged.
  The source marker and transfer intent are retired after the scoped metadata update.
  Local packages can optionally record a relative ZIP installer entry point. The original ZIP and
  any explicitly selected external companions form the checked package membership. Import uses
  the shared safe ZIP reader, with full content checks for registration. Installation expands the
  selected package into a private, operation-owned directory under the profile; adjacent members
  and subdirectories are retained. The installer uses the ordinary verified source and execution
  contract. Recovery removes owned temporary work only when its operation has no running process.
  Existing regular installer revisions retain their earlier serialization. Membership edits keep
  package identity, update only the affected file evidence and revision, and retain physical files.
  An explicit local game link can move an additional package's registration to the target product
  or detach it without moving its files. The queue pins the selected local package revisions.
  A local family installation records its ordered additional steps in the existing local install
  plan. Only a durably registered main-game receipt authorizes the next step. Each step validates
  the installed target and runner or prefix through the ordinary additional-software workflow.
  Applied steps survive restart, and an interrupted installer with an uncertain result requires a
  deliberate end decision before another manual installation can be prepared.

  itch.io publication and explicit duplicate import retain the verified local package
  identity in the existing manifest, independently of HTTP validators. Older packages
  without adequate historical evidence are removable with the same current selection and
  confirmation. Historical evidence remains available for verification and installation.
  The managed and in-place
  receipt layouts use one manifest version without changing installation receipts.
  Offline itch.io readers share the existing volume marker lease. The removal also
  holds the writer lock. The preview and execution read administrative metadata only.
  On filesystems without a confirmed ext binding, the new private workspace tests the
  mounted driver's no-replace rename on its own empty file before the intent is published.
  An unsupported operation stops removal before any payload is moved; no overwrite fallback
  is permitted. Filesystem identity and recovery proofs remain independently required.

  The archive and Download Manager have independent options in download settings. New profiles start
  with the archive disabled and the Download Manager enabled. Archive identity and paths remain
  available for backups, safe path containment and recovery. The queue pauses outstanding archive
  writes and stops provider retirement while disabled. Explicit itch.io installs use the same
  persisted job and execution service in either presentation, with a direct progress window
  when the manager interface is disabled. Existing GOG and Epic direct installation
  workflows continue to own their interactive installer configuration.
  Manually supplied itch.io installations can carry no account, upload or build identifier.
  An installed receipt's archive generation, SHA-256 and platform authenticate the inherited
  display version. Library metadata stores its last value and an optional independent override.
  Version changes do not modify technical revisions or authorize removal. GOG manual family
  archive planning uses the existing owned-product catalog, comparison and queue; identical
  complete receipts and active matching orders are recognized before requesting another download.
  A missing GOG installer part may be repaired under a durable pending publication of the
  same generation while retaining the other verified files. A successful provider rollback
  can protect a predecessor from automatic GOG or itch.io retirement after a failed follow-up.
  `GogArchivePublicationVersionComparer.Compare(current, previous)` compares two GOG publication
  labels of up to 512 characters within compatible number and suffix schemas. A positive result
  means newer, a negative result older, zero equal and `null` indeterminate. Explicit provider
  revisions and release-candidate numbers remain separate from
  the version core. Ambiguous component or date formats and changed release
  qualifiers cannot establish a replacement. `GogArchiveManifestStore` uses this order for
  publication, cleanup previews and manual family removal. It checks the stored predecessor,
  content, provider evidence, consent, ownership and integrity before automatic removal.
  An unchanged itch.io manifest and removal journal reuse their reference index during a
  cleanup sweep. Actual removals retain the current lease and evidence checks.

  The Download Manager opens one Game archive for GOG, itch.io and local sources. Its compact table projects provider
  metadata into source-qualified product and package identities. GOG's variant filters, DLC grouping and
  installer details retain their existing commands. The itch.io panel uses recorded packages and
  their local availability. Installed-game update comparisons do not supply itch.io archive status.
  `DownloadSettings.GameArchiveRoot` is the authoritative new root, resolved using portable path
  helpers. `GOG`, `itch.io` and `Lokal` are fixed siblings. The explicit setup operation validates
  path containment, existing provider entries, physical mount aliases and library references, then
  initializes the existing markers and manifests independently. A root filesystem/directory binding
  (ext or unique live mount) protects all three derived paths in addition to the provider identities.
  The shared local archive uses its configured identity rather than creating a second profile binding.
  The root is never recreated after a missing or changed medium. When its former location is
  unavailable, explicit confirmation can reconnect the original directory at a new path only if its
  saved ext or unique live-mount position and all three provider markers still match. This changes
  the stored path and clears automatic cleanup consent without rewriting archive metadata.
  Legacy fields and the older fixed local profile binding remain readable. No existing package or
  cleanup proof is rewritten by changing the presentation. Queue targets include the effective provider
  path and its existing identity. GOG targets additionally pin the shared position when present.
  Confirmation is separate from saving and no archive access is required by unrelated settings tabs.
  Opening and filtering the overview perform
  no recovery, installer hashing or catalogue requests. Explicit GOG cleanup review retains the
  interrupted-journal workflow. The installer picker loads the owned catalog on request and resolves
  offers and owned DLCs for the selected family. A complete matching base installer can open the same
  family selection without being queued again. The family shares one manifest snapshot for destination
  planning and verifies the account and archive again before enqueuing the selected missing variants.
  Newly published DLCs using an existing base directory register their own exact installer sets.
  The pending publication records the exact source before the assignment is committed, so restarting
  publication preserves the original base assignment and resumes the same DLC set.
  The explicit unrecorded-file search walks the confirmed shared root and provider boundaries using handle-relative
  directory observations. It joins path-based claims from all three validated inventories, reports uncertain areas,
  and keeps ignored GOG findings separate. It reads no package contents and has no provider or archive write path.
  An older main-game installer can show its entire registered DLC family in a manual removal preview. Bulk selection
  requires a stored predecessor link to a complete compatible replacement, and the removal service checks the link
  under the same lease used by individual journaled removals.
  Local packages linked to a library item keep their stable library identity. The archive view derives
  additional source-qualified product links from explicit store identities and confirmed archive connections,
  including manual itch.io associations, without rewriting the local manifest. The inverse lookup is
  rebuilt when the library or relevant archive metadata changes.
  The selected committed installer can also open the local setup workflow with its original entry file.
  The archive adapter rechecks the manifest, selected receipt and all part stamps. It reads the saved
  content observation for that generation and uses the existing explicit check for a new digest pass.
  A shared archive lease covers installer execution and excludes Retromind writers. The local
  installer accepts a source lease without using GOG product IDs or a store session.
  A GOG base game and its selected archived add-ons can use a single prepared queue plan.
  An explicit local target descriptor identifies archive origin. Its components pin exact local
  receipt generations and share the queue's checkpoints and dependency decisions. Execution
  checks the selected sources and target before modifying the game. It uses the local installer
  and start-file setup. Separate library receipts restore local progress without reconciling
  managed updates or granting archive cleanup. A decision to proceed after a skipped add-on
  binds the exact plan scope, sources and missing prerequisites and survives a restart.
  The download queue retains actual pending staging handoffs and confirmed installation results in its
  atomic state file. An archive transfer acknowledgement requires a unique durable package/payload identity
  and matching file observations. Removing visible history leaves actual pending handoffs intact. Prepared
  sources, outstanding library saves and staging checks protect the files they actually need. The saved
  library's installation token confirms installation progress separately for each base game and DLC. The
  library directory is synced before publication is reported and when recovery loads a saved snapshot.
  The same queue persists GOG staging releases before archive publication and at installation
  checkpoints. A release identifies the exact staging evidence, its owner and attempt, and the
  intended or confirmed archive source. Direct installation sources also bind the owned install
  directory and the published library receipt. Family components retain their own releases during
  preparation and library persistence. The scheduler checks all prepared-source users and verifies
  the confirmed archive and remaining staging entries under the existing transfer and archive leases.
  A direct installer with pending archiving is available from its installation result and library Store menu.
  The action selects the existing durable staging release, confirms the owned installation and original archive
  target, and reserves installation access against competing consumers. New releases retain URL-free package metadata.
  A historical provider-verified release can reconstruct its exact package fingerprint from the installed version,
  language and the staged file digests. Insufficient evidence requires matching provider metadata or leaves the files
  protected. The action publishes or confirms the exact generation and hands it to the same persisted release protocol.
  In the same Download Manager, a direct retry lets the selected background receipt check finish before starting
  archive work and defers further receipt checks until the retry returns. Other archive users still compete for
  the filesystem lease.
  It does not create a download or installation job. Any independent legacy directory leaves a free implicit archive
  target available. An occupied target requires a confirmed assignment or explicit new directory selection, and a
  new directory is created exclusively after the publication lease rechecks the plan.
  Before the first unlink it persists the exact directory identity in the release. The evidence file
  is removed last, allowing an interrupted removal to finish against the same directory and file
  observations. Protected or incomplete releases stay durable after visible history is removed.
  A confirmed filesystem binding permits reobserving the same objects after a remount. Archive-only
  retry and receipt metadata updates participate in the same persisted release protocol.
  The scheduler verifies pending archive transfers under the archive lease. Receipt metadata replacement uses
  the existing staging-receipt transition protocol. It retries a busy lease a bounded number of times, checks
  the confirmed medium when absent, and respects queue pause. A fresh publication performs no additional
  predecessor hash or mode-recording pass. Completed removals release obsolete package references once the
  queue and archive leases confirm that the receipts are unused. A non-executable `RemovalHistory` persists
  temporarily when another generation still needs its exact identity. The current manifest journal covers
  the metadata-only retirement of explicit bindings and receipts. Directory-wide assignments retain their
  scope. A current manual selection can supersede an automatic preflight failure only before physical
  intent or workspace creation. It uses presently observed file identities. The optional imported-installer
  consent is captured on verified imports in the V6 receipt as `ImportCleanupConsent`. The replacement
  publication must have captured the same current global and import consent. For regular and imported
  installers, the older predecessor is eligible only when its directly linked successor is durably
  published, provider verified, unambiguously newer and has different installer bytes. The current
  assignment, variant and file evidence must match, and active consumers, shared or ignored files,
  a provider rollback or a negative protection decision block removal. Imported predecessors also
  need verified import provenance and a current binding to the same assignment. Negative decisions
  remain binding after restoration and new publication. The overview permits recording a durable
  revocation. Turning either setting off invalidates its earlier permission. Re-enabling a setting
  applies to future verified imports and publications.
  Confirmed base-game installation/update/reinstall results from both store workflows also reconcile matching
  update jobs through the download workflow. Matching uses item/store identity, platform and installed revision;
  offline-installer jobs and different target versions remain untouched. In-flight preflights cannot install
  the same version again, and transfers reconcile only after their actual target revision is known. Queue
  installers retain ownership of their own outcome. Physical success with unsaved library metadata retains
  the existing `SavePending` result. Manual Epic maintenance invalidates the shared catalog; background sweeps
  discard catalogs invalidated by a completed installation.
  The global pause is saved with the queue state and restored before the scheduler starts.
  Queue pause suspends transfers and automatic jobs but permits an explicit GOG `Install` with a
  prepared, revision-bound payload. Selection, preflight cancellation and `BeginInstallation` use
  the same exception; stop, persistence failure, game guards and explicit cancellation still apply.
  Missing/changed payloads return to the paused download queue without silently downloading a replacement.
  Attached DLC reapplication may download its installers as part of the explicit installation;
  the scheduler keeps all other queued jobs paused until the user resumes them.
  Epic combined updates, repairs and unprepared packages remain blocked until the queue resumes.
  See [Download manager and GOG depot investigation](download-manager.md).
  GOG queued downloads and manual main-game/DLC installations share the installer archive helper.
  Installer files are grouped directly in a readable base-game folder, using the base-game identity
  supplied by the desktop workflow for DLCs. Product/platform/revision queue staging is unchanged.
  Flat archives identify each package with a hidden marker keyed by product, platform and revision.
  Name collisions store the complete incoming package in a revision-specific directory under
  `Versions/`. Reuse validates the files after matching that identity or the legacy versioned path.
- `GogUpdateCheckService` owns the background sweep, per-item check gate, and silent authentication cache. It
  compares installed snapshots with the remote base-game and DLC packages. The GOG desktop workflow captures
  snapshots, applies results on the UI thread, marks the library dirty, and owns the manual result dialog. Catalog failures
  leave the last known DLC update state intact. Installation and update checks use the same fingerprint format.
  The manual dialog can show matching version labels for a legacy signature and an unambiguous complete offer,
  and it retains the independent verification state.
  Complete recent provider offers can be reused across archive and library checks. For an installation with a
  v2 fingerprint and missing language, the archive manifest service can recover the variant through an exact
  fingerprint match against its provider receipt. This read-only lookup is scoped to the assigned product.
  Installation revision comparisons use installation evidence and distinguish legacy signatures, missing signatures,
  unresolved language and incomplete or failed provider checksum responses.
  GOG uninstall marks the owned game folder incomplete before deletion and removes its ownership marker after the
  other entries. It independently records game removal and optional prefix cleanup, so prefix errors or an
  interrupted prefix cleanup preserve the prefix path and allow confirmed game removal to be saved.
  The background sweep looks for due checks every five minutes. Completed checks use the GOG interval
  from the download settings and the last successful check timestamp. The default is 24 hours. Shortening
  the interval wakes the existing sweep when automatic updates are enabled.
  A failed installer request, unavailable session, or missing installer sets a separate retry deadline of
  15 minutes, 30 minutes, or one hour respectively. Older records use their status and existing timestamp
  to determine the next check. Each new background loop waits for the previous loop to finish unwinding.
- Epic's native provider boundary uses the Legendary CLI as an isolated backend. Executable discovery prefers the
  Retromind-managed copy before AppImage and host installations, arguments are passed without a shell, and each
  process receives a dedicated `LEGENDARY_CONFIG_PATH` below `Tools/Legendary/Data`. Legendary's account state,
  manifests, and temporary metadata therefore remain separate from Retromind settings and metadata backups.
  Installation streams Legendary progress into the cancelable process-log window, records the selected install
  root portably, and claims partial directories with an item-specific marker so interrupted downloads can resume
  without allowing unrelated non-empty directories. Manual update checks compare the version registered by
  Legendary with its freshly loaded Windows catalog version; available updates reuse the owned install root and
  the same cancelable progress pipeline. Epic installations can be uninstalled independently while retaining the
  library item, media, metadata, and store identity; the generated launch configuration and installation state are
  cleared as soon as Legendary confirms that the main game's registration is removed, independently of later
  filesystem cleanup. Deleting a managed item first persists that state and keeps the library item when cleanup
  is incomplete or persistence fails. Safely contained Wine/Proton prefixes are revalidated
  immediately before link-safe recursive removal, while prefixes shared by another item or rejected by the path-safety
  checks are preserved. Missing legacy install
  roots are unregistered without touching files when a later installation selects a new destination. Before each
  launch, Legendary supplies fresh Epic
  authentication arguments; Retromind then executes the installed game through its selected Wine/Proton runner so
  normal process tracking, playtime, wrappers, and launch logs remain active. Epic exchange codes are redacted from
  those logs, while the interactive authorization code is passed to Legendary through standard input rather than
  process arguments. Owned Epic DLCs and their installed versions remain authoritative in Legendary rather than
  being copied into the Retromind library model. The DLC manager installs and updates them into the main game's
  shared, marker-owned directory and removes only their Legendary-managed files; deleting the main game first
  unregisters its installed DLCs before removing that shared directory
  - File-deleting uninstall requires the verified Legendary 0.21.1 contract. It compares strict local
    registrations with `list-installed --json` and derives DLC ownership from local game metadata.
    It verifies the complete removal set before the first uninstall command, including installed DLCs
    missing from the online catalog. Registered paths must match the validated directory and its physical
    identity. Temporary Legendary settings disable aliases and Epic Launcher synchronization for these
    commands without changing the persistent Legendary configuration.
  - Retromind checks paths from the exact installed manifests via the local `list-files` interface and
    verifies the manifest contents are unchanged before delegating deletion. The tree inventory rejects
    symbolic links, mount boundaries, special files, and ambiguous Windows name matches. Selected
    install tags determine the files whose absence is verified. Standalone DLC removal is blocked
    when the DLC shares manifest files with an installation that will remain.
  - A separately bounded registry query runs after an attempted command, including cancellation.
    Registry confirmation and verified manifest-file absence are independent results. Confirmed
    main-game deregistration is persisted even if file removal is incomplete. Unknown registrations
    preserve the original library state. Remaining data, partial results and interrupted operations
    retain the recovery directory and prefix. Retromind deletes its install marker, empty game
    directory and eligible prefix only after both registration and file removal are confirmed.
  - Both standalone uninstall and delete-item flows use `DesktopEpicWorkflow.UninstallEpicAndPersistAsync`.
    The persistence callback is independent of the command token. The DLC dialog refreshes the
    Legendary catalog after confirmed DLC deregistration. Status messages distinguish partial cleanup,
    unknown results, confirmed removals and retained user files.
  - Path, directory identity and manifest checks run again before each backend command. The CLI
    opens its own paths after these checks, so concurrent external mutation remains a TOCTOU
    boundary. An unverified or partially completed operation is not replaced with a keep-files command.
- the prepared GOG Galaxy sidecar boundary resolves Comet only from Retromind's packaged locations and never from
  `PATH`. It starts Comet without a shell, supplies the four transient account values through bounded JSON on
  standard input, and keeps its replaceable configuration, gameplay database, components, and cache below
  `Tools/Comet/Data` through private XDG paths. The returned session owns and cleans up the complete Comet process
  tree. Its credential provider combines a fresh access token and the Galaxy `user_id` from the same OAuth token
  response with the refresh token read through the existing secret-store boundary and adds no persistence. The
  separate account identity returned by `userData.json` is not valid for gameplay writes. An experimental,
  default-off setting starts
  this sidecar only for direct launches carrying a structured GOG identity; native Linux and compatibility-layer
  games use the same capability check. Comet startup failures do not block the game, delegated launcher handoffs are
  excluded only as a defensive legacy/external case because they have no reliable lifetime boundary, and the owned
  sidecar receives a 30-second normal-exit window for post-game synchronization before forced cleanup when the
  tracked game session ends. This cleanup runs outside the active-launch UI boundary; a subsequent GOG launch
  cancels and awaits pending cleanup before reclaiming Comet's fixed port. Application shutdown uses a shared,
  five-second maximum grace period for local GOG post-launch work and Comet completion, then forces cleanup. Comet error
  output is retained as a bounded, credential-redacted `0600` diagnostic
  log below `Tools/Comet/Data`; routine output is discarded. Current
  Retromind-managed GOG launches and Legendary-based Epic launches do not use that legacy handoff path
- `GogPlaytimeSyncService` submits completed, statistically eligible sessions for structured GOG items directly to
  GOG's gameplay service after Retromind observes the game exit. Durations are sent as whole minutes; sub-minute,
  canceled, delegated, and test launches are excluded. The launch path waits only for the bounded atomic queue write;
  a coalesced background worker performs network uploads without holding the queue lock, so GOG latency does not
  extend the active-launch UI state or prevent new sessions from being queued. Failed submissions remain queued and
  store only the numeric product ID, start time, duration, and a hash of the Galaxy account ID. Pending entries are
  retried only with credentials for the same account, while tokens and plain account IDs are never persisted.
  Retromind does not publish GOG Presence.
  - The schema-1 queue at `AppPaths.DataRoot/Cache/Gog/pending-playtime-sessions.json` is read under a local
    semaphore shared by enqueue and removal. Only a missing file/directory is an empty starting state. Existing
    files with read/access errors, invalid JSON/schema/session fields, missing `Sessions`, more than 256 entries,
    or more than 256 KiB are preserved without upload, replacement, deletion, or automatic repair. Existing valid
    schema-1 files, including UTF-8 BOMs, remain supported. Network requests run outside the queue semaphore;
    successful removal reloads and validates the latest queue to preserve concurrently enqueued sessions.
  - Writes still use a unique temporary file, flush, and replacement of the queue; unsuccessful writes preserve
    the previous queue and clean up only their own temporary file. Deleting the last uploaded session is also a
    checked persistence operation. `IGogPlaytimeSyncService.EnqueueSessionAsync` retains its `Task` signature;
    eligible sessions fault with `GogPlaytimeQueueException` (`Read`, `Write`, `Capacity`, or `AccountUnavailable`)
    when durable enqueue is impossible. The existing launcher catch preserves the launch result and does not
    request synchronization after a failed enqueue. A full queue rejects a new distinct session explicitly instead
    of evicting the oldest; updates to an already queued session remain possible.
  - Remote confirmation (HTTP 201) and the local queue commit are separate outcomes. After a confirmed upload,
    a failed reload/write/delete stops that synchronization run and reports `GogPlaytime.QueueUpdateAfterUploadFailed`.
    A bounded in-memory registry records confirmed sessions; later runs in the same service instance retry only
    their local removal, never the POST. Caller cancellation after confirmation retains this marker. Duplicate
    identical legacy rows upload once and are removed together. If a concurrent enqueue changes the duration for
    the same account/product/start time, removal preserves the updated session and reports
    `SessionChangedAfterUpload`; the instance continues to block its re-upload instead of inventing delta semantics.
    Reproduction: block the upload of a five-minute session, enqueue that same session with six minutes, then
    complete the upload. The six-minute entry remains pending. No automatic reconciliation is attempted.
  - This registry is intentionally not a new persistent acknowledgement protocol: restart/crash after remote
    confirmation but before local commit can cause a repeated upload. A timeout can also leave remote acceptance
    unknown. GOG deduplication/idempotence is not assumed. Queue locking covers one service instance, not external
    writers or multiple Retromind processes; exactly-once delivery across those boundaries is not guaranteed.
  - The injected `IErrorService` provides diagnostics only, without notification callbacks. Stable codes are
    `GogPlaytime.QueueReadFailed` and `GogPlaytime.QueueWriteFailed` (`Error`),
    `GogPlaytime.QueueCapacityExceeded` and `GogPlaytime.UploadFailed` (`Warning`), and
    `GogPlaytime.QueueUpdateAfterUploadFailed` (`Error`). Context includes the operation, product ID, last validated
    queue count where available, HTTP status, exception type, and confirmation/local-retry state. Neither account
    IDs nor their hashes, tokens, request payloads, or raw exception messages/stacks are passed to diagnostics;
    HTTP/auth exceptions can embed credentials and personal identifiers. Error-output failures cannot change
    queue outcomes. Transient HTTP/network diagnostics are limited to one report per operation per minute per
    instance using monotonic time; the next emitted report includes the number suppressed. Existing request
    timing, the 16-attempt batch bound, account separation, and per-session HTTP rejection behavior remain intact.
- `MetadataService`: scraper-provider factory + provider caching + connect gating
- scraper providers implement `IMetadataProvider` and are selected via configured scraper profile
- scraper search results keep their canonical `Title` separate from an optional UI-only `DisplayTitle`; provider
  details such as book authors, comic release years, or issue names must not weaken automatic bulk matching
- All scraper providers decode HTML character entities in human-readable metadata through `ScraperText.Decode`
  when mapping raw API fields, including titles, descriptions and supplemental metadata names loaded during
  TheGamesDB enrichment. The normalized result is shared by matching, manual previews and bulk imports.
  Named/numeric entities are decoded once; normal Unicode, line breaks and unknown entities are retained.
  Provider-specific HTML-tag handling runs before entity decoding so escaped literal angle brackets survive.
  IDs, URLs and protocol/custom-field values stay untouched. UI/result copies and library application do not
  decode again, and existing library data is not migrated or rewritten automatically.
- provider-owned request-rate gates space API calls independently of bulk-worker concurrency; IGDB, OpenLibrary,
  and TMDB therefore retain responsive parallel processing without exceeding their documented request cadence
- providers with expensive per-result calls expose optional preview/result enrichment
  capabilities; the manual dialog loads lightweight previews first and details only
  for the current selection, while bulk scraping enriches only the matched result
- providers can expose a cheaper bulk-search capability without weakening manual search. TheGamesDB limits automatic
  searches to its first probability-ranked result page, defers supplemental name and artwork requests until a safe
  match has been selected, and caches resolved platform, genre, developer, and publisher IDs for the provider
  lifetime. Its bulk jobs are sequential, track the allowance returned by the API, and stop the batch when access is
  exhausted instead of repeating rejected requests
- the manual metadata dialog presents changed fields individually; artwork imports are additive and never
  silently replace existing files
- image downloads use the shared byte and dimension bounds, codec validation and portable typed filenames.
  Deduplication compares original downloaded bytes with existing same-type files. The staged scraper edit
  adds references and metadata to one detached snapshot per item. File publication markers protect pending
  copies from the startup scanner. A rejection releases prepared copies, and a failed cleanup leaves its
  marker in place. Successfully saved references remain usable if marker cleanup is interrupted.
- scraper results also carry a provider-neutral `Documents` list of `ScraperDocument` entries (transient URL,
  optional title/region, format and fallback number). ScreenScraper reads every distinct HTTP(S) `manuel` PDF
  entry from both array and regional-object responses, including multiple entries in the same region when
  supplied. It does not choose a single preferred manual or infer language/content from a region code.
  Source titles are decoded once like other metadata; unnamed entries receive a localized numbered label.
  The selection dialog lists documents individually without downloading PDF/image previews. The optional
  `ScraperImportSettings.ImportManuals` switch is off by default and enables all returned variants for bulk
  import; manual selection can import individual documents regardless of that default. Existing Manual assets
  and the artwork append policy do not suppress additional documents.
- `ScrapedDocumentImporter` streams selected PDFs with a three-minute download timeout and a 100 MiB limit,
  enforced even without Content-Length, and checks the `%PDF-` signature and declared download length. This is
  format screening, not a full PDF parser or malware scan. Each attempt owns a temporary directory; source
  filenames use bounded, sanitized display labels and `.pdf` even for PHP download endpoints. Best-effort cleanup
  runs after success, failure or cancellation. The existing `FileManagementService` publishes complete files
  atomically as Manual assets with DataRoot-relative paths; existing document buttons/system viewers open them.
  SHA-256 comparisons against readable, same-size local Manual files skip identical content even when names or
  URLs differ; distinct contents are retained. Existing symlink/containment checks protect duplicate reads, and
  download URLs/credentials are never persisted as provenance. Deduplication requires downloading the candidate;
  unreadable existing files cannot be compared. Simultaneous imports are not a transactional deduplication gate.
  Downloader failures emit `Scraper.DocumentImportFailed` warnings with operation/exception type and, where known,
  a fixed validation reason (`NotPdf`, `SizeLimitExceeded`, `IncompleteDownload`), HTTP status, byte counts and
  a coarse response classification. Raw HTTP exceptions, response bodies and credential-bearing URLs are
  excluded. A catalogued PDF can return HTML with HTTP 200 and `application/force-download`; the content signature
  remains authoritative, and web pages are not saved as manuals or followed for arbitrary embedded downloads.
  Publication failures use FileManagement's existing report. Valid media and metadata can be saved together
  when another download fails. Failures show a localized reason in the manual dialog or bulk log. Dialog status
  occupies a separate bounded, wrapping row below the results so artwork cannot cover it. A failed application
  retains the selections for another attempt and uses an import-specific status rather than a search error.
  Manual and bulk application forward cancellation through downloads and file preparation. The atomic library
  write already underway can complete. Document downloads remain bounded by their timeout. Separate maps/flyers, generated control sheets and PDF
  content classification are outside this integration. Multiple PDFs per region are accepted defensively;
  their availability has not been verified against an authenticated live ScreenScraper response.
- `ScraperMatchEvaluator` gates automatic bulk imports by normalized title similarity, optional platform/year
  signals, a minimum confidence, and a lead over the runner-up. Platform bonuses require equal canonical names or
  explicit unambiguous aliases; sharing a vendor or family word is insufficient. Ambiguous or unsafe results are
  logged but not imported

### Bulk-scrape results and lifetime

`BulkScrapeViewModel` retains the existing matching/enrichment policy, provider-specific worker counts
(ScreenScraper/TheGamesDB: one, others: four), 250 ms post-item delay, 500 ms log-buffer timer, and throttled
progress updates. The run now includes the pre-start backup callback, recursive UI-thread collection, provider
connection and parallel processing in one `try/finally`. Collection precedes connection so a failed connection
can still show the number of discovered items. Repeated references to the same item/node are collected once;
the first containing node supplies the existing matching context. No extra provider requests are introduced.

`BulkScrapeRunProgress` is a small run-local, locked accumulator keyed by item reference. An item can receive
only one terminal outcome. Its immutable `BulkScrapeRunSummary` exposes `Total`, `Completed`, `Imported`,
`NoSafeMatch`, `Skipped`, `Failed`, `NotProcessed`, and `CollectionComplete`:

- `Completed = Imported + NoSafeMatch + Skipped + Failed`; `Total = Completed + NotProcessed`.
- A safe search hit alone is not an import. `OnItemScrapedAsync` now returns `BulkScrapeImportOutcome` after
  application: `Imported` confirms actual changes, `Skipped` means no changes under the configured policy,
  and `Failed` means application failed. A missing callback or callback exception is a technical failure.
- Empty, unsafe and ambiguous search results all count as `NoSafeMatch`, without technical failure.
- The main-window callback distinguishes intentionally skipped artwork from failed downloads or publication.
  PDF and artwork failures make the item failed even if other valid changes were saved. A failed library write
  keeps the previous saved references and does not publish the prepared additions in the live item.
- `NotProcessed` includes unstarted and interrupted work, including the quota-triggering item. A callback
  already in progress can finish after cancellation and retains its explicit completed outcome. A global
  connection/collection/infrastructure failure does not invent failures for unprocessed individual items.
- A failed/interrupted collection reports only items found so far and marks the collection incomplete;
  that partial count is not presented as the known total for the whole tree.

`BulkScrapeRunStatus` distinguishes completion without technical errors, completion with item errors, user
cancellation, provider-limit termination and a critical run failure. A declined preflight is `NotStarted`.
The dialog shows localized status and wrapped summary counts beside its existing progress/log controls;
no completion dialog is opened. The desktop import callback publishes confirmed item changes through the
library save sequencer. The final `SaveData()` also handles other pending changes.

The run exclusively owns/disposes its cancellation source and timer, with Busy/resource cleanup in `finally`,
including collection/preflight failures. `BulkScrapeView.Closed` still disposes the view model: disposal
cancels future work, clears Busy without notifying detached bindings, and suppresses later UI callbacks/log
flushes. UI updates check disposal when executed; queued log chunks also carry a run generation so an earlier
run cannot overwrite a restarted run's log. Disposal and bound UI access remain on the UI thread.
The main-window caller awaits any outstanding scrape callback after the dialog closes before the final library
save. Completed imports remain saved. Provider searches, downloads and preparation observe cancellation.

For detailed GOG-native status and file map, see `docs/gog-provider.md`. The secure-credential Comet fork,
reproducible Docker workflow, runtime integration, and achievement-presentation handoff are recorded in
`docs/comet-fork.md`.

## Local media and installation

The desktop's **Add media** workflow offers direct use for media files and an interactive setup
for supported local executables. Static inspection provides a suggestion. The user selects the
source and confirms the action. Explicit direct-use copies publish a new directory on the
destination filesystem after checking the selected files, directory entries and mounted boundaries.
Local setup uses the existing installer process executor and shared Wine prefix and mapping
services. Local UMU setup and its optional test launch require an installed Proton version
and check that its required Steam runtime is ready before launching. They pass the local
Proton path to UMU and suppress runtime updates. UMU may still request runtime version metadata.
Installers retain normal network access and the Steam runtime's own container requirements apply.
A new library entry is published after successful process completion
and confirmation of the start file. Additional software uses a guarded existing installation and
prefix. It publishes neither a new item nor Store installation evidence.

## Launch pipeline
`LauncherService` resolves and executes media launches:
- supports `Native`, `Emulator`, and `Command` media types
- media items may intentionally have no launch file and act as catalog placeholders; the editor can add,
  replace, or clear launch files later
- `LaunchPlaylistService` selects the primary media file and owns optional multi-disc playlist generation below
  the resolved library node folder. All configured discs must yield nonempty, single-line paths: empty paths,
  unsupported kinds, invalid characters (NUL/CR/LF), and library-relative paths escaping `DataRoot` reject the
  entire update rather than silently omitting discs. File existence is not required. Absolute paths remain as
  configured; portable paths are resolved through `AppPaths` at launch without modifying stored references.
  Safe item IDs retain their filename form. IDs that cannot be used as one filename segment are hashed for the
  filename. Ordering uses the index and then case-insensitive label/path, with UTF-8 M3U lines.
  Updates write an exclusively created, uniquely named temporary file in the playlist directory, flush and close
  it, then publish by rename after verifying the physical directory and regular entries. Failed writes leave the previous playlist intact;
  temporary files are deleted best effort. A failed update never reuses a potentially stale playlist: launch
  falls back to the primary file if its path is valid, otherwise no playlist/primary target is returned. This
  intentionally degrades multi-disc switching for that launch and does not roll back user configuration.
  DI injects the singleton `IErrorService`; one `Launcher.PlaylistCreationFailed` warning records operation,
  item ID, disc count, available paths, and whether a primary fallback is available. A failed temporary-file
  cleanup is attached to the same report. There is no notification callback, modal dialog, or duplicate report
  in `LauncherService`; error-output failures cannot prevent cleanup or fallback. The launch log records the
  actual selected target. The convenience launcher constructor creates the same diagnostic implementation when
  no playlist service was supplied; application DI always supplies the registered singleton-backed service.
  Limits: a crash can leave an orphaned temporary file; no startup recovery or directory-fsync durability promise
  is added. Atomic replacement assumes a filesystem supporting same-directory rename. Separate Retromind
  instances are not coordinated, and external disc-file availability remains the emulator's responsibility.
- `LaunchPlanBuilder` owns the deterministic executable, argument-placeholder, and wrapper composition after the
  launch file has been resolved. Plan layering remains item launcher -> emulator config -> node/item wrapper chain;
  there is no application-global wrapper layer
- The editor uses the same process-start preparation with its unsaved launch configuration. It resolves
  the expected playlist and prefix without creating files or directories, masks sensitive environment
  values and arguments, and marks Legendary launch parameters and playlist publication as start-time work.
- `LaunchEnvironmentService` owns inherited environment cleanup for AppImage and portable-home launches, applies
  resolved emulator/item variables in launch order, and enforces emulator/item XDG precedence
- `WinePrefixService` provides a shared `PrefixResolution` for launch, the launch preview, Proton link repair,
  Windows GOG setup, and Winetricks. The result carries the compatibility root, the runner's planned Windows
  path, and its resolved filesystem target. It distinguishes a flat root, a real `pfx/`, `pfx -> .`, and custom
  or broken aliases. It distinguishes missing or incomplete trees from an initialized tree with registry files
  and a Windows directory. Two separate Windows trees are reported even when one is incomplete.
- Resolution uses the final launch environment. System Wine takes `WINEPREFIX` as its Windows tree. Direct
  Proton takes `STEAM_COMPAT_DATA_PATH` as its compatibility root. UMU takes `WINEPREFIX` as its input root
  and can use a real `pfx/` below it. Managed defaults replace inherited host values and preserve explicit
  overrides. Inconsistent explicit Wine/Proton paths prevent managed preparation. Launch skips scaffolding
  and repair for overrides. For known runners, launch guards against creating a second tree and against UMU
  replacing a custom or broken `pfx` link.
- Inspection and launch preview are read-only. The launch log reports planned and resolved paths, layout,
  conflicts, V2 drive mappings, and external or unresolved links among the inspected profile folders. The
  media editor keeps a compact prefix field. Filesystem inspection covers a fixed set of common profile folders.
  Registry redirects and changes introduced by custom wrappers remain outside this inspection.
- New managed prefixes under `Library/` on Linux use a real `pfx/` and the `.retromind-prefix-v2` marker in
  the compatibility root. `WinePrefixService` publishes the scaffold and marker together by renaming a
  temporary sibling directory. The runner initializes the registry and Windows runtime files on first use.
  The active profile is `pfx/drive_c/users/steamuser`. The scaffold creates real Documents, Desktop,
  Downloads, Pictures, Music, Videos, Saved Games, AppData/Roaming, AppData/Local, and AppData/LocalLow
  directories. It also creates real `AppData/Roaming/Microsoft/Windows/Templates` in `steamuser` and
  `Default`, and the six Wine HOME-mapped folders in `Default`.
- Existing prefixes retain their layout and profile contents. The required structure check for marked V2
  prefixes covers the active `steamuser` tree and its core folders. The extra `Default` and `Templates`
  directories are prepared only at creation time. A conflict with the required V2 structure stops
  preparation and game launch. Retromind performs no profile migration, merge, or snapshot.
- System-Wine game launches, Windows GOG setup, and standalone Winetricks set `USER=steamuser` in the
  relevant process environment for V2. This includes standalone Winetricks using Proton's Wine fallback.
  Proton and UMU keep their own launch environments, including Winetricks through UMU. Wine receives the
  selected Windows tree for GOG setup and the selected game runner is stored independently. V2 keeps
  profile paths portable across library moves. Windows tokens and SID-dependent data such as DPAPI still
  depend on the runner and user identity.
- The V2 scaffold includes `c: -> ../drive_c` and `z: -> /`. `PrefixPathHelper` creates the portable
  `Library/Games` drive under the resolved Windows tree's `dosdevices/`, which is `pfx/dosdevices/` for V2.
  It reuses a usable existing Games mapping and prefers `R:` when creating one, with a free-letter fallback.
  New Games links are relative so moving `Library/` preserves the mapping. Device assignments take precedence
  over Games mappings, and unrelated existing mappings are preserved.
- `ProtonPrefixRelocationService` uses the resolved Windows tree to rebase Proton runtime links after a
  library or runner move. It runs before a managed Proton or UMU launch when the runner and tree are known,
  and before Windows GOG setup when an existing Proton-managed prefix needs it. It locates `version` and
  `tracked_files` at the tree or its compatibility root, and changes only tracked, recognized Proton runtime
  links with an available replacement. External, ambiguous and overridden targets are excluded from repair.
  Profile folders, saves, user links, and relative Games mappings are outside the repair scope.
- `LaunchProcessService` owns operating-system process startup, bounded stdout/stderr capture, delegated-command
  observation, configured watch-process tracking, and the active tracked-session stop boundary. While Retromind
  is in the background, holding the configured stop combination (L1 + R1 by default) first requests an orderly
  window close; a second hold within the confirmation window
  may force-stop only the directly launched process tree or the exact process instances newly detected by a
  configured watch process or Steam App-ID tracking. Stored process start times prevent PID reuse from targeting
  an unrelated process. A same-named process that was already running is never adopted into the session
- `SteamProcessTrackingService` observes new Linux processes through `/proc`, matches Steam's exact App-ID
  environment markers, ignores known Steam/Proton/setup helpers, and requires a continuous group of likely game
  processes to remain active for five seconds before confirming a session, allowing legitimate handoffs between
  bootstrap, anti-cheat, and game processes. Pre-launch and active process identities combine PID with Linux start
  time so PID reuse cannot hide or replace a tracked process. Initial Steam activity has a 40-second bound;
  observed setup activity extends game discovery to five minutes so shader compilation and prerequisite installers
  do not create a false session boundary. Optional console diagnostics are enabled through
  `RETROMIND_STEAM_PROCESS_DIAGNOSTICS=1`
- `LauncherService` retains launch orchestration and business decisions: working-directory selection, runtime
  classification, launch-result evaluation, logging, and session-statistics updates
- Session statistics and their library change notification share a dispatcher action. Once shutdown
  freezes this action, later completions are held for a cancelled close. Retromind's exit leaves
  already-started games running.
- explicit test launches use the same launch plan while suppressing play count, last-played, and playtime updates
- supports multi-file launch decisions (including playlist mode)
- supports merged environment overrides (node/emulator/item)
- handles Wine/Proton/UMU prefix setup and compatibility environment shaping
- prevents AppImage-injected library paths and the portable HOME/XDG environment from leaking into launched host processes
- reports launch-plan and process-start failures to the caller for visible user feedback
- waits up to 60 seconds for a configured `OverrideWatchProcess` and reports separately when the launcher starts
  but the expected game process never appears; already-running processes remain a neutral, untracked case
- automatically tracks imported Steam commands on Linux by their stored App ID when no `OverrideWatchProcess` is
  configured, records only the detected game-process lifetime as playtime, and exposes its exit as the session
  boundary used for achievement refreshes. Recognized Linux Steam commands receive Steam's `-silent` option so
  starting the client for a game does not normally place its main window in front of Retromind; a configured
  manual process remains authoritative
- treats other Steam-unidentified, Heroic, and URI commands as delegated handoffs: a successful handoff updates
  play count and last-played once, but does not record the launcher's lifetime as game playtime or expose it as a
  reliable game-exit boundary
- captures a bounded tail of stdout/stderr for direct process starts and includes it in missing-process or
  non-zero-exit feedback within ten seconds of process start; shell-based launches remain limited to
  operating-system start diagnostics
- writes one atomically replaced diagnostic log per media item below `DataRoot/Logs/Launch`; an initial record
  is persisted after process handoff and finalized with outcome, runtime, exit code, and captured output, while
  likely secret environment values and command arguments are redacted
- direct, explicitly watched, and automatically tracked Steam game sessions update playtime and play count after launch
- `GogLaunchDetectionService` owns installed-game launch detection. It prefers local or account `playTasks`
  metadata and preserves its executable, arguments, and working directory before falling back to filesystem
  heuristics; metadata-derived executable and working-directory paths are constrained to the selected install
  root. `MainWindowViewModel` retains only the API fallback orchestration, manual picker, and application of the
  detected configuration to the media item
- `GogInstallerProcessService` owns low-level installer process execution, cancellation with child-process
  termination, stdout/stderr draining, known MojoSetup/Wine error classification, the temporary Konsole
  compatibility shim, and Wine-prefix diagnostics. Temporary compatibility files use unique, owner-only OS
  temporary directories and are removed without following symbolic links. Installer output is reported through
  a callback so this infrastructure service remains independent of Avalonia and process-log view models
- `GogInstallerExecutionService` owns the platform installation workflow. Its Linux path selects compatibility
  argument profiles, falls back to extracted `startmojo.sh`, isolates shell-sensitive destination paths,
  creates extraction, destination, and alias directories as unique owner-only OS temporary directories, cleans
  extracted trees without following symbolic links, promotes temporary installs while preserving Unix modes,
  repairs relocated MojoSetup metadata, and validates that DLC installers actually changed the payload. Its
  Windows path owns prefix creation, installer architecture selection, silent/interactive Inno profiles, shortcut
  policy cleanup, Wine diagnostics, and target/prefix payload validation. Shared payload snapshots are provided by
  `GogInstallPayloadTracker`.
  The native path rechecks the verified game directory, staging entry, any private compatibility alias,
  and the destination tree before each installer attempt. Promotion verifies both directory trees and
  their identity before each write. It publishes cross-filesystem copies through a newly created file in
  the destination directory and a same-directory rename. Relative symlinks with verified in-tree targets
  are preserved without traversal. External, unresolved, or conflicting links and nested mounts block
  the operation. These checks cover Retromind's operations and the initial state supplied to a vendor process.
  Before its portable games-drive mapping creates `dosdevices`, the Windows path creates `drive_c` and supplies
  missing `C: -> ../drive_c` and `Z: -> /` mappings. Wine creates these defaults only when it creates `dosdevices`
  itself; creating just the games-drive mapping beforehand can otherwise leave Wine unable to find Windows
  system files. Existing mappings and prefix data are preserved. Missing mappings from an earlier interrupted
  attempt are filled on the next explicit installation attempt; invalid existing mappings prevent installer
  startup with an explanatory result rather than being overwritten. This is not general prefix repair.
  Host Wine installer processes use the existing AppImage/portable-HOME environment sanitizer while retaining
  the selected Windows tree and Wine settings. GOG confirms explicit launch prefix overrides and rechecks the
  resolved tree before execution. Clean game installation rejects a target that contains the compatibility root
  or Windows tree, so the selected prefix cannot be removed by game-directory cleanup.
  A Windows setup attempt must pass the process outcome checks before its payload is accepted. For base-game
  installs and reinstalls, the selected package's GOG HashDB or the Inno file list supplies file checks.
  The Inno file list requires confirmation from the current setup log before treating a file discrepancy
  as an install failure. Missing or invalid required files trigger the same interactive System-Wine fallback
  as a process failure. Package verification and the
  unverified outcome for unsupported packages are described in [the GOG provider notes](gog-provider.md).
  Process exit and redirected-output draining use cancellation-aware `WaitForExitAsync`. For Windows setup,
  cancellation stops the direct launcher and selects individual child processes using a per-installation marker,
  observed parentage or the exact installer argument, and Linux pidfds. It excludes Wine infrastructure and
  reports detached processes that may remain. A Wine prefix can share a server with external applications, so
  there is no prefix-wide shutdown. Before each attempt the shortcut policy snapshots the affected directories.
  Cleanup removes only new entries with the exact prefix and a direct executable target in the installed game directory.
- `GogInstallerWorkflowService` coordinates the common base-game and DLC pipeline above those platform paths:
  resumable package download, throttled progress reporting, detailed file logging, clean-install preparation,
  execution, cancellation classification, and guarded staging cleanup. It reports plain results and log lines;
  `MainWindowViewModel` retains user confirmation, progress-window ownership, manual executable selection,
  media-item mutation, and persistence.
  `GogInstallService` owns the multipart transfer and staging evidence. It checks ownership and file
  observations before considering reuse. A verified complete part can be published without a request.
  `GogDownloadResumePolicy` evaluates the resume offset, range conditions and HTTP response without I/O.
  With a provider MD5, an incomplete part can resume without `If-Range` and the completed file must
  pass the provider check. Otherwise the saved request key, file identity, length and strong ETag
  must match before the service reads the prefix and verifies its digest. Without a provider MD5
  the final resource after redirects and the response validator must also match the checkpoint.
  Both paths require a complete matching byte range to append.
  A full response starts at zero. A rejected range can use the single retry without range headers.
  The service owns resets, cancellation checkpoints, byte limits and publication. Logical progress
  includes reused bytes while network progress counts newly written bytes in this package transfer.
  When a reset removes a recorded transfer, the service saves that change before the next request.
  The previous target and local content receipt remain in place, but the reset cannot reinstate
  their staging authorization. On retry, an older checkpoint naming only a missing pair of
  `.part` and `.part.identity` files for the same installer can be discarded in memory after
  checking the directory, job and package. All remaining file observations must still match.
  This exception applies only to download preparation. Cleanup and shared use require complete
  staging evidence. Installation uses the prepared source and its verified payload.
  An interrupted transfer with changed files stays protected when the queue restarts in a separate directory.
  Each installer-file response is limited while streaming to its checksum,
  HTTP, or product-catalog total when available and always to an absolute 64 GiB ceiling; a response that
  understates its length is stopped after the first excess byte and its partial file is removed. Checksum XML is
  likewise limited to 2 MiB while streaming before the existing DTD-disabled parser processes it
  - DLC installation and updates require the same owned, reachable base-game directory and a matching
    primary launch path. The workflow rechecks this evidence and library references after downloads,
    before the native MojoSetup repair, and before installer startup. MojoSetup repairs reject links,
    mounts and special files in the metadata tree, then publish only verified regular metadata files by rename.
  - Clean preparation writes the owned incomplete marker before deleting payload and uses the
    cancellation-aware deletion helper while preserving installer staging. An overlapping archive or download
    queue blocks cleanup. Queue-referenced files can defer optional cleanup and messages distinguish removed,
    already absent, retained, deferred and unsuccessful results. Interrupted installation
    leaves recoverable installer files and a base-game marker or DLC incomplete status for retry.

Winetricks follows the same application/infrastructure boundary. `EditMediaViewModel` resolves the effective
item/emulator environment and owns the process-log window, while `WinetricksService` owns prefix preparation,
portable C: and collision-free games-drive mappings, Proton/UMU fallback selection, command construction, process execution, and the
`winetricks.log` summary. The service receives plain request data and reports log lines through a callback; it has
no dependency on Avalonia views or view models.

### Winetricks results and diagnostics

`WinetricksService` receives the existing singleton `IErrorService` through DI. `RunAsync(request,
appendLog, cancellationToken)` returns the small, Winetricks-specific `WinetricksResult`: `Success`,
nullable `ExitCode`, `FailureCategory`, optional sanitized `ErrorMessage`, and derived `IsCancelled`.
Categories are `None`, `Preparation`, `ProcessStart`, `ProcessExecution`, and `Cancelled`; there is no
general operation-result framework. Exit code 0 is success; an actual nonzero exit is an execution failure.
Failure to obtain a started process is a start failure with no exit code, including missing/forbidden
executables and a null `Process.Start` result. Failures while observing an already-started process are
execution failures with an exit code only when it can be read reliably. Startup failures are reported
once at the execution boundary; the caller does not report the returned failure a second time.

Central diagnostic codes, all with component `WinetricksService`, are:

- `Winetricks.PreparationFailed` (`Error`): prefix/execution preparation failed.
- `Winetricks.StartFailed` (`Error`): process startup failed.
- `Winetricks.ProcessFailed` (`Warning`): a nonzero exit, process-monitoring failure, or failed process-handle cleanup.
- `Winetricks.PrefixMappingFailed` (`Warning`): optional drive preparation failed.
- `Winetricks.LogReadFailed` (`Diagnostic`): an existing `winetricks.log` could not be read.
- `Winetricks.LogWriteFailed` (`Diagnostic`): a process transcript could not be created, written, closed,
  or retained. This is an output failure and never changes the execution result.

Reports contain operation, effective runner type (`Wine`, `Proton`, or `UMU`), prefix path, and available exit
code. Process failures also include bounded sanitized verbs, a stderr tail, the relative transcript path,
transcript status, and its correlation ID. They never include a full environment or unredacted command-argument
context and request no dialogs.
The central writer remains responsible for persistent redaction. Sensitive environment values (including
inherited host credentials) and credential-option values are supplied as `SensitiveValues`. The text
callback and result messages are also sanitized using the existing redactor; trusted numeric exit metadata
keeps its existing `Exit code: ...` presentation. stdout/stderr still stream while the process runs, both
streams finish before normal result delivery, and a closed log observer cannot throw out of an output
callback and break monitoring. A failed redactor replaces failure details with a generic message; a failed
error service cannot change the result or prevent cleanup. Diagnostic logging never chooses retry or rollback.

Required prefix-directory failures return `Preparation`; the separate `PreparePrefix()` API diagnoses and
rethrows them so Generate Prefix retains its existing best-effort path-generation policy. Optional C:/games
drive failures are collected once per mapping preparation, including exceptions previously caught inside
`PrefixPathHelper`, without changing drive selection, preserving user mappings, or blocking execution.
The helper's optional failure callback leaves existing Wine/GOG callers and their fallback behavior unchanged.
The optional UMU `protonfixes` directory remains best-effort as before: an actual failure is diagnosed as
`PreparationFailed` with operation `EnsureUmuWinetricksDirectory`, but does not itself prevent execution.
Missing or empty summary logs are normal informational output. Reading an existing summary can fail without
turning a successful Winetricks execution into a failed result. Wine/Proton/UMU selection, portable paths,
prefix layout, fallback arguments, and host-environment sanitization are unchanged.

The shared `ProcessLogViewModel` has no failure status; the Winetricks UI therefore appends a clearly marked
`[ERROR]` completion line with category/exit code for failed results and adds no new dialog or shared status
contract. Success retains the existing presentation. The editor finalizes the log and resets both
`IsWinetricksRunning` and log `IsRunning` in `finally`, even after unexpected exceptions.

The existing process-log Cancel button is now enabled for Winetricks. The log token is captured before
showing the window, and both Cancel and the existing window-close `Dispose()` cancellation reach `RunAsync`.
A cancelled operation has a separate result, no start/execution-error report solely for cancellation, and a
`[CANCELLED]` completion line. Cancellation and monitoring failures attempt to kill the owned process tree,
reap it, and drain output; the cleanup wait is limited to five seconds. This is not an installer rollback:
changes already made to the prefix remain, interactive external windows may take time to disappear, and
detached/reparented Wine/UMU descendants or denied termination may survive. Cleanup problems are shown as a
warning in the text log. No new cancellation UI, global process tracking, automatic retry, or recovery
architecture is introduced. Folder-opening convenience behavior remains best-effort and unchanged.

### Winetricks process transcripts

Each prepared process attempt (including failed starts) gets a new GUID correlation ID and a UTF-8 JSON
Lines file at `AppPaths.DataRoot/Logs/Winetricks/winetricks-<id>.jsonl`. Pre-cancelled runs and preparation
failures that never reach a process attempt retain their existing result/report behavior without a transcript.
The portable root is resolved through `AppPaths`; central reports store the DataRoot-relative transcript
path, so the files can still be located after moving portable data. Start metadata records the correlation
ID, UTC time, effective runner, sanitized verbs, and prefix. Output records distinguish stdout/stderr;
the end record retains the actual exit code, success/failure/cancelled status, and truncation flag. The
prefix-owned `winetricks.log` and its existing UI summary are separate and remain unchanged.

`WinetricksProcessLog` is a local diagnostic writer used by `WinetricksService`, not another execution
service or logging dependency. stdout/stderr callbacks write complete records under a per-run lock and
continue delivering the existing live output independently of transcript failures or limits. The default
file budget is 1 MiB including metadata and a reserved end record; long individual output lines are limited
to 8 KiB of sanitized UTF-8 text before JSON encoding. Sanitized verbs are limited to 1 KiB and prefix
metadata to 2 KiB. Truncation is explicit, and output after the file budget is reached is omitted from the
file while live output continues. A normal completion closes and flushes the file before the failure report
links to it. A write/close failure can leave an incomplete transcript, which is identified in the central
context instead of being presented as a Winetricks execution failure.

At most 20 owned transcript files are retained. Creation and retention share a process-wide lock; oldest
inactive files (ordered by last-write time, with filename tie breaking) are deleted before a new file is
created. Active transcripts are never deleted. If all slots are active or retention deletion fails, the new
transcript is unavailable and execution continues; storage does not grow past the limit. Only filenames
matching Retromind's GUID transcript convention are managed; unrelated files are left alone. New Unix files
use owner-only read/write permissions.

For `Winetricks.ProcessFailed`, `StderrSummary` retains the last 16 nonblank stderr lines with a total
UTF-8 budget of 4 KiB, including the tail of a single oversized line. There is no `error` keyword filter:
Wine `err:`/`fixme:` output, warning formats, tracebacks, and otherwise unfamiliar stderr formats are all
eligible. It is a bounded tail, not a claim to infer the root cause; noisy trailing output can displace an
earlier message. The tail continues to update even after the file fills or becomes unwritable. `Verbs`,
`ProcessLogPath`, and `ProcessLogStatus` (`Written`, `Truncated`, `Incomplete`, or `Unavailable`) accompany
the summary. The same correlation ID appears in the central report, transcript filename, and start/end
records. Central records contain this summary, never the full stdout/stderr transcript.

Every process-output line and all metadata pass through the existing redactor **before** truncation,
serialization, or any file write. Known credential values from inherited/overridden environments and
credential arguments are removed even in free text; known multiline values also contribute individual
line fragments. Existing handling covers labeled URL credentials, URL userinfo, authentication headers,
JSON/key-value secrets, and command-line credentials. Redaction failure omits the content with a fixed
placeholder, never a raw fallback. Full environments and secret lookup values are never serialized.
Automatic redaction cannot recognize arbitrary unknown, unlabeled credentials, unrecognized credential
names, or every encoded/transformed or split secret. Such data should not be emitted by the invoked tool;
Retromind does not claim that arbitrary external output can be made secret-free by pattern matching alone.

Transcript creation/write/retention failures produce only `Winetricks.LogWriteFailed` diagnostics. Exit
code, cancellation, typed results, runner/prefix configuration, and UI notification policy are independent
of this writer. Correlation and the in-memory stderr tail remain available even if the linked file cannot
be written; abrupt process/application termination can still leave only a partial transcript.

## Runner management

Runner definitions are stored in `AppSettings` and selected through inheritance from emulator to media item.
`RunnerVersionService` owns external GE-Proton discovery, managed downloads, archive extraction, validation,
runner-kind inspection, and the safe removal of managed runner directories. `SettingsViewModel.Runners` owns the
editable UI state, registration, usage/replacement, confirmation, and persistence workflow. A completed managed
download is registered immediately, managed files require confirmation before physical removal, and display order
uses `MediaSortHelper.NaturalStringComparer` so numeric release segments sort naturally (for example, GE-Proton9
before GE-Proton10). Managed downloads are extracted into uniquely named staging directories and atomically renamed
into place; they are registered only after their Proton entry point and UMU tool manifest have been verified. An
explicit reinstall validates the replacement first and preserves the previous runner until the final atomic swap.
Installation, publication, cleanup, and removal accept only direct runner directories beneath
`Emulators/ProtonVersions`; every existing path component below the data root must be free of symbolic links so a
managed operation cannot be redirected outside that boundary. Symbolic links contained inside an otherwise valid
runner are removed as links and are not followed during recursive deletion. Before a selected runner is launched,
its persisted definition and files are checked again so removed, moved, or incomplete runners fail with visible
guidance rather than silently falling back to another runtime. GE-Proton downloads are streamed with a 1 GiB hard
limit even when the server omits or understates `Content-Length`. Before extraction, the TAR is inspected without
writing files and rejected if its declared payload exceeds 4 GiB or 100,000 entries; the validated archive is then
written by the framework TAR extractor rather than a custom extraction implementation. Release metadata is accepted
only from the fixed `api.github.com` repository endpoint. Each listed archive must have a matching `.sha512sum`
asset in the same official GitHub release; both asset URLs must match their tag and filenames exactly. Downloads use
manual, bounded redirects that accept only the original GitHub release path and GitHub's release-asset CDN, and the
archive must pass SHA-512 verification before it is parsed or extracted. Because the checksum and archive share the
same upstream release trust boundary, this detects corruption or inconsistent content but does not protect against
a compromise of the upstream publisher or GitHub release itself.

Emulator executable values without path separators remain command tokens resolved through the effective `PATH` at
launch time; explicit and portable-relative paths bypass that lookup. The emulator settings use the same resolver
to show the current concrete executable and whether it is PATH-dependent. Wine entry points additionally expose an
explicit, timeout-bounded version check instead of starting arbitrary emulator binaries automatically.

## Parental control as cross-cutting concern
Parental behavior is not isolated to one screen:
- tree visibility recalculation (`IsVisibleInTree`) on lock/protection changes
- current content refresh and fallback node selection when active node becomes hidden
- search view respects parental filtering
- node/item protection state propagation and auto-protect recalculation is debounced
- the parental lock is a local content-filtering and UX boundary, not a security boundary against users with
  access to the application files or persisted settings. Its password uses `SecurityHelper` with a fixed key by
  design so portable profiles continue to work across machines; this prevents casual plaintext inspection but
  does not prevent a determined local user from recovering the password or modifying the stored lock state

## Media model notes
- `MediaNode` and `MediaItem` both support asset collections and active-asset overrides
- node-level fallback toggles control whether node artwork participates in item display resolution
- `MediaItem.MediaType` models launch strategy (`Native`, `Emulator`, `Command`), not content taxonomy
- internal `Store.*` custom fields carry provider identity and installation state but are excluded from the
  user-facing custom-field list

## AppImage build environment

Packaging tools are prepared before Docker work or `.build-work/appimage` cleanup. `build/cache-appimage-tool.sh`
checks the existing ELF header and pinned SHA-256 on every reuse, or downloads into a unique temporary file
and publishes it atomically after verification. `build/build-appimage.sh` assigns checksum-addressed paths
under `.build-cache/appimage-tools/`, outside the disposable work directory. These two directories and generated
`bin`/`obj` directories at any depth are excluded from the Docker context. Tests, benchmarks and development
documentation are excluded from the application project and the Docker context. Runtime themes and
third-party notices and licenses are included in packaging. Failed tool preparation leaves
the preceding work directory and Docker cache untouched. The packaging-tool pins and BuildKit size limits
remain unchanged; the final prune override is independent of the builder's automatic GC configuration.

The pinned Debian/.NET toolchain is shared by independent application and runtime-bundle stages.
The application stage restores the self-contained Linux x64 packages using the project file and SDK
selection before copying the remaining sources. Publishing reuses that restore, including when
embedded ScreenScraper credentials force the assembly to be regenerated. The final AppImage builder
prepares VLC, archive readers, Butler and other runtime libraries without depending on application
sources. It copies only the completed publish directory from the application stage. This keeps
NuGet downloads, intermediate build files and application sources out of the loaded final image.

`build/appimage-environment.env` pins the Debian Bookworm OCI digest, signed Debian/security snapshot timestamps,
and the SHA-512-verified .NET SDK/runtime artifact. Normal builds reuse these values; only the explicit
`update-appimage-environment.sh` maintenance operation resolves and atomically publishes validated replacements.
The shared snapshot configurator selects HTTPS sources and disables APT retries before the first download.
`upgrade-bookworm-packages.sh` rejects incomplete index updates and requires installed `apt` and `libapt-pkg6.0`
versions >= 2.6.2 (DLA-4880-1 / CVE-2026-109518) before further package installation or lock publication. This also
gates the separate Comet, Legendary and final AppImage Docker stages. Initial HTTPS trust comes from the existing
immutable Rust image in regular builds and a read-only host CA-bundle input copied into the disposable update
container. No HTTP bootstrap or disabled TLS/signature verification is used; only snapshot `Valid-Until` expiry
is disabled. Older locks without the APT fix deliberately stop at the version gate instead of silently building.
These controls protect build-time package acquisition; they do not update the host OS or already released images.
Offline shell behavior, lock-publication failure paths and packaging-tool cache safety are tested with C#/xUnit
and command doubles in `tests/Retromind.Tests/Build`, including in the normal CI test run. The test project copies
the required production build scripts and pinned configuration into its output as `AppImageBuildFixtures`.
Tests run these scripts under Linux in isolated temporary directories, with per-process environments, fake
downloads and fake Docker/package commands. Standard shell utilities (including `setsid` for process-group
interruption tests) and `jq` are required. Real container validation remains part of environment updates.

### itch.io account and catalog

The AppImage pins the official Butler executable, its native libraries and their source notices. Retromind
starts the helper on demand for each account or catalog operation. The Linux launch helper applies `umask 077`,
parent-death supervision and a seccomp filter for `listen(2)`. Butler communicates through private stdio pipes
and can make outbound API requests. One operation lease covers opening and closing Butler and retiring its
account files. JSON-RPC is restricted to version, profile and catalog methods. Diagnostic streams and RPC
payloads stay out of application logging.

The OAuth authorization code arrives at the registered `/callback` path on a temporary numeric loopback port.
Retromind validates PKCE state and exchanges the code in memory. Users can also explicitly choose the personal
API-key form in Integrations. It clears the masked entry when submitted or dismissed and passes the credential
to the same `Profile.LoginWithAPIKey` RPC over private pipes. Only Butler persists the credential. An empty marker
inside the session directory records personal-key sign-in before Butler commits the profile. For older browser
sessions the marker is absent. This supports showing the method after a restart or during offline use.

Butler keeps one account in the private host state directory, chosen before portable HOME/XDG overrides. A cached
profile can still be used offline. Changing accounts or sign-in methods requires local sign-out. Local sign-out
retires the entire account directory including the method marker and SQLite sidecars and retries interrupted
retirement before opening it again. Server-side revocation is available in the user's itch.io account settings.
The portable library stores the itch.io Game-ID. Cached catalog evidence distinguishes download keys, bundle
membership, free listings and collections. Import and linking share the desktop picker and check identity across
the library.

Retromind requests `profile:me`, `profile:owned`, `profile:collections` and `game:view:uploads`. A live test with
those four scopes confirmed that Butler can list the account's collections. The contents endpoint returned HTTP 403
with the error `api key does not permit 'collection:view'` for both a public collection and an account-owned private
collection. The [third-party OAuth scope list](https://itch.io/docs/api/oauth#scopes) omits this scope. The picker
reports the access denial and still shows the owned and bundle titles it could retrieve.

The same catalog reads work for personal API keys, which itch.io issues with broad account access. A live test
confirmed that this method can read a public collection and the account's own private collection. The RPC allowlist
for catalog reads is the same for both sign-in methods.

When collection contents are available, Butler fetches upstream pages and Retromind follows the local RPC cursor.
Butler 15.32.0 caps refreshes at 2,000 games per collection, so the picker reports possible truncation at that limit.
The catalog merges all retrieved memberships by Game-ID. The picker starts on **All games** and filters the displayed
rows by collection without changing the selection. Bulk selection marks the eligible rows in the current view.
Confirming the selection imports the marked games, including any marked in other filter views. Old collection
preferences are ignored.

Imported or explicitly linked items keep collection IDs and access evidence from that import. Private collection
titles stay in the host cache and in the picker. Membership changes on itch.io never delete a local library item.

### itch.io package transfers and installation

The package picker uses Butler's read-only game, ownership and upload RPCs. The queue records the exact upload and
optional Wharf build, OS, account, private login session ID and target directory identity. The persistent session ID
retires with the account directory. Each transfer checks the active Butler profile and package again before using
SQLite to read that profile's key from Butler's pinned schema. SQLite opens read-only under the existing private
workspace lease and observes its WAL. Local sign-out cancels an active transfer and old jobs cannot authenticate
with a subsequent login. Only the API origin receives the Authorization header.

The package dialog confirms the full game folder before queueing. It suggests a free title-based folder under
`Library/itchio` and can choose a different parent with the system folder picker. It requires an unused game
folder and an existing parent, apart from the standard `Library/itchio` parent which it can create under the
verified library. The plan stores the confirmed path as data-relative when the portable-path preference applies,
or absolute otherwise. Its parent marker, inode and device identity must still match when the job runs. Extraction
directories are siblings of the final directory. The kernel's no-replacement rename protects existing
files even if the destination becomes occupied after confirmation. A missing or replaced parent holds the job for
that target. Older plans derive their original `Library/itchio/game-ID` path and continue in place.

The picker identifies external uploads by host and lets the user check a direct download or open the itch.io page.
Butler lists the host in the upload metadata. The pinned [itch.io Go client](https://github.com/itchio/go-itchio/blob/9da9e84dec25/endpoints_uploads.go)
resolves `uploads/{id}/download` separately from that metadata. Retromind authenticates only that API request for
the external download and accepts the API's JSON `url` or an HTTP redirect. After that handoff, the public
transport follows only HTTPS redirects and never returns to the authenticated API. Every new connection resolves
the destination and connects directly to a checked public address with normal TLS hostname verification.
Private, local and special-use addresses are rejected for IPv4 and IPv6. The external client uses no proxy,
cookies, authentication or referrer. HTML, login responses and unsupported payloads leave the browser and local
archive actions available. MEGA and Workupload remain browser flows.

A bounded prefix read checks the external archive before queueing. The transfer resolves the address again when it
runs and checks the actual response before writing new bytes. The queue stores the delivery mode and upload ID.
The install receipt and media editor record external provenance. Only a hash of the full final URL, including its
query, may enter a resume record. Renewed query parameters on an external host therefore force a fresh transfer.

For eligible Linux, Windows and HTML5 uploads, including hosted uploads, the user can choose an existing local archive
and explicitly confirm the game, upload, optional build and platform. The picker uses the same ownership checks
for access to the upload metadata. The queued local job runs without contacting Butler, itch.io or the file host.
Hosted uploads with inconclusive filenames get a bounded read of the authorized artifact prefix. Retromind checks
for ZIP, 7z and RAR container signatures or a valid TAR header in a raw, gzip, bzip2 or xz stream. Large
compression blocks can exceed the probe's byte limit. Wharf uploads use the declared build and full archive
endpoint. Native Linux packages are listed before other selectable packages and recognized versions are sorted
numerically within each group. All uploads remain visible.

The common Download Manager owns transfer interruption, rate limits, scheduling and the start of the critical
installation phase. itch.io keeps each download and its resume information under `State/Downloads/Itch/<job ID>`.
A verified legacy job directory moves atomically on the same mount or is copied into an unpublished directory and
synced before replacing the legacy location. The space reserve for downloading is checked on the staging volume.
The extractor checks its own reserve and expanded size on the installation volume. The verified itch.io Cloudflare
R2 mirror issues short-lived SigV4 GET URLs for both hosted and
Wharf packages. Only the six observed signature parameters on that mirror are excluded from the resource hash.
The origin, object path and other query parameters, including version and part selectors, still bind the identity.
Other URLs keep their full identity. Retromind checks the saved strong ETag and total size before sending `If-Range`
and validates the returned ETag, resource and exact `Content-Range` before appending. The mirror can return `206`
even with a mismatched `If-Range`. A denied range request to the CDN can resolve a fresh URL once. Any range that
cannot prove continuity is discarded and the restarted transfer is recorded in diagnostics. Partial records hold
hashes of resource identity and ETag, plus the total size. A pre-existing partial whose record used a different,
full signed URL needs a fresh transfer. A completed transfer has a SHA-256 record that the installer verifies.

A local-package job saves the source path and file fingerprint. It hashes and extracts through the same verified
read-only descriptor, checks the file and path again before publication, and never copies or removes the input.
A missing or replaced archive stops the job with a specific queue message. Managed job staging holds only the
installation work record in this case. The installation receipt stores the computed SHA-256 and manual provenance,
and the media editor identifies the package as manually supplied. The selected upload and build are user-confirmed
associations. The local SHA-256 verifies the bytes processed by Retromind. The same descriptor-based extractor
can later also consume packages supplied by an offline archive.

ZIP, TAR (raw, gzip, bzip2 and xz), 7z and single-volume RAR archives are extracted into a job-owned sibling
directory on the selected library volume. The archive reader process uses the AppImage's existing libarchive
runtime and a bounded address space. It emits data from an already-open file descriptor. Retromind writes only
regular files and directories through the same bounded, descriptor-relative path checks for all formats. RAR
also uses the bundled 7-Zip integrity check and requires a complete end record. Multipart and encrypted archives
are rejected. Retromind checks the local `.itch.toml` action paths, arguments and working directory, and uses
Butler's optional `launchTargets` report as a hint only after validating the extracted file's format and path.
`Launch.GetTargets` needs a Butler-managed cave. The standalone `butler configure` command also fixes file
permissions. Retromind performs bounded static inspection of its own extraction candidates and writes execute
permission only during publication. It can recognize straight-line shell wrappers that prepare the environment or
working directory and invoke a verified local ELF executable. Helper programs rank below game targets. An
unambiguous target is selected automatically, with an explicit manual-choice option in the package dialog.

Downloadable browser packages use the `html` platform. The bounded start-page scan checks local
HTML file structure, existing manifest hints and possible documentation. Manual packages can show
both native and browser targets. The original relative structure is installed with the selected
page and exact installation receipt. Replacement validates a retained page against the new
package or asks for a new target before publishing. Play verifies the installed receipt and safe
page again and hands the absolute local path to the standard Linux desktop opener as one
argument. The handoff has no tracked game process. Browser storage stays with the browser.

The launch target and credential-free receipt are published with the directory using a no-replacement rename.
The media item uses paths matching the confirmed installation path's portable or absolute form. The media editor
shows the resolved installation directory. Restart can recover that exact publication before touching any source
package. The Download Manager persists a cleanup request after the matching library installation has been saved
or after final cancellation. It releases the staged files after any active transfer has stopped and retries cleanup
after a restart if necessary. A pause or recoverable failure keeps the staged package. The extractor consumes a
verified local file, which can later come from a separately managed offline archive.

For settled itch.io jobs, the existing persisted cleanup request is acknowledged only after shared and legacy
work has been safely released. An absent historical default `Library/itchio` parent can also be acknowledged
when its absence is observed through the verified `Library` directory on the original data volume and no
shared work remains. An unavailable custom target, a replaced or linked parent, conflicting records or foreign
work remain pending. The queue checks its original lease before cleanup and persists the acknowledgement using
its existing durable save. Cleanup retry dates and diagnostic deduplication are per job and kept in memory.
The existing worker retries at 2, 4, 8, 16, 32 and at most 60 minute intervals, without delaying a newly settled
job. A restart reconsiders the saved requests immediately. Repeated failures of the same type, phase and reason
produce one warning per session until the cause changes, and a persisted successful release removes the retry state.

### itch.io update detection

The Download Manager's update search uses the same itch.io check as its background sweep. The existing
GOG and itch.io interval applies to successful checks, including after a Retromind restart. The sweep
is enabled by an active automatic-update mode. The per-game itch.io exclusion applies to manual searches
and scheduled checks. Manual and externally hosted package receipts are identified locally and do not
trigger provider requests. Confirmed newer releases use the existing game update badge and list. An archive
publication also reevaluates installations of the affected product, including multiple installations with
independent receipts. Selecting an update opens the existing package picker and preselects a provably newer
available archive generation when possible.

The installation receipt must match the item's game ID, receipt token, platform and installed package hash.
Each sweep opens one Butler session and reads fresh upload metadata once per distinct Game ID. A Wharf
comparison uses the exact Upload ID, platform and, where recorded, channel and architecture. Installed and
archived Wharf content use the same per-channel build-number and parent-build comparison. A possible
rollback or unknown build order needs a conscious package selection. Other uploads, including later historical
uploads for the same game, have no established chronological relationship to the installed upload.

New hosted installations retain the original catalogue size, filename hash, optional upload timestamp and
the hashed strong HTTP validator and resource identity, when available. The [pinned itch.io data model](https://github.com/itchio/go-itchio/blob/9da9e84dec25/types.go)
describes `updatedAt` as an upload metadata change that can include changes to the order or display name.
Only a strong ETag and total length on the same verified HTTP resource establish a current or changed
package representation. The optional probe requests bytes 0–0 to read response headers and closes the body.
A missing or weak validator, changed resource identity, absent baseline or ignored Range request leaves the
version unverified. Changed catalogue metadata is reported separately. A changed classic representation
can justify an archive download, while the software version order remains unknown. An ETag is scoped HTTP
evidence and does not provide a provider SHA-256 or identify the bytes in an independent offline archive.

The checker treats stale Butler data, missing permissions, temporary errors and removed uploads as separate
outcomes. Existing classic receipts without the original provider comparison fields remain unverified. The
check reads existing game directories and updates library metadata. Only an explicit package selection queues an
itch.io replacement. The selected platform and Wharf upload scope stay fixed. Receipts store credential-free evidence.

See the [deferred external filehost investigation](research/itch-external-filehosts/Entscheidungsbericht.txt)
for the MEGA and Workupload feasibility results.

### itch.io package replacement and recovery

An explicit update or reinstall pins the existing installation receipt, directory, platform and upload. Wharf
builds are selected from the authorized history of that upload, using the [provider's per-upload build endpoints](https://github.com/itchio/go-itchio/blob/9da9e84dec25/endpoints_uploads.go#L66).
The common queue stages and verifies the complete
package before it extracts the replacement into a job directory alongside the existing game. Versioned receipts
bind the package to the original files, directories, lengths, SHA-256 values and execute bits. File hashes are
collected while extracting. A legacy receipt supplies package identity only.

The replacement compares the previous originals, the current tree and the new originals. It adds user files and
modified originals that can be preserved to the candidate. A collision requires an explicit keep-existing,
use-package or cancel choice. Old originals absent from the incoming package can be dropped only after proving
that they are unchanged. Entries without an original-file proof are handled as user data. Preparation never writes
to the current game. Copying is limited to entries carried forward from the old tree, with a reflink where the
filesystem supports it. Retromind uses its store and launch guard, tracked gameplay sessions and visible executables
or working directories under the game path during finalization. It preserves the library's launch and runner settings.
If the saved executable or working directory would disappear, the user must choose a compatible package or adjust the
configuration. Existing user symbolic links are copied as links without traversing their targets. Archive links remain
unsupported. Mounted subtrees, hard links, special files and inaccessible entries stop replacement so that these
entries remain in the original installation.

Before publishing, Retromind flushes the candidate and a transaction record with both directory identities and
the observed old tree. One Linux `renameat2` exchange replaces the visible directory, then the parent directory
is flushed. Recovery recognizes the pre-exchange and post-exchange states by the directory and receipt identities.
It can rebuild a candidate before the exchange or finish the same library commit after it. The previous tree stays
in the job's temporary directory until the new library receipt is durable. Cleanup checks that the old tree still
matches its recorded state before removing it. The cleanup inventory permits already removed entries so a partially
completed cleanup can resume. An unexpected filesystem identity or a changed old tree stops automatic cleanup. A
filesystem without atomic exchange leaves the existing installation in place.

### itch.io uninstallation and retained files

The Store menu, media editor and BigMode system menu use the same removal workflow. **Remove game files**
is the default. It checks the original SHA-256, length and Linux permissions, and preserves changes and added
files. **Uninstall completely** requires a matching portable ownership receipt and separate confirmation of
the full path and permanent loss of game data. A legacy receipt can establish the folder association without
an original-file inventory. An unavailable or unverified folder can still be marked as not installed while
keeping its files. The operation guard blocks game launch and the queue's installation phase while removal runs.

Both modes can remove a separate, explicitly selected prefix. That option starts unchecked and requires a
matching Retromind V2 owner marker and an independent library reference check. Shared paths, mounted subtrees
and configured installer archive locations are protected. Complete removal and prefix removal only unlink
confirmed entries within their own trees. Symbolic links are removed as links, including Wine drive mappings.
Hard links and special files prevent complete removal. External archives remain outside the removal scope, and
a byte-identical manual source archive found inside the game tree is kept.

Retromind persists the confirmed inventory, ownership and volume identities to a journal under
`State/Downloads/Itch/` before touching the files. It moves files and empty directories individually into a
private work directory on the same volume and verifies the moved object before unlinking it. Unexpected or
changed entries are kept. A changed object is moved back without replacing any file at the original name.
If that path is already occupied, Retromind keeps both objects and stops. A new copy of the receipt on a
replacement directory or drive cannot authorize a resumed removal.

After an interruption, choose **Uninstall itch.io game** again to finish the saved plan. Game and prefix removal have separate progress records. A completed file
phase can be replayed while Retromind retries the library save. The journal is released after the new
library status is durable. A whole-system restart can resume when Retromind can verify the original
filesystem binding. If it cannot establish that binding, it leaves the remaining files in place.

A completely cleared installation directory can be removed. When user data stays, Retromind retains the
installation receipt as proof of the folder's association. The library stores that association separately
from installed status and offers the same path for a future installation. The replacement workflow treats
all retained game files as user data, including byte-identical collisions. Keeping the existing file
excludes it from the new original-file inventory. An absent or damaged folder receipt prevents automatic
reuse of an occupied folder. Runner settings, custom arguments, store identity and the library entry
survive removal.

### itch.io offline archive

**Upcoming in 0.2.6-alpha.** See the [user workflow](integrations/itch-io.md#offline-archive).

The itch.io archive reuses Retromind's central queue, package picker, scoped HTTP resume validators,
descriptor-based package reader, portable path helpers, space checks and atomic filesystem operations.
The GOG archive informed the separation of volume identity, the manifest and immutable package receipts.
Its manifests, installer variants, cleanup and backup contracts remain provider-specific.

The selected archive directory has its own marker and versioned manifest. Each archive order pins the
confirmed volume and publishes an immutable generation with a relative package path and a matching
receipt. An archive-only order uses a stable product key without creating a library item. An installation
can publish the same package before extracting it. Full package validation runs without writing an
expanded game. Wharf downloads use complete build archives.

Publication uses an unpublished directory on the archive volume. A queue-owned package can move on
the same mount. Between mounts Retromind verifies a staging copy before publishing it. A user-owned
source stays in place. Retromind uses a reflink for that source when the filesystem allows it. The receipt and package become visible together. The manifest is updated atomically
afterwards. A retry can recover a generation already published by the same queue order. Published
generations are retained by default. Optional predecessor removal requires explicit consent and an
unambiguous technical Wharf successor. Classic uploads remain outside automatic predecessor removal.
Local SHA-256 values describe the stored bytes. Only available scoped HTTP
validators and the provider's metadata describe the remote package. A manual association carries no
provider verification. The manifest and receipts store no account credentials or download URLs.
Manifests from version 2 onward can also point to existing packages registered in place by an explicitly
confirmed import. They keep the relative paths and record the origin as manual. The current V6 reader
accepts manifest versions 1, 2, 4, 5 and 6 subject to their layout and metadata checks.
Packages imported from outside the archive use the existing staging and publication procedure. Explicit imports
can reuse an existing receipt with matching content and association. An already registered path or digest with
conflicting content or association stops the import.

Manual itch.io archive imports use the same Download Manager and package verification,
extraction and installation services as provider downloads. A new local game can have a
stable GUID product key, with no provider game or upload ID. Existing provider products
retain their numeric keys. The V5 archive manifest can hold an optional association for
each manual generation, independently of the immutable package receipt, source path and
SHA-256 evidence. Association changes update only archive metadata. An install order
pins the immutable receipt and its source; a later metadata change does not invalidate
that order. Library entries for local itch.io products carry the internal archive product
key separately from the official store game ID. Free-form display versions are separate
from the installed SHA-256 revision and do not participate in update or cleanup decisions.

The V6 manifest opens valid in-place registrations from older versions. The external migration tool updates
older managed paths before the application can open them. Optional per-generation overrides
store display-only versions, including an explicit cleared value when a legacy immutable receipt carries a
manual label. The original offer remains on the receipt. Confirmed downloads of identical bytes in the same
variant reuse the existing generation and record the latest observed provider evidence separately. Local
file bindings avoid redundant digest reads, while changed or missing evidence requires a targeted check.
Managed packages use `<title>/<platform>/<version or Package>/<original filename>` relative to the itch.io archive with
collision suffixes and a durable job reservation. A descriptor-relative no-replacement rename publishes
the entire generation. Committed paths remain stable. The manifest limits are 16,384 packages and 64 MiB
of serialized UTF-8 metadata; writes enforce the byte limit before replacing the manifest.

Explicit archive update checks use the same authenticated Butler operation and fresh upload list parsing as
installed-game checks. They group archived variants by Game ID and keep the exact upload, channel and
platform. Known architecture tags must also agree. A completed Wharf build is ordered by its per-channel build number or an established parent
relationship. Legacy receipts without those fields can use bounded requests for the specific archived build.
Classic checks compare the confirmed upload size, comparable strong HTTP representation evidence and
filename/timestamp metadata. A metadata-only match does not establish a remote content digest.

The optional per-volume `.retromind-itch-updates.json` holds the latest successful online observation and
any later retrieval failure for each checked variant. Its account context is derived from the existing
random private session marker. It has a separate short write lease and bounded, atomic batch writes.
It is reconstructible and independent of the V6 content manifest. Every stored result is evaluated against
the usable current generations and their confirmed observations. The latest confirmation governs changed-offer decisions; the original receipt can additionally prove an exact prior build or scoped representation. A changed comparison basis is retained
only when the current content covers the checked offer or the remaining generations belong to the checked
basis. Manual association revisions retire checks after a reassignment. Display labels have no role in
comparison. Successful publication of a new or byte-identical generation can therefore satisfy a previously
observed offer immediately. The archive view presents the per-variant status and check time and updates
the existing shared filters. The explicitly started check runs for the lifetime of the desktop workflow,
supports cancellation. The check-only action updates the observed offers. The explicit check-and-download
action submits eligible confirmed archive updates to the existing persistent queue. Each order pins the
account session, variant, offered revision, archive target and check basis. A failed subsequent check can
preserve a visible observation while retiring its executable offer. Transfer rechecks authorization and
revision, then publication checks the current archive basis under its write lease. The queue indexes active
archive needs by technical source and target, including comparable classic validators. Matching library
orders can consume the archived package, and an independently requested archive order can publish from
an in-flight library transfer. Archive updates never initiate an installation.

Optional itch.io predecessor removal has its own explicit, initially disabled consent, bound to the confirmed
archive directory, marker, inode, filesystem and shared archive position. Settings restoration and archive
reconfirmation retire that authorization. An eligible future queue order pins the consent and a single previous
generation. Update orders already include the generation observation digest. Individually selected Wharf
downloads capture that digest when queued. The existing update comparison must identify a unique latest
predecessor of the same product, upload, platform, channel and architecture, with proven forward order and
no version conflict. Classic, external and manually added packages do not qualify. Identical bytes keep their
original generation and do not create a removal authorization.

The new generation and its outstanding predecessor relationship are committed together in the archive
manifest only after verified publication. Publication of a different generation or a confirmed reuse of bytes
of this variant invalidates earlier pending relationships. The existing download worker processes pending
relationships immediately after publication before opening the new package for extraction, on startup and
after relevant source consumers release their references. A combined job recovers its own registered
replacement generation by job ID, so that job no longer protects the separate predecessor.
It uses the common removal reservation, writer and reader leases, reference checks, archive removal executor
and external journal. A new transaction verifies the exact predecessor registration, current authorization and
both source files. Current recorded file bindings avoid complete content reads, while insufficient historical
bindings require a targeted hash of the package. Changes to a confirmed replacement, a superseded provider
observation or new consumers protect the predecessor. An interrupted original removal can be resumed under
the same authorization or its captured entries returned without a new unlink. Successful retirement removes
the corresponding outstanding record in the durable manifest commit. The same targeted archive publication
notification refreshes the archive and library offers. Cleanup errors leave the successful replacement and
download result intact. No completed removal history accumulates, and installed receipts remain independent
of the source package lifetime.

An installed-game receipt retains the confirmed build evidence and package SHA-256 independently from
provider observations. A newer compatible available archive source supplies the same update badge offline.
The update text identifies a local installation offer or a provider download requirement. Matching confirmed
bytes suppress redundant installation offers. Installation remains an explicit transaction using the existing
offline source pin and replacement guard.

Offline installation pins the archive volume, generation, stable source product and digest in the queued job. It uses a
read-only file descriptor, verifies the digest, and repeats the archive and file identity checks before publication.
The existing installer handles extraction, launch selection, and user file protection during a replacement.
Installation cleanup only applies to the installation job's own staging. Catalogue selection and fresh provider
downloads still require access to the relevant itch.io uploads. A final cancellation can leave an unpublished
directory if the archive copy or move already started. The archive view reads published manifest entries.

## Automated tests

`Retromind.sln` includes the `tests/Retromind.Tests` xUnit project. The main SDK project explicitly excludes
`tests/**/*.cs` from its own default compile items, and selected internal contracts are exposed to the test
assembly through `InternalsVisibleTo` rather than widening the production API.
The test suite targets Linux and CI runs it on Ubuntu.

The suite is risk-focused rather than UI-complete. It covers persistence recovery and restore behavior,
portable-path and prefix contracts, Winetricks prefix/command preparation, launch planning, import and multi-disc
rules, metadata matching, search, statistics, managed runner publication/removal, GOG authentication/install
safety, and the RetroAchievements account, hashing, catalog, progress,
badge, cache-migration, and bulk-identification services, plus Steam account discovery, API parsing, App-ID
resolution, progress caching, and privacy-safe achievement presentation, plus GOG gameplay API parsing, progress
caching, and shared presentation. Destructive filesystem tests use unique
`/tmp/retromind-tests-<guid>` roots, validate the exact target before cleanup, and avoid following symbolic
links. This includes dangerous system/application roots, ownership markers, symbolic links, Linux case
sensitivity, path containment, and persisted-library relocation.

Future coverage should stay risk-based and favor deterministic logic with low maintenance cost. The next
useful candidates should follow newly introduced high-risk boundaries rather than duplicate behavior already
covered below the view layer. UI tests should be added only where behavior cannot be verified through models,
helpers, services, or view models.

## Extending the app safely
When adding features, preserve these invariants:
- keep persisted paths portable and inside `DataRoot`
- keep library/settings writes atomic and non-concurrent
- never clear dirty state or report success after a failed persistence write
- never restore a non-empty backup over a valid empty primary library
- require explicit ownership evidence and symlink-safe containment before recursive deletion
- avoid UI-thread blocking in import/scrape/search/rebuild paths
- keep BigMode host/VM responsibilities separated
- do not bypass launcher/environment sanitization for host helper processes
- add focused regression coverage when changing destructive operations or other deterministic high-risk rules
