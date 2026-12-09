using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

internal enum GogArchiveCatalogStatus { Available, SignInRequired, AccessDenied, Unavailable, Partial, RateLimited, AccountChanged }
internal enum GogArchiveReadStatus { Available, Missing, UnsafeOrUnreadable, DifferentVolume, Partial }
internal enum GogArchiveMappingStatus { Unknown, Suggested, Manual, Verified, Historical, Ambiguous }
internal enum GogArchiveEvidence { Current, Historical, IncompleteOrDamaged, DifferentFromCurrent, Unverified, Recorded }
internal enum GogArchivePartStatus { Verified, Missing, Different, Unreadable, NoProviderDigest, Recorded }
internal enum GogArchiveScanPhase { Enumerating, Catalog, Verifying }

internal sealed record GogArchiveInventoryProgress(GogArchiveScanPhase Phase, int Directories, int Files,
    int MetadataRequests, long BytesRead);
internal sealed record GogArchiveInventoryMetrics(int Directories, int Files, int InstallerCandidates,
    int InstallerOpens, int ReceiptOpens, int HashPasses, long BytesRead, int MetadataRequests, TimeSpan Elapsed);
internal sealed record GogArchivePartResult(string Name, GogArchivePartStatus Status, string? Sha256,
    LinuxFileSystemHelper.FileStamp? Stamp = null);
internal sealed record GogArchivePackageResult(GogArchiveProduct Product, GogArchiveVariant Variant,
    GogArchiveEvidence Evidence, IReadOnlyList<GogArchivePartResult> Parts, string? LegacyRevision = null, bool VariantAmbiguous = false,
    string? LegacyPayloadRevision = null, GogArchivePackageReceipt? RecordedReceipt = null);
internal sealed record GogArchiveDirectoryResult(string RelativePath, GogArchiveMappingStatus Mapping,
    IReadOnlyList<GogArchiveProduct> Products, IReadOnlyList<GogArchivePackageResult> Packages,
    IReadOnlyList<string> ProtectedFiles, bool SharesProductWithAnotherDirectory, GogArchiveProduct? ManualProduct = null)
{
    private bool HasProvenProducts => Mapping is GogArchiveMappingStatus.Verified or GogArchiveMappingStatus.Historical ||
        Mapping == GogArchiveMappingStatus.Ambiguous && Packages.Any(package =>
            package.Evidence is GogArchiveEvidence.Current or GogArchiveEvidence.Historical);

    private bool ManualConflicts => ManualProduct != null && HasProvenProducts &&
        !Products.Any(product => product.Id == ManualProduct.Id || product.BaseProductId == ManualProduct.Id);
    internal GogArchiveMappingStatus EffectiveMapping => ManualConflicts ? GogArchiveMappingStatus.Ambiguous :
        ManualProduct != null && !HasProvenProducts ? GogArchiveMappingStatus.Manual : Mapping;
    internal IReadOnlyList<GogArchiveProduct> EffectiveProducts => ManualProduct == null ? Products :
        ManualConflicts ? Products.Append(ManualProduct).ToArray() : HasProvenProducts ? Products : [ManualProduct];
}
internal sealed record GogArchiveInventoryResult(GogArchiveReadStatus ReadStatus, GogArchiveCatalogStatus CatalogStatus,
    IReadOnlyList<GogArchiveProduct> Products, IReadOnlyList<GogArchiveDirectoryResult> Directories, GogArchiveInventoryMetrics Metrics);

public sealed partial class GogArchiveInventory(GogAuthService auth, GogLibraryService library, GogInstallService installer)
{
    internal Task<GogArchiveInventoryResult> ScanAsync(DownloadSettings selection,
        IReadOnlyDictionary<string, string>? manualMappings = null,
        IProgress<GogArchiveInventoryProgress>? progress = null, CancellationToken ct = default,
        IProgress<IReadOnlyList<GogArchiveDirectoryResult>>? completedDirectories = null,
        GogArchiveAdoptionSession? adoption = null)
    {
        // Snapshot caller-owned input before moving directory enumeration and hashing off the UI thread.
        var mappings = manualMappings == null
            ? new Dictionary<string, string>(FileSystemPathIdentity.Comparer)
            : new Dictionary<string, string>(manualMappings, FileSystemPathIdentity.Comparer);
        var accountGeneration = auth.CatalogAccountGeneration;
        return Task.Run(() => new Scan(auth, library, installer, mappings, progress, completedDirectories, adoption, ct)
            .RunAsync(selection, accountGeneration), ct);
    }

