using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using ArchiveFindingRow = Retromind.ViewModels.GogArchiveInventoryViewModel.ArchiveFindingRow;
using ImportColumnLayout = Retromind.ViewModels.GogArchiveInventoryViewModel.ImportColumnLayout;
using OverviewGenerationRow = Retromind.ViewModels.GogArchiveInventoryViewModel.OverviewGenerationRow;
using OverviewProductRow = Retromind.ViewModels.GogArchiveInventoryViewModel.OverviewProductRow;
using OverviewVariantRow = Retromind.ViewModels.GogArchiveInventoryViewModel.OverviewVariantRow;

namespace Retromind.ViewModels;

internal static class GogArchiveOverviewBuilder
{
    internal sealed record StoredOffer(GogArchiveOfferObservation Observation, bool Stale, bool Historical);
    internal sealed record StoredContent(GogArchiveContentObservation Observation, bool Stale, bool Historical);

    internal sealed record Source(GogArchiveOverview? Overview, GogArchiveCleanupPreview? Preview,
        IReadOnlyList<GogArchiveProduct> AccountProducts, IReadOnlyList<GogArchiveVariantComparison> Comparisons,
        ILookup<string, StoredOffer> Offers, IReadOnlyDictionary<(string Product, string Generation), StoredContent> Content,
        IReadOnlyList<GogArchiveLocalFinding> LocalFindings, bool AccountChanged, ILookup<string, GogArchiveAdoptionItem> ImportIssues,
        IReadOnlyList<OverviewProductRow> PreviousProducts, IReadOnlySet<string>? ChangedProducts,
        ILookup<string?, GogArchiveLocalFinding> PreviousFindings);

    internal sealed record Projection(OverviewProductRow[] Products, ILookup<string, OverviewProductRow> Families,
        Dictionary<OverviewProductRow, GameArchiveLocalState> LocalStates, string[] Languages,
        ILookup<string, GogArchiveAdoptionItem> ImportIssues, LocalFindingsProjection? Findings,
        int KnownUpdates, int AffectedProducts, bool HasKnownStatus, bool HasComparedOffers);

