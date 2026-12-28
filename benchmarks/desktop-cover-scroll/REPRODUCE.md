# Reproduce the desktop cover-scroll benchmark

Run from the root of a fresh Retromind Git checkout on Linux. Use the [.NET build prerequisites](../../docs/development/build-and-test.md), Python 3 with Pillow, Noto Sans Bold or DejaVu Sans Bold, KWin with its virtual Wayland backend, KScreen, D-Bus, the `de_DE.UTF-8` locale, and Linux user/network namespaces. Spectacle is used only for the separate image-control processes. These commands use fish.

## Commands

Short function check with 240 items. This checks both modes, the memory probe and image controls.

```fish
env RETROMIND_LOCAL_REPORT_ROOT="$PWD/.build-work/releases/0.2.6-alpha/A3" \
    bash benchmarks/desktop-cover-scroll/run-benchmark.sh --smoke 240
```

Full matrix with 5,000 and 20,000 items.

```fish
env RETROMIND_LOCAL_REPORT_ROOT="$PWD/.build-work/releases/0.2.6-alpha/A3" \
    bash benchmarks/desktop-cover-scroll/run-benchmark.sh --suite 5000 20000
```

The original positional invocation still runs the first and warm **2D** sequences with the standard library, independently for each size. The `library-<size>/timings.json` blocks retain their `frameTimes` and `dispatcherTimes` arrays. Its optional screenshots now live under `library-<size>/control`.

```fish
env RETROMIND_SCROLL_CAPTURE=0 bash benchmarks/desktop-cover-scroll/run-benchmark.sh 5000 20000
```

`RETROMIND_SCROLL_CAPTURE=0` also skips image controls in the short function check. The full matrix always includes image controls. `NUGET_PACKAGES` can point at an existing restore cache. A new environment can restore the SDK's required packages normally. `RETROMIND_LOCAL_WORK_DIR` and `RETROMIND_LOCAL_REPORT_ROOT` choose the scratch and evidence roots used by [run-local.sh](../../build/run-local.sh).

## What the runner records

The runner archives `HEAD`, overlays proposed source files, and uses the benchmark sources from that copy. The extra C# probe and startup hookup are compiled only in this copy. No historical artifacts, artwork or profiles are read. Generated media, home and XDG directories, and build outputs live under the disposable run root. Each process starts in a new private KWin and D-Bus session. Retromind runs in its own network namespace. The runner verifies the active 2560×1440, 60 Hz, scale-1 virtual output. The probe checks the actual Wayland backend, window size and render scale. The report retains the commit, overlay, build and source hashes, host information, compositor output, process status and per-profile data. Run resource-intensive checks serially.

The standard library keeps the established four synthetic covers and aspect ratios, initial screenshots, stable IDs, every eleventh missing cover and one intentionally invalid cover file. The mixed library preserves the eight packaging slots from 3D.6 and its original placement of flattened 3D cover PNGs, spine PNGs and logos. Slots 3 and 6 now also have back artwork (zero-based). The actual shelf renders the model for other items, and the cover fallback can display a composed title or logo. Back art is loaded by the rotatable inspector rather than by the normal grid. The mixed control opens that inspector on a visible item with back artwork and rotates it for a separate image. `fixture.json` records per-size counts, image dimensions and hashes, the fonts and the counts of invalid inputs and expected front sources. The synthetic sources are shared with hard links inside each generated profile, while the app encounters the normal distinct artwork paths.

There are three fresh timing processes per stock and size. The mode order alternates and is recorded in `plan.tsv`. Each view starts at the top after the preceding reset. The first pass follows startup, initial cover loading, and the mode transition as appropriate. The warm pass revisits the same area within the same process. This can reuse decoded images, rendered assets and OS file pages. The runner builds and generates fixtures immediately beforehand, and it does not purge the system page cache. A first pass is not a cold-cache claim. After both passes the deep traversal uses twelve fixed fractions of the scrollable range observed at that point, including several reversals and the end. The positional 2D entry point omits the deep traversal.

## Measurement and validation

The initial selection dwell is 350 ms. First and warm retain 58 assignments of `(index % 24) × 57` DIPs, ten width alternations (240 and 250), and 24 assignments to the first 15 items. The start and returns at indices 0, 24 and 48 are retained and separately summarized. Reaffirming the current value is recorded with `effective=false`. The legacy call can clamp historical offsets if its library is very small. Deep offsets and the effective viewport must match the requested destination. Mode checks use the view model and grid flags, the actual completion of the shelf transition, and realized tiles and artwork. After each measured callback the probe checks the resulting value and records a visible ID. The raw report marks partial output and invalid steps on error.

Both clocks start immediately before the action. The first ends when the enqueued Render-priority dispatcher callback starts. The second ends inside the following Avalonia animation-frame callback. Layout and action verification happens afterward. These durations do not measure display presentation. The deep-offset tolerance is two DIPs. A frame deadline is four seconds and the process has a separate outer deadline. Invalid modes, unmatched goals, mismatched counts, missing data or failed processes cause a failing analysis exit status and are listed in `Ungueltig.tsv`.

Screenshot and memory processes are separate from timing. The matrix runs all action blocks in one fresh memory process per size and stock. It samples PSS and RSS, the managed heap, the bitmap cache entry count and decoded bytes, and realized tiles at block end. Managed allocations are the difference of process counters at the start and end of **each block** and include the probe's in-block observations and application background work. They are not isolated renderer allocations. Timing processes never call the memory sampler or capture images. The analyzer ignores timing fields of memory and control processes for performance statistics.

`Einzelwerte.tsv` contains the accepted timing samples and step state. `Laufstatistik.tsv` gives median, p95 and maximum per process, view and action. The p95 is the nearest rank, `ceil(0.95 × n)` in ascending order, so the p95 of twelve observations equals the maximum. `Wiederholungen.tsv` gives the median of the individual run p95 values, their minimum, maximum, range and sample standard deviation (`n−1`, blank for one run). `TiefeSpruenge.tsv` lists every deep destination with the slowest dispatcher and frame samples marked separately. `Speicher.tsv` and `Sichtpruefung.tsv` contain the memory snapshots and viewport checks. Input JSON, fixture manifests, profiles' process logs, and the control PNGs stay in the report directory. Re-run the analysis without starting Retromind using `python3 benchmarks/desktop-cover-scroll/analyze-benchmark.py <run-directory>`.

Historical experiments used related fixture layouts and a different measurement probe. Compare numerical deltas only when probe, traversal, stock, compositor and process conditions are verified to match. The shelf-save timings in A2 measure a different operation and have a separate report.
