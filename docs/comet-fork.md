# Comet fork and Retromind integration handoff

[Documentation index](documentation.md)

Last updated: 2026-11-11

This document records the complete state of the Retromind-specific Comet work, the Git/GitHub workflow,
the reproducible Docker validation and build commands, and the remaining Retromind integration work. It is
intended to let a later maintainer or coding-agent instance continue without reconstructing decisions from
conversation history.

## Goal and security boundary

Comet implements parts of GOG Galaxy's communication service and can provide Galaxy features such as
achievements to games launched outside the official Galaxy client. Retromind must provide Comet with the
current GOG access token, refresh token, Galaxy user ID, and user name.

Passing those values as command-line arguments is not acceptable for the Retromind integration because
arguments may be exposed through process listings, diagnostics, crash reports, or launch logs. The fork adds a
`--credentials-stdin` input mode so Retromind can write one bounded JSON object to an anonymous child-process
pipe and immediately close that pipe. The payload must never be written to a temporary file or included in a
log message.

This improves credential handling but is not a sandbox: Comet and Retromind still hold the credentials in
their process memory, and a sufficiently privileged local process can inspect either process.

## Repository state

Snapshot recorded on 2026-11-11:

| Item | Value |
| --- | --- |
| Upstream repository | `https://github.com/imLinguin/comet.git` |
| Retromind fork | `https://github.com/Dark574/comet.git` |
| Local working copy | `/home/neville/Projects/comet` |
| Upstream remote | `upstream` |
| Fork remote | `origin` |
| Working branch | `retromind/credentials-stdin` |
| Upstream base | `v0.4.1` / `8bab8263bfb69a14b3f024a4ef6a7b6a2f9c075a` |
| Fork commit | `4fcf45d9c457058a6ed93346ea64569123ab81cd` (`Test Retromind credential and restart guarantees on Comet 0.4.1`) |
| Comet package version at the base | `0.4.1` |
| Fork release | `retromind-v0.4.1-1` |
| Fork source archive SHA-256 | `c441ddbdf606f39229251fdbdc28b2f7eb2841ad946dc15f73078a0d872dac80` |
| Linux x86_64 SHA-256 | `7332ea80009ccb06c25b165f4b4fb03d61f9c25db7caabf5115415f17cbe345e` |

The branch and immutable release tag are pushed to the fork. The release contains
`comet-x86_64-unknown-linux-gnu` and its SHA-256 file. The patch has not been merged into the fork's `main` or
submitted upstream. Retromind's AppImage pipeline builds Comet from checksum-pinned fork and protocol sources with
an immutable Rust builder image. The runtime process, authentication, and launch lifecycle are integrated behind
an experimental setting.

Verify this state before continuing:

```bash
cd /home/neville/Projects/comet
git status --short --branch
git remote -v
git branch -vv
git log -1 --oneline
```

Expected head:

```text
4fcf45d Test Retromind credential and restart guarantees on Comet 0.4.1
```

## Initial GitHub and checkout setup

These steps have already been completed on the current development machine. They are included for rebuilding
the setup elsewhere.

On CachyOS/Arch Linux, install GitHub CLI system-wide from a normal terminal:

```bash
sudo pacman -S github-cli
```

Authenticate as the normal desktop user, never with `sudo`:

```bash
gh auth login --web --git-protocol https
gh auth setup-git
gh auth status
```

The browser/device flow avoids copying a personal access token into shell history. `gh auth setup-git` is
required so ordinary HTTPS `git push` operations can use the GitHub CLI credential helper.

For a fresh checkout:

```bash
git clone --recurse-submodules https://github.com/Dark574/comet.git /home/neville/Projects/comet
cd /home/neville/Projects/comet
git remote add upstream https://github.com/imLinguin/comet.git
git fetch --all --prune
git switch retromind/credentials-stdin
git submodule update --init --recursive
```

If `upstream` already exists, do not add it again. Confirm that `origin` points to `Dark574/comet` and
`upstream` points to `imLinguin/comet` before pushing anything.

## Fork patch

The retained functional patches cover:

- `src/main.rs`
- `src/import_parsers.rs`
- `src/api/handlers/context.rs`
- `src/db/gameplay.rs`
- Comet's `README.md`

