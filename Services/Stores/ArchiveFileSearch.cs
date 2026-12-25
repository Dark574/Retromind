using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores;

internal enum ArchiveFileSearchArea { Root, Gog, Itch, Local }
internal enum ArchiveFileSearchFinding { Unrecorded, Ignored, Changed }
internal enum ArchiveFileSearchLimit { NoArchive, Unavailable, Changed, Unsafe, Busy, Metadata }
internal sealed record ArchiveFileSearchIssue(string Path, ArchiveFileSearchLimit Limit);
internal sealed record ArchiveFileSearchHit(ArchiveFileSearchArea Area, string Root, EntryIdentity RootIdentity,
    string Path, string DisplayPath, FileStamp Stamp, ArchiveFileSearchFinding Finding);
internal sealed record ArchiveFileSearchResult(IReadOnlyList<ArchiveFileSearchHit> Hits, IReadOnlyList<ArchiveFileSearchIssue> Issues,
    int Directories, int Files, bool Cancelled = false);
internal readonly record struct ArchiveFileSearchProgress(int Directories, int Files);

internal sealed class ArchiveFileSearch(string dataRoot, GogArchiveManifestStore gog)
{
    internal Task<ArchiveFileSearchResult> SearchAsync(DownloadSettings selection, IProgress<ArchiveFileSearchProgress>? progress,
        CancellationToken ct) => Task.Run(() => Search(selection, progress, ct));

