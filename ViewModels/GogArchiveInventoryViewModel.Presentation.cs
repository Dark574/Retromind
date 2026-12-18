using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    public string ArchiveSummary
    {
        get
        {
            var products = CountLabel(RegisteredArchiveProducts + ItchArchiveProducts + _localProducts.Count, "Products", "{0:N0} product", "{0:N0} products");
            var updates = _overviewProducts.Any(row => row.Variants.Any(variant =>
                    variant.Status is GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.UpdateAvailable or
                        GogArchiveUpdateStatus.NotOffered or GogArchiveUpdateStatus.NotInAccount))
                ? CountLabel(KnownArchiveUpdates, "Updates", "{0:N0} update", "{0:N0} updates")
                : Label("UpdatesUnchecked", "Updates unchecked");
            var findings = LocalArchive?.Findings.Count ?? 0;
            var metadata = _overview?.Issues.Count ?? 0;
            // A receipt issue can also be represented in the local check. The two
            // counts describe different scopes and must not be added together.
            var local = LocalArchive != null ? CountLabel(findings, "Findings", "{0:N0} local finding", "{0:N0} local findings")
                : Label("LocalUnchecked", "Local check pending");
            if (metadata != 0 && findings == 0)
                local += " · " + CountLabel(metadata, "MetadataFindings", "{0:N0} metadata issue", "{0:N0} metadata issues");
            if (ItchLocalFindings is > 0 and var itchFindings)
                local += " · itch.io " + CountLabel(itchFindings, "Findings", "{0:N0} local finding", "{0:N0} local findings");
            return string.Join(" · ", products, "GOG " + updates, "GOG " + local);
        }
    }

    public string LocalCheckNotice => _localCheckStale || _storedChecks.Local is { HasStaleDirectories: true } or { Historical: true } ||
        LatestLocalAttempt is { Status: not GogArchiveLocalStatus.Complete } ||
        _storedChecks.Local is { History.Status: GogArchiveLocalStatus.Partial }
        ? LocalArchiveSummary : string.Empty;

    public string SelectedArchiveSize => SelectedOverviewProduct?.ArchiveSize ?? string.Empty;

    public string SelectedProductGog => SelectedArchiveRow?.ShortOfferStatus ?? string.Empty;

    public string SelectedProductLocal => SelectedArchiveRow?.ShortLocalStatus ?? string.Empty;

    public string ArchivePathForDisplay => _overview?.Manifest.Root ?? Root;

    public string SelectedProductPath => SelectedOverviewProduct is { Registered: true } product
        ? Path.GetFullPath(Path.Combine(ArchivePathForDisplay, product.Folder)) : string.Empty;

    public bool SelectedInstallerHasOwnFolder => SelectedInstallerPath.Length != 0 && SelectedInstallerPath != SelectedProductPath;

    public string SelectedContentStatus => SelectedOverviewGeneration?.ContentCheck is { Length: > 0 } content
        ? content : GogArchiveStrings.Get("Manager.IntegrityUnknown", "Contents not checked");

    public bool HasInstallerSets => SelectedInstallerSets.Count > 0;
    public bool ShowFindingInvestigation => ReceiptForFinding() is { } installer &&
        installer.Key != SelectedOverviewGeneration?.Key;

    public string SelectedInstallerPath => SelectedOverviewGeneration is { } installer
        ? Path.GetFullPath(Path.Combine(ArchivePathForDisplay, installer.Source)) : string.Empty;

    public bool HasSelectedInstaller => SelectedOverviewGeneration != null;

    public string SelectedInstallerOffer
    {
        get
        {
            if (SelectedOverviewGeneration is not { } installer || SelectedOverviewProduct is not { } product)
                return string.Empty;
            var offers = product.Variants.Where(variant => variant.Platform?.ToString() == installer.Platform &&
                variant.Language == installer.Language).Take(2).ToArray();
            if (offers is not [var offer])
                return product.HasMultipleOffers ? Label("OfferUnknown", "Unknown") : string.Empty;
            if (offer.Status == GogArchiveUpdateStatus.Current && offer.PreferredGeneration is { } current &&
                installer.Receipt is { } receipt && receipt.GenerationId != current)
                return Label("Historical", "Older version") + " · " + offer.Variant;
            return product.HasMultipleOffers ? offer.ShortStatus.Text + " · " + offer.Variant : string.Empty;
        }
    }

    public string SelectedInstallerCleanup =>
        SelectedOverviewGeneration is not { } installer ? string.Empty :
        installer.CleanupInterruption ?? (CanRemoveReviewedInstaller
            ? Label("ManualRemoval", "Manual removal available")
            : installer.Cleanup?.IsCandidate == true ? Label("AutomaticRemoval", "Eligible for automatic cleanup")
            : installer.BlockedCleanupMessage);

    public string SelectedCleanupDetails
    {
        get
        {
            if (SelectedOverviewGeneration is not { } installer || !installer.HasCleanupDetails)
                return string.Empty;
            var replacement = installer.Cleanup?.RemovalReplacement ?? installer.Manual?.Replacement ?? installer.Cleanup?.Replacement;
            var previous = replacement == null ? null : Format("Presentation.Predecessor", "Predecessor · {0} · {1}",
                installer.Version, installer.Name);
            var next = replacement == null ? null : Format("Presentation.Replacement", "Replacement · {0} · {1}",
                OverviewGenerationRow.GetDisplayVersion(replacement), Path.GetFullPath(Path.Combine(ArchivePathForDisplay, replacement.SourceDirectory)));
            return string.Join(Environment.NewLine, new[] { ArchiveCleanupPolicy, previous, next, installer.CleanupDetails }
                .Where(text => !string.IsNullOrEmpty(text)).Distinct());
        }
    }

    public string SelectedActionNotice
    {
        get
        {
            if (SelectedOverviewProduct is not { } product)
                return string.Empty;
            if (product.HasPendingPublication || FindingsFor(product).Any(finding => finding.Kind == GogArchiveLocalFindingKind.PublicationPending))
                return GogArchiveStrings.Get("ReceiptProblem.PublicationPending", "Installer publication is unfinished. Retry the archive operation.");
            return product.HasProblems ? product.Problems : string.Empty;
        }
    }

    private void RefreshSelectedInstallerDisplay()
    {
        RefreshArchiveInstallation();
        OnPropertyChanged(nameof(HasSelectedInstaller));
        OnPropertyChanged(nameof(SelectedInstallerPath));
        OnPropertyChanged(nameof(SelectedInstallerHasOwnFolder));
        OnPropertyChanged(nameof(SelectedContentStatus));
        OnPropertyChanged(nameof(SelectedInstallerOffer));
        OnPropertyChanged(nameof(SelectedInstallerCleanup));
        OnPropertyChanged(nameof(SelectedCleanupDetails));
        OnPropertyChanged(nameof(ShowFindingInvestigation));
    }

    private static string Label(string key, string fallback) => GogArchiveStrings.Get("Presentation." + key, fallback);

    private static string CountLabel(int count, string key, string singular, string plural) =>
        Format("Presentation." + key + (count == 1 ? "One" : "Many"), count == 1 ? singular : plural, count);

    internal readonly record struct ShortStatus(string Text, bool Attention = false);

    internal static ShortStatus ShortOffer(GogArchiveUpdateStatus status) => status switch
    {
        GogArchiveUpdateStatus.Current => new(Label("Current", "Current")),
        GogArchiveUpdateStatus.UpdateAvailable => new(Label("Update", "Update"), true),
        GogArchiveUpdateStatus.Unchecked => new(Label("Unchecked", "Unchecked")),
        GogArchiveUpdateStatus.Stale => new(Label("Stale", "Outdated")),
        GogArchiveUpdateStatus.MetadataError => new(Label("Error", "Error"), true),
        GogArchiveUpdateStatus.Ambiguous => new(Label("Ambiguous", "Ambiguous"), true),
        GogArchiveUpdateStatus.Unverifiable => new(Label("OfferUnknown", "Unknown")),
        GogArchiveUpdateStatus.PossibleChange => new(Label("PossibleChange", "May have changed"), true),
        GogArchiveUpdateStatus.Historical => new(Label("Historical", "Older version")),
        GogArchiveUpdateStatus.NoInstallerProven => new(Label("NoProvenInstaller", "No verified installer")),
        GogArchiveUpdateStatus.OfferWithoutReceipt => new(Label("UnverifiedOffer", "Offer unverified")),
        GogArchiveUpdateStatus.NotOffered => new(Label("NotOffered", "Unavailable")),
        GogArchiveUpdateStatus.NotInAccount => new(Label("NotInAccount", "Not owned")),
        GogArchiveUpdateStatus.NotRegistered => new(Label("Unassigned", "Unassigned")),
        _ => new(Label("OfferUnknown", "Unknown"))
    };

    internal static ShortStatus SummarizeOffers(IEnumerable<OverviewVariantRow> variants)
    {
        var statuses = variants.Select(variant => variant.Status).Distinct().ToArray();
        if (statuses is [var single])
            return variants.Select(variant => variant.ShortStatus).Distinct().Take(2).ToArray() is [var display]
                ? display : ShortOffer(single);
        if (statuses.Length == 0)
            return ShortOffer(GogArchiveUpdateStatus.Unchecked);
        if (statuses.Contains(GogArchiveUpdateStatus.UpdateAvailable))
            return new(Label("SomeUpdates", "Update +…"), true);
        return new(Label("Mixed", "Mixed"), statuses.Any(status => ShortOffer(status).Attention));
    }

    private static Version? DottedVersion(OverviewGenerationRow row) =>
        row.Receipt is { Evidence: GogArchiveReceiptEvidence.Provider, VersionLabel: { } label } &&
        Version.TryParse(label, out var version) ? version : null;

    private static IEnumerable<OverviewGenerationRow> OrderVersionGroup(IEnumerable<OverviewGenerationRow> rows)
    {
        var versions = rows.Select(row => (Row: row, Version: DottedVersion(row))).ToArray();
        return (versions.All(item => item.Version != null) ? versions.OrderByDescending(item => item.Version) : versions.AsEnumerable())
            .Select(item => item.Row);
    }

    private readonly Dictionary<OverviewProductRow, ShortStatus> _localPresentation = [];

    private ShortStatus CachedShortLocal(OverviewProductRow product)
    {
        if (!_localPresentation.TryGetValue(product, out var status))
        {
            status = ShortLocal(product);
            _localPresentation.Add(product, status);
        }
        return status;
    }

    internal sealed record OfferColumns(string Platform, string Platforms, string Version, string VersionDetails, string OfferStatus,
        ShortStatus Display, string Details)
    {
        internal static OfferColumns From(IReadOnlyList<OverviewVariantRow> variants)
        {
            var platforms = variants.Where(variant => variant.Platform != null).ToArray();
            var systems = platforms.Select(variant => variant.Platform!.Value).Distinct().ToArray();
            var platform = string.Join(" / ", systems);
            var versions = platforms.Select(variant => variant.DisplayVersion).Distinct().ToArray();
            var version = versions.Length switch
            {
                0 => UnspecifiedVersion,
                1 => versions[0],
                _ => Label("MultipleVersions", "Multiple")
            };
            return new(systems.Length > 1 ? Label("MultiplePlatforms", "Multiple") : platform, platform, version,
                string.Join(Environment.NewLine, platforms.Select(variant => variant.Variant + " · " + variant.VersionDetails)),
                variants.Count == 0 ? StatusName(GogArchiveUpdateStatus.Unchecked) :
                    string.Join(" · ", variants.Select(variant => variant.StatusLabel).Distinct()),
                SummarizeOffers(variants), string.Join(Environment.NewLine, variants.Select(variant => variant.Details).Distinct()));
        }
    }

    private ShortStatus ShortLocal(OverviewProductRow row)
    {
        var findings = FindingsFor(row).Select(finding => finding.Kind);
        var presence = row.Presence;
        if (row.HasPendingPublication || findings.Contains(GogArchiveLocalFindingKind.PublicationPending))
            return new(Label("Interrupted", "Interrupted"), true);
        if (row.InstallerSets.Any(set => set.Receipt is { } receipt &&
            _storedChecks.Content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var check) &&
            !check.Stale && check.Observation.Parts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged)))
            return new(Label("Changed", "Changed"), true);
        if (findings.Contains(GogArchiveLocalFindingKind.ChangedInstaller) ||
            row.InstallerSets.Any(set => set.HasChangedMetadata))
            return new(GameArchiveStrings.Get("Recheck", "Check again"), true);
        if (presence.Count != 0 && presence.All(set => set.State == GogArchivePresenceState.Missing))
            return new(Label("Missing", "Missing"), true);
        if (findings.Contains(GogArchiveLocalFindingKind.MissingInstaller) || findings.Contains(GogArchiveLocalFindingKind.MissingDirectory) ||
            presence.Any(set => set.State is GogArchivePresenceState.Incomplete or GogArchivePresenceState.Missing))
            return new(Label("Incomplete", "Incomplete"), true);
        if (HasAttention(row) || presence.Any(set => set.State == GogArchivePresenceState.Unassessable))
            return new(Label("Problem", "Issue"), true);
        return LocalState(row) switch
        {
            "Clear" when presence.Count > 0 && presence.All(set => set.State == GogArchivePresenceState.Complete) =>
                new(Label("LocalOk", "OK")),
            "Clear" => new(Label("NoLocalFindings", "No findings")),
            "Stale" => new(GameArchiveStrings.Get("Recheck", "Check again")),
            "Historical" => new(Label("HistoricalCheck", "Historical")),
            _ => new(Label("Unchecked", "Unchecked"))
        };
    }

    internal static string DescribeArchiveSize(IReadOnlyList<OverviewGenerationRow> installers, bool hasProblems)
    {
        var files = new Dictionary<string, long>(FileSystemPathIdentity.Comparer);
        var identities = new HashSet<(uint Major, uint Minor, ulong Inode)>();
        var unknown = hasProblems || installers.Count == 0;
        foreach (var installer in installers)
        {
            unknown |= installer.Presence?.State != GogArchivePresenceState.Complete;
            foreach (var file in installer.Files)
            {
                var stamp = installer.Presence?.CheckedParts?.GetValueOrDefault(file.Name) ??
                    installer.Original?.Parts.FirstOrDefault(part => part.Name == file.Name)?.Stamp;
                if (stamp == null)
                {
                    unknown = true;
                    continue;
                }

                var path = Path.Combine(installer.Source, file.Name);
                if (files.TryGetValue(path, out var existing))
                {
                    unknown |= existing != stamp.Value.Size;
                    continue;
                }
                var entry = stamp.Value.Identity;
                if (identities.Add((entry.DeviceMajor, entry.DeviceMinor, entry.Inode)))
                    files.Add(path, stamp.Value.Size);
            }
        }
        if (files.Count == 0)
            return Label("SizeUnknown", "Unknown");
        var size = FormatInstallerSize(files.Values.Sum(value => (decimal)value), includeExactBytes: false);
        return unknown ? Format("Presentation.SizeAtLeast", "At least {0}", size) : size;
    }
}
