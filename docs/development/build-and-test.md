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
dotnet restore Retromind.sln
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

The standard checkout builds into `.build-work/dotnet/`. Compiler outputs are grouped under `bin/` and `obj/` by project and by configuration, target framework and any explicitly specified runtime identifier. The SDK keeps NuGet restore metadata in the project's `obj` directory. Publish output and test results have separate subdirectories. CI uses the same layout for restore, Release build and the subsequent test command.

The app built or published into this standard layout uses the checkout's ignored `.retromind-dev/` as its persistent development profile. You can copy `app_settings.sample.json` there as `app_settings.json` before launch. Profiles from older `bin/` directories stay at their existing paths. A standalone publish outside the standard checkout output remains portable under its own application directory. An AppImage still uses the directory containing the AppImage file. See the [portable configuration guide](../user/portable-library.md).

For long checks, run the command with `build/run-local.sh`. With `--short-tmp` the helper uses a private short path for Unix sockets. Use `RETROMIND_LOCAL_REPORT_ROOT` for the current task's evidence and `RETROMIND_LOCAL_WORK_DIR` for an alternative scratch root. Keep independent concurrent builds in separate checkouts or give them separate artifact roots. The helper deletes its own temporary directory when the command ends. A single command log goes into `logs/` under the report root.

See [AppImage packaging](appimage.md) and the [synthetic desktop scroll benchmark](../../benchmarks/desktop-cover-scroll/REPRODUCE.md).
