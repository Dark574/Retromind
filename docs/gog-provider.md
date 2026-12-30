# GOG Provider Implementation (Native, no gogdl)

[Documentation index](documentation.md)

Last updated: 2026-12-20

This document tracks the current state and target architecture of Retromind's native GOG integration.
It must be updated whenever implementation details, contracts, or security behavior change.

## Goal

- Remove runtime dependency on Heroic/gogdl for GOG integration.
- Build a native provider in incremental phases.
- Keep security strict: OAuth only (no custom credential fields in Retromind UI).

## Current status

Implemented (OAuth V1 core + library/node linking + install workflow with resume/detection fallbacks + update check/install baseline):

- Store abstraction interfaces
- GOG provider facade and service skeletons
- Offline verification, current-selection removal of assigned GOG installer sets, and automatic removal of eligible predecessors after durable archive publication. The current managed receipt format is V6. Interrupted current physical operations remain recoverable.
- Secret-store abstraction with:
  - Secret Service integration on Linux (via `secret-tool` / libsecret)
  - In-memory session fallback
  - Composite selection logic
  - AppImage behavior:
    - host `secret-tool` is preferred
    - bundled `secret-tool` is used as fallback when host tool is missing
    - keyring access is always host-context (no DataRoot/portable keyring storage)
- Functional OAuth core:
  - callback handling:
    - loopback listener for loopback redirect URIs
    - embedded OAuth dialog for non-loopback redirect URIs via WPE WebKit `NativeWebView` (automatic callback capture)
    - system browser and manual callback input if WPE is missing, initialization or loading fails, or the web process terminates
  - `state` validation and PKCE challenge generation
  - token exchange + refresh against `https://auth.gog.com/token`
  - access tokens with 30 seconds or less remaining are refreshed before API use
  - refresh-token persistence via `ISecretStore`
  - account probe via `https://embed.gog.com/userData.json`
  - loopback login timeout handling (prevents hanging command state when callback never arrives)
  - in-app OAuth hardening for non-loopback auth:
    - authorize URL host/path validation (`https://auth.gog.com/auth`)
    - redirect URI validation (absolute URI + allowlist policy for non-loopback)
    - callback URI must match expected redirect scheme/host/port/path (+ required static query params)
    - isolated per-login WPE data/cache directories that are deleted after the dialog closes
    - the first callback, cancellation or failure ends the attempt. Later web events cannot start a second sign-in.
- Read-only library fetch:
  - owned products from `https://embed.gog.com/account/getFilteredProducts` (paged)
- Initial UI wiring:
  - node context menu action `GOG-Spiele importieren` alongside the Steam and Epic imports
    - every node opens the scalable picker (search + filter + multi-select)
    - selecting all filtered titles imports the complete owned library into the chosen node
    - games already present in the target node are not added again
    - newly created GOG entries reuse existing metadata/assets from already linked items with the same `Store.GameId`
  - GOG-linked items expose their applicable install/reinstall, update, and uninstall actions in the media editor;
    store changes are applied immediately, while staged metadata remains untouched and changed launch settings are
    reloaded after a successful action
- Localization:
  - all newly introduced GOG UI texts/messages are backed by `Resources/Strings.resx` and `Resources/Strings.de.resx`
