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
        receipt.Origin == GogArchiveReceiptOrigin.Downloaded && receipt.SourceIdentity != null && IsPublishedGenerationPath(receipt);

    private static bool IsPublishedGenerationPath(GogArchivePackageReceipt receipt) =>
        receipt.SourceDirectory == FromDirectory(FromDirectory(receipt.Assignment.RelativePath, VersionsDirectoryName),
            PublishedGenerationName(receipt.Assignment.ProductId, receipt.Platform, receipt.VersionLabel, receipt.PayloadRevision));

    private static bool CanHaveRemovedGenerationDirectory(GogArchivePackageReceipt receipt) =>
        receipt.IsFullyRemoved && (IsManagedPublishedGeneration(receipt) ||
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
            if (volume.ArchiveId != null)
            {
                using var archive = Open(volume);
                var manifest = Read(archive);
                if (manifest.Status == GogArchiveManifestStatus.Ready &&
                    manifest.Assignments.FirstOrDefault(entry => entry.ProductId == productId) is { } assignment)
                {
                    var receipts = new List<GogArchivePackageReceipt>();
                    ReadPackagesInDirectory(archive, assignment.RelativePath, receipts, [], CancellationToken.None);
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
                }
            }

            return await GogInstallerArchive.HasQueuedLegacyInstallerAsync(settings, volume,
                productId, title, platform, revision, payloadRevision).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsFileError(ex)) { return false; }
    });

    internal void ValidateOrder(GogArchiveDestination destination, GogArchiveDownload order, CancellationToken ct)
    {
        if (order.Reason != GogArchiveDownloadReason.UpdateVariant)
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
        if (issues.Count != 0)
            throw new GogArchiveOfferChanged();
        RequireUpdateBaseline(order, snapshot, assignment, receipts);
    }

    private static void RequireUpdateBaseline(GogArchiveDownload? order, GogArchiveManifestSnapshot snapshot,
        GogArchiveAssignment assignment, List<GogArchivePackageReceipt> receipts)
    {
        if (order is { Reason: GogArchiveDownloadReason.UpdateVariant } && !order.Generations.All(id =>
                receipts.Any(receipt => receipt.GenerationId == id && SameBinding(receipt.Assignment, assignment) &&
                    receipt.Evidence == GogArchiveReceiptEvidence.Provider && receipt.Platform == order.Platform &&
                    receipt.Language == order.Language && IncludesInstaller(snapshot.Assignments, assignment,
                        receipt.SourceDirectory, receipt.Files.Select(file => file.RelativePath)))))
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
        Action<GogArchivePublicationStep, string>? checkpoint = null)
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
        if (issues.Count > 0)
            throw new IOException("The GOG archive contains conflicting package metadata.");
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
        using var versions = directory.ReadEntry(VersionsDirectoryName, out _) is { } versionsEntry
            ? directory.OpenChildDirectory(VersionsDirectoryName, versionsEntry)
            : confirmation == null ? directory.CreateChildDirectory(VersionsDirectoryName) : throw new GogArchiveOfferChanged();
        var generation = PublishedGenerationName(package.GameId, package.Platform, package.Version, payload.Revision);
        var source = FromDirectory(FromDirectory(assignment.RelativePath, VersionsDirectoryName), generation);
        var provider = GogInstallerFingerprint.HasProviderIdentity(package) &&
            !string.IsNullOrWhiteSpace(package.Language);
        if (order != null && !provider)
            throw new GogArchiveOfferChanged();

        var files = new List<GogArchiveReceiptPart>(names.Length);
        var existingGeneration = versions.ReadEntry(generation, out _);
        var allowHistoricalMountChange = existingGeneration != null && archive.Directory.ReadExtFileSystemBinding() != null;
        if (confirmation != null && (confirmation.SourceDirectory != source ||
            confirmation.SourceIdentity is not { } recorded || existingGeneration is not { } observed ||
            !GogArchiveRecordedFileStamp.MatchesArchiveIdentity(recorded, observed, allowHistoricalMountChange)))
            throw new GogArchiveOfferChanged();
        var localPayloadName = Path.GetFileName(GogInstallerPayload.ReceiptPath(".", revision));
        if (existingGeneration is { } existing)
        {
            using var previous = versions.OpenChildDirectory(generation, existing);
            for (var index = 0; index < names.Length; index++)
                files.Add(await VerifyPartAsync(previous, index).ConfigureAwait(false));
            if (!provider)
            {
                var before = previous.ObserveFile(localPayloadName) ?? throw new IOException("The local installer receipt is missing.");
                using var stream = previous.OpenRegularFile(localPayloadName, FileMode.Open, FileAccess.Read, before.Identity, out _);
                var storedPayload = await GogInstallerPayload.ReadAsync(stream, ct).ConfigureAwait(false);
                if (storedPayload?.Revision != payload.Revision || previous.ObserveOpenedFile(stream) != before)
                    throw new IOException("The local installer receipt differs from the verified payload.");
                GogArchivePublication.FlushFile(stream, localPayloadName, null);
                if (previous.ObserveFile(localPayloadName) != before)
                    throw new IOException("The local installer receipt changed during publication.");
            }
        }
        else
        {
            var temporary = ".incoming-" + Guid.NewGuid().ToString("N");
            using var pending = versions.CreateChildDirectory(temporary);
            var created = new List<(string Name, LinuxFileSystemHelper.EntryIdentity Identity)>();
            var published = false;
            try
            {
                GogInstallSpaceService.EnsureDownloadCanFit(Path.Combine(archive.Root, source), payload.Files
                    .Aggregate(0L, (sum, file) => StoreDiskSpaceHelper.SaturatingAdd(sum, file.Size)));
                for (var index = 0; index < names.Length; index++)
                {
                    RequireCurrent();
                    var name = names[index];
                    using (var input = GogInstallerArchive.OpenRead(downloaded.DownloadedFiles.Single(file => Path.GetFileName(file) == name)))
                    using (var output = pending.OpenRegularFile(name, FileMode.CreateNew, FileAccess.Write, null, out var identity))
                    {
                        created.Add((name, identity));
                        await input.CopyToAsync(output, ct).ConfigureAwait(false);
                        GogArchivePublication.FlushFile(output, name, null);
                    }
                    files.Add(await VerifyPartAsync(pending, index).ConfigureAwait(false));
                }

                // Preserve prepared payload compatibility when GOG does not provide whole-file checksums.
                if (!provider)
                {
                    using var output = pending.OpenRegularFile(localPayloadName, FileMode.CreateNew, FileAccess.Write, null, out var identity);
                    created.Add((localPayloadName, identity));
                    JsonSerializer.Serialize(output, payload);
                    GogArchivePublication.FlushFile(output, localPayloadName, null);
                }

                pending.Flush();
                RequireDirectories();
                versions.PublishNewDirectory(temporary, pending.Identity, generation);
                published = true;
            }
            finally
            {
                try
                {
                    if (!published && versions.ReadEntry(temporary, out _) == pending.Identity)
                    {
                        foreach (var (name, identity) in created)
                            pending.RemoveTemporary(name, identity);
                        versions.RemoveEmptyChildDirectory(temporary, pending.Identity);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }

        using var final = archive.OpenDirectory(source) ?? throw new IOException("The published installer directory changed.");
        // A directory rename preserves file identities; capture the final stamps for the receipt.
        for (var index = 0; index < files.Count; index++)
            if (final.ObserveFile(names[index]) is not { } current || current != files[index].FileIdentity)
                throw new IOException("A published installer file changed.");
        GogArchivePublication.FlushDirectories(Path.Combine(archive.Root, source), final.Identity, ct, checkpoint, destination.Volume);

        if (!assignment.HasDirectoryScope)
        {
            var primary = names.FirstOrDefault(name => Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".sh" or ".run") ?? names[0];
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

        var receipt = provider ? GogArchivePackageReceipt.Create(archive.Id, assignment, source,
            new GogArchivePackageResult(destination.Product, new(package.Platform, GogInstallerFingerprint.NormalizeLanguage(package.Language),
                package.GroupId, package.Version, files.Select(file =>
                    new GogArchiveFileMetadata(null, file.RelativePath, file.ProviderSize, file.ProviderMd5)).ToArray()),
                GogArchiveEvidence.Current, files.Select(file =>
                    new GogArchivePartResult(file.RelativePath, GogArchivePartStatus.Verified, file.Sha256, file.FileIdentity)).ToArray())) :
            new(GogArchivePackageReceipt.CurrentSchema, archive.Id, string.Empty, assignment, source, package.Platform,
                package.Language, package.GroupId, package.Version, revision, payload.Revision, files.ToImmutableArray(),
                GogArchiveReceiptEvidence.LocalDownload, DateTimeOffset.UtcNow, GogArchiveManagement.HistoricalRestricted);
        receipt = receipt with
        {
            GenerationId = receipt.ComputeGenerationId(), Origin = GogArchiveReceiptOrigin.Downloaded, SourceIdentity = final.Identity,
            PreparedByInstallation = existingGeneration == null && provider ? preparedOperation : null
        };
        if (!ValidateReceipt(receipt, archive.Id, assignment.RelativePath, receipt.FileName))
            throw new IOException("The installer package receipt is incomplete.");
        var registered = Read(archive);
        RequireFiles();
        if (!IsCurrentAssignment(archive, registered, assignment))
            throw new GogArchiveOfferChanged();
        var priorStamp = directory.ObserveFile(receipt.FileName);
        var prior = FindReceipt(archive, assignment.RelativePath, receipt.FileName);
        if (confirmation != null && (prior == null || prior.VerifiedUtc != confirmation.VerifiedUtc ||
            prior.GenerationId != confirmation.GenerationId || prior.SourceIdentity != confirmation.SourceIdentity ||
            !prior.Files.SequenceEqual(confirmation.Files)))
            throw new GogArchiveOfferChanged();
        if (prior != null)
        {
            if (priorStamp is not { } expectedReceipt ||
                !MatchesPublishedPackage(prior, receipt, allowHistoricalMountChange) ||
                !final.EnumerateNames().ToHashSet(StringComparer.Ordinal).SetEquals(provider ? names : [.. names, localPayloadName]))
                throw new IOException("A receipt for different installer files already exists.");
            using var stream = directory.OpenRegularFile(receipt.FileName, FileMode.Open, FileAccess.Read, expectedReceipt.Identity, out _);
            if (directory.ObserveOpenedFile(stream) != expectedReceipt)
                throw new IOException("The installer package receipt changed before synchronization.");
            GogArchivePublication.FlushFile(stream, receipt.FileName, checkpoint);
            checkpoint?.Invoke(GogArchivePublicationStep.SyncDirectory, Path.Combine(archive.Root, assignment.RelativePath));
            directory.Flush();
            if (directory.ObserveFile(receipt.FileName) != expectedReceipt)
                throw new IOException("The installer package receipt changed during synchronization.");
        }
        else
            SaveReceipt(WithApprovedOriginals(order == null ? WithReplacement(receipt) : receipt), expected: null);
        if (order is { Reason: GogArchiveDownloadReason.UpdateVariant } &&
            directory.ObserveFile(receipt.FileName) is { } expected &&
            FindReceipt(archive, assignment.RelativePath, receipt.FileName) is
                { Origin: GogArchiveReceiptOrigin.Downloaded, Replaces.IsEmpty: true } stored &&
            (prior == null || stored.OriginalPublication == null) && stored.SourceIdentity == final.Identity && stored.GroupId == receipt.GroupId &&
            stored.Files.SequenceEqual(receipt.Files) && stored.PackageRevision == receipt.PackageRevision)
        {
            // Explicit updates keep the existing two-phase publication. Reused
            // receipts can document the link but cannot gain automatic authority.
            var linked = WithReplacement(stored, allowConsent: prior == null);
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
        if (provider && (order is { Reason: GogArchiveDownloadReason.UpdateVariant } ||
                order == null && (installedRevision != null || installAuthorization != null)) &&
            receipts.Any(previous => previous.Files.Any(part => !part.RecordedFileIdentity.HasMode) && receipt.IsReplacementFor(previous)))
        {
            await ObservePredecessorModesAsync(archive, destination.Settings, registered, directory, assignment.RelativePath, receipt.FileName,
                receipts, order, installedRevision, RequireFiles, ct).ConfigureAwait(false);
        }
        return fullPath;

        GogArchivePackageReceipt WithApprovedOriginals(GogArchivePackageReceipt published)
        {
            var scope = order != null ? order.OriginalScope : installAuthorization?.OriginalScope;
            if (scope == null || !scope.IsValid || existingGeneration != null || !provider ||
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

        GogArchivePackageReceipt WithReplacement(GogArchivePackageReceipt published, bool allowConsent = true)
        {
            // The verified files are already durable. Record the links and the
            // authorization together with the new receipt, including on restart.
            if (order is not { Reason: GogArchiveDownloadReason.UpdateVariant } &&
                installedRevision == null && installAuthorization == null)
                return published;
            // Older edges already document earlier generations of the explicitly selected variant.
            var replaced = receipts.Where(candidate => published.IsReplacementFor(candidate))
                .SelectMany(candidate => candidate.Replaces).Select(link => link.GenerationId).ToHashSet(StringComparer.Ordinal);
            var predecessors = receipts.Where(candidate => !replaced.Contains(candidate.GenerationId) &&
                    published.IsReplacementFor(candidate) && (order is { Reason: GogArchiveDownloadReason.UpdateVariant } update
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

            var originalScope = order != null ? order.OriginalScope : installAuthorization?.OriginalScope;
            var currentConsent = allowConsent && originalScope?.OriginalsOnly != true ? destination.Settings.CleanupConsentFor(archive.Id) : null;
            var consent = order != null ? order.CleanupConsent :
                installAuthorization?.Matches(destination.Settings, archive.Id) == true ? installAuthorization.Consent : null;
            var installation = order != null ? order.CleanupInstallation : installAuthorization?.Operation;
            return published with
            {
                Predecessors = predecessors.Select(GogArchivePredecessor.From).ToImmutableArray(),
                CleanupConsent = consent == currentConsent ? currentConsent : published.CleanupConsent,
                InstallCleanup = consent != null && consent == currentConsent && installation is { } operation
                    ? new(operation) : published.InstallCleanup
            };
        }

        static bool HasNewerVersion(GogArchivePackageReceipt current, GogArchivePackageReceipt previous)
        {
            // Without an installed fingerprint, use only a uniquely matched
            // provider variant with reliably ordered official version labels.
            return Version.TryParse(current.VersionLabel, out var currentVersion) &&
                Version.TryParse(previous.VersionLabel, out var previousVersion) &&
                Normalize(currentVersion) > Normalize(previousVersion);

            static Version Normalize(Version version) =>
                new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
        }

        void SaveReceipt(GogArchivePackageReceipt value, LinuxFileSystemHelper.FileStamp? expected)
        {
            value = value with { SchemaVersion = GogArchivePackageReceipt.CurrentSchema };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions);
            if (bytes.Length > MaxReceiptBytes || !ValidateReceipt(value, archive.Id, assignment.RelativePath, value.FileName))
                throw new IOException("The GOG installer package receipt is invalid or exceeds the archive limit.");
            Write(archive, value.FileName, expected?.Identity, bytes, () => { }, () =>
            {
                RequireFiles();
                if (!IsCurrentAssignment(archive, registered, assignment) ||
                    directory.ObserveFile(value.FileName) != expected)
                    throw new GogArchiveOfferChanged();
            }, directory);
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
            if (archive.FindDirectory(assignment.RelativePath) != directory.Identity ||
                archive.FindDirectory(FromDirectory(assignment.RelativePath, VersionsDirectoryName)) != versions.Identity)
                throw new IOException("The GOG archive directory changed during publication.");
        }

        void RequireFiles()
        {
            RequireDirectories();
            if (archive.FindDirectory(source) != final.Identity ||
                files.Any(file => final.ObserveFile(file.RelativePath) != file.FileIdentity))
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

        async Task<GogArchiveReceiptPart> VerifyPartAsync(LinuxFileSystemHelper.DirectoryHandle location, int index)
        {
            var name = names[index];
            var before = location.ObserveFile(name) ?? throw new IOException("An installer part is missing.");
            var expected = payload.Files[index];
            if (before.Size != expected.Size)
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
            if (existingGeneration != null)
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
