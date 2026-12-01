using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Retromind.Models;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class MediaGridResizeTests
{
    [Theory]
    [InlineData(50, 125)]
    [InlineData(218, 218)]
    [InlineData(300, 300)]
    [InlineData(400, 350)]
    public void DesktopGrids_LimitLegacyZoomToUsableWidths(double savedWidth, double expectedWidth)
    {
        using var category = new MediaAreaViewModel(CreateNode(), savedWidth) { ViewportWidth = 1250 };
        using var search = new SearchAreaViewModel([], new RecordingErrorService())
        {
            ItemWidth = savedWidth,
            ViewportWidth = 1250
        };

        Assert.Equal(expectedWidth, category.ItemWidth);
        Assert.Equal(expectedWidth, search.ItemWidth);
        Assert.Equal(category.ColumnCount, search.ColumnCount);
        Assert.Equal(category.EffectiveItemWidth, search.EffectiveItemWidth);
    }

    [Fact]
    public void Category_ResizeWithinSameColumnCount_ReusesRowsAndKeepsRequestedTileWidth()
    {
        var node = CreateNode();
        using var vm = new MediaAreaViewModel(node, 150) { ViewportWidth = 1200 };
        vm.SelectedMediaItem = node.Items[3];
        vm.MultiSelection.Toggle(node.Items[3]);

        AssertRowsUnchanged(vm.ItemRows, () =>
        {
            for (var width = 1201; width <= 1300; width++)
                vm.ViewportWidth = width;
        });

        Assert.Equal(8, vm.ColumnCount);
        Assert.Equal(150, vm.EffectiveItemWidth);
        Assert.Same(node.Items[3], vm.SelectedMediaItem);
        Assert.True(vm.MultiSelection.Contains(node.Items[3]));
    }

    [Fact]
    public void Search_ResizeWithinSameColumnCount_ReusesRowsAndKeepsRequestedTileWidth()
    {
        var node = CreateNode();
        using var vm = new SearchAreaViewModel([], new RecordingErrorService());
        vm.SearchResults.AddRange(node.Items);
        vm.ViewportWidth = 1200;
        vm.SelectedMediaItem = node.Items[3];
        vm.MultiSelection.Toggle(node.Items[3]);

        AssertRowsUnchanged(vm.ItemRows, () =>
        {
            for (var width = 1201; width <= 1300; width++)
                vm.ViewportWidth = width;
        });

        Assert.Equal(8, vm.ColumnCount);
        Assert.Equal(150, vm.EffectiveItemWidth);
        Assert.Same(node.Items[3], vm.SelectedMediaItem);
        Assert.True(vm.MultiSelection.Contains(node.Items[3]));
    }

    [Fact]
    public void DesktopGrids_ZoomSmoothlyAcrossAColumnChangeAndThroughTheLastTwoSizes()
    {
        var node = CreateNode();
        using var category = new MediaAreaViewModel(node, 240) { ViewportWidth = 1200 };
        using var search = new SearchAreaViewModel([], new RecordingErrorService())
        {
            ItemWidth = 240,
            ViewportWidth = 1200
        };
        search.SearchResults.AddRange(node.Items);
        Assert.Equal(5, category.ColumnCount);
        Assert.Equal(5, search.ColumnCount);

        SetZoom(240.5);
        Assert.Equal(4, category.ColumnCount);
        Assert.Equal(4, search.ColumnCount);
        Assert.All(category.ItemRows.Concat(search.ItemRows), row => Assert.Equal(4, row.ColumnCount));

        AssertRowsUnchanged(category.ItemRows, () => AssertRowsUnchanged(search.ItemRows, () =>
        {
            SetZoom(250);
            SetZoom(275);
            SetZoom(286.5);
            SetZoom(299.5);
            SetZoom(300);
        }));

        SetZoom(301);
        Assert.Equal(3, category.ColumnCount);
        Assert.Equal(3, search.ColumnCount);
        AssertRowsUnchanged(category.ItemRows, () => AssertRowsUnchanged(search.ItemRows, () =>
        {
            SetZoom(325);
            SetZoom(337.5);
            SetZoom(350);
        }));

        void SetZoom(double width)
        {
            category.ItemWidth = width;
            search.ItemWidth = width;
            Assert.Equal(width, category.EffectiveItemWidth);
            Assert.Equal(width, search.EffectiveItemWidth);
        }
    }

    [Fact]
    public void Category_ColumnCountOrTileSizeChanges_RegroupsOnlyWhenNeeded()
    {
        var node = CreateNode();
        using var vm = new MediaAreaViewModel(node, 150) { ViewportWidth = 1200 };

        AssertRowsUnchanged(vm.ItemRows, () => vm.ItemWidth = 149);
        vm.ViewportWidth = 900;
        Assert.Equal(6, vm.ColumnCount);
        Assert.Equal(new[] { 6, 5 }, vm.ItemRows.Select(row => row.Items.Count));
        Assert.Equal(node.Items, vm.ItemRows.SelectMany(row => row.Items));

        vm.ItemWidth = 200;
        Assert.Equal(4, vm.ColumnCount);
        Assert.Equal(new[] { 4, 4, 3 }, vm.ItemRows.Select(row => row.Items.Count));
        Assert.Equal(node.Items, vm.ItemRows.SelectMany(row => row.Items));
        AssertRowsUnchanged(vm.ItemRows, () => vm.ViewportWidth = 901);
    }

    [Fact]
    public void Search_ColumnCountOrTileSizeChanges_RegroupsOnlyWhenNeeded()
    {
        var node = CreateNode();
        using var vm = new SearchAreaViewModel([], new RecordingErrorService());
        vm.SearchResults.AddRange(node.Items);
        vm.ViewportWidth = 1200;

        AssertRowsUnchanged(vm.ItemRows, () => vm.ItemWidth = 149);
        vm.ViewportWidth = 900;
        Assert.Equal(6, vm.ColumnCount);
        Assert.Equal(new[] { 6, 5 }, vm.ItemRows.Select(row => row.Items.Count));
        Assert.Equal(node.Items, vm.ItemRows.SelectMany(row => row.Items));

        vm.ItemWidth = 200;
        Assert.Equal(4, vm.ColumnCount);
        Assert.Equal(new[] { 4, 4, 3 }, vm.ItemRows.Select(row => row.Items.Count));
        Assert.Equal(node.Items, vm.ItemRows.SelectMany(row => row.Items));
        AssertRowsUnchanged(vm.ItemRows, () => vm.ViewportWidth = 901);
    }

    [Fact]
    public void Category_FirstRealWidthAndReturnFromZeroWidth_BuildRowsEvenWithOneColumn()
    {
        var node = CreateNode();
        using var vm = new MediaAreaViewModel(node, 150);
        Assert.Empty(vm.ItemRows);

        vm.ViewportWidth = 100;
        Assert.Equal(1, vm.ColumnCount);
        Assert.Equal(100, vm.EffectiveItemWidth);
        Assert.Equal(node.Items.Count, vm.ItemRows.Count);

        vm.ViewportWidth = 0;
        Assert.Empty(vm.ItemRows);
        vm.ViewportWidth = 100;
        Assert.Equal(node.Items, vm.ItemRows.SelectMany(row => row.Items));
    }

    [Fact]
    public void Category_ChangedItemsWithSameCountAndColumns_StillRebuildRows()
    {
        using var vm = new MediaAreaViewModel(CreateNode(), 150) { ViewportWidth = 1200 };
        var replacements = Enumerable.Range(0, 11).Select(index => new MediaItem($"Replacement {index}")).ToArray();

        vm.RefreshItems(replacements);

        Assert.Equal(8, vm.ColumnCount);
        Assert.Equal(replacements, vm.ItemRows.SelectMany(row => row.Items));
        AssertRowsUnchanged(vm.ItemRows, () => vm.ViewportWidth = 1201);
    }

    [Fact]
    public void Category_RefreshDuringPendingFilterUsesRefreshedSnapshot()
    {
        using var vm = new MediaAreaViewModel(CreateNode(), 150) { ViewportWidth = 1200 };
        vm.SearchText = "Replacement";
        var replacements = Enumerable.Range(0, 3)
            .Select(index => new MediaItem($"Replacement {index}"))
            .ToArray();

        vm.RefreshItems(replacements);

        Assert.Equal(replacements, vm.FilteredItems);
        Assert.Equal(replacements, vm.ItemRows.SelectMany(row => row.Items));
    }

    [Fact]
    public void EmptyGrids_ResizeDoesNotResetEmptyRowCollections()
    {
        using var category = new MediaAreaViewModel(new MediaNode("Empty"), 150);
        using var search = new SearchAreaViewModel([], new RecordingErrorService());

        AssertRowsUnchanged(category.ItemRows, () => category.ViewportWidth = 1200);
        AssertRowsUnchanged(search.ItemRows, () => search.ViewportWidth = 1200);
        Assert.Equal(8, category.ColumnCount);
        Assert.Equal(8, search.ColumnCount);
    }

    private static MediaNode CreateNode()
        => new("Games")
        {
            Items = new ObservableCollection<MediaItem>(
                Enumerable.Range(0, 11).Select(index => new MediaItem($"Item {index}")))
        };

    private static void AssertRowsUnchanged<T>(ObservableCollection<T> rows, Action changeLayout)
        where T : class
    {
        var originalRows = rows.ToArray();
        var notifications = 0;
        NotifyCollectionChangedEventHandler handler = (_, _) => notifications++;
        rows.CollectionChanged += handler;
        try
        {
            changeLayout();
        }
        finally
        {
            rows.CollectionChanged -= handler;
        }

        Assert.Equal(0, notifications);
        Assert.Equal(originalRows.Length, rows.Count);
        for (var index = 0; index < originalRows.Length; index++)
            Assert.Same(originalRows[index], rows[index]);
    }
}
