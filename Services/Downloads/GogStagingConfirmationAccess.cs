using System.Threading.Tasks;
using Retromind.Services.Stores.Gog;

namespace Retromind.Services.Downloads;

// The download manager holds its queue lock when accessing this state.
internal sealed class GogStagingConfirmationAccess
{
    private bool _retryActive;
    private TaskCompletionSource<GogQueuedStagingRelease?>? _backgroundConfirmation;

    internal bool TryBeginBackgroundConfirmation()
    {
        if (_retryActive || _backgroundConfirmation != null)
            return false;
        _backgroundConfirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        return true;
    }

    internal void EndBackgroundConfirmation(GogQueuedStagingRelease? confirmed)
    {
        var completed = _backgroundConfirmation!;
        _backgroundConfirmation = null;
        completed.SetResult(confirmed);
    }

    internal Task<GogQueuedStagingRelease?>? TryBeginRetry()
    {
        if (_retryActive)
            return null;
        _retryActive = true;
        return _backgroundConfirmation?.Task ?? Task.FromResult<GogQueuedStagingRelease?>(null);
    }

    internal void EndRetry() => _retryActive = false;
}
