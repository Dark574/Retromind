using System;

namespace Retromind.Helpers;

internal static class MediaGridLayoutHelper
{
    public const double MinimumItemWidth = 125;
    public const double MaximumItemWidth = 350;
    public const double ItemWidthStep = 25;
    public const double DefaultItemWidth = 150;

    public static double ClampItemWidth(double width) =>
        double.IsFinite(width) ? Math.Clamp(width, MinimumItemWidth, MaximumItemWidth) : DefaultItemWidth;

    public static (int ColumnCount, double EffectiveItemWidth) Calculate(
        double viewportWidth,
        double viewportPadding,
        double itemWidth,
        double itemSpacing)
    {
        var availableWidth = viewportWidth - viewportPadding;
        var columnCount = CalculateColumnCount(availableWidth, itemWidth, itemSpacing);
        var effectiveItemWidth = CalculateEffectiveItemWidth(
            availableWidth,
            itemWidth,
            itemSpacing,
            columnCount);

        return (columnCount, effectiveItemWidth);
    }

    private static int CalculateColumnCount(double availableWidth, double itemWidth, double itemSpacing)
    {
        if (availableWidth <= 0 || itemWidth <= 0)
            return 1;

        var totalItemWidth = itemWidth + itemSpacing;
        if (totalItemWidth <= 0)
            return 1;

        return Math.Max(1, (int)Math.Floor((availableWidth + itemSpacing) / totalItemWidth));
    }

    private static double CalculateEffectiveItemWidth(
        double availableWidth,
        double itemWidth,
        double itemSpacing,
        int columnCount)
    {
        if (availableWidth <= 0)
            return itemWidth;

        var totalSpacing = itemSpacing * (columnCount - 1);
        var width = (availableWidth - totalSpacing) / columnCount;
        if (double.IsNaN(width) || double.IsInfinity(width) || width <= 0)
            return itemWidth;

        // The extra space belongs between the tiles. The covers follow the zoom value
        // even while the number of columns stays the same.
        return Math.Min(width, itemWidth);
    }
}