The 0.4.1 update also adds regression tests and normalizes three upstream formatting differences in
`src/api/notification_pusher.rs`. The upstream `Cargo.toml`, `Cargo.lock` and `proto` revision are unchanged.

The new invocation is:

```bash
comet --credentials-stdin
```

Comet then reads exactly one JSON document from standard input:

```json
{
  "access_token": "<access-token>",
  "refresh_token": "<refresh-token>",
  "user_id": "<galaxy-user-id>",
  "username": "<user-name>"
}
```

The implementation has the following invariants:

- stdin credential input is limited to 16 KiB;
- all four properties are required and unknown properties are rejected;
- tokens must be non-empty, and the user ID and user name must contain non-whitespace text;
- `--credentials-stdin` conflicts with direct credential arguments and file-based imports;
- invalid input prints a generic error without echoing credentials and exits with status `2`;
- the raw JSON byte buffer is overwritten after parsing;
- existing Heroic, Lutris, wyvern, and direct-argument modes remain available;
- the parent must close the standard-input pipe after writing the JSON, otherwise Comet continues waiting for EOF.

The tests cover valid input, every missing or incorrectly typed field, empty tokens and blank identity fields,
unknown properties and invalid UTF-8, exact 16 KiB input, bounded reads of oversized input, all command-line
credential/import conflicts, `--credentials-stdin --quit`, and the unchanged user-name requirement for older modes.

The second functional patch reads persisted `changed` flags when opening the gameplay database and restores the
achievement, statistic and leaderboard synchronization flags. Tests cover all category combinations, closing and
reopening a database with pending data, and clearing those flags after synchronization. The existing gameplay
database schema and the upstream 0.4.1 synchronization routine remain in use.

## Reproducible Docker toolchain

The fork was validated on Linux x86_64 with the official Rust 1.94.0 Bookworm image:

```text
rust:1.94.0-bookworm
rust@sha256:365468470075493dc4583f47387001854321c5a8583ea9604b297e67f01c5a4f
rustc 1.94.0 (4a4ef493e 2026-03-02)
cargo 1.94.0 (85eff7c80 2026-01-15)
```

The previous Rust 1.90 image cannot build 0.4.1: its locked SQLx 0.9 dependency requires Rust >= 1.94.
Both `build/comet-version.env` and the Dockerfile's default Rust digest were updated together. The OS baseline
remains Debian 12 Bookworm / glibc 2.36; the tested Rust image reports Debian 12.13. The protocol submodule
remains at `923e8a0008603365d29002db611559190da5bf99` with its existing source checksum.

The digest is the exact image used for this handoff and is preferred for repeatable builds. The readable tag
is useful when deliberately updating the toolchain, but it is mutable. Comet's committed `Cargo.lock` is also
part of the reproducibility boundary, so validation and release builds use `--locked`.

Pull and verify the exact image:

```bash
docker pull rust@sha256:365468470075493dc4583f47387001854321c5a8583ea9604b297e67f01c5a4f
docker run --rm \
  rust@sha256:365468470075493dc4583f47387001854321c5a8583ea9604b297e67f01c5a4f \
  rustc --version
```

Docker commands should be run from the Comet checkout, not the Retromind checkout:

```bash
cd /home/neville/Projects/comet
```

### Validation

The official image includes Rustup but does not include its `rustfmt` and `clippy` components. The following
command installs them into the disposable container and then runs the complete validation. It intentionally uses
`sh -c`, not a login shell: `sh -lc` resets `PATH` in this image and hides `/usr/local/cargo/bin`. The command
mounts the source read-only and keeps Cargo downloads and build products in disposable container storage, so it
cannot leave root-owned files in the checkout:

```bash
docker run --rm \
  --mount type=bind,src="$PWD",dst=/workspace,readonly \
  --workdir /workspace \
  --env CARGO_HOME=/tmp/comet-cargo \
  --env CARGO_TARGET_DIR=/tmp/comet-target \
  rust@sha256:365468470075493dc4583f47387001854321c5a8583ea9604b297e67f01c5a4f \
  sh -c 'set -eu
    rustup component add rustfmt clippy
    cargo fmt --all -- --check
    cargo test --locked --all-targets --all-features
    cargo clippy --locked --all-targets --all-features'
```

