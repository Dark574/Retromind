using System;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Interactivity;
using Avalonia.Media;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.GameSystems;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class ShelfSystemSettingsView : Window
{
    public static IValueConverter DisplayFormat { get; } = new FuncValueConverter<ShelfGamePackage, string>(package =>
    {
        var size = ShelfPackageModel.For(package.Kind).WithFormat(package.Format).Size;
        var effective = size.X == size.Y ? ShelfPackageFormat.Square :
            size.X > size.Y ? ShelfPackageFormat.Landscape : ShelfPackageFormat.Portrait;
        return ShelfStrings.Text("Format." + effective);
    });

    public static IValueConverter DisplayThickness { get; } = new FuncValueConverter<ShelfGamePackage, string>(package =>
        (package.Thickness ?? ShelfPackageModel.For(package.Kind).Size.Z).ToString("0.###", CultureInfo.CurrentCulture));

    public static IValueConverter DisplayColor { get; } = new FuncValueConverter<ShelfGamePackage, string?>(package =>
        PlasticColor(package) is { } color ? $"#{color.R:X2}{color.G:X2}{color.B:X2}" : null);

    public static IValueConverter ColorSwatch { get; } = new FuncValueConverter<ShelfGamePackage, IBrush?>(package =>
        PlasticColor(package) is { } color ? new SolidColorBrush(color) : null);

    public static IValueConverter HasPlasticColor { get; } =
        new FuncValueConverter<ShelfGamePackage, bool>(package => PlasticColor(package) != null);

    private static Color? PlasticColor(ShelfGamePackage package)
    {
        var model = ShelfPackageModel.For(package.Kind);
        return model.Material is ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic
            ? package.PlasticColor is { } raw ? Color.Parse(raw) : model.Shell
            : null;
    }

    private readonly ShelfBoxView _preview = new() { Active = true, IsDetail = true, IsHitTestVisible = false };
    private ShelfSystemSettingsRow? _selected;

    public ShelfSystemSettingsView() => InitializeComponent();

    internal ShelfSystemSettingsView(ShelfSystemSettingsViewModel editor) : this()
    {
        DataContext = editor;
        PreviewHost.Child = _preview;
        foreach (var color in ShelfPackagingEditor.Palette)
        {
            var swatch = new Button
            {
                Padding = new(6, 4),
                Content = new Border { Width = 22, Height = 14, CornerRadius = new(2), Background = new SolidColorBrush(Color.Parse(color)) }
            };
            AutomationProperties.SetName(swatch, color);
            ToolTip.SetTip(swatch, color);
            swatch.Click += (_, _) => editor.Selected?.ChooseColor(color);
            ColorPalette.Children.Add(swatch);
        }

        Select(editor.Selected);
        editor.PropertyChanged += OnEditorChanged;
        Opened += (_, _) => SystemSearch.Focus();
        Closed += (_, _) =>
        {
            editor.PropertyChanged -= OnEditorChanged;
            Select(null);
        };
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShelfSystemSettingsViewModel.Selected) && sender is ShelfSystemSettingsViewModel editor)
            Select(editor.Selected);
    }

    private void Select(ShelfSystemSettingsRow? selected)
    {
        if (ReferenceEquals(_selected, selected))
            return;

        if (_selected != null)
            _selected.PropertyChanged -= OnSelectionChanged;

        _selected = selected;
        if (selected == null)
        {
            _preview.DataContext = null;
            return;
        }

        selected.PropertyChanged += OnSelectionChanged;
        var item = new MediaItem { Id = "system-preview-" + selected.Id, Title = selected.Name };
        SetPreview(item, selected.Effective);
        _preview.DataContext = item;
        AutomationProperties.SetName(_preview, selected.Name);
    }

    private void OnSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShelfSystemSettingsRow.Effective) &&
            sender is ShelfSystemSettingsRow selected && _preview.DataContext is MediaItem item)
        {
            SetPreview(item, selected.Effective);
            _preview.RefreshAppearance();
        }
    }

    private static void SetPreview(MediaItem item, ShelfGamePackage package) =>
        ShelfArtwork.SetPreview(item, new(package.Kind, PlasticColor: package.PlasticColor is { } color ? Color.Parse(color) : null,
            Thickness: package.Thickness, Format: package.Format));

    private void OnResetSystemClick(object? sender, RoutedEventArgs e) =>
        (DataContext as ShelfSystemSettingsViewModel)?.Selected?.Reset();

    private async void OnResetAllClick(object? sender, RoutedEventArgs e)
    {
        var confirm = new ConfirmView { DataContext = ShelfStrings.Text("ResetAllSystemsConfirm") };
        confirm.PreferCancel();
        if (await confirm.ShowDialog<bool>(this) && DataContext is ShelfSystemSettingsViewModel editor)
            editor.ResetAll();
    }

    private void OnApplyClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is ShelfSystemSettingsViewModel { CanApply: true })
            Close(true);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close(false);
}
