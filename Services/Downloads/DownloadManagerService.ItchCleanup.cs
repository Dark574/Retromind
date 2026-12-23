using System;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Itch;

namespace Retromind.Services.Downloads;

public sealed partial class DownloadManagerService
{
    private bool _itchRetirementRequested;
    private bool _itchRetirementDeferred;
    private int _itchRetirementAttempts;
    private DateTimeOffset _itchRetirementRetryAt;
    internal event Action<string>? ItchArchiveRetired;

    private ItchDownloadPlan? CurrentItchCleanup(ItchDownloadPlan? plan)
    {
        if (plan?.Archive is not { Cleanup: { } authorization } order) return plan;
        return authorization.Consent == _settings.ConfirmedItchCleanupConsent && order.Target == ItchCleanupTarget(_settings)
            ? plan : plan with { Archive = order with { Cleanup = null } };
    }

    private static ItchArchiveTarget ItchCleanupTarget(DownloadSettings settings) => new(settings.EffectiveItchArchiveDirectory ?? "",
        settings.ItchArchiveIdentity ?? Guid.Empty, settings.ItchArchiveInode, settings.ItchArchiveFileSystem);

    internal void RequestItchArchiveCleanup()
    {
        lock (_gate)
        {
            ScheduleItchArchiveCleanup();
            Notify();
        }
    }

    internal Task FinishItchArchivePublicationAsync(Guid executingJob)
    {
        DownloadSettings settings;
        lock (_gate)
        {
            ScheduleItchArchiveCleanup();
            if (_settings.GameArchiveDisabled || _itchDataRoot == null || _active?.Id != executingJob || _active.Installing || _stopping || _persistenceFailed)
            {
                Notify();
                return Task.CompletedTask;
            }
            // The queue worker is awaiting this job. Process its durable
            // publication before the job opens the archive for extraction.
            _itchRetirementRequested = false;
            settings = _settings;
        }
        return Task.Run(() => ProcessItchArchiveRetirementAsync(settings));
    }

    private void ScheduleItchArchiveCleanup()
    {
        _itchRetirementRequested = !_settings.GameArchiveDisabled && _itchDataRoot != null && _settings.ItchArchiveIdentity != null;
        _itchRetirementRetryAt = default;
        _itchRetirementAttempts = 0;
    }

    internal bool IsItchCleanupCurrent(DownloadSettings requested, bool requireConsent)
    {
        lock (_gate)
            return !_settings.GameArchiveDisabled && _loaded && !_stopping && !_persistenceFailed && ItchCleanupTarget(requested) == ItchCleanupTarget(_settings) &&
                requested.GameArchivePosition == _settings.GameArchivePosition &&
                (!requireConsent || requested.ConfirmedItchCleanupConsent != null &&
                    requested.ItchCleanupApproval == _settings.ItchCleanupApproval && _settings.ConfirmedItchCleanupConsent != null);
    }

    private async Task ProcessItchArchiveRetirementAsync(DownloadSettings settings)
    {
        bool deferred;
        try
        {
            deferred = await new ItchArchiveStore(_itchDataRoot!).RunCleanupAsync(settings, this,
                product =>
                {
                    try { ItchArchiveRetired?.Invoke(product); }
                    catch { /* Presentation must not stop the queue. */ }
                }, ReportItchCleanupFailure).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ItchException or System.IO.IOException or UnauthorizedAccessException or
            System.IO.InvalidDataException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        {
            ReportItchCleanupFailure(ArchiveRemovalBlock.StorageFailure);
            deferred = true;
        }
        lock (_gate)
        {
            _itchRetirementDeferred = deferred;
            if (!_settings.GameArchiveDisabled && deferred && !_itchRetirementRequested && _itchRetirementAttempts < ArchiveLeaseRetries.Length)
            {
                _itchRetirementRequested = true;
                _itchRetirementRetryAt = _time.GetUtcNow() + ArchiveLeaseRetries[_itchRetirementAttempts++];
            }
        }
    }

    private void ReportItchCleanupFailure(ArchiveRemovalBlock failure)
    {
        try
        {
            _errors.Report(new ErrorReport("Downloads.ItchArchiveCleanupFailed", ErrorSeverity.Warning,
                nameof(DownloadManagerService), $"itch.io archive cleanup could not safely finish ({failure}). The archived download remains complete."));
        }
        catch { /* A diagnostic cannot change the completed download. */ }
    }
}
