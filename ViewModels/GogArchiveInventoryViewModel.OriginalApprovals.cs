using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly Dictionary<GogOriginalKey, OriginalApprovalRow> _originalApprovals = [];
    private readonly Dictionary<string, IReadOnlyList<GogOriginalVariant>> _loadedOriginalVariants = new(StringComparer.Ordinal);
    private string _approvalMessage = string.Empty;
    private double _approvalProgress;
    private bool _savingApprovals;

    public IAsyncRelayCommand LoadOriginalVariants { get; private set; } = null!;

    public bool IsSavingApprovals { get => _savingApprovals; private set => SetProperty(ref _savingApprovals, value); }
    public string ApprovalMessage { get => _approvalMessage; private set => SetProperty(ref _approvalMessage, value); }
    public double ApprovalProgress { get => _approvalProgress; private set => SetProperty(ref _approvalProgress, value); }

    public OriginalApprovalRow? SelectedOriginalApproval => SelectedOverviewGeneration?.Approval;
    public bool CanApproveOriginal => SelectedOriginalApproval?.CanApprove == true;
    public bool CanRevokeOriginal => SelectedOriginalApproval?.CanRevoke == true;
    public bool CanCancelApprovals => ApproveOriginal.CanBeCanceled || RevokeOriginal.CanBeCanceled || LoadOriginalVariants.CanBeCanceled;

    private void ConfigureOriginalApprovals()
    {
        LoadOriginalVariants = new AsyncRelayCommand(LoadOriginalVariantsAsync, () => CanEditCleanup() &&
            SelectedOriginalApproval is { Set.Protected: false, Set.ProvenVariant: null, Choices.Count: 0 });
    }

    private void RebuildOriginalApprovals(GogArchiveCleanupPreview? preview)
    {
        var previous = new Dictionary<GogOriginalKey, OriginalApprovalRow>(_originalApprovals);
        _originalApprovals.Clear();
        var replacements = (preview?.VerifiedReplacementOptions ?? []).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        foreach (var set in preview?.OriginalSets ?? [])
        {
            if (preview!.RemovedOriginals.Contains(set.Key) ||
                (set.Generation ?? set.Decision?.Generation) is { } generation && preview.RemovedGenerations.Contains(generation))
                continue;
            previous.TryGetValue(set.Key, out var old);
            _originalApprovals.Add(set.Key, new(set, replacements[set.Key.ProductId],
                _loadedOriginalVariants.GetValueOrDefault(set.Key.ProductId) ?? [], old, RefreshOriginalApprovalCommands));
        }
    }

    private async Task SaveSelectedOriginalAsync(GogOriginalDecisionKind kind, CancellationToken ct)
    {
        if (!CanEditCleanup() || SelectedOriginalApproval is not { } row || !row.CanApply(kind) ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        var set = row.Set;
        var approve = kind == GogOriginalDecisionKind.Approved;
        var selection = new GogOriginalSelection(set, kind, row.Choice?.Variant);
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            var heading = approve ? GogArchiveStrings.ConfirmOriginalApproval : GogArchiveStrings.ConfirmOriginalRevocation;
            var parts = set.Parts.IsEmpty ? [set.Key.Installer.FileName] : set.Parts.Select(part => part.Name);
            var lines = new[] { set.Title, approve ? row.ReplacementLabel : null }.OfType<string>()
                .Concat(parts.Select(name => Path.Combine(set.Key.Installer.Directory, name)));
            if (!await _confirm(heading + Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, lines)) ||
                _disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;

            refresh = true;
            IsSavingApprovals = true;
            ApprovalMessage = GogArchiveStrings.OriginalSaving;
            ApprovalProgress = 0;
            var total = approve && set.Generation == null && !(set.Current && set.Decision?.LocalParts.Length > 0)
                ? set.Parts.Sum(part => (decimal)part.Stamp.Size) : 0;
            var progress = new Progress<long>(bytes =>
            {
                if (!IsSavingApprovals || ct.IsCancellationRequested) return;
                if (total > 0) ApprovalProgress = (double)(100m * bytes / total);
                ApprovalMessage = Format("Original.Progress", "{0} read for verification", GogInstallSpaceService.FormatByteSize(bytes));
            });
            await _manifestStore.SaveOriginalsAsync(settings, [selection], progress, ct);
            ApprovalProgress = 100;
            ApprovalMessage = GogArchiveStrings.OriginalSaved;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        { ApprovalMessage = GogArchiveStrings.OriginalInterrupted; }
        catch (Exception ex) when (IsOriginalReadError(ex))
        { ApprovalMessage = GogArchiveStrings.OriginalError; }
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

    private async Task LoadOriginalVariantsAsync(CancellationToken ct)
    {
        if (!CanEditCleanup() || SelectedOriginalApproval is not { } row ||
            ConfirmedSelectionFor(Root) is not { } settings) return;
        IsPackageBusy = true;
        try
        {
            var product = row.Set.Key.ProductId;
            var choices = await _inventory.ReadOriginalVariantsAsync(product, ct);
            if (_disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return;
            _loadedOriginalVariants[product] = choices;
            RebuildOverview();
            ApprovalMessage = choices.Any(variant => variant.Platform == row.Set.Platform) ? string.Empty : GogArchiveStrings.OriginalNoVariants;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (IsOriginalReadError(ex)) { ApprovalMessage = GogArchiveStrings.OriginalError; }
        finally { IsPackageBusy = false; }
    }

    private static bool IsOriginalReadError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or System.Net.Http.HttpRequestException or ArgumentException;

    private void RefreshOriginalApprovalCommands()
    {
        LoadOriginalVariants?.NotifyCanExecuteChanged();
        ApproveOriginal?.NotifyCanExecuteChanged();
        RevokeOriginal?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedOriginalApproval));
        OnPropertyChanged(nameof(CanApproveOriginal));
        OnPropertyChanged(nameof(CanRevokeOriginal));
    }

    public sealed record OriginalVariantChoice(string Label)
    {
        internal GogOriginalVariant Variant { get; init; } = null!;
        internal GogArchivePackageReceipt? Replacement { get; init; }
    }

    public sealed class OriginalApprovalRow : ViewModelBase
    {
        private readonly Action _changed;
        private OriginalVariantChoice? _choice;

        internal OriginalApprovalRow(GogOriginalSet set, IEnumerable<GogArchivePackageReceipt> replacements,
            IEnumerable<GogOriginalVariant> loaded, OriginalApprovalRow? previous, Action changed)
        {
            Set = set;
            _changed = changed;
            var originalParts = set.Parts.Where(part => part.Sha256 != null)
                .Select(part => (part.Stamp.Size, Hash: part.Sha256!.ToUpperInvariant())).Order().ToArray();
            var verified = replacements.Where(receipt => receipt.GenerationId != set.Generation &&
                (originalParts.Length != set.Parts.Length ||
                 !receipt.Files.Select(part => (part.Size, Hash: part.Sha256.ToUpperInvariant())).Order().SequenceEqual(originalParts)))
                .ToLookup(receipt =>
                new GogOriginalVariant(receipt.Platform, receipt.Language!, receipt.GroupId!));
            var variants = set.ProvenVariant is { } proven ? [proven] :
                set.Variants.Concat(loaded).Concat(verified.Select(group => group.Key))
                    .Append(set.Current ? set.Decision?.Variant : null).OfType<GogOriginalVariant>()
                    .Where(variant => variant.Platform == set.Platform && variant.IsValid).Distinct()
                    .OrderBy(variant => variant.Language, StringComparer.Ordinal)
                    .ThenBy(variant => variant.Group, StringComparer.Ordinal).ToArray();
            Choices = variants.GroupBy(variant => LanguageLabel(variant.Language), StringComparer.CurrentCulture)
                .SelectMany(group => group.Select((variant, index) =>
                {
                    var label = $"{variant.Platform} · {group.Key}";
                    if (group.Count() > 1) label += " · " + Format("Original.Group", "Group {0}", index + 1);
                    var replacement = verified[variant].Take(2).ToArray() is [var receipt] ? receipt : null;
                    return new OriginalVariantChoice(label) { Variant = variant, Replacement = replacement };
                })).ToArray();

            var same = previous != null && previous.Set.Fingerprint == set.Fingerprint &&
                       previous.Set.Decision?.Revision == set.Decision?.Revision;
            var selected = same && previous!.Choices.Select(choice => choice.Variant).SequenceEqual(Choices.Select(choice => choice.Variant))
                ? previous.Choice?.Variant : set.Current ? set.Decision?.Variant : null;
            _choice = Choices.FirstOrDefault(choice => choice.Variant == selected) ??
                      (Choices is [var only] ? only : null);
        }

        internal GogOriginalSet Set { get; }
        private string StatusKey => Set.Protected || Set.Decision?.Kind == GogOriginalDecisionKind.Approved && !Set.Approved
            ? "Protected" : Set.Decision?.Kind.ToString() ?? "Open";

        public string Status
        {
            get
            {
                if (Set.Protection is { } reason)
                    return GogArchiveStrings.OriginalProtected + " · " +
                        GogArchiveStrings.Get("Original.Protection." + reason.Kind, reason.Kind.ToString()) +
                        (reason.File == null ? string.Empty : " · " + reason.File);
                return StatusKey == "Protected" ? GogArchiveStrings.OriginalChanged : GogArchiveStrings.Get("Original." + StatusKey, StatusKey);
            }
        }

        public IReadOnlyList<OriginalVariantChoice> Choices { get; }
        public bool ChooseVariant => Set is { Protected: false, ProvenVariant: null, Approved: false } && Choices.Count > 1;
        public bool NeedsVariants => Set is { Protected: false, ProvenVariant: null, Approved: false } && Choices.Count == 0;
        internal bool CanApprove => !Set.Protected && !Set.Approved && Choice != null;
        internal bool CanRevoke => Set.Decision?.Kind == GogOriginalDecisionKind.Approved;
        public string ReplacementLabel => Choice is { } choice
            ? choice.Replacement is { } receipt ? OverviewGenerationRow.GetDisplayVersion(receipt) + " · " + choice.Label : choice.Label
            : ChooseVariant ? GogArchiveStrings.OriginalChoose : string.Empty;
        public bool HasVerifiedReplacement => Choice?.Replacement != null;
        public bool CanShowReplacement => !Set.Protected && (Choice != null || ChooseVariant || NeedsVariants);
        public string ReplacementEvidence => Set.ProvenVariant != null ? GogArchiveStrings.OriginalProvenVariant :
            GogArchiveStrings.OriginalVariantUnproven;

        public OriginalVariantChoice? Choice
        {
            get => _choice;
            set
            {
                // A ComboBox can clear selection when it detaches from a previously selected installer.
                if (value == null || !Choices.Contains(value) || !SetProperty(ref _choice, value)) return;
                OnPropertyChanged(nameof(ReplacementLabel));
                OnPropertyChanged(nameof(HasVerifiedReplacement));
                _changed();
            }
        }

        internal bool CanApply(GogOriginalDecisionKind kind) => kind switch
        {
            GogOriginalDecisionKind.Approved => CanApprove,
            GogOriginalDecisionKind.Revoked => CanRevoke,
            _ => false
        };

        private static string LanguageLabel(string language)
        {
            try { return CultureInfo.GetCultureInfo(language).DisplayName; }
            catch (CultureNotFoundException) { return GogArchiveStrings.Get("OverviewUnknown", "Unknown"); }
        }
    }
}
