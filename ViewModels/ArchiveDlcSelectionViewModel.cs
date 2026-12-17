using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Services.Stores.Gog;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

internal sealed class ArchiveDlcSelectionViewModel : ObservableObject
{
    internal sealed record Variant(GogArchiveLocalVariant Archive, GogArchiveDlcStatus Status, string[]? Requires)
    {
        public override string ToString() => string.Join(" · ", new[] { Archive.Version, Archive.Receipt.Platform.ToString(),
            Archive.Receipt.Language, Archive.Receipt.GenerationId[..8] }.Where(value => !string.IsNullOrWhiteSpace(value)));
        internal bool CanSelect => Status is GogArchiveDlcStatus.Confirmed or GogArchiveDlcStatus.Unknown;
    }

    internal sealed class Row : ObservableObject
    {
        private Variant? _variant;
        private bool _selected;
        private readonly string? _installedRevision;

        internal Row(GogArchiveLocalDlc dlc, IReadOnlyList<Variant> variants, string? installedRevision, bool installed,
            IReadOnlyDictionary<string, string> titles)
        {
            _titles = titles;
            Product = dlc.Product;
            Title = dlc.Title;
            Variants = variants;
            Installed = installed;
            _installedRevision = installedRevision;
            _variant = Preferred(compatibleOnly: false) ?? (variants.Count == 1 ? variants[0] : null);
            _selected = installed && _variant?.Status == GogArchiveDlcStatus.Confirmed;
        }

        internal string Product { get; }
        internal bool Installed { get; }
        public string Title { get; }
        public IReadOnlyList<Variant> Variants { get; }
        public Variant? SelectedVariant
        {
            get => _variant;
            set
            {
                if (value == null || !SetProperty(ref _variant, value))
                    return;
                if (!value.CanSelect || value.Status == GogArchiveDlcStatus.Unknown)
                    Selected = false;
                OnPropertyChanged(nameof(CanSelect));
                OnPropertyChanged(nameof(Status));
            }
        }
        public bool CanSelect => SelectedVariant?.CanSelect == true;
        public bool Selected { get => _selected; set => SetProperty(ref _selected, value && CanSelect); }
        internal Variant? Preferred(bool compatibleOnly) => Preferred(Variants, compatibleOnly);

        internal Variant? Preferred(IEnumerable<Variant> variants, bool compatibleOnly)
        {
            var available = variants.Where(variant => variant.CanSelect).ToArray();
            var confirmed = available.Where(variant => variant.Status == GogArchiveDlcStatus.Confirmed).ToArray();
            var choices = confirmed.Length > 0 || compatibleOnly ? confirmed : available;
            var installed = choices.Where(variant => variant.Archive.Receipt.PackageRevision == _installedRevision).ToArray();
            return (installed.Length > 0 ? installed : choices) is [var choice] ? choice : null;
        }

        public string Status => (Installed ? Get("ArchiveDlcInstalled", "Installed") + " · " : "") + (SelectedVariant?.Status switch
        {
            GogArchiveDlcStatus.Confirmed => Get("ArchiveDlcConfirmed", "This exact combination was previously installed together."),
            GogArchiveDlcStatus.Unknown => Get("ArchiveDlcUnknown", "Version compatibility is unconfirmed."),
            GogArchiveDlcStatus.WrongPlatform => Get("ArchiveDlcPlatform", "This installer is for a different platform."),
            GogArchiveDlcStatus.WrongLanguage => Get("ArchiveDlcLanguage", "A matching language or known neutral variant is required."),
            GogArchiveDlcStatus.WrongProduct => Get("ArchiveDlcProduct", "This installer does not belong to the selected game."),
            null when Variants.Any(variant => variant.CanSelect) =>
                Get("ArchiveDlcChooseVariant", "Multiple suitable versions are available. Choose an installer for this add-on."),
            _ => Get("ArchiveDlcUnavailable", "The installer is missing, incomplete, or damaged.")
        }) + (SelectedVariant?.Requires is { Length: > 0 } prerequisites
            ? " " + string.Format(Get("ArchiveDlcPrerequisites", "Requires {0}."), string.Join(", ", prerequisites.Select(id => _titles.GetValueOrDefault(id) ?? id)))
            : "");

        private readonly IReadOnlyDictionary<string, string> _titles;
    }

    private readonly GogArchivePackageReceipt _main;
    private readonly Dictionary<Row, Variant> _approved = new();
    private bool _clean;

