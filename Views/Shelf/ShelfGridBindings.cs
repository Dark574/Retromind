using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;

namespace Retromind.Views.Shelf;

public static class ShelfGridBindings
{
    public static IMultiValueConverter ShowInspector { get; } = new InspectorVisibility();

    private sealed class InspectorVisibility : IMultiValueConverter
    {
        public object Convert(IList<object?> values, System.Type targetType, object? parameter, CultureInfo culture) =>
            values.Count > 0 && values[0] is true && (values.Count < 2 || values[1] is not true);
    }
}