- UI dependency:
  - `Avalonia.Controls.WebView` is used for embedded OAuth authentication dialogs
  - Linux runtime prerequisite for embedded OAuth: WPE WebKit with offscreen-renderer support
  - the WPE renderer works independently of Retromind's Avalonia X11/Wayland backend
  - [WebView 12.1.2](https://github.com/AvaloniaUI/Avalonia.Controls.WebView/releases/tag/12.1.2) supports modern and legacy host WPE APIs. The dialog uses shared memory (`Shm`) for rendering.
  - the historical [WPE runtime compatibility analysis](gog-wpe-runtime.md) describes the 12.1.1 API mismatch and Bookworm constraints
  - WebKitGTK is not used by the GOG authentication flow
- Performance/UX:
  - owned-games fetch is cached in-memory for a short TTL to avoid repeated full pagination on consecutive imports
  - long-running GOG import/picker preparation shows wait cursor feedback
  - background update checks use per-item due times and pacing with auth-state caching and in-flight guards
- Optional GOG Galaxy services:
  - completed, directly tracked sessions of linked GOG games are submitted to the gameplay API in whole minutes
  - sub-minute, canceled, delegated, and test launches are not submitted
  - failed submissions use a bounded account-separated retry queue without persisted tokens or plain Galaxy IDs
  - playtime submission is owned by Retromind and does not depend on Comet or publish GOG Presence
- Install/launch wiring (first functional step):
  - GOG-linked items without launch config are now treated as installable from the main Start action
  - Start button label switches to Install for those items
  - install dialog supports:
    - install path selection
    - platform selection (Linux/Windows installer)
    - Wine/Proton runner selection for Windows installer mode
  - installer metadata and download are resolved via native GOG API endpoints:
    - free space is checked before base-game, update, reinstall and DLC downloads; resumable staging data is credited and uncertain installed-size estimates require confirmation
    - `https://api.gog.com/products/{id}?expand=downloads`
    - `https://api.gog.com/products/{id}/downlink/...`
    - Retromind resolves every declared installer part before accepting the package. Bearer-authenticated
      downlink requests are restricted to `https://api.gog.com`.
  - installer download now supports retry reuse:
    - completed installer files are reused
    - partial downloads are persisted as `.part` files and resumed with HTTP Range when supported
    - fallback to full redownload if Range is not honored by the server
    - GOG checksum XML metadata is resolved alongside each installer downlink
    - before promotion, completed and resumed files are checked against GOG's `total_size` and whole-file MD5 where supplied
    - invalid cached files are redownloaded once; downloads without checksum metadata use the completed HTTP response length
  - installer execution now opens a process log window (stdout/stderr + exit code)
  - Windows installer robustness hardening:
    - fresh Windows installer execution uses system Wine resolution (`wine`/`wine64`) through `EmulatorResolverHelper`
    - if an existing prefix has already been converted to Proton, later updates and DLC installers repair relocated
      Proton runtime links before invoking the installer through the usual system Wine
    - missing system Wine is rejected before installer metadata resolution or download; the selected Wine/Proton runner remains the runtime used after installation
    - execution path now evaluates multiple `.exe` installer candidates (architecture-aware preference + fallback order)
    - Inno argument handling now uses profile fallback (`/SP- /SILENT /NOGUI /SUPPRESSMSGBOXES /NORESTART /DIR=... /LOG=...`, with less-silent fallback profile)
    - Windows base-game installs and reinstalls can check the file list from the selected package using `7zz` for RAR data parts or `innoextract` for supported Inno packages. The AppImage supplies both readers and prefers them to copies on `PATH`. Other builds can use host `7z`/`7zz` and `innoextract`. Included license notices are under `usr/share/doc/retromind/Licenses` in the AppImage.
    - GOG HashDB verification reads package metadata without unpacking the game again. It checks required paths and sizes, verifies the installed HashDB, and compares MD5 for required files whose size and timestamp stayed the same across the attempt. Set `RETROMIND_GOG_VERIFY_MD5=1` when starting Retromind to check every expected HashDB file's MD5 during an installation.
    - With multiple Inno language variants, Retromind reads language-filtered lists and uses a GOG HashDB only when the applicable variants agree. Empty HashDBs carry no game file requirements. When no usable HashDB is available, Retromind checks file sizes and hashes from the supported Inno package's lists. It excludes non-game locations, temporary files, prerequisite installers and uninstaller files. GOG setup helpers in the top-level `__support/` directory are excluded even when setup logged copying them to the game folder.
    - The Inno check allows the package's language-specific sizes and hashes for each path. A path that may belong to another language or an optional component remains unverified when it cannot be matched. An unexplained discrepancy in a file confirmed by the current setup log can trigger the interactive fallback.
    - When the package declares supported GOG file or folder copies, verification uses the current setup log and package metadata to determine the expected destination and checksum. This also covers files added by those copies and applies to both Inno and HashDB checks. Unresolved actions prevent a fully verified result. The log reports how many files were inspected, verified directly, or verified as copies, with missing files, unexplained discrepancies, and unchecked entries listed separately. Updates and DLCs retain their existing workflow.
    - Windows installer logs include diagnostics (runner env snapshot, prefix `dosdevices` mappings, installer candidate metadata, and per-attempt process outcome)
    - Windows package download now keeps all installer files (no heuristic file pruning) because some GOG installers require companion payload files next to the selected setup executable
  - launch mapping after install now uses layered detection:
    - parse local `goggame-*.info` `playTasks`
    - fallback to account `gameDetails` `playTasks` from `https://embed.gog.com/account/gameDetails/{id}.json`
    - fallback to filesystem heuristics (`start.sh`/script candidates on Linux, filtered `.exe` candidates on Windows)
    - final fallback: manual executable picker dialog
    - automatic metadata detection is isolated in `GogLaunchDetectionService`; executable and working-directory
      paths read from metadata cannot escape the selected installation root
  - if mapping succeeds, item launch config is updated and the Start action switches back to launch behavior
  - if mapping still fails, install completes but manual launch config is required
  - when portable paths are enabled, an install root inside `DataRoot` is stored DataRoot-relative in
    `Store.InstallPath`; legacy and intentionally external absolute install paths remain supported
  - installer fingerprint is persisted after install (`Store.InstalledVersion`, `Store.InstalledInstallerSignature`)
  - installer download and execution now support user cancellation:
    - process log window includes a Cancel button for aborting downloads and installer runs
    - cancellation propagates to HTTP downloads and terminates running installer processes (including child trees)
    - closing the log window during an operation triggers cancellation
    - staging data (including partial `.part` downloads) is preserved after cancellation for seamless resume
- Update check/install wiring:
  - non-interactive checks on eligible selection and a five-minute sweep for due installed GOG titles
    while automatic updates are enabled
  - completed checks have a 24-hour interval. The next attempt is due after 15 minutes for a failed installer
    request, 30 minutes without a usable session, or one hour if the installer could not be found
  - Secret Service authentication checks are serialized and executable availability probing never opens the wallet
  - `Store.UpdateAvailable` retains a previous update when the check cannot establish a comparison.
    `Store.LastUpdateCheckUtc` records the last completed check. `Store.LastUpdateCheckStatus` and
    `Store.UpdateRetryAfterUtc` track the latest outcome and any pending retry
  - a cover indicator is shown in the media grid and global search when an update is available
  - update actions in the item context menu and media editor run the existing installer flow
  - after a successful main-game update, every DLC previously installed through Retromind is reapplied with
    its current offline installer for the installed platform; uninstalled owned DLCs are not added
  - update actions always install in place and do not expose the destructive `Clean install` option;
    first installs and explicit reinstalls retain that option and its existing default
  - explicit reinstalls also reapply every previously installed DLC; clean reinstalls first require the existing
    ownership/path-safety confirmation and delete the contents of the managed game folder, including mods and unmanaged files,
    while preserving a separate Wine/Proton prefix
  - the clean-reinstall dialog offers a collapsed, scrollable checklist of previously installed DLCs; all are
    selected by default, and only the selected subset is restored. Updates and in-place reinstalls force the full
    installed set because omitting an installer cannot remove payload files from an existing game directory
  - DLC failures do not stop later DLCs, remain visibly pending through the update indicator, and are reported
    in the shared installation log
  - the main install dialog's staging-data choice is inherited by automatic DLC reinstalls, so their downloaded
    packages are retained or removed consistently with the main-game package
  - manual DLC installation and update offers the same cleanup choice; retained packages remain below
    `.retromind-gog-installers/dlc/<product-id>/<platform>` and the exact directory is written to the install log
- Uninstall wiring:
  - dedicated uninstall action for installed GOG items
  - physical deletion runs before metadata cleanup (metadata is only cleared after successful deletion phase)
  - install-root deletion safety policy:
    - stored relative install paths are resolved against the current `DataRoot` before validation or deletion
    - relative paths escaping `DataRoot` are rejected; legacy external absolute paths continue through the
      normal ownership-marker safety checks
    - hard block for dangerous targets (filesystem root, home, common Linux system paths)
    - `DataRoot` and `LibraryRoot` themselves are never deletable
    - for concrete install folders (inside or outside portable roots), deletion requires a valid `.retromind-install.json` ownership marker matching `ProviderId`, `StoreGameId`, and `MediaItemId`
    - if install folder is already missing, uninstall proceeds with metadata cleanup only
  - prefix deletion safety policy:
    - relative prefixes are resolved against `LibraryRoot` and normalized via `Path.GetFullPath`
    - deletion is allowed only for strict subdirectories of `LibraryRoot` (never `LibraryRoot` itself)
    - prefixes resolving outside `LibraryRoot` are skipped for safety, and prefix metadata is preserved for manual cleanup
- DI registration in app startup

## Implemented structure

### Models

- `Models/Stores/StoreAuthState.cs`
- `Models/Stores/StoreAccountInfo.cs`
- `Models/Stores/StoreGameRecord.cs`

### Store abstractions

- `Services/Stores/Abstractions/IStoreAuthProvider.cs`
- `Services/Stores/Abstractions/IStoreLibraryProvider.cs`

### Security layer

- `Services/Stores/Security/SecretKey.cs`
- `Services/Stores/Security/ISecretStore.cs`
- `Services/Stores/Security/SecretServiceSecretStore.cs` (Linux Secret Service via `secret-tool`)
- `Services/Stores/Security/InMemorySecretStore.cs`
- `Services/Stores/Security/CompositeSecretStore.cs`

### GOG provider

- `Services/Stores/Gog/GogProvider.cs`
- `Services/Stores/Gog/GogLibraryService.cs` (owned-games fetch implemented)
- `Services/Stores/Gog/GogInstallService.cs` (installer metadata + downlink resolution + package download)
- `Services/Stores/Gog/GogLaunchDetectionService.cs` (installed launch metadata + filesystem fallbacks)
- `Services/Stores/Gog/GogInstallerProcessService.cs` (process execution, cancellation, shims + diagnostics)
- `Services/Stores/Gog/GogInstallerExecutionService.cs` (platform-specific installer workflows)
- `Services/Stores/Gog/GogInstallerWorkflowService.cs` (shared download, logging, clean-install + execution orchestration)
- `Services/Stores/Gog/GogInstallSpaceService.cs` (download-space enforcement and conservative installation-space estimates)
- `Services/Stores/Gog/GogInstallPayloadTracker.cs` (installer payload change detection)
- `Services/Stores/Gog/GogArchiveManifestStore.Downloads.cs` and `.Remove.cs` (durable publication and automatic predecessor removal)
- `Services/Stores/Gog/GogArchiveManifestStore.RemovalPlan.cs` and `.Removal.cs` (current manual selection and retirement)
- `Services/ArchiveRemoval/ArchiveRemovalExecutor.cs` (common physical removal and recovery)
- `Services/Stores/Gog/GogArchiveManifestStore.Suppressions.cs` (durable negative cleanup permissions)
- `Services/Stores/Gog/Auth/GogAuthService.cs` (interactive sign-in + refresh implemented)
- `Services/Stores/Gog/Auth/GogOAuthClient.cs` (authorize URL + token/account HTTP flows implemented)
- `Services/Stores/Gog/Auth/GogOAuthLoopbackListener.cs` (callback listener implemented)
- `Services/Stores/Gog/Auth/GogPkceService.cs`
- `Services/Stores/Gog/Auth/PkceChallenge.cs`
- `Services/Stores/Gog/Auth/GogTokenSet.cs`
- `Services/Stores/Gog/Auth/OAuthCallbackResult.cs`

### GOG UI / binding

- `ViewModels/MainWindowViewModel.Import.cs`
  - `ImportGogAsync` (picker flow for every target node)
  - embedded in-app OAuth callback capture with WPE availability check and system-browser fallback
- `Views/GogAuthenticationView.axaml`
- `Views/GogAuthenticationView.axaml.cs`
  - WPE `NativeWebView` login window with automatic callback capture and integrated cancellation
- `Views/GogBrowserCallbackView.axaml`
- `Views/GogBrowserCallbackView.axaml.cs`
  - fixed-size system-browser fallback dialog with callback validation, browser reopen, and integrated cancellation
- `ViewModels/MainWindowViewModel.Command.cs`
  - localized menu label and command for `GOG-Spiele importieren`
- `Views/MainWindow.axaml`
  - GOG entry in the node's regular import submenu
- `ViewModels/GogPickerDialogViewModel.cs`
- `ViewModels/GogInstallDialogViewModel.cs`
- `Views/GogPickerDialogView.axaml`
- `Views/GogPickerDialogView.axaml.cs`
- `Views/GogInstallDialogView.axaml`
- `Views/GogInstallDialogView.axaml.cs`
- `ViewModels/DesktopGogWorkflow.Import.cs` (desktop sign-in, picker, and import preparation)
- `ViewModels/DesktopGogWorkflow.Install.cs`
- `ViewModels/DesktopGogWorkflow.Updates.cs`
- `ViewModels/DesktopGogWorkflow.Operations.cs` (desktop install, update, reinstall, and uninstall actions)
- `ViewModels/MainWindowViewModel.Command.cs`
  - uninstall command wiring for GOG items
- `ViewModels/ProcessLogViewModel.cs` (long-running process log, cancellation, and lifecycle management)
- `Views/ProcessLogView.axaml` (installer progress/log UI with Cancel and Close handling)
- `Views/ProcessLogView.axaml.cs`

### DI registration

- `App.axaml.cs` registers:
  - `ISecretStore` as `CompositeSecretStore(SecretServiceSecretStore, InMemorySecretStore)`
  - `GogProvider`
  - `IStoreAuthProvider` and `IStoreLibraryProvider` mapped to `GogProvider`

## Security contract

Required behavior for native GOG auth:

- Use OAuth authorization flow only.
- Do not implement username/password input fields for GOG credentials in Retromind forms.
- For non-loopback redirect URIs, use embedded OAuth through a WPE `NativeWebView` with isolated per-login data/cache directories that are deleted when the dialog closes.
- Fall back to the system browser with manual callback capture on embedded sign-in failure. Closing or cancelling the dialog ends sign-in without opening a browser.
- Validate authorize endpoint before opening auth UI (`https://auth.gog.com/auth`).
- Validate `state` on callback.
- Use PKCE where supported.
- Refresh access tokens before API use when their remaining lifetime is 30 seconds or less.
- Never write OAuth tokens to `app_settings.json`, library JSON, or logs.
- Prefer Secret Service for persistent refresh token storage.
- Secret Service execution path is constrained to trusted host executable locations (and bundled fallback in AppImage).
- Portable mode must not store OAuth secrets in `DataRoot`; Secret Service access remains host-based.
- If Secret Service is unavailable, use session-only in-memory storage.
- Uninstall operations must enforce path safety checks before recursive deletion.
- Install-root deletion outside trusted roots requires a valid Retromind install marker (`.retromind-install.json`) with matching ownership fields.
- Prefix deletion must stay inside `LibraryRoot` strict subdirectories; out-of-root prefixes are not auto-deleted.
- OAuth runtime config is environment-variable overrideable:
  - `RETROMIND_GOG_CLIENT_ID`
  - `RETROMIND_GOG_CLIENT_SECRET`
  - `RETROMIND_GOG_REDIRECT_URI` (accepted values are loopback HTTP, or `https://embed.gog.com/on_login_success...`; loopback uses local listener, non-loopback uses embedded OAuth callback capture)
  - `RETROMIND_GOG_FORCE_BROWSER_LOGIN=1` (forces the system-browser callback flow for testing or WPE troubleshooting)

## Planned phases

1. V1 read-only:
   - interactive browser OAuth
   - token refresh
   - owned games fetch
2. V2 install/update:
   - installer flow and path integration (implemented baseline)
   - checksums, resume strategy, and user cancellation support (implemented baseline)
3. V3 parity/comfort:
   - updates/patches
   - optional achievement and playtime features (implemented baseline)
   - optional cloud-save features (if API feasibility is confirmed)

## Open items

- Extend library mapping (genres/artwork/store URLs) and stabilization around API edge-cases.
- broaden install robustness:
  - finer-grained installer log output buffering/throttling
- broaden update flow ergonomics:
  - progress/cancel UI dedicated to update checks
  - richer update state model (`unknown` vs `available` vs `up_to_date`) in UI
- Decide whether the fallback public OAuth client defaults remain or become explicit user configuration.

## Update function design (implemented baseline)

### 1) Installer identity and local file integrity

A successful base-game install records the trimmed installer version in `Store.InstalledVersion` and the
package fingerprint in `Store.InstalledInstallerSignature`. It records the normalized installer language in
`Store.GogVerifiedInstallerLanguage` if the language is present and every installer file has a provider MD5. Update checks resolve the
package for the installed platform from the GOG product, downlink and checksum responses.

| Fingerprint | Inputs and use |
| --- | --- |
| Legacy base-game hash, including 0.2.4-alpha | SHA-256 of case-insensitively sorted filenames and their catalog sizes. Each line contains the trimmed filename, a pipe, the catalog size when present, and a newline. Existing library values remain readable. The same calculation also finds older archives. |
| `gog-v2:<SHA-256>` | Uppercase hexadecimal SHA-256 of UTF-8 JSON with the product ID, platform, normalized language, and file entries sorted by filename using ordinal comparison. Each entry contains the filename, expected size, and MD5 when present. Language is trimmed and lowercased. The checksum document's `total_size` takes precedence over a catalog size. The version is stored separately. Provider identity requires an MD5 for every file of a nonempty package. |
| DLC `catalog-v1:<SHA-256>` | Hash of sorted pairs of catalog downlinks and sizes. DLC comparisons can also use a separate verified provider signature. The catalog hash describes the catalog response. |

These fingerprints describe installer metadata. Before publishing a download, the transfer checks the received
length and whole-file MD5 against the available values. In the absence of
complete provider checksums, a prepared payload can carry a local SHA-256 receipt. That receipt identifies the
previously captured local files and supports later reuse after verification. [Fingerprint calculation](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogInstallerFingerprint.cs) · [Expected size and byte checks](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogInstallService.cs#L37) · [Local payload receipt](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogInstallerPayload.cs)

### 2) Base-game update decisions

| Result | Evidence and published state |
| --- | --- |
| `available` | Both versions are nonempty and differ after trimming and case-insensitive comparison, and the selected installer language agrees with the stored verified language or no verified language is stored. A changed package can also qualify at the same or unknown version when current provider MD5s are complete, the stored signature has valid `gog-v2:` form, and its verified language matches the selected installer. These checks detect differences in comparable versions or packages. |
| `up_to_date` | The resolved package has complete provider MD5s, its fingerprint matches the installed one, and any stored verified language agrees. The check clears the base-game update flag and target revision and records the normalized language when supplied. |
| `identity_legacy` | A complete current offer is available, but a legacy filename-and-catalog-size hash cannot establish the exact installed revision. |
| `identity_installed_missing` | A complete offer exists, but the installed signature is missing or unusable. |
| `identity_language_unknown` | The installed signature differs from the complete offer and the language of the installed installer has not been verified. |
| `identity_language_mismatch`, `identity_provider_language_missing` | The provider language differs from the stored language or the provider does not supply the language required for comparison. |
| `identity_unverified` | The offer lacks complete provider checksums and no comparable change has been established. |
| `no_baseline` | The installed version and signature are both missing or blank. |

All unverified and no-baseline results preserve a previously true `Store.UpdateAvailable` and its saved target revision, if any.
Without a prior update they publish a false flag and clear the target. An unavailable session, missing installer,
or failed request records a retry without changing the prior flag or target. A check leaves the installed version
and signature intact. Installed DLCs are evaluated separately. An unsuccessful catalog check or an ambiguous
DLC comparison preserves a previous DLC flag. [Base-game rules](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogUpdateCheckService.cs#L217) · [Desktop publication](https://github.com/Dark574/Retromind/blob/main/ViewModels/DesktopGogWorkflow.Updates.cs#L196) · [DLC comparison](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogDlcUpdateComparer.cs)

Blank stored languages are treated as unknown. For an installed v2 fingerprint with a missing language, a
read-only lookup of provider receipts in the assigned product directory on the confirmed archive can
recover the language when the complete fingerprint agrees exactly. The installed signature remains intact.
This also permits comparison with a subsequent offer in the recovered language. An unavailable archive
allows the independent online check to proceed. A freshly verified, unambiguous archive offer can supply
the current provider metadata within the shared 15-second account-bound observation window. The library
still evaluates its own installation fingerprint. Matching version labels or legacy catalog hashes alone
cannot establish that the archived installer was used for the installed game. The archive's stored update
status supplies no installation evidence. Missing installers and failed or invalid checksum requests receive
specific messages and the existing retry intervals.

### 3) Target revisions, queue and older archives

An `available` result supplies a target revision, the SHA-256 of the normalized version, a newline, and the
current package fingerprint. The desktop workflow checks that the same library item and installation are still
current before publishing `Store.AvailableRevision`, notifying the Download Manager and scheduling a library save.
Automatic queueing requires an enabled automatic-update mode, an eligible managed installation and a known target
revision. Startup also offers already marked items with saved target revisions to the queue. A known update lacking
a revision can be checked early to resolve one. The persisted queue suppresses duplicate active requests and
repeated automatic requests for the same revision. A retained flag alone cannot supply a missing target. The
worker resolves the package again when it handles a job. [Desktop queue wiring](https://github.com/Dark574/Retromind/blob/main/ViewModels/DesktopDownloadWorkflow.cs#L89) · [Queue deduplication](https://github.com/Dark574/Retromind/blob/main/Services/Downloads/DownloadManagerService.cs#L339) · [GOG job processing](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogQueuedDownloadService.cs#L11)

Archive lookup can still locate older product/platform/revision directories and revision-specific conflict folders.
The legacy revision uses the same version-and-newline calculation with the legacy filename-and-catalog-size
hash. The located files must still pass the applicable byte checks or match a verified prepared-payload receipt.
The old archive key serves as a lookup candidate. [Archive key](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogInstallerArchive.cs#L122) · [Archive verification](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogInstallService.cs#L1395)

### 4) Update execution flow

Update execution reuses the existing install pipeline:

1. resolve current remote installer package
2. download into existing staging root (`.retromind-gog-installers/...`) with resume support
3. execute installer with same silent flags / runner policy
4. rerun launch mapping detection
5. persist the installed package's version, fingerprint and verified language when available
6. resolve the current owned-DLC catalog and reapply every DLC that was installed before the main-game update
   using the current platform package
7. persist each successful DLC fingerprint independently; unavailable, failed, or cancelled DLC updates keep
   the aggregate GOG update indicator active

Operationally this remains a reinstall-over-existing-target flow, surfaced through the dedicated update actions
in the item context menu and media editor. Reapplying installed DLCs is intentional because GOG republishes its
offline DLC installers alongside main-game updates; merely leaving the older DLC payload in place can create a
mixed-version installation.

The separate **Reinstall** action uses the same current main-game and DLC packages but may additionally perform a
clean installation. This destructive option is never available through **Update**. Before cleaning, Retromind
shows the exact managed game directory and requires confirmation; the folder contents are removed, but a separate
Wine/Proton prefix and its Winetricks changes are preserved. For a clean reinstall, the user may choose which
previously installed DLCs are restored; the default remains all. An in-place reinstall forces every installed DLC
because skipping its installer would not remove the existing payload.

### 5) UX/API shape

- `GogProvider` advertises the `Update` capability.
- Main action button states:
  - `Install` (not installed)
  - `Play` (installed, regardless of update state)
- A detected update enables the dedicated update actions and the cover indicator.
- Eligible selections trigger a non-interactive check when due. With automatic updates enabled, a background
  sweep also checks due installed titles every five minutes.

## Offline installer archive

**Upcoming in 0.2.6-alpha.** This section describes the expanded archive workflow in the development branch.
The published [0.2.5-alpha release](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha) has basic
archiving and installer reuse. See [the user guide](integrations/gog.md#offline-installer-archive) for the
release boundary and rollback guidance.

The archive uses the signed-in GOG account library and its product and base-product IDs. It works independently
of Retromind library items, store links, and installation state. The central manifest records folder and
installer-set assignments against a confirmed archive marker. Base games and DLCs can use the same folder and
keep their own installer sets and product IDs. Assignments grant no installer verification or removal rights.
[Manifest and assignment store](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveManifestStore.cs) · [Archive identity](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveVolume.cs)

The import preview uses local file metadata and catalog names for suggestions. Its targeted review reuses
catalog results and retains completed suggestions when access is interrupted. Verification works on concrete
installer sets and requires stronger evidence. Unchanged, fully recorded sets and ignored sets are skipped
before online verification. Publication checks the current assignment and ignore list under the archive lease.
When the current manifest binds a complete managed package in a version directory, its receipt can be
represented by the confirmed installer row in the import preview. For folder-only assignments, this also
keeps the empty parent folder from repeating the same confirmation. Each installer version retains its own row.
Assignments with both folder scope and explicit installer bindings retain their independent folder rows.
The archive overview remains the place to edit folder assignments. Receipt problems, changed or missing
installer files, and independent folder evidence remain available for review. Full content verification is a
separate archive check.
Per-set findings distinguish unexamined paths from examined files and keep findings for other sets of the
same product. The routine library check reads metadata only. Explicit offline integrity checks compare the
installer bytes with the local SHA-256 values in their receipts. Current GOG availability and provider evidence
remain separate from local integrity.
[Pending verification](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveInventory.PendingVerification.cs) · [Publication](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveManifestStore.Packages.cs) · [Offline integrity](architecture.md#library-health-check)

GOG package receipts in both schema 2 and schema 3 can predate the recorded Unix permission bits.
For local diagnostics, import preview, and detection of already recorded installers, an absent
`fileIdentity.mode` skips the permissions comparison alone. The comparison still checks size, mtime
and ctime with nanoseconds, file identity, and any recorded source directory identity. Historical mount
IDs are normalized only when comparing with the confirmed archive. Filesystem checks still enforce
the current mount boundary, regular file type, and single link. Offline integrity checks compare the
bytes with the recorded SHA-256 before classifying metadata differences.

Backup and restore preserve an absent mode even when an older receipt has to be rewritten. Explicit
permission bits, including `0000`, remain exact comparison values. A zero written by an older rewrite
that lost field presence is indistinguishable from an observed zero, so a mismatch remains visible.
Invalid modes make the receipt unreadable. Current file handles, publication checks, and removal
checks continue to use their strict file stamp comparisons. The cleanup decision document has its
own serialization and authority checks.
[Recorded installer stamps](../Services/Stores/Gog/GogArchiveRecordedFileStamp.cs) · [Local archive check](../Services/Stores/Gog/GogArchiveManifestStore.LocalCheck.cs) · [Restore](../Services/Stores/Gog/GogArchiveManifestStore.BackupRestore.cs)

Historical receipts can contain a separate dated permission observation. Retromind reads this evidence
for compatibility. A new archive publication records its own verified evidence and does not reread
predecessor contents merely to record permissions. Automatic removal requires complete identity and
content evidence. A historical mode gap can require a full content check at removal time. The manual
confirmation uses the presently observed installer parts, including parts that differ from the old stamps.

### Durable publication and retained staging

The shared installer archive publishes verified packages before it releases the download
copy. In a flat archive, Retromind writes and synchronizes the missing installer parts,
verifies them, and moves their final names into place without replacing existing files.
It synchronizes the directory entries, writes or checks the package marker and local
payload receipt as applicable, and synchronizes the archive path again. The sync includes
the game directory, a conflict generation and its `Versions` parent when used, and the
ancestors up to the mount boundary. A verified existing package passes the same durability
check before it can stand in for staging. The managed archive retains its generation and
receipt workflow.

On Linux, this confirmation requires a successful native `fsync` on the checked file
and directory handles. Retromind can synchronize already verified files through read-only
handles, including installer parts and package markers. Any sync error or failure to
query the archive filesystem type prevents confirmation and keeps staging protected.

An archiving failure keeps the verified installer copy in staging. The retry marker
protects that directory even when the app restarts, the queue entry is removed, or a later
installation requests automatic staging cleanup. A retry verifies and reuses matching
parts already in the archive and copies only missing parts. A different existing package
uses the existing conflict destination rules. The retry remains user-triggered.

After an abrupt exit, a partial transfer may have no current identity record. Retromind
can restart the download in a separate directory and shows the path of the retained
partial files. Ordinary pauses can still resume from a matching checkpoint. A restarted
transfer verifies its own downloaded bytes before installation or archiving.

Automatic staging cleanup requires a separate identity receipt recorded as the download
is prepared. It binds the staging directory and every verified part to its original
filesystem identity, size and timestamps, the exact package revision and, for queued
transfers, the download job. Retromind checks the complete set and the still-confirmed
archive copy before removing any file. Another queue job can reuse the same verified
bytes without taking over the staging receipt. The queue retains the owner's confirmed
cleanup request while another prepared job still needs that directory. The request
survives a restart or removal of the owner's completed job from the queue. After the
last use ends, the queue checks the original receipt and any archive replacement again.
Foreign entries, extra folders, missing parts and altered receipts keep the staging in place. Historical staged files can still
serve as verified sources where applicable. Retromind preserves those source files
when their original filesystem identity was never recorded.

The Download Manager reports insufficient archive space, a read-only archive, I/O errors
and unconfirmed archive durability. Free space, restore write access or check the drive
as indicated by the message. Choose **Retry** for a failed archive job once the original
archive is available. If a direct game installation succeeded, the installation log
identifies any retained installer files and the reason archiving is pending. Choose **Retry archiving** in the
installation result or the game's **Store** context menu to archive the retained installer, including after a restart.
The exact retained generation is verified locally where possible. If it cannot be identified, the files remain available.
An unrelated historical archive folder does not prevent automatic archiving to a free game folder. If the intended
folder is occupied, confirm a new folder or assign existing installers from the game archive before retrying.
Removing a queue entry keeps protected
installer files. Pending downloads can be discarded deliberately through the filesystem
after closing Retromind. Queued installer files are staged below `State/Downloads/Gog`.
Direct installations stage installer files under the game's `.retromind-gog-installers`
directory.

An archive can finish successfully while automatic staging cleanup is skipped. The
Download Manager or installation log shows why the files were retained and where to find
them. Keep external tools from changing the staging or archive during cleanup. As with
archive cleanup (GOG-09), Linux has a narrow interval between the last identity
check and the name-based removal.

Retromind publishes a new volume marker only after writing and synchronizing the complete
file. Manifest changes and package receipts also require file and directory synchronization.
A failure after an atomic rename can leave the complete metadata visible before its
durability is confirmed. Reload the archive before retrying an assignment or opening a
new metadata restore preview. A restore reports confirmed, uncertain and skipped entries
separately and can end with only some entries restored.

If a failed restore left a package receipt visible, open a fresh restore preview using
the same backup. Select the matching receipt to confirm that it was written to disk.
Retromind verifies the existing file and its assignment and synchronizes it in place.
**Select missing metadata** is for adding missing entries. Confirming a matching receipt
preserves its contents and grants no cleanup approvals.

Successful file and directory synchronization depends on Linux, the filesystem and the
device. ext4 supports this publication sequence on a correctly functioning local disk.
Other local filesystems and external drives must honor the same operations. Known volatile
filesystems, errors from read-only targets and unsupported sync operations leave staging
protected. Network storage depends on the client and server honoring flush requests.
These checks do not protect against hardware failure. A killed process may leave an
unpublished `.incoming-*` directory. Retromind reuses verified final files and leaves
unconfirmed temporary directories alone.

### Interrupted cleanup and restored approvals

The archive overview shows the saved deletion steps and the current presence of each
known installer part. A saved intent can be checked again against the original file
identity and content evidence. If the file is absent or has changed after an intent
was saved, Retromind records an uncertain outcome. It keeps previous confirmed removals
and blocks further removal of that installer set and its verified replacement.
**Recheck cleanup status** updates these observations. A file that appears again at
the same name does not resolve an uncertain outcome or acquire the old file's identity.

Retromind publishes and synchronizes the intent again on every removal attempt, including
when the same pending step is already visible in the journal. After a successful unlink
it checks the held file handle, synchronizes the source directory, and then durably
records the result. A failure at any of these boundaries leaves the existing journal
and remaining files available for inspection. Metadata restore retains confirmed and
uncertain outcomes as history. It carries forward no executable deletion steps.
If cleanup stops because progress could not be saved or verified, check the drive and
use **Recheck cleanup status** before retrying.

The archive can contain a separate hidden original-installer authority snapshot.
Retromind saves it before changing affected approvals or publishing restored
metadata when approval history is unavailable. An older copy of the decision file
cannot override that snapshot or reactivate a negative decision. Durable individual protections
can be revoked. A damaged decision file must be recovered before removal can safely update the associated
metadata. A current manual selection provides independent authority for a single confirmed removal.

The authority snapshot stays on the archive volume. Retromind's metadata backups
carry no deletion authority and do not replace it. Keep the hidden archive metadata
when moving the volume. Replacing both the live authority snapshot and the decision
file outside Retromind, or rolling back the entire filesystem, also rolls back the
evidence available to the app. The existing limit on concurrent external directory
changes applies during all removal operations.

### Installer sets and completed original removals

The local check reports one candidate for an installer and its unambiguously named BIN parts in the
same directory. The import assistant uses the same filename rules. Explicit bindings and package
receipts take precedence over folder hints. A confirmed set without a receipt still appears for
verification. The set details list its observed parts, and missing or ambiguous numbering is shown
when the filenames establish it. With a receipt, missing or changed parts are reported individually.
Without a receipt the last expected BIN number can remain unknown.

An unpaired or ambiguous BIN can be reviewed or ignored on its own. Additional files next to an
ignored installer remain visible until the user expressly selects them. Removing an ignore entry
brings its recorded files back into the next preview. An installer with its clearly named parts can
then be selected together. Each ignore entry still records exact files.

Completed original removals stay in cleanup history. The import preview omits the corresponding
inactive installer row only when the journal identifies the complete original and all those paths
are absent from the confirmed archive. A pending or inconsistent journal, or a filename that appears
again, leaves the finding visible. The preview keeps the stored assignment and journal in place.
[File grouping](../Services/Stores/Gog/GogArchiveInstallerParts.cs) · [Import history](../Services/Stores/Gog/GogArchiveManifestStore.Presence.cs)

### Status, filters and local check results

The archive overview keeps four independent signals. The assignment and the package receipt
describe which installer set belongs to a product and what evidence exists. The local archive
check compares filesystem metadata. The GOG comparison evaluates the offer for a product,
platform and language against its receipts. The cleanup details show eligibility, protection
and removal history for the selected set. A provider receipt records evidence at verification
time. Only an offer comparison can establish that a variant was current with GOG at the time
of comparison. A current offer can coexist with missing or changed local files.

**Check for updates** in the Download Manager checks installed games. **Check for updates** in
the Game archive compares every registered GOG product, including archived DLCs and games that
are not installed. Use **Check for GOG updates** in the product context menu for a single family
or DLC. The background check automatically queues confirmed updates for existing variants.
It continues after the archive window closes. Cancelling leaves completed comparisons and downloads
in the queue. Opening the archive or performing a local check does not queue downloads.

A successful offer comparison keeps its original date and remains usable without signing in.
A subsequent provider failure is shown separately. The comparison is re-evaluated against the
current archived sets when they change. A fully present matching variant is current even if older
generations remain. The installed version is compared separately, and archiving an update does not
mark the installation as updated. A prepared managed update uses the same queue entry and requires
manual installation approval. Only previously installed DLCs are included in that plan.
The overview restores concrete local findings and content-check results across restarts and remounts
when it can confirm continuity of the archive and the observed files. Local stock has five states:
OK, Incomplete (expected files missing), Problem (a concrete issue), Unavailable (archive medium
unreachable) and Unchecked (insufficient evidence). For multiple sets, an unavailable medium takes
precedence, followed by a concrete problem, missing expected files and insufficient evidence. A valid
complete set can be OK without a separate content check. The date of the last complete local check
and the separate **Check installer** content result are independent. Previous clean scopes do not
need to be reopened after a successful archive publication or intentional removal. Detected findings
in changed scopes can be reassessed through the existing scoped local metadata check.

The totals use different units. Registered products include DLCs. Known GOG updates count
compared installer variants with an update. Affected products count each product with a local
problem or missing required files once, regardless of the number of installer variants. Unassigned
sets or additional files are each counted once, including ambiguous installers in shared folders.
The unassigned folder is context for those sets. Other unowned findings appear under archive-wide issues.

GOG-offer and local-status filters operate independently. The offer, platform, language and
cleanup filters must match the applicable variant. A parent title shown to group matching DLCs
does not contribute to the filter total. Select a finding for its paths and next action.
Installer candidates can open the import assistant focused on that file or be verified as a
specific set. Missing or changed files with a package receipt can open the existing integrity
check for that receipt.

### Local installer presence in the download picker

The picker assesses each registered installer set separately. A package receipt supplies the
expected files and sizes for its own generation, product, platform and language. The picker
checks those paths and their recorded filesystem metadata. A missing file or wrong size
leaves the set incomplete, and missing parts are listed by name. When every expected file
is absent, the picker reports that there is no local installer. Unsafe or inaccessible paths,
ambiguous associations and unexplained changes to recorded file stamps leave the set unassessable.

An assignment with installer files still needs a reliable part list. A sequence ending at
`setup_game-2.bin` provides no evidence that a third part was never required. A gap within
the observed numbering can be reported. Historical observations may show which previously
seen parts are now absent, without proving that the earlier list was complete. A newer
GOG offer supplies no expected part list for an older installer.

With **Hide games with complete local sets** enabled, a base game is hidden only if all of
its assessed local sets are complete. DLCs remain individually visible. An already loaded
GOG offer for an unmatched version or variant keeps its product visible. The filter can
only consider offers Retromind has already loaded. Turning the filter on makes no network
requests. Choose an installer explicitly to queue a download. Even an offer matching the
receipt can be requested if the local set is missing or incomplete. The existing archive
publication checks still protect an occupied generation directory from being overwritten.

Local presence uses the existing overview and installer assignments and checks only documented
paths. It neither reads installer contents nor verifies checksums. The import assistant
confirms assignments, the library check reports local filesystem findings, verification reads
installer contents, and the GOG comparison evaluates current offers. These operations have
their own results and the picker cannot authorize cleanup.
[Presence checks](../Services/Stores/Gog/GogArchiveManifestStore.Presence.cs) · [Picker regression tests](../tests/Retromind.Tests/Services/Stores/Gog/GogArchivePickerPresenceTests.cs)

### Reading the archive overview

The compact product list keeps GOG availability and the local archive check in separate columns.
A product can have an available update and a local issue at the same time. Expand a game's entry
to browse its DLCs. The product summary counts the distinct local bytes which can be accounted for
from file observations. If some parts are missing or their sizes are unknown, the size is a
lower bound or is shown as unknown.

Select an installer to see its local completeness, the most recent content check and any action
available for that set. A complete file list can still have an unchecked or outdated content
result. Variant and version information remains available in the table tooltips and in
**Technical details**, together with paths, receipts and checksums. **Cleanup details** shows why
a set is eligible or protected. The automatic retention policy is available in **Manage**.
The **Delete installer…** action opens the confirmation of the selected current file set.
For a superseded base-game installer, the same confirmation offers related DLC installer sets
with independently established compatible replacements. Choose individual DLCs or select all
clearly eligible DLCs. The base game is the initial selection. Where the version order is unclear,
an individual choice requires a successful observation of the replacement as the current offer.
The confirmation lists the selected files and reclaimable space. Each set is checked again before
removal, and an interruption retains the existing recovery information.

### Installing from the archive

Select the installer set for the version, platform and language you want, then choose
**Install…**. Retromind opens the local setup with the original installer and its
documented parts in place. The installer runs without a GOG sign-in. Offline setup
requires an installer and a Windows runner or Linux runtime that can work offline.

Use **Check installer** to perform a content check before installing. Retromind can reuse
a check that still matches the archived files. An incomplete, changed or known damaged set
cannot start. Installers without a package receipt need verification in the archive first.

For a new installation, confirm the destination and choose the installed start file before
Retromind adds a library entry. You can install a separate copy of an older version. A
documented DLC requires a matching installed base game. Retromind offers the existing local
setup for that game and keeps its launch and store settings.

### Where new offline installers are saved

New downloads for a registered game use its assigned archive folder and keep the original GOG
filenames. If any part collides with an existing file or reserved package path, Retromind places the
whole set in a readable subfolder such as `42.23.0 (Linux)`. Language, a short payload identifier and a
number are added as needed to find a free name. Existing `Versions/` directories and imported layouts
remain supported in place.

During publication, the package receipt records the outstanding set. A file manager can see parts
as they are moved. For a multipart Windows installer, the data files are moved before the setup
executable. Retromind treats the set as available after verifying the final files, synchronizing
their locations and completing the receipt. An interrupted set is reported in the archive overview.
Retry archiving from the Download Manager when the archive and prepared files are available.
Retromind resumes when it can confirm the identities recorded in the receipt. An unexpected file
at the target stays protected along with the previously available generations.

Manual and automatic cleanup use the individual file records. Cleanup of a flat package keeps its
game folder and other content in it. V6 records the physical layout and origin independently. Use the current version for every Retromind process accessing a managed archive.

### Durable automatic removal protections

The managed archive uses schema 2 of its manifest and schema 6 for all package receipts. A receipt records the package and payload revisions, origin, layout, provider hashes and the actual file observations. A missing file mode remains unknown. A replacement relationship records one exact predecessor and optionally the consent and publication operation for automatic removal.

The archive stores individual negative decisions in `.retromind-gog-suppressions.json`. A decision identifies the archive, product and relative installer entry. Revocation prevents automatic removal even when a verified import would otherwise qualify. The manifest remembers when this protection document is required. A missing or invalid document cannot authorize automatic deletion. An explicit current manual removal remains available with its own confirmation.

Metadata backup includes the negative protection document. Restore merges saved negative decisions with live decisions and strips executable removal authority from restored package receipts. An old metadata backup cannot create a new automatic removal approval.
[Suppression store](../Services/Stores/Gog/GogArchiveManifestStore.Suppressions.cs) · [Backup restore](../Services/Stores/Gog/GogArchiveManifestStore.BackupRestore.cs)

Downloads and game or DLC installations share the archive publisher. Each DLC has its own archived
package and independent installation result. An eligible automatic removal depends on the durable
newer archive publication and current consent. Actual prepared sources, pending staging handoffs and
active installers remain protected until their consumers release them. The queue retains real handoff
and installation evidence across restarts. The Download Manager checks installed games, while the
Game archive checks its registered GOG products and queues proven variant replacements. Products
without provider-verified receipts are classified as not comparable. A failed request retains its
safe diagnostic (reason, request type and optional HTTP status) and the previous successful offer.
GOG can serve valid checksum XML as `binary/octet-stream`, including chunk lists larger than 64 KiB.
The archive reader uses the existing 2 MiB metadata limit for these explicitly named XML documents,
with a complete HTTP 200 response, a declared length smaller than the catalog package size, and
no redirect, range, attachment or content encoding. The parser requires exact whole-file size and
MD5 for archive comparisons. Catalog size differences alone do not establish changed installer bytes.
Failed checksum checks retain the specific category and relevant field or observed byte counts.
Repeated identical file entries in a GOG product response describe a single installer part.
Conflicting entries prevent download planning. If the selected offer has a definitive missing
checksum and an unambiguous authorized download, the installer picker can archive it after
explicit confirmation with a local integrity receipt. Provider verification and automatic cleanup
still require their own evidence. The picker explains restrictions and offers a link to the GOG
library for manual download and subsequent local installer import.
The archive summary counts completed product outcomes separately from variant updates and accepted
download jobs. Use the check-failed or not-comparable filter and the selected product's existing
technical details to investigate or retry a comparison.
[Completion handoff](../Services/Stores/Gog/GogArchiveManifestStore.Handoff.cs) · [Cleanup execution](../Services/Stores/Gog/GogArchiveManifestStore.Remove.cs)

<a id="manually-remove-a-checked-managed-predecessor"></a>

### Manually remove an older installer

**Upcoming in 0.2.6-alpha.** Select the assigned installer, including the last archived version, and
choose **Delete installer…**. This works with **Keep all installer versions**. The confirmation shows
the selected version, concrete file list, available size information and missing or shared parts.
The default action is cancellation. A previously verified replacement and a historical package receipt
are optional for this operation. Unambiguous current sets can be removed even when their historical
file contents or permissions have changed. A wholly missing set can have its registration retired on
the confirmed archive medium.

Retromind rechecks the file selection and actual users after confirmation. The common file executor
captures exclusive regular files in a private workspace on the confirmed filesystem and checks the
entire set before unlinking it. Shared and unrelated files stay in place. No hash of an installer is
required merely for current manual removal. A change to the selected files or relevant metadata after
confirmation requires a new confirmation. The existing journal records physical progress and the
metadata retirement.

For an earlier preflight failure without a physical removal intent, the current selection can replace
the old attempt, including a recorded missing part. When a physical operation was interrupted,
**Recheck cleanup status** and the available retry or return action reconcile the saved steps. A known
surviving file can be returned without overwriting another file. An uncertain unlink result remains
uncertain. An explicit retry reports a successful removal only after its saved completion and file absence
are confirmed. A resumed automatic removal must still satisfy its current publication authority. A fresh manual selection uses the current observed files.
[Removal plan](../Services/Stores/Gog/GogArchiveManifestStore.RemovalPlan.cs) · [Manual removal](../Services/Stores/Gog/GogArchiveManifestStore.Removal.cs) · [File executor](../Services/ArchiveRemoval/ArchiveRemovalExecutor.cs)

### Automatic cleanup consent

Retromind keeps all installer versions by default. Confirming an empty or existing archive folder only
confirms the storage location. In **Settings → Game archive**, check
**Remove superseded installers after successful archiving** and save
the settings to give permission for future jobs. Retromind can permanently remove an eligible older version
after the verified replacement and its publication evidence have been durably saved. An installation
is independent of this archive operation.
**Also include imported installers verified against GOG** is off by default. It requires a separate
confirmation and applies to future provider-verified imports and eligible replacements for this archive. It can remove an imported
installer only when its saved provider checksums, current file identities, and completed direct
replacement can be verified. Retromind requires a higher, comparable version in the same installer
group, platform and language. Current receipts with unknown recorded file permissions can qualify when the other recorded metadata matches and a full content check succeeds.
Unknown sets, local-only checksums, shared files, exclusions and revocations stay protected.
Individual negative decisions remain effective. The normal archive and installer-picker downloads share the publication rules.

The explicit confirmation applies to the selected archive path, its marker and its storage identity.
An application restart keeps valid consent. A different archive path, mismatched identity or restored
settings require a new confirmation. On ext filesystems, the filesystem ID and archive directory inode
identify the storage location. Other filesystems require a kernel-provided unique mount ID. On those
filesystems, remounting or rebooting requires new consent, and cleanup remains unavailable if the kernel
cannot provide a unique mount ID. Older settings recorded the same fields for automatic activation and
explicit approval, so they fall back to **Keep all installer versions** until explicitly confirmed.
Restoring archive metadata cannot create cleanup authority.

Uncheck either cleanup option and save to withdraw its permission from deletion steps that have yet
to execute. Re-enabling the imported option creates a new permission for future updates and never
grants additional permission to an earlier job. Individual revocations remain effective.

Metadata recovery preserves confirmed removal history, including for generations whose empty folders have
already been removed. Restoring metadata cannot restore revoked permissions. Current Retromind reads and writes V6 managed receipts. Unknown managed schemas are protected from modification. The publicly released 0.2.5 archive path, V1 volume marker, flat markers, V1 installer payloads, queue documents and metadata backup format 1 remain usable.
For a copied archive, an offline SHA-256 check can establish byte equality. Explicit confirmation updates
identities for complete, unshared sets using those observations and invalidates copied approvals. The operation
retains the original provider evidence and removal history. A missing marker in an existing archive requires
recovery of its confirmed identity.
[Backup and recovery](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveManifestStore.BackupRestore.cs) · [Rebinding](https://github.com/Dark574/Retromind/blob/main/Services/Stores/Gog/GogArchiveManifestStore.Rebinding.cs) · [Release compatibility](CHANGELOG.md#gog-archive-compatibility)

### Archive audit closeout for 0.2.6-alpha

This table records the earlier audit from `953c3a78` through `d9ac4e18`. The current E7d/E8
removal mechanisms described above supersede the former name-based deletion and historical pair criteria.

| Findings | Disposition and regression evidence |
| --- | --- |
| GOG-01, GOG-12 | Manual and automatic cleanup share the original-set checks and file-step journal. The test matrix covers missing parts, shared files, damaged replacements, and interruption. [Manual original tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCurrentRemovalTests.cs) · [Execution tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCleanupExecutionTests.cs) |
| GOG-02, GOG-05–07 | The ignore list applies through publication. Findings belong to individual sets, incomplete enumeration stays visible, and additional executables appear separately from recognized multipart installers. [Ignore tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveImportIgnoreTests.cs) · [Import audit tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveImportAuditTests.cs) |
| GOG-03, GOG-14 | Download and installation completion evidence survives restarts, blocked leases and queue-history eviction. End-to-end tests exercise independent base-game and DLC results with controlled HTTP and installer adapters. [Process tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/ViewModels/GogArchiveAutomaticCleanupTests.cs) |
| GOG-04, GOG-08 | Restore preserves completed removal history and protects newer metadata from older writers. Tests cover missing generation folders, recreated files, and current receipt evidence and unknown-schema protection. [Restore tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCleanupRestoreTests.cs) |
| GOG-09 | The archive lease coordinates Retromind. An external process can still change a file in the gap between the last check and the name-based deletion. [Execution tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCleanupExecutionTests.cs) |
| GOG-10 | The download picker keeps installers with unknown completeness visible and reports missing parts when the generation has a full part list. [Local installer presence](#local-installer-presence-in-the-download-picker) |
| GOG-11, GOG-13 | Obsolete commands were removed. The transient binding index preserves conflict checks. Grouped publication and cleanup notifications reduce repeated overview loads while keeping the latest state. In the 4,000-product SSD fixture, local precheck median time fell by 23% and cumulative allocations fell by 57% with equal results and filesystem accesses. The speedup varied with archive size. [Archive manager tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveManagerTests.cs) · [Index tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveInstallerBindingIndexTests.cs) |

Final validation passed 4,190 regression tests and 23 private GOG mount tests, the Release build, the AppImage
manifest checks, and native KDE-Wayland FUSE starts in desktop and BigMode. The inode reuse regression ensures
fully recorded removals cannot block unrelated files that reuse an inode. Active receipts, partial cleanups,
path conflicts and hardlinks remain protected. The Secret Service tests distinguish an ordinary nonzero exit
from a prematurely closed input pipe. [Inode regression](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Gog/GogArchiveCleanupInodeTests.cs) · [Secret Service tests](https://github.com/Dark574/Retromind/blob/main/tests/Retromind.Tests/Services/Stores/Security/SecretServiceSecretStoreTests.cs)

## Update policy for this file

Whenever GOG-related code changes, update at least:

- `Last updated` date
- `Current status`
- `Implemented structure` (new/removed files)
- `Security contract` if auth/token handling changed
- `Open items` and phase progress
