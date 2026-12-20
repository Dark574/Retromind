using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private string _approvalMessage = string.Empty;
    public string ApprovalMessage { get => _approvalMessage; private set => SetProperty(ref _approvalMessage, value); }
    public bool CanRevokeOriginal => SelectedOverviewGeneration?.Receipt is { Origin: GogArchiveReceiptOrigin.Adopted, ImportCleanupConsent: not null } &&
        _cleanupPreview?.Suppressions is { } suppressions && !suppressions.Contains(new(
            SelectedOverviewGeneration.Receipt.Assignment.ProductId, new(SelectedOverviewGeneration.Source, SelectedOverviewGeneration.Name)));
    public bool CanCancelApprovals => RevokeOriginal.CanBeCanceled;

    private async Task RevokeSelectedOriginalAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || !CanRevokeOriginal || SelectedOverviewGeneration?.Receipt is not { } receipt ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var prompt = GogArchiveStrings.ConfirmOriginalRevocation + Environment.NewLine + string.Join(Environment.NewLine, receipt.Files.Select(p => Path.Combine(receipt.SourceDirectory, p.RelativePath)));
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            if (!await _confirm(prompt) || _disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;
            refresh = true;
            ApprovalMessage = GogArchiveStrings.OriginalSaving;
            await _manifestStore.SuppressAutomaticRemovalAsync(settings, receipt, ct);
            ApprovalMessage = GogArchiveStrings.OriginalSaved;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { ApprovalMessage = GogArchiveStrings.OriginalInterrupted; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            ApprovalMessage = GogArchiveStrings.OriginalError;
            if (GogArchivePublication.StorageFailure(ex) is { } storageFailure)
                ApprovalMessage += Environment.NewLine + GogArchiveVolume.Message(storageFailure);
        }
        finally
        {
            if (refresh && !_disposed && settings == ConfirmedSelectionFor(Root))
            {
                try { await ReadOverviewAsync(settings, Root, CancellationToken.None); }
                finally { IsPackageBusy = false; }
            }
            else IsPackageBusy = false;
        }
    }

    private void RefreshOriginalApprovalCommands()
    {
        RevokeOriginal?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanRevokeOriginal));
    }

    private static bool IsReceiptDifference(GogArchivePresenceIssueKind kind) =>
        kind is GogArchivePresenceIssueKind.ChangedFile or GogArchivePresenceIssueKind.ChangedDirectory;

    private static IEnumerable<string> DescribeProtection(IEnumerable<GogArchivePresenceIssue> reasons, string primary)
    {
        foreach (var group in reasons.GroupBy(reason => reason.Kind).OrderByDescending(group => IsReceiptDifference(group.Key)))
        {
            var message = GogArchiveStrings.Get("Original.Protection." + group.Key, group.Key.ToString());
            if (group.Key is GogArchivePresenceIssueKind.ChangedFile or GogArchivePresenceIssueKind.IncompleteSet or GogArchivePresenceIssueKind.UnsafeFile)
            {
                var parts = group.Select(reason => reason.File).OfType<string>()
                    .Where(file => file != primary).Distinct(StringComparer.Ordinal).ToArray();
                if (parts.Length != 0)
                    message += " · " + string.Join(", ", parts);
            }
            yield return message;
        }
    }
}
