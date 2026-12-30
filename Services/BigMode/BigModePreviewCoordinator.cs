using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.BigMode;

// Each request has a unique identity, even when two sessions have the same
// generation, path and surface. Only this immutable object crosses threads.
internal sealed class PreviewStart(string path, int generation, int surface, int previous)
{
    internal string Path { get; } = path;
    internal int Generation { get; } = generation;
    internal int Surface { get; } = surface;
    internal int Previous { get; } = previous;
}

// Stop the obsolete slot first, then pause or resume the retained one.
internal readonly record struct PreviewChange(
    int? Stop = null, int? Pause = null, int? Resume = null, bool StopAll = false,
    PreviewStart? Start = null, bool RecreatePlayer = false, PreviewAudio? Audio = null);

internal readonly record struct PreviewAudio(int Surface, int? Silence = null)
{
    internal bool RecheckHandoff => Silence.HasValue;
}

internal readonly record struct PreviewTransition(int Previous, bool Fade);

internal readonly record struct PreviewDisplay(
    int Surface, string? Path, int Revision, bool Visible, bool Playing);

/// <summary>
/// One per BigMode session. The UI thread applies all events and executes
/// returned actions. Native callbacks only read the generation for diagnostics.
/// </summary>
internal sealed class BigModePreviewCoordinator
{
    private enum Phase { Idle, Rendering, Starting, AwaitingFrame, Failed, Fading, Presented }

    private enum PlayerState { Idle, Playing, Unavailable }

    private readonly PlayerState[] _players = new PlayerState[2];
    private int _generation;
    private Phase _phase;
    private bool _closed;
    private PreviewStart? _attempt;
    private int _surface = -1;
    private string? _presented;
    private int _revision;
    private bool _visible;

    internal int Generation => Volatile.Read(ref _generation);
    internal string? TargetPath { get; private set; }
    internal bool Scrolling { get; private set; }
    internal bool Paused { get; private set; }
    internal PreviewStart? Rendering => _phase == Phase.Rendering ? _attempt : null;
    internal PreviewStart? Starting => _phase is Phase.Starting or Phase.AwaitingFrame ? _attempt : null;
    internal PreviewDisplay Display => new(_surface, _presented, _revision, _visible, IsPlaying(0) || IsPlaying(1));
    internal bool IsPlaying(int index) => _players[index] == PlayerState.Playing;
    internal bool IsUnavailable(int index) => _players[index] == PlayerState.Unavailable;
    internal bool CanReuse(string? path) => _surface >= 0 && !string.IsNullOrWhiteSpace(path) &&
        FileSystemPathIdentity.Equals(_presented, path);

    // The overlay stays mounted through render, first-frame wait and the hide delay.
    // The UI executes the hide on the same coordinator that issued the stop.
    private bool _overlay;
    internal bool NeedsArtwork => !_closed &&
        ((_phase == Phase.Failed && !Display.Playing) || (IsUnavailable(0) && IsUnavailable(1)));
    internal bool OverlayVisible => _overlay && !NeedsArtwork;

    internal bool HideOverlay(int generation)
    {
        if (_closed || generation != Generation || _visible || !OverlayVisible) return false;
        _overlay = false;
        return true;
    }

    internal PreviewAudio? AudioFor(PreviewStart start)
    {
        if (!Owns(start) || !IsPlaying(start.Surface) ||
            _phase is not (Phase.AwaitingFrame or Phase.Fading or Phase.Presented))
            return null;

        // Transfer sound only once Play has succeeded. The outgoing player
        // can still supply frames until the visual transition completes.
        var previous = start.Previous;
        return new PreviewAudio(start.Surface,
            _phase == Phase.AwaitingFrame && previous >= 0 && IsPlaying(previous) ? previous : null);
    }

    internal int? RetryAudio(PreviewStart start, PreviewStart? waiting, bool expected) =>
        expected && ReferenceEquals(waiting, start) && _phase == Phase.AwaitingFrame && Owns(start) &&
        IsPlaying(start.Surface) ? start.Surface : null;

    internal void InvalidatePath() => TargetPath = null;

    internal PreviewChange Select(string? path)
    {
        if (_closed) return default;
        var change = Scrolling ? PauseForScroll(path) : default;
        if (FileSystemPathIdentity.Equals(TargetPath, path))
        {
            // A direct selection can return before the other path reaches Request.
            // Nothing was paused or started, only the previous frame was hidden.
            if (!Paused && CanReuse(path)) _visible = true;
            return change;
        }

        // A theme can return to the still presented clip without a direction release.
        if (!Scrolling && HasIncoming && CanReuse(path))
            return new(Stop: CancelIncoming(), Resume: _surface);

        _visible = false;
        return change with { StopAll = string.IsNullOrEmpty(path) };
    }

    internal PreviewChange BeginScroll(string? path)
    {
        if (_closed || Scrolling) return default;
        Scrolling = true;
        return PauseForScroll(path);
    }

    private bool HasIncoming => _attempt != null && _attempt.Surface != _surface &&
        _phase is Phase.Rendering or Phase.Starting or Phase.AwaitingFrame or Phase.Failed;