At commit `4fcf45d`, formatting passed, all 25 tests passed (9 library tests and 16 binary tests), and Clippy
exited successfully. The release binary also passed 14 credential-rejection/non-echo CLI probes with networking
disabled and `RUST_LOG=debug`. The checks use dummy sentinels, never real GOG credentials.

For repeated local runs, named Docker volumes can cache `/tmp/comet-cargo` and `/tmp/comet-target`, but they are
not required for correctness and must not be treated as release inputs.

### Build the Linux x86_64 binary

This variant runs the container as the current user and writes the ignored `target/` directory into the Comet
checkout, preventing root-owned host artifacts:

```bash
cd /home/neville/Projects/comet
docker run --rm \
  --user "$(id -u):$(id -g)" \
  --mount type=bind,src="$PWD",dst=/workspace \
  --workdir /workspace \
  --env CARGO_HOME=/tmp/comet-cargo \
  --env CARGO_TARGET_DIR=/workspace/target \
  rust@sha256:365468470075493dc4583f47387001854321c5a8583ea9604b297e67f01c5a4f \
  cargo build --release --locked
```

The resulting binary is `target/release/comet`. Prepare a clearly named release artifact and checksum:

```bash
mkdir -p dist
install -m 0755 target/release/comet dist/comet-x86_64-unknown-linux-gnu
(cd dist && sha256sum comet-x86_64-unknown-linux-gnu > comet-x86_64-unknown-linux-gnu.sha256)
```

Before publishing, run at least:

```bash
./dist/comet-x86_64-unknown-linux-gnu --help
printf '%s' '{"invalid":true}' | ./dist/comet-x86_64-unknown-linux-gnu --credentials-stdin
```

The invalid-input check must fail with exit status `2` without printing the JSON payload. Do not use live GOG
tokens in terminal examples, committed fixtures, CI logs, or shared screenshots.

## Publishing a fork build

Do not make Retromind download a mutable branch head. A consumable build needs an immutable tag, a published
binary, and a recorded SHA-256 checksum. A suitable fork-specific tag format is:

```text
retromind-v0.4.1-1
```

The first version segment records the upstream Comet version; the final number is the Retromind fork revision.
After validation:

```bash
cd /home/neville/Projects/comet
git status --short
git tag -a retromind-v0.4.1-1 -m "Retromind Comet 0.4.1 revision 1"
git push origin retromind-v0.4.1-1
gh release create retromind-v0.4.1-1 \
  dist/comet-x86_64-unknown-linux-gnu \
  dist/comet-x86_64-unknown-linux-gnu.sha256 \
  --repo Dark574/comet \
  --title "Comet 0.4.1 for Retromind, revision 1" \
  --notes "Updates to upstream 0.4.1 while retaining validated 16 KiB stdin credentials and restart synchronization."
```

Check `git status` carefully before tagging. A tag is a public release boundary and should not be moved after
publication; corrections receive the next fork revision. The inherited upstream GitHub Actions workflow builds
tags matching `v*.*.*`, not the `retromind-v...` convention above, so this documented flow deliberately uploads
the pinned Docker build. Changing that policy requires a separate review of the workflow and its release assets.

The first release was published from commit `b150497` on 2026-10-18:

```text
https://github.com/Dark574/comet/releases/tag/retromind-v0.3.2-1
```

Its Linux x86_64 binary is a stripped PIE executable of 13,230,392 bytes. It was built against the original
Rust 1.90 Bookworm toolchain, requires no non-standard shared libraries, and has a maximum glibc symbol requirement of
2.34. The stdin rejection probe returned exit status `2` and did not echo its credential sentinel.

Revision 2 was published from commit `c496bd8` on 2026-10-19. It restores pending achievement, statistic, and
leaderboard synchronization from the gameplay database after a Comet restart:

```text
https://github.com/Dark574/comet/releases/tag/retromind-v0.3.2-2
```

Its Linux x86_64 binary is 13,244,216 bytes and has SHA-256
`c66f28b84f50fde418be510a59e00ea5e7444dc8e46cb863def8c58753411548`.

The 0.4.1 update was published from commit `4fcf45d` on 2026-11-11:

```text
https://github.com/Dark574/comet/releases/tag/retromind-v0.4.1-1
```

