using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private bool _packageBusy;
    private string _packageStatus = string.Empty;
    private IReadOnlyList<ReceiptRow> _receiptRows = [];
    private IReadOnlyList<RecoveryRow> _recoveryRows = [];
    private GogArchiveRecoveryPlan? _recoveryPlan;

    public IAsyncRelayCommand LoadReceipts { get; }
    public IAsyncRelayCommand FindRecovery { get; }
    public IAsyncRelayCommand RecoverSelected { get; }

    public bool IsPackageBusy
    {
        get => _packageBusy;
        private set
        {
            if (!SetProperty(ref _packageBusy, value))
                return;
            OnPropertyChanged(nameof(IsTargetLocked));
            Browse.NotifyCanExecuteChanged();
            RefreshAssignmentCommands();
        }
    }

    public string PackageStatus { get => _packageStatus; private set => SetProperty(ref _packageStatus, value); }

    public IReadOnlyList<ReceiptRow> ReceiptRows { get => _receiptRows; private set => SetProperty(ref _receiptRows, value); }

    public IReadOnlyList<RecoveryRow> RecoveryRows { get => _recoveryRows; private set => SetProperty(ref _recoveryRows, value); }

    private async Task LoadReceiptsAsync(CancellationToken ct)
    {
        if (IsPackageBusy || IsManifestBusy || ConfirmedSelectionFor(Root) is not { } settings ||
            _manifest is not { Status: GogArchiveManifestStatus.Ready } snapshot)
            return;
        IsPackageBusy = true;
        try { await RefreshReceiptsAsync(settings, snapshot, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { IsPackageBusy = false; }
    }

    private async Task RefreshReceiptsAsync(Models.DownloadSettings settings, GogArchiveManifestSnapshot snapshot,
        CancellationToken ct)
    {
        var index = await _manifestStore.ReadPackagesAsync(settings, snapshot, ct);
        if (_disposed)
            return;
        ShowReceipts(index.Receipts, index.Issues.Count);
    }

    private void ShowReceipts(IReadOnlyList<GogArchivePackageReceipt> receipts, int issues)
    {
        ReceiptRows = receipts.OrderBy(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal)
            .ThenByDescending(receipt => receipt.VerifiedUtc).Select(receipt => new ReceiptRow(receipt)).ToArray();
        PackageStatus = Format("ReceiptCount", "{0} recorded sets · {1} metadata problems", ReceiptRows.Count, issues);
    }

    private bool CanFindRecovery() => !IsTargetLocked && _manifest?.Status is
        GogArchiveManifestStatus.Missing or GogArchiveManifestStatus.Damaged or GogArchiveManifestStatus.Conflict or
        GogArchiveManifestStatus.Recoverable;

    private async Task FindRecoveryAsync(CancellationToken ct)
    {
        if (!CanFindRecovery() || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        IsPackageBusy = true;
        PackageStatus = GogArchiveStrings.Get("FindingRecovery", "Searching for package receipts…");
        try
        {
            var plan = await _manifestStore.PlanRecoveryAsync(settings, ct);
            if (_disposed)
                return;
            _recoveryPlan = plan;
            RecoveryRows = plan.Proposals.Select(proposal => new RecoveryRow(proposal)).ToArray();
            PackageStatus = Format("RecoveryCount",
                "{0} proposals · {1} metadata problems. Choose the folders to restore. Previously changed assignments may appear.",
                RecoveryRows.Count, plan.Issues.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            PackageStatus = GogArchiveStrings.Get("Cancelled", "Inventory cancelled.");
        }
        finally { IsPackageBusy = false; }
    }

    private Task RecoverSelectedAsync()
    {
        if (_recoveryPlan is not { } plan)
            return Task.CompletedTask;
        var chosen = RecoveryRows.Where(row => row.Chosen).Select(row => row.Proposal.Assignment).ToArray();
        if (chosen.Length == 0)
        {
            PackageStatus = GogArchiveStrings.Get("RecoveryChoose", "Choose the assignments to restore.");
            return Task.CompletedTask;
        }
        return WriteAsync((settings, _) => _manifestStore.RestoreFromPackagesAsync(settings, plan, chosen),
            Format("ConfirmReceiptRecovery",
                "Restore the {0} explicitly selected assignments? Manual assignments without receipts may be missing.", chosen.Length));
    }

    private void RefreshPackageCommands()
    {
        LoadReceipts.NotifyCanExecuteChanged();
        FindRecovery.NotifyCanExecuteChanged();
        RecoverSelected.NotifyCanExecuteChanged();
        CheckUpdates.NotifyCanExecuteChanged();
        CheckProductOffer.NotifyCanExecuteChanged();
        CheckIntegrity?.NotifyCanExecuteChanged();
        CheckInstallerIntegrity?.NotifyCanExecuteChanged();
        RequestArchiveIntegrity?.NotifyCanExecuteChanged();
        DownloadInstaller?.NotifyCanExecuteChanged();
        DownloadProductInstaller?.NotifyCanExecuteChanged();
        CompareProductInstallers?.NotifyCanExecuteChanged();
        RefreshImportCommands();
        RefreshArchiveDownloadCommands();
        RefreshCleanupCommands();
        TryRefreshConfiguredArchive();
        TryRefreshPublishedArchive();
    }

    private void CancelWork(GogArchiveVerificationCancellationReason reason)
    {
        _verificationCancellation?.Record(reason);
        LoadReceipts.Cancel();
        FindRecovery.Cancel();
        LoadAssignments.Cancel();
        CheckUpdates.Cancel();
        CheckProductOffer.Cancel();
        FindImportSuggestions.Cancel();
        ReviewOpenImports.Cancel();
        ContinueImportReview.Cancel();
        ResolveImportTitle.Cancel();
        ResolveImportDlcs.Cancel();
        SaveAndVerifyImport.Cancel();
        SaveImportAssignments.Cancel();
        IgnoreSelectedImports.Cancel();
        RestoreIgnoredImports.Cancel();
        ResumeImport.Cancel();
        CompareProductInstallers.Cancel();
        ChangeProductFolder.Cancel();
        OpenProductFolder.Cancel();
        CheckCleanup.Cancel();
        ApproveOriginal.Cancel();
        RevokeOriginal.Cancel();
        LoadOriginalVariants.Cancel();
        RetryCleanup.Cancel();
        RemoveReviewedInstaller.Cancel();
        CheckIntegrity.Cancel();
        CheckInstallerIntegrity.Cancel();
    }

    public sealed class ReceiptRow
    {
        internal ReceiptRow(GogArchivePackageReceipt receipt)
        {
            Title = string.Join(" · ", new[] { receipt.Assignment.ProductTitle ?? $"GOG {receipt.Assignment.ProductId}",
                receipt.Platform.ToString(), receipt.Language, receipt.VersionLabel }.Where(value => !string.IsNullOrWhiteSpace(value)));
            Details = receipt.SourceDirectory + " · " + receipt.GenerationId[..12] + " · " +
                GogArchiveStrings.Get("Management." + receipt.Management, receipt.Management.ToString());
        }

        public string Title { get; }
        public string Details { get; }
    }

    public sealed class RecoveryRow
    {
        internal RecoveryRow(GogArchiveRecoveryProposal proposal) => Proposal = proposal;

        internal GogArchiveRecoveryProposal Proposal { get; }
        public bool Chosen { get; set; }
        public string Label => (Proposal.Assignment.ProductTitle ?? $"GOG {Proposal.Assignment.ProductId}") + " · " +
            Proposal.Assignment.RelativePath + (Proposal.Conflicting ? " · " +
                GogArchiveStrings.Get("RecoveryConflict", "Conflicting proposal") : string.Empty);
    }
}
