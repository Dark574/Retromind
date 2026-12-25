# Retromind Release Checklist

[Documentation index](documentation.md)

Use this checklist for Linux x86-64 AppImage releases. Record the commit, package SHA-256,
environment, result, and any outstanding issues for each validation run. Publish the exact
binary that was tested. If you rebuild the package, repeat the affected checks on the new binary.

## Required checks before release

### Git and regression tests

- [ ] Start from a clean checkout. Record `git status --short`, `git diff --check`, and
  `git rev-parse HEAD`. Check that the version, changelog, target branch, and intended tag
  commit agree.
- [ ] Build the application and run the complete regression suite in Release mode. Use a short,
  canonical `TMPDIR` with enough space for test fixtures and a path short enough for Unix sockets.

  ```bash
  dotnet build Retromind.csproj -c Release
  dotnet test tests/Retromind.Tests/Retromind.Tests.csproj -c Release
  dotnet package list --project Retromind.csproj --include-transitive --vulnerable
  ```

- [ ] Add targeted regression coverage for affected workflows. Review failures and skipped tests.
  Check pinned dependencies, transitive NuGet packages, and relevant bundled native libraries
  and store tools against current upstream advisories. Record third-party limitations and
  unresolved findings.

### Standard AppImage build

- [ ] Run `bash build/build-appimage.sh` from the clean checkout to build with Docker Buildx
  and Debian Bookworm. Use the OCI image, SDK, package, and tool versions pinned in the build
  configuration. Reserve space for the build, a separate extraction, test profiles, and delta testing.
- [ ] Test the expected embedded application configuration in the built package. Exercise the
  ScreenScraper request path with a controlled HTTP handler and debug and local overrides
  disabled. Log the result only. Keep build secrets, personal credentials, and private audit
  or benchmark files out of the package.
- [ ] Check the embedded and external build manifests for the version, commit, clean source
  state, architectures, ELF and glibc ABI, library hashes, tool versions, and licenses.
  Verify the AppImage SHA-256 in the external manifest. Check the desktop entry, AppStream
  metadata, and displayed version. Inspect the extracted package and .NET bundle for the
  expected contents and exclusions.
- [ ] Start the desktop and launch BigMode directly with `--bigmode` using FUSE. Confirm the
  FUSE mount while each process is running. Test the desktop and BigMode separately with
  `APPIMAGE_EXTRACT_AND_RUN=1`. Check the extracted `AppRun` and normal exit from paths
  containing spaces.
- [ ] Check the embedded update channel and corresponding `.zsync` filename, URL, length,
  checksums, and block table. Run a delta test using the published predecessor as the seed.
  Record HTTP range responses and bytes reused, then compare the SHA-256 of the reconstructed
  AppImage with the tested candidate. Start with a local range server if needed.

### Upgrade, persistence, and realistic library data

- [ ] Obtain the actual predecessor AppImage from its published release and verify its
  published digest. Use it to open, save, and back up an isolated portable library with
  realistic metadata. Replace the AppImage and repeatedly start and close the desktop and BigMode.
- [ ] Move the portable data root to a different location. Compare IDs, relative paths,
  deliberately absolute external media paths, working directories, runners and prefixes,
  store paths, themes, profiles, input mappings, favorites, play statistics, and BigMode
  navigation. Launch at least one entry with a relative path from the new location.
  Separately verify how Retromind identifies an external installer archive after a mount change.
- [ ] Verify a consistent backup of both the library and settings. Test library-only and full
  restores followed by a restart, valid fallback copies, protection for damaged data, save
  retries, and the option to keep the application open after a failed final save. Compare
  before-and-after hashes of protected files and verify the reloaded state.
- [ ] Repeat upgrade and restart smoke tests with a private copy of a long-lived production
  library. Include real persisted GOG fingerprints, DLC state, external paths, and a
  representative queue state. Pause automatic downloads before a production rollout.
  Run tests that write to production data only with approval and a verified backup.

### Store integrations, launching, and UI

- [ ] **Older GOG installations.** Test realistic persisted legacy fingerprints with provider
  responses that include complete checksums and responses that omit them. Cover Linux,
  Windows, installer languages, an unchanged version with a different checksum identity,
  differing catalog and actual file sizes, DLCs, and missing comparison data. Confirm that
  unchanged installations generate zero update jobs.