    private sealed partial class Scan(GogAuthService auth, GogLibraryService library, GogInstallService installer,
        Dictionary<string, string> manual, IProgress<GogArchiveInventoryProgress>? progress,
        IProgress<IReadOnlyList<GogArchiveDirectoryResult>>? completedDirectories, GogArchiveAdoptionSession? adoption,
        CancellationToken ct)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Dictionary<string, Folder> _folders = new(FileSystemPathIdentity.Comparer);
        private readonly Dictionary<string, GogArchiveProduct> _products = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogInstallService.ArchiveProductMetadata> _metadata = new(StringComparer.Ordinal);
        private readonly Dictionary<string, GogArchiveFileMetadata> _parts = new(StringComparer.Ordinal);
        private readonly Dictionary<long, HashSet<Folder>> _sizes = [];
        private readonly Dictionary<string, HashSet<Folder>> _productHints = new(StringComparer.Ordinal);
        private GogArchiveVolume? _volume;
        private StoreDirectoryDeletionHelper.DirectoryIdentity _root;
        private GogArchiveCatalogStatus _catalogStatus = GogArchiveCatalogStatus.Unavailable;
        private GogArchiveReadStatus _readStatus = GogArchiveReadStatus.Available;
        private long _lastProgress;
        private int _files, _installerCandidates, _installerOpens, _receiptOpens, _hashPasses, _requests;
        private long _bytesRead;

        internal async Task<GogArchiveInventoryResult> RunAsync(DownloadSettings settings, object accountGeneration)
        {
            try
            {
                var root = GogInstallerArchive.GetArchiveRoot(settings);
                _volume = settings.GogArchiveIdentity != null || string.IsNullOrWhiteSpace(settings.GogArchiveDirectory)
                    ? GogArchiveVolume.Validate(settings) : null;
                _root = StoreDirectoryDeletionHelper.CaptureDirectory(root);
                _volume?.VerifyPath(root);
                Enumerate();
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Finish(ReadStatus(ex), [], []);
            }

            GogAuthService.CatalogSession? session = null;
            try
            {
                if (!ReferenceEquals(accountGeneration, auth.CatalogAccountGeneration))
                    throw new AccountChangedException();
                session = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
                _catalogStatus = session == null ? GogArchiveCatalogStatus.SignInRequired : GogArchiveCatalogStatus.Available;
                if (session != null)
                    await CatalogAsync(session).ConfigureAwait(false);
            }
            catch (AccountChangedException)
            {
                _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
            {
                _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Unavailable);
            }

            try
            {
                await VerifyDirectoriesAsync(session).ConfigureAwait(false);
                _root.Verify();
                VerifyFolder(_root.Path);
                ct.ThrowIfCancellationRequested();
                InvalidateCatalogIfNeeded(session);
                return Finish(_readStatus, _products.Values.OrderBy(product => product.Title, StringComparer.CurrentCulture)
                    .ThenBy(product => product.Id, StringComparer.Ordinal).ToArray(), BuildDirectories());
            }
            catch (Exception ex) when (IsReadError(ex))
            {
                return Finish(ReadStatus(ex), [], []);
            }
        }

