using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Retromind.Extensions;
using Direction = Retromind.Services.GamepadService.GamepadDirection;

namespace Retromind.Helpers;

/// <summary>Coordinates a theme's layers against the latest ready selection artwork.</summary>
internal sealed class SceneTransition : IDisposable
{
    private sealed class Source(Control control)
    {
        public Control Control { get; } = control;
        public string? Url => Control is CrossfadeImage fade ? fade.Url : AsyncImageHelper.GetUrl((Image)Control);
        public bool Ready => Control is CrossfadeImage fade ? fade.IsCurrentImageReady : AsyncImageHelper.GetIsLoaded((Image)Control);
        public bool Failed => Control is CrossfadeImage fade ? fade.CurrentImageFailed : AsyncImageHelper.GetLoadFailed((Image)Control);
        public int Revision => (Control as CrossfadeImage)?.PresentedImageVersion ?? 0;
        public string? PreviousUrl { get; set; }
        public int PreviousRevision { get; set; }
        public bool Candidate { get; set; }
    }

    private readonly Control _root;
    private readonly Source[] _sources;
    private readonly CrossfadeImage[] _slidingFades;
    private (Control Visual, SceneMotionLayer Layer)[]? _layers;
    private readonly List<IDisposable> _animations = [];
    private readonly Dictionary<Image, string> _pendingLayers = new();
    private Source? _waiting;
    private string? _expectedUrl;
    private Vector _direction;
    private int _generation;

    internal static SceneTransition? Create(Control root)
    {
        var names = SceneMotion.GetReadySources(root);
        if (string.IsNullOrWhiteSpace(names))
            return null;

        var sources = names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(root.FindControl<Control>).Where(control => control is CrossfadeImage or Image)
            .Select(control => new Source(control!)).ToArray();
        return sources.Length == 0 ? null : new SceneTransition(root, sources);
    }

    private SceneTransition(Control root, Source[] sources)
    {
        _root = root;
        _sources = sources;
        _slidingFades = sources.Select(source => source.Control).OfType<CrossfadeImage>()
            .Where(fade => fade.UsesSlidingCrossfade).Distinct().ToArray();
        foreach (var source in sources)
        {
            source.PreviousUrl = source.Url;
            source.PreviousRevision = source.Revision;
        }
        root.PropertyChanged += OnModeChanged;
    }

    internal static Vector DirectionVector(Direction? direction) => direction switch
    {
        Direction.Left => new Vector(-1, 0),
        Direction.Right => new Vector(1, 0),
        Direction.Up => new Vector(0, -1),
        Direction.Down => new Vector(0, 1),
        _ => default
    };

    internal void Request(Direction? direction)
    {
        Cancel(keepImageFades: true);
        if (SceneMotion.GetMode(_root) == SceneMotionMode.Off) return;
        var generation = _generation;
        _direction = DirectionVector(direction);
        foreach (var fade in _slidingFades) fade.SetSceneDirection(_direction);
        Dispatcher.UIThread.Post(() =>
        {
            if (generation == _generation && _root.IsEffectivelyVisible && _root.IsAttachedToVisualTree())
                WaitForArtwork();
        }, DispatcherPriority.Render);
    }

    private void WaitForArtwork()
    {
        foreach (var source in _sources)
        {
            var url = source.Url;
            var changed = !FileSystemPathIdentity.Equals(url, source.PreviousUrl);
            source.PreviousUrl = url;
            var newImage = source.Control is CrossfadeImage
                ? !source.Ready || (changed && source.Revision != source.PreviousRevision)
                : changed || !source.Ready;
            source.Candidate = !string.IsNullOrWhiteSpace(url) && newImage;
        }

        WaitForNextArtwork();
    }

    private void WaitForNextArtwork()
    {
        var target = Array.Find(_sources, source => source.Candidate && !source.Failed);
        if (target == null) return;
        target.Candidate = false;
        _waiting = target;
        _expectedUrl = target.Url;
        target.Control.PropertyChanged += OnArtworkChanged;
        TryStart();
    }

