using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Retromind.Views.Shelf;

public static class ShelfGridBindings
{
    public static IMultiValueConverter FlatArtwork { get; } = new CoverBinding(Part.Path);
    public static IMultiValueConverter ShowFlatArtwork { get; } = new CoverBinding(Part.Artwork);
    public static IMultiValueConverter ShowFlatFallback { get; } = new CoverBinding(Part.Fallback);
    public static IMultiValueConverter ShowOwnBadges { get; } = new CoverBinding(Part.Badges);
    public static IMultiValueConverter ShowInspector { get; } = new CoverBinding(Part.Inspector);

    private enum Part { Path, Artwork, Fallback, Badges, Inspector }

    private sealed class CoverBinding(Part part) : IMultiValueConverter
    {
        public object? Convert(IList<object?> values, System.Type targetType, object? parameter, CultureInfo culture)
        {
            var shelf = values.Count > 1 && values[1] is true;
            var path = values.Count > 0 ? values[0] as string : null;
            var hasPath = !string.IsNullOrWhiteSpace(path);
            return part switch
            {
                Part.Path => shelf ? null : path,
                Part.Artwork => hasPath && !shelf,
                Part.Fallback => !hasPath && !shelf,
                Part.Inspector => values.Count > 0 && values[0] is true && !shelf,
                _ => !hasPath || shelf
            };
        }
    }
}