        private async Task CatalogAsync(GogAuthService.CatalogSession session)
        {
            Report(GogArchiveScanPhase.Catalog, true);
            IReadOnlyList<Models.Stores.StoreGameRecord> games = [];
            try
            {
                games = await library.GetOwnedGamesAsync(session, ct, RequestStarted).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
            {
                _catalogStatus = GogArchiveCatalogStatus.Partial;
            }
            var token = await AccessTokenAsync(session).ConfigureAwait(false);
            RequestStarted();
            var ids = await installer.ReadOwnedProductIdsAsync(token, ct, requireOwnedList: true).ConfigureAwait(false);
            ids.UnionWith(games.Select(game => game.StoreGameId).Where(GogInstallService.IsArchiveProductId));

            var titles = games.ToDictionary(game => game.StoreGameId, game => game.Title, StringComparer.Ordinal);
            var parents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
            foreach (var id in ids.Order(StringComparer.Ordinal))
            {
                token = await AccessTokenAsync(session).ConfigureAwait(false);
                RequestStarted();
                Report(GogArchiveScanPhase.Catalog);
                try
                {
                    var data = await installer.ReadArchiveProductAsync(id, token, ct).ConfigureAwait(false);
                    _metadata.Add(id, data);
                    if (!string.IsNullOrWhiteSpace(data.Title))
                        titles[id] = data.Title;
                    if (!data.HasInstallerList && _catalogStatus == GogArchiveCatalogStatus.Available)
                        _catalogStatus = GogArchiveCatalogStatus.Partial;
                    foreach (var child in data.DlcIds.Where(ids.Contains))
                    {
                        if (!parents.TryGetValue(child, out var bases))
                            parents.Add(child, bases = new HashSet<string>(StringComparer.Ordinal));
                        bases.Add(id);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
                {
                    _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Partial);
                    if (_catalogStatus is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited)
                        break;
                }
            }

            if (_catalogStatus == GogArchiveCatalogStatus.AccessDenied)
                return;
            foreach (var id in ids)
                _products.Add(id, new GogArchiveProduct(id, titles.GetValueOrDefault(id) ?? $"GOG {id}",
                    parents.TryGetValue(id, out var bases) && bases.Count == 1 ? bases.Single() : null));
            IndexProductHints();
            if (_catalogStatus == GogArchiveCatalogStatus.RateLimited)
                return;
            Report(GogArchiveScanPhase.Verifying, true);

            foreach (var (id, data) in _metadata)
            {
                var product = _products[id];
                foreach (var group in data.Groups)
                {
                    var candidates = FindCandidates(product, group);
                    if (adoption != null)
                        candidates.RemoveWhere(folder => !adoption.IncludesFolder(folder.RelativePath));
                    if (candidates.Count == 0)
                        continue;

                    var files = new List<GogArchiveFileMetadata>(group.Parts.Length);
                    foreach (var part in group.Parts)
                    {
                        token = await AccessTokenAsync(session).ConfigureAwait(false);
                        try
                        {
                            if (part.Downlink is not { Length: > 0 } key)
                            {
                                if (_catalogStatus == GogArchiveCatalogStatus.Available)
                                    _catalogStatus = GogArchiveCatalogStatus.Partial;
                                files.Add(new GogArchiveFileMetadata(part.Id, null, part.Size, null));
                                continue;
                            }

                            if (_parts.TryGetValue(key, out var cached))
                            {
                                files.Add(cached with { Id = part.Id, Size = cached.Size ?? part.Size });
                                continue;
                            }

                            var file = await installer.ReadArchivePartAsync(part with { Size = null }, token, RequestStarted, ct).ConfigureAwait(false);
                            _parts.Add(key, file);
                            files.Add(file with { Size = file.Size ?? part.Size });
                            if (file.Md5 == null && _catalogStatus == GogArchiveCatalogStatus.Available)
                                _catalogStatus = GogArchiveCatalogStatus.Partial;
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && IsMetadataError(ex))
                        {
                            _catalogStatus = CatalogStatus(ex, GogArchiveCatalogStatus.Partial);
                            if (_catalogStatus is GogArchiveCatalogStatus.AccessDenied or GogArchiveCatalogStatus.RateLimited)
                                return;
                            var file = new GogArchiveFileMetadata(part.Id, null, part.Size, null);
                            _parts.TryAdd(part.Downlink!, file with { Size = null });
                            files.Add(file);
                        }
                    }

                    var variant = new GogArchiveVariant(group.Platform, group.Language, group.Id, group.Version, files);
                    var names = files.Select(file => file.Name).OfType<string>().ToArray();
                    if (adoption != null && !adoption.IncludesParts(names))
                        continue;
                    foreach (var folder in candidates)
                        if (names.Any(folder.Files.ContainsKey) || names.Any(folder.Skipped.Contains))
                            folder.Candidates.Add((product, variant, group.HasConsistentFileList));
                }
            }
        }

        private async Task VerifyDirectoriesAsync(GogAuthService.CatalogSession? session)
        {
            InvalidateCatalogIfNeeded(session);
            var batch = new List<GogArchiveDirectoryResult>();
            var lastBatch = _clock.ElapsedMilliseconds;
            var previewSent = false;
            foreach (var folder in _folders.Values.OrderBy(folder => folder.RelativePath, FileSystemPathIdentity.Comparer))
            {
                ct.ThrowIfCancellationRequested();
                if (adoption != null && !adoption.IncludesFolder(folder.RelativePath))
                    continue;
                InvalidateCatalogIfNeeded(session);
                foreach (var candidate in folder.Candidates)
                    await CompareCurrentAsync(folder, candidate.Product, candidate.Variant, candidate.Consistent).ConfigureAwait(false);
                folder.Candidates.Clear();
                await ReadHistoricalAsync(folder).ConfigureAwait(false);
                InvalidateCatalogIfNeeded(session);

                if (completedDirectories == null && adoption == null)
                    continue;
                var result = BuildDirectory(folder);
                if (adoption != null)
                    adoption.Publish(result, folder.Directory.Entry,
                        () => session == null || auth.IsSameCatalogAccount(session), ct);
                if (completedDirectories == null)
                    continue;
                batch.Add(result);
                if (batch.Count >= 24 || _clock.ElapsedMilliseconds - lastBatch >= 150 ||
                    !previewSent && result.Mapping is GogArchiveMappingStatus.Verified or GogArchiveMappingStatus.Historical)
                {
                    ReportBatch();
                    previewSent = true;
                }
            }
            if (batch.Count > 0)
                ReportBatch();

            void ReportBatch()
            {
                _root.Verify();
                VerifyFolder(_root.Path);
                completedDirectories?.Report(batch.ToArray());
                batch.Clear();
                lastBatch = _clock.ElapsedMilliseconds;
            }
        }

        private bool _providerResultsInvalidated;

        private void InvalidateCatalogIfNeeded(GogAuthService.CatalogSession? session)
        {
            if (session != null && !auth.IsSameCatalogAccount(session))
                _catalogStatus = GogArchiveCatalogStatus.AccountChanged;
            if (_providerResultsInvalidated ||
                _catalogStatus is not (GogArchiveCatalogStatus.AccountChanged or GogArchiveCatalogStatus.AccessDenied))
                return;
            _providerResultsInvalidated = true;
            _products.Clear();
            _productHints.Clear();
            foreach (var folder in _folders.Values)
            {
                folder.Candidates.Clear();
                folder.Packages.RemoveAll(package => package.LegacyRevision == null);
                for (var index = 0; index < folder.Packages.Count; index++)
                {
                    var package = folder.Packages[index];
                    folder.Packages[index] = package with
                    {
                        Product = new GogArchiveProduct(package.Product.Id, $"GOG {package.Product.Id}", null)
                    };
                }
            }
        }

        private async Task<string> AccessTokenAsync(GogAuthService.CatalogSession initial)
        {
            ct.ThrowIfCancellationRequested();
            if (!auth.IsSameCatalogAccount(initial))
                throw new AccountChangedException();
            var current = await auth.GetCatalogSessionAsync(ct).ConfigureAwait(false);
            if (!auth.IsSameCatalogAccount(initial))
                throw new AccountChangedException();
            return current?.AccessToken ?? throw new HttpRequestException("GOG archive session expired.", null, HttpStatusCode.Unauthorized);
        }

        private void RequestStarted() => _requests++;

        private void Report(GogArchiveScanPhase phase, bool force = false)
        {
            if (progress == null || !force && _clock.ElapsedMilliseconds - _lastProgress < 150)
                return;
            _lastProgress = _clock.ElapsedMilliseconds;
            progress.Report(new GogArchiveInventoryProgress(phase, _folders.Count, _files, _requests, _bytesRead));
        }

        private GogArchiveInventoryResult Finish(GogArchiveReadStatus status, IReadOnlyList<GogArchiveProduct> products,
            IReadOnlyList<GogArchiveDirectoryResult> directories) =>
            new(status, _catalogStatus, products, directories,
                new GogArchiveInventoryMetrics(_folders.Count, _files, _installerCandidates, _installerOpens, _receiptOpens,
                    _hashPasses, _bytesRead, _requests, _clock.Elapsed));

        private static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException;
        private static bool IsMetadataError(Exception error) =>
            error is HttpRequestException or JsonException or IOException or InvalidOperationException or TimeoutException or OperationCanceledException;
        private static GogArchiveCatalogStatus CatalogStatus(Exception error, GogArchiveCatalogStatus fallback) => error switch
        {
            HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } =>
                GogArchiveCatalogStatus.AccessDenied,
            HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => GogArchiveCatalogStatus.RateLimited,
            _ => fallback
        };

        private static GogArchiveReadStatus ReadStatus(Exception error) => error switch
        {
            DirectoryNotFoundException or GogArchiveVolumeException { Reason: Downloads.DownloadReason.ArchiveVolumeMissing } =>
                GogArchiveReadStatus.Missing,
            GogArchiveVolumeException { Reason: Downloads.DownloadReason.ArchiveVolumeDifferent } =>
                GogArchiveReadStatus.DifferentVolume,
            _ => GogArchiveReadStatus.UnsafeOrUnreadable
        };

        private sealed class AccountChangedException : Exception;
    }
}
