using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Media;
using Retromind.Resources;

namespace Retromind.Views;

// Retain the TextBox theme and reserve the clear button's width even when empty.
public sealed class ArchiveSearchBox : TextBox
{
    protected override Type StyleKeyOverride => typeof(TextBox);

    public ArchiveSearchBox()
    {
        var clear = new Button
        {
            Content = "✕",
            Width = 30,
            MinHeight = 28,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(clear, GogArchiveStrings.ClearSearch);
        Avalonia.Automation.AutomationProperties.SetName(clear, GogArchiveStrings.ClearSearch);
        clear.Bind(IsVisibleProperty, new Binding(nameof(Text))
        {
            Source = this,
            Converter = StringConverters.IsNotNullOrEmpty
        });
        clear.Click += (_, _) =>
        {
            Focus();
            Clear();
            CaretIndex = 0;
        };
        InnerRightContent = new Grid { Width = 30, Height = 28, Children = { clear } };
    }
}
