using System;
using System.Threading.Tasks;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Retromind.Extensions;
using Retromind.Models;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Views.Shelf;

internal sealed class ShelfInspectorOverlay : Border
{
    private static readonly ConditionalWeakTable<TopLevel, ShelfInspectorOverlay> OpenWindows = new();
    private readonly TopLevel _owner;
    private readonly OverlayLayer _layer;
    private readonly Action _closed;
    private readonly ShelfBoxView _box;
    private readonly Button _flip;
    private readonly StackPanel _views;
    private readonly RadioButton _original;
    private readonly RadioButton _model;
    private readonly TextBlock _hint;
    private readonly Border _panel;
    private readonly TranslateTransform _translation = new();
    private readonly ScaleTransform _scale = new();
    private readonly Point? _origin;
    private readonly SceneMotionMode _openingMode;
    private IPointer? _pointer;
    private Point _lastPosition;
    private bool _closing;
    private bool _waitingForLayout;

    internal ShelfInspectorOverlay(TopLevel owner, OverlayLayer layer, MediaItem item, Point? origin, SceneMotionMode mode, Action closed,
        DesktopShelfPreferences? shelfPreferences = null, string? originalPath = null)
    {
        _owner = owner;
        _layer = layer;
        OpenWindows.AddOrUpdate(owner, this);
        _closed = closed;
        UpdateBounds();
        layer.SizeChanged += OnLayerSizeChanged;
        ClipToBounds = true;
        _origin = origin;
        _openingMode = mode;
        _waitingForLayout = mode != SceneMotionMode.Off;
        // The panel and the scrim can be composed before Loaded is dispatched.
        if (_waitingForLayout)
            Opacity = 0;
        SceneMotion.SetMode(this, mode);
        Background = new SolidColorBrush(Color.FromArgb(200, 13, 15, 20));
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Cycle);
        AutomationProperties.SetName(this, ShelfStrings.Inspect + " · " + item.Title);
        _box = new ShelfBoxView
        {
            ShelfPreferences = shelfPreferences, InitialOriginalPath = originalPath, IsDetail = true, Active = true,
            Focusable = true, ClipToBounds = true, DataContext = item
        };
        AutomationProperties.SetName(_box, item.Title);
        _box.PointerPressed += StartDrag;
        _box.PointerMoved += MoveDrag;
        _box.PointerReleased += (_, _) => ReleasePointer();
        _box.PointerCaptureLost += (_, _) => _pointer = null;
        _box.PointerWheelChanged += (_, e) => { _box.Zoom(Math.Pow(1.13, e.Delta.Y)); e.Handled = true; };
        PointerPressed += (_, e) =>
        {
            if (ReferenceEquals(e.Source, this) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Close();
            e.Handled = true;
        };
        AddHandler(PointerWheelChangedEvent, (_, e) => e.Handled = true, RoutingStrategies.Bubble);
        _flip = Button(ShelfStrings.Flip, _box.Flip);
        _original = ViewChoice(ShelfStrings.Box3D, original: true);
        _model = ViewChoice(ShelfStrings.Model, original: false);
        _views = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center, IsVisible = false, Children = { _original, _model } };
        _box.OriginalAvailabilityChanged += UpdateOriginalControl;
        var close = Button(ShelfStrings.Close, () => Close());
        var tools = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Center, ItemSpacing = 7, LineSpacing = 5,
            Children = { _flip, Button("−", () => _box.Zoom(1 / 1.15), ShelfStrings.ZoomOut),
                Button("+", () => _box.Zoom(1.15), ShelfStrings.ZoomIn), close } };
        var title = new TextBlock { Text = item.Title, TextWrapping = TextWrapping.Wrap, FontSize = 21,
            FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, MaxLines = 2 };
        _hint = new TextBlock { TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, Opacity = .72, FontSize = 12 };
        var footer = new StackPanel { Spacing = 6, Children = { _views, tools, _hint } };
        UpdateOriginalControl();
        var layout = new Grid { RowDefinitions = new("Auto,*,Auto"), RowSpacing = 8, Children = { title, _box, footer } };
        Grid.SetRow(_box, 1);
        Grid.SetRow(footer, 2);
        var dark = owner.ActualThemeVariant == ThemeVariant.Dark;
        _panel = new Border
        {
            Background = new SolidColorBrush(dark ? Color.FromRgb(26, 29, 37) : Color.FromRgb(246, 245, 242)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromArgb(100, 170, 179, 197) : Color.FromRgb(146, 148, 153)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14), Padding = new Thickness(16),
            Child = layout, RenderTransform = new TransformGroup { Children = { _scale, _translation } },
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        _panel.SetValue(TextBlock.ForegroundProperty, dark ? Brushes.WhiteSmoke : Brushes.Black);
        Child = _panel;
        if (_waitingForLayout)
            LayoutUpdated += StartOpening;
        Loaded += (_, _) =>
        {
            if (!_closing && _layer.Children.Contains(this))
                _box.Focus();
        };
    }

    private void StartOpening(object? sender, EventArgs e)
    {
        if (_closing || !_waitingForLayout || !_layer.Children.Contains(this) ||
            Bounds.Width <= 0 || Bounds.Height <= 0 || _panel.Bounds.Width <= 0 || _panel.Bounds.Height <= 0)
            return;

        _waitingForLayout = false;
        LayoutUpdated -= StartOpening;
        var spatial = _openingMode == SceneMotionMode.Full;
        ApplyOrigin(spatial);
        ChangeVisuals(spatial ? 280 : 100);
        Opacity = 1;
        _translation.X = _translation.Y = 0;
        _scale.ScaleX = _scale.ScaleY = 1;
    }

    internal void RefreshShelfAppearance(SceneMotionMode mode)
    {
        SceneMotion.SetMode(this, mode);
        _box.RefreshAppearance();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsFinite(availableSize.Width) && double.IsFinite(availableSize.Height))
        {
            _panel.Width = Math.Max(0, Math.Min(960, availableSize.Width - Math.Min(72, availableSize.Width*.12)));
            _panel.Height = Math.Max(0, Math.Min(850, availableSize.Height - Math.Min(64, availableSize.Height*.14)));
        }
        return base.MeasureOverride(availableSize);
    }

    internal static bool Intercept(TopLevel window, KeyEventArgs e)
    {
        if (!OpenWindows.TryGetValue(window, out var inspector)) return false;
        inspector.HandleKey(e);
        return true;
    }

    internal void HandleKey(KeyEventArgs e)
    {
        if (e.Key is Key.Tab or Key.Enter or Key.Space)
            return; // Normal keyboard navigation and focused button activation.
        if (e.Key is Key.Left or Key.Up or Key.Right or Key.Down && (_original.IsFocused || _model.IsFocused))
        {
            var original = e.Key is Key.Left or Key.Up;
            SelectView(original);
            (original ? _original : _model).Focus();
            e.Handled = true;
            return;
        }
        e.Handled = true;
        switch (e.Key)
        {
            case Key.Escape: Close(); break;
            case Key.Left: _box.Rotate(-12, 0); break;
            case Key.Right: _box.Rotate(12, 0); break;
            case Key.Up: _box.Rotate(0, 9); break;
            case Key.Down: _box.Rotate(0, -9); break;
            case Key.Add or Key.OemPlus: _box.Zoom(1.15); break;
            case Key.Subtract or Key.OemMinus: _box.Zoom(1 / 1.15); break;
            case Key.Home: _box.ResetPose(); break;
        }
    }

    internal void Close(bool immediately = false)
    {
        if (_closing && !immediately) return;
        _closing = true;
        ReleasePointer();
        var mode = SceneMotion.GetMode(this);
        if (immediately || _waitingForLayout || mode == SceneMotionMode.Off) Remove();
        else _ = FinishCloseAsync(mode);
    }

    private async Task FinishCloseAsync(SceneMotionMode mode)
    {
        var duration = mode == SceneMotionMode.Full ? 240 : 100;
        FreezeVisuals();
        ChangeVisuals(duration);
        ApplyOrigin(mode == SceneMotionMode.Full);
        Opacity = 0;
        await Task.Delay(duration);
        Remove();
    }

    private void Remove()
    {
        if (!_layer.Children.Remove(this)) return;
        LayoutUpdated -= StartOpening;
        _layer.SizeChanged -= OnLayerSizeChanged;
        if (OpenWindows.TryGetValue(_owner, out var current) && ReferenceEquals(current, this))
            OpenWindows.Remove(_owner);
        _box.OriginalAvailabilityChanged -= UpdateOriginalControl;
        _box.Active = false;
        _box.DataContext = null;
        _closed();
    }

    private void OnLayerSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateBounds();

    private void UpdateBounds()
    {
        Width = _layer.Bounds.Width;
        Height = _layer.Bounds.Height;
    }

    private void ApplyOrigin(bool spatial)
    {
        if (!spatial || _origin is not { } from) return;
        _translation.X = from.X - Bounds.Width / 2;
        _translation.Y = from.Y - Bounds.Height / 2;
        _scale.ScaleX = _scale.ScaleY = .28;
    }

    private void FreezeVisuals()
    {
        var opacity = Opacity;
        var (x, y) = (_translation.X, _translation.Y);
        var (scaleX, scaleY) = (_scale.ScaleX, _scale.ScaleY);
        Transitions = null;
        _translation.Transitions = null;
        _scale.Transitions = null;
        Opacity = opacity;
        (_translation.X, _translation.Y) = (x, y);
        (_scale.ScaleX, _scale.ScaleY) = (scaleX, scaleY);
    }

    private void ChangeVisuals(int duration)
    {
        var time = TimeSpan.FromMilliseconds(duration);
        Transitions = [new DoubleTransition { Property = OpacityProperty, Duration = time }];
        _translation.Transitions = [Transition(TranslateTransform.XProperty), Transition(TranslateTransform.YProperty)];
        _scale.Transitions = [Transition(ScaleTransform.ScaleXProperty), Transition(ScaleTransform.ScaleYProperty)];
        DoubleTransition Transition(AvaloniaProperty property) => new() { Property = property, Duration = time, Easing = new CubicEaseOut() };
    }

    private void StartDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_closing || _box.ShowsOriginal || _box.WaitsForOriginal || !e.GetCurrentPoint(_box).Properties.IsLeftButtonPressed) return;
        // Return arrow-key rotation to the image after using the view choices.
        _box.Focus();
        _pointer = e.Pointer;
        _lastPosition = e.GetPosition(_box);
        e.Pointer.Capture(_box);
        e.Handled = true;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _pointer)) return;
        var position = e.GetPosition(_box);
        var delta = position - _lastPosition;
        _lastPosition = position;
        _box.Rotate(delta.X * .52, delta.Y * .52);
        e.Handled = true;
    }

    private void ReleasePointer()
    {
        var pointer = _pointer;
        _pointer = null;
        if (pointer?.Captured == _box) pointer.Capture(null);
    }

    private void SelectView(bool original)
    {
        ReleasePointer();
        _box.ShowOriginal(original);
        UpdateOriginalControl();
    }

    private void UpdateOriginalControl()
    {
        _views.IsVisible = _box.HasOriginal;
        _original.IsChecked = _box.ShowsOriginal;
        _model.IsChecked = !_box.ShowsOriginal;
        var canRotate = !_box.ShowsOriginal && !_box.WaitsForOriginal;
        _flip.IsVisible = canRotate;
        _hint.Text = canRotate ? ShelfStrings.Controls : ShelfStrings.OriginalControls;
    }

    private RadioButton ViewChoice(string label, bool original)
    {
        var choice = new RadioButton { Content = label, GroupName = "ShelfInspectorView", MinHeight = 30 };
        AutomationProperties.SetName(choice, label);
        choice.Click += (_, _) => SelectView(original);
        return choice;
    }

    private static Button Button(string text, Action action, string? name = null)
    {
        var button = new Button { Content = text, Padding = new Thickness(12, 6), MinHeight = 30 };
        AutomationProperties.SetName(button, name ?? text);
        button.Click += (_, _) => action();
        return button;
    }
}