Its Linux x86_64 binary is 14,693,896 bytes and has SHA-256
`7332ea80009ccb06c25b165f4b4fb03d61f9c25db7caabf5115415f17cbe345e`.
Its maximum glibc symbol requirement remains 2.34. The native dependencies are the glibc loader, libc,
libm and libgcc_s. The secure-input patch was rebased as `1405c46`, the restart-synchronization patch as
`ca69c19`, and the additional regression tests are in `4fcf45d`. The previous release tags are unchanged.

Upstream 0.4.1 removes its custom pinned CA certificate bundle and uses the normal TLS trust implementation
of its updated dependencies. Live authentication, reconnects and synchronization still need AppImage/game
validation; the offline unit and CLI tests do not prove successful GOG communication.

## Keeping the fork current

Use a rebase so the Retromind-specific delta remains a small reviewable patch series on top of upstream. Never overwrite
uncommitted changes, and inspect upstream changes to credential parsing before resolving conflicts.

```bash
cd /home/neville/Projects/comet
git status --short
git fetch upstream --prune
git fetch upstream tag v0.4.1
git switch retromind/credentials-stdin
git rebase v0.4.1
git submodule update --init --recursive
```

Choose the intended released upstream tag for each update; do not silently consume unreleased `main` changes.
Perform conflict resolution and validation in a separate working copy when the normal checkout contains local
release artifacts. On 2026-11-11, the original checkout was brought to the tested fork head while retaining
its untracked `dist/` files; those older convenience binaries were not overwritten by the source update.

Then repeat the pinned Docker validation. If successful, update the remote feature branch with lease protection:

```bash
git push --force-with-lease origin retromind/credentials-stdin
```

For every upstream update:

1. inspect changes in argument parsing, credential import, networking, configuration paths, and logging;
2. confirm that stdin credentials are still mutually exclusive with all other sources;
3. confirm that errors and debug logs never contain the JSON or tokens;
4. rerun formatting, tests, Clippy, `--help`, and malformed-input checks;
5. build with `Cargo.lock` and the documented Rust image;
6. publish a new immutable fork revision and checksum;
7. update Retromind's pinned source/binary revision and checksum in the same Retromind change.

If upstream accepts an equivalent secure input mechanism, retire the fork only after Retromind has migrated to a
released upstream build and the complete credential and launch behavior has been retested.

## Retromind integration status

Packaging, the isolated process boundary, authentication, launch lifecycle, and provider-neutral achievement
presentation are complete. Broader real-title validation across native Linux, Wine, Proton, and UMU remains.

### 1. Pin and package Comet (completed)

The AppImage builds Comet from source rather than consuming the release binary. `build/comet-version.env` pins
the fork version/commit and source checksum, the separately archived protocol-submodule commit and checksum, and
the exact Rust builder-image digest. The build uses Comet's committed `Cargo.lock`, verifies the version and
`--credentials-stdin` contract, runs a non-echo credential probe, and exports the Comet Apache-2.0 and protocol
CC0-1.0 license texts. The published release artifact is recorded separately with SHA-256:

```text
7332ea80009ccb06c25b165f4b4fb03d61f9c25db7caabf5115415f17cbe345e
```

Rust binaries built from the same source can differ byte-for-byte when their build paths differ. The AppImage
security boundary is therefore the pinned source archives and immutable builder-image digest, not equality with
the separately published convenience binary. Do not download from `main` or `retromind/credentials-stdin` during a
release build.

### 2. Add a dedicated Comet process boundary (completed)

`CometExecutableResolver` accepts only the executable bundled below `APPDIR` or beside the published Retromind
binary and never searches `PATH`. `CometProcessRunner` starts it without a shell using the fixed
`--credentials-stdin --quit` arguments, writes the bounded four-field JSON directly as UTF-8, closes stdin, and
waits for Comet's listener-readiness marker. Output is drained and never copied into exceptions; only bounded,
credential-redacted error diagnostics are persisted as described below.
The returned session exclusively owns the process and kills its complete process tree when disposed, including
startup-failure and cancellation paths.

