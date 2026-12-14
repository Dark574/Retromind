# Build and test

[Documentation index](../documentation.md)

## System requirements

- .NET SDK 10.0
- C compiler (`cc`, GCC or Clang) for the bundled rcheevos/libchdr hash library
- LibVLC runtime
- Linux with an X11/XWayland session or the [experimental Wayland backend](../user/video-and-display.md#wayland-and-x11)

**Upcoming in 0.2.6-alpha:** Linux source builds also require the libarchive development headers (`libarchive-dev` on Debian or Ubuntu). itch.io RAR validation uses `7zz` or `7z` with RAR support. The AppImage bundles both readers.

## Build and run
### IDE

Open `Retromind.sln` in your preferred .NET-compatible IDE, select `Retromind` as the startup project, and build and run it.

### CLI
```bash
dotnet restore
dotnet run --project Retromind.csproj
```

Start directly in BigMode:
```bash
dotnet run --project Retromind.csproj -- --bigmode
```

Or (if you run the built app directly):
```bash
./Retromind --bigmode
```

## Tests

The automated test suite is risk-focused. It protects the GOG install/uninstall
directory boundary, Retromind's portable path contract, prefix-path handling, category-scoped metadata
suggestions, and deterministic search-query matching. The tests use isolated temporary directories (under `/tmp` by default) and include Linux symbolic-link, case-sensitivity, path-containment, migration, library-relocation,
and played/not-played filter cases.

Run the complete solution test suite:

```bash
dotnet test Retromind.sln
```

The test project lives in `tests/Retromind.Tests/`. See the [architecture testing section](../architecture.md#automated-tests) for scope and isolation. New tests should preferably target deterministic
business rules, persistence behavior, path safety, multi-disc recognition, and scraper matching rather
than Avalonia view details.

## Source build configuration

The portable data root is the application output directory. To preconfigure a source build, copy [`app_settings.sample.json`](https://github.com/Dark574/Retromind/blob/main/app_settings.sample.json) there as `app_settings.json` and adjust it before starting Retromind. See the [portable configuration guide](../user/portable-library.md) for the runtime layout.

For large local checks, use `build/run-local.sh -- <command>` as described in [AGENTS.md](https://github.com/Dark574/Retromind/blob/main/AGENTS.md#local-test-and-build-scratch-space). See [AppImage packaging](appimage.md) for the portable release build.