    private ArchiveFileSearchResult Search(DownloadSettings selection, IProgress<ArchiveFileSearchProgress>? progress, CancellationToken ct)
    {
        var hits = new List<ArchiveFileSearchHit>();
        var issues = new HashSet<ArchiveFileSearchIssue>();
        var directories = 0;
        var files = 0;
        var scopes = 0;
        var lastProgress = Stopwatch.GetTimestamp();
        progress?.Report(new(0, 0));
        try
        {
            ct.ThrowIfCancellationRequested();
            if (selection.GameArchiveDisabled || !OperatingSystem.IsLinux())
                return new([], [new(".", ArchiveFileSearchLimit.NoArchive)], 0, 0);
            if (selection.GameArchiveRoot is { } shared)
            {
                var root = GameArchiveConfiguration.Resolve(shared, dataRoot);
                // Open the configured root even when a provider subfolder is unreadable.
                // Its own position still has to match the confirmed archive.
                GameArchiveConfiguration.ValidateRoot(selection, dataRoot);
                Scan(root, ArchiveFileSearchArea.Root, ".", _ => new Inventory(),
                    () => GameArchiveConfiguration.ValidateRoot(selection, dataRoot), sharedRoot: true);
                ScanProvider(Path.Combine(root, DownloadSettings.GogArchiveFolder), ArchiveFileSearchArea.Gog, DownloadSettings.GogArchiveFolder);
                ScanProvider(Path.Combine(root, DownloadSettings.ItchArchiveFolder), ArchiveFileSearchArea.Itch, DownloadSettings.ItchArchiveFolder);
                ScanProvider(Path.Combine(root, DownloadSettings.LocalArchiveFolder), ArchiveFileSearchArea.Local, DownloadSettings.LocalArchiveFolder);
                try { GameArchiveConfiguration.ValidateRoot(selection, dataRoot); }
                catch (Exception ex) when (IsReadFailure(ex))
                {
                    hits.Clear();
                    issues.Add(new(".", ArchiveFileSearchLimit.Changed));
                }
            }
            else
            {
                if (selection.GogArchiveDirectory != null || selection.GogArchiveIdentity != null ||
                    ReadEntryIdentity(Path.Combine(dataRoot, "GogOfflineInstallers")) != null)
                    ScanProvider(GameArchiveConfiguration.Resolve(selection.EffectiveGogArchiveDirectory ?? "GogOfflineInstallers", dataRoot),
                        ArchiveFileSearchArea.Gog, DownloadSettings.GogArchiveFolder);
                if (selection.EffectiveItchArchiveDirectory is { } itch)
                    ScanProvider(GameArchiveConfiguration.Resolve(itch, dataRoot), ArchiveFileSearchArea.Itch, DownloadSettings.ItchArchiveFolder);
                else if (selection.ItchArchiveIdentity != null)
                    issues.Add(new(DownloadSettings.ItchArchiveFolder, ArchiveFileSearchLimit.Unavailable));
                if (ReadEntryIdentity(Path.Combine(dataRoot, LocalArchiveStore.ProfileBindingName)) != null)
                    ScanProvider(new LocalArchiveStore(dataRoot).ArchiveFolder, ArchiveFileSearchArea.Local, DownloadSettings.LocalArchiveFolder);
                else if (selection.LocalArchiveIdentity != null)
                    issues.Add(new(DownloadSettings.LocalArchiveFolder, ArchiveFileSearchLimit.Unavailable));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new([], [], directories, files, Cancelled: true);
        }
        catch (Exception ex) when (IsReadFailure(ex))
        {
            issues.Add(new(".", ArchiveFileSearchLimit.Unavailable));
        }

        if (ct.IsCancellationRequested)
            return new([], [], directories, files, Cancelled: true);
        if (scopes == 0 && issues.Count == 0)
            issues.Add(new(".", ArchiveFileSearchLimit.NoArchive));
        return new(hits.OrderBy(hit => hit.DisplayPath, StringComparer.Ordinal).ToArray(),
            issues.OrderBy(issue => issue.Path, StringComparer.Ordinal).ToArray(), directories, files);

        void ScanProvider(string path, ArchiveFileSearchArea area, string label)
        {
            ct.ThrowIfCancellationRequested();
            Scan(path, area, label, directory => area switch
            {
                ArchiveFileSearchArea.Gog => GogInventory(selection, directory, ct),
                ArchiveFileSearchArea.Itch => ItchInventory(selection, directory, ct),
                _ => LocalInventory(selection, directory, ct)
            }, () =>
            {
                if (selection.GameArchiveRoot != null) GameArchiveConfiguration.Validate(selection, dataRoot, label);
            });
        }

        void Scan(string path, ArchiveFileSearchArea area, string label, Func<DirectoryHandle, Inventory> inventory,
            Action verifyConnection, bool sharedRoot = false)
        {
            scopes++;
            var start = hits.Count;
            try
            {
                if (StoreMutationSafety.Contains(path, dataRoot))
                    throw new IOException("The archive search cannot include the profile directory.");
                verifyConnection();
                var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(path);
                using var root = new DirectoryHandle(anchor.Path, anchor.Entry);
                var index = inventory(root);
                var visited = new Dictionary<string, FileStamp>(StringComparer.Ordinal);
                var pending = new Stack<string>();
                pending.Push(".");
                var metadataUncertain = false;
                while (pending.TryPop(out var folder))
                {
                    ct.ThrowIfCancellationRequested();
                    var display = Display(folder);
                    if (Blocked(folder))
                    {
                        issues.Add(new(display, ArchiveFileSearchLimit.Metadata));
                        continue;
                    }
                    var firstInFolder = hits.Count;
                    try
                    {
                        using var directory = OpenDirectory(root, folder);
                        var before = directory.ObserveDirectory();
                        if ((before.Mode & (UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead)) == 0)
                            throw new UnauthorizedAccessException();
                        var names = directory.EnumerateNames();
                        IReadOnlySet<string>? boundParts = null;
                        if (index.UnverifiedEntries.TryGetValue(folder, out var bound))
                        {
                            var listing = names.ToArray();
                            names = listing;
                            var owners = GogArchiveInstallerParts.IndexEntryPoints(listing);
                            boundParts = listing.Where(GogArchiveInstallerParts.IsPart)
                                .Where(name => GogArchiveInstallerParts.NameOwners(owners, name) is [var owner] && bound.Contains(owner))
                                .ToHashSet(StringComparer.Ordinal);
                        }
                        foreach (var name in names)
                        {
                            ct.ThrowIfCancellationRequested();
                            if (sharedRoot && folder == "." && name is DownloadSettings.GogArchiveFolder or
                                DownloadSettings.ItchArchiveFolder or DownloadSettings.LocalArchiveFolder) continue;
                            var relative = Join(folder, name);
                            if (index.Metadata.Contains(relative) || boundParts?.Contains(name) == true)
                                continue;
                            if (area == ArchiveFileSearchArea.Gog && IsGogReceipt(name))
                            {
                                // A receipt absent from the trusted inventory can claim unknown paths.
                                metadataUncertain = true;
                                continue;
                            }

                            var entry = directory.ReadEntry(name, out _) ?? throw new IOException("Archive entry disappeared.");
                            if (entry.MountId != root.Identity.MountId)
                            {
                                issues.Add(new(Display(relative), ArchiveFileSearchLimit.Unsafe));
                                continue;
                            }
                            if (entry.IsDirectory)
                            {
                                if (IsManagedWorkspace(area, folder, name))
                                    issues.Add(new(Display(relative), ArchiveFileSearchLimit.Busy));
                                else pending.Push(relative);
                                continue;
                            }
                            if (!entry.IsRegularFile)
                            {
                                issues.Add(new(Display(relative), ArchiveFileSearchLimit.Unsafe));
                                continue;
                            }

                            files++;
                            var stamp = directory.ObserveFileForDisplay(name);
                            if (stamp == null || stamp.Value.Identity != entry)
                                throw new IOException("Archive entry changed.");
                            ArchiveFileSearchFinding? finding = ArchiveFileSearchFinding.Unrecorded;
                            if (index.Claims.TryGetValue(relative, out var proofs))
                                finding = proofs.All(proof => proof.Changed(stamp.Value, directory.Identity))
                                    ? ArchiveFileSearchFinding.Changed : null;
                            else if (index.Ignored?[folder].Contains(name, FileSystemPathIdentity.Comparer) == true)
                                finding = index.IgnoredChanged(folder, name, stamp.Value)
                                    ? ArchiveFileSearchFinding.Changed : ArchiveFileSearchFinding.Ignored;
                            if (finding != null)
                                hits.Add(new(area, anchor.Path, anchor.Entry, relative, Display(relative), stamp.Value, finding.Value));
                            Report();
                        }
                        if (directory.ObserveDirectory() != before)
                            throw new IOException("Archive directory changed.");
                        visited.Add(folder, before);
                        directories++;
                        Report();
                    }
                    catch (Exception ex) when (IsReadFailure(ex))
                    {
                        hits.RemoveRange(firstInFolder, hits.Count - firstInFolder);
                        index.Blocked.Add(folder);
                        issues.Add(new(display, ex is UnauthorizedAccessException ? ArchiveFileSearchLimit.Unavailable : ArchiveFileSearchLimit.Changed));
                    }
                }
                bool Blocked(string folder)
                {
                    if (index.Blocked.Count == 0) return false;
                    for (var candidate = folder; ; candidate = Parent(candidate))
                    {
                        if (index.Blocked.Contains(candidate)) return true;
                        if (candidate == ".") return false;
                    }
                }
                if (metadataUncertain)
                    throw new ArchiveSearchMetadataException();

                anchor.Verify();
                verifyConnection();
                if (index.MetadataCurrent?.Invoke() == false)
                    throw new IOException("Archive metadata changed.");
                foreach (var (folder, stamp) in visited)
                {
                    ct.ThrowIfCancellationRequested();
                    using var directory = OpenDirectory(root, folder);
                    if (directory.ObserveDirectory() != stamp)
                        throw new IOException("Archive directory changed during search.");
                }
                anchor.Verify();
            }
            catch (Exception ex) when (IsReadFailure(ex))
            {
                hits.RemoveRange(start, hits.Count - start);
                issues.Add(new(label, ex switch
                {
                    GameArchiveConfigurationException { Connection: GameArchiveConnection.Different or GameArchiveConnection.Concurrent } =>
                        ArchiveFileSearchLimit.Changed,
                    ArchiveSearchMetadataException or ItchException or LocalArchiveException => ArchiveFileSearchLimit.Metadata,
                    _ => ArchiveFileSearchLimit.Unavailable
                }));
            }

            string Display(string relative) => label == "." ? relative : Join(label, relative);
        }

        void Report()
        {
            if (progress == null || Stopwatch.GetElapsedTime(lastProgress).TotalMilliseconds < 125) return;
            lastProgress = Stopwatch.GetTimestamp();
            progress.Report(new(directories, files));
        }
    }

    private Inventory GogInventory(DownloadSettings settings, DirectoryHandle root, CancellationToken ct)
    {
        if (!ArchiveTransferGuard.Allows(root)) throw new ArchiveSearchMetadataException();
        var (overview, ignored) = gog.ReadFileSearchOverview(settings, ct);
        if (!overview.CanCompare || overview.Manifest.DirectoryIdentity != root.Identity || overview.Manifest.Document?.Removal != null)
            throw new ArchiveSearchMetadataException();
        var index = new Inventory { MetadataCurrent = () => gog.FileSearchOverviewIsCurrent(settings, overview, ct) };
        index.Metadata.UnionWith([GogArchiveVolume.MarkerName, GogArchiveManifest.FileName, GogArchiveManifest.BackupName,
            GogArchiveManifest.LeaseName, GogArchiveManifestStore.SuppressionsFile]);
        foreach (var receipt in overview.Receipts)
        {
            ct.ThrowIfCancellationRequested();
            index.Metadata.Add(Join(receipt.Assignment.RelativePath, receipt.FileName));
            foreach (var part in receipt.ActiveParts())
                index.Claim(Join(receipt.SourceDirectory, part.RelativePath),
                    new(part.Size, receipt.SourceIdentity, GogStamp: part.RecordedFileIdentity));
        }
        foreach (var issue in overview.Issues)
        {
            if (issue.Problem == GogArchiveReceiptProblem.MissingDirectory ||
                !IsGogReceipt(Path.GetFileName(issue.RelativePath))) continue;
            index.Metadata.Add(issue.RelativePath);
            index.Blocked.Add(issue.Pending?.SourceDirectory ?? Parent(issue.RelativePath));
        }
        foreach (var reference in overview.Manifest.Assignments.SelectMany(assignment => assignment.BoundInstallers))
        {
            var path = Join(reference.Directory, reference.FileName);
            if (index.Claims.ContainsKey(path)) continue;
            index.Claim(path, new(null));
            if (!index.UnverifiedEntries.TryGetValue(reference.Directory, out var entries))
                index.UnverifiedEntries[reference.Directory] = entries = new(StringComparer.Ordinal);
            entries.Add(reference.FileName);
        }
        var excluded = GogArchiveManifestStore.EffectiveIgnoredImportFiles(overview.Manifest.Document, overview.Receipts);
        index.Ignored = excluded;
        if (ignored != null && overview.CheckBinding is { } binding)
            index.IgnoredChanged = (folder, name, stamp) => ignored.Directories.TryGetValue(folder, out var prior) &&
                prior.IgnoredFiles?.TryGetValue(name, out var expected) == true &&
                !binding.Matches(stamp, expected, prior.Binding ?? ignored.Binding);
        return index;
    }

    private Inventory ItchInventory(DownloadSettings settings, DirectoryHandle root, CancellationToken ct)
    {
        if (!ArchiveTransferGuard.Allows(root)) throw new ArchiveSearchMetadataException();
        var store = new ItchArchiveStore(dataRoot);
        var before = root.ObserveFile(ItchArchiveStore.ManifestName);
        var marker = root.ObserveFile(ItchArchiveStore.MarkerName);
        var directoryStamp = root.ObserveDirectory();
        var manifest = store.Browse(settings);
        if (before == null || marker == null || manifest.Removal != null ||
            root.ObserveFile(ItchArchiveStore.ManifestName) != before || root.ObserveFile(ItchArchiveStore.MarkerName) != marker)
            throw new ArchiveSearchMetadataException();
        var index = new Inventory { MetadataCurrent = () => root.ObserveFile(ItchArchiveStore.ManifestName) == before &&
            root.ObserveFile(ItchArchiveStore.MarkerName) == marker && ArchiveTransferGuard.Allows(root) &&
            root.ReadEntry(ArchiveManifestJournal.Name, out _) == null && root.ObserveDirectory() == directoryStamp };
        index.Metadata.UnionWith([ItchArchiveStore.ManifestName, ItchArchiveStore.MarkerName, ItchArchiveStore.UpdateFileName,
            ".retromind-itch-archive.lock", ".retromind-itch-updates.lock", ArchiveManifestJournal.Name]);
        foreach (var receipt in manifest.Packages)
        {
            var binding = manifest.FileBindings?.GetValueOrDefault(receipt.Generation);
            index.Claim(receipt.PackagePath, new(receipt.Length, binding?.Parent, binding?.Stamp));
            if (!receipt.InPlace) index.Metadata.Add(Join(Parent(receipt.PackagePath), "receipt.json"));
        }
        foreach (var pending in store.ReadSearchReservations(settings, root.Identity, ct))
        {
            index.Metadata.Add(pending.Name);
            if (!pending.Bound)
                index.Blocked.Add(pending.Folder);
            else if (pending.Parent != null)
            {
                index.Metadata.Add(Join(pending.Folder, "receipt.json"));
                index.Claim(pending.Package, new(pending.Length, pending.Parent));
            }
        }
        return index;
    }

    private Inventory LocalInventory(DownloadSettings settings, DirectoryHandle root, CancellationToken ct)
    {
        const string folder = LocalArchiveManifest.MetadataDirectory;
        using var metadata = OpenDirectory(root, folder);
        var stamp = metadata.ObserveDirectory();
        var marker = metadata.ObserveFile(LocalArchiveStore.MarkerName);
        var before = metadata.ObserveFile(LocalArchiveStore.ManifestName);
        var store = new LocalArchiveStore(dataRoot, sharedSettings: settings);
        var catalog = store.BrowseAsync(ct).GetAwaiter().GetResult();
        if (catalog == null || catalog.Removal != null || before == null || marker == null ||
            metadata.ObserveFile(LocalArchiveStore.ManifestName) != before ||
            metadata.ReadEntry(LocalArchiveStore.TransferJournalName, out _) != null)
            throw new ArchiveSearchMetadataException();
        var index = new Inventory
        {
            MetadataCurrent = () =>
            {
                using var latest = OpenDirectory(root, folder);
                return latest.ObserveDirectory() == stamp && latest.ObserveFile(LocalArchiveStore.ManifestName) == before &&
                    latest.ObserveFile(LocalArchiveStore.MarkerName) == marker;
            }
        };
        index.Metadata.UnionWith(new[] { LocalArchiveStore.MarkerName, LocalArchiveStore.ManifestName, LocalArchiveStore.TransferJournalName,
            ArchiveManifestJournal.Name }.Select(name => Join(folder, name)));
        foreach (var file in catalog.Files)
        {
            ct.ThrowIfCancellationRequested();
            index.Claim(file.Path, new(file.Bytes, file.ParentIdentity, file.RecordedStamp, Damaged: file.Damaged));
        }
        return index;
    }

    internal static string? VerifiedParent(ArchiveFileSearchHit hit)
    {
        try
        {
            var anchor = StoreDirectoryDeletionHelper.CaptureDirectory(hit.Root);
            if (anchor.Entry != hit.RootIdentity) return null;
            using var root = new DirectoryHandle(anchor.Path, anchor.Entry);
            var parent = Parent(hit.Path);
            using var directory = OpenDirectory(root, parent);
            if (directory.ObserveFileForDisplay(Path.GetFileName(hit.Path)) != hit.Stamp) return null;
            anchor.Verify();
            return parent == "." ? anchor.Path : Path.Combine(anchor.Path, parent);
        }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    private static DirectoryHandle OpenDirectory(DirectoryHandle root, string path)
    {
        var current = root.Duplicate();
        try
        {
            if (path == ".") return current;
            foreach (var part in path.Split('/'))
            {
                var identity = current.ReadEntry(part, out _) ?? throw new IOException("Archive directory missing.");
                var next = current.OpenChildDirectory(part, identity);
                current.Dispose();
                current = next;
            }
            return current;
        }
        catch
        {
            current.Dispose();
            throw;
        }
    }

    private static bool IsManagedWorkspace(ArchiveFileSearchArea area, string folder, string name) =>
        area == ArchiveFileSearchArea.Itch && folder == "." && HasIdSuffix(name, ".pending-") ||
        area == ArchiveFileSearchArea.Gog && HasIdSuffix(name, ".incoming-") ||
        area == ArchiveFileSearchArea.Local && HasIdSuffix(name, ".retromind-local-transfer-");
    private static bool HasIdSuffix(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out _);
    private static bool IsGogReceipt(string name) =>
        name.StartsWith(GogArchivePackageReceipt.Prefix, StringComparison.OrdinalIgnoreCase) &&
        name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
        name.Length == GogArchivePackageReceipt.Prefix.Length + 69 &&
        name.AsSpan(GogArchivePackageReceipt.Prefix.Length, 64).ToString().All(Uri.IsHexDigit);

    private static string Join(string parent, string name) => parent == "." ? name : name == "." ? parent : parent + "/" + name;
    private static string Parent(string path) => Path.GetDirectoryName(path) is { Length: > 0 } parent ? parent : ".";
    private static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or ItchException or LocalArchiveException or System.Text.Json.JsonException or InvalidDataException;

    private sealed class ArchiveSearchMetadataException : IOException;

    private sealed class Inventory
    {
        internal readonly Dictionary<string, List<Proof>> Claims = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Metadata = new(StringComparer.Ordinal);
        internal readonly HashSet<string> Blocked = new(StringComparer.Ordinal);
        internal readonly Dictionary<string, HashSet<string>> UnverifiedEntries = new(StringComparer.Ordinal);
        internal ILookup<string, string>? Ignored { get; set; }
        internal Func<string, string, FileStamp, bool> IgnoredChanged { get; set; } = (_, _, _) => false;
        internal Func<bool>? MetadataCurrent { get; init; }

        internal void Claim(string path, Proof proof)
        {
            if (!Claims.TryGetValue(path, out var claims)) Claims.Add(path, claims = []);
            claims.Add(proof);
        }
    }

    private sealed record Proof(long? Bytes, EntryIdentity? Parent = null, FileStamp? Recorded = null,
        GogArchiveRecordedFileStamp? GogStamp = null, bool Damaged = false)
    {
        internal bool Changed(FileStamp actual, EntryIdentity directory) => Damaged ||
            Bytes is { } expected && actual.Size != expected ||
            GogStamp is { } gog && (!gog.MatchesLocalObservation(actual) ||
                Parent is { } source && !GogArchiveRecordedFileStamp.SameLocalIdentity(source, directory)) ||
            Recorded is { } stamp && (!new ArchiveFileEvidence(stamp, true).Matches(actual, ArchiveBinding.Remounted) ||
                Parent is { } parent && !ArchiveFileEvidence.SameEntry(parent, directory, ArchiveBinding.Remounted));
    }
}
