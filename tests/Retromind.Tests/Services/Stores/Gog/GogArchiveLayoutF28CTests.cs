using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.Tests.ViewModels;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveCleanupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F28C_ArchiveColumnsKeepShortLabelsReadableAndShareTheRowLayout(bool savedNarrow)
    {
        using var fixture = new Fixture();
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        await fixture.Publish("11", "1.0", "windows", platform: GogInstallPlatform.Windows, binParts: 0);
        await fixture.Publish("22", "1.0", "linux", platform: GogInstallPlatform.Linux);
        var unknownFolder = fixture.Root.CreateDirectory("Archive", "Unknown package");
        Assert.Equal(GogArchiveManifestWriteStatus.Saved, (await fixture.Store.SaveAsync(fixture.Settings,
            await fixture.Store.LoadAsync(fixture.Settings), new("33", "Unknown package", Path.GetFileName(unknownFolder)))).Status);
        var settings = new AppSettings
        {
            GogArchiveOverviewColumnWidths = savedNarrow ? [0.60, 0.01, 0.01, 0.11, 0.15, 0.12] : null
        };
        var scheduled = 0;
        await UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            windows.AttachRetromindTheme();
            using var model = new GogArchiveInventoryViewModel(api.Inventory, () => fixture.Settings,
                () => Task.FromResult<string?>(null), _ => Task.FromResult(false), fixture.Store,
                profileSettings: settings, saveProfileSettings: () => scheduled++);
            var view = new GogArchiveInventoryView { DataContext = model };
            await model.LoadAssignments.ExecuteAsync(null);
            view.Show();
            ArchiveLayoutF28CTests.LayoutAt(view, 930, 760);
            var header = view.FindControl<Grid>("ArchiveColumnHeader")!;
            var list = view.FindControl<ListBox>("ArchiveProductList")!;
            var rows = model.GameArchiveRows;
            Assert.True(header.IsEffectivelyVisible);
            AssertReadable(header.Children.OfType<TextBlock>().Single(text => Grid.GetColumn(text) == 3));
            AssertReadable(header.Children.OfType<TextBlock>().Single(text => Grid.GetColumn(text) == 5));
            // Exercise the real compiled row template. The managed test backend
            // does not realize virtualized containers as the native backend does.
            var product = rows.Single(row => row.Key.Id == "11");
            var unknown = rows.Single(row => row.Key.Id == "33");
            var cellGrid = LayoutRow(product);
            AssertReadable(Cell(cellGrid, 5), product.Platform);
            AssertReadable(Cell(cellGrid, 9), product.Updates);
            var uncheckedLabel = GameArchiveStrings.Get("Unchecked", "Unchecked");
            Assert.Equal(uncheckedLabel, unknown.Local);
            AssertReadable(Cell(LayoutRow(unknown), 11), uncheckedLabel);
            for (var index = 0; index < header.ColumnDefinitions.Count; index++)
                Assert.InRange(Math.Abs(header.ColumnDefinitions[index].ActualWidth - cellGrid.ColumnDefinitions[index].ActualWidth), 0, 1);
            Assert.All(header.Children.OfType<GridSplitter>(), splitter => Assert.True(splitter.Focusable));
            ArchiveLayoutF28CTests.LayoutAt(view, 760, 545);
            AssertReadable(Cell(LayoutRow(unknown), 11), uncheckedLabel);
            AssertReadable(Cell(LayoutRow(product), 9), product.Updates);
            ArchiveLayoutF28CTests.LayoutAt(view, 1450, 880);
            ArchiveLayoutF28CTests.LayoutAt(view, 930, 760);
            Assert.Same(rows, model.GameArchiveRows);
            Assert.Equal(0, scheduled);
            Assert.Empty(api.RequestPaths);
            view.Close();

            Grid LayoutRow(GameArchiveRow row)
            {
                var grid = Assert.IsType<Grid>(list.ItemTemplate!.Build(row));
                grid.DataContext = row;
                grid.Measure(new Size(header.Bounds.Width, 100));
                grid.Arrange(new Rect(0, 0, header.Bounds.Width, grid.DesiredSize.Height));
                return grid;
            }

            static TextBlock Cell(Grid grid, int column) => grid.Children.OfType<TextBlock>()
                .Single(text => Grid.GetColumn(text) == column);

            static void AssertReadable(TextBlock block, string? expected = null)
            {
                Assert.False(string.IsNullOrEmpty(block.Text));
                if (expected != null)
                    Assert.Equal(expected, block.Text);
                var text = new FormattedText(block.Text ?? "", CultureInfo.CurrentCulture, block.FlowDirection,
                    new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
                    block.FontSize, block.Foreground);
                Assert.True(text.WidthIncludingTrailingWhitespace <= block.Bounds.Width + 1,
                    $"{block.Text}: requires {text.WidthIncludingTrailingWhitespace}, available {block.Bounds.Width}.");
            }
        });
    }
}
