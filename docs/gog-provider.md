# GOG Provider Implementation (Native, no gogdl)

Last updated: 2026-10-05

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
    - fallback: system browser + manual callback URL input when embedded OAuth runtime is unavailable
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
  - WebView 12.1.1 requires a host WPE build with the legacy libwpe/FDO API; modern Arch/CachyOS WPE packages alone may not satisfy this
  - see [WPE runtime compatibility analysis](gog-wpe-runtime.md) for the verified API mismatch, upstream fix and Bookworm constraints
  - WebKitGTK is not used by the GOG authentication flow
  - missing or unusable WPE WebKit falls back to system-browser callback capture instead of crashing the application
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
    - completed and resumed files are validated against GOG's exact `total_size` and whole-file MD5 before promotion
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
  - automatic non-interactive checks on selection and a five-minute sweep for due installed GOG titles
  - completed checks have a 24-hour interval. The next attempt is due after 15 minutes for a failed installer
    request, 30 minutes without a usable session, or one hour if the installer could not be found
  - Secret Service authentication checks are serialized and executable availability probing never opens the wallet
  - `Store.UpdateAvailable` retains the last known result. `Store.LastUpdateCheckUtc` records the last
    completed check, while `Store.LastUpdateCheckStatus` and `Store.UpdateRetryAfterUtc` track the latest
    outcome and any pending retry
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
- If embedded OAuth runtime is unavailable, fall back to system browser flow with manual callback URL capture.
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

Goal: for installed GOG-linked items, show `Update available` only when we can confidently detect a newer installer package.

### 1) Persist install fingerprint after successful install

Install metadata is now persisted on the media item (custom fields):

- `Store.InstalledVersion` (installer `version` from `downloads.installers[]`)
- `Store.InstalledInstallerSignature` (stable hash of installer file identities: filename + size + downlink path token)
- `Store.LastUpdateCheckUtc` / `Store.LastUpdateCheckStatus`

This avoids relying on local executable file versions (often unreliable for Wine/Linux wrappers).

### 2) Build a remote installer fingerprint per title/platform

For each installed GOG item:

1. fetch `GET https://api.gog.com/products/{id}?expand=downloads`
2. select installer candidate with the same platform policy currently used for install (Linux/Windows)
3. compute remote fingerprint:
   - installer `version`
   - optional build id / generation fields if present
   - normalized file signature from `files[]`

### 3) Update detection rule

Current implementation marks `UpdateAvailable = true` when:

- installed fingerprint exists, and remote fingerprint exists, and
- either changed:
  - `InstalledVersion != RemoteVersion`
  - `InstalledInstallerSignature != RemoteInstallerSignature`

If we cannot build a trustworthy comparison (missing local baseline), status is stored as `unknown`.

### 4) Update execution flow

Update execution reuses the existing install pipeline:

1. resolve current remote installer package
2. download into existing staging root (`.retromind-gog-installers/...`) with resume support
3. execute installer with same silent flags / runner policy
4. rerun launch mapping detection
5. persist new install fingerprint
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

- Provider capability flags for updates are not added yet.
- Main action button states:
  - `Install` (not installed)
  - `Play` (installed, regardless of update state)
- A detected update enables the dedicated update actions and the cover indicator.
- Automatic checks run on item selection and through a background sweep that checks which items are due every five minutes.

### 6) Edge cases to handle

- Delisted title / no installers for selected platform anymore.
- Language-priority change selects different installer without true version bump.
- Installer metadata changes without visible version string change (signature fallback catches this).
- User switched platform preference (Windows <-> Linux): treat as platform migration, not normal patch update.

## Update policy for this file

Whenever GOG-related code changes, update at least:

- `Last updated` date
- `Current status`
- `Implemented structure` (new/removed files)
- `Security contract` if auth/token handling changed
- `Open items` and phase progress
