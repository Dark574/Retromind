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
            values.Count == 3 && values[0] is true && values[1] is false && values[2] is true;
    }
}
