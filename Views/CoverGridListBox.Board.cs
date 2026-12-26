using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Views;

public partial class CoverGridListBox
{
    public static readonly StyledProperty<MediaNode?> ShelfNodeProperty =
        AvaloniaProperty.Register<CoverGridListBox, MediaNode?>(nameof(ShelfNode));

    public MediaNode? ShelfNode
    {
        get => GetValue(ShelfNodeProperty);
        set => SetValue(ShelfNodeProperty, value);
    }

    private ShelfBoardStyle _boardStyle = ShelfBoardStyle.Default;
    private AsyncImageHelper.BitmapLease? _boardTexture;
    private CancellationTokenSource? _boardLoad;
    private ShelfBoardKind BoardKind => _boardStyle.EffectiveKind(_boardTexture != null);

    internal bool HasShelfBoard => _boardStyle.Kind != ShelfBoardKind.None;
    internal DesktopShelfPreferences? ShelfPreferences { get; set; }

    internal void UpdateShelfBoard() => SetShelfBoard(ShelfBoardStyle.For(ShelfNode, ShelfPreferences));

    internal void RefreshShelfArtwork()
    {
        foreach (var container in GetRealizedContainers())
            if (container is TileRowContainer row)
                foreach (var tile in row.Tiles)
                    tile.FindDescendantOfType<ShelfBoxView>()?.RefreshAppearance();
    }

    private void SetShelfBoard(ShelfBoardStyle style)
    {
        if (_boardStyle == style)
            return;
        _boardStyle = style;
        ReleaseBoardTexture();
        InvalidateBoards();
        if (ShowShelf)
            LoadBoardTexture();
    }

    private void LoadBoardTexture()
    {
        if (_boardStyle is not { Kind: ShelfBoardKind.Texture, Texture: { } path } ||
            !Path.IsPathFullyQualified(path) || _boardTexture != null || _boardLoad != null)
            return;
        _boardLoad = new CancellationTokenSource();
        _ = LoadBoardTextureAsync(path, _boardLoad.Token);
    }

    private async Task LoadBoardTextureAsync(string path, CancellationToken token)
    {
        AsyncImageHelper.BitmapLease? lease = null;
        try
        {
            // A board owns one lease for all rows. Reopening it also rechecks the local file.
            lease = await AsyncImageHelper.AcquireShelfBitmapAsync(path, 768, true, token);
            if (lease == null || token.IsCancellationRequested)
                return;
            _boardTexture = lease;
            lease = null;
            InvalidateBoards();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { lease?.Dispose(); }
    }

    private void ReleaseBoardTexture()
    {
        _boardLoad?.Cancel();
        _boardLoad?.Dispose();
        _boardLoad = null;
        _boardTexture?.Dispose();
        _boardTexture = null;
    }

    private void InvalidateBoards()
    {
        foreach (var row in GetRealizedContainers())
            row.InvalidateVisual();
    }
}
