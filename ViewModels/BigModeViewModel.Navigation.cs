using System;
using System.Threading;
using System.Threading.Tasks;
using LibVLCSharp.Shared;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.ViewModels;

public partial class BigModeViewModel
{
    private Task? _videoTeardown;
    internal Task VideoTeardown => _videoTeardown ?? Task.CompletedTask;
    internal bool VideoTeardownSucceeded { get; private set; }

    internal async Task DisposeAsync()
    {
        try
        {
            await UiThreadHelper.InvokeAsync(Dispose).ConfigureAwait(false);
        }
        finally
        {
            await VideoTeardown.ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(Dispose);
            return;
        }

        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        // Invalidate UI work before transferring native ownership to the worker.
        _isViewReady = false;
        _preview.Close();
        ExpectVideoStop(0);
        ExpectVideoStop(1);
        ExpectVideoStop(2);

        try
        {
            // Detach shared publishers before any cleanup that can raise property changes.
            if (_gamepadService != null)
            {
                _gamepadService.OnDirectionStateChanged -= OnGamepadDirectionStateChanged;
                _gamepadService.OnSelect -= OnGamepadSelect;
                _gamepadService.OnBack -= OnGamepadBack;
                _gamepadService.OnDetails -= OnGamepadDetails;
                _gamepadService.OnHome -= OnGamepadHome;
                _gamepadService.OnSystemMenu -= OnGamepadSystemMenu;
                _gamepadService.OnPageStateChanged -= OnGamepadPageStateChanged;
                _gamepadService.OnAlphabet -= OnGamepadAlphabet;
                _gamepadService.OnSearch -= OnGamepadSearch;
            }

            Cleanup(DisposeNavigation);
            if (_navigation != null)
                Cleanup(() => EndNavigationScroll(resumePreview: false));
            Cleanup(() => CloseSearch(resumePreview: false));
            Cleanup(() => CloseAlphabetNavigation(resumePreview: false));
            Cleanup(() => ClearNodeFallbackOverrides(Items));
            Cleanup(DisposeHome);
            Cleanup(DisposeRetroAchievementsProgress);
            Cleanup(DisposeGamepadRepeatTimer);
            Cleanup(StopAttractModeTimer);
            Cleanup(DisposePreviewDebounceTimer);
            Cleanup(DisposeActiveBezelDebounceTimer);
        }
        finally
        {
            StartVideoTeardown();
        }
    }

    private void Cleanup(Action release)
    {
        try { release(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            try
            {
                _errorService.Report(new ErrorReport("Desktop.CleanupFailed", ErrorSeverity.Warning,
                    nameof(BigModeViewModel), "BigMode session cleanup failed.", ex));
            }
            catch (Exception) { /* A diagnostic failure cannot interrupt rollback. */ }
        }
    }

    private void StartVideoTeardown()
    {
        if (_videoSurfaceA != null) _videoSurfaceA.FrameReady -= OnMainVideoFrameReadyA;
        if (_videoSurfaceB != null) _videoSurfaceB.FrameReady -= OnMainVideoFrameReadyB;

        var mainPlayerA = _mediaPlayerA;
        var mainPlayerB = _mediaPlayerB;
        var secondaryPlayer = _secondaryPlayer;
        var mainMediaA = TakePreviewMedia(0);
        var mainMediaB = TakePreviewMedia(1);
        var secondaryMedia = _secondaryBackgroundMedia;
        _mediaPlayerA = null;
        _mediaPlayerB = null;
        _secondaryPlayer = null;
        _secondaryBackgroundMedia = null;

        _videoTeardown = Task.Run(() =>
        {
            var succeeded = true;
            void RecordFailure() => succeeded = false;
            bool Release(int index, MediaPlayer? player, Media? media)
            {
                // In a partial construction there may not be a channel at this index yet.
                if (GetDiagnosticSurface(index) == null)
                    return true;
                try
                {
                    return ReleaseVideoPlayer(index, player, media, index == 2 ? "SecondaryOnDispose" : "PreviewOnDispose",
                        disposePlayer: true, cleanupFailed: RecordFailure);
                }
                catch (Exception ex)
                {
                    _ = ReportVideoIssueAsync("Video.ResourceCleanupFailed", "ReleasePlayer", index, ex);
                    return false;
                }
            }

            var secondaryStopped = Release(2, secondaryPlayer, secondaryMedia);
            var mainAStopped = !_retirementFailed[0] && Release(0, mainPlayerA, mainMediaA);
            var mainBStopped = !_retirementFailed[1] && Release(1, mainPlayerB, mainMediaB);

            // A player whose stop, detach and disposal all failed may still use the buffer.
            succeeded &= mainAStopped && (_videoSurfaceA?.TryDispose() ?? true);
            succeeded &= mainBStopped && (_videoSurfaceB?.TryDispose() ?? true);
            succeeded &= secondaryStopped && (_secondaryVideoSurface?.TryDispose() ?? true);

            succeeded &= DisposeVlcInstance(_libVlc, 0);
            succeeded &= DisposeVlcInstance(_secondaryLibVlc, 2);
            VideoTeardownSucceeded = succeeded;
        });
        Cleanup(() => MediaPlayer = null);
    }

    private bool DisposeVlcInstance(IDisposable? instance, int index)
    {
        try
        {
            instance?.Dispose();
            return true;
        }
        catch (Exception ex)
        {
            _ = ReportVideoIssueAsync("Video.ResourceCleanupFailed", "DisposeLibVlc", index, ex);
            return false;
        }
    }
}