Comet's replaceable configuration, gameplay database, downloaded components, and cache are isolated below
`Tools/Comet/Data` through explicit XDG paths and are excluded from metadata backups. No credential is persisted
there by Retromind. `GogCometCredentialProvider` obtains a fresh access token and Galaxy identity through the
existing GOG authentication service and reads the current refresh token back through `ISecretStore`; it introduces
no additional credential storage. The gameplay identity must be the `user_id` returned alongside the OAuth token,
not the distinct account ID from `userData.json`, or GOG rejects gameplay writes with HTTP 403. The
launch-lifecycle integration below starts this prepared sidecar for eligible games.

### 3. Integrate with the launch lifecycle (implemented; platform validation pending)

The experimental setting starts Comet before direct launches of GOG-linked games without changing the established
launch plan, wrappers, Wine/Proton/UMU setup, process tracking, or test-launch behavior. Eligibility is
based on the provider-neutral GOG identity rather than the media type, so native Linux titles remain candidates.
Legacy or deliberately external launcher/URI handoffs and already-running manual watch processes are excluded
because Retromind has no reliable game-session boundary for them. Current Retromind-managed GOG launches and the
Legendary-based Epic integration do not use this legacy path. Optional Comet startup failures do not block the
game. The owned session is stopped immediately after launch failure or cancellation and otherwise receives up to
30 seconds to synchronize and exit normally after the tracked game ends. Retromind retains only Comet's error
lines in a bounded `Tools/Comet/Data/comet-errors.log`, redacts the supplied account credentials, and restricts the
file to the current user on Linux. Routine Comet output is not persisted.

Completed GOG playtime is synchronized separately by Retromind after its tracked launch boundary ends. Comet does
not publish presence or own playtime submission; no Presence request or periodic status update is made by Retromind.

With the earlier 0.3.2 fork, real communication and achievement synchronization were verified with a GOG Windows title launched through UMU;
the updated achievement appeared in GOG's Activity Feed. Native Linux and additional Wine/Proton/UMU titles still
need broader compatibility testing. A successful Comet readiness check by itself proves only that its local listener
started.

### Comet 0.4.1 custom events (available upstream; Retromind integration deferred)

The updated fork includes upstream's optional `achievement_unlocked` HTTP-POST events. This update does not
configure an event receiver, enable custom callbacks or add a BigMode/game overlay. Popup presentation during
gameplay will be discussed separately before implementation. Comet startup, credential delivery, process ownership
and post-game synchronization boundaries remain unchanged in Retromind.

### 4. Expose achievement data after the runtime path works (completed)

Retromind reads achievement presentation data from GOG's gameplay API with the structured GOG product ID and the
Galaxy `user_id` from the current OAuth token. It intentionally does not read Comet's internal SQLite database:
that schema is not a public integration contract and its directory is keyed by the SDK client ID rather than
Retromind's product identity. The shared RetroAchievements/Steam presentation now also handles GOG progress,
rarity, unlock times, artwork, selection caching, explicit refresh, tracked-session refresh, and BigMode. Locked
hidden achievements are stripped of title, description, and artwork before presentation or caching. The gameplay
response is bounded while streaming and the access token stays in the authorization header. Successful progress
responses are persisted in an account-separated JSON cache so the last known state remains available after an
offline restart; no credentials or plain Galaxy user ID are written there. Achievement artwork that has been
displayed is retained in a bounded, validated image cache for offline use as well. The overall Galaxy feature
remains experimental while platform and per-game compatibility coverage grows.

## Validation checklist for the next instance

- [ ] Read this document and the launch/GOG sections of `docs/architecture.md` before changing code.
- [ ] Confirm the fork remotes, branch, base commit, and head commit.
- [ ] Fetch upstream and review changes before rebasing.
- [ ] Initialize the `proto` submodule recursively.
- [ ] Validate with the pinned Rust image and `Cargo.lock`.
- [ ] Confirm the stdin JSON size, schema, conflict, EOF, and redaction behavior.
- [ ] Do not use real credentials in tests or logs.
- [ ] Create an immutable fork release only after validation.
- [ ] Pin both version/commit and checksum in Retromind packaging.
- [ ] Build Retromind and add focused process-lifecycle/security tests when integration code is introduced.
- [ ] Document platform coverage and any unverified native Linux/Wine/Proton/UMU paths in the handoff.
