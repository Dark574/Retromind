using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.LocalArchive.LocalArchiveManifest;

namespace Retromind.Services.LocalArchive;

internal sealed partial class LocalArchiveStore
{
    internal const string TransferJournalName = "transfer.json";
    private const int MaxTransferJournalBytes = 8 * 1024 * 1024;
    private static readonly JsonSerializerOptions TransferJson = new(Json)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private sealed record TransferPart(string Source, string Target, FileStamp Original, EntryIdentity Parent,
        EntryIdentity? Created = null, FileStamp? Transferred = null, string? Digest = null);
    private sealed record TransferJournal(int Version, Guid Operation, Guid Archive, EntryIdentity LocalRoot,
        LocalTransferSource Source, string Target, EntryIdentity TargetParent, Guid Product, Guid Package,
        LocalArchiveImport Request, TransferPart[] Parts, string? LocalBinding, string? SourceBinding, ulong LocalMount, ulong SourceMount,
        EntryIdentity? Stage = null, bool Returning = false);
    private sealed record TransferDocument(TransferJournal Journal, string Sha256);

    internal Task<LocalArchiveSelection> InspectImportAsync(string selected, CancellationToken ct = default) =>
        Task.Run(async () =>
        {
            var path = Path.GetFullPath(selected);
            if (Within(ArchiveFolder, path))
                return await InspectAsync(path, ct).ConfigureAwait(false);
            if (_defaultLocation && ReadEntryIdentity(ArchiveFolder) == null)
                await PrepareFolderAsync(ct).ConfigureAwait(false);
            using var volume = OpenVolume(false)!;
            VerifyMarker(volume);
            var source = ClassifySource(path);
            using var root = new DirectoryHandle(source.Root, source.Identity);
            var picked = ObserveSource(root, source, path);
            if (source.Kind != LocalTransferKind.External && source.Identity.MountId != volume.Root.Identity.MountId)
                throw new LocalArchiveException(LocalArchiveFailure.UnsupportedFileSystem, path);
            if (LocalArchiveZip.IsZip(path))
            {
                var entries = LocalArchiveZip.Inspect(path, picked.Stamp, ct);
                return new LocalArchiveSelection(picked, entries[0].Platform, [], false, source, entries,
                    entries.Length == 1 ? entries[0].Path : null);
            }
            var entry = LocalInstallerSource.Inspect(path);
            if (entry == null) throw new LocalArchiveException(LocalArchiveFailure.UnsupportedInstaller, path);
            if (entry.Stamp != picked.Stamp) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, path);
            var parts = FindSourceCompanions(root, source, picked, entry.Platform, ct);
            return new LocalArchiveSelection(picked, entry.Platform, parts.Candidates, parts.LargeFolder, source);
        }, ct);

    internal Task<LocalArchiveSelectionFile[]> InspectImportCompanionsAsync(LocalArchiveSelection selection,
        IEnumerable<string> paths, CancellationToken ct = default) => selection.Transfer is not { } source
        ? InspectCompanionsAsync(paths, ct)
        : Task.Run(() =>
        {
            using var root = new DirectoryHandle(source.Root, source.Identity);
            return paths.Take(MaxPackageFiles).Select(path =>
            {
                ct.ThrowIfCancellationRequested();
                return ObserveSource(root, source, Path.GetFullPath(path));
            }).ToArray();
        }, ct);

    private static bool Within(string root, string path) => StoreMutationSafety.Contains(root, path);

    internal static bool TransferPath(string path) => IsPath(path) && !path.Split('/').Any(part =>
        part.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase) ||
        part.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase) ||
        part.Equals("receipt.json", StringComparison.OrdinalIgnoreCase));

    private LocalTransferSource ClassifySource(string path, LocalTransferSource? expected = null)
    {
        if (!Path.IsPathFullyQualified(path) || Within(ArchiveFolder, path) ||
            StoreDirectoryDeletionHelper.IsWithinMountedLocation(ArchiveFolder, path))
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);

        var providers = new List<(LocalTransferKind Kind, string Root)>();
        if (_transferSettings != null)
        {
            Add(LocalTransferKind.Gog);
            Add(LocalTransferKind.Itch);
        }
        foreach (var provider in providers)
        {
            if (Within(provider.Root, path))
            {
                var directory = StoreDirectoryDeletionHelper.CaptureDirectory(provider.Root);
                string? id;
                try
                {
                    id = expected?.ArchiveId ?? (provider.Kind == LocalTransferKind.Gog
                        ? GogArchiveVolume.Validate(_transferSettings!).ArchiveId
                        : new ItchArchiveStore(_profile).Current(_transferSettings!).Id.ToString("N"));
                }
                catch (ItchException ex) { throw new LocalArchiveException(LocalArchiveFailure.Unavailable, provider.Root, ex); }
                if (id == null) throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive, provider.Root);
                return new(provider.Kind, directory.Path, directory.Entry, id);
            }
            if (StoreDirectoryDeletionHelper.IsWithinMountedLocation(provider.Root, path))
                throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        }
        var protectedRoots = _protectedRoots.Concat([
            Path.Combine(_profile, "State"), Path.GetDirectoryName(ArchiveFolder)!]);
        // The parent of an explicitly configured standalone local archive is not
        // itself an archive. Only protect the shared archive root.
        if (_sharedSettings == null && !_defaultLocation)
            protectedRoots = _protectedRoots.Append(Path.Combine(_profile, "State"));
        foreach (var root in protectedRoots)
            if (Within(root, path) || StoreDirectoryDeletionHelper.IsWithinMountedLocation(root, path))
                throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        var parent = expected?.Root ?? Path.GetDirectoryName(path)!;
        if (!Within(parent, path)) throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        var external = StoreDirectoryDeletionHelper.CaptureDirectory(parent);
        return new(LocalTransferKind.External, external.Path, external.Entry);

        void Add(LocalTransferKind kind)
        {
            if (ProviderRoot(kind) is { } root) providers.Add((kind, root));
        }
    }

    private string? ProviderRoot(LocalTransferKind kind)
    {
        if (_transferSettings == null) return null;
        var configured = kind switch
        {
            LocalTransferKind.Gog => _transferSettings.EffectiveGogArchiveDirectory ?? Path.Combine(_profile, "GogOfflineInstallers"),
            LocalTransferKind.Itch => _transferSettings.EffectiveItchArchiveDirectory,
            _ => null
        };
        return StoreInstallPathHelper.TryResolveStoredPath(configured, out var root, _profile) ? root : null;
    }

    private LocalArchiveSelectionFile ObserveSource(DirectoryHandle root, LocalTransferSource source, string path)
    {
        if (ClassifySource(path, source) != source)
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        var relative = Path.GetRelativePath(source.Root, path);
        if (!TransferPath(relative)) throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile, path);
        using var parent = OpenParent(root, relative, out var name);
        return new(path, parent.ObserveFile(name) ??
            throw new LocalArchiveException(LocalArchiveFailure.MissingFile, path), parent.Identity);
    }

    private (LocalArchivePartCandidate[] Candidates, bool LargeFolder) FindSourceCompanions(DirectoryHandle root,
        LocalTransferSource source, LocalArchiveSelectionFile entry, LocalInstallPlatform platform, CancellationToken ct)
    {
        var relative = Path.GetRelativePath(source.Root, entry.Path);
        var known = source.Kind == LocalTransferKind.Gog ?
            (_transferGog ?? new GogArchiveManifestStore()).LocalTransferCompanions(_transferSettings!, source, relative, ct) : [];
        if (platform != LocalInstallPlatform.Windows && known.Length == 0) return ([], false);
        using var directory = OpenParent(root, relative, out var name);
        var names = platform == LocalInstallPlatform.Windows ? directory.EnumerateNames().Take(8193).ToArray() : [];
        var candidates = platform == LocalInstallPlatform.Windows ?
            InstallerPartNames.MatchCompanions(name, names).ToDictionary(part => part.Name, part => part.Suggested, StringComparer.Ordinal) :
            new Dictionary<string, bool>(StringComparer.Ordinal);
        // Existing ignore groups also describe nonstandard companions. Missing
        // optional members are not offered, and unrelated executables still
        // require their own package.
        foreach (var member in known)
            if (directory.ReadEntry(member, out _) != null)
                candidates[member] = true;
        if (candidates.Count >= MaxPackageFiles) throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        return (candidates.Select(part =>
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(Path.GetDirectoryName(entry.Path)!, part.Key);
            return new LocalArchivePartCandidate(ObserveSource(root, source, path),
                part.Value && LocalInstallerSource.Inspect(path) == null);
        }).ToArray(), names.Length > 8192);
    }

    internal static string SuggestedTargetPath(string title, string? parentTitle = null)
    {
        return string.IsNullOrWhiteSpace(parentTitle) ? Segment(title) : Segment(parentTitle) + "/" + Segment(title);

        static string Segment(string text)
        {
            var name = new string(text.Select(c => c is '/' or '\\' || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
            if (name.Length > 120) name = name[..120];
            return TransferPath(name) ? name : "Installer";
        }
    }

    internal Task<string> SuggestTargetAsync(string title, CancellationToken ct = default, string? parentTitle = null) => Task.Run(() =>
    {
        using var volume = OpenVolume(false)!;
        var proposed = SuggestedTargetPath(title, parentTitle);
        var parentName = Path.GetDirectoryName(proposed);
        if (!string.IsNullOrEmpty(parentName) && volume.Root.ReadEntry(parentName, out _) == null)
            return proposed;
        using var parent = OpenParent(volume.Root, proposed, out var name);
        var candidate = name;
        for (var n = 2; parent.ReadEntry(candidate, out _) != null; n++)
            candidate = name + " (" + n + ")";
        return string.IsNullOrEmpty(parentName) ? candidate : parentName + "/" + candidate;
    }, ct);

    internal Task<LocalTransferPending?> PendingTransferAsync(CancellationToken ct = default) => Task.Run(() =>
    {
        using var volume = OpenVolume(true);
        if (volume?.Root.ReadEntry(MetadataDirectory, out _) is not { } metadata) return null;
        using var directory = volume.Root.OpenChildDirectory(MetadataDirectory, metadata);
        if (directory.ReadEntry(TransferJournalName, out _) == null) return null;
        using var archive = OpenMetadata(volume, false);
        var pending = archive == null ? null : ReadTransfer(archive);
        return pending == null ? null : new LocalTransferPending(
            pending.Request.Name + " → " + Path.Combine(ArchiveFolder, pending.Target),
            archive!.Index.Products.GetValueOrDefault(pending.Product)?.Packages.Any(p => p.Id == pending.Package) == true,
            pending.Returning && !CompleteExternalCopy(pending));
    }, ct);

    internal Task<LocalArchiveImportResult> ResumeTransferAsync(IProgress<LocalArchiveProgress>? progress,
        CancellationToken ct = default) => Task.Run(async () =>
    {
        using var volume = OpenVolume(false)!;
        using var archive = OpenMetadata(volume, true, allowTransfer: true)!;
        var pending = ReadTransfer(archive) ?? throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        if (pending.Returning && !CompleteExternalCopy(pending)) throw new LocalArchiveException(LocalArchiveFailure.Busy);
        return await ContinueTransferAsync(volume, archive, pending, progress, ct).ConfigureAwait(false);
    }, ct);

    private async Task<LocalArchiveImportResult> TransferAsync(LocalArchiveImport request,
        IProgress<LocalArchiveProgress>? progress, CancellationToken ct, bool groupAdditional)
    {
        ValidateImport(request);
        var source = request.Selection.Transfer!;
        var target = request.TargetFolder;
        if (!TransferPath(target ?? "")) throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails, target);
        using var volume = OpenVolume(false)!;
        using var archive = OpenMetadata(volume, true, allowTransfer: true)!;
        if (ReadTransfer(archive) != null) throw new LocalArchiveException(LocalArchiveFailure.Busy);
        if (groupAdditional) request = ResolveAdditionalGroup(archive, request);
        if (request.Product is { } product && !archive.Index.Products.ContainsKey(product))
            throw new LocalArchiveException(LocalArchiveFailure.UnknownProduct);
        var files = request.Companions.Prepend(request.Selection.Entry).ToArray();
        if (request.Product == null && archive.Manifest.Products.Length >= MaxProducts ||
            archive.Index.Entries.Count >= MaxPackages || archive.Manifest.Files.Length + files.Length > MaxFiles)
            throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
        using var root = new DirectoryHandle(source.Root, source.Identity);
        foreach (var file in files)
        {
            if (ObserveSource(root, source, file.Path) != file)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, file.Path);
            if (file != request.Selection.Entry && LocalArchiveZip.IsInstaller(file.Path))
                throw new LocalArchiveException(LocalArchiveFailure.DifferentPackage, file.Path);
        }
        if (request.Selection.ZipEntry != null) ValidateZip(request, request.Selection.Entry.Path, ct);
        ValidateParts(request, request.Selection.ZipEntry != null ? (Array.Empty<LocalArchivePartCandidate>(), false) :
            FindSourceCompanions(root, source, request.Selection.Entry, request.Selection.Platform, ct),
            files.Select(file => file.Path).ToHashSet(StringComparer.Ordinal));
        if (source.Kind == LocalTransferKind.External &&
            StoreDiskSpaceHelper.TryGetAvailableBytes(volume.Path, out var available) &&
            files.Aggregate(0L, (total, file) => StoreDiskSpaceHelper.SaturatingAdd(total, file.Stamp.Size)) > available)
            throw new LocalArchiveException(LocalArchiveFailure.InsufficientSpace, volume.Path);
        var common = Path.GetDirectoryName(request.Selection.Entry.Path)!;
        while (files.Any(file => !Within(common, file.Path)))
            common = Path.GetDirectoryName(common) ?? throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile);

        // Only a new package directory is published. Its parent may already exist.
        using var parent = OpenParent(volume.Root, target!, out var name, create: true);
        if (parent.ReadEntry(name, out _) != null)
            throw new LocalArchiveException(LocalArchiveFailure.TargetExists, target);
        var parts = files.Select(file => new TransferPart(Path.GetRelativePath(source.Root, file.Path),
            Path.GetRelativePath(common, file.Path), file.Stamp, file.Parent!.Value)).ToArray();
        if (parts.Any(part => !TransferPath(part.Source) || !TransferPath(part.Target)))
            throw new LocalArchiveException(LocalArchiveFailure.UnsafeFile);
        if (parts.Any(part => archive.Index.Files.ContainsKey(target + "/" + part.Target)))
            throw new LocalArchiveException(LocalArchiveFailure.AlreadyRegistered, target);
        // Candidate suggestions are presentation data. Only the confirmed
        // selection belongs in the durable intent.
        request = request with { Selection = request.Selection with { Candidates = [] } };
        var journal = new TransferJournal(1, Guid.NewGuid(), archive.Manifest.Archive, volume.Root.Identity, source, target!,
            parent.Identity, request.Product ?? Guid.NewGuid(), Guid.NewGuid(), request, parts,
            volume.Root.ReadExtFileSystemBinding(), root.ReadExtFileSystemBinding(),
            volume.Root.ReadUniqueMountId() ?? volume.Root.Identity.MountId, root.ReadUniqueMountId() ?? root.Identity.MountId);
        using var reservation = ReserveTransfer(journal);
        using var lease = OpenTransferSource(journal, registered: false, ct);
        SaveTransfer(archive, journal);
        _transferCheckpoint?.Invoke(LocalTransferCheckpoint.Intent);
        return await ExecuteTransferAsync(volume, archive, journal, lease, progress, ct).ConfigureAwait(false);
    }

    private async Task<LocalArchiveImportResult> ContinueTransferAsync(Volume volume, Metadata archive, TransferJournal journal,
        IProgress<LocalArchiveProgress>? progress, CancellationToken ct)
    {
        var registered = archive.Index.Products.GetValueOrDefault(journal.Product)?.Packages.FirstOrDefault(p => p.Id == journal.Package);
        // Once an external copy is durably registered, its original is no longer
        // a dependency. Finalize using only the local evidence.
        if (registered != null && journal.Source.Kind == LocalTransferKind.External)
        {
            journal = RestoreTransferBinding(volume, journal, localOnly: true);
            var completed = ConfirmRegisteredTransfer(volume, archive, journal, registered);
            ClearTransfer(archive, journal.Operation);
            return completed;
        }
        if (CompleteExternalCopy(journal))
        {
            journal = RestoreTransferBinding(volume, journal, localOnly: true);
            return await ExecuteTransferAsync(volume, archive, journal, null, progress, ct).ConfigureAwait(false);
        }
        var restored = RestoreTransferBinding(volume, journal);
        if (registered != null)
        {
            // The provider guard is installed before moving any parts and cleared only
            // after the local registration and provider acknowledgement. A later source
            // file can already belong to an independent operation; it is not our source.
            using var provider = new DirectoryHandle(restored.Source.Root, restored.Source.Identity);
            if (ArchiveTransferGuard.Read(provider, out _) == null)
            {
                var identity = restored.Source.Kind == LocalTransferKind.Gog
                    ? GogArchiveVolume.Validate(_transferSettings!).ArchiveId
                    : new ItchArchiveStore(_profile).Current(_transferSettings!).Id.ToString("N");
                if (identity != restored.Source.ArchiveId || ReadEntryIdentity(restored.Source.Root) != provider.Identity)
                    throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
                var completed = ConfirmRegisteredTransfer(volume, archive, restored, registered);
                if (ArchiveTransferGuard.Read(provider, out _) != null)
                    throw new LocalArchiveException(LocalArchiveFailure.Busy);
                ClearTransfer(archive, restored.Operation);
                return restored.Source.Kind == LocalTransferKind.Gog
                    ? completed with { MovedGogPaths = restored.Parts.Select(part => part.Source).ToArray() } : completed;
            }
        }
        using var reservation = ReserveTransfer(restored);
        using var lease = OpenTransferSource(restored, registered != null, ct);
        if (!ReferenceEquals(restored, journal))
            SaveTransfer(archive, restored);
        return await ExecuteTransferAsync(volume, archive, restored, lease, progress, ct).ConfigureAwait(false);
    }

    private static bool CompleteExternalCopy(TransferJournal journal) => journal.Source.Kind == LocalTransferKind.External &&
        journal.Parts.All(part => part.Transferred != null && ValidTransferDigest(part.Digest));

    private TransferJournal RestoreTransferBinding(Volume volume, TransferJournal journal, bool localOnly = false)
    {
        var localRoot = volume.Root.Identity;
        var localChanged = RequireBinding(volume.Root, journal.LocalRoot, journal.LocalBinding, journal.LocalMount);
        var source = journal.Source;
        var sourceChanged = false;
        var sourceMount = journal.SourceMount;
        if (!localOnly)
        {
            var rootPath = source.Kind == LocalTransferKind.External ? source.Root :
                ProviderRoot(source.Kind) ?? throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive, source.Root);
            var current = ClassifySource(Path.Combine(rootPath, journal.Parts[0].Source), source with { Root = rootPath });
            if (current.Kind != source.Kind || current.ArchiveId != source.ArchiveId)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive, source.Root);
            using var root = new DirectoryHandle(current.Root, current.Identity);
            sourceChanged = RequireBinding(root, source.Identity, journal.SourceBinding, journal.SourceMount) || current.Root != source.Root;
            sourceMount = root.ReadUniqueMountId() ?? root.Identity.MountId;
            source = current;
        }
        if (!localChanged && !sourceChanged) return journal;
        if (sourceChanged && source.Kind != LocalTransferKind.External && source.Identity.MountId != localRoot.MountId)
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedFileSystem);

        EntryIdentity Local(EntryIdentity old) => old with { MountId = localRoot.MountId };
        EntryIdentity Original(EntryIdentity old) => old with { MountId = source.Identity.MountId };
        var parts = journal.Parts.Select(part => part with
        {
            Original = part.Original with { Identity = Original(part.Original.Identity) },
            Parent = Original(part.Parent),
            Created = part.Created is { } created ? Local(created) : null,
            Transferred = part.Transferred is { } transferred ? transferred with { Identity = Local(transferred.Identity) } : null
        }).ToArray();
        var files = parts.Select(part => new LocalArchiveSelectionFile(Path.Combine(source.Root, part.Source),
            part.Original, part.Parent)).ToArray();
        return journal with
        {
            LocalRoot = localRoot, Source = source, TargetParent = Local(journal.TargetParent),
            LocalMount = volume.Root.ReadUniqueMountId() ?? localRoot.MountId, SourceMount = sourceMount,
            Stage = journal.Stage is { } stage ? Local(stage) : null, Parts = parts,
            Request = journal.Request with
            {
                Selection = journal.Request.Selection with { Entry = files[0], Transfer = source },
                Companions = files[1..]
            }
        };

        static bool RequireBinding(DirectoryHandle current, EntryIdentity recorded, string? binding, ulong mount)
        {
            if (binding == null ? (current.ReadUniqueMountId() ?? current.Identity.MountId) != mount :
                current.ReadExtFileSystemBinding() != binding)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            if (current.Identity == recorded) return false;
            if (binding == null || !ArchiveFileEvidence.SameEntry(recorded, current.Identity,
                    Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted))
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
            return true;
        }
    }

    private static LocalArchiveImportResult ConfirmRegisteredTransfer(Volume volume, Metadata archive,
        TransferJournal journal, LocalArchivePackage registered)
    {
        using var parent = OpenParent(volume.Root, journal.Target, out var name);
        if (parent.Identity != journal.TargetParent || parent.ReadEntry(name, out _) != journal.Stage)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, journal.Target);
        var files = journal.Parts.Select(part => Observe(volume, journal.Target + "/" + part.Target)).ToArray();
        var binding = journal.LocalBinding != null ? Retromind.Services.ArchiveRemoval.ArchiveBinding.Remounted :
            Retromind.Services.ArchiveRemoval.ArchiveBinding.Exact;
        if (registered.Entry != files[0].Path || !registered.Companions.Order(StringComparer.Ordinal)
                .SequenceEqual(files.Skip(1).Select(part => part.Path).Order(StringComparer.Ordinal)) ||
            files.Where((file, i) => file.Stamp != journal.Parts[i].Transferred ||
                archive.Index.Files.GetValueOrDefault(file.Path)?.RecordedStamp is not { } recorded ||
                !new ArchiveFileEvidence(recorded, true).Matches(file.Stamp, binding)).Any())
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, journal.Target);
        archive.Verify();
        archive.Directory.Flush();
        return new(journal.Product, journal.Package, 0, 0);
    }

    private IDisposable? ReserveTransfer(TransferJournal journal)
    {
        if (_transferQueue == null && journal.Source.Kind != LocalTransferKind.External)
            throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
        if (_transferQueue == null) return null;
        return _transferQueue.ReserveLocalTransfer(journal.Source.Kind, journal.Source.Root, journal.Source.ArchiveId,
            journal.Parts.Select(p => (p.Source, p.Original)).ToArray()) ??
            throw new LocalArchiveException(LocalArchiveFailure.ActiveInstallation);
    }

    private LocalTransferLease OpenTransferSource(TransferJournal journal, bool registered, CancellationToken ct)
    {
        var source = journal.Source;
        foreach (var part in journal.Parts)
            if (ClassifySource(Path.Combine(source.Root, part.Source), source) != source)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive, source.Root);
        var files = journal.Parts.Select(part => (part.Source, part.Original)).ToArray();
        if (source.Kind == LocalTransferKind.Gog)
            return (_transferGog ?? new GogArchiveManifestStore()).OpenLocalTransfer(_transferSettings!, source,
                journal.Operation, files, registered, ct);
        if (source.Kind == LocalTransferKind.Itch)
        {
            try { return new ItchArchiveStore(_profile).OpenLocalTransfer(_transferSettings!, source, journal.Operation, files); }
            catch (ItchException ex) { throw new LocalArchiveException(LocalArchiveFailure.Unavailable, source.Root, ex); }
        }
        var root = new DirectoryHandle(source.Root, source.Identity);
        return new(root, () =>
        {
            if (StoreDirectoryDeletionHelper.CaptureDirectory(source.Root).Entry != source.Identity)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, source.Root);
        }, () => { }, root.Dispose);
    }

    private async Task<LocalArchiveImportResult> ExecuteTransferAsync(Volume volume, Metadata archive, TransferJournal journal,
        LocalTransferLease? source, IProgress<LocalArchiveProgress>? progress, CancellationToken ct)
    {
        if (archive.Manifest.Archive != journal.Archive || volume.Root.Identity != journal.LocalRoot)
            throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        if (journal.Source.Kind != LocalTransferKind.External && source!.Root.Identity.MountId != volume.Root.Identity.MountId)
            throw new LocalArchiveException(LocalArchiveFailure.UnsupportedFileSystem);
        var stageName = ".retromind-local-transfer-" + journal.Operation.ToString("N");
        using var parent = OpenParent(volume.Root, journal.Target, out var targetName);
        if (parent.Identity != journal.TargetParent)
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, journal.Target);
        Verify();
        var published = journal.Stage != null && parent.ReadEntry(targetName, out _) == journal.Stage;
        if (!published && parent.ReadEntry(targetName, out _) != null)
            throw new LocalArchiveException(LocalArchiveFailure.TargetExists, journal.Target);

        // The provider guard outlives the process. It is installed only after the
        // local journal has been saved, under the provider's writer lease.
        if (journal.Source.Kind != LocalTransferKind.External)
            ArchiveTransferGuard.Mark(source!.Root, journal.Operation, Verify);

        using var stage = published ? parent.OpenChildDirectory(targetName, journal.Stage!.Value) :
            volume.Root.ReadEntry(stageName, out _) is { } existing ? volume.Root.OpenChildDirectory(stageName, existing) :
            journal.Stage == null ? volume.Root.CreateChildDirectory(stageName) :
            throw new LocalArchiveException(LocalArchiveFailure.MissingFile, stageName);
        if (journal.Stage == null)
        {
            if (stage.EnumerateNames().Any()) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, stageName);
            volume.Root.Flush();
            journal = journal with { Stage = stage.Identity };
            SaveTransfer(archive, journal);
            _transferCheckpoint?.Invoke(LocalTransferCheckpoint.Stage);
        }
        if (stage.Identity != journal.Stage) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, stageName);

        var total = journal.Parts.Sum(part => part.Original.Size);
        long processed = 0;
        var copiedFiles = 0;
        long copiedBytes = 0;
        var copied = journal.Source.Kind == LocalTransferKind.External;
        for (var i = 0; i < journal.Parts.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            Verify();
            var part = journal.Parts[i];
            using var destination = OpenParent(stage, part.Target, out var name, create: !published);
            var originalName = string.Empty;
            using var original = copied && part.Transferred != null ? null : OpenParent(source!.Root, part.Source, out originalName);
            if (original != null && original.Identity != part.Parent)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
            var before = original?.ObserveFile(originalName);
            var after = destination.ObserveFile(name);
            if (part.Transferred is { } saved)
            {
                if (after != saved || !copied && before != null)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                if (copied)
                {
                    using var input = destination.OpenRegularFile(name, FileMode.Open, FileAccess.Read, saved.Identity, out _);
                    if (Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false)) != part.Digest ||
                        destination.ObserveOpenedFile(input) != saved || destination.ObserveFile(name) != saved)
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Target);
                    copiedFiles++;
                    copiedBytes += saved.Size;
                }
            }
            else if (published)
                throw new LocalArchiveException(LocalArchiveFailure.Damaged);
            else if (copied)
            {
                if (before != part.Original || after != null && after.Value.Identity != part.Created &&
                    !(part.Created == null && after.Value.Size == 0))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                using var input = original!.OpenRegularFile(originalName, FileMode.Open, FileAccess.Read, before.Value.Identity, out _);
                using var output = destination.OpenRegularFile(name, after == null ? FileMode.CreateNew : FileMode.Open,
                    FileAccess.Write, after?.Identity, out var created);
                if (part.Created != created)
                {
                    if (part.Created != null) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Target);
                    destination.Flush();
                    Update(part with { Created = created });
                    _transferCheckpoint?.Invoke(LocalTransferCheckpoint.CopyCreated);
                }
                output.SetLength(0);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long count = 0;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (count < part.Original.Size)
                {
                    var read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, part.Original.Size - count)), ct).ConfigureAwait(false);
                    if (read == 0) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, read);
                    if (count == 0) _transferCheckpoint?.Invoke(LocalTransferCheckpoint.CopyWritten);
                    count += read;
                    if (clock.ElapsedMilliseconds >= 80)
                    {
                        progress?.Report(new(processed + count, total, part.Source));
                        clock.Restart();
                    }
                }
                File.SetUnixFileMode(output.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    (part.Original.Mode & UnixFileMode.UserExecute));
                output.Flush(true);
                if (original.ObserveOpenedFile(input) != part.Original || original.ObserveFile(originalName) != part.Original)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                var observed = destination.ObserveOpenedFile(output);
                if (destination.ObserveFile(name) != observed || observed.Size != part.Original.Size)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Target);
                _transferCheckpoint?.Invoke(LocalTransferCheckpoint.CopiedBeforeSave);
                Update(journal.Parts[i] with { Transferred = observed, Digest = Convert.ToHexString(hash.GetHashAndReset()) });
                copiedFiles++;
                copiedBytes += count;
                progress?.Report(new(processed + count, total, part.Source));
            }
            else
            {
                if (after == null && before == part.Original)
                {
                    using var pin = original!.PinFile(originalName, part.Original);
                    Verify();
                    original.MoveEntryTo(originalName, destination, name);
                    _transferCheckpoint?.Invoke(LocalTransferCheckpoint.MovedBeforeSave);
                    after = destination.ObserveFile(name);
                    if (after == null || original.ObservePinned(pin) != after)
                    {
                        // A name exchanged during rename must be put back into
                        // its still-empty original slot, with no overwrite.
                        if (original.ReadEntry(originalName, out _) == null &&
                            destination.ReadEntry(name, out _) != null)
                        {
                            destination.MoveEntryTo(name, original, originalName);
                            original.Flush();
                            destination.Flush();
                        }
                        throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                    }
                }
                else if (before != null || after == null)
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                if (!ArchiveRemovalExecutor.SameAfterMove(part.Original, after!.Value))
                    throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, part.Source);
                original!.Flush();
                destination.Flush();
                Update(part with { Transferred = after });
            }
            processed += part.Original.Size;
            _transferCheckpoint?.Invoke(LocalTransferCheckpoint.PartSaved);

            void Update(TransferPart value)
            {
                journal.Parts[i] = value;
                SaveTransfer(archive, journal);
            }
        }

        VerifyStage(stage, journal.Parts.Select(p => p.Target).ToArray());
        Verify();
        if (!published)
        {
            volume.Root.PublishNewDirectory(stageName, stage.Identity, targetName, parent);
            parent.Flush();
            volume.Root.Flush();
            _transferCheckpoint?.Invoke(LocalTransferCheckpoint.Published);
        }
        var final = journal.Parts.Select(p => new LocalArchiveSelectionFile(journal.Target + "/" + p.Target,
            p.Transferred!.Value, null)).Select(p =>
        {
            var observed = Observe(volume, p.Path);
            if (observed.Stamp != p.Stamp) throw new LocalArchiveException(LocalArchiveFailure.ChangedFile, p.Path);
            return observed;
        }).ToArray();
        var request = journal.Request with
        {
            Selection = journal.Request.Selection with { Entry = final[0], Transfer = null, Candidates = [] },
            Companions = final[1..], TargetFolder = null
        };
        LocalArchiveImportResult result;
        var registered = archive.Index.Products.GetValueOrDefault(journal.Product)?.Packages.FirstOrDefault(p => p.Id == journal.Package);
        if (registered != null)
        {
            result = ConfirmRegisteredTransfer(volume, archive, journal, registered);
        }
        else
        {
            var hashes = copied ? journal.Parts.ToDictionary(p => journal.Target + "/" + p.Target, p => p.Digest!) : null;
            result = await RegisterAsync(volume, archive, request, progress, ct, journal.Package, journal.Product, hashes).ConfigureAwait(false);
            if (copied) result = result with { FilesHashed = copiedFiles, BytesHashed = copiedBytes };
        }
        // The registration is now durable. Ignore metadata may only change here.
        _transferCheckpoint?.Invoke(LocalTransferCheckpoint.Registered);
        source?.Complete();
        _transferCheckpoint?.Invoke(LocalTransferCheckpoint.ProviderCompleted);
        if (journal.Source.Kind != LocalTransferKind.External)
            ArchiveTransferGuard.Clear(source!.Root, journal.Operation, source.Verify);
        _transferCheckpoint?.Invoke(LocalTransferCheckpoint.GuardCleared);
        ClearTransfer(archive, journal.Operation);
        return journal.Source.Kind == LocalTransferKind.Gog
            ? result with { MovedGogPaths = journal.Parts.Select(p => p.Source).ToArray() } : result;

        void Verify()
        {
            archive.Verify();
            source?.Verify();
            using var currentParent = OpenParent(volume.Root, journal.Target, out _);
            if (volume.Root.Identity != journal.LocalRoot || currentParent.Identity != journal.TargetParent)
                throw new LocalArchiveException(LocalArchiveFailure.DifferentArchive);
        }
    }

    private static void VerifyStage(DirectoryHandle directory, string[] paths)
    {
        var groups = paths.GroupBy(path => path.Split('/')[0]).ToDictionary(group => group.Key, StringComparer.Ordinal);
        var names = directory.EnumerateNames().ToArray();
        if (names.Length != groups.Count || names.Any(name => !groups.ContainsKey(name)))
            throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
        foreach (var group in groups.Values.Where(group => group.Any(path => path.Contains('/'))))
        {
            using var child = directory.OpenChildDirectory(group.Key, directory.ReadEntry(group.Key, out _) ??
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile));
            VerifyStage(child, group.Select(path => path[(group.Key.Length + 1)..]).ToArray());
        }
    }

    private static bool ValidTransferDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static TransferJournal? ReadTransfer(Metadata archive)
    {
        try { return ReadTransferDocument(archive); }
        catch (JsonException ex) { throw new LocalArchiveException(LocalArchiveFailure.Damaged, inner: ex); }
    }

    private static TransferJournal? ReadTransferDocument(Metadata archive)
    {
        var directory = archive.Directory;
        var stamp = directory.ObserveFile(TransferJournalName);
        if (stamp == null) return null;
        if (stamp.Value.Size is <= 0 or > MaxTransferJournalBytes)
            throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        using var file = directory.OpenRegularFile(TransferJournalName, FileMode.Open, FileAccess.Read, stamp.Value.Identity, out _);
        var document = JsonSerializer.Deserialize<TransferDocument>(file, TransferJson);
        if (document?.Journal is not { Version: 1 } journal || journal.Operation == Guid.Empty ||
            journal.Archive != archive.Manifest.Archive || journal.Package == Guid.Empty || journal.Product == Guid.Empty ||
            !TransferPath(journal.Target) || journal.Source == null || !Enum.IsDefined(journal.Source.Kind) ||
            !Path.IsPathFullyQualified(journal.Source.Root) ||
            journal.Source.Kind != LocalTransferKind.External && string.IsNullOrEmpty(journal.Source.ArchiveId) ||
            journal.Request?.Selection.Transfer != journal.Source ||
            journal.Parts is not { Length: > 0 and <= MaxPackageFiles } ||
            journal.Parts.Any(p => p == null || !TransferPath(p.Source) || !TransferPath(p.Target) ||
                !p.Original.Identity.IsRegularFile || !p.Parent.IsDirectory ||
                p.Transferred != null && journal.Source.Kind == LocalTransferKind.External && !ValidTransferDigest(p.Digest)) ||
            journal.Parts.Select(p => p.Source).Distinct(StringComparer.Ordinal).Count() != journal.Parts.Length ||
            journal.Parts.Select(p => p.Target).Distinct(StringComparer.Ordinal).Count() != journal.Parts.Length ||
            directory.ObserveOpenedFile(file) != stamp || directory.ObserveFile(TransferJournalName) != stamp ||
            document.Sha256 != Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(journal, TransferJson))))
            throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        ValidateImport(journal.Request);
        var selected = journal.Request.Companions.Prepend(journal.Request.Selection.Entry).ToArray();
        if (selected.Length != journal.Parts.Length || selected.Where((file, i) =>
                file.Path != Path.Combine(journal.Source.Root, journal.Parts[i].Source) ||
                file.Stamp != journal.Parts[i].Original || file.Parent != journal.Parts[i].Parent).Any())
            throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        return journal;
    }

    private static void SaveTransfer(Metadata archive, TransferJournal journal)
    {
        var directory = archive.Directory;
        var stamp = directory.ObserveFile(TransferJournalName);
        var temporary = "transfer-" + journal.Operation.ToString("N") + ".tmp";
        if (stamp != null && directory.ObserveFile(temporary) is { } abandoned)
        {
            // The UUID is already durably reserved by this journal and the
            // metadata directory is private. A previous interrupted atomic
            // publication can leave exactly this unpublished file.
            archive.Verify();
            if (directory.RemoveVerifiedFile(temporary, abandoned) != VerifiedFileRemoval.Removed)
                throw new LocalArchiveException(LocalArchiveFailure.CannotSave, temporary);
            directory.Flush();
        }
        EntryIdentity? identity = null;
        try
        {
            using (var file = directory.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                identity = created;
                var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(journal, TransferJson)));
                JsonSerializer.Serialize(file, new TransferDocument(journal, digest), TransferJson);
                if (file.Length > MaxTransferJournalBytes) throw new LocalArchiveException(LocalArchiveFailure.ArchiveTooLarge);
                file.Flush(true);
            }
            archive.Verify();
            if (directory.ObserveFile(TransferJournalName) != stamp)
                throw new LocalArchiveException(LocalArchiveFailure.ChangedFile);
            if (stamp == null) directory.PublishNew(temporary, identity.Value, TransferJournalName);
            else directory.Replace(temporary, identity.Value, TransferJournalName, stamp.Value.Identity);
            identity = null;
            directory.Flush();
        }
        finally
        {
            RemoveTemporary(directory, temporary, identity);
        }
    }

    private static void ClearTransfer(Metadata archive, Guid operation)
    {
        var directory = archive.Directory;
        var stamp = directory.ObserveFile(TransferJournalName) ?? throw new LocalArchiveException(LocalArchiveFailure.Damaged);
        archive.Verify();
        var temporary = "transfer-" + operation.ToString("N") + ".tmp";
        if (directory.ObserveFile(temporary) is { } abandoned &&
            directory.RemoveVerifiedFile(temporary, abandoned) != VerifiedFileRemoval.Removed)
            throw new LocalArchiveException(LocalArchiveFailure.CannotSave, temporary);
        if (directory.RemoveVerifiedFile(TransferJournalName, stamp) != VerifiedFileRemoval.Removed)
            throw new LocalArchiveException(LocalArchiveFailure.CannotSave);
        directory.Flush();
    }
}