    internal ArchiveDlcSelectionViewModel(GogArchiveInstallSelection source, IReadOnlyList<GogPreparedInstallPlan> history,
        IReadOnlyDictionary<string, string?> installed, bool canClean)
    {
        _main = source.Main;
        CanClean = canClean;
        var titles = source.Dlcs.ToDictionary(dlc => dlc.Product, dlc => dlc.Title, StringComparer.Ordinal);
        var together = history.Where(plan => GogArchiveDlcChoice.AppliedBaseMatches(plan, source.Main))
            .SelectMany(plan => plan.Dlcs ?? []).ToLookup(part => part.Product, StringComparer.Ordinal);
        Rows = source.Dlcs.Select(dlc => new Row(dlc, dlc.Variants.Select(variant =>
        {
            var matches = together[dlc.Product].Where(part => GogArchiveDlcChoice.Matches(part, variant.Receipt)).ToArray();
            var requirements = matches.FirstOrDefault(part => part.Requires != null)?.Requires;
            if (requirements != null && matches.Any(part => part.Requires != null &&
                    !part.Requires.ToHashSet(StringComparer.Ordinal).SetEquals(requirements)))
                requirements = null;
            return new Variant(variant, GogArchiveDlcChoice.Classify(source.Main, variant.Receipt, variant.Available, matches.Length > 0),
                requirements);
        }).ToArray(), installed.GetValueOrDefault(dlc.Product), installed.ContainsKey(dlc.Product), titles)).ToArray();
        foreach (var row in Rows)
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName is nameof(Row.Selected) or nameof(Row.SelectedVariant))
                    OnPropertyChanged(nameof(Summary));
            };
        SelectCompatible = new RelayCommand(() => Apply(BulkChoices(compatibleOnly: true)));
        Clear = new RelayCommand(() =>
        {
            foreach (var row in Rows)
                row.Selected = false;
        });
    }

    public IReadOnlyList<Row> Rows { get; }
    public IRelayCommand SelectCompatible { get; }
    public IRelayCommand Clear { get; }
    public bool CanClean { get; }
    public bool Clean { get => _clean; set => SetProperty(ref _clean, value && CanClean); }
    public string Heading => Get("ArchiveDlcHeading", "Additional content");
    public string SelectLabel => Get("ArchiveDlcSelectCompatible", "Select all confirmed compatible");
    public string SelectAvailableLabel => Get("ArchiveDlcSelectAvailable", "Select all available add-ons");
    public string SelectionMenuLabel => Get("ArchiveDlcSelectionMenu", "Select add-ons");
    public string ClearLabel => Get("ArchiveDlcClear", "Clear selection");
    public string CleanLabel => Get("ArchiveDlcClean", "Clean reinstall (empties the game folder)");
    public string Summary => string.Format(Get("ArchiveDlcSummary", "{0} components selected · Installer size {1}"),
        Rows.Count(row => row.Selected) + 1, GogArchiveInventoryViewModel.FormatInstallerSize(
            _main.Files.Sum(file => (decimal)file.Size) + Rows.Where(row => row.Selected)
                .Sum(row => row.SelectedVariant!.Archive.Receipt.Files.Sum(file => (decimal)file.Size)), includeExactBytes: false));

    internal async Task SelectAvailableAsync(Func<string[], Task<bool>> confirm)
    {
        var choices = BulkChoices(compatibleOnly: false);
        if (await ConfirmAsync(choices, confirm))
            Apply(choices);
    }

    internal Task<bool> ConfirmSelectedAsync(Func<string[], Task<bool>> confirm) =>
        ConfirmAsync(Rows.Where(row => row.Selected).ToDictionary(row => row, row => row.SelectedVariant!), confirm);

    private async Task<bool> ConfirmAsync(IReadOnlyDictionary<Row, Variant> choices, Func<string[], Task<bool>> confirm)
    {
        var unknown = choices.Where(pair => pair.Value.Status == GogArchiveDlcStatus.Unknown &&
            _approved.GetValueOrDefault(pair.Key) != pair.Value).ToArray();
        if (unknown.Length > 0 && !await confirm(unknown.Select(pair => pair.Key.Title + " · " + pair.Value).ToArray()))
            return false;
        foreach (var (row, variant) in unknown)
            _approved[row] = variant;
        return true;
    }

    private Dictionary<Row, Variant> BulkChoices(bool compatibleOnly)
    {
        var choices = new Dictionary<Row, Variant>();
        var products = new HashSet<string>(StringComparer.Ordinal);
        bool Possible(Variant variant) => variant.CanSelect && (!compatibleOnly || variant.Status == GogArchiveDlcStatus.Confirmed);
        // Establish which product prerequisites can be satisfied at all, including alternatives.
        // A missing prerequisite or a dependency cycle cannot seed either pass.
        while (Rows.Any(row => !products.Contains(row.Product) && row.Variants.Any(variant => Possible(variant) &&
                   (variant.Requires?.All(products.Contains) ?? true)) && products.Add(row.Product))) { }
        foreach (var row in Rows)
        {
            var candidates = row.Variants.Where(variant => Possible(variant) && (variant.Requires?.All(products.Contains) ?? true)).ToArray();
            var choice = row.SelectedVariant is { } current && candidates.Contains(current)
                ? current : row.Preferred(candidates, compatibleOnly);
            if (choice != null)
                choices.Add(row, choice);
        }
        // An ambiguous prerequisite still needs a manual choice. Do not select its dependents yet.
        products.Clear();
        while (choices.Any(pair => !products.Contains(pair.Key.Product) &&
                   (pair.Value.Requires?.All(products.Contains) ?? true) && products.Add(pair.Key.Product))) { }
        return choices.Where(pair => products.Contains(pair.Key.Product)).ToDictionary();
    }

    private void Apply(IReadOnlyDictionary<Row, Variant> choices)
    {
        foreach (var row in Rows)
        {
            if (choices.TryGetValue(row, out var variant))
                row.SelectedVariant = variant;
            row.Selected = choices.ContainsKey(row);
        }
    }
}
