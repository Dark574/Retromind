using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class BigModeHomeView : UserControl
{
    private readonly CrossfadeImage _backdrop;
    private readonly Dictionary<string, FileStamp> _sourceStamps = new(StringComparer.Ordinal);
    private BigModeViewModel? _viewModel;
    private MediaItem? _watchedItem;
    private MediaNode? _watchedNode;
    private bool _homeWasActive;
    private bool _waitForCurrentImage;
    private bool _retired;

    public BigModeHomeView()
    {
        InitializeComponent();
        _backdrop = this.FindControl<CrossfadeImage>("HomeBackdrop")
            ?? throw new InvalidOperationException("The built-in Home backdrop is missing.");

        _backdrop.IsVisible = false;
        _backdrop.KeepHomeSlotsForSession();
        _backdrop.PropertyChanged += OnBackdropPropertyChanged;
        DataContextChanged += OnHomeDataContextChanged;
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnHomeDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnHomeStateChanged;

        _viewModel = DataContext as BigModeViewModel;
        if (_viewModel != null)
            _viewModel.PropertyChanged += OnHomeStateChanged;
        UpdateHomeBackdrop();
    }

    private void OnHomeStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BigModeViewModel.IsHomeActive) or nameof(BigModeViewModel.SelectedHomeEntry))
            UpdateHomeBackdrop();
    }

    private void UpdateHomeBackdrop()
    {
        var homeActive = _viewModel?.IsHomeActive == true;
        var entering = homeActive && !_homeWasActive;
        _homeWasActive = homeActive;

        var entry = homeActive ? _viewModel?.SelectedHomeEntry : null;
        WatchArtwork(entry?.Item, entry?.Node ?? entry?.SourceNode);
        if (!homeActive)
            return;

        var path = entry?.Node?.PrimaryWallpaperAbsolutePath;
        if (entry?.Node == null && entry?.Item is { } item)
            path = AssetResolver.ResolveAssetPath(item, entry.SourceNode, AssetType.Wallpaper);

        FileStamp stamp = default;
        var changedOnDisk = false;
        if (!string.IsNullOrWhiteSpace(path))
        {
            stamp = ReadStamp(path);
            changedOnDisk = _sourceStamps.TryGetValue(path, out var previous) && stamp != previous;
        }

        var images = _backdrop.Children.OfType<Image>();
        if (entering)
        {
            _waitForCurrentImage = images.Any(image => image.Opacity > 0.01 &&
                AsyncImageHelper.GetIsLoaded(image) && !string.Equals(AsyncImageHelper.GetUrl(image), path, StringComparison.Ordinal));
        }

        if (changedOnDisk)
        {
            _waitForCurrentImage = false;
            _backdrop.Url = null;
        }
        _backdrop.Url = path;

        foreach (var oldPath in _sourceStamps.Keys.ToArray())
        {
            if (!images.Any(image => string.Equals(AsyncImageHelper.GetUrl(image), oldPath, StringComparison.Ordinal)))
                _sourceStamps.Remove(oldPath);
        }
        if (!string.IsNullOrWhiteSpace(path))
            _sourceStamps[path] = stamp;

        UpdateBackdropVisibility();
    }

    private void WatchArtwork(MediaItem? item, MediaNode? node)
    {
        if (!ReferenceEquals(_watchedItem, item))
        {
            if (_watchedItem != null)
                _watchedItem.PropertyChanged -= OnArtworkChanged;
            _watchedItem = item;
            if (_watchedItem != null)
                _watchedItem.PropertyChanged += OnArtworkChanged;
        }

        if (!ReferenceEquals(_watchedNode, node))
        {
            if (_watchedNode != null)
                _watchedNode.PropertyChanged -= OnArtworkChanged;
            _watchedNode = node;
            if (_watchedNode != null)
                _watchedNode.PropertyChanged += OnArtworkChanged;
        }
    }

    private void OnArtworkChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaItem.PrimaryWallpaperPath) or nameof(MediaItem.PrimaryScreenshotPath) or
            nameof(MediaNode.PrimaryWallpaperAbsolutePath) or nameof(MediaNode.WallpaperFallbackEnabled))
            UpdateHomeBackdrop();
    }

    private void OnBackdropPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == CrossfadeImage.IsCurrentImageReadyProperty)
            UpdateBackdropVisibility();
    }

    private void UpdateBackdropVisibility()
    {
        if (!string.IsNullOrWhiteSpace(_backdrop.Url) && _backdrop.IsCurrentImageReady)
            _waitForCurrentImage = false;
        _backdrop.IsVisible = !string.IsNullOrWhiteSpace(_backdrop.Url) && !_waitForCurrentImage;
    }

    internal void RetireWallpaper()
    {
        if (_retired)
            return;
        _retired = true;
        DataContextChanged -= OnHomeDataContextChanged;
        if (_viewModel != null)
            _viewModel.PropertyChanged -= OnHomeStateChanged;
        _viewModel = null;
        WatchArtwork(null, null);
        _backdrop.PropertyChanged -= OnBackdropPropertyChanged;
        // Clearing the URL cancels pending work, invalidates the fade
        // generation and releases both image leases through the normal path.
        _backdrop.Url = null;
        _backdrop.DataContext = null;
        _sourceStamps.Clear();
    }

    private static FileStamp ReadStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc.Ticks) : default;
        }
        catch (IOException)
        {
            return default;
        }
        catch (UnauthorizedAccessException)
        {
            return default;
        }
    }

    private readonly record struct FileStamp(long Bytes, long LastWriteTicks);
}
