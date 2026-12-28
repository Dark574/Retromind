using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.GameSystems;

namespace Retromind.ViewModels;

public sealed record ShelfBoardChoice(ShelfBoardPreference? Value, string Label);
public sealed record ShelfOriginalChoice(bool? Value, string Label);

public sealed partial class ShelfPackagingEditor : ObservableObject
{
    private const string Keep = "keep";
    private const string Inherit = "inherit";
    private const string ModelDefault = "model";
    private const string Custom = "custom";

    internal static IReadOnlyList<string> Palette { get; } =
        ["#F3F4F2", "#B9C1C9", "#25262B", "#3575B4", "#196439", "#DA2533", "#9A5E29"];

    private readonly ShelfPackaging? _initial;
    private readonly ShelfBoardPreference? _initialBoard;
    private readonly bool? _initialOriginal;
    private readonly ShelfSettingChoice? _initialModel;
    private readonly ShelfSettingChoice? _initialFormat;
    private readonly ShelfSettingChoice? _initialColorSource;
    private readonly ShelfSettingChoice? _initialThicknessSource;
    private readonly string? _initialColor;
    private readonly decimal? _initialThickness;
    private readonly ShelfBoardChoice? _initialBoardChoice;
    private readonly Func<string?>? _systemId;

    internal DesktopShelfPreferences Preferences { get; }
    internal MediaItem? Item { get; }
    internal MediaItem? ArtworkItem { get; init; }
    internal MediaNode? Category { get; }
    internal IReadOnlyList<MediaItem> Selection { get; }
    internal bool IsPreviewProtected { get; }

    public bool IsBulk { get; }
    public bool IsCategory => Category != null;
    public bool HasPreview => !IsBulk;
    public IReadOnlyList<ShelfSettingChoice> Models { get; }
    public IReadOnlyList<ShelfSettingChoice> Formats { get; }
    public IReadOnlyList<ShelfSettingChoice> Sources { get; }
    public IReadOnlyList<ShelfBoardChoice> Boards { get; }
    public IReadOnlyList<ShelfOriginalChoice> OriginalChoices { get; } =
        [new(null, ShelfStrings.Text("Inherit")), new(true, Strings.Button_Yes), new(false, Strings.Button_No)];

    [ObservableProperty] private ShelfSettingChoice? _model;
    [ObservableProperty] private ShelfSettingChoice? _format;
    [ObservableProperty] private ShelfSettingChoice? _colorSource;
    [ObservableProperty] private ShelfSettingChoice? _thicknessSource;
    [ObservableProperty] private string? _color;
    [ObservableProperty] private decimal? _thickness;
    [ObservableProperty] private ShelfBoardChoice? _board;
    [ObservableProperty] private ShelfOriginalChoice? _originalPreference;

    public bool UsesCustomColor => ColorSource?.Id == Custom;
    public bool UsesCustomThickness => ThicknessSource?.Id == Custom;
    public bool IsValid =>
        (!UsesCustomColor || !IsBulk && !ColorChanged || ShelfIds.IsPlasticColor(Color)) &&
        (!UsesCustomThickness || !IsBulk && !ThicknessChanged || ShelfSystemPackaging.IsThickness((double?)Thickness));
    public string? ValidationMessage => IsValid ? null : ShelfStrings.Text("PackagingInputError");

    private bool ColorChanged => ColorSource != _initialColorSource || Color != _initialColor;
    private bool ThicknessChanged => ThicknessSource != _initialThicknessSource || Thickness != _initialThickness;

    internal event Action? Changed;

    internal ShelfPackagingEditor(DesktopShelfPreferences preferences, MediaItem? item = null, MediaNode? category = null,
        Func<string?>? systemId = null, IReadOnlyList<MediaItem>? selection = null, bool previewProtected = false)
    {
        Preferences = preferences;
        Item = item;
        Category = category;
        Selection = selection ?? [];
        IsBulk = selection != null;
        IsPreviewProtected = previewProtected;
        _systemId = systemId;
        _initial = item?.ShelfPackaging ?? category?.ShelfPackaging;
        _initialBoard = category?.ShelfBoard;
        _initialOriginal = category?.ShelfPreferOriginal;

        Models = Choices(Enum.GetValues<ShelfPackageKind>()
            .Select(kind => new ShelfSettingChoice(ShelfIds.Store(kind), ShelfStrings.Text("Package." + kind))));
        Formats = Choices(new ShelfSettingChoice[] { new(ModelDefault, ShelfStrings.Text("ModelDefault")),
            new("portrait", ShelfStrings.Text("Format.Portrait")), new("landscape", ShelfStrings.Text("Format.Landscape")),
            new("square", ShelfStrings.Text("Format.Square")) });
        Sources = Choices([new(ModelDefault, ShelfStrings.Text("ModelDefault")), new(Custom, ShelfStrings.Text("CustomValue"))]);

        _model = _initialModel = Find(Models, _initial?.Kind);
        _format = _initialFormat = Find(Formats, _initial?.Orientation == "default" ? ModelDefault : _initial?.Orientation);
        var hasColor = ShelfIds.IsPlasticColor(_initial?.PlasticColor);
        var hasThickness = _initial?.Thickness is > 0 and { } depth && double.IsFinite(depth);
        _color = _initialColor = hasColor ? _initial!.PlasticColor : "#414653";
        _thickness = _initialThickness = hasThickness ? (decimal)Math.Clamp(_initial!.Thickness!.Value, .02, .38) : .1m;
        _colorSource = _initialColorSource = Find(Sources, _initial?.UseModelColor == true ? ModelDefault : hasColor ? Custom : null);
        _thicknessSource = _initialThicknessSource = Find(Sources, _initial?.UseModelThickness == true ? ModelDefault : hasThickness ? Custom : null);

        Boards = CreateBoardChoices(preferences.Textures, _initialBoard);
        _board = _initialBoardChoice = Boards.FirstOrDefault(choice => choice.Value == _initialBoard) ?? Boards[0];
        _originalPreference = OriginalChoices.Single(choice => choice.Value == _initialOriginal);
    }

