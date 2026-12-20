using System;
using System.Collections.Generic;
using System.Globalization;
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
    private readonly Dictionary<GogOriginalKey, OriginalApprovalRow> _originalApprovals = [];
    private string _approvalMessage = string.Empty;
    public string ApprovalMessage { get => _approvalMessage; private set => SetProperty(ref _approvalMessage, value); }

    public OriginalApprovalRow? SelectedOriginalApproval => SelectedOverviewGeneration?.Approval;
    public bool CanRevokeOriginal => SelectedOriginalApproval is { } row &&
        (row.CanRevoke || row.Set.Decision == null && SelectedOverviewGeneration?.Receipt is
            { Origin: GogArchiveReceiptOrigin.Adopted, ImportCleanupConsent: not null });
    public bool CanCancelApprovals => RevokeOriginal.CanBeCanceled;

    private void RebuildOriginalApprovals(GogArchiveCleanupPreview? preview)
    {
        _originalApprovals.Clear();
        foreach (var set in preview?.OriginalSets ?? [])
        {
            if (preview!.RemovedOriginals.Contains(set.Key) ||
                (set.Generation ?? set.Decision?.Generation) is { } generation && preview.RemovedGenerations.Contains(generation))
                continue;
            _originalApprovals.Add(set.Key, new(set));
        }
    }

    private async Task RevokeSelectedOriginalAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || !CanRevokeOriginal || SelectedOriginalApproval is not { } row ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var set = row.Set;
        var parts = set.Parts.IsEmpty ? [set.Key.Installer.FileName] : set.Parts.Select(part => part.Name);
        var prompt = GogArchiveStrings.ConfirmOriginalRevocation + Environment.NewLine + Environment.NewLine +
            string.Join(Environment.NewLine, parts.Select(name => Path.Combine(set.Key.Installer.Directory, name)).Prepend(set.Title));
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            if (!await _confirm(prompt) || _disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;
            refresh = true;
            ApprovalMessage = GogArchiveStrings.OriginalSaving;
            await _manifestStore.SaveOriginalsAsync(settings, [new(set, GogOriginalDecisionKind.Revoked)], ct: ct);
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
        OnPropertyChanged(nameof(SelectedOriginalApproval));
        OnPropertyChanged(nameof(CanRevokeOriginal));
    }

    public sealed class OriginalApprovalRow
    {
        internal OriginalApprovalRow(GogOriginalSet set) => Set = set;

        internal GogOriginalSet Set { get; }
        internal bool CanRevoke => Set.Decision?.Kind == GogOriginalDecisionKind.Approved;

        internal string DecisionStatus => Set.ApprovalStatus switch
        {
            GogOriginalApprovalStatus.Missing => GogArchiveStrings.Get("Original.NoAuthority", "No deletion approval has been granted."),
            GogOriginalApprovalStatus.Valid => GogArchiveStrings.Get("Original.Approved", "Historical approval"),
            GogOriginalApprovalStatus.ReconfirmationRequired => GogArchiveStrings.OriginalReconfirmationRequired,
            GogOriginalApprovalStatus.NotApplicable => GogArchiveStrings.OriginalChanged,
            _ => GogArchiveStrings.Get("Original." + Set.ApprovalStatus, Set.ApprovalStatus.ToString())
        };

        public string Status => !Set.Protected ? DecisionStatus :
            string.Join(" · ", new[] { DecisionStatus, GogArchiveStrings.OriginalProtected }
                .Concat(DescribeProtection(Set.ProtectionReasons, Set.Key.Installer.FileName)));

        internal static string LanguageLabel(string language)
        {
            try { return CultureInfo.GetCultureInfo(language).DisplayName; }
            catch (CultureNotFoundException) { return language; }
        }
    }

    private static bool IsReceiptDifference(GogOriginalProtection kind) =>
        kind is GogOriginalProtection.ChangedFile or GogOriginalProtection.ChangedDirectory;

    private static IEnumerable<string> DescribeProtection(IEnumerable<GogOriginalProtectionReason> reasons, string primary)
    {
        foreach (var group in reasons.GroupBy(reason => reason.Kind).OrderByDescending(group => IsReceiptDifference(group.Key)))
        {
            var message = GogArchiveStrings.Get("Original.Protection." + group.Key, group.Key.ToString());
            if (group.Key is GogOriginalProtection.ChangedFile or GogOriginalProtection.IncompleteSet or GogOriginalProtection.UnsafeFile)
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
