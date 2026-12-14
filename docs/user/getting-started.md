# Getting started

[Documentation index](../documentation.md)

## Version and system requirements

The last published release is [0.2.5-alpha](https://github.com/Dark574/Retromind/releases/tag/v0.2.5-alpha). Use the [README at the release tag](https://github.com/Dark574/Retromind/tree/v0.2.5-alpha#readme) for instructions specific to that version. This guide also marks changes that are **Upcoming in 0.2.6-alpha**.

- Linux x86_64 with glibc 2.36 or newer
- X11/XWayland desktop session by default; native Wayland is available as an experimental opt-in

The self-contained AppImage bundles .NET, LibVLC and the required helper tools.

Retromind is primarily developed and tested on CachyOS. The AppImage is built on Debian 12. Other Linux distributions are expected to work, with compatibility varying by distribution. Reports and contributions are welcome. See [Build and test](../development/build-and-test.md#system-requirements) for source-build requirements.

## First run

1. Download the AppImage from [GitHub Releases](https://github.com/Dark574/Retromind/releases).
2. Replace `<version>` with the downloaded file’s version and run:

   ```bash
   chmod +x Retromind-<version>-x86_64.AppImage
   ./Retromind-<version>-x86_64.AppImage
   ```

3. Retromind creates `app_settings.json` in the AppImage directory. Keep this folder writable.
4. Optionally configure [metadata providers and credentials](../integrations/scrapers.md) in Settings.

To start directly in [BigMode](bigmode.md):

```bash
./Retromind-<version>-x86_64.AppImage --bigmode
```

See [Video and display](video-and-display.md#wayland-and-x11) for the experimental native Wayland option.

## Update the AppImage

Replace the AppImage in the same directory to keep the existing library and settings. The AppImage contains GitHub Releases update information. The matching `.AppImage.zsync` file is optional metadata for compatible delta-update tools.

Early alpha releases aim to preserve existing libraries and settings. Data formats such as `retromind_tree.json` and `app_settings.json` can still evolve, and individual releases may require migration or manual adjustment. Check the [release notes](https://github.com/Dark574/Retromind/releases) and [changelog](../CHANGELOG.md). Keep a current [metadata backup](portable-library.md#metadata-backups) and a copy of the full library before updating.

## If the AppImage cannot mount

Normal AppImage mounting needs Linux kernel FUSE support. The bundled runtime works without the host `libfuse2` userspace library. If FUSE mounting is unavailable, the AppImage runtime can extract and run the contents:

```bash
APPIMAGE_EXTRACT_AND_RUN=1 ./Retromind-<version>-x86_64.AppImage
```

See the [AppImage runtime guide](https://docs.appimage.org/user-guide/troubleshooting/fuse.html#extract-and-run-type-2-appimages)
for details on this fallback.
