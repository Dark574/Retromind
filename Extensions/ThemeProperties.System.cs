using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Retromind.Models;

namespace Retromind.Extensions;

public enum SystemPreviewLayout
{
    Navigator,
    Showcase
}

/// <summary>
/// Presentation context assigned to individual system-subtheme instances.
/// </summary>
public partial class ThemeProperties
{
    public static readonly AttachedProperty<bool> UseSharedSystemPreviewProperty =
        AvaloniaProperty.RegisterAttached<ThemeProperties, AvaloniaObject, bool>("UseSharedSystemPreview");

    public static bool GetUseSharedSystemPreview(AvaloniaObject element) =>
        element.GetValue(UseSharedSystemPreviewProperty);

    public static void SetUseSharedSystemPreview(AvaloniaObject element, bool value) =>
        element.SetValue(UseSharedSystemPreviewProperty, value);

    public static readonly AttachedProperty<SystemPreviewLayout> SystemPreviewLayoutProperty =
        AvaloniaProperty.RegisterAttached<ThemeProperties, AvaloniaObject, SystemPreviewLayout>("SystemPreviewLayout");

    public static SystemPreviewLayout GetSystemPreviewLayout(AvaloniaObject element) =>
        element.GetValue(SystemPreviewLayoutProperty);

    public static void SetSystemPreviewLayout(AvaloniaObject element, SystemPreviewLayout value) =>
        element.SetValue(SystemPreviewLayoutProperty, value);

    public static readonly AttachedProperty<IBrush> SystemAccentBrushProperty =
        AvaloniaProperty.RegisterAttached<ThemeProperties, AvaloniaObject, IBrush>(
            "SystemAccentBrush", new ImmutableSolidColorBrush(Color.Parse("#91D8CF")), inherits: true);

    public static IBrush GetSystemAccentBrush(AvaloniaObject element) =>
        element.GetValue(SystemAccentBrushProperty);

    public static void SetSystemAccentBrush(AvaloniaObject element, IBrush value) =>
        element.SetValue(SystemAccentBrushProperty, value);

    public static readonly AttachedProperty<IBrush?> SystemAmbientBrushProperty =
        AvaloniaProperty.RegisterAttached<ThemeProperties, AvaloniaObject, IBrush?>("SystemAmbientBrush", inherits: true);

    public static IBrush? GetSystemAmbientBrush(AvaloniaObject element) =>
        element.GetValue(SystemAmbientBrushProperty);

    public static void SetSystemAmbientBrush(AvaloniaObject element, IBrush? value) =>
        element.SetValue(SystemAmbientBrushProperty, value);

    /// <summary>
    /// The node represented by this system-subtheme instance. Unlike the live
    /// BigMode selection, this value remains stable while an old theme fades out.
    /// </summary>
    public static readonly AttachedProperty<MediaNode?> SystemPreviewNodeProperty =
        AvaloniaProperty.RegisterAttached<ThemeProperties, AvaloniaObject, MediaNode?>(
            "SystemPreviewNode");

    public static MediaNode? GetSystemPreviewNode(AvaloniaObject element) =>
        element.GetValue(SystemPreviewNodeProperty);

    public static void SetSystemPreviewNode(AvaloniaObject element, MediaNode? value) =>
        element.SetValue(SystemPreviewNodeProperty, value);
}
