using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.ViewModels;
using Retromind.Views;
using Retromind.Views.Shelf;

namespace Retromind;

// Compiled only in the runner's disposable source copy.
internal sealed class ScrollBenchmark(MainWindow window, MediaAreaViewModel model, MediaAreaView area,
    CoverGridListBox grid, ScrollViewer scroll, string output, string stock, bool memory)
{
    private static readonly double[] DeepFractions = [.25, .85, .48, .96, .10, .65, .995, .33, 1, .72, .92, .985];
    private static readonly FieldInfo ShelfProgress = Field<CoverGridListBox>("_shelfProgress");
    private static readonly FieldInfo ShelfFramePending = Field<CoverGridListBox>("_shelfFramePending");
    private static readonly FieldInfo ModeProgress = Field<ShelfBoxView>("_modeProgress");
    private static readonly FieldInfo BoxImages = Field<ShelfBoxView>("_images");
    private static readonly FieldInfo OriginalBase = Field<ShelfBoxView>("_originalBase");
    private static readonly FieldInfo BackCover = Field<ShelfBoxView>("_backCover");
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(4);
    private readonly List<Block> _blocks = [];
    private readonly Dictionary<string, object> _controls = [];
    private int MediaCount => model.FilteredItems.Count;

    private sealed record DisplayState(bool ModelShelf, bool GridShelf, bool ShelfActive, bool TransitionSettled,
        int Realized, int Visible, int Originals, int Models, int Spines, int SpineLogos,
        Dictionary<string, int> Fronts, string FirstVisible);

    private sealed record Sample(string Action, int Index, object Target, object Before, object Actual,
        bool Effective, bool Matches, string? VisibleMediaId, double? Fraction, double? MaxOffset,
        double? ActualMaxOffset, double DispatcherMs, double FrameMs);

    private sealed record Memory(long PssKiB, long RssBytes, long ManagedBytes, int CacheEntries, long CacheBytes,
        int RealizedTiles, long AllocatedBytes);

    private sealed record Block(string Mode, string Action, DisplayState Before, Sample[] Steps, Memory? Memory)
    {
        // The original positional 2D entry point exposed these arrays.
        public double[] FrameTimes => Steps.Select(step => step.FrameMs).ToArray();
        public double[] DispatcherTimes => Steps.Select(step => step.DispatcherMs).ToArray();
    }

    internal static async Task Run(MainWindow window, MainWindowViewModel desktop, string output)
    {
        ScrollBenchmark? probe = null;
        string? error = null;
        var kind = Environment.GetEnvironmentVariable("RETROMIND_SCROLL_KIND") ?? "timing";
        var stock = Environment.GetEnvironmentVariable("RETROMIND_SCROLL_STOCK") ?? "standard";
        var order = (Environment.GetEnvironmentVariable("RETROMIND_SCROLL_ORDER") ?? "2D").Split(',');
        var expectedCount = int.Parse(Environment.GetEnvironmentVariable("RETROMIND_SCROLL_COUNT")!, CultureInfo.InvariantCulture);
        try
        {
            window.WindowState = WindowState.Maximized;
            await Wait(() => window.Bounds.Size == new Size(2560, 1440) && window.RenderScaling == 1 &&
                window.PlatformImpl?.GetType().FullName?.Contains("Wayland", StringComparison.Ordinal) == true,
                "the maximized 2560×1440 Wayland window at scale 1");
            desktop.SelectedNode = desktop.RootItems.Single(node => node.Items.Count == expectedCount);
            MediaAreaView? area = null;
            MediaAreaViewModel? model = null;
            CoverGridListBox? grid = null;
            ScrollViewer? scroll = null;
            await Wait(() =>
            {
                area = window.GetVisualDescendants().OfType<MediaAreaView>().FirstOrDefault(view => view.IsVisible);
                model = area?.DataContext as MediaAreaViewModel;
                grid = area?.FindControl<CoverGridListBox>("MediaList");
                scroll = grid?.Scroll as ScrollViewer;
                return model?.FilteredItems.Count == expectedCount && scroll is { Viewport.Height: > 0 };
            }, $"the media area with {expectedCount} filtered media");
            probe = new(window, model!, area!, grid!, scroll!, output, stock, kind == "memory");
            await probe.Execute(kind, order);
        }
        catch (Exception exception)
        {
            error = exception.ToString();
            File.WriteAllText(Path.Combine(output, "ERROR.txt"), error);
            Environment.ExitCode = 1;
        }
        finally
        {
            File.WriteAllText(Path.Combine(output, "timings.json"), JsonSerializer.Serialize(new
            {
                schema = 3,
                error,
                kind,
                stock,
                order,
                count = probe?.MediaCount,
                pid = Environment.ProcessId,
                window = window.Bounds.ToString(),
                renderScaling = window.RenderScaling,
                backend = window.PlatformImpl?.GetType().FullName,
                uiCulture = CultureInfo.CurrentUICulture.Name,
                theme = window.ActualThemeVariant.ToString(),
                measurements = probe?._blocks,
                controls = probe?._controls
            }, Json));
            window.Close();
        }
    }

    private async Task Execute(string kind, string[] order)
    {
        model.SelectedMediaItem = model.FilteredItems[0];
        grid.Focus();
        await Task.Delay(350); // Preserve the initial selection dwell of the historical traversal.
        foreach (var mode in order)
        {
            var shelf = mode == "3D";
            model.ShowShelf = shelf;
            await Ready(shelf);
            await Reset();
            if (kind == "control")
            {
                _controls.Add(mode, await Ready(shelf));
                await Capture(mode);
                if (shelf && stock == "mixed")
                    await CaptureBack();
                continue;
            }
            foreach (var pass in new[] { mode, mode + "-warm" })
            {
                await Measure(pass, shelf, "Scroll", 58);
                await Measure(pass, shelf, "Zoom", 10);
                await Measure(pass, shelf, "Select", 24);
                await Reset();
            }
            if (order.Length == 2)
            {
                await Measure(mode + "-deep", shelf, "DeepScroll", DeepFractions.Length);
                await Reset();
            }
        }
    }

    private async Task Measure(string mode, bool shelf, string action, int count)
    {
        var samples = new List<Sample>(count);
        var state = await Ready(shelf);
        var maxOffset = MaxOffset;
        if (action == "DeepScroll" && maxOffset <= 1440)
            throw new InvalidOperationException($"Scroll extent too short for the deep traversal: {maxOffset}.");
        var allocated = memory ? GC.GetTotalAllocatedBytes(precise: true) : 0;
        var lastVisible = state.FirstVisible;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var fraction = action == "DeepScroll" ? DeepFractions[index] : (double?)null;
                var requested = fraction * maxOffset ?? index % 24 * 57;
                var available = MaxOffset;
                var isScroll = action is "Scroll" or "DeepScroll";
                var desired = action == "DeepScroll" ? requested : Math.Min(requested, available);
                var width = index % 2 == 0 ? 240 : 250;
                var selected = model.FilteredItems[index % 15];
                object before = isScroll ? scroll.Offset.Y : action == "Zoom" ? model.ItemWidth : model.SelectedMediaItem?.Id ?? "";
                object target = isScroll ? requested : action == "Zoom" ? width : selected.Id;
                var times = await Time(() =>
                {
                    if (isScroll) scroll.Offset = new Vector(scroll.Offset.X, desired);
                    else if (action == "Zoom") model.ItemWidth = width;
                    else model.SelectedMediaItem = selected;
                });

                // Read the realized viewport after the callback. These observations are outside both clocks.
                var first = VisibleTiles().FirstOrDefault();
                var visible = (first?.DataContext as MediaItem)?.Id;
                object actual = isScroll ? scroll.Offset.Y : action == "Zoom" ? model.ItemWidth : model.SelectedMediaItem?.Id ?? "";
                var effective = isScroll ? Math.Abs((double)actual - (double)before) > .5 : !Equals(actual, before);
                var matches = visible != null && ModeMatches(shelf) && (isScroll
                    ? Math.Abs(scroll.Offset.Y - desired) <= 2 &&
                        (action != "DeepScroll" || effective && visible != lastVisible && Math.Abs(MaxOffset - maxOffset) <= 2)
                    : action == "Zoom"
                        ? model.ItemWidth == width && first != null && Math.Abs(first.Bounds.Width - model.EffectiveItemWidth) <= 2
                        : ReferenceEquals(model.SelectedMediaItem, selected) &&
                          VisibleTiles().All(tile => !ReferenceEquals(tile.DataContext, selected) || tile.IsCurrent));
                samples.Add(new(action, index, target, before, actual, effective, matches, visible, fraction,
                    isScroll ? action == "DeepScroll" ? maxOffset : available : null, isScroll ? MaxOffset : null,
                    times.Dispatcher, times.Frame));
                if (!matches)
                    throw new InvalidOperationException($"{mode}/{action}/{index}: wanted {target}, got {actual}, visible {visible}, " +
                        $"extent was {available}, now {MaxOffset}, previous visible {lastVisible}, expected shelf={shelf}.");
                lastVisible = visible;
            }
        }
        finally
        {
            var delta = memory ? GC.GetTotalAllocatedBytes(precise: true) - allocated : 0;
            _blocks.Add(new(mode, action, state, samples.ToArray(), memory ? SampleMemory(delta) : null));
        }
    }

    private async Task<(double Dispatcher, double Frame)> Time(Action action)
    {
        var completion = new TaskCompletionSource<(long Dispatcher, long Frame)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = Stopwatch.GetTimestamp();
        action();
        Dispatcher.UIThread.Post(() =>
        {
            var dispatcher = Stopwatch.GetTimestamp();
            window.RequestAnimationFrame(_ => completion.TrySetResult((dispatcher, Stopwatch.GetTimestamp())));
        }, DispatcherPriority.Render);
        var times = await completion.Task.WaitAsync(StepTimeout);
        return (Stopwatch.GetElapsedTime(start, times.Dispatcher).TotalMilliseconds,
                Stopwatch.GetElapsedTime(start, times.Frame).TotalMilliseconds);
    }

    private double MaxOffset => Math.Max(scroll.Extent.Height - scroll.Viewport.Height, 0);

    private async Task Reset()
    {
        model.ItemWidth = 250;
        model.SelectedMediaItem = model.FilteredItems[0];
        await Time(() => scroll.Offset = default);
        await Wait(() => scroll.Offset.Y <= .5, "the viewport at the beginning of the library");
    }

    private bool ModeMatches(bool shelf) => model.ShowShelf == shelf && grid.ShowShelf == shelf && grid.ShelfActive == shelf &&
        (bool)ShelfFramePending.GetValue(grid)! == false && (double)ShelfProgress.GetValue(grid)! == (shelf ? 1 : 0);

    private IEnumerable<CoverGridTile> Tiles() => grid.GetVisualDescendants().OfType<CoverGridTile>()
        .Where(tile => tile.DataContext is MediaItem && tile.IsVisible);

    private IEnumerable<CoverGridTile> VisibleTiles() => Tiles().Where(grid.IsShelfTileVisible);

    private async Task<DisplayState> Ready(bool shelf)
    {
        DisplayState? state = null;
        string? pending = null;
        await Wait(() =>
        {
            if (!ModeMatches(shelf)) return Pending($"view model {model.ShowShelf}, grid {grid.ShowShelf}, active {grid.ShelfActive}, " +
                $"progress {ShelfProgress.GetValue(grid)}, frame pending {ShelfFramePending.GetValue(grid)}");
            var visible = VisibleTiles().ToArray();
            if (visible.Length == 0) return Pending("no visible tiles");
            var fronts = new Dictionary<string, int>(StringComparer.Ordinal);
            int originals = 0, models = 0, spines = 0, logos = 0;
            foreach (var tile in visible)
            {
                var item = (MediaItem)tile.DataContext!;
                var box = tile.GetVisualDescendants().OfType<ShelfBoxView>().Single();
                if (tile.Classes.Contains("shelf") != shelf || box.Active != shelf || box.IsVisible != shelf ||
                    ModeProgress.GetValue(box) != null || box.FlatOpacity != (shelf ? 0 : 1))
                    return Pending($"unfinished tile presentation: {item.Title}");
                if (box.FrontKind is not { } front) return Pending($"pending front: {item.Title}");
                fronts[front.ToString()] = fronts.GetValueOrDefault(front.ToString()) + 1;
                if (!shelf) continue;
                // RenderShelf draws the original when both its decoded bitmap and its support geometry exist.
                // VisibleOriginalPath also applies an inspector hit-test, which can exclude a clipped edge tile.
                var rendersOriginal = box.HasOriginal && OriginalBase.GetValue(box) != null;
                if (rendersOriginal) originals++;
                else models++;
                if (stock != "mixed") continue;
                var images = (AsyncImageHelper.BitmapLease?[])BoxImages.GetValue(box)!;
                var expectsOriginal = item.Assets.Any(asset => asset.Type == AssetType.Box3D);
                if (rendersOriginal != expectsOriginal)
                    return Pending($"original box: {item.Title}, expected {expectsOriginal}, bitmap {box.HasOriginal}, grid art {rendersOriginal}");
                if (expectsOriginal) continue;
                if (item.Assets.Any(asset => asset.Type == AssetType.CoverSpine) && images[0] == null)
                    return Pending($"pending spine: {item.Title}");
                if (images[0] != null) spines++;
                if (images[2] != null) logos++;
            }
            state = new(model.ShowShelf, grid.ShowShelf, grid.ShelfActive, true, Tiles().Count(), visible.Length,
                originals, models, spines, logos, fronts, ((MediaItem)visible[0].DataContext!).Id);
            return true;
        }, () => $"the settled {(shelf ? "3D" : "2D")} viewport with realized and loaded {stock} covers at {scroll.Offset.Y} ({pending})");
        return state!;

        bool Pending(string reason)
        {
            pending = reason;
            return false;
        }
    }

    private Memory SampleMemory(long allocated)
    {
        using var process = Process.GetCurrentProcess();
        var pss = File.ReadLines("/proc/self/smaps_rollup").Single(line => line.StartsWith("Pss:", StringComparison.Ordinal));
        var (entryCount, bytes) = AsyncImageHelper.GetCacheUsage();
        return new(long.Parse(pss.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[1], CultureInfo.InvariantCulture),
            process.WorkingSet64, GC.GetTotalMemory(false), entryCount, bytes, Tiles().Count(), allocated);
    }

    private async Task CaptureBack()
    {
        var tile = VisibleTiles().First(tile => ((MediaItem)tile.DataContext!).Assets.Any(asset => asset.Type == AssetType.CoverBack));
        var item = (MediaItem)tile.DataContext!;
        model.SelectedMediaItem = item;
        if (!area.OpenInspector(item, tile)) throw new InvalidOperationException("The mixed-stock inspector did not open.");
        await Wait(() => window.GetVisualDescendants().OfType<ShelfBoxView>().Any(box => box.IsDetail &&
            ReferenceEquals(box.DataContext, item) && BackCover.GetValue(box) is Bitmap), "the actual back image in the inspector");
        var box = window.GetVisualDescendants().OfType<ShelfBoxView>().Single(view => view.IsDetail);
        box.ShowOriginal(false);
        box.Flip();
        await Wait(() => ShelfBoxView.Usage.Animations == 0, "the settled rotation to the back cover");
        await Task.Delay(350); // Only the image-control process lets the inspector entrance settle.
        _controls.Add("back", new { item.Id, item.Title, source = item.PrimaryCoverBackPath });
        await Capture("3D-back");
    }

    private async Task Capture(string name)
    {
        if (Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") != "wayland-retromind-scroll" ||
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")?.StartsWith("/tmp/rm-scroll.", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Capture requires the private virtual Wayland session.");
        using (var bitmap = new RenderTargetBitmap(new PixelSize(2560, 1440), new Vector(96, 96)))
        {
            bitmap.Render(window);
            bitmap.Save(Path.Combine(output, name + ".png"), new PngBitmapEncoderOptions());
        }
        var target = Path.Combine(output, name + "-KWin.png");
        var start = new ProcessStartInfo("timeout") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "12s", "spectacle", "-b", "-n", "-f", "-o", target }) start.ArgumentList.Add(arg);
        using var command = Process.Start(start)!;
        var stdout = command.StandardOutput.ReadToEndAsync();
        var stderr = command.StandardError.ReadToEndAsync();
        await command.WaitForExitAsync();
        File.WriteAllText(Path.Combine(output, name + "-spectacle.log"), $"{command.ExitCode} file={File.Exists(target)} {await stdout} {await stderr}\n");
        if (command.ExitCode != 0 || !File.Exists(target))
            throw new InvalidOperationException($"Spectacle failed to capture {name} ({command.ExitCode}).");
    }

    private static async Task Wait(Func<bool> ready, string condition)
        => await Wait(ready, () => condition);

    private static async Task Wait(Func<bool> ready, Func<string> condition)
    {
        var until = Stopwatch.StartNew();
        while (!ready())
        {
            if (until.Elapsed > TimeSpan.FromSeconds(12))
                throw new TimeoutException($"Timed out waiting for {condition()}.");
            await Task.Delay(30);
        }
    }

    private static FieldInfo Field<T>(string name) => typeof(T).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException($"Update the read-only benchmark check for {typeof(T).Name}.{name}.");
}
