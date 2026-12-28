using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.GameSystems;

namespace Retromind.ViewModels;

internal sealed partial class ShelfSystemSettingsViewModel : ObservableObject
{
    private readonly Dictionary<string, ShelfSystemPackagingOverride> _settings;
    internal IReadOnlyList<ShelfSystemSettingsRow> All { get; }

    [ObservableProperty]
    private IReadOnlyList<ShelfSystemSettingsRow> _visibleSystems;

    [ObservableProperty]
    private string? _searchText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private ShelfSystemSettingsRow? _selected;

    public bool HasSelection => Selected != null;
    public bool CanApply => All.All(row => row.IsValid);
    public string? ValidationMessage => All.FirstOrDefault(row => !row.IsValid) is { } invalid
        ? string.Format(ShelfStrings.Text("SystemInputError"), invalid.Name)
        : null;

    internal ShelfSystemSettingsViewModel(IReadOnlyDictionary<string, ShelfSystemPackagingOverride>? source)
    {
        _settings = source == null ? new(StringComparer.Ordinal) : new(source, StringComparer.Ordinal);
        All = GameSystemCatalog.All
            .Select(system => new ShelfSystemSettingsRow(system, _settings.GetValueOrDefault(system.Id)))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        foreach (var row in All)
            row.PropertyChanged += OnRowChanged;
        _visibleSystems = All;
        Selected = All.FirstOrDefault();
    }

    partial void OnSearchTextChanged(string? value)
    {
        var query = value?.Trim();
        var previous = Selected;
        VisibleSystems = string.IsNullOrEmpty(query) ? All : All.Where(row =>
            row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            row.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        Selected = previous != null && VisibleSystems.Contains(previous) ? previous : VisibleSystems.FirstOrDefault();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShelfSystemSettingsRow.IsValid))
        {
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(ValidationMessage));
        }
    }

    internal void ResetAll()
    {
        _settings.Clear();
        foreach (var row in All)
            row.Reset();
    }

    internal IReadOnlyDictionary<string, ShelfSystemPackagingOverride> BuildOverrides()
    {
        var result = new Dictionary<string, ShelfSystemPackagingOverride>(_settings, StringComparer.Ordinal);
        foreach (var row in All)
            if (row.BuildOverride() is { } value)
                result[row.Id] = value;
            else
                result.Remove(row.Id);
        return result;
    }
}

internal sealed partial class ShelfSystemSettingsRow : ObservableObject
{
    private const string ModelDefault = "model";
    private const string Custom = "custom";

    public static IReadOnlyList<ShelfSettingChoice> Models { get; } =
    [
        new(null, ShelfStrings.Text("SystemDefault")),
        .. ShelfSystemPackaging.Models.Select(kind => new ShelfSettingChoice(ShelfIds.Store(kind), ShelfStrings.Text("Package." + kind)))
    ];

    public static IReadOnlyList<ShelfSettingChoice> Formats { get; } =
    [
        new(null, ShelfStrings.Text("SystemDefault")),
        new(ShelfIds.Store(ShelfPackageFormat.Default), ShelfStrings.Text("Format.LikePackage")),
        .. Enum.GetValues<ShelfPackageFormat>().Where(format => format != ShelfPackageFormat.Default)
            .Select(format => new ShelfSettingChoice(ShelfIds.Store(format), ShelfStrings.Text("Format." + format)))
    ];

    public static IReadOnlyList<ShelfSettingChoice> Sources { get; } =
    [
        new(null, ShelfStrings.Text("SystemDefault")),
        new(ModelDefault, ShelfStrings.Text("ModelDefault")),
        new(Custom, ShelfStrings.Text("CustomValue"))
    ];

    private readonly ShelfGamePackage _bundled;
    public string Id { get; }
    public string Name { get; }

    [ObservableProperty]
    private ShelfSettingChoice? _model;

