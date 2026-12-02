using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Retromind.Extensions;

public enum SceneMotionMode { Off, Reduced, Full }

/// <summary>Motion and timing for a single visual in a selection transition.</summary>
public sealed class SceneMotionLayer
{
    public Vector Distance { get; set; }
    public int DurationMs { get; set; } = 220;
    public int DelayMs { get; set; }
    public double StartScale { get; set; } = 1;
    public double StartOpacity { get; set; } = 1;
    public bool CoverViewport { get; set; }
    public bool SlideCrossfade { get; set; }
    public Easing Easing { get; set; } = new CubicEaseOut();
}

/// <summary>Opt-in selection transitions for runtime themes.</summary>
public sealed class SceneMotion : AvaloniaObject
{
    public static readonly AttachedProperty<SceneMotionMode> ModeProperty =
        AvaloniaProperty.RegisterAttached<SceneMotion, Control, SceneMotionMode>("Mode", inherits: true);
    public static readonly AttachedProperty<string?> ReadySourcesProperty =
        AvaloniaProperty.RegisterAttached<SceneMotion, Control, string?>("ReadySources");
    public static readonly AttachedProperty<SceneMotionLayer?> LayerProperty =
        AvaloniaProperty.RegisterAttached<SceneMotion, Control, SceneMotionLayer?>("Layer");
    public static readonly AttachedProperty<int> SelectionDurationMsProperty =
        AvaloniaProperty.RegisterAttached<SceneMotion, Control, int>("SelectionDurationMs");

    public static SceneMotionMode GetMode(Control control) => control.GetValue(ModeProperty);
    public static void SetMode(Control control, SceneMotionMode value) => control.SetValue(ModeProperty, value);
    public static string? GetReadySources(Control control) => control.GetValue(ReadySourcesProperty);
    public static void SetReadySources(Control control, string? value) => control.SetValue(ReadySourcesProperty, value);
    public static SceneMotionLayer? GetLayer(Control control) => control.GetValue(LayerProperty);
    public static void SetLayer(Control control, SceneMotionLayer? value) => control.SetValue(LayerProperty, value);
    public static int GetSelectionDurationMs(Control control) => control.GetValue(SelectionDurationMsProperty);
    public static void SetSelectionDurationMs(Control control, int value) => control.SetValue(SelectionDurationMsProperty, value);

    private static readonly ConditionalWeakTable<Control, SelectionTransition> SelectionTransitions = new();

    static SceneMotion()
    {
        SelectionDurationMsProperty.Changed.AddClassHandler<Control>((control, _) => UpdateSelection(control));
        ModeProperty.Changed.AddClassHandler<Control>((control, _) =>
        {
            if (GetSelectionDurationMs(control) > 0) UpdateSelection(control);
        });
    }

    private static void UpdateSelection(Control control)
    {
        var duration = Math.Clamp(GetSelectionDurationMs(control), 0, 1000);
        if (duration > 0 && GetMode(control) == SceneMotionMode.Full)
        {
            var state = SelectionTransitions.GetValue(control, static target => new SelectionTransition(target));
            state.SetDuration(duration);
        }
        else if (SelectionTransitions.TryGetValue(control, out var state))
        {
            state.Dispose();
            SelectionTransitions.Remove(control);
        }
    }

    private sealed class SelectionTransition : IDisposable
    {
        private readonly Control _target;
        private readonly Transitions? _original;
        private readonly TransformOperationsTransition _transition = new()
        {
            Property = Visual.RenderTransformProperty,
            Easing = new SineEaseOut()
        };
        private readonly Transitions _transitions = new();
        private int _generation;

        internal SelectionTransition(Control target)
        {
            _target = target;
            _original = target.Transitions;
            if (_original != null)
                foreach (var transition in _original) _transitions.Add(transition);
            _transitions.Add(_transition);
            target.DataContextChanged += OnRecycled;
        }

        internal void SetDuration(int milliseconds)
        {
            _transition.Duration = TimeSpan.FromMilliseconds(milliseconds);
            _target.SetCurrentValue(Animatable.TransitionsProperty, _transitions);
        }

        private void OnRecycled(object? sender, EventArgs args)
        {
            // A recycled tile must snap to its new entry before accepting another selection animation.
            _target.SetCurrentValue(Animatable.TransitionsProperty, _original);
            var generation = ++_generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _generation && _target.DataContext != null)
                    _target.SetCurrentValue(Animatable.TransitionsProperty, _transitions);
            }, DispatcherPriority.Render);
        }

        public void Dispose()
        {
            ++_generation;
            _target.DataContextChanged -= OnRecycled;
            _target.SetCurrentValue(Animatable.TransitionsProperty, _original);
        }
    }
}
