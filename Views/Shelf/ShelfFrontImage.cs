using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Views.Shelf;

/// <summary>The desktop cover layer owns its artwork across 2D and shelf modes.</summary>
public sealed class ShelfFrontImage : Image
{
    private MediaItem? _item;
    private ShelfFrontArtwork? _art;
    private CancellationTokenSource? _load;

    internal ShelfFrontKind? Kind => _art?.Kind;
    internal Avalonia.Media.Color? CoverColor => _art?.Color;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Bind(DataContext as MediaItem);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Bind(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (this.IsAttachedToVisualTree())
            Bind(DataContext as MediaItem);
    }

    private void Bind(MediaItem? item)
    {
        if (ReferenceEquals(item, _item))
            return;
        if (_item != null)
            _item.PropertyChanged -= OnItemChanged;
        _item = item;
        if (item != null)
            item.PropertyChanged += OnItemChanged;
        Refresh();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaItem.PrimaryCoverPath) or nameof(MediaItem.HasTransientAssetPreviews) ||
            Kind != ShelfFrontKind.Original && e.PropertyName is nameof(MediaItem.PrimaryWallpaperPath) or
                nameof(MediaItem.PrimaryLogoPath) or nameof(MediaItem.PrimaryScreenshotPath) or nameof(MediaItem.Title))
            Refresh();
    }

    private void Refresh()
    {
        _load?.Cancel();
        _load?.Dispose();
        _load = null;
        var old = _art;
        _art = null;
        if (_item is { } item)
        {
            _load = new CancellationTokenSource();
            _ = LoadAsync(item, _load.Token);
        }
        if (_art == null)
            Source = null;
        old?.Dispose();
    }

    private async Task LoadAsync(MediaItem item, CancellationToken token)
    {
        ShelfFrontArtwork? result = null;
        try
        {
            result = await ShelfFrontArtwork.LoadAsync(item, 300, AsyncImageHelper.AcquireShelfBitmapAsync, token);
            if (token.IsCancellationRequested || !ReferenceEquals(_item, item))
                return;
            _art = result;
            Source = result.Image;
            result = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { result?.Dispose(); }
    }
}