    private IReadOnlyList<ShelfSettingChoice> Choices(IEnumerable<ShelfSettingChoice> values) =>
        IsBulk
            ? [new(Keep, ShelfStrings.Text("Unchanged")), new(Inherit, ShelfStrings.Text("Inherit")), .. values]
            : [new(Inherit, ShelfStrings.Text("Inherit")), .. values];

    private static IReadOnlyList<ShelfBoardChoice> CreateBoardChoices(IReadOnlyList<ShelfTexture> textures, ShelfBoardPreference? initial)
    {
        var choices = new List<ShelfBoardChoice> { new(null, ShelfStrings.Text("Inherit")) };
        choices.AddRange(Enum.GetValues<ShelfBoardKind>().Where(kind => kind != ShelfBoardKind.Texture)
            .Select(kind => new ShelfBoardChoice(new(ShelfIds.Store(kind)), ShelfStrings.Text("Board." + kind))));
        choices.AddRange(textures.Where(texture => texture != null && !string.IsNullOrEmpty(texture.Path))
            .Select(texture => new ShelfBoardChoice(new("texture", texture.Path), texture.Name)));
        if (initial != null && !choices.Any(choice => choice.Value == initial))
            choices.Add(new(initial, initial.Texture ?? ShelfStrings.Text("Board.Unavailable")));
        return choices;
    }

    private static ShelfSettingChoice Find(IReadOnlyList<ShelfSettingChoice> choices, string? id)
        => choices.FirstOrDefault(choice => string.Equals(choice.Id, id, StringComparison.OrdinalIgnoreCase)) ?? choices[0];

    internal void ChooseColor(string color)
    {
        Color = color;
        ColorSource = Find(Sources, Custom);
    }

    internal ShelfPackagingPatch BuildPatch() => new(
        new(ActionFor(Model, Model != _initialModel), Model?.Id),
        new(ActionFor(Format, Format != _initialFormat), Format?.Id),
        new(ActionFor(ColorSource, ColorChanged), ShelfIds.IsPlasticColor(Color) ? Color!.ToUpperInvariant() : null),
        new(ActionFor(ThicknessSource, ThicknessChanged), (double)(Thickness ?? 0)));

    internal ShelfCategoryEdit CategoryDraft() => new(Category!, BuildPatch().ApplyTo(Category!.ShelfPackaging),
        Board == _initialBoardChoice ? Category.ShelfBoard : Board?.Value,
        OriginalPreference?.Value == _initialOriginal ? Category.ShelfPreferOriginal : OriginalPreference?.Value);

    internal ShelfPackagingResolution Resolve(ShelfPackageKind fallbackKind)
        => Category is { } category
            ? Preferences.PackagingFor(category, CategoryDraft(), _systemId?.Invoke())
            : Preferences.PackagingFor(Item!, fallbackKind, BuildPatch().ApplyTo(Item!.ShelfPackaging), _systemId?.Invoke());

    private ShelfFieldAction ActionFor(ShelfSettingChoice? choice, bool changed) => choice?.Id switch
    {
        null or Keep => ShelfFieldAction.Keep,
        _ when !IsBulk && !changed => ShelfFieldAction.Keep,
        Inherit => ShelfFieldAction.Inherit,
        ModelDefault => ShelfFieldAction.ModelDefault,
        _ => ShelfFieldAction.Set
    };

    partial void OnModelChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnFormatChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnColorSourceChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnThicknessSourceChanged(ShelfSettingChoice? value) => Refresh();
    partial void OnColorChanged(string? value) => Refresh();
    partial void OnThicknessChanged(decimal? value) => Refresh();
    partial void OnBoardChanged(ShelfBoardChoice? value) => Refresh();
    partial void OnOriginalPreferenceChanged(ShelfOriginalChoice? value) => Refresh();

    internal void Refresh()
    {
        OnPropertyChanged(nameof(UsesCustomColor));
        OnPropertyChanged(nameof(UsesCustomThickness));
        OnPropertyChanged(nameof(IsValid));
        OnPropertyChanged(nameof(ValidationMessage));
        Changed?.Invoke();
    }
}
