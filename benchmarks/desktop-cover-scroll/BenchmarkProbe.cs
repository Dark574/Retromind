using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind;

internal static class ScrollBenchmark
{
    internal static async Task Run(MainWindow window, MainWindowViewModel desktop, string output)
    {
        try
        {
            desktop.SelectedNode = desktop.RootItems.First(node => node.Items.Count > 10);
            var area = await Wait(() => window.GetVisualDescendants().OfType<MediaAreaView>()
                .FirstOrDefault(view => view.IsVisible));
            var model = (MediaAreaViewModel)area.DataContext!;
            var grid = area.FindControl<CoverGridListBox>("MediaList")!;
            var scroll = await Wait(() => grid.Scroll as ScrollViewer);
            await Wait(() => grid.GetVisualDescendants().OfType<CoverGridTile>().FirstOrDefault());

            model.SelectedMediaItem = model.FilteredItems[0];
            grid.Focus();
            await Task.Delay(350);
            Capture(window, output);
            await CaptureComposited(output);

            var measurements = new List<object>();
            await Measure("2D", window, grid, scroll, model, measurements);
            await Measure("2D-warm", window, grid, scroll, model, measurements);
            File.WriteAllText(Path.Combine(output, "timings.json"), JsonSerializer.Serialize(new
            {
                count = model.FilteredItems.Count,
                window = window.Bounds.ToString(),
                window.RenderScaling,
                backend = window.PlatformImpl?.GetType().FullName,
                uiCulture = CultureInfo.CurrentUICulture.Name,
                theme = window.ActualThemeVariant.ToString(),
                measurements
            }));
        }
        catch (Exception exception)
        {
            File.WriteAllText(Path.Combine(output, "ERROR.txt"), exception.ToString());
            Environment.ExitCode = 1;
        }
        finally
        {
            window.Close();
        }
    }

    private static async Task Measure(string mode, Window window, CoverGridListBox grid, ScrollViewer scroll,
        MediaAreaViewModel model, List<object> output)
    {
        var stopwatch = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var allocated = GC.GetTotalAllocatedBytes();
        foreach (var (action, count) in new[] { ("Scroll", 58), ("Zoom", 10), ("Select", 24) })
        {
            var frameTimes = new double[count];
            var dispatcherTimes = new double[count];
            for (var index = 0; index < count; index++)
            {
                var start = stopwatch.Elapsed.TotalMilliseconds;
                switch (action)
                {
                    case "Scroll": scroll.Offset = new Vector(0, index % 24 * 57); break;
                    case "Zoom": model.ItemWidth = index % 2 == 0 ? 240 : 250; break;
                    case "Select": model.SelectedMediaItem = model.FilteredItems[index % 15]; break;
                }

                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
                dispatcherTimes[index] = stopwatch.Elapsed.TotalMilliseconds - start;
                TaskCompletionSource frame = new(TaskCreationOptions.RunContinuationsAsynchronously);
                window.RequestAnimationFrame(_ => frame.SetResult());
                await frame.Task.WaitAsync(TimeSpan.FromSeconds(4));
                frameTimes[index] = stopwatch.Elapsed.TotalMilliseconds - start;
            }

            process.Refresh();
            output.Add(new
            {
                mode, action, frameTimes, dispatcherTimes,
                process.WorkingSet64,
                managed = GC.GetTotalMemory(false),
                allocated = GC.GetTotalAllocatedBytes() - allocated,
                cache = AsyncImageHelper.GetCacheUsage().ToString(),
                activeTiles = grid.GetVisualDescendants().OfType<CoverGridTile>().Count()
            });
        }

        model.ItemWidth = 250;
        scroll.Offset = new Vector(0, 0);
        model.SelectedMediaItem = model.FilteredItems[0];
    }

    private static async Task<T> Wait<T>(Func<T?> find) where T : class
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (find() is { } result)
                return result;
            await Task.Delay(50);
        }
        throw new TimeoutException("The private window or control did not appear.");
    }

    private static async Task CaptureComposited(string output)
    {
        if (Environment.GetEnvironmentVariable("RETROMIND_SCROLL_CAPTURE") != "1" ||
            Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != "wayland-retromind-scroll" ||
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")?.StartsWith("/tmp/rm-scroll.", StringComparison.Ordinal) != true)
            return;

        var target = Path.Combine(output, "2D-KWin.png");
        var command = new ProcessStartInfo("/usr/bin/timeout") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in new[] { "5s", "/usr/bin/spectacle", "-b", "-n", "-f", "-o", target })
            command.ArgumentList.Add(argument);

        using var tool = Process.Start(command)!;
        var stdout = tool.StandardOutput.ReadToEndAsync();
        var stderr = tool.StandardError.ReadToEndAsync();
        await tool.WaitForExitAsync();
        File.WriteAllText(Path.Combine(output, "spectacle.log"), $"{tool.ExitCode} file={File.Exists(target)} {await stdout} {await stderr}\n");
    }

    private static void Capture(Window window, string output)
    {
        var scale = window.RenderScaling;
        using var bitmap = new RenderTargetBitmap(
            new PixelSize((int)(window.Bounds.Width * scale), (int)(window.Bounds.Height * scale)),
            new Vector(96 * scale, 96 * scale));
        bitmap.Render(window);
        bitmap.Save(Path.Combine(output, "2D.png"), new PngBitmapEncoderOptions());
    }
}
