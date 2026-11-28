using System;
using System.Threading;
using LibVLCSharp.Shared;

namespace Retromind.Helpers.Video;

internal sealed class VlcPreviewPlayer(LibVLC libVlc) : MediaPlayer(libVlc)
{
    private VlcPlayerEventSubscription? _endReached;
    private VlcPlayerEventSubscription? _encounteredError;

    internal bool EventsDisabled { get; private set; }

    internal void AttachEvents(Action endReached, Action encounteredError)
    {
        _endReached = new VlcPlayerEventSubscription(endReached);
        _endReached.Attach(handler => EndReached += handler);

        _encounteredError = new VlcPlayerEventSubscription(encounteredError);
        _encounteredError.Attach(handler => EncounteredError += handler);
    }

    internal void DisableEvents()
    {
        EventsDisabled = true;
        _endReached?.Disable();
        _encounteredError?.Disable();
    }

    internal void DetachEvents(Action<string, Exception> report)
    {
        if (NativeReference == IntPtr.Zero)
            return;

        VlcPlayerCleanup.Try(() => _endReached?.Detach(handler => EndReached -= handler),
            "DetachEndReached", report);
        VlcPlayerCleanup.Try(() => _encounteredError?.Detach(handler => EncounteredError -= handler),
            "DetachEncounteredError", report);
    }
}

// Registration and retirement are serialized by the player owner. Native
// callbacks only read the target, and the existing VM guards cover a target
// already read by a callback when retirement begins.
internal sealed class VlcPlayerEventSubscription
{
    private readonly EventHandler<EventArgs> _handler;
    private Action? _callback;
    private bool _attached;

    internal VlcPlayerEventSubscription(Action callback)
    {
        _callback = callback;
        _handler = OnEvent;
    }

    internal void Attach(Action<EventHandler<EventArgs>> add)
    {
        add(_handler);
        _attached = true;
    }

    internal void Disable() => Interlocked.Exchange(ref _callback, null);

    internal void Detach(Action<EventHandler<EventArgs>> remove)
    {
        // A failed native remove cannot safely be retried. LibVLC expects
        // the exact listener to exist when detaching it.
        if (!_attached)
            return;
        _attached = false;
        remove(_handler);
    }

    private void OnEvent(object? sender, EventArgs args) => Volatile.Read(ref _callback)?.Invoke();
}
