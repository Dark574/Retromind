using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed class GogArchiveImportResultsViewModel : ViewModelBase
{
    private ResultFilter _selectedFilter;
    private readonly string? _unscanned;

    internal GogArchiveImportResultsViewModel(GogArchiveAdoptionResult result, string dataRead, object account, string? unscanned = null)
    {
        Account = account;
        _unscanned = unscanned;
        Rows = result.Items.Select(item => new ResultRow(
            GogArchiveProduct.IsKnownTitle(item.ProductId, item.ProductTitle) ? item.ProductTitle! :
                GogArchiveStrings.Get("Import.Results.UnknownTitle", "Title unavailable"),
            item.LocalFiles.Count == 0 ? GogArchiveStrings.Get("Import.Results.UnidentifiedInstaller", "No installer identified") :
                string.Join(Environment.NewLine, item.LocalFiles.OrderBy(name => name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))),
            DescribeStatus(item),
            DescribeFindings(item),
            item.Source,
            item.LocalFiles.Count > 0,
            item.Status is GogArchiveAdoptionStatus.Saved or GogArchiveAdoptionStatus.AlreadyRecorded)).ToArray();

        var saved = result.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved);
        var recorded = result.Items.Count(item => item.Status == GogArchiveAdoptionStatus.AlreadyRecorded);
        Summary = string.Format(CultureInfo.CurrentCulture,
            GogArchiveStrings.Get("Import.Result", "{0} recorded · {1} already on record · {2} to review · {3} read"),
            saved, recorded, Rows.Count - saved - recorded, dataRead);
        if (result.Cancelled)
            Summary = GogArchiveStrings.Get("Import.Results.Cancelled", "Verification cancelled") + " · " + Summary;
        if (result.ReadStatus is { } read && read != GogArchiveReadStatus.Available)
            Summary += " · " + GogArchiveStrings.Get("Read." + read, read.ToString());
        if (result.CatalogStatus is { } catalog && catalog != GogArchiveCatalogStatus.Available)
            Summary += " · " + GogArchiveStrings.Get("Catalog." + catalog, catalog.ToString());

        _selectedFilter = Filters[0];
        VisibleRows = Rows.Where(row => !row.Successful).ToArray();
    }

    internal object Account { get; }
    internal IReadOnlyList<ResultRow> Rows { get; }
    public string Summary { get; }
    public IReadOnlyList<ResultFilter> Filters { get; } =
    [
        new(false, GogArchiveStrings.Get("Import.Results.Problems", "Needs review")),
        new(null, GogArchiveStrings.Get("Import.Results.All", "All results")),
        new(true, GogArchiveStrings.Get("Import.Results.Successful", "Successful results"))
    ];

    public ResultFilter SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (value == null || !SetProperty(ref _selectedFilter, value))
                return;
            VisibleRows = value.Successful is { } successful ? Rows.Where(row => row.Successful == successful).ToArray() : Rows;
            OnPropertyChanged(nameof(VisibleRows));
            OnPropertyChanged(nameof(ShowEmpty));
        }
    }

    public IReadOnlyList<ResultRow> VisibleRows { get; private set; }
    public bool ShowEmpty => VisibleRows.Count == 0;

    internal string BuildReport()
    {
        var text = new StringBuilder().AppendLine(GogArchiveStrings.ImportVerificationResults)
            .AppendLine(Summary).AppendLine();
        if (_unscanned != null)
            text.AppendLine(_unscanned).AppendLine();
        text.Append(GogArchiveStrings.ImportResultProduct).Append(" | ")
            .Append(GogArchiveStrings.ImportResultInstaller).Append(" | ")
            .Append(GogArchiveStrings.ImportResultStatus).Append(" | ")
            .AppendLine(GogArchiveStrings.ImportResultFinding);
        foreach (var row in Rows)
        {
            text.Append(row.Product).Append(" | ").Append(row.Installer.Replace(Environment.NewLine, " · ", StringComparison.Ordinal))
                .Append(" (").Append(row.Source).Append(") | ").Append(row.Status).Append(" | ").AppendLine(row.Finding);
        }
        return text.ToString();
    }

    internal static string DescribeStatus(GogArchiveAdoptionItem item) =>
        GogArchiveStrings.Get("Adoption." + item.Status, GogArchiveStrings.Get("Import.Results.Problems", "Needs review"));

    internal static string DescribeFindings(GogArchiveAdoptionItem item)
    {
        var lines = new List<string>();
        if (item.Issue != GogArchiveAdoptionIssue.None)
            lines.Add(GogArchiveStrings.Get("AdoptionIssue." + item.Issue, item.Issue.ToString()));
        else if (item.Evidence == GogArchiveEvidence.Recorded)
            lines.Add(GogArchiveStrings.Get("Import.Results.ExistingReceipt", "Existing package receipt checked against local file metadata."));
        else if (item.Evidence is { } evidence)
            lines.Add(GogArchiveStrings.Get("Evidence." + evidence, evidence.ToString()));

        if (item.Variants.Count > 1 || item.Issue == GogArchiveAdoptionIssue.AmbiguousVariants && item.Variants.Count > 0)
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                GogArchiveStrings.Get("Import.Results.CheckedVariants", "GOG variants considered ({0}) · {1}"),
                item.Variants.Count, FormatOffers(item.Variants)));
        if (item.NewerOffers.Count > 0)
            lines.Add(string.Format(CultureInfo.CurrentCulture,
                GogArchiveStrings.Get("Import.Results.NewerOffer", "GOG offers a newer installer ({0})."),
                FormatOffers(item.NewerOffers)));

        foreach (var part in (item.PartIssues ?? []).Distinct())
        {
            var detail = part.Status == GogArchivePartStatus.WrongSize && part.ExpectedSize is { } expected &&
                part.ObservedSize is { } observed
                ? string.Format(CultureInfo.CurrentCulture,
                    GogArchiveStrings.Get("Part.SizeMismatch", "Size differs (expected {0:N0} bytes, found {1:N0})"), expected, observed)
                : GogArchiveStrings.Get("Part." + part.Status, part.Status.ToString());
            lines.Add(part.Name + " · " + detail);
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatOffers(IReadOnlyList<GogArchiveVerificationOffer> offers) => string.Join(" / ",
        offers.GroupBy(offer => (offer.Platform, offer.Version))
            .Select(group => string.Join(" · ", new[] { group.Key.Platform.ToString(),
                string.Join(", ", group.Select(offer => offer.Language).Distinct().Order(StringComparer.Ordinal)),
                group.Key.Version }.Where(value => value.Length > 0))));

    public sealed record ResultRow(string Product, string Installer, string Status, string Finding, string Source,
        bool HasLocalFiles, bool Successful)
    {
        public string FolderHint => HasLocalFiles || Source == "." ? string.Empty : Source;
        public string InstallerTooltip => Source == "." ? Installer : Installer + Environment.NewLine + Source;
    }
    public sealed record ResultFilter(bool? Successful, string Label);
}
