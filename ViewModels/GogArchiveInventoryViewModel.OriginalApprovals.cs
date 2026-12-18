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
    private double _approvalProgress;
    private bool _savingApprovals;

    public IAsyncRelayCommand ApproveOriginalFamily { get; private set; } = null!;

    public bool IsSavingApprovals { get => _savingApprovals; private set => SetProperty(ref _savingApprovals, value); }
    public string ApprovalMessage { get => _approvalMessage; private set => SetProperty(ref _approvalMessage, value); }
    public double ApprovalProgress { get => _approvalProgress; private set => SetProperty(ref _approvalProgress, value); }

    public OriginalApprovalRow? SelectedOriginalApproval => SelectedOverviewGeneration?.Approval;
    public bool CanApproveOriginal => SelectedOriginalApproval?.CanApprove == true;
    public string ApproveOriginalLabel => SelectedOriginalApproval?.Set.ApprovalStatus == GogOriginalApprovalStatus.ReconfirmationRequired
        ? GogArchiveStrings.OriginalReconfirm : GogArchiveStrings.ApproveAutomaticRemoval;
    public bool CanRevokeOriginal => SelectedOriginalApproval?.CanRevoke == true;
    public bool CanApproveOriginalFamily => SelectedFamilyOriginal is { } original &&
        RelatedDlcOriginals(original).Any(dlc => FamilySkipReason(dlc, original.Restriction) == null);
    public bool CanCancelApprovals => ApproveOriginal.CanBeCanceled || RevokeOriginal.CanBeCanceled || ApproveOriginalFamily.CanBeCanceled;

    private OriginalApprovalRow? SelectedFamilyOriginal =>
        SelectedOriginalApproval is { Set.BaseProductId: null, Set.Protected: false } row &&
        (row.Set.Approved || FamilySkipReason(row, row.Restriction) == null) ? row : null;

    private IEnumerable<OriginalApprovalRow> RelatedDlcOriginals(OriginalApprovalRow original) =>
        _overviewProducts.Where(product => product.Registered && product.FamilyId == original.Set.Key.ProductId &&
            product.Id != original.Set.Key.ProductId)
            .SelectMany(product => product.InstallerSets.Select(installer => installer.Approval))
            .OfType<OriginalApprovalRow>();

    private static string? FamilySkipReason(OriginalApprovalRow row, GogOriginalVariant main)
    {
        if (row.Set.Protected || row.Set.Decision?.Kind is GogOriginalDecisionKind.Approved or
            GogOriginalDecisionKind.Excluded or GogOriginalDecisionKind.Revoked)
            return row.Status;
        if (!row.Restriction.IsCompatibleWith(main))
            return GogArchiveStrings.OriginalDifferentVariant;
        return null;
    }

    private void RebuildOriginalApprovals(GogArchiveCleanupPreview? preview)
    {
        _originalApprovals.Clear();
        var replacements = (preview?.VerifiedReplacementOptions ?? []).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        foreach (var set in preview?.OriginalSets ?? [])
        {
            if (preview!.RemovedOriginals.Contains(set.Key) ||
                (set.Generation ?? set.Decision?.Generation) is { } generation && preview.RemovedGenerations.Contains(generation))
                continue;
            _originalApprovals.Add(set.Key, new(set, replacements[set.Key.ProductId]));
        }
    }

    private Task SaveSelectedOriginalAsync(GogOriginalDecisionKind kind, CancellationToken ct)
    {
        if (!CanEditCleanup() || SelectedOriginalApproval is not { } row) return Task.CompletedTask;
        var approve = kind == GogOriginalDecisionKind.Approved;
        if (approve ? !row.CanApprove : !row.CanRevoke) return Task.CompletedTask;
        var heading = approve ? row.Set.ApprovalStatus == GogOriginalApprovalStatus.ReconfirmationRequired
            ? GogArchiveStrings.OriginalReconfirmationRequired + Environment.NewLine + GogArchiveStrings.ConfirmOriginalApproval
            : GogArchiveStrings.ConfirmOriginalApproval : GogArchiveStrings.ConfirmOriginalRevocation;
        var prompt = heading + Environment.NewLine + Environment.NewLine + ApprovalFileList(row, approve);
        return SaveOriginalDecisionsAsync([new(row.Set, kind, approve ? row.Restriction : null)], prompt,
            GogArchiveStrings.OriginalSaved, string.Empty, ct);
    }

    private Task ApproveFamilyAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || SelectedFamilyOriginal is not { } original) return Task.CompletedTask;
        var dlcs = RelatedDlcOriginals(original).Select(row => (Row: row, Reason: FamilySkipReason(row, original.Restriction))).ToArray();
        if (!dlcs.Any(dlc => dlc.Reason == null)) return Task.CompletedTask;
        var eligible = dlcs.Where(dlc => dlc.Reason == null).Select(dlc => dlc.Row);
        if (!original.Set.Approved)
            eligible = eligible.Prepend(original);
        var rows = eligible.ToArray();
        var size = rows.Sum(row => row.Set.Parts.Sum(part => (decimal)part.Stamp.Size));
        var heading = Format("Original.ConfirmFamily", "{0} installer sets · {1}",
            rows.Length, FormatInstallerSize(size, includeExactBytes: false));
        var prompt = heading + Environment.NewLine + GogArchiveStrings.ConfirmOriginalApproval + Environment.NewLine + Environment.NewLine +
                     string.Join(Environment.NewLine + Environment.NewLine, rows.Select(row => ApprovalFileList(row, includeVariant: true)));
        var skipped = dlcs.Where(dlc => dlc.Reason != null)
            .Select(dlc => $"{dlc.Row.Set.Key.Installer.FileName} · {dlc.Reason}").ToList();
        if (original.Set.Approved)
            skipped.Insert(0, $"{original.Set.Key.Installer.FileName} · {original.Status}");
        var details = skipped.Count == 0 ? string.Empty : Environment.NewLine +
            Format("Original.FamilySkipped", "{0} installer sets skipped", skipped.Count) + Environment.NewLine +
            string.Join(Environment.NewLine, skipped);
        var choices = rows.Select(row => new GogOriginalSelection(row.Set, GogOriginalDecisionKind.Approved, row.Restriction)).ToArray();
        return SaveOriginalDecisionsAsync(choices, prompt, Format("Original.FamilySaved", "{0} installer sets approved.", rows.Length), details, ct);
    }

    private static string ApprovalFileList(OriginalApprovalRow row, bool includeVariant)
    {
        var set = row.Set;
        var parts = set.Parts.IsEmpty ? [set.Key.Installer.FileName] : set.Parts.Select(part => part.Name);
        var heading = includeVariant ? $"{set.Title} · {row.RestrictionLabel}" : set.Title;
        return string.Join(Environment.NewLine, parts.Select(name => Path.Combine(set.Key.Installer.Directory, name)).Prepend(heading));
    }

    private async Task SaveOriginalDecisionsAsync(IReadOnlyList<GogOriginalSelection> choices, string prompt, string success,
        string skipped, CancellationToken ct)
    {
        if (!CanEditCleanup() || ConfirmedSelectionFor(Root) is not { } settings) return;
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            if (!await _confirm(prompt) || _disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;

            refresh = true;
            IsSavingApprovals = true;
            ApprovalMessage = choices.Count == 1 ? GogArchiveStrings.OriginalSaving : GogArchiveStrings.OriginalFamilySaving;
            ApprovalProgress = 0;
            var total = choices.Where(choice => choice.Kind == GogOriginalDecisionKind.Approved && choice.Set.Generation == null &&
                    !(choice.Set.Current && choice.Set.Decision is { HasRecordedModes: true, LocalParts.Length: > 0 }))
                .Sum(choice => choice.Set.Parts.Sum(part => (decimal)part.Stamp.Size));
            var progress = new Progress<long>(bytes =>
            {
                if (!IsSavingApprovals || ct.IsCancellationRequested) return;
                if (total > 0) ApprovalProgress = (double)(100m * bytes / total);
                ApprovalMessage = Format("Original.Progress", "{0} read for verification", GogInstallSpaceService.FormatByteSize(bytes));
            });
            await _manifestStore.SaveOriginalsAsync(settings, choices, progress, ct);
            ApprovalProgress = 100;
            ApprovalMessage = success + skipped;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { ApprovalMessage = GogArchiveStrings.OriginalInterrupted + skipped; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            ApprovalMessage = GogArchiveStrings.OriginalError + skipped;
            if (GogArchivePublication.StorageFailure(ex) is { } storageFailure)
                ApprovalMessage += Environment.NewLine + GogArchiveVolume.Message(storageFailure);
        }
        finally
        {
            IsSavingApprovals = false;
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
        ApproveOriginal?.NotifyCanExecuteChanged();
        RevokeOriginal?.NotifyCanExecuteChanged();
        ApproveOriginalFamily?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedOriginalApproval));
        OnPropertyChanged(nameof(CanApproveOriginal));
        OnPropertyChanged(nameof(ApproveOriginalLabel));
        OnPropertyChanged(nameof(CanRevokeOriginal));
        OnPropertyChanged(nameof(CanApproveOriginalFamily));
    }

    public sealed class OriginalApprovalRow
    {
        internal OriginalApprovalRow(GogOriginalSet set, IEnumerable<GogArchivePackageReceipt> replacements)
        {
            Set = set;
            var established = set.ApprovalVariant;
            Restriction = set.Decision is { Kind: GogOriginalDecisionKind.Approved, Variant: { } prior } &&
                prior.IsCompatibleWith(established)
                ? new(established.Platform, established.Language ?? prior.Language, established.Group ?? prior.Group) : established;
            var originalParts = set.Generation == null && set.Approved ? set.Decision!.Parts : set.Parts;
            var hashes = originalParts.Where(part => part.Sha256 != null)
                .Select(part => (part.Stamp.Size, Hash: part.Sha256!.ToUpperInvariant())).Order().ToArray();
            var verified = replacements.Where(receipt => receipt.GenerationId != set.Generation &&
                Restriction.Allows(new(receipt.Platform, receipt.Language, receipt.GroupId)) &&
                (hashes.Length != set.Parts.Length ||
                 !receipt.Files.Select(part => (part.Size, Hash: part.Sha256.ToUpperInvariant())).Order().SequenceEqual(hashes)))
                .Take(2).ToArray();
            Replacement = verified is [var match] ? match : null;
        }

        internal GogOriginalSet Set { get; }
        internal GogOriginalVariant Restriction { get; }
        internal GogArchivePackageReceipt? Replacement { get; }
        internal bool CanApprove => !Set.Protected && !Set.Approved;
        internal bool CanRevoke => Set.Decision?.Kind == GogOriginalDecisionKind.Approved;

        internal string DecisionStatus => Set.ApprovalStatus switch
        {
            GogOriginalApprovalStatus.Missing => GogArchiveStrings.Get("Original.NoAuthority", "No deletion approval has been granted."),
            GogOriginalApprovalStatus.Valid => GogArchiveStrings.Get("Original.Approved", "Approved"),
            GogOriginalApprovalStatus.ReconfirmationRequired => GogArchiveStrings.OriginalReconfirmationRequired,
            GogOriginalApprovalStatus.NotApplicable => GogArchiveStrings.OriginalChanged,
            _ => GogArchiveStrings.Get("Original." + Set.ApprovalStatus, Set.ApprovalStatus.ToString())
        };

        public string Status => !Set.Protected ? DecisionStatus :
            string.Join(" · ", new[] { DecisionStatus, GogArchiveStrings.OriginalProtected }
                .Concat(DescribeProtection(Set.ProtectionReasons, Set.Key.Installer.FileName)));

        public bool HasVerifiedReplacement => Replacement != null;
        public bool CanShowReplacement => !Set.Protected;
        public string RestrictionLabel => string.Join(" · ", Restriction.Platform.ToString(),
            Restriction.Language is { } language ? LanguageLabel(language) : GogArchiveStrings.OriginalAnyLanguage,
            Restriction.Group == null ? GogArchiveStrings.OriginalAnyGroup : GogArchiveStrings.OriginalFixedGroup);
        public string ReplacementLabel => Replacement is { } receipt
            ? $"{OverviewGenerationRow.GetDisplayVersion(receipt)} · {receipt.Platform} · {LanguageLabel(receipt.Language!)}"
            : string.Empty;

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
