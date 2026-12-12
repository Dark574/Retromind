using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed class GogOriginalApprovalsViewModel : ViewModelBase
{
    private readonly GogArchiveManifestStore _store;
    private readonly DownloadSettings _settings;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<GogOriginalVariant>>> _loadVariants;
    private readonly IReadOnlySet<GogOriginalKey>? _scope;
    private readonly Dictionary<string, IReadOnlyList<GogOriginalVariant>> _variants = [];
    private CancellationTokenSource? _operation;
    private string _message = "";
    private double _progress;
    private bool _markingRows;
    private Row? _selected;
    private string _search = string.Empty;
    private StatusOption _statusFilter;

    internal GogOriginalApprovalsViewModel(GogArchiveManifestStore store, DownloadSettings settings,
        IReadOnlySet<GogOriginalKey>? scope, bool offer, Func<string, CancellationToken, Task<IReadOnlyList<GogOriginalVariant>>> loadVariants)
    {
        _store = store;
        _settings = settings;
        _scope = scope;
        IsOffer = offer;
        _loadVariants = loadVariants;
        _statusFilter = StatusOptions[0];
        SelectAll = new RelayCommand(() => MarkAll(withVariant: false));
        SelectWithVariant = new RelayCommand(() => MarkAll(withVariant: true));
        Approve = new AsyncRelayCommand(() => ApplyAsync(GogOriginalDecisionKind.Approved),
            () => MarkedFor(r => r.CanApprove));
        Exclude = new AsyncRelayCommand(() => ApplyAsync(GogOriginalDecisionKind.Excluded), () => MarkedFor(r => !r.Set.Protected));
        Revoke = new AsyncRelayCommand(() => ApplyAsync(GogOriginalDecisionKind.Revoked),
            () => MarkedFor(r => r.Set.Decision?.Kind == GogOriginalDecisionKind.Approved));
        LoadVariants = new AsyncRelayCommand(LoadAsync, () => !Busy && Selected?.CanChoose == true);
        Cancel = new RelayCommand(() => _operation?.Cancel());
    }

    public bool IsOffer { get; }
    public bool IsEmpty => VisibleRows.Count == 0;
    public string SelectionSummary => string.Format(GogArchiveStrings.OriginalSelection, VisibleRows.Count(r => r.Marked),
        VisibleRows.Count(r => r.Marked && r.Variant == null));
    public bool Busy => _operation != null;
    public double Progress { get => _progress; private set => SetProperty(ref _progress, value); }
    public string Message { get => _message; private set => SetProperty(ref _message, value); }
    public IReadOnlyList<Row> Rows { get; private set; } = [];
    private IReadOnlyList<Row> _visibleRows = [];
    public IReadOnlyList<Row> VisibleRows => _visibleRows;
    public string Search
    {
        get => _search;
        set
        {
            if (SetProperty(ref _search, value ?? string.Empty))
            {
                RefreshVisibleRows(Selected?.Set.Key);
                Changed();
            }
        }
    }

    public sealed record StatusOption(string? Key, string Label);

    public IReadOnlyList<StatusOption> StatusOptions { get; } =
    [
        new(null, GogArchiveStrings.OriginalAllStatuses),
        new("Open", GogArchiveStrings.OriginalOpen),
        new("Approved", GogArchiveStrings.Get("Original.Approved", "Approved")),
        new("Later", GogArchiveStrings.Get("Original.Later", "Deferred")),
        new("Excluded", GogArchiveStrings.Get("Original.Excluded", "Excluded")),
        new("Revoked", GogArchiveStrings.Get("Original.Revoked", "Revoked")),
        new("Protected", GogArchiveStrings.OriginalProtected)
    ];

    public StatusOption StatusFilter
    {
        get => _statusFilter;
        set
        {
            if (SetProperty(ref _statusFilter, value ?? StatusOptions[0]))
            {
                RefreshVisibleRows(Selected?.Set.Key);
                Changed();
            }
        }
    }

    private bool MatchesSearch(Row row)
    {
        var term = Search.Trim();
        return term.Length == 0 || row.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            row.Source.Contains(term, StringComparison.CurrentCultureIgnoreCase) || row.Set.Key.ProductId.Contains(term, StringComparison.Ordinal);
    }

    private void RefreshVisibleRows(GogOriginalKey? selection)
    {
        SetProperty(ref _visibleRows, Rows.Where(row => (StatusFilter.Key == null || row.StatusKey == StatusFilter.Key) && MatchesSearch(row)).ToArray(), nameof(VisibleRows));
        Selected = VisibleRows.FirstOrDefault(row => row.Set.Key == selection) ?? VisibleRows.FirstOrDefault();
    }

    public Row? Selected
    {
        get => _selected;
        set { if (SetProperty(ref _selected, value)) LoadVariants.NotifyCanExecuteChanged(); }
    }
    public IRelayCommand SelectAll { get; }
    public IRelayCommand SelectWithVariant { get; }
    public IAsyncRelayCommand Approve { get; }
    public IAsyncRelayCommand Exclude { get; }
    public IAsyncRelayCommand Revoke { get; }
    public IAsyncRelayCommand LoadVariants { get; }
    public IRelayCommand Cancel { get; }

    internal async Task ReloadAsync()
    {
        var sets = await _store.ReadOriginalsAsync(_settings);
        var selectedKey = Selected?.Set.Key;
        var previous = Rows.ToDictionary(r => r.Set.Key);
        Rows = sets.Where(s => (_scope == null || _scope.Contains(s.Key)) &&
                (!IsOffer || s.Decision == null && !s.Protected))
            .OrderBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(s => s.Key.Installer.FileName)
            .Select(s =>
            {
                var row = new Row(s, Changed);
                row.AddOptions(_variants.GetValueOrDefault(s.Key.ProductId) ?? []);
                if (previous.TryGetValue(s.Key, out var old) && old.Set.Fingerprint == s.Fingerprint &&
                    old.Set.Decision?.Revision == s.Decision?.Revision)
                {
                    if (old.Variant != null && row.Options.Contains(old.Variant))
                        row.Variant = old.Variant;
                    row.Marked = old.Marked;
                }
                else if (!IsOffer && _scope?.Count == 1)
                    row.Marked = true;
                return row;
            }).ToArray();
        OnPropertyChanged(nameof(Rows));
        RefreshVisibleRows(selectedKey);
        Changed();
    }

    internal Task<bool> DeferAsync() => IsOffer && Rows.Count > 0
        ? ApplyAsync(GogOriginalDecisionKind.Later) : Task.FromResult(true);

    private void MarkAll(bool withVariant)
    {
        _markingRows = true;
        try
        {
            foreach (var row in VisibleRows)
                row.Marked = !withVariant || row.CanApprove;
        }
        finally { _markingRows = false; Changed(); }
    }

    private bool MarkedFor(Func<Row, bool> predicate)
    {
        var selected = VisibleRows.Where(r => r.Marked).ToArray();
        return !Busy && selected.Length > 0 && selected.All(predicate);
    }

    private async Task<bool> ApplyAsync(GogOriginalDecisionKind kind)
    {
        var choices = (kind == GogOriginalDecisionKind.Later ? Rows : VisibleRows.Where(r => r.Marked))
            .Select(r => new GogOriginalSelection(r.Set, kind, r.Variant)).ToArray();
        var total = choices.Where(x => kind == GogOriginalDecisionKind.Approved && x.Set.Generation == null &&
            !(x.Set.Current && x.Set.Decision?.LocalParts.Length > 0)).Sum(x => x.Set.Parts.Sum(p => p.Stamp.Size));
        return await RunAsync(async ct =>
        {
            var count = 0;
            long bytes = 0;
            var progress = new Progress<long>(n => { bytes = n; Report(); });
            var saved = new Progress<int>(n => { count = n; Report(); });
            void Report()
            {
                if (_operation?.Token != ct || ct.IsCancellationRequested || count == choices.Length) return;
                Progress = total > 0 ? 100d * bytes / total : 100d * count / choices.Length;
                Message = string.Format(GogArchiveStrings.OriginalProgress, count, choices.Length, GogInstallSpaceService.FormatByteSize(bytes));
            }
            try
            {
                await _store.SaveOriginalsAsync(_settings, choices, progress, ct, saved);
                Progress = 100;
                Message = GogArchiveStrings.OriginalSaved;
            }
            finally
            {
                // Refresh even after cancellation. Complete sets are already durable.
                try { await ReloadAsync(); }
                catch (Exception ex) when (IsReadError(ex))
                {
                    Rows = [];
                    RefreshVisibleRows(null);
                    OnPropertyChanged(nameof(Rows));
                    throw;
                }
            }
        });
    }

    private async Task LoadAsync()
    {
        if (Selected is not { } target) return;
        await RunAsync(async ct =>
        {
            var options = await _loadVariants(target.Set.Key.ProductId, ct);
            if (options.Count > 0) _variants[target.Set.Key.ProductId] = options;
            foreach (var row in Rows.Where(r => r.Set.Key.ProductId == target.Set.Key.ProductId))
                row.AddOptions(options);
            if (!options.Any(v => v.Platform == target.Set.Platform)) Message = GogArchiveStrings.OriginalNoVariants;
        });
    }

    internal static bool IsReadError(Exception ex) => ex is System.IO.IOException or System.IO.InvalidDataException
        or UnauthorizedAccessException or System.Net.Http.HttpRequestException or ArgumentException;
    private async Task<bool> RunAsync(Func<CancellationToken, Task> action)
    {
        if (Busy) return false;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        Progress = 0;
        Message = "";
        Changed();
        try { await action(cts.Token); return true; }
        catch (OperationCanceledException) { Message = GogArchiveStrings.OriginalInterrupted; }
        catch (Exception ex) when (IsReadError(ex)) { Message = GogArchiveStrings.OriginalError; }
        finally { _operation = null; Changed(); }
        return false;
    }

    private void Changed()
    {
        if (_markingRows) return;
        OnPropertyChanged(nameof(Busy));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SelectionSummary));
        Approve.NotifyCanExecuteChanged();
        Exclude.NotifyCanExecuteChanged();
        Revoke.NotifyCanExecuteChanged();
        LoadVariants.NotifyCanExecuteChanged();
    }

    private static string DecisionStatus(GogOriginalSet set) => set.Protected ||
        set.Decision?.Kind == GogOriginalDecisionKind.Approved && !set.Approved ? "Protected" :
        set.Decision?.Kind.ToString() ?? "Open";

    internal static string DescribeDecision(GogOriginalSet set)
    {
        if (set.Protection is { } protection)
        {
            var reason = GogArchiveStrings.Get("Original.Protection." + protection.Kind, protection.Kind.ToString());
            return GogArchiveStrings.OriginalProtected + " · " + reason +
                (protection.File == null ? string.Empty : " · " + protection.File);
        }
        var status = DecisionStatus(set);
        return status == "Protected" ? GogArchiveStrings.OriginalChanged : GogArchiveStrings.Get("Original." + status, status);
    }

    private static string LanguageLabel(string language)
    {
        try { return CultureInfo.GetCultureInfo(language).DisplayName; }
        catch (CultureNotFoundException) { return GogArchiveStrings.Get("OverviewUnknown", "Unknown"); }
    }

    public sealed record VariantChoice(GogOriginalVariant Value, string Label);

    public sealed class Row : ViewModelBase
    {
        private readonly Action _changed;
        private bool _marked;
        private GogOriginalVariant? _variant;
        internal GogOriginalSet Set { get; }
        internal Row(GogOriginalSet set, Action changed)
        {
            Set = set;
            _changed = changed;
            _variant = set.ProvenVariant ?? (set.Current ? set.Decision?.Variant : null);
            AddOptions(set.Variants);
        }
        public string Title => Set.BaseProductId == null ? Set.Title : $"{Set.Title} · DLC";
        public string Source => Set.Key.Installer.Directory + "/" + Set.Key.Installer.FileName;
        public string Size => GogInstallSpaceService.FormatByteSize(Set.Parts.Sum(p => p.Stamp.Size));
        public string Version => string.IsNullOrWhiteSpace(Set.Version) ? "–" : Set.Version;
        public string VariantEvidence => Set.ProvenVariant == null ? GogArchiveStrings.OriginalManualVariant : GogArchiveStrings.OriginalProvenVariant;
        public string PlatformLanguage => SelectedVariantChoice?.Label ?? Set.Platform.ToString();
        public string Files => string.Join(Environment.NewLine, Set.Parts.Select(p => $"{p.Name} · {GogInstallSpaceService.FormatByteSize(p.Stamp.Size)}"));
        public bool CanChoose => !Set.Protected && Set.ProvenVariant == null;
        internal bool CanApprove => !Set.Protected && Variant != null && Options.Contains(Variant);
        internal string StatusKey => DecisionStatus(Set);
        public string Status => DescribeDecision(Set);
        public bool Marked { get => _marked; set { if (SetProperty(ref _marked, value)) _changed(); } }
        public GogOriginalVariant? Variant
        {
            get => _variant;
            set
            {
                if (!SetProperty(ref _variant, value)) return;
                OnPropertyChanged(nameof(SelectedVariantChoice));
                OnPropertyChanged(nameof(PlatformLanguage));
                _changed();
            }
        }

        public VariantChoice? SelectedVariantChoice
        {
            get => VariantChoices.FirstOrDefault(choice => choice.Value == Variant);
            set
            {
                // Rebinding the ComboBox clears its selection while it replaces the items.
                if (value != null && VariantChoices.Contains(value))
                    Variant = value.Value;
            }
        }

        public IReadOnlyList<VariantChoice> VariantChoices { get; private set; } = [];
        internal IReadOnlyList<GogOriginalVariant> Options { get; private set; } = [];
        internal void AddOptions(IEnumerable<GogOriginalVariant> variants)
        {
            var options = Options.Concat(variants).Append(Variant).OfType<GogOriginalVariant>()
                .Where(v => v.Platform == Set.Platform && v.IsValid).Distinct()
                .OrderBy(v => v.Language, StringComparer.Ordinal).ThenBy(v => v.Group, StringComparer.Ordinal).ToArray();
            if (Options.SequenceEqual(options)) return;
            Options = options;
            VariantChoices = options.GroupBy(v => (v.Platform, Language: LanguageLabel(v.Language)))
                .SelectMany(group =>
                {
                    var choices = group.ToArray();
                    var label = $"{group.Key.Platform} · {group.Key.Language}";
                    return choices.Select((choice, index) => new VariantChoice(choice, choices.Length == 1 ? label :
                        label + " · " + string.Format(GogArchiveStrings.OriginalGroup, index + 1)));
                }).ToArray();
            OnPropertyChanged(nameof(VariantChoices));
            OnPropertyChanged(nameof(SelectedVariantChoice));
            OnPropertyChanged(nameof(PlatformLanguage));
        }
    }
}