    private PreviewChange PauseForScroll(string? path)
    {
        if (Paused) return default;

        // The key press precedes the selection. Recheck the effective path on
        // each move, including the interval between Play and the first frame.
        if (!string.IsNullOrEmpty(path) && FileSystemPathIdentity.Equals(TargetPath, path) &&
            (Rendering != null || Starting != null || CanReuse(path)))
            return default;

        Paused = true;
        return new(Stop: HasIncoming ? CancelIncoming() : null, Pause: _surface >= 0 ? _surface : null);
    }

    private int CancelIncoming()
    {
        var index = _attempt!.Surface;
        // Forget the slot as well as the generation. The next direction press
        // must not issue a second stop for a player already retired here.
        InvalidateAttempt();
        TargetPath = _presented;
        return index;
    }

    internal int? EndScroll(string? path)
    {
        var resume = Scrolling && Paused && CanReuse(path);
        InterruptScroll();
        return resume ? _surface : null;
    }

    internal void InterruptScroll()
    {
        Scrolling = false;
        Paused = false;
    }

    internal PreviewChange ResumeCompleted(bool succeeded)
    {
        if (_closed) return default;
        Paused = false;
        _visible = succeeded && _surface >= 0 && IsPlaying(_surface);
        if (!_visible) return new(StopAll: true);

        // A cancelled start may already have silenced the retained clip.
        _overlay = true;
        return new(Audio: new PreviewAudio(_surface));
    }

    internal PreviewChange Request(string? path, bool allowed)
    {
        if (_closed) return default;
        if (!allowed || string.IsNullOrEmpty(path))
            return new(StopAll: true, RecreatePlayer: allowed);
        if (Scrolling || (FileSystemPathIdentity.Equals(TargetPath, path) && (Rendering != null || Display.Playing)))
            return default;

        var target = _surface == 0 ? 1 : 0;
        if (IsUnavailable(target)) target = 1 - target;
        if (IsUnavailable(target)) return default;

        // With only one usable surface, stop the presented clip before rendering
        // its replacement. There is no previous player to fade in this case.
        var replace = target == _surface;
        TargetPath = path;
        _overlay = true;
        _phase = Phase.Rendering;
        _attempt = new(path, Interlocked.Increment(ref _generation), target, replace ? -1 : _surface);
        return new(Stop: replace ? target : null, Start: _attempt);
    }

    internal bool AfterRender(PreviewStart start, bool allowed)
    {
        if (!Owns(start) || _phase != Phase.Rendering) return false;
        if (!allowed || !FileSystemPathIdentity.Equals(TargetPath, start.Path))
        {
            _phase = Phase.Failed;
            return false;
        }

        _phase = Phase.Starting;
        return true;
    }

    internal void StartCompleted(PreviewStart start, bool succeeded)
    {
        if (!Owns(start) || _phase != Phase.Starting) return;
        _phase = succeeded ? Phase.AwaitingFrame : Phase.Failed;
        if (succeeded) _players[start.Surface] = PlayerState.Playing;
    }

    internal PreviewTransition? FirstFrame(PreviewStart start, int surface, bool fade)
    {
        if (!Owns(start) || _phase != Phase.AwaitingFrame || surface != start.Surface || !IsPlaying(surface))
            return null;

        var previous = _surface;
        _surface = surface;
        _presented = start.Path;
        _visible = true;
        _overlay = true;
        _revision++;
        _phase = fade && previous >= 0 ? Phase.Fading : Phase.Presented;
        return new(previous, _phase == Phase.Fading);
    }

    internal int? FadeCompleted(PreviewStart start)
    {
        if (!Owns(start) || _phase != Phase.Fading || _surface != start.Surface) return null;
        _phase = Phase.Presented;
        return start.Previous;
    }

    internal int? FirstFrameTimeout(PreviewStart start)
    {
        // Retire only the old player. A slow first frame can still arrive.
        if (!Owns(start) || !HasIncoming || start.Previous < 0 || _surface != start.Previous) return null;
        return start.Previous;
    }

    internal void Stopped(int index)
    {
        if (IsPlaying(index)) _players[index] = PlayerState.Idle;
        ClearPresentation(index);
    }

    internal void StopFailed(int index)
    {
        // A reset or a new player cannot isolate this session's shared buffer
        // from the previous producer. Only a new session owns fresh surfaces.
        _players[index] = PlayerState.Unavailable;
        ClearPresentation(index);
        if (_attempt?.Surface != index) return;
        InvalidateAttempt();
        if (_surface < 0) _phase = Phase.Failed;
        TargetPath = _presented;
    }

    private void ClearPresentation(int index)
    {
        if (_surface != index) return;
        _surface = -1;
        _presented = null;
        _visible = false;
    }

    private bool Owns(PreviewStart start) =>
        !_closed && ReferenceEquals(_attempt, start) && start.Generation == Generation;

    private void InvalidateAttempt()
    {
        Interlocked.Increment(ref _generation);
        _attempt = null;
        _phase = Phase.Idle;
    }

    internal void Stop()
    {
        InvalidateAttempt();
        Paused = false;
        TargetPath = null;
        Stopped(0);
        Stopped(1);
    }

    internal void Close()
    {
        _closed = true;
        _overlay = false;
        InterruptScroll();
        Stop();
    }
}
