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
    private IReadOnlySet<GogOriginalKey>? _approvalOffer;
    private DownloadSettings? _pendingApprovalOffer;
    private bool _isApprovalMode;
    private OverviewFilter? _approvalFilter;
    private string _approvalMessage = string.Empty;
    private double _approvalProgress;
    private bool _savingApprovals;

    public IRelayCommand ManageOriginals { get; private set; } = null!;
    public IRelayCommand MarkEligibleOriginals { get; private set; } = null!;
    public IAsyncRelayCommand ApproveMarkedOriginals { get; private set; } = null!;
    public IAsyncRelayCommand ExcludeMarkedOriginals { get; private set; } = null!;
    public IAsyncRelayCommand RevokeMarkedOriginals { get; private set; } = null!;
    public IAsyncRelayCommand FinishOriginalApprovals { get; private set; } = null!;
    public IAsyncRelayCommand LoadOriginalVariants { get; private set; } = null!;

    public bool IsApprovalMode => _isApprovalMode;
    public bool IsApprovalOffer => _approvalOffer != null;
    public bool IsSavingApprovals { get => _savingApprovals; private set => SetProperty(ref _savingApprovals, value); }
    public string ApprovalMessage { get => _approvalMessage; private set => SetProperty(ref _approvalMessage, value); }
    public double ApprovalProgress { get => _approvalProgress; private set => SetProperty(ref _approvalProgress, value); }
    public string FinishApprovalLabel => IsApprovalOffer ? GogArchiveStrings.OriginalLater : GogArchiveStrings.OriginalDone;

    public IReadOnlyList<OverviewFilter> OriginalStatusOptions { get; } =
    [
        AllFilter("Original.AllStatuses", "All"),
        new("Open", GogArchiveStrings.OriginalOpen),
        new("Approved", GogArchiveStrings.Get("Original.Approved", "Approved")),
        new("Later", GogArchiveStrings.Get("Original.Later", "Deferred")),
        new("Excluded", GogArchiveStrings.Get("Original.Excluded", "Excluded")),
        new("Revoked", GogArchiveStrings.Get("Original.Revoked", "Revoked")),
        new("Protected", GogArchiveStrings.OriginalProtected)
    ];

    public OverviewFilter? OriginalStatusFilter
    {
        get => _approvalFilter;
        set { if (SetProperty(ref _approvalFilter, value)) FilterOverview(); }
    }

    public OriginalApprovalRow? SelectedOriginalApproval => SelectedOverviewGeneration?.Approval;
    internal IReadOnlyList<OriginalApprovalRow> FilteredOriginals { get; private set; } = [];
    public string ApprovalSelectionSummary => Format("Original.Marked", "{0} installer sets marked", FilteredOriginals.Count(row => row.Marked));
    public bool HasMatchingOriginals => FilteredOriginals.Count > 0;
    public bool CanApproveOriginal => SelectedOriginalApproval?.CanApprove == true;
    public bool CanRevokeOriginal => SelectedOriginalApproval?.CanRevoke == true;
    public bool CanCancelApprovals => ApproveOriginal.CanBeCanceled || RevokeOriginal.CanBeCanceled ||
        ApproveMarkedOriginals.CanBeCanceled || ExcludeMarkedOriginals.CanBeCanceled ||
        RevokeMarkedOriginals.CanBeCanceled || FinishOriginalApprovals.CanBeCanceled || LoadOriginalVariants.CanBeCanceled;

    private void ConfigureOriginalApprovals()
    {
        ManageOriginals = new RelayCommand(() => EnterOriginalApprovalMode(null), () => CanEditCleanup() && !IsApprovalMode);
        MarkEligibleOriginals = new RelayCommand(() =>
        {
            foreach (var row in FilteredOriginals) row.SetMark(row.CanApprove);
            RefreshOriginalApprovalCommands();
        }, () => CanEditCleanup() && IsApprovalMode && FilteredOriginals.Any(row => row.CanApprove));
        ApproveMarkedOriginals = new AsyncRelayCommand(ct => SaveMarkedOriginalsAsync(GogOriginalDecisionKind.Approved, ct),
            () => CanApplyMarkedOriginals(GogOriginalDecisionKind.Approved));
        ExcludeMarkedOriginals = new AsyncRelayCommand(ct => SaveMarkedOriginalsAsync(GogOriginalDecisionKind.Excluded, ct),
            () => CanApplyMarkedOriginals(GogOriginalDecisionKind.Excluded));
        RevokeMarkedOriginals = new AsyncRelayCommand(ct => SaveMarkedOriginalsAsync(GogOriginalDecisionKind.Revoked, ct),
            () => CanApplyMarkedOriginals(GogOriginalDecisionKind.Revoked));
        FinishOriginalApprovals = new AsyncRelayCommand(async ct => { await LeaveOriginalApprovalModeAsync(ct); },
            () => IsApprovalMode && !IsTargetLocked);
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

    private bool MatchesOriginalMode(OverviewGenerationRow row) => !IsApprovalMode ||
        row.Approval is { } approval && (OriginalStatusFilter?.Key == null || approval.StatusKey == OriginalStatusFilter.Key) &&
        (_approvalOffer == null || _approvalOffer.Contains(approval.Set.Key) &&
            approval.Set.Decision == null && !approval.Set.Protected);

    private bool EnterOriginalApprovalMode(IReadOnlySet<GogOriginalKey>? offered)
    {
        if (offered != null && offered.Count == 0) return false;
        _approvalOffer = offered;
        _isApprovalMode = true;
        ApprovalMessage = string.Empty;
        if (offered != null)
        {
            SelectedArchiveTab = 0;
            TitleSearch = string.Empty;
            StatusFilter = PlatformFilter = LanguageFilter = CleanupFilter = OriginalStatusFilter = null;
        }
        NotifyApprovalMode();
        return true;
    }

    internal void RequestOriginalApprovalOffer(DownloadSettings settings)
    {
        if (settings != ConfirmedSelectionFor(Root) || _disposed) return;
        _pendingApprovalOffer = settings;
        ArchiveMetadataChanged();
    }

    private void ShowPendingOriginalApprovalOffer(DownloadSettings? settings)
    {
        if (_pendingApprovalOffer is not { } pending) return;
        _pendingApprovalOffer = null;
        if (pending == settings && !IsApprovalMode)
            EnterOriginalApprovalMode(PendingOriginals());
    }

    private HashSet<GogOriginalKey> PendingOriginals(IReadOnlySet<GogOriginalKey>? scope = null) =>
        _originalApprovals.Values.Where(row => row.Set is { Decision: null, Protected: false } &&
            (scope == null || scope.Contains(row.Set.Key))).Select(row => row.Set.Key).ToHashSet();

    internal async Task<bool> LeaveOriginalApprovalModeAsync(CancellationToken ct)
    {
        if (_approvalOffer is { } offer)
        {
            var choices = PendingOriginals(offer).Select(key =>
                new GogOriginalSelection(_originalApprovals[key].Set, GogOriginalDecisionKind.Later)).ToArray();
            if (choices.Length != 0 && !await SaveOriginalSelectionsAsync(choices, confirm: false, ct)) return false;
        }
        ResetApprovalMode();
        foreach (var row in _originalApprovals.Values) row.SetMark(false);
        NotifyApprovalMode();
        return true;
    }

    private void ResetApprovalMode()
    {
        if (!IsApprovalMode) return;
        _approvalOffer = null;
        _isApprovalMode = false;
        _approvalFilter = null;
        ApprovalMessage = string.Empty;
        OnPropertyChanged(nameof(IsApprovalMode));
        OnPropertyChanged(nameof(IsApprovalOffer));
        OnPropertyChanged(nameof(FinishApprovalLabel));
        OnPropertyChanged(nameof(OriginalStatusFilter));
    }

    private void NotifyApprovalMode()
    {
        OnPropertyChanged(nameof(IsApprovalMode));
        OnPropertyChanged(nameof(IsApprovalOffer));
        OnPropertyChanged(nameof(FinishApprovalLabel));
        OnPropertyChanged(nameof(OriginalStatusFilter));
        FilterOverview();
    }

    private bool CanApplyMarkedOriginals(GogOriginalDecisionKind kind)
    {
        var marked = FilteredOriginals.Where(row => row.Marked).ToArray();
        return IsApprovalMode && CanEditCleanup() && marked.Length != 0 && marked.All(row => row.CanApply(kind));
    }

    private Task SaveMarkedOriginalsAsync(GogOriginalDecisionKind kind, CancellationToken ct) =>
        CanApplyMarkedOriginals(kind)
            ? SaveOriginalSelectionsAsync(FilteredOriginals.Where(row => row.Marked)
                .Select(row => new GogOriginalSelection(row.Set, kind, row.Choice?.Variant)).ToArray(), confirm: true, ct)
            : Task.CompletedTask;

    private Task SaveSelectedOriginalAsync(GogOriginalDecisionKind kind, CancellationToken ct) =>
        CanEditCleanup() && SelectedOriginalApproval is { } row && row.CanApply(kind)
            ? SaveOriginalSelectionsAsync([new(row.Set, kind, row.Choice?.Variant)], confirm: true, ct)
            : Task.CompletedTask;

    private async Task<bool> SaveOriginalSelectionsAsync(IReadOnlyList<GogOriginalSelection> choices, bool confirm, CancellationToken ct)
    {
        if (IsTargetLocked || ConfirmedSelectionFor(Root) is not { } settings) return false;
        IsPackageBusy = true;
        var refresh = false;
        try
        {
            var kind = choices[0].Kind;
            if (confirm && kind is GogOriginalDecisionKind.Approved or GogOriginalDecisionKind.Revoked)
            {
                var heading = kind == GogOriginalDecisionKind.Approved ? GogArchiveStrings.ConfirmOriginalApproval : GogArchiveStrings.ConfirmOriginalRevocation;
                var details = choices.Select(choice =>
                {
                    var set = choice.Set;
                    var row = _originalApprovals[set.Key];
                    var parts = set.Parts.IsEmpty ? [set.Key.Installer.FileName] : set.Parts.Select(part => part.Name);
                    var lines = new[] { set.Title, kind == GogOriginalDecisionKind.Approved ? row.ReplacementLabel : null }
                        .OfType<string>().Concat(parts.Select(name => Path.Combine(set.Key.Installer.Directory, name)));
                    return string.Join(Environment.NewLine, lines);
                });
                if (!await _confirm(heading + Environment.NewLine + Environment.NewLine +
                    string.Join(Environment.NewLine + Environment.NewLine, details))) return false;
            }
            if (_disposed || ct.IsCancellationRequested || settings != ConfirmedSelectionFor(Root)) return false;
            refresh = true;
            IsSavingApprovals = true;
            ApprovalMessage = Format("Original.Saving", "Saving decisions for {0} installer sets…", choices.Count);
            ApprovalProgress = 0;
            var total = choices.Where(x => x.Kind == GogOriginalDecisionKind.Approved && x.Set.Generation == null &&
                !(x.Set.Current && x.Set.Decision?.LocalParts.Length > 0)).Sum(x => x.Set.Parts.Sum(p => (decimal)p.Stamp.Size));
            var count = 0;
            long bytes = 0;
            var progress = new Progress<long>(n => { bytes = n; Report(); });
            var saved = new Progress<int>(n => { count = n; Report(); });
            await _manifestStore.SaveOriginalsAsync(settings, choices, progress, ct, saved);
            ApprovalProgress = 100;
            ApprovalMessage = GogArchiveStrings.OriginalSaved;
            return true;

            void Report()
            {
                if (!IsSavingApprovals || ct.IsCancellationRequested || count == choices.Count) return;
                ApprovalProgress = total > 0 ? (double)(100m * bytes / total) : 100d * count / choices.Count;
                ApprovalMessage = Format("Original.Progress", "{0} of {1} sets saved · {2} read", count, choices.Count,
                    GogInstallSpaceService.FormatByteSize(bytes));
            }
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
        return false;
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

    internal static bool IsOriginalReadError(Exception ex) => ex is IOException or InvalidDataException
        or UnauthorizedAccessException or System.Net.Http.HttpRequestException or ArgumentException;

    private void RefreshOriginalApprovalCommands()
    {
        ManageOriginals?.NotifyCanExecuteChanged();
        MarkEligibleOriginals?.NotifyCanExecuteChanged();
        ApproveMarkedOriginals?.NotifyCanExecuteChanged();
        ExcludeMarkedOriginals?.NotifyCanExecuteChanged();
        RevokeMarkedOriginals?.NotifyCanExecuteChanged();
        FinishOriginalApprovals?.NotifyCanExecuteChanged();
        LoadOriginalVariants?.NotifyCanExecuteChanged();
        ApproveOriginal?.NotifyCanExecuteChanged();
        RevokeOriginal?.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(SelectedOriginalApproval));
        OnPropertyChanged(nameof(CanApproveOriginal));
        OnPropertyChanged(nameof(CanRevokeOriginal));
        OnPropertyChanged(nameof(HasMatchingOriginals));
        OnPropertyChanged(nameof(ApprovalSelectionSummary));
    }

    public sealed record OriginalVariantChoice(string Label)
    {
        internal GogOriginalVariant Variant { get; init; } = null!;
        internal GogArchivePackageReceipt? Replacement { get; init; }
    }

    public sealed class OriginalApprovalRow : ViewModelBase
    {
        private readonly Action _changed;
        private bool _marked;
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
            _marked = same && previous!.Marked;
        }

        internal GogOriginalSet Set { get; }
        internal string StatusKey => Set.Protected || Set.Decision?.Kind == GogOriginalDecisionKind.Approved && !Set.Approved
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
        public bool CanMark => !Set.Protected || CanRevoke;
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

        public bool Marked { get => _marked; set { if (SetProperty(ref _marked, value)) _changed(); } }
        internal void SetMark(bool value) => SetProperty(ref _marked, value, nameof(Marked));

        internal bool CanApply(GogOriginalDecisionKind kind) => kind switch
        {
            GogOriginalDecisionKind.Approved => CanApprove,
            GogOriginalDecisionKind.Excluded => !Set.Protected && Set.Decision?.Kind != GogOriginalDecisionKind.Excluded,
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
