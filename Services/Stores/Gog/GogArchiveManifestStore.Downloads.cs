using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveDestination(DownloadSettings Settings, GogArchiveVolume Volume,
    GogArchiveProduct Product, GogArchiveProduct? BaseProduct, string RelativePath, bool Implicit = false,
    string? InstallPath = null)
{
    internal string FullPath => Path.GetFullPath(Path.Combine(Volume.Root, RelativePath));
}

internal sealed partial class GogArchiveManifestStore
{
    private const string VersionsDirectoryName = "Versions";

    private static string PublishedGenerationName(string product, GogInstallPlatform platform, string? version, string payloadRevision) =>
        $"{PrefixPathHelper.SanitizePrefixFolderName(GogInstallerFingerprint.NormalizeVersion(version))} " +
        $"({product}-{GogInstallerArchive.GetPlatformName(platform)}-{payloadRevision})";

    internal static bool IsManagedPublishedGeneration(GogArchivePackageReceipt receipt) =>
        receipt.Origin == GogArchiveReceiptOrigin.Downloaded && receipt.Pending == null &&
        receipt.SourceIdentity != null && IsPublishedGenerationPath(receipt);

    private static bool IsPublishedGenerationPath(GogArchivePackageReceipt receipt) => receipt.Layout switch
    {
        GogArchivePublicationLayout.Flat => receipt.SourceDirectory == receipt.Assignment.RelativePath,
        GogArchivePublicationLayout.SeparateDirectory => receipt.SourceDirectory != receipt.Assignment.RelativePath &&
            ParentOf(receipt.SourceDirectory) == receipt.Assignment.RelativePath,
        _ => IsLegacyGenerationPath(receipt)
    };

    private static bool IsLegacyGenerationPath(GogArchivePackageReceipt receipt) =>
        receipt.SourceDirectory == FromDirectory(FromDirectory(receipt.Assignment.RelativePath, VersionsDirectoryName),
            PublishedGenerationName(receipt.Assignment.ProductId, receipt.Platform, receipt.VersionLabel, receipt.PayloadRevision));

    private static bool OwnsGenerationDirectory(GogArchivePackageReceipt receipt) =>
        receipt.Layout != GogArchivePublicationLayout.Flat && IsPublishedGenerationPath(receipt);

    private static bool CanHaveRemovedGenerationDirectory(GogArchivePackageReceipt receipt) =>
        receipt.IsFullyRemoved && (IsManagedPublishedGeneration(receipt) && OwnsGenerationDirectory(receipt) ||
            receipt.RemovalHistory?.ManagedGeneration == true);

