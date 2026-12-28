using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class ShelfPackagingEditorView : UserControl
{
    private readonly ShelfBoxView _box = new() { Active = true, IsDetail = true, IsHitTestVisible = false };
    private ShelfPackagingEditor? _editor;
    private AsyncImageHelper.BitmapLease? _texture;
    private CancellationTokenSource? _textureLoad;
    private string? _texturePath;
    private bool _attached;

    public ShelfPackagingEditorView()
    {
        InitializeComponent();
        PreviewHost.Child = _box;
        foreach (var color in ShelfPackagingEditor.Palette)
        {
            var swatch = new Button
            {
                Padding = new(6, 4),
                Content = new Border { Width = 22, Height = 14, CornerRadius = new(2), Background = new SolidColorBrush(Color.Parse(color)) }
            };
            AutomationProperties.SetName(swatch, color);
            ToolTip.SetTip(swatch, color);
            swatch.Click += (_, _) => _editor?.ChooseColor(color);
            ColorPalette.Children.Add(swatch);
        }
        AttachedToVisualTree += (_, _) => { _attached = true; BindEditor(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; BindEditor(); };
        DataContextChanged += (_, _) => BindEditor();
    }

    private void BindEditor()
    {
        if (_editor != null)
        {
            _editor.Changed -= Refresh;
            _editor.Preferences.Changed -= Refresh;
        }
        _editor = _attached ? DataContext as ShelfPackagingEditor : null;
        _box.DataContext = null;
        LoadTexture(null);
        if (_editor == null)
        {
            _box.UpdateEditorPreview(null);
            return;
        }
        if (!_editor.IsBulk)
            _editor.Changed += Refresh;
        _editor.Preferences.Changed += Refresh;
        Refresh();
        if (_editor.HasPreview)
        {
            var item = _editor.IsPreviewProtected ? null : _editor.ArtworkItem ?? _editor.Item;
            _box.DataContext = item ?? new MediaItem(ShelfStrings.Text("PreviewExample")) { Id = "category-shelf-example" };
        }
    }

    private void Refresh()
    {
        if (_editor is not { } editor)
            return;
        if (editor.IsBulk)
        {
            SummarizeSelection(editor);
            return;
        }

        var artwork = editor.Item is { } item && !editor.IsPreviewProtected
            ? ShelfArtwork.For(item, editor.ArtworkItem ?? item)
            : new(ShelfPackageKind.Carton);
        var resolution = editor.Resolve(artwork.Kind);
        var preview = artwork.WithResolution(resolution, detail: true) with { Box = null, AllowOriginal = false };
        var labels = Labels(preview, resolution);
        (ModelResult.Text, FormatResult.Text, ColorResult.Text, ThicknessResult.Text) = labels;
        PreviewLabel.Text = ShelfStrings.Text(editor.IsCategory || editor.IsPreviewProtected ? "PreviewExample" : "PackagingPreview");
        PreviewNote.Text = editor.IsPreviewProtected ? ShelfStrings.Text("PreviewProtected") :
            artwork.Box != null ? ShelfStrings.Text("PreviewGenerated") : null;

        ShelfBoardKind? boardKind = null;
        if (editor.IsCategory)
        {
            var board = editor.Preferences.ResolveBoard(editor.Category, editor.CategoryDraft().Board);
            var kind = ShelfIds.Parse<ShelfBoardKind>(board.Value?.Kind) ?? ShelfBoardKind.Walnut;
            LoadTexture(kind == ShelfBoardKind.Texture ? ShelfTextureStore.Resolve(board.Value?.Texture) : null);
            boardKind = kind == ShelfBoardKind.Texture && _texture == null ? ShelfBoardKind.Walnut : kind;
            var boardLabel = kind == ShelfBoardKind.Texture && _texture != null
                ? editor.Preferences.Textures.FirstOrDefault(texture => texture?.Path == board.Value?.Texture)?.Name ?? ShelfStrings.Text("Board.Texture")
                : ShelfStrings.Text("Board." + boardKind);
            BoardResult.Text = Describe(boardLabel, board.Source);
            OriginalResult.Text = Describe(resolution.PreferOriginal ? Strings.Button_Yes : Strings.Button_No, resolution.Original.Source);
        }
        _box.UpdateEditorPreview(preview, boardKind, _texture?.Bitmap);
    }

    private void SummarizeSelection(ShelfPackagingEditor editor)
    {
        var labels = editor.Selection.Select(item =>
        {
            var artwork = ShelfArtwork.For(item);
            var resolution = editor.Preferences.PackagingFor(item, artwork.Kind);
            return (Own: item.ShelfPackaging, Labels: Labels(artwork.WithResolution(resolution, detail: true), resolution));
        }).ToArray();

        ModelResult.Text = Common(labels.Select(value => (value.Own?.Kind, value.Labels.Model)));
        FormatResult.Text = Common(labels.Select(value => (value.Own?.Orientation, value.Labels.Format)));
        ColorResult.Text = Common(labels.Select(value => ((value.Own?.UseModelColor == true, value.Own?.PlasticColor), value.Labels.Color)));
        ThicknessResult.Text = Common(labels.Select(value => ((value.Own?.UseModelThickness == true, value.Own?.Thickness), value.Labels.Thickness)));

        static string? Common<T>(System.Collections.Generic.IEnumerable<(T Stored, string Label)> values)
        {
            var distinct = values.Distinct().Take(2).ToArray();
            return distinct.Length == 1 ? distinct[0].Label : ShelfStrings.Text("Different");
        }
    }

    private static (string Model, string Format, string Color, string Thickness) Labels(ShelfArtwork artwork, ShelfPackagingResolution resolution)
    {
        var package = ShelfPackageModel.Resolve(artwork);
        var format = package.Size.X == package.Size.Y ? ShelfPackageFormat.Square :
            package.Size.X > package.Size.Y ? ShelfPackageFormat.Landscape : ShelfPackageFormat.Portrait;
        var color = package.Material is ShelfMaterial.Plastic or ShelfMaterial.ClearPlastic
            ? $"#{package.Shell.R:X2}{package.Shell.G:X2}{package.Shell.B:X2}"
            : ShelfStrings.Text("ColorNotApplicable");
        return (Describe(ShelfStrings.Text("Package." + artwork.Kind), resolution.Model.Source),
            Describe(ShelfStrings.Text("Format." + format), resolution.Orientation.Source),
            Describe(color, resolution.Color.Source),
            Describe(package.Size.Z.ToString("0.###", CultureInfo.CurrentCulture), resolution.Depth.Source));
    }

    private static string Describe(string value, ShelfSource source)
    {
        var label = ShelfStrings.Text("Source." + source.Kind);
        if (source.Name != null)
            label = string.Format(label, source.Name);
        return value + " · " + label;
    }

    private void LoadTexture(string? path)
    {
        if (path == _texturePath)
            return;
        _texturePath = path;
        _textureLoad?.Cancel();
        _textureLoad?.Dispose();
        _textureLoad = null;
        _texture?.Dispose();
        _texture = null;
        if (path != null)
            _ = LoadTextureAsync(path, (_textureLoad = new()).Token);
    }

    private async Task LoadTextureAsync(string path, CancellationToken token)
    {
        AsyncImageHelper.BitmapLease? texture;
        try
        {
            texture = await AsyncImageHelper.AcquireShelfBitmapAsync(path, 512, false, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        if (token.IsCancellationRequested)
        {
            texture?.Dispose();
            return;
        }
        _texture = texture;
        Refresh();
    }
}
