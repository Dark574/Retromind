using System;
using System.Collections.Generic;
using System.Linq;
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

        internal Row(GogArchiveLocalDlc dlc, IReadOnlyList<Variant> variants, string? installedRevision, bool installed,
            IReadOnlyDictionary<string, string> titles)
        {
            _titles = titles;
            Product = dlc.Product;
            Title = dlc.Title;
            Variants = variants;
            Installed = installed;
            _variant = variants.FirstOrDefault(variant => variant.Status == GogArchiveDlcStatus.Confirmed &&
                    variant.Archive.Receipt.PackageRevision == installedRevision) ??
                variants.FirstOrDefault(variant => variant.Status == GogArchiveDlcStatus.Confirmed) ??
                variants.FirstOrDefault(variant => variant.Archive.Receipt.PackageRevision == installedRevision && variant.CanSelect) ??
                variants.FirstOrDefault(variant => variant.CanSelect) ?? variants.FirstOrDefault();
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
        public string Status => (Installed ? Get("ArchiveDlcInstalled", "Installed") + " · " : "") + (SelectedVariant?.Status switch
        {
            GogArchiveDlcStatus.Confirmed => Get("ArchiveDlcConfirmed", "This exact combination was previously installed together."),
            GogArchiveDlcStatus.Unknown => Get("ArchiveDlcUnknown", "Version compatibility is unconfirmed."),
            GogArchiveDlcStatus.WrongPlatform => Get("ArchiveDlcPlatform", "This installer is for a different platform."),
            GogArchiveDlcStatus.WrongLanguage => Get("ArchiveDlcLanguage", "A matching language or known neutral variant is required."),
            GogArchiveDlcStatus.WrongProduct => Get("ArchiveDlcProduct", "This installer does not belong to the selected game."),
            _ => Get("ArchiveDlcUnavailable", "The installer is missing, incomplete, or damaged.")
        }) + (SelectedVariant?.Requires is { Length: > 0 } prerequisites
            ? " " + string.Format(Get("ArchiveDlcPrerequisites", "Requires {0}."), string.Join(", ", prerequisites.Select(id => _titles.GetValueOrDefault(id) ?? id)))
            : "");

        private readonly IReadOnlyDictionary<string, string> _titles;
    }

    private readonly GogArchivePackageReceipt _main;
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
        SelectCompatible = new RelayCommand(() =>
        {
            foreach (var row in Rows)
                if (row.Variants.FirstOrDefault(variant => variant.Status == GogArchiveDlcStatus.Confirmed) is { } compatible)
                {
                    if (row.SelectedVariant?.Status != GogArchiveDlcStatus.Confirmed)
                        row.SelectedVariant = compatible;
                    row.Selected = true;
                }
        });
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
    public string ClearLabel => Get("ArchiveDlcClear", "Clear selection");
    public string CleanLabel => Get("ArchiveDlcClean", "Clean reinstall (empties the game folder)");
    public string Summary => string.Format(Get("ArchiveDlcSummary", "{0} components selected · Installer size {1}"),
        Rows.Count(row => row.Selected) + 1, GogArchiveInventoryViewModel.FormatInstallerSize(
            _main.Files.Sum(file => (decimal)file.Size) + Rows.Where(row => row.Selected)
                .Sum(row => row.SelectedVariant!.Archive.Receipt.Files.Sum(file => (decimal)file.Size)), includeExactBytes: false));
}
