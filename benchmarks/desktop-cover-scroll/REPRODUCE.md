# Desktop cover scroll with synthetic covers

Run from a Retromind checkout on Linux. Requirements are the [.NET build prerequisites](../../docs/development/build-and-test.md), Python 3 with Pillow, Noto Sans Bold or DejaVu Sans Bold, KDE's virtual KWin Wayland backend, KScreen, D-Bus, the German UTF-8 locale and Linux user/network namespaces. Spectacle records the actual compositor image. Use `RETROMIND_SCROLL_CAPTURE=0` for a run without that capture step.

```bash
RETROMIND_LOCAL_REPORT_ROOT="$PWD/.build-work/releases/0.2.6-alpha/Projektbereinigung/scroll" \
    bash benchmarks/desktop-cover-scroll/run-benchmark.sh 5000 20000
```

The runner exports the commit and proposed source files to a disposable directory and adds the probe there. It builds Release and starts separate processes in private virtual KDE sessions at 2560×1440 and 100% scaling. Generated cover PNGs, profiles and build products stay in the temporary run directory. The network is disabled for Retromind. Reports include the commit, source deviations, compositor mode, screenshot, logs and raw timing samples.

The 3D.1 comparison used the same first selection, start delay, 58 changes of scroll offset, ten zoom changes, 24 selection changes and a second pass in the same process. This tool uses the synthetic front covers, screenshot placement and regular library file names from that comparison. The C64 box image and other 3D-only fixture data are outside this 2D measurement. The shorter probe preparation and a different process or host load can affect timing. Record those conditions before comparing with prior results.

`dispatcherTimes` measures time to service the render-priority dispatcher operation. `frameTimes` measures time to the next Avalonia frame callback. The callback does not measure compositor presentation. Report the two series separately with median, p95 and maximum. At 60 Hz one presentation interval is approximately 16.7 ms.

Historical cover-scroll and decoder experiments used other fixtures, instrumentation and traversal plans. Their private reference data is useful for repeating their own comparisons. This entry point needs only the generator.