    [ObservableProperty]
    private ShelfSettingChoice? _format;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesCustomColor))]
    private ShelfSettingChoice? _colorSource;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesCustomThickness))]
    private ShelfSettingChoice? _thicknessSource;

    [ObservableProperty]
    private string? _color;

    [ObservableProperty]
    private decimal? _thickness;

    public bool UsesCustomColor => ColorSource?.Id == Custom;
    public bool UsesCustomThickness => ThicknessSource?.Id == Custom;
    public bool IsValid => (!UsesCustomColor || ShelfIds.IsPlasticColor(Color)) &&
                           (!UsesCustomThickness || ShelfSystemPackaging.IsThickness((double?)Thickness));
    public ShelfGamePackage Effective => ShelfSystemPackaging.Apply(_bundled, BuildOverride());
    public string EffectiveModel => ShelfStrings.Text("Package." + Effective.Kind);
    public string EffectiveModelLabel => EffectiveModel + DefaultSuffix(Model);
    public string FormatDefaultSuffix => DefaultSuffix(Format);
    public string ColorDefaultSuffix => DefaultSuffix(ColorSource);
    public string ThicknessDefaultSuffix => DefaultSuffix(ThicknessSource);

    private static string DefaultSuffix(ShelfSettingChoice? choice) =>
        choice?.Id == null ? " " + ShelfStrings.Text("DefaultValue") : "";

    internal ShelfSystemSettingsRow(GameSystemDefinition system, ShelfSystemPackagingOverride? value)
    {
        Id = system.Id;
        Name = system.DisplayName;
        _bundled = ShelfSystemPackaging.DefaultFor(Id);
        Load(value);
    }

    internal ShelfSystemPackagingOverride? BuildOverride()
    {
        var kind = ShelfIds.Parse<ShelfPackageKind>(Model?.Id);
        var format = ShelfIds.Parse<ShelfPackageFormat>(Format?.Id);
        var color = UsesCustomColor && ShelfIds.IsPlasticColor(Color) ? Color!.ToUpperInvariant() : null;
        var thickness = UsesCustomThickness && ShelfSystemPackaging.IsThickness((double?)Thickness)
            ? (double?)Thickness : null;
        var value = new ShelfSystemPackagingOverride(
            kind != _bundled.Kind ? Model?.Id : null,
            format != _bundled.Format ? Format?.Id : null,
            !string.Equals(color, _bundled.PlasticColor, StringComparison.OrdinalIgnoreCase) ? color : null,
            thickness != _bundled.Thickness ? thickness : null,
            ColorSource?.Id == ModelDefault && _bundled.PlasticColor != null,
            ThicknessSource?.Id == ModelDefault && _bundled.Thickness != null);
        return value == new ShelfSystemPackagingOverride() ? null : value;
    }

    internal void Reset() => Load(null);

    internal void ChooseColor(string color)
    {
        Color = color;
        ColorSource = Find(Sources, Custom);
    }

    private void Load(ShelfSystemPackagingOverride? value)
    {
        Model = Find(Models, value?.Kind);
        Format = Find(Formats, value?.Orientation);
        var hasColor = ShelfIds.IsPlasticColor(value?.PlasticColor);
        var hasThickness = ShelfSystemPackaging.IsThickness(value?.Thickness);
        Color = (hasColor ? value!.PlasticColor : _bundled.PlasticColor) ?? "#414653";
        Thickness = (decimal?)(hasThickness ? value!.Thickness : _bundled.Thickness) ?? .1m;
        ColorSource = Find(Sources, value?.UseModelColor == true ? ModelDefault : hasColor ? Custom : null);
        ThicknessSource = Find(Sources, value?.UseModelThickness == true ? ModelDefault : hasThickness ? Custom : null);
    }

    private static ShelfSettingChoice Find(IReadOnlyList<ShelfSettingChoice> choices, string? id) =>
        choices.FirstOrDefault(choice => string.Equals(choice.Id, id, StringComparison.OrdinalIgnoreCase)) ?? choices[0];

    partial void OnModelChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnFormatChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnColorSourceChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnThicknessSourceChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnColorChanged(string? value) => Refresh();
    partial void OnThicknessChanged(decimal? value) => Refresh();

    private void Refresh()
    {
        OnPropertyChanged(nameof(Effective));
        OnPropertyChanged(nameof(EffectiveModel));
        OnPropertyChanged(nameof(EffectiveModelLabel));
        OnPropertyChanged(nameof(FormatDefaultSuffix));
        OnPropertyChanged(nameof(ColorDefaultSuffix));
        OnPropertyChanged(nameof(ThicknessDefaultSuffix));
        OnPropertyChanged(nameof(IsValid));
    }
}