    internal async Task<GogArchiveDestination> ResolveDestinationAsync(DownloadSettings settings, GogArchiveVolume volume,
        GogArchiveProduct product, GogArchiveProduct? baseProduct, CancellationToken ct)
    {
        var plan = await PlanDirectoryAsync(settings, product, baseProduct, ct).ConfigureAwait(false);
        if (plan.RelativePath == null)
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveAssignmentRequired);
        volume.VerifyPath(volume.Root);
        return new(settings, volume, product, baseProduct, plan.RelativePath);
    }

    private static IEnumerable<(string Sha256, long Size)> ByteEvidence(GogArchivePackageReceipt value) => value.Files
        .Select(part => (part.Sha256, part.Size))
        .OrderBy(part => part.Sha256, StringComparer.Ordinal).ThenBy(part => part.Size);

    private static ImmutableArray<GogOriginalReplacement> ApprovedOriginalLinks(Archive archive,
        GogArchivePackageReceipt published, IReadOnlyList<GogArchivePackageReceipt> receipts, GogOriginalScope applicable,
        bool requireDirectPlan = false, bool requireReadableDecisions = false)
    {
        Dictionary<GogOriginalKey, GogOriginalDecision> decisions;
        try
        {
            decisions = ReadDecisions(archive, out var stamp);
            if (requireReadableDecisions && stamp == null)
                return default;
        }
        catch (Exception ex) when (IsFileError(ex) || ex is InvalidDataException)
        {
            return requireReadableDecisions ? default : [];
        }
        // A started (including completed or uncertain) file journal already owns this
        // revision. Later publications cannot move its remainder onto a different replacement.
        var pinned = receipts.SelectMany(r => r.OriginalPublications()).SelectMany(p =>
            p.Originals.Where(l => l.Progress != null || p.Completion == GogOriginalCompletion.ReviewedRemoval))
            .Select(l => l.Revision)
            .Concat(receipts.Select(r => r.Cleanup?.OriginalRevision).OfType<Guid>()).ToHashSet();
        return decisions.Values.Where(d => d.CanAuthorize && !pinned.Contains(d.Revision) &&
                (!requireDirectPlan || !d.DirectPlans.IsDefault && d.DirectPlans.Contains(applicable.Operation)) &&
                applicable.Claims.Any(c => c.Revision == d.Revision && c.ProductId == d.Key.ProductId && c.Variant == d.Variant))
            .Select(d => (Decision: d, Parts: d.Generation == null ? d.Parts : receipts.FirstOrDefault(r =>
                r.GenerationId == d.Generation)?.Files.Select(f => new GogOriginalPart(f.RelativePath, f.FileIdentity, f.Sha256))
                .ToImmutableArray() ?? []))
            .Where(x => !x.Parts.IsDefaultOrEmpty && !SameOriginalPayload(x.Parts, published))
            .Select(x => new GogOriginalReplacement(x.Decision.Revision, x.Decision.Key.Installer, x.Decision.Generation, x.Parts.Length))
            .ToImmutableArray();
    }

    // Inform the installation dialog using existing archive metadata. Installation still verifies the payload.
    internal Task<bool> HasQueuedInstallerAsync(DownloadSettings settings, string productId, string title,
        GogInstallPlatform platform, string revision, string payloadRevision) => Task.Run(async () =>
    {
        try
        {
            var volume = GogArchiveVolume.Validate(settings);
            using var archiveUse = HoldArchiveInstallerUse(volume);
            if (volume.ArchiveId != null)
            {
                using var archive = Open(volume);
                var manifest = Read(archive);
                if (manifest.Status == GogArchiveManifestStatus.Ready &&
                    manifest.Assignments.FirstOrDefault(entry => entry.ProductId == productId) is { } assignment)
                {
                    var receipts = new List<GogArchivePackageReceipt>();
                    var issues = new List<GogArchiveReceiptIssue>();
                    ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, CancellationToken.None);
                    foreach (var receipt in receipts.Where(item => item.Assignment.ProductId == productId &&
                        item.Platform == platform && item.PackageRevision == revision &&
                        !item.HasRemoval &&
                        (item.Evidence == GogArchiveReceiptEvidence.Provider ? revision : item.PayloadRevision) == payloadRevision))
                    {
                        using var source = archive.OpenDirectory(receipt.SourceDirectory);
                        if (source != null && MatchesFiles(archive, source, receipt, historicalReceipt: true) &&
                            IsCurrentReceiptAssignment(archive, manifest, receipt))
                            return true;
                    }
                    if (issues.Any(issue => issue.ProductId == productId || issue.ProductId == null))
                        return false;
                }
            }

            return await GogInstallerArchive.HasQueuedLegacyInstallerAsync(settings, volume,
                productId, title, platform, revision, payloadRevision).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    });

    internal void ValidateOrder(GogArchiveDestination destination, GogArchiveDownload order, CancellationToken ct)
    {
        if (!order.PinsPredecessors)
            return;
        destination.Volume.VerifyPath(destination.Volume.Root);
        using var archive = Open(destination.Settings);
        var snapshot = Read(archive);
        var assignment = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == order.Product.Id);
        if (assignment == null || assignment.RelativePath != order.RelativeDirectory)
            throw new GogArchiveOfferChanged();
        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, ct);
        if (issues.Any(issue => issue.Problem != GogArchiveReceiptProblem.PublicationPending))
            throw new GogArchiveOfferChanged();
        RequireUpdateBaseline(order, snapshot, assignment, receipts);
    }

    private static void RequireUpdateBaseline(GogArchiveDownload? order, GogArchiveManifestSnapshot snapshot,
        GogArchiveAssignment assignment, List<GogArchivePackageReceipt> receipts)
    {
        if (order is not { PinsPredecessors: true }) return;
        var variant = receipts.Where(receipt => SameBinding(receipt.Assignment, assignment) &&
            receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Platform == order.Platform &&
            receipt.Language == order.Language && IncludesInstaller(snapshot.Assignments, assignment,
                receipt.SourceDirectory, receipt.Files.Select(file => file.RelativePath))).ToArray();
        if (order.Generations.All(id => variant.Any(receipt => receipt.GenerationId == id))) return;
        // A selected game update may have already published this exact offer and
        // retired the predecessor before the independent archive order starts.
        // The normal publication/reuse path still verifies that package; a stale
        // baseline cannot supply new deletion authority.
        if (order.PublicationBased && variant.Count(receipt => !receipt.HasRemoval &&
            receipt.GroupId == order.GroupId && receipt.PackageRevision == order.ProviderRevision) == 1) return;
        throw new GogArchiveOfferChanged();
    }

    internal string[] DownloadedGenerationDirectories(GogArchiveDestination destination, GogInstallerPackage package,
        CancellationToken ct)
    {
        destination.Volume.VerifyPath(destination.Volume.Root);
        using var archive = Open(destination.Settings);
        var snapshot = Read(archive);
        var assignment = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == package.GameId);
        if (assignment == null || assignment.RelativePath != destination.RelativePath)
            return [];
        var receipts = new List<GogArchivePackageReceipt>();
        ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, [], ct);
        var revision = GogInstallerArchive.GetRevision(package);
        var names = GogInstallerArchive.GetSafeFileNames(package);
        return receipts.Where(receipt => !receipt.HasRemoval && SameBinding(receipt.Assignment, assignment) &&
            receipt.PackageRevision == revision && receipt.Platform == package.Platform &&
            IncludesInstaller(snapshot.Assignments, assignment, receipt.SourceDirectory, names))
            .Select(receipt => Path.GetFullPath(Path.Combine(archive.Root, receipt.SourceDirectory)))
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    internal async Task<string> PublishDownloadAsync(GogArchiveDestination destination, GogInstallerPackage package,
        GogDownloadedInstallerPackage downloaded, GogArchiveDownload? order, Func<bool>? accountCurrent, CancellationToken ct,
        Action<GogArchivePackageReceipt>? publishedReceipt = null, string? installedRevision = null,
        GogArchiveInstallAuthorization? installAuthorization = null, Guid? preparedOperation = null,
        Action<GogStagingArchiveProof>? confirmed = null, GogArchivePackageReceipt? confirmation = null,
        Action<GogArchivePublicationStep, string>? checkpoint = null, Action<GogStagingReceiptWrite>? stagingReceiptReplacing = null,
        bool publicationBased = false)
    {
        var names = GogInstallerArchive.GetSafeFileNames(package);
        if (package.GameId != destination.Product.Id || names.Any(name => !IsReceiptPart(name)) ||
            !names.Order(StringComparer.Ordinal).SequenceEqual(
                downloaded.DownloadedFiles.Select(Path.GetFileName).Order(StringComparer.Ordinal)))
            throw new IOException("The installer package does not match the archive assignment.");
        var payload = downloaded.LocalPayload ?? await GogInstallerPayload.CaptureAsync(package, downloaded.StagingDirectory, ct)
            .ConfigureAwait(false);
        var revision = GogInstallerArchive.GetRevision(package);
        if (payload.PackageRevision != revision || !names.SequenceEqual(payload.Files.Select(item => item.Name)))
            throw new IOException("The staged installer receipt does not match the requested package.");
        var entryName = Path.GetFileName(downloaded.EntryFilePath);
        var primary = names.Contains(entryName, StringComparer.Ordinal) && IsInstallerEntry(entryName)
            ? entryName : names.FirstOrDefault(IsInstallerEntry) ?? names[0];

        destination.Volume.VerifyPath(destination.Volume.Root);
        using var archive = Open(destination.Volume);
        using var lease = archive.TryLease() ?? throw new GogArchivePublicationDeferred(DownloadReason.ArchiveBusy);
        RequireCurrent();
        GogArchivePublication.RequirePersistentFileSystem(archive.Directory);
        var snapshot = Read(archive);
        if (snapshot.Status is not (GogArchiveManifestStatus.Ready or GogArchiveManifestStatus.Missing) ||
            snapshot.Status == GogArchiveManifestStatus.Missing && HasOrphanedArchiveReceipts(archive, ct))
            throw new GogArchiveOfferChanged();
        var implicitDestination = destination.Implicit && order == null;
        var plan = Plan(archive, snapshot, destination.Product, destination.BaseProduct, implicitDestination);
        if (plan.RelativePath is not { } target ||
            target != (order?.RelativeDirectory ?? destination.RelativePath) &&
            (!implicitDestination || plan.Kind == GogArchiveDirectoryPlanKind.New))
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveAssignmentRequired);
        try { GogInstallerArchive.EnsureSeparateFromInstallation(Path.Combine(archive.Root, target), destination.InstallPath); }
        catch (IOException) when (implicitDestination && target != destination.RelativePath)
        {
            throw new GogArchivePublicationDeferred(DownloadReason.ArchiveAssignmentRequired);
        }

        var assignment = snapshot.Assignments.FirstOrDefault(entry => entry.ProductId == package.GameId) ??
            new GogArchiveAssignment(package.GameId, destination.Product.Title, target, destination.Product.BaseProductId);
        var receipts = new List<GogArchivePackageReceipt>();
        var issues = new List<GogArchiveReceiptIssue>();
        ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, issues, ct);
        if (issues.Any(issue => issue.Problem != GogArchiveReceiptProblem.PublicationPending))
            throw new IOException("The GOG archive contains conflicting package metadata.");
        var pendingReceipts = issues.Select(issue => issue.Pending!).ToArray();
        RequireUpdateBaseline(order, snapshot, assignment, receipts);

        using var directory = archive.OpenDirectory(assignment.RelativePath) ??
            (plan.Kind == GogArchiveDirectoryPlanKind.New ? archive.Directory.CreateChildDirectory(assignment.RelativePath) :
                throw new IOException("The registered GOG archive directory is missing."));
        if (!snapshot.Assignments.Any(entry => entry.ProductId == assignment.ProductId))
        {
            var entries = snapshot.Assignments.Append(assignment);
            if (plan.Kind == GogArchiveDirectoryPlanKind.New && destination.BaseProduct is { } parent &&
                !snapshot.Assignments.Any(entry => entry.ProductId == parent.Id))
                entries = entries.Append(new GogArchiveAssignment(parent.Id, parent.Title, assignment.RelativePath));
            SaveAssignment(entries.OrderBy(entry => entry.ProductId, StringComparer.Ordinal).ToImmutableArray(),
                () =>
                {
                    RequireCurrent();
                    if (archive.FindDirectory(assignment.RelativePath) != directory.Identity)
                        throw new IOException("The GOG archive directory changed during registration.");
                });
            snapshot = Read(archive);
        }
        var provider = GogInstallerFingerprint.HasProviderIdentity(package) &&
            !string.IsNullOrWhiteSpace(package.Language);
        if (order != null && !provider)
            throw new GogArchiveOfferChanged();

        var active = receipts.Where(candidate => MatchesDownload(candidate) && !candidate.HasRemoval &&
            (confirmation == null || candidate.GenerationId == confirmation.GenerationId)).Take(2).ToArray();
        var interrupted = pendingReceipts.Where(MatchesDownload).Take(2).ToArray();
        if (active.Length > 1 || interrupted.Length > 1 || active.Length != 0 && interrupted.Length != 0)
            throw new GogArchiveOfferChanged();
        var prior = active.SingleOrDefault();
        var pendingReceipt = interrupted.SingleOrDefault();
        if (confirmation != null && (prior == null || prior.VerifiedUtc != confirmation.VerifiedUtc ||
            prior.SourceIdentity != confirmation.SourceIdentity || !prior.Files.SequenceEqual(confirmation.Files)))
            throw new GogArchiveOfferChanged();

        var localPayloadName = Path.GetFileName(GogInstallerPayload.ReceiptPath(".", revision));
        var storedNames = provider ? names : [.. names, localPayloadName];
        var selected = prior ?? pendingReceipt;
        var publicationLifecycle = selected?.UsesPublicationCleanup ??
            (publicationBased || order?.PublicationBased == true || installAuthorization?.PublicationBased == true);
        var source = selected?.SourceDirectory ?? SelectPublicationDirectory(snapshot, assignment, directory,
            package, payload.Revision, storedNames, receipts, pendingReceipts);
        var layout = selected?.Layout ?? (source == assignment.RelativePath
            ? GogArchivePublicationLayout.Flat : GogArchivePublicationLayout.SeparateDirectory);
        var allowHistoricalMountChange = selected != null && archive.Directory.ReadExtFileSystemBinding() != null;
        var freshPublication = prior == null && pendingReceipt == null;
        var priorStamp = prior == null ? null : directory.ObserveFile(prior.FileName);

        if (freshPublication)
            pendingReceipt = await StagePublicationAsync().ConfigureAwait(false);
        var publication = pendingReceipt?.Pending;
        var pendingStamp = pendingReceipt == null ? null : directory.ObserveFile(pendingReceipt.FileName);
        if (pendingReceipt != null)
        {
            if (pendingStamp == null || !freshPublication &&
                !SamePendingReceipt(ReadPackage(archive, directory, assignment.RelativePath, pendingReceipt.FileName).Receipt, pendingReceipt))
                throw new GogArchiveOfferChanged();
            // The previous run may have renamed the receipt without syncing its parent.
            if (!freshPublication)
                SynchronizeExistingMetadata(directory, pendingReceipt.FileName, pendingStamp.Value, verifyLocation: RequirePending);
            RequirePending();
            PublishParts(pendingReceipt);
        }

        using var final = archive.OpenDirectory(source) ?? throw new IOException("The published installer directory changed.");
        if ((prior ?? pendingReceipt)?.SourceIdentity is not { } expectedSource ||
            !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(expectedSource, final.Identity, allowHistoricalMountChange))
            throw new GogArchiveOfferChanged();

        var files = new List<GogArchiveReceiptPart>(names.Length);
        for (var index = 0; index < names.Length; index++)
        {
            RequireDirectories();
            var name = names[index];
            var expectedPart = (prior ?? pendingReceipt)!.Files.Single(file => file.RelativePath == name);
            files.Add(await VerifyPartAsync(final, index, expectedPart, syncFile: !freshPublication).ConfigureAwait(false));
        }
        var checkedAt = DateTimeOffset.UtcNow;
        LinuxFileSystemHelper.FileStamp? localPayloadStamp = null;
        if (!provider)
        {
            var before = final.ObserveFile(localPayloadName) ?? throw new IOException("The local installer receipt is missing.");
            if (publication?.LocalPayload is { } recorded && !MatchesStagedFile(recorded, before, moved: true))
                throw new GogArchiveOfferChanged();
            using var stream = final.OpenRegularFile(localPayloadName, FileMode.Open, FileAccess.Read, before.Identity, out _);
            var storedPayload = await GogInstallerPayload.ReadAsync(stream, ct).ConfigureAwait(false);
            if (storedPayload?.Revision != payload.Revision || final.ObserveOpenedFile(stream) != before)
                throw new IOException("The local installer receipt differs from the verified payload.");
            GogArchivePublication.FlushFile(stream, localPayloadName, null);
            if (final.ObserveFile(localPayloadName) != before)
                throw new IOException("The local installer receipt changed during publication.");
            localPayloadStamp = before;
        }
        GogArchivePublication.FlushDirectories(Path.Combine(archive.Root, source), final.Identity, ct, checkpoint, destination.Volume);

        if (!assignment.HasDirectoryScope)
        {
            var reference = new GogArchiveInstallerReference(source, primary);
            if (!assignment.BoundInstallers.Contains(reference))
                assignment = assignment with { InstallerSets = assignment.BoundInstallers.Add(reference) };
        }

        var next = snapshot.Assignments.Where(entry => entry.ProductId != assignment.ProductId).Append(assignment)
            .OrderBy(entry => entry.ProductId, StringComparer.Ordinal).ToImmutableArray();
        if (!IncludesInstaller(next, assignment, source, names))
            throw new GogArchiveOfferChanged();
        if (!snapshot.Assignments.SequenceEqual(next))
            SaveAssignment(next, RequireFiles);

        var receipt = prior == null
            ? publicationLifecycle
                ? pendingReceipt! with { Files = [.. files], SourceIdentity = final.Identity, Pending = null, Assignment = assignment, VerifiedUtc = checkedAt }
                : MakeReceipt(files, final.Identity, pending: null) with { PreparedByInstallation = freshPublication && provider ? preparedOperation : null }
            : prior with { Files = [.. files], SourceIdentity = final.Identity };
        var registered = Read(archive);
        RequireFiles();
        if (!IsCurrentAssignment(archive, registered, assignment))
            throw new GogArchiveOfferChanged();
        if (prior != null)
        {
            if (priorStamp is not { } expectedReceipt ||
                !MatchesPublishedPackage(prior, receipt, allowHistoricalMountChange) ||
                OwnsGenerationDirectory(prior) &&
                    !final.EnumerateNames().ToHashSet(StringComparer.Ordinal).SetEquals(storedNames))
                throw new IOException("A receipt for different installer files already exists.");
            SyncReceipt(prior.FileName, expectedReceipt, checkpoint);
        }
        else
        {
            RequirePending();
            SaveReceipt(publicationLifecycle ? receipt :
                WithApprovedOriginals(order == null ? WithReplacement(receipt, allowConsent: freshPublication) : receipt),
                expected: pendingStamp);
            RemoveEmptyStaging();
        }
        if (!publicationLifecycle && !publicationBased && order is { PinsPredecessors: true } &&
            directory.ObserveFile(receipt.FileName) is { } expected &&
            FindReceipt(archive, assignment.RelativePath, receipt.FileName) is
                { Origin: GogArchiveReceiptOrigin.Downloaded, Replaces.IsEmpty: true } stored &&
            (prior == null || stored.OriginalPublication == null ||
                order.Reason == GogArchiveDownloadReason.ManualVariantUpdate && stored.OriginalPublication.OriginalsOnly) &&
            stored.SourceIdentity == final.Identity && stored.GroupId == receipt.GroupId &&
            stored.Files.SequenceEqual(receipt.Files) && stored.PackageRevision == receipt.PackageRevision)
        {
            // Explicit updates keep the existing two-phase publication. Reused
            // receipts can document the link but cannot gain automatic authority.
            var linked = WithReplacement(stored, allowConsent: freshPublication);
            if (linked != stored)
                SaveReceipt(linked, expected);
        }
        RequireFiles();
        if (publishedReceipt != null)
            publishedReceipt(FindReceipt(archive, assignment.RelativePath, receipt.FileName) ??
                throw new IOException("The published GOG package receipt is unavailable."));
        var fullPath = Path.GetFullPath(Path.Combine(archive.Root, source));
        if (confirmed != null)
        {
            var marker = directory.ObserveFile(receipt.FileName) ?? throw new IOException("The published GOG package receipt changed.");
            if (confirmation != null && marker != priorStamp)
                throw new GogArchiveOfferChanged();
            confirmed(new(fullPath, final.Identity, revision, GogInstallerFingerprint.HasProviderIdentity(package) ? revision : payload.Revision,
                files.ToDictionary(file => file.RelativePath, file => file.FileIdentity, StringComparer.Ordinal),
                destination.Volume, Path.Combine(archive.Root, assignment.RelativePath, receipt.FileName), marker));
        }
        if (!publicationLifecycle && provider && (order is { Reason: GogArchiveDownloadReason.UpdateVariant } ||
                order == null && (installedRevision != null || installAuthorization != null)) &&
            receipts.Any(previous => previous.Files.Any(part => !part.RecordedFileIdentity.HasMode) && receipt.IsReplacementFor(previous)))
        {
            await ObservePredecessorModesAsync(archive, destination.Settings, registered, directory, assignment.RelativePath, receipt.FileName,
                receipts, order, installedRevision, RequireFiles, ct, stagingReceiptReplacing).ConfigureAwait(false);
        }
        if (checks != null &&
            VerifiedContent(prior ?? receipt, final.Identity, files.ToDictionary(file => file.RelativePath, file => file.FileIdentity,
                StringComparer.Ordinal), checkedAt) is { } observation)
            RecordArchiveCheckChanges(destination.Settings, archive, [assignment.RelativePath, source], observation);
        return fullPath;

        bool MatchesDownload(GogArchivePackageReceipt candidate) =>
            SameBinding(candidate.Assignment, assignment) && candidate.SourceIdentity != null &&
            candidate.Platform == package.Platform && candidate.PackageRevision == revision &&
            candidate.PayloadRevision == payload.Revision && candidate.GroupId == package.GroupId &&
            candidate.Language == (provider ? GogInstallerFingerprint.NormalizeLanguage(package.Language) : package.Language) &&
            candidate.Evidence == (provider ? GogArchiveReceiptEvidence.Provider : GogArchiveReceiptEvidence.LocalDownload) &&
            candidate.Files.Length == payload.Files.Length && payload.Files.All(part => candidate.Files.Any(file =>
                file.RelativePath == part.Name && file.Size == part.Size && file.Sha256 == part.Sha256));

        GogArchivePackageReceipt MakeReceipt(IReadOnlyCollection<GogArchiveReceiptPart> parts,
            LinuxFileSystemHelper.EntryIdentity identity, GogArchivePendingPublication? pending)
        {
            var receipt = new GogArchivePackageReceipt(publicationLifecycle ? GogArchivePackageReceipt.ArchiveLifecycleSchema :
                GogArchivePackageReceipt.PublicationSchema, archive.Id, string.Empty,
                assignment, source, package.Platform, provider ? GogInstallerFingerprint.NormalizeLanguage(package.Language) : package.Language,
                package.GroupId, package.Version, revision, payload.Revision, [.. parts],
                provider ? GogArchiveReceiptEvidence.Provider : GogArchiveReceiptEvidence.LocalDownload, DateTimeOffset.UtcNow,
                provider ? GogArchiveManagement.Confirmed : GogArchiveManagement.HistoricalRestricted,
                Origin: GogArchiveReceiptOrigin.Downloaded, SourceIdentity: identity, Layout: layout, Pending: pending);
            return receipt with { GenerationId = receipt.ComputeGenerationId() };
        }

        async Task<GogArchivePackageReceipt> StagePublicationAsync()
        {
            RequireDirectories();
            var temporary = ".incoming-" + Guid.NewGuid().ToString("N");
            using var staging = directory.CreateChildDirectory(temporary);
            var created = new List<(string Name, LinuxFileSystemHelper.EntryIdentity Identity)>();
            var keep = false;
            try
            {
                GogInstallSpaceService.EnsureDownloadCanFit(Path.Combine(archive.Root, assignment.RelativePath),
                    payload.Files.Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size)));
                var parts = new List<GogArchiveReceiptPart>(names.Length);
                for (var index = 0; index < names.Length; index++)
                {
                    RequireDirectories();
                    var name = names[index];
                    var expected = payload.Files[index];
                    var providerPart = package.Files[index];
                    checkpoint?.Invoke(GogArchivePublicationStep.CopyFile, name);
                    using (var input = GogInstallerArchive.OpenRead(downloaded.DownloadedFiles.Single(path => Path.GetFileName(path) == name)))
                    using (var output = staging.OpenRegularFile(name, FileMode.CreateNew, FileAccess.Write, null, out var identity))
                    {
                        created.Add((name, identity));
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                        GogArchivePublication.FlushFile(output, name, checkpoint);
                    }
                    if (staging.ObserveFile(name) is not { } staged || staged.Size != expected.Size ||
                        staged.Identity != created[^1].Identity)
                        throw new IOException("An installer part does not match verified staging.");
                    parts.Add(new(name, expected.Size, expected.Sha256, provider ? providerPart.Checksum!.Md5 : null,
                        provider ? providerPart.ExpectedSize : null, staged));
                }

                LinuxFileSystemHelper.FileStamp? local = null;
                if (!provider)
                {
                    using (var output = staging.OpenRegularFile(localPayloadName, FileMode.CreateNew, FileAccess.Write, null, out var identity))
                    {
                        created.Add((localPayloadName, identity));
                        JsonSerializer.Serialize(output, payload);
                        GogArchivePublication.FlushFile(output, localPayloadName, checkpoint);
                    }
                    local = staging.ObserveFile(localPayloadName) ?? throw new GogArchiveOfferChanged();
                    if (local.Value.Identity != created[^1].Identity)
                        throw new GogArchiveOfferChanged();
                }

                staging.Flush();
                directory.Flush();
                var pending = MakeReceipt(parts, layout == GogArchivePublicationLayout.Flat ? directory.Identity : staging.Identity,
                    new(temporary, staging.Identity, local));
                if (publicationLifecycle)
                    pending = WithPublicationReplacement(pending);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(pending, JsonOptions);
                if (bytes.Length > MaxReceiptBytes || !ValidateReceipt(pending, archive.Id, assignment.RelativePath, pending.FileName))
                    throw new IOException("The installer publication receipt is invalid or exceeds the archive limit.");
                var registered = Read(archive);
                void VerifyPlan()
                {
                    RequireDirectories();
                    if (!IsCurrentAssignment(archive, registered, assignment) ||
                        directory.ReadEntry(temporary, out _) != staging.Identity ||
                        parts.Any(part => staging.ObserveFile(part.RelativePath) != part.FileIdentity) ||
                        local != null && staging.ObserveFile(localPayloadName) != local ||
                        directory.ReadEntry(pending.FileName, out _) != null)
                        throw new GogArchiveOfferChanged();
                }

                VerifyPlan();
                // A failed directory sync after rename may already have exposed the intent.
                Write(archive, pending.FileName, null, bytes, () => keep = true, VerifyPlan, directory);
                return pending;
            }
            finally
            {
                if (!keep && directory.ReadEntry(temporary, out _) == staging.Identity)
                {
                    try
                    {
                        foreach (var (name, identity) in created)
                            staging.RemoveTemporary(name, identity);
                        directory.RemoveEmptyChildDirectory(temporary, staging.Identity);
                    }
                    catch (Exception ex) when (IsFileError(ex)) { }
                }
            }
        }

        void PublishParts(GogArchivePackageReceipt pending)
        {
            var plan = pending.Pending!;
            RequirePending();
            using var staging = directory.ReadEntry(plan.DirectoryName, out _) is { } current
                ? directory.OpenChildDirectory(plan.DirectoryName, current) : null;
            if (staging != null &&
                !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(plan.DirectoryIdentity, staging.Identity, allowHistoricalMountChange))
                throw new GogArchiveOfferChanged();
            var children = pending.Files.ToDictionary(part => part.RelativePath, part => part.FileIdentity, StringComparer.Ordinal);
            if (plan.LocalPayload is { } local)
                children.Add(localPayloadName, local);

            if (layout == GogArchivePublicationLayout.SeparateDirectory)
            {
                var name = Path.GetFileName(source);
                if (staging == null)
                {
                    // The single directory rename already completed. Both the directory and
                    // its payload are checked using the same persisted intent before commit.
                    using var published = archive.OpenDirectory(source);
                    if (published == null ||
                        !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(plan.DirectoryIdentity, published.Identity, allowHistoricalMountChange) ||
                        !published.EnumerateNames().ToHashSet(StringComparer.Ordinal).SetEquals(storedNames))
                        throw new GogArchiveOfferChanged();
                    return;
                }
                if (!staging.EnumerateNames().ToHashSet(StringComparer.Ordinal).SetEquals(storedNames) ||
                    children.Any(file => staging.ObserveFile(file.Key) is not { } stamp || !MatchesStagedFile(file.Value, stamp, moved: false)))
                    throw new GogArchiveOfferChanged();
                RequirePending();
                staging.Flush();
                directory.PublishNewDirectory(plan.DirectoryName, staging.Identity, name);
                foreach (var part in names)
                    checkpoint?.Invoke(GogArchivePublicationStep.PartPublished, part);
                return;
            }

            if (!GogArchiveRecordedFileStamp.MatchesArchiveIdentity(pending.SourceIdentity!.Value, directory.Identity, allowHistoricalMountChange))
                throw new GogArchiveOfferChanged();
            foreach (var (name, expected) in children)
            {
                if (staging?.ObserveFile(name) is { } prepared)
                {
                    if (!MatchesStagedFile(expected, prepared, moved: false) || directory.ReadEntry(name, out _) != null)
                        throw new GogArchiveOfferChanged();
                }
                else if (directory.ObserveFile(name) is not { } moved || !MatchesStagedFile(expected, moved, moved: true))
                    throw new GogArchiveOfferChanged();
            }
            if (staging == null)
                return; // Every part is already present with its recorded identity.

            // Publish data files before entry points, including a Windows setup executable.
            foreach (var name in storedNames.OrderBy(IsInstallerEntry).ThenBy(name => name == primary))
            {
                RequirePending();
                if (staging.ObserveFile(name) is { } before)
                {
                    if (!MatchesStagedFile(children[name], before, moved: false))
                        throw new GogArchiveOfferChanged();
                    staging.MoveEntryTo(name, directory, name);
                    checkpoint?.Invoke(GogArchivePublicationStep.PartPublished, name);
                }
            }
            staging.Flush();
        }

        bool MatchesStagedFile(LinuxFileSystemHelper.FileStamp recorded, LinuxFileSystemHelper.FileStamp current, bool moved) =>
            GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recorded.Identity, current.Identity, allowHistoricalMountChange) &&
            recorded with { Identity = current.Identity,
                ChangeSeconds = moved ? current.ChangeSeconds : recorded.ChangeSeconds,
                ChangeNanoseconds = moved ? current.ChangeNanoseconds : recorded.ChangeNanoseconds } == current;

        void RequirePending()
        {
            RequireDirectories();
            if (pendingReceipt == null || pendingStamp == null || directory.ObserveFile(pendingReceipt.FileName) != pendingStamp)
                throw new GogArchiveOfferChanged();
        }

        void SyncReceipt(string name, LinuxFileSystemHelper.FileStamp expected,
            Action<GogArchivePublicationStep, string>? syncCheckpoint)
        {
            using var stream = directory.OpenRegularFile(name, FileMode.Open, FileAccess.Read, expected.Identity, out _);
            if (directory.ObserveOpenedFile(stream) != expected)
                throw new GogArchiveOfferChanged();
            GogArchivePublication.FlushFile(stream, name, syncCheckpoint);
            syncCheckpoint?.Invoke(GogArchivePublicationStep.SyncDirectory, Path.Combine(archive.Root, assignment.RelativePath));
            directory.Flush();
            if (directory.ObserveFile(name) != expected)
                throw new GogArchiveOfferChanged();
        }

        void RemoveEmptyStaging()
        {
            if (layout != GogArchivePublicationLayout.Flat || publication == null)
                return;
            try
            {
                RequireDirectories();
                if (directory.ReadEntry(publication.DirectoryName, out _) is not { } identity ||
                    !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(publication.DirectoryIdentity, identity, allowHistoricalMountChange))
                    return;
                using var staging = directory.OpenChildDirectory(publication.DirectoryName, identity);
                if (staging.EnumerateNames().Any())
                    return;
                directory.RemoveEmptyChildDirectory(publication.DirectoryName, identity);
                directory.Flush();
            }
            catch (Exception ex) when (IsFileError(ex)) { }
        }

        GogArchivePackageReceipt WithApprovedOriginals(GogArchivePackageReceipt published)
        {
            var scope = order != null ? order.OriginalScope : installAuthorization?.OriginalScope;
            if (scope == null || !scope.IsValid || !freshPublication || !provider ||
                published.GroupId is not { Length: > 0 } group || destination.Settings.CleanupConsentFor(archive.Id) is not { } consent ||
                (order != null ? order.CleanupConsent != consent : installAuthorization?.Matches(destination.Settings, archive.Id) != true))
                return published;
            var applicable = scope.For(assignment.ProductId, new(published.Platform, published.Language!, group));
            if (installAuthorization?.Completion == GogOriginalCompletion.ReappliedDlc &&
                (assignment.BaseProductId == null || assignment.BaseProductId != destination.Product.BaseProductId))
                return published;
            if (applicable == null || receipts.Any(r => r.Origin == GogArchiveReceiptOrigin.Downloaded &&
                r.Assignment.ProductId == assignment.ProductId && r.Platform == published.Platform &&
                r.Language == published.Language && r.GroupId == group && ByteEvidence(r).SequenceEqual(ByteEvidence(published))))
                return published;
            var links = ApprovedOriginalLinks(archive, published, receipts, applicable,
                requireDirectPlan: order == null && installAuthorization?.Completion == GogOriginalCompletion.DirectInstallation);
            if (links.IsEmpty) return published;
            var completion = order != null ? GogOriginalCompletion.ArchiveOrder : installAuthorization!.Completion;
            var operation = order != null ? order.CleanupInstallation :
                completion == GogOriginalCompletion.QueuedDownload ? null : installAuthorization!.Operation;
            return published with
            {
                OriginalPublication = new(scope.Operation, completion, links, OriginalsOnly: scope.OriginalsOnly),
                CleanupConsent = consent,
                InstallCleanup = completion == GogOriginalCompletion.QueuedDownload ? published.InstallCleanup :
                    operation is { } op ? new(op) : null
            };
        }

        GogArchivePackageReceipt WithPublicationReplacement(GogArchivePackageReceipt published)
        {
            if (!provider || order != null && order.Reason != GogArchiveDownloadReason.UpdateVariant)
                return published;
            // Only a unique active tip of the same provider variant can be
            // replaced. An explicit provider update pins that tip; otherwise
            // require a provably newer version of the same variant.
            var variant = receipts.Where(candidate => SameBinding(candidate.Assignment, assignment) &&
                candidate.Platform == published.Platform && candidate.Language == published.Language &&
                candidate.GroupId == published.GroupId && candidate.Evidence == GogArchiveReceiptEvidence.Provider).ToArray();
            // An older retained version with the same bytes is evidence of a
            // possible provider rollback even if the offer's display label changed.
            if (variant.Any(candidate => ByteEvidence(candidate).SequenceEqual(ByteEvidence(published))))
                return published;
            var byGeneration = variant.ToDictionary(candidate => candidate.GenerationId, StringComparer.Ordinal);
            var replaced = variant.SelectMany(candidate => candidate.Replaces.Where(link =>
                byGeneration.TryGetValue(link.GenerationId, out var previous) &&
                link == GogArchivePredecessor.From(previous) && candidate.IsReplacementFor(previous)))
                .Select(link => link.GenerationId).ToHashSet(StringComparer.Ordinal);
            var tips = variant.Where(candidate => !candidate.IsFullyRemoved && !replaced.Contains(candidate.GenerationId)).Take(2).ToArray();
            if (tips is not [var previous] || previous.HasRemoval || previous.Pending != null ||
                previous.Origin is not (GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted) ||
                !published.IsReplacementFor(previous) || KnownNonNewerVersion(published, previous) ||
                !HasNewerVersion(published, previous) ||
                order != null && !order.Generations.Contains(previous.GenerationId) ||
                !IncludesInstaller(snapshot.Assignments, assignment, previous.SourceDirectory,
                    previous.Files.Select(part => part.RelativePath)))
                return published;

            var linked = published with { Predecessors = [GogArchivePredecessor.From(previous)] };
            var captured = order != null ? order.CleanupConsent :
                installAuthorization?.Matches(destination.Settings, archive.Id) == true ? installAuthorization.Consent : null;
            if (captured == null || captured != destination.Settings.CleanupConsentFor(archive.Id))
                return linked;
            var imported = order != null ? order.ImportedCleanupConsent : installAuthorization?.ImportedCleanupConsent;
            var approvedImport = previous.Origin == GogArchiveReceiptOrigin.Adopted ?
                CaptureImportedCleanup(archive, destination.Settings, published, [previous], imported) : null;
            if (previous.Origin == GogArchiveReceiptOrigin.Adopted && approvedImport == null)
                return linked;
            return linked with
            {
                CleanupConsent = captured,
                ImportedCleanupConsent = approvedImport,
                DownloadCompletion = new(Guid.ParseExact(published.Pending!.DirectoryName.AsSpan(".incoming-".Length), "N"),
                    [previous.GenerationId])
            };
        }

        GogArchivePackageReceipt WithReplacement(GogArchivePackageReceipt published, bool allowConsent = true)
        {
            // The verified files are already durable. Record the links and the
            // authorization together with the new receipt, including on restart.
            if (order is not { PinsPredecessors: true } &&
                installedRevision == null && installAuthorization == null)
                return published;
            // Older edges already document earlier generations of the explicitly selected variant.
            var replaced = receipts.Where(candidate => published.IsReplacementFor(candidate))
                .SelectMany(candidate => candidate.Replaces).Select(link => link.GenerationId).ToHashSet(StringComparer.Ordinal);
            var predecessors = receipts.Where(candidate => !replaced.Contains(candidate.GenerationId) &&
                    published.IsReplacementFor(candidate) && (order is { PinsPredecessors: true } update
                        ? update.Generations.Contains(candidate.GenerationId)
                        : order == null && (installedRevision == null || candidate.PackageRevision == installedRevision) &&
                            !ByteEvidence(published).SequenceEqual(ByteEvidence(candidate)) &&
                            candidate.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted &&
                            candidate.Cleanup?.HasRemoval != true &&
                            IncludesInstaller(snapshot.Assignments, assignment, candidate.SourceDirectory,
                                candidate.Files.Select(part => part.RelativePath))))
                .ToArray();
            if (predecessors.Length == 0 || order == null && (predecessors.Length != 1 ||
                installedRevision == null && !HasNewerVersion(published, predecessors[0])))
                return published;

            if (order is { Reason: GogArchiveDownloadReason.ManualVariantUpdate })
                return predecessors is [var predecessor] && !predecessor.HasRemoval &&
                    predecessor.Origin is GogArchiveReceiptOrigin.Downloaded or GogArchiveReceiptOrigin.Adopted &&
                    !ByteEvidence(published).SequenceEqual(ByteEvidence(predecessor))
                    ? published with { Predecessors = [GogArchivePredecessor.From(predecessor)] }
                    : published;

            var originalScope = order != null ? order.OriginalScope : installAuthorization?.OriginalScope;
            var currentConsent = allowConsent && originalScope?.OriginalsOnly != true ? destination.Settings.CleanupConsentFor(archive.Id) : null;
            var consent = order != null ? order.CleanupConsent :
                installAuthorization?.Matches(destination.Settings, archive.Id) == true ? installAuthorization.Consent : null;
            var installation = order != null ? order.CleanupInstallation : installAuthorization?.Operation;
            var importedConsent = order != null ? order.ImportedCleanupConsent :
                installedRevision != null ? installAuthorization?.ImportedCleanupConsent : null;
            return published with
            {
                Predecessors = predecessors.Select(GogArchivePredecessor.From).ToImmutableArray(),
                CleanupConsent = consent == currentConsent ? currentConsent : published.CleanupConsent,
                ImportedCleanupConsent = currentConsent != null && consent == currentConsent
                    ? CaptureImportedCleanup(archive, destination.Settings, published, predecessors, importedConsent)
                    : published.ImportedCleanupConsent,
                InstallCleanup = consent != null && consent == currentConsent && installation is { } operation
                    ? new(operation) : published.InstallCleanup
            };
        }

        void SaveReceipt(GogArchivePackageReceipt value, LinuxFileSystemHelper.FileStamp? expected)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            if (bytes.Length > MaxReceiptBytes || !ValidateReceipt(value, archive.Id, assignment.RelativePath, value.FileName))
                throw new IOException("The GOG installer package receipt is invalid or exceeds the archive limit.");
            Write(archive, value.FileName, expected?.Identity, bytes, () => { }, () =>
            {
                RequireFiles();
                if (!IsCurrentAssignment(archive, registered, assignment) ||
                    directory.ObserveFile(value.FileName) != expected)
                    throw new GogArchiveOfferChanged();
            }, directory, stagingReceiptReplacing == null || expected == null ? null : prepared =>
            {
                if (directory.ObserveFile(value.FileName) != expected)
                    throw new GogArchiveOfferChanged();
                stagingReceiptReplacing(new(GogArchiveTarget.Capture(destination.Settings), FromDirectory(assignment.RelativePath, value.FileName),
                    directory, expected.Value, prepared, bytes));
            });
        }

        void RequireCurrent()
        {
            ct.ThrowIfCancellationRequested();
            destination.Volume.VerifyPath(archive.Root);
            archive.VerifyLease();
            if (accountCurrent?.Invoke() == false)
                throw new System.Net.Http.HttpRequestException("The GOG account changed.", null, System.Net.HttpStatusCode.Unauthorized);
        }

        void RequireDirectories()
        {
            RequireCurrent();
            if (archive.FindDirectory(assignment.RelativePath) != directory.Identity)
                throw new IOException("The GOG archive directory changed during publication.");
        }

        void RequireFiles()
        {
            RequireDirectories();
            if (archive.FindDirectory(source) != final.Identity ||
                files.Any(file => final.ObserveFile(file.RelativePath) != file.FileIdentity) ||
                localPayloadStamp != null && final.ObserveFile(localPayloadName) != localPayloadStamp)
                throw new IOException("An installer file changed during archive publication.");
        }

        void SaveAssignment(ImmutableArray<GogArchiveAssignment> entries, Action verify)
        {
            var manifest = WithAssignments(snapshot, archive.Id, entries);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
            if (bytes.Length > MaxManifestBytes || Validate(archive, manifest) != GogArchiveManifestStatus.Ready)
                throw new IOException("The new GOG archive assignment conflicts with the manifest.");
            if (snapshot.Document != null)
            {
                var backup = archive.Directory.ReadRegularFile(GogArchiveManifest.BackupName);
                if (backup != null && ReadDocument(archive, GogArchiveManifest.BackupName).Status is
                    GogArchiveManifestStatus.UnsupportedVersion or GogArchiveManifestStatus.ArchiveMismatch)
                    throw new IOException("The GOG archive backup is protected.");
                Write(archive, GogArchiveManifest.BackupName, backup,
                    JsonSerializer.SerializeToUtf8Bytes(snapshot.Document, JsonOptions), () => { });
            }
            Write(archive, GogArchiveManifest.FileName, snapshot.PrimaryIdentity, bytes, () => { }, () =>
            {
                verify();
                if (ReadDocument(archive, GogArchiveManifest.FileName).Identity != snapshot.PrimaryIdentity)
                    throw new IOException("The GOG archive manifest changed during publication.");
            });
        }

        async Task<GogArchiveReceiptPart> VerifyPartAsync(LinuxFileSystemHelper.DirectoryHandle location, int index,
            GogArchiveReceiptPart recorded, bool syncFile)
        {
            var name = names[index];
            var before = location.ObserveFile(name) ?? throw new IOException("An installer part is missing.");
            var expected = payload.Files[index];
            if (before.Size != expected.Size || (prior != null
                ? !recorded.RecordedFileIdentity.MatchesArchiveObservation(before, allowHistoricalMountChange)
                : !MatchesStagedFile(recorded.FileIdentity, before, moved: true)))
                throw new IOException("An installer part does not match verified staging.");
            var part = package.Files[index];
            using var stream = location.OpenRegularFile(name, FileMode.Open, FileAccess.Read, before.Identity, out _);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
            (string Sha256, string? Md5)? digests;
            try
            {
                digests = await ReadFileDigestsAsync(stream, expected.Size, buffer, _ => { }, ct, includeMd5: provider)
                    .ConfigureAwait(false);
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
            if (digests is not { } actual || actual.Sha256 != expected.Sha256)
                throw new IOException("An installer part does not match verified staging.");
            if (provider && (part.ExpectedSize is { } size && size != before.Size || actual.Md5 != part.Checksum!.Md5))
                throw new GogInstallerChecksumException("The copied installer part failed GOG verification.", true);
            if (syncFile)
                GogArchivePublication.FlushFile(stream, name, checkpoint);
            if (location.ObserveOpenedFile(stream) != before || location.ObserveFile(name) != before)
                throw new IOException("An installer part changed during verification.");
            return new(name, expected.Size, expected.Sha256, provider ? part.Checksum!.Md5 : null,
                provider ? part.ExpectedSize : null, before);
        }
    }

    private static bool MatchesPublishedPackage(GogArchivePackageReceipt prior, GogArchivePackageReceipt current,
        bool allowHistoricalMountChange)
    {
        if (prior.ArchiveId != current.ArchiveId || !SameBinding(prior.Assignment, current.Assignment) ||
            prior.Platform != current.Platform || prior.Language != current.Language || prior.GroupId != current.GroupId ||
            prior.VersionLabel != current.VersionLabel || prior.PackageRevision != current.PackageRevision ||
            prior.PayloadRevision != current.PayloadRevision || prior.GenerationId != current.GenerationId ||
            prior.SourceDirectory != current.SourceDirectory ||
            prior.SourceIdentity is not { } recordedSource || current.SourceIdentity is not { } currentSource ||
            !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recordedSource, currentSource, allowHistoricalMountChange) ||
            prior.Evidence != current.Evidence || prior.HasRemoval || prior.Files.Length != current.Files.Length)
            return false;

        return prior.Files.Zip(current.Files).All(pair =>
        {
            var (recorded, observed) = pair;
            return recorded.RecordedFileIdentity.MatchesArchiveObservation(observed.FileIdentity, allowHistoricalMountChange) &&
                recorded == observed with { RecordedFileIdentity = recorded.RecordedFileIdentity };
        });
    }
}