    // Reused rows contribute to the totals without changing their cached presentation.
    internal static Projection Build(Source source, ImportColumnLayout columns,
        ImportColumnLayout gameColumns, bool prepareRows, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        IReadOnlyDictionary<string, string>? findingOwners = null;
        GogArchiveReceiptIssue[]? unownedIssues = null;
        var assignments = source.Overview?.CanCompare == true ? source.Overview.Manifest.Assignments : [];
        var byId = assignments.ToDictionary(assignment => assignment.ProductId, StringComparer.Ordinal);
        var account = source.AccountProducts.ToDictionary(product => product.Id, StringComparer.Ordinal);
        var receipts = (source.Overview?.Receipts ?? []).ToLookup(receipt => receipt.Assignment.ProductId, StringComparer.Ordinal);
        var cleanup = (source.Preview?.Rows ?? []).ToDictionary(row => row.Previous.GenerationId, StringComparer.Ordinal);
        var comparisons = source.Comparisons.ToLookup(comparison => comparison.ProductId, StringComparer.Ordinal);
        var issues = source.Overview?.Issues ?? [];
        var singleOwnerByPath = assignments.GroupBy(assignment => assignment.RelativePath, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).ToDictionary(group => group.Key, group => group.Single().ProductId, StringComparer.Ordinal);
        var issuesByProduct = issues.ToLookup(issue => issue.ProductId is { } id && byId.ContainsKey(id) ? id :
            issue.ProductId != null ? null : singleOwnerByPath.GetValueOrDefault(issue.Problem == GogArchiveReceiptProblem.MissingDirectory
                ? issue.RelativePath : RelativeParent(issue.RelativePath)),
            StringComparer.Ordinal);
        if (source.ChangedProducts == null)
        {
            unownedIssues = issuesByProduct[null].ToArray();
            findingOwners = assignments.SelectMany(assignment => assignment.BoundInstallers.Select(reference =>
                    (Path: Path.Combine(reference.Directory, reference.FileName), Id: assignment.ProductId)))
                .Concat(receipts.SelectMany(group => group.SelectMany(receipt => receipt.ActiveParts().Select(part =>
                    (Path: Path.Combine(receipt.SourceDirectory, part.RelativePath), Id: group.Key)))))
                .Concat(issuesByProduct.Where(group => group.Key != null)
                    .SelectMany(group => group.Select(issue => (Path: issue.RelativePath, Id: group.Key!))))
                .Select(owner => (Path: owner.Path.StartsWith("./", StringComparison.Ordinal) ? owner.Path[2..] : owner.Path, owner.Id))
                .Distinct()
                .GroupBy(owner => owner.Path, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single().Id, StringComparer.Ordinal);
        }
        var importIssues = source.ImportIssues;
        var localCandidates = source.LocalFindings.Where(finding => finding.Assignment != null)
            .ToLookup(finding => finding.Assignment!.ProductId, StringComparer.Ordinal);
        var preceding = source.ChangedProducts != null ? source.PreviousProducts.ToDictionary(row => row.Id, StringComparer.Ordinal) : null;
        var rows = new List<OverviewProductRow>();
        var presenceByProduct = source.Preview?.InstallerPresence ?? GogArchivePresence.Unavailable;
        foreach (var id in byId.Keys.Concat(account.Keys).Distinct(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (source.ChangedProducts != null && !source.ChangedProducts.Contains(id) && preceding!.TryGetValue(id, out var existing))
            {
                rows.Add(existing);
                continue;
            }
            var assignment = byId.GetValueOrDefault(id);
            var parent = assignment != null ? assignment.BaseProductId : account[id].BaseProductId;
            var title = Title(id);
            var listed = comparisons[id].ToDictionary(variant => (variant.Platform, variant.Language));
            var stored = source.Offers[id].ToDictionary(item => (item.Observation.Platform, item.Observation.Language),
                item => source.AccountChanged ? item with { Stale = true, Historical = true } : item);
            var prior = receipts[id].ToLookup(receipt => ((GogInstallPlatform?)receipt.Platform, receipt.Language));
            var presence = presenceByProduct[id].ToArray();
            var missing = GogArchiveOfferBasis.MissingReceiptSets(presence, localCandidates[id]);
            var productComparison = listed.GetValueOrDefault((null, null));
            var storedProduct = stored.GetValueOrDefault((null, null));
            var variants = prior.Select(group => group.Key).Concat(listed.Keys).Concat(stored.Keys)
                .Concat(missing.Select(group => group.Key)).Distinct().Select(key =>
            {
                var matching = stored.GetValueOrDefault(key);
                var cached = storedProduct is { } product && (matching == null || product.Observation.AttemptedAt > matching.Observation.AttemptedAt)
                    ? matching != null && !matching.Historical && matching.Observation.SucceededAt != null
                        ? matching with { Observation = matching.Observation with { AttemptedAt = product.Observation.AttemptedAt,
                            Problem = product.Observation.CheckProblem } }
                        : product
                    : matching;
                var comparison = listed.GetValueOrDefault(key) ?? productComparison;
                if (comparison is { Status: GogArchiveUpdateStatus.UpdateAvailable or GogArchiveUpdateStatus.OfferWithoutReceipt } &&
                    comparison.ObservedOffer is { } offered && cached is { Stale: false, Observation.Status: GogArchiveUpdateStatus.Current } &&
                    cached.Observation.Revision == GogArchiveOfferBasis.Revision(id, offered))
                    comparison = null;
                return new OverviewVariantRow(key.Item1, key.Item2, comparison, prior[key], cached, missing[key].ToArray());
            }).ToList();
            var installers = BuildInstallerSets(id, assignment, variants, cleanup, presence)
                .Where(installer => installer.Receipt is { } receipt
                    ? source.Preview?.RemovedGenerations.Contains(receipt.GenerationId) != true
                    : true)
                .ToArray();
            foreach (var installer in installers)
                if (installer.Receipt is { } receipt)
                    installer.ContentCheck = StoredIntegrityText(receipt, source.Content);
            var keys = variants.Select(variant => (variant.Platform, variant.Language)).ToHashSet();
            var archivedKeys = prior.Where(group => group.Any(receipt => !receipt.IsFullyRemoved))
                .Select(group => group.Key).Concat(missing.Select(group => group.Key)).ToHashSet();
            foreach (var set in installers.Where(set => !set.HasCompletedRemoval))
                if (Enum.TryParse<GogInstallPlatform>(set.Platform, out var platform))
                {
                    archivedKeys.Add((platform, set.Language));
                    if (keys.Add((platform, set.Language)))
                        variants.Add(new(platform, set.Language, productComparison, [], storedProduct, missing[(platform, set.Language)].ToArray()));
                }
            if (assignment != null)
                variants.RemoveAll(variant => variant.Platform != null && !archivedKeys.Contains((variant.Platform, variant.Language)));
            // Unknown-language historical sets stay in the local installer list, but
            // cannot diminish a confirmed current variant for the same platform.
            variants.RemoveAll(variant => variant.Language == null && variant.Platform != null &&
                !missing.Contains((variant.Platform, variant.Language)) && variants.Any(other => other.Platform == variant.Platform && other.Language != null &&
                    other.Status == GogArchiveUpdateStatus.Current));
            if (variants.Count == 0)
                variants.Add(new(null, null, productComparison, [], storedProduct, missing[(null, null)].ToArray()));
            else if (variants.Any(variant => variant.Platform != null) && !missing.Contains((null, null)) &&
                (productComparison != null || storedProduct != null))
                variants.RemoveAll(variant => variant.Platform == null && variant.Language == null);
            foreach (var installer in installers)
            {
                installer.AutomaticRemovalSuppressed = source.Preview?.Suppressions?.Contains(new(id, new(installer.Source, installer.Name))) == true;
                installer.Presence = installer.Receipt is { } receipt
                    ? presence.FirstOrDefault(set => set.Receipt?.GenerationId == receipt.GenerationId)
                    : presence.FirstOrDefault(set => set.Directory == installer.Reference?.Directory &&
                        set.File == installer.Reference?.FileName);
            }
            rows.Add(new(id, title, assignment?.RelativePath, parent == null ? title : Title(parent), parent ?? id,
                variants.OrderBy(row => row.Platform).ThenBy(row => row.Language, StringComparer.Ordinal).ToArray(), issuesByProduct[id].ToArray(),
                importIssues[id], installers, presence));
        }
        ct.ThrowIfCancellationRequested();
        var products = rows.OrderBy(row => row.Family, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.FamilyId, StringComparer.Ordinal).ThenByDescending(row => row.Id == row.FamilyId)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var families = rows.ToLookup(row => row.FamilyId, StringComparer.Ordinal);
        var findings = source.ChangedProducts == null
            ? BuildLocalFindings(source.Overview, presenceByProduct, source.LocalFindings, findingOwners!, unownedIssues!) : null;
        var localByProduct = findings?.ByProduct ?? source.PreviousFindings;
        var states = new Dictionary<OverviewProductRow, GameArchiveLocalState>(products.Length);
        var knownUpdates = 0;
        var affectedProducts = 0;
        var hasKnownStatus = false;
        var hasComparedOffers = false;
        foreach (var product in products)
        {
            ct.ThrowIfCancellationRequested();
            var state = EvaluateLocalState(product, localByProduct[product.Id], source.Content);
            states.Add(product, state);
            if (product.Registered && state is GameArchiveLocalState.Problem or GameArchiveLocalState.Incomplete) affectedProducts++;
            foreach (var variant in product.Variants)
            {
                if (variant.Status == GogArchiveUpdateStatus.UpdateAvailable) knownUpdates++;
                if (variant.Status != GogArchiveUpdateStatus.Unchecked) hasKnownStatus = true;
                if (variant.Status is GogArchiveUpdateStatus.Current or GogArchiveUpdateStatus.UpdateAvailable or
                    GogArchiveUpdateStatus.NotOffered or GogArchiveUpdateStatus.NotInAccount) hasComparedOffers = true;
            }
            // Prepare the common single-product rows before publishing the
            // snapshot. Family and filtered variants are built with live UI filters.
            if (prepareRows && product.Registered && product.Id == product.FamilyId && families[product.FamilyId].Count() == 1 &&
                !ReferenceEquals(preceding?.GetValueOrDefault(product.Id), product))
            {
                product.TableRow = new(product, columns, false, false, false, false, product.Variants, state);
                product.TableRow.GameRow(gameColumns);
            }
        }
        var languages = products.SelectMany(row => row.Variants.Select(variant => variant.Language)
            .Concat(row.InstallerSets.Select(set => set.Language))).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        return new(products, families, states, languages, source.ImportIssues, findings, knownUpdates, affectedProducts, hasKnownStatus, hasComparedOffers);

        string Title(string id) => byId.GetValueOrDefault(id)?.ProductTitle ?? account.GetValueOrDefault(id)?.Title ?? $"GOG {id}";
    }

    private static IReadOnlyList<OverviewGenerationRow> BuildInstallerSets(string productId, GogArchiveAssignment? assignment,
        IEnumerable<OverviewVariantRow> variants, Dictionary<string, GogArchiveCleanupRow> cleanup,
        IEnumerable<GogArchiveInstallerPresence> presence)
    {
        var documented = variants.SelectMany(v => v.Generations).ToArray();
        foreach (var row in documented) row.Cleanup = cleanup.GetValueOrDefault(row.Key);
        var files = documented.SelectMany(row => row.Receipt!.Files.Select(file => new GogArchiveInstallerReference(row.Receipt.SourceDirectory, file.RelativePath))).ToHashSet();
        var local = presence.Where(p => p.Receipt == null && p.File != null).ToLookup(p => new GogArchiveInstallerReference(p.Directory, p.File!));
        return documented.Concat((assignment?.BoundInstallers ?? []).Concat(local.Select(group => group.Key)).Distinct()
            .Where(reference => !files.Contains(reference)).Select(reference => new OverviewGenerationRow(reference, productId, assignment?.ProductTitle, local[reference].FirstOrDefault()))).ToArray();
    }

    internal static GameArchiveLocalState EvaluateLocalState(OverviewProductRow row, IEnumerable<GogArchiveLocalFinding> findings,
        IReadOnlyDictionary<(string Product, string Generation), StoredContent> content)
    {
        if (row.HasProblems || row.HasVerificationFindings ||
            findings.Any(finding => finding.Kind is not (GogArchiveLocalFindingKind.MissingInstaller or GogArchiveLocalFindingKind.MissingDirectory)) ||
            row.InstallerSets.Any(set => set.HasChangedMetadata || set.Receipt is { } receipt &&
                content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var check) &&
                !check.Stale && check.Observation.Parts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged)) ||
            row.Presence.Any(set => (set.File != null || set.Receipt != null) &&
                set.State is GogArchivePresenceState.Unassessable or GogArchivePresenceState.Unknown))
            return GameArchiveLocalState.Problem;
        if (findings.Any() || row.Presence.Any(set => set.State is GogArchivePresenceState.Incomplete or GogArchivePresenceState.Missing &&
            (set.File != null || set.Receipt != null)))
            return GameArchiveLocalState.Incomplete;
        return row.Presence.Count != 0 && row.Presence.All(set => set.State == GogArchivePresenceState.Complete)
            ? GameArchiveLocalState.Ok : GameArchiveLocalState.Unchecked;
    }

    internal sealed record LocalFindingsProjection(ILookup<string?, GogArchiveLocalFinding> ByProduct,
        ArchiveFindingRow[] Unassigned, ArchiveFindingRow[] Problems);

    private static LocalFindingsProjection BuildLocalFindings(GogArchiveOverview? overview, GogArchivePresence presence,
        IReadOnlyList<GogArchiveLocalFinding> localFindings, IReadOnlyDictionary<string, string> owners, IReadOnlyList<GogArchiveReceiptIssue> issues)
    {
        var current = (overview?.Manifest.Assignments ?? []).SelectMany(assignment =>
            presence[assignment.ProductId].SelectMany(set =>
                (set.MissingParts ?? []).Select(name => new GogArchiveLocalFinding(GogArchiveLocalFindingKind.MissingInstaller,
                    set.Directory == "." ? name : Path.Combine(set.Directory, name), assignment))
                .Concat(set.ReceiptProtection.Where(issue => issue.Kind == GogArchivePresenceIssueKind.ChangedFile && issue.File != null)
                    .Select(issue => new GogArchiveLocalFinding(GogArchiveLocalFindingKind.ChangedInstaller,
                        set.Directory == "." ? issue.File! : Path.Combine(set.Directory, issue.File!), assignment)))));
        var findings = localFindings.Concat(current)
            .DistinctBy(finding => (finding.Kind, finding.Path, finding.Assignment?.ProductId)).ToArray();
        var byOwner = findings.ToLookup(finding => finding.Assignment?.ProductId ??
            (finding.Kind == GogArchiveLocalFindingKind.Unreadable ? owners.GetValueOrDefault(finding.Path) : null),
            StringComparer.Ordinal);
        var unowned = byOwner[null];
        var unassigned = unowned.Where(finding =>
            finding.Kind == GogArchiveLocalFindingKind.InstallerCandidate).Select(DescribeFinding).ToArray();
        var installerFolders = unassigned.Select(row => RelativeParent(row.Path)).ToHashSet(StringComparer.Ordinal);
        var general = unowned.Where(finding => finding.Kind != GogArchiveLocalFindingKind.InstallerCandidate &&
            // An unassigned directory describes the same open sets already shown with their paths.
            (finding.Kind != GogArchiveLocalFindingKind.UnassignedDirectory || !installerFolders.Contains(finding.Path))).ToArray();
        var localPaths = findings.Select(finding => finding.Path).ToHashSet(StringComparer.Ordinal);
        var problems = general.Select(DescribeFinding).Concat(issues.Where(issue => !localPaths.Contains(issue.RelativePath))
            .DistinctBy(issue => issue.RelativePath).Select(issue =>
                new ArchiveFindingRow(DescribeIssue(issue), issue.RelativePath, FolderAdvice))).ToArray();
        return new(byOwner, unassigned, problems);
    }

    internal static string RelativeParent(string path) => Path.GetDirectoryName(path) is { Length: > 0 } dir ? dir : ".";

    internal static string DescribeIssue(GogArchiveReceiptIssue issue)
    {
        var path = Path.GetFileName(issue.RelativePath).StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(issue.RelativePath) : issue.RelativePath;
        var problem = GogArchiveStrings.Get("ReceiptProblem." + issue.Problem, issue.Problem.ToString());
        return string.IsNullOrEmpty(path) ? problem : problem + " · " + path;
    }

    private static string FolderAdvice => GogArchiveStrings.Get("Manager.FindingFolder",
        "Check the archive drive, the path and its access permissions, then run the local check again.");

    internal static ArchiveFindingRow DescribeFinding(GogArchiveLocalFinding finding) =>
        new(GogArchiveStrings.LocalFinding(finding), finding.Path, finding.Kind switch
        {
            GogArchiveLocalFindingKind.InstallerCandidate when finding.Assignment == null || finding.NeedsAssignment =>
                GogArchiveStrings.Get("Manager.FindingImport", "Review the selected file or set in the import assistant."),
            GogArchiveLocalFindingKind.InstallerCandidate when finding.Installer?.HasNumberingGap == true =>
                GogArchiveStrings.Get("Manager.FindingParts", "Check the set for missing or ambiguous numbered parts."),
            GogArchiveLocalFindingKind.InstallerCandidate =>
                GogArchiveStrings.Get("Manager.FindingVerify", "Verify this installer set to establish its package evidence."),
            GogArchiveLocalFindingKind.ChangedInstaller =>
                GogArchiveStrings.Get("Manager.FindingIntegrity", "Run an integrity check for the affected package receipt."),
            GogArchiveLocalFindingKind.MissingInstaller =>
                GogArchiveStrings.Get("Manager.FindingMissing", "Inspect the path or run a package integrity check if a receipt is available."),
            _ => FolderAdvice
        }) { Finding = finding };

    private static string StoredIntegrityText(GogArchivePackageReceipt receipt, IReadOnlyDictionary<(string Product, string Generation), StoredContent> content)
    {
        if (!content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var saved))
            return GogArchiveStrings.Get("Manager.IntegrityUnknown", "Contents not checked");
        var observation = saved.Observation;
        var outcome = observation.Parts.Length == 0
            ? GogArchiveStrings.Get("Integrity.Status." + observation.Status, observation.Status.ToString())
            : observation.Status == GogArchiveIntegrityStatus.Complete && observation.Parts.Length == receipt.Files.Length &&
                observation.Parts.All(part => part.Finding == GogArchiveIntegrityFinding.Match)
                ? GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed")
                : DescribeNonMatchingContent(observation);
        if (saved.Stale)
            outcome = saved.Historical
                ? GogArchiveStrings.Format("Manager.HistoricalContent", "Historical content result: {0}", outcome)
                : GogArchiveStrings.Format("Manager.StaleContent", "Outdated content result: {0}", outcome);
        var result = GogArchiveStrings.Format("Manager.CheckedAt", "{0} · checked {1:g}", outcome, observation.AttemptedAt.ToLocalTime());
        if (observation.SucceededAt is { } success && success != observation.AttemptedAt)
            result += " · " + GogArchiveStrings.Format("Manager.LastContentSuccess", "Last successful check {0:g}", success.ToLocalTime());
        return result;
    }

    private static string DescribeNonMatchingContent(GogArchiveContentObservation observation)
    {
        var findings = observation.Parts.Where(part => part != null && part.Finding != GogArchiveIntegrityFinding.Match)
            .Select(part => GogArchiveStrings.IntegrityFinding(part.Finding)).Distinct().ToArray();
        return findings.Length != 0 ? string.Join(" · ", findings) :
            GogArchiveStrings.Get("Integrity.Status." + observation.Status, observation.Status.ToString());
    }
}
