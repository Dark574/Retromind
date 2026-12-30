# Video and display

[Documentation index](../documentation.md)

## LibVLC hardware decoding

Retromind uses **LibVLC** for video previews in BigMode.
The hardware decoding mode is configurable via `app_settings.json`:

```jsonc
"VlcHardwareDecodeMode": "none" // or "auto", "vaapi"
```

Supported values (depend on the host system / VLC build):

- `"none"`
  Always use software decoding.
  Safest default for unknown systems and portable AppImage builds.

- `"auto"`
  Let VLC/FFmpeg pick a suitable hardware backend if available.
  Good compromise on well-configured desktop systems.

- `"vaapi"`
  Force VAAPI hardware decoding on compatible Linux systems (Intel/AMD iGPU).
  Can noticeably reduce CPU usage and make high-resolution videos smoother,
  but may fail on systems with broken/incomplete VAAPI setups.

If the value is missing or invalid, Retromind falls back to `"none"`.

For the **AppImage**, `"none"` is recommended as default for maximum compatibility.
On your own machine you can set `"vaapi"` in `app_settings.json` if VAAPI works
well (e.g. smoother BigMode videos, lower CPU load).

## Wayland and X11

Retromind uses X11/XWayland by default. Avalonia 12.2.2's native Wayland backend is available as an
**experimental opt-in**:

```bash
./Retromind-<version>-x86_64.AppImage --avalonia-platform=wayland
```

For source builds, pass the Retromind argument after the `dotnet run` separator:

```bash
dotnet run --project Retromind.csproj -- --avalonia-platform=wayland
```

When Wayland is requested, Retromind uses Avalonia's Wayland initialization fallback and starts with X11
if the native backend cannot be initialized. Omit the option or pass `--avalonia-platform=x11` to select
X11 explicitly. `--avalonia-platform=auto` intentionally keeps the stable X11 default; Wayland always
requires an explicit opt-in.

The Wayland backend is still classified as experimental by Avalonia. Retromind also depends on native
integration for **LibVLC video embedding**, so this path needs additional real-world testing. The embedded
GOG login uses WPE WebKit's offscreen renderer and is independent of the selected Avalonia X11/Wayland backend.

Source: <https://docs.avaloniaui.net/docs/platform-specific-guides/linux#wayland>