- [ ] **GOG offline installers and DLCs.** Reuse an existing archive and reverify the revision
  and completeness. Test old and new archive layouts and external drives. Verify manual
  installation, pause, cancellation, pending archiving, and retry. Test DLCs individually
  and when reinstalling the base game. Verify installer bytes and their verification records
  separately from installation and save status.
- [ ] **Shared GOG installation folders.** Verify that automatic updates are blocked.
  Confirm that manual updates from the desktop and Download manager and in-place reinstalls
  prompt with the affected entries. Recheck the target and library entries immediately
  before installation. Verify that clean reinstalls and uninstalls that delete files are
  blocked. Separately test a non-empty target folder owned by another entry or unmanaged
  by Retromind.
- [ ] **Windows GOG installers.** Start a multi-part installer under Wine from a long staging
  path. Verify short-path handling, cancellation and retry, preservation of existing prefix
  data, and validation before a clean reinstall starts deleting files.
- [ ] **Native GOG installers.** Check MojoSetup XML and Lua manifests before and after a
  portable move. Cover umlauts, Unicode, unescaped ampersands in quoted attributes, and
  valid XML references. Confirm rejection of conflicting root paths and DTDs. For a test with
  a real vendor installer, retain logs and recovery data.
- [ ] **Epic, Steam, Wine, Proton, and UMU.** Test representative launches and imports.
  Check Steam manifest selection, Epic app IDs and portable registration, the effective
  prefix, wrapper order, and process lifetime. Verify a successful launch, a failed launch,
  and controlled cancellation. If live authentication is unavailable, record what was
  tested and which evidence is still missing.
- [ ] **Desktop and BigMode.** Test search, alphabet navigation, imports, controller and
  keyboard input, settings and backup dialogs, categories and titles, video preview with
  audio, and returning from a game. Switch between the desktop and BigMode several times
  and let LibVLC finish shutting down. Test X11 and Wayland separately. Verify physical
  controller input and visible playback on the target device.

## Publishing and post-release verification

- [ ] Document results and decide which remaining risks are acceptable before approving the release.
  Tag the tested commit and mark alpha and beta releases as GitHub prereleases. Publish the
  exact tested AppImage with its matching manifest and zsync file under their existing
  filenames. Prepare release notes using the [release template](RELEASE_TEMPLATE.md).
- [ ] Verify the public release and the update channel embedded in the AppImage. Compare the
  tag commit, prerelease flag, filenames, download URLs, and published SHA-256 values with
  the local artifacts.
- [ ] Test the public update path with a copy of the actual published predecessor. Verify
  that it selects the correct release and obtains the delta. Check the resulting SHA-256
  and launch the updated AppImage from an isolated portable data root. If delivery fails,
  assess the release against the original artifact and the documented rollback option.

## Optional deeper checks

- [ ] Run comparable benchmarks with fixed fixtures, cold and warm runs, PSS, RSS, CPU,
  UI intervals, and allocations. Evaluate different resolutions, scaling factors, GPUs,
  video formats, and long-running profiles separately.
- [ ] Test real USB and network filesystems, mount changes, ENOSPC, process termination at
  publication boundaries, and additional launcher, store, and media combinations.
- [ ] Compare independent builds for reproducibility and perform a deeper dependency, package,
  or codec review. Keep results and compact comparison data locally. Consolidate raw
  measurements, test profiles, hooks, and audit builds separately after analysis.

## Local work after publication

After publication and personal approval, review the temporary working data for the exact release under
`.build-work/releases/<version>/`. Preserve the evidence needed to reproduce a retained comparison or test package.
Exclude review material, active work, recovery copies and personal data. A `.keep` marker excludes a directory
and any listed candidate that contains it. Older review or test paths outside the release directory remain separate.

Record the exact version in that release directory's `.release-complete` file and list reviewed immediate
subdirectories, one per line, in `.cleanup-candidates`. Preview the resulting list from the checkout in fish.

```fish
python3 build/preview-release-cleanup.py 0.2.6-alpha
```

The preview reports paths without modifying them. Publication and the completion marker do not authorize any deletion.

[Build instructions](development/appimage.md#build) · [Architecture](architecture.md) · [Download manager](download-manager.md)
