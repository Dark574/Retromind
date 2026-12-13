using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using LibVLCSharp.Shared;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;

namespace Retromind;

internal sealed class Program
{
    internal static string? ItchHostStateHome { get; private set; }

    // NOTE:
    // Do not touch Avalonia / UI APIs before AppMain is called. Things aren't initialized yet.

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.FirstOrDefault() == Services.Downloads.DownloadProcessLifetime.WorkerArgument)
        {
            Environment.ExitCode = Services.Downloads.DownloadProcessLifetime.RunWorkerAsync(args).GetAwaiter().GetResult();
            return;
        }

        bool isBigModeOnly = args.Contains("--bigmode");
        bool useWayland = ConfigureLinuxDisplayBackend(args);

        ApplicationInstanceLock applicationInstanceLock;
        try
        {
            applicationInstanceLock = ApplicationInstanceLock.Acquire(AppPaths.DataRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(
                "[Startup] Retromind is already running for this data directory, " +
                "or the exclusive instance lock is unavailable.");
            Console.Error.WriteLine($"[Startup] Data directory: {AppPaths.DataRoot}");
            Console.Error.WriteLine($"[Startup] Lock error: {ex.Message}");
            Environment.ExitCode = 1;
            return;
        }

        using (applicationInstanceLock)
        {
            RunApplication(args, isBigModeOnly, useWayland);
        }
    }

    private static void RunApplication(string[] args, bool isBigModeOnly, bool useWayland)
    {
        (SettingsService Service, AppSettings? Settings) startupSettings;
        try
        {
            startupSettings = PrepareStartupSettingsAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"[Startup] {ex.Message}");
            if (ex.InnerException is { } cause)
                Console.Error.WriteLine($"[Startup] {cause.Message}");
            Environment.ExitCode = 1;
            return;
        }

        // The metadata recovery window has no playback or provider dependencies.
        if (startupSettings.Settings != null)
        {
            try
            {
                Core.Initialize();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"VLC Init Failed: {ex.Message}");
                Environment.ExitCode = 1;
                return;
            }
        }

        BuildAvaloniaApp(isBigModeOnly, useWayland, startupSettings)
            .StartWithClassicDesktopLifetime(args);
    }

    // Called after acquiring the instance lock and before any file-backed component starts.
    internal static async Task<(SettingsService Service, AppSettings? Settings)> PrepareStartupSettingsAsync()
    {
        new MetadataRestoreTransaction(AppPaths.DataRoot).Recover();
        var service = new SettingsService();
        try
        {
            var settings = await service.LoadAsync().ConfigureAwait(false);
            ItchHostStateHome = Services.Stores.Itch.ItchHostState.CaptureStateHome();
            PortableEnvironment.ApplyPortableXdgPaths(settings);
            return (service, settings);
        }
        catch (SettingsLoadException ex)
        {
            Console.Error.WriteLine($"[Startup] {ex.Message}");
            return (service, null);
        }
    }

    private static bool ConfigureLinuxDisplayBackend(string[] args)
    {
        var platformArg = args.FirstOrDefault(a =>
            a.StartsWith("--avalonia-platform=", StringComparison.OrdinalIgnoreCase));
        var platformValue = platformArg?.Split('=', 2).ElementAtOrDefault(1)?.Trim();
        var useWayland = string.Equals(platformValue, "wayland", StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(platformValue) &&
            !useWayland &&
            !platformValue.Equals("x11", StringComparison.OrdinalIgnoreCase) &&
            !platformValue.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"[Startup] Unknown Avalonia platform '{platformValue}'. Using x11.");
        }
        else if (platformValue?.Equals("auto", StringComparison.OrdinalIgnoreCase) == true)
        {
            Console.WriteLine("[Startup] Native Wayland requires explicit opt-in. Using x11 for --avalonia-platform=auto.");
        }

        var selectedPlatform = useWayland ? "wayland" : "x11";
        Environment.SetEnvironmentVariable("AVALONIA_PLATFORM", selectedPlatform);

        if (useWayland)
        {
            Console.WriteLine("[Startup] Native Wayland requested; x11 remains the initialization fallback.");
        }

        return useWayland;
    }

    // Avalonia configuration, used by the application
    public static AppBuilder BuildAvaloniaApp(bool isBigModeOnly, bool useWayland = false) =>
        BuildAvaloniaApp(isBigModeOnly, useWayland, startupSettings: null);

    private static AppBuilder BuildAvaloniaApp(bool isBigModeOnly, bool useWayland,
        (SettingsService Service, AppSettings? Settings)? startupSettings)
    {
        LinuxHarfBuzz.Register();
        var builder = AppBuilder.Configure(() => new App
            {
                StartupSettings = startupSettings,
                IsBigModeOnly = isBigModeOnly,
                IsWaylandRequested = useWayland
            })
            .UsePlatformDetect();

        if (OperatingSystem.IsLinux())
        {
            // Native X11 popup windows can retain their initially constrained size
            // after a context menu finishes measuring. Keeping popups in Avalonia's
            // overlay lets the normal layout pass size and reposition them correctly.
            // Wayland ignores this X11-specific option; it also covers Wayland fallback.
            builder = builder.With(new X11PlatformOptions
            {
                OverlayPopups = true,
            });
        }

        if (OperatingSystem.IsLinux() && useWayland)
        {
            // Wayland negotiates server-side decorations while creating the
            // platform window, before MainWindow.axaml can request none. KWin
            // can therefore briefly show a decorated normal window. Retromind
            // supplies its own window chrome, so suppress SSD negotiation from
            // the outset.
            // TODO: Re-test the startup reveal and decoration behavior whenever
            // Avalonia is updated; ForceDrawnDecorations is an experimental API.
#pragma warning disable AVALONIA_WAYLAND_FORCE_CSD
            builder = builder
                .With(new WaylandPlatformOptions { ForceDrawnDecorations = true })
                .UseWaylandWithFallback();
#pragma warning restore AVALONIA_WAYLAND_FORCE_CSD
        }

        return builder
            .WithInterFont()
            .AfterPlatformServicesSetup(LinuxSkiaPngDecoder.Configure)
            // Only log errors (suppress most binding warnings like "Value is null")
            .LogToTrace(Avalonia.Logging.LogEventLevel.Error);
    }
    
    // Avalonia designer configuration, MUST be parameterless
    // The designer looks for a public static BuildAvaloniaApp() -> AppBuilder
    public static AppBuilder BuildAvaloniaApp()
    {
        // Designer: always start in "normal" mode (no --bigmode).
        return BuildAvaloniaApp(isBigModeOnly: false);
    }
}
