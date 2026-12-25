# AGENTS.md

Guidance for coding agents working on **Retromind**.

## Project at a glance
- Desktop app: **C# + Avalonia**
- Target framework: **.NET 10** (`net10.0`)
- Primary platform: **Linux**
- State: early alpha (breaking data-format changes are acceptable when intentional)

## Architecture

Before making architectural decisions, read:

- docs/architecture.md

Treat this document as the authoritative source for:
- application architecture
- layer responsibilities
- dependency direction
- service boundaries
- MVVM rules

If architecture.md conflicts with implementation details found elsewhere,
follow architecture.md unless explicitly instructed otherwise.

## Domain-specific guidance

Retromind contains a complex launch pipeline.

Before modifying launch behavior, review:
- Services/LauncherService.cs
- docs/architecture.md

Important:
- Emulator launch configuration is inherited through
  Emulator -> Node -> MediaItem
- Relative path portability is intentional
- Wine/Proton/UMU handling has platform-specific behavior
- Wrapper chains are folded intentionally and must preserve execution order

## Repository map
- `Program.cs`, `App.axaml*`: app bootstrap and shell
- `ViewModels/`, `Views/`: MVVM UI layers
- `Services/`: business logic and external integrations
- `Models/`: domain/data models
- `Helpers/`, `Extensions/`: shared utilities and UI/behavior extensions
- `Themes/`: runtime themes and assets
- `Resources/`: localization and resources
- `build/`: packaging/migration scripts (AppImage + import tooling)
- `docs/`: project docs and changelog

## Working rules
- Keep changes focused and minimal; avoid broad refactors unless requested.
- Preserve architecture boundaries (MVVM, service separation, theme loading behavior).
- Prefer additive changes over behavior rewrites when touching import/migration logic.
- Follow current style conventions and nullable behavior (`<Nullable>enable</Nullable>`).
- Do not add new third-party dependencies unless explicitly requested.

## Local test and build scratch space

- Run large local checks with `build/run-local.sh -- <command>`. The helper gives each invocation a disposable directory and its own process group. Use `RETROMIND_LOCAL_WORK_DIR` to choose another work root and `RETROMIND_LOCAL_REPORT_ROOT` to group evidence under `.build-work/releases/<version>/<task>/`.
- Use `--short-tmp` for Linux tests that need short Unix-socket paths. A private mount exposes the SSD-backed directory through a short path.
- Put reports and final test artifacts in `$RETROMIND_LOCAL_REPORT_DIR`. The helper collects lone command logs in the report root's `logs/` directory. Use `$RETROMIND_LOCAL_RUN_DIR` for disposable checkouts, extractions and test profiles. Use `--no-log` for runs with their own diagnostics.
- Normal .NET outputs and test results go to `.build-work/dotnet/`. Keep reviewed build and benchmark sources in `build/` and `benchmarks/`. Keep distribution files in `dist/`, verified reusable packaging tools in `.build-cache/` and durable development data in `.retromind-dev/`. Keep production data and recovery backups at their established locations.
- Review versioned work only after publication and personal approval. Protect review references and retained test packages. The [release checklist](docs/release-checklist.md#local-work-after-publication) describes the read-only preview.

## Local test execution and process management

- Run only one full Retromind test suite at a time.
- Complete implementation work and targeted regression tests before starting the full test suite whenever possible.
- Do not run additional Retromind tests, builds, performance benchmarks or KDE/Wayland acceptance checks concurrently with a full test suite.
- Run resource-intensive validation steps sequentially to avoid interference and preserve measurement comparability.
- While a full test suite is running, continue with static analysis, documentation or evaluation of completed results where useful.
- Wait for an existing test run to finish before starting a replacement run, even if the implementation has changed in the meantime.
- An unexpected tool session termination does not establish that its child processes have exited. Verify the actual process state before starting another run or removing scratch directories.
- Never terminate unrelated processes or test runs belonging to another session.
- Record test results and process exit codes separately. Never suppress, override or reinterpret a failing exit code.
- Investigate unexpected process termination using existing diagnostics before scheduling additional full test runs.

## Changelog
- Changelog entries must describe user-visible changes, not implementation details.
- Do not add entries for refactoring, tests, internal architecture, or implementation details unless they change observable behavior.
- Combine multiple technical changes that produce the same user-visible improvement into a single entry.
- Write changelog entries from the user's perspective, not the developer's perspective.

## Portability and filesystem constraints
- Treat relative path behavior as critical (USB/AppImage portable usage).
- Do not silently convert portable-relative paths to absolute paths.
- Keep AppImage/portable env behavior intact (`APPIMAGE`, HOME/XDG overrides).
- Never commit runtime/user-generated data:
  - `Library/`
  - `app_settings.json`
  - `retromind_tree.json` and migration/backup variants
  - local logs or ad-hoc test artifacts

## Generated/managed files
- Do not hand-edit generated artifacts unless the task explicitly requires it.
- If generated files must change, modify the source and regenerate in a reproducible way.
- Keep migration scripts and docs in sync when CLI options or behavior change.

## High-impact areas (treat carefully)
- Launch/emulator path handling (absolute vs relative portability logic)
- AppImage-specific behavior and environment detection
- LibVLC integration and BigMode playback transitions
- Serialization contracts (`app_settings.json`, `retromind_tree.json`)
- Import/migration ordering and media matching rules

## Handoff expectations
- Summarize exactly what changed and why.
- List validation commands executed and their outcomes.
- Explicitly call out unverified paths, platform assumptions, and risks.

## Validation

Before completing a task:

- Build the project if code was modified.
- Fix compile errors introduced by the change.
- Do not claim success without validation.

Preferred validation:

```bash
dotnet build Retromind.csproj
```

If validation cannot be executed, explicitly state why.