    private void OnArtworkChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == AsyncImageHelper.IsLoadedProperty || args.Property == AsyncImageHelper.LoadFailedProperty ||
            args.Property == CrossfadeImage.IsCurrentImageReadyProperty || args.Property == CrossfadeImage.CurrentImageFailedProperty)
            TryStart();
    }

    private void TryStart()
    {
        if (_waiting is not { } target || !FileSystemPathIdentity.Equals(_expectedUrl, target.Url))
            return;

        if (target.Failed)
        {
            StopWaiting();
            WaitForNextArtwork();
            return;
        }

        if (!target.Ready) return;

        StopWaiting();
        var mode = SceneMotion.GetMode(_root);
        if (!_root.IsEffectivelyVisible || mode == SceneMotionMode.Off)
            return;

        var freshImage = target.Control is not CrossfadeImage || target.Revision != target.PreviousRevision;
        foreach (var source in _sources)
            source.PreviousRevision = source.Revision;
        if (!freshImage) return;

        _layers ??= _root.GetVisualDescendants().OfType<Control>()
            .Select(control => (Visual: control, Layer: SceneMotion.GetLayer(control)))
            .Where(item => item.Layer != null).Select(item => (item.Visual, item.Layer!)).ToArray();
        foreach (var (visual, layer) in _layers)
        {
            if (!visual.IsEffectivelyVisible) continue;
            if (visual is CrossfadeImage fade)
            {
                if (!fade.UsesSlidingCrossfade && ReferenceEquals(target.Control, fade) && fade.PresentedImage is { } image)
                    StartLayer(image, layer, mode, ownsOpacity: false);
            }
            else if (visual is Image image && !AsyncImageHelper.GetIsLoaded(image))
            {
                if (!AsyncImageHelper.GetLoadFailed(image) && AsyncImageHelper.GetUrl(image) is { Length: > 0 } url)
                {
                    _pendingLayers.Add(image, url);
                    image.PropertyChanged += OnLayerImageReady;
                }
            }
            else
            {
                StartLayer(visual, layer, mode, ownsOpacity: true);
            }
        }
    }

    private void OnLayerImageReady(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if ((args.Property != AsyncImageHelper.IsLoadedProperty && args.Property != AsyncImageHelper.LoadFailedProperty) ||
            sender is not Image image || (!AsyncImageHelper.GetIsLoaded(image) && !AsyncImageHelper.GetLoadFailed(image)) ||
            !_pendingLayers.Remove(image, out var url))
            return;

        image.PropertyChanged -= OnLayerImageReady;
        if (AsyncImageHelper.GetIsLoaded(image) && _root.IsEffectivelyVisible &&
            FileSystemPathIdentity.Equals(url, AsyncImageHelper.GetUrl(image)) &&
            SceneMotion.GetLayer(image) is { } layer)
            StartLayer(image, layer, SceneMotion.GetMode(_root), ownsOpacity: true);
    }

    private void StartLayer(Control visual, SceneMotionLayer layer, SceneMotionMode mode, bool ownsOpacity)
    {
        if (ThemeTransitionHelper.AnimateSceneLayer(visual, layer, mode, _direction, ownsOpacity) is { } run)
            _animations.Add(run);
    }

    private void OnModeChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == SceneMotion.ModeProperty)
            Cancel();
    }

    private void StopWaiting()
    {
        if (_waiting != null) _waiting.Control.PropertyChanged -= OnArtworkChanged;
        _waiting = null;
        _expectedUrl = null;
    }

    internal void Cancel(bool keepImageFades = false)
    {
        ++_generation;
        StopWaiting();
        foreach (var image in _pendingLayers.Keys) image.PropertyChanged -= OnLayerImageReady;
        _pendingLayers.Clear();
        foreach (var animation in _animations) animation.Dispose();
        _animations.Clear();
        if (!keepImageFades)
            foreach (var fade in _slidingFades) fade.CancelSceneCrossfade();
    }

    public void Dispose()
    {
        Cancel();
        _root.PropertyChanged -= OnModeChanged;
    }
}
