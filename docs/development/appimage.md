# Build the portable AppImage

[Documentation index](../documentation.md)

This project ships a build script that creates a portable **AppImage** containing:
- a self-contained .NET build (no system .NET required)
- bundled **LibVLC + plugins** for video playback
- helper/runtime libraries exported from a Debian 12 (bookworm) build container
- a standalone Legendary executable built from checksum-pinned source for native Epic Games integration
- a standalone Comet executable built from checksum-pinned fork and protocol sources for the experimental GOG Galaxy integration
- a checksum-pinned, statically linked AppImage runtime
- embedded GitHub Releases update information and matching `.zsync` metadata for delta updates

Note: When using the AppImage, you do not need a system-wide VLC installation because LibVLC is bundled.
The [Wayland and X11 settings](../user/video-and-display.md#wayland-and-x11) still affect how video is embedded into the Avalonia window.

The builder excludes VLC's standalone Qt and Skins2 interfaces before collecting shared libraries.
It keeps Bookworm's ICU 72 libraries (`libicudata`, `libicuuc`, `libicui18n`) together because .NET
loads ICU dynamically for globalization.
The build rejects Qt5 libraries in the VLC export and rebuilds the plugin cache. It checks the files
and cache entries for video callbacks (vmem), ALSA, swscale, avcodec, Opus and the MP4, Matroska/WebM
and avformat demuxers. When changing this set, use the packaged AppImage to check video and audio in
BigMode, both on direct startup and when switching to and from the desktop.

## Host build requirements
- Docker with the Buildx plugin (for the locked BuildKit/Bookworm build pipeline)
- `curl` (to download packaging tools when no verified cached copy exists)
- `sha256sum` (normally provided by GNU coreutils)
- `flock` (util-linux) to serialize AppImage publication from a checkout

Updating the locked build environment additionally requires `jq` and a trusted host CA bundle
(`/etc/ssl/certs/ca-certificates.crt`, or an absolute path supplied through `SSL_CERT_FILE`);
normal AppImage builds do not require `jq`.

Verify that Buildx is available:

```bash
docker buildx version
```

On CachyOS and Arch Linux, install the plugin with:

```bash
sudo pacman -S docker-buildx
```

The generated AppImage does not depend on the host `libfuse2` userspace library. See [AppImage mounting and the FUSE fallback](../user/getting-started.md#if-the-appimage-cannot-mount) for runtime details.

## Build
```
chmod +x build/AppRun build/build-appimage.sh
./build/build-appimage.sh
```

Before starting Docker or creating a scratch directory, the script prepares `appimagetool` and the Type-2 runtime.
Their pinned SHA-256 values identify persistent copies under `.build-cache/appimage-tools/`. Every reuse
checks both the checksum and ELF header. Downloads are published atomically only after verification.
Once both tools are cached, this step needs no network connection. Other build steps can still need network
access. If a tool cannot be downloaded or verified, the build stops before Docker work begins and preserves
the preceding work. The tool cache is excluded from Git and the Docker context and can be
deleted when no build is using it; the next build will download the pinned tools again.

Each invocation uses its own `.build-work/appimage/run-*` directory. The script removes that directory at exit, so place reports and extractions in the current task's report directory. Package creation and verification of the three expected files precede publication into `dist/`. For private packaging trials use an isolated checkout. `RETROMIND_BUILDX_BUILDER` and `RETROMIND_APPIMAGE_BUILDER_IMAGE` can select separate Docker identities for that trial.

Official builds provide Retromind's ScreenScraper application credentials through two environment variables.
They are passed to BuildKit as secrets and embedded in the resulting assembly without being written to the
repository or printed by the build script:

```bash
RETROMIND_SCREENSCRAPER_DEVELOPER_ID=... \
RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD=... \
./build/build-appimage.sh
```

For repeatable local builds, the values can instead be stored as individual files in the Git-ignored
`.build-secrets/` directory:

```text
.build-secrets/RETROMIND_SCREENSCRAPER_DEVELOPER_ID
.build-secrets/RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD
```

Each file contains only its value. Restrict the directory and files to the local user (`chmod 700 .build-secrets`
and `chmod 600 .build-secrets/*`). Explicit environment variables take precedence over these files. Debug builds
also read the local files at runtime when started with the repository root as their working directory; release
builds receive the values only through the AppImage build script and embed them in the assembly.

Both credentials are optional for local builds, but ScreenScraper is unavailable when neither embedded credentials,
runtime variables nor local Debug credentials are present. Never embed ScreenScraper's separate developer-debug
password.

The version is read from `InformationalVersion` in `Retromind.csproj`. The build creates the primary release assets:

- `dist/Retromind-<version>-x86_64.AppImage`
- `dist/Retromind-<version>-x86_64.AppImage.zsync`
- `dist/Retromind-<version>-x86_64.AppImage.manifest.tsv`

The pinned appimagetool builds SquashFS with Zstandard level 19 and 512 KiB blocks.
The build manifest records these settings. A change in block size or compression can
reduce reuse of bytes from an older AppImage. When changing these settings, check a
local HTTP Range update against the last published AppImage and verify the resulting
SHA-256 alongside the download size.

The bundled hardware scenes use lossless WebP. When replacing shipped artwork, keep
the theme and system definition references aligned and verify the decoded RGBA pixels,
including transparent pixels. Legacy PNG themes remain usable in portable profiles.
The legacy system layout and its system resource pack update independently, so the
catalog recognizes both stock revisions of the converted layouts. For the artwork
migration, Retromind also checks older managed directories against the published
stock content before replacing them.

The tracked `build/appimage-environment.env` is the reviewed build-environment lock. It pins the Debian 12
Bookworm OCI digest, separate Debian and Debian Security snapshot imports, and the exact official .NET 10 SDK
archive with its SHA-512. The SDK archive contains the runtime used for publishing, so the downloaded SDK and
runtime are protected by the artifact checksum rather than only by a checksum of an installer script. Normal
builds neither resolve newer tags nor contact mutable Debian mirrors; they reuse these pins and the Docker cache.

Update the environment only as an explicit maintenance action:

```bash
./build/update-appimage-environment.sh
git diff -- build/appimage-environment.env
./build/build-appimage.sh
```

The update script first resolves and validates every candidate value, downloads and verifies the complete .NET
SDK archive, and tests the signed Bookworm snapshots in a disposable container. It keeps APT signature checking
enabled while disabling the expired `Valid-Until` check required by historical snapshots. The existing lock is
atomically replaced only after Debian 12, glibc 2.36, the FFmpeg 5 branch and all candidate values pass validation.
Snapshot package downloads use HTTPS. Before the first APT request, download retries are disabled to mitigate
CVE-2026-109518 in older base images. A shared upgrade gate requires both `apt` and `libapt-pkg6.0` to be at least
2.6.2 before further package installation or lock publication; old snapshots without the fix deliberately fail.
The disposable update container bootstraps HTTPS using the host CA bundle. Regular Docker builds copy the CA
bundle from the already pinned Rust base image into minimal Debian stages, preserving locked build inputs without
an initial HTTP package install or disabled TLS verification. All three package-installing AppImage stages use
the same upgrade gate. Offline regression tests are part of the C#/xUnit suite in
`tests/Retromind.Tests/Build`. After building the Release test project, run only these checks with
`dotnet test tests/Retromind.Tests/Retromind.Tests.csproj --configuration Release --no-build --no-restore --filter 'FullyQualifiedName~Retromind.Tests.Build.AppImage'`.
They require Linux, standard shell utilities (including `setsid`) and `jq`; downloads, package management and
Docker commands are replaced by local test doubles, so no actual AppImage build or network access is involved.
If any step fails, the old lock remains in place. Review and commit the lock change only after testing the resulting
AppImage. A tested AppImage is then the release artifact; the release process must upload that exact file rather
than rebuilding it.

Every build embeds `AppImageBuildManifest.tsv` under `usr/share/doc/retromind/` and writes the corresponding TSV
beside the AppImage. It records source revisions, actual builder facts and Debian package versions, ELF dependency
classification, and SHA-256 hashes of the native libraries actually placed in the AppDir. Only the external copy
contains the finished AppImage's SHA-256, avoiding a circular checksum. Debian package rows are explicitly scoped
to the `final-appimage-builder` stage; the separate Legendary and Comet build stages are identified by their source
and builder pins instead. The final AppDir is checked with the pinned Debian 12 glibc loader under the actual VLC
and bundled-helper library search profiles, including each ELF object's `RPATH`/`RUNPATH`. ELF `DT_NEEDED` entries
are treated as mandatory, while required host-provided glibc and compiler-runtime libraries are documented instead
of being reported as missing bundle files. This is not a complete analysis of libraries selected dynamically by
application-specific `dlopen()` calls. Optional helpers and intentionally omitted plugins are listed separately.

These mechanisms provide traceability and a reusable, locked environment. They do not by themselves make the
output bit-for-bit reproducible: build timestamps, compiler/tool behavior, downloaded source archives and signing
or packaging metadata can still affect bytes. The manifest explains what was used; the environment lock prevents
unrequested base/package/.NET movement; true reproducibility would additionally require controlling every input,
timestamp and nondeterministic build step and comparing independent builds.

The bundled Legendary source revision, build tool and final lock SHA-256 are pinned in
`build/legendary-version.env`. The [upstream lock refresh](https://github.com/legendary-gl/legendary/commit/170964e75affc0c04be467ec2b12879376738ef5)
includes certifi 2026.10.23. The builder applies `build/legendary-uv.lock.patch` for the subsequent
[urllib3](https://github.com/urllib3/urllib3/security/advisories/GHSA-rhw4-jf8v-p749) and
[filelock](https://github.com/advisories/GHSA-386w-3w6q-9c53) fixes, checks the resulting hash and
installs with `uv sync --frozen`. The Bookworm builder uses Python 3.11.

To reproduce the patch, run the pinned uv in a clean copy of the verified upstream source.
Review the diff (exit 1 for differences), then compare the hash with `LEGENDARY_LOCK_SHA256`.

```bash
cp uv.lock upstream.lock
uv lock --upgrade-package urllib3==2.8.1 --upgrade-package 'filelock<=4.7.0' --default-index https://pypi.org/simple
diff -U0 --label uv.lock --label uv.lock upstream.lock uv.lock > legendary-uv.lock.patch
sha256sum uv.lock
```

On the next update, drop the patch when upstream covers both fixes. Inspect the packaged metadata and
certificate bundle, then test Epic sign-in and downloads. Requests normally reads PyInstaller's bundled
certifi roots. A process-specific `REQUESTS_CA_BUNDLE` takes precedence, with `CURL_CA_BUNDLE` as fallback.
Check the [executable selected for an existing profile](../integrations/epic-games.md) as well.

The Retromind-specific Comet fork revision, protocol submodule, and exact Rust builder image are pinned in
`build/comet-version.env`. See the [Comet handoff](../comet-fork.md). Comet's committed `Cargo.lock` supplies the Rust dependency versions and checksums.
Update these pins together, rebuild the AppImage, and verify the secure stdin credential contract before changing
the bundled Comet version. Runtime compatibility remains experimental and varies between games.

**Upcoming in 0.2.6-alpha:** the official itch.io Butler 15.32.0 Linux x86-64 distribution is bundled with its native libraries and source and license notices. See [Butler distribution and source pins](https://github.com/Dark574/Retromind/blob/main/build/butler-version.env) and the [Butler process boundary](../architecture.md#itchio-account-and-catalog).

The script uses an isolated Buildx builder named `retromind-appimage-v2`. Its BuildKit configuration reserves a
separate cache for downloaded and compiled Comet dependencies. After every build attempt, including a failed or
interrupted one, the script removes its temporary export container and limits regular builder layers to 30 GB;
the separate dependency cache is not included in that limit. Obsolete Retromind builder images are removed after
a successful build. The regular-layer cache limit can be changed for a single build without affecting other
Docker builders:

```bash
RETROMIND_BUILDX_CACHE_LIMIT=10gb ./build/build-appimage.sh
```

This override controls only the final pruning pass. Automatic BuildKit GC retains the limits configured
when the builder was created from `build/buildkitd.appimage.toml`; increasing the override alone does not
raise that automatic limit. The current 30 GiB limit is unchanged. Nested `bin`/`obj` directories, including
local test outputs, are excluded from the Docker context to avoid filling it with generated files.

The Dockerfile restores the Linux x64 self-contained .NET dependencies in a dedicated layer using
`Retromind.csproj`, `Directory.Build.props`, `Directory.Build.targets` and `global.json`. A source allowlist excludes local working data and benchmark projects from the Docker context. Changes to application sources or embedded build credentials reuse
that layer, and publishing uses `--no-restore`. The native bundles, archive readers, Butler, and builder
environment facts are prepared independently from the application build. The final image receives only
the application publish output from its build stage. Its source tree, intermediate files, and NuGet
packages remain in the BuildKit cache, reducing the image transferred by `--load`. Changing dependency
inputs or the pinned SDK invalidates the restore layer. Changing the native tool or package pins
invalidates the affected runtime layers.

Docker caching is only an optimization. The committed OCI digest, snapshot timestamps and verified download
hashes are the persistent environment definition when caches are empty or moved to another machine. The
Dockerfile frontend is likewise pinned by OCI digest; Docker Engine and Buildx remain host tools and are part of
the documented reproducibility boundary.

After the first successful build with `retromind-appimage-v2`, the obsolete cache from the former builder can be
removed once with `docker buildx rm retromind-appimage`.

See the [Release Checklist](../release-checklist.md) for the checks before publishing an AppImage.
