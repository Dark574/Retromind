using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Services.BigMode;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class BigModeHostView
{
    private sealed record SystemPreviewDefinition(SystemResources? Resources, Theme? Legacy);

    private const int SystemThemeCacheLimit = 20;
    private const int SystemLayoutCrossfadeMs = 180;
    private const int SystemVideoRevealFadeMs = 220;
    private readonly LinkedList<(string Key, SystemPreviewDefinition? Definition)> _systemPreviewCache = new();
    private readonly DispatcherTimer _systemTransitionTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(SystemLayoutCrossfadeMs)
    };
    private ContentControl? _systemLayoutHost;
    private Grid? _systemPreviewLayer;
    private Control? _currentSystemPreview;
    private bool _isSystemHostTheme;
    private bool _useSharedSystemPreview;
    private Color? _systemAmbient;
    private int _systemLayoutTransitionGeneration;
    private int _waitingSystemVideoGeneration;
    private int _waitingSystemVideoFrameRevision;
    private bool _waitingForSystemVideoFrame;

    private void UpdateSystemLayoutForSelection(bool animateTransition = true)
    {
        if (_systemLayoutHost == null || _activeTheme == null || DataContext is not BigModeViewModel vm)
            return;

        var layout = ThemeProperties.GetSystemPreviewLayout(_activeTheme.View);
        CancelSystemPresentation();
        try
        {
            if (vm.SelectedEntry is BigModeMediaNavigationEntry)
            {
                if (_currentSystemPreview is not BigModeMediaPreviewView)
                {
                    var media = new BigModeMediaPreviewView { DataContext = vm };
                    InstallSystemPreview(media, animate: false);
                    SetPrimaryVideoPresentationVisible(visible: false, animate: false);
                    InstallSystemVideo(vm, media.FindControl<Border>("VideoSlot"), GetSystemVideoStretch(_activeTheme.View),
                        _activeTheme.View);
                }
                else
                {
                    ConfigureSystemVideoPresentationGate(vm, _systemLayoutTransitionGeneration);
                }
                SetSystemPalette(SystemResources.Default.Accent, SystemResources.Default.Ambient);
                return;
            }

            var node = vm.SelectedCategory;
            if (node == null && (!_useSharedSystemPreview || vm.CurrentNode == null))
            {
                InstallSystemPreview(null, animate: false);
                InstallSystemVideo(vm, null, Stretch.Uniform, _activeTheme.View);
                SetSystemPalette(SystemResources.Default.Accent, SystemResources.Default.Ambient);
                return;
            }

            // The empty state uses the opened node's identity and has no target video.
            var id = node?.SystemPreviewThemeId;
            var definition = SystemResourceCatalog.IsId(id) ? GetSystemPreviewDefinition(id!) : null;
            definition ??= GetSystemPreviewDefinition(SystemThemeDiscovery.DefaultThemeId);
            var resources = definition?.Resources;
            var legacy = definition?.Legacy;
            Control view;
            Control? slot = null;
            Stretch stretch;
            if (legacy != null)
            {
                view = legacy.CreateView();
                view.DataContext = vm;
                ThemeProperties.SetSystemPreviewNode(view, node ?? vm.CurrentNode);
                if (legacy.PrimaryVideoEnabled)
                    slot = view.FindControl<Control>(legacy.VideoSlotName);
                stretch = GetSystemVideoStretch(view);
                var legacyAccent = ThemeProperties.GetAccentColor(view) ?? SystemResources.Default.Accent;
                SetSystemPalette(legacyAccent, legacyAccent);
            }
            else
            {
                resources ??= SystemResources.Default;
                var preview = new SystemPreviewView(resources, node ?? vm.CurrentNode, layout, vm.ParentalFilterActive);
                view = preview;
                slot = preview.Stage.VideoSlot;
                stretch = resources.VideoStretch;
                SetSystemPalette(resources.Accent, resources.Ambient);
            }

            if (animateTransition && _primaryVideoControl.IsVisible && _primaryVideoControl.Opacity > 0 &&
                _primaryVideoControl.Parent is Border outgoingSlot)
            {
                outgoingSlot.IsVisible = true;
                outgoingSlot.Background = Brushes.Black;
            }
            SetPrimaryVideoPresentationVisible(visible: false, animate: false);
            InstallSystemPreview(view, animateTransition);
            InstallSystemVideo(vm, node == null ? null : slot, stretch, legacy == null ? _activeTheme.View : view);
            if (legacy != null)
            {
                ApplyThemeTuning(view);
                AttachSecondaryVideoToSlot(view);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[BigModeHost] System preview update failed: {ex.Message}");
            CancelSystemPresentation();
            InstallSystemPreview(new SystemPreviewView(SystemResources.Default, vm.SelectedCategory ?? vm.CurrentNode, layout,
                vm.ParentalFilterActive), false);
            InstallSystemVideo(vm, null, Stretch.Uniform, _activeTheme.View);
            SetSystemPalette(SystemResources.Default.Accent, SystemResources.Default.Ambient);
        }
    }

    private void InstallSystemVideo(BigModeViewModel vm, Control? slot, Stretch stretch, Control settings)
    {
        DetachFromParent(_primaryVideoControl);
        var enabled = _activeTheme!.PrimaryVideoEnabled && slot is (Panel or ContentControl or Decorator);
        vm.CanShowVideo = enabled;
        if (!enabled) return;

        _primaryVideoControl.Stretch = stretch;
        vm.VideoFadeDurationMs = ThemeProperties.GetVideoFadeDurationMs(settings);
        _primaryVideoControl.RetainPreviousSurfaceDuringFade =
            ThemeProperties.GetVideoRetainPreviousFrameDuringFade(settings);
        AttachToSlot(slot!, _primaryVideoControl);
        ConfigureSystemVideoPresentationGate(vm, _systemLayoutTransitionGeneration);
    }

    private static Stretch GetSystemVideoStretch(Control view) =>
        TryParseStretch(ThemeProperties.GetVideoStretchMode(view) ?? string.Empty, out var stretch)
            ? stretch : Stretch.Uniform;

    private void SetSystemPalette(Color accent, Color ambient)
    {
        if (!_useSharedSystemPreview || _activeTheme is not { } theme)
            return;
        if (ThemeProperties.GetSystemAccentBrush(theme.View) is not ISolidColorBrush brush || brush.Color != accent)
            ThemeProperties.SetSystemAccentBrush(theme.View, new SolidColorBrush(accent));
        if (_systemAmbient == ambient && ThemeProperties.GetSystemAmbientBrush(theme.View) != null)
            return;

        _systemAmbient = ambient;
        var showcase = ThemeProperties.GetSystemPreviewLayout(theme.View) == SystemPreviewLayout.Showcase;
        var center = new RelativePoint(0.69, showcase ? 0.35 : 0.39, RelativeUnit.Relative);
        ThemeProperties.SetSystemAmbientBrush(theme.View, new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = new RelativeScalar(0.57, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.76, RelativeUnit.Relative),
            GradientStops =
            [
                new(Color.FromArgb(showcase ? (byte)192 : (byte)145, ambient.R, ambient.G, ambient.B), 0),
                new(Color.FromArgb(showcase ? (byte)64 : (byte)54, ambient.R, ambient.G, ambient.B), 0.55),
                new(Color.FromArgb(0, ambient.R, ambient.G, ambient.B), 1)
            ]
        });
    }

    private void InstallSystemPreview(Control? incoming, bool animate)
    {
        var host = _systemLayoutHost!;
        var outgoing = _currentSystemPreview;
        _currentSystemPreview = incoming;
        if (!animate || outgoing == null || incoming == null)
        {
            _systemPreviewLayer = null;
            host.Content = incoming;
            PruneDetachedTunedListBoxes();
            return;
        }

        // Keep the new scene attached when the fade finishes. A new selection
        // retires the previous outgoing scene before adding another one.
        if (_systemPreviewLayer is not { } layer)
        {
            layer = new Grid { ClipToBounds = true };
            host.Content = null;
            layer.Children.Add(outgoing);
            host.Content = layer;
            _systemPreviewLayer = layer;
        }
        incoming.Opacity = 0;
        layer.Children.Add(incoming);
        SetOpacityTransition(outgoing, SystemLayoutCrossfadeMs);
        SetOpacityTransition(incoming, SystemLayoutCrossfadeMs);
        outgoing.Opacity = 0;
        incoming.Opacity = 1;
        _systemTransitionTimer.Start();
    }

    private void OnSystemTransitionCompleted(object? sender, EventArgs e) => FinishSystemTransition();

    private void FinishSystemTransition()
    {
        _systemTransitionTimer.Stop();
        if (_systemPreviewLayer is { Children.Count: > 1 } layer)
        {
            layer.Children.RemoveAt(0);
            PruneDetachedTunedListBoxes();
        }
        if (_currentSystemPreview != null)
            _currentSystemPreview.Transitions = null;
    }

    private void CancelSystemPresentation()
    {
        ++_systemLayoutTransitionGeneration;
        _waitingForSystemVideoFrame = false;
        FinishSystemTransition();
    }

    private SystemPreviewDefinition? GetSystemPreviewDefinition(string id)
    {
        var key = (_useSharedSystemPreview ? "resources/" : "legacy/") + id;
        for (var entry = _systemPreviewCache.First; entry != null; entry = entry.Next)
        {
            if (!FileSystemPathIdentity.Equals(entry.Value.Key, key)) continue;
            _systemPreviewCache.Remove(entry);
            _systemPreviewCache.AddFirst(entry);
            return entry.Value.Definition;
        }

        var resources = _useSharedSystemPreview ? SystemResourceCatalog.Load(AppPaths.ThemesRoot, id) : null;
        var legacy = resources == null ? ThemeLoader.TryLoadTheme(Path.Combine("System", id, "theme.axaml")) : null;
        var definition = resources == null && legacy == null ? null : new SystemPreviewDefinition(resources, legacy);
        _systemPreviewCache.AddFirst((key, definition));
        if (_systemPreviewCache.Count > SystemThemeCacheLimit)
            _systemPreviewCache.RemoveLast();
        return definition;
    }
}
