using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Retromind.Services.Downloads;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog.Auth;

namespace Retromind.Services.Stores.Gog;

public sealed record GogUninstallResult(bool GameRemoved, bool PrefixPreserved, bool Cancelled = false,
    string? ErrorMessage = null);

public enum GogInstallPlatform
{
    Linux = 0,
    Windows = 1
}

public sealed record GogInstallerDownloadFile(
    string Url,
    string FileName,
    long? Size,
    string? ChecksumUrl = null)
{
    internal GogDownloadChecksum? Checksum { get; init; }
    internal long? ExpectedSize => Checksum?.TotalSize ?? (Size is > 0 ? Size : null);
}

internal sealed record GogResolvedDownloadLink(
    string DownloadUrl,
    string? ChecksumUrl);

internal sealed record GogDownloadChecksum(
    long? TotalSize,
    string? Md5);

internal sealed class GogInstallerDownloadLimitExceededException(string message)
    : IOException(message);

internal sealed class GogInstallerChecksumException(string message, bool isInvalid) : IOException(message)
{
    internal bool IsInvalid { get; } = isInvalid;
}
internal sealed class GogInstallerLinkRejectedException() :
    IOException(Strings.ResourceManager.GetString("Downloads.Reason.GogInstallerLinkRejected", Strings.Culture) ??
        "The installer link was rejected. Retry to request a new link.");
internal sealed class GogInstallerInactivityException() :
    TimeoutException(Strings.ResourceManager.GetString("Downloads.Reason.GogNetworkInactivity", Strings.Culture) ??
        "The GOG server stopped sending data. Retry to resume the download.");

public sealed record GogInstallerPackage(
    string GameId,
    GogInstallPlatform Platform,
    string InstallerName,
    string Version,
    IReadOnlyList<GogInstallerDownloadFile> Files)
{
    internal string? Language { get; init; }
    internal string? GroupId { get; init; }
    internal string? ProductTitle { get; init; }
    internal string? BaseProductId { get; init; }

    public string DisplayName =>
        string.IsNullOrWhiteSpace(Version) ? InstallerName : $"{InstallerName} ({Version})";
}

public sealed record GogDlcCatalogItem(
    string ProductId,
    string Title,
    IReadOnlyList<GogInstallPlatform> AvailableInstallerPlatforms,
    IReadOnlyList<GogDlcInstallerMetadata>? InstallerMetadata = null)
{
    public bool HasInstaller => AvailableInstallerPlatforms.Count > 0;
    public bool DetailsUnavailable { get; init; }

    public GogDlcInstallerMetadata? GetInstallerMetadata(GogInstallPlatform platform) =>
        InstallerMetadata?.FirstOrDefault(metadata => metadata.Platform == platform);
}

public sealed record GogDlcInstallerMetadata(
    GogInstallPlatform Platform,
    string Version,
    string Signature)
{
    internal string? ProviderSignature { get; init; }
}

public sealed record GogDownloadedInstallerPackage(
    string StagingDirectory,
    string EntryFilePath,
    IReadOnlyList<string> DownloadedFiles)
{
    internal GogInstallerPayload? LocalPayload { get; init; }
}

public sealed record GogInstallerDownloadProgress(
    string FileName,
    int FileIndex,
    int FileCount,
    long BytesDownloadedCurrentFile,
    long? BytesTotalCurrentFile,
    long BytesDownloadedOverall,
    long? BytesTotalOverall)
{
    internal long NetworkBytesOverall { get; init; }
}

public sealed record GogPlayTaskInfo(
    string Path,
    string? Arguments,
    string? WorkingDirectory,
    bool IsPrimary);

public sealed partial class GogInstallService
{
    private static readonly Uri ApiBaseUri = new("https://api.gog.com/");
    private static readonly Uri EmbedBaseUri = new("https://embed.gog.com/");
    internal const long MaxInstallerFileDownloadBytes = 64L * 1024 * 1024 * 1024;
    internal const int MaxChecksumMetadataBytes = 2 * 1024 * 1024;
    private readonly TimeSpan _bodyInactivityLimit = TimeSpan.FromSeconds(90);

    private readonly GogAuthService _authService;
    private readonly HttpClient _httpClient;
    private readonly HttpClient _downloadHttpClient;
    private readonly long _maxInstallerFileDownloadBytes;
    private readonly int _maxChecksumMetadataBytes;
    private readonly SemaphoreSlim _transfer = new(1, 1);
    internal Action<GogArchivePublicationStep, string>? ArchivePublicationCheckpoint { get; set; }
    private readonly object _queuedStagingGate = new();
    private readonly Dictionary<string, bool> _activeQueuedStaging = new(StringComparer.Ordinal);

    public GogInstallService(
        GogAuthService authService,
        HttpClient httpClient,
        HttpClient? downloadHttpClient = null)
    {
        _authService = authService ?? throw new ArgumentNullException(nameof(authService));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _maxInstallerFileDownloadBytes = MaxInstallerFileDownloadBytes;
        _maxChecksumMetadataBytes = MaxChecksumMetadataBytes;
        _downloadHttpClient = downloadHttpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromHours(2)
        };
        if (downloadHttpClient == null)
        {
            if (_httpClient.DefaultRequestHeaders.UserAgent.Count > 0)
            {
                foreach (var userAgent in _httpClient.DefaultRequestHeaders.UserAgent)
                    _downloadHttpClient.DefaultRequestHeaders.UserAgent.Add(userAgent);
            }
            else
            {
                _downloadHttpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Retromind/1.0 (Linux Portable Media Manager)");
            }
        }
    }

    internal GogInstallService(
        GogAuthService authService,
        HttpClient httpClient,
        HttpClient downloadHttpClient,
        long maxInstallerFileDownloadBytes,
        int maxChecksumMetadataBytes,
        TimeSpan? bodyInactivityLimit = null)
        : this(authService, httpClient, downloadHttpClient)
    {
        if (maxInstallerFileDownloadBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxInstallerFileDownloadBytes));
        if (maxChecksumMetadataBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxChecksumMetadataBytes));

        _maxInstallerFileDownloadBytes = maxInstallerFileDownloadBytes;
        _maxChecksumMetadataBytes = maxChecksumMetadataBytes;
        if (bodyInactivityLimit is { } limit)
            _bodyInactivityLimit = limit > TimeSpan.Zero ? limit : throw new ArgumentOutOfRangeException(nameof(bodyInactivityLimit));
    }

    internal static bool IsLikelyAuthenticationIssue(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    public async Task<GogInstallerPackage?> ResolveInstallerPackageAsync(
        string gameId,
        GogInstallPlatform platform,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            throw new ArgumentException("Game ID is required.", nameof(gameId));

        var accessToken = await _authService.GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new HttpRequestException("GOG authentication is required.", null, HttpStatusCode.Unauthorized);

        var productUri = new Uri(ApiBaseUri, $"products/{Uri.EscapeDataString(gameId)}?expand=downloads");
        using var productRequest = CreateAuthorizedRequest(productUri, accessToken);
        using var productResponse = await _httpClient.SendAsync(productRequest, ct).ConfigureAwait(false);
        GogArchiveRateLimit.ThrowIfLimited(productResponse);
        var productBody = await productResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!productResponse.IsSuccessStatusCode)
            throw new HttpRequestException("GOG product request failed.", null, productResponse.StatusCode);

        using var productJson = JsonDocument.Parse(productBody);
        if (!TrySelectInstaller(productJson.RootElement, platform, out var selectedInstaller))
            return null;

        var installerName = GetString(selectedInstaller, "name");
        if (string.IsNullOrWhiteSpace(installerName))
            installerName = $"GOG {gameId}";

        var installerVersion = GetString(selectedInstaller, "version") ?? string.Empty;

        if (!selectedInstaller.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array)
            return null;

        var resolvedFiles = new List<GogInstallerDownloadFile>();
        var index = 0;
        foreach (var file in filesElement.EnumerateArray())
        {
            index++;
            var downlinkEndpoint = GetString(file, "downlink");
            if (string.IsNullOrWhiteSpace(downlinkEndpoint))
                throw new InvalidDataException($"GOG installer part {index} is missing its download link.");

            var resolvedLink = await ResolveDownlinkAsync(downlinkEndpoint, accessToken, ct).ConfigureAwait(false);
            if (resolvedLink == null)
                throw new InvalidDataException($"GOG installer part {index} could not be resolved.");

            var fallbackName = $"installer_part_{index:D2}";
            var fileName = ResolveFileName(resolvedLink.DownloadUrl, fallbackName);
            var size = GetLong(file, "size");

            resolvedFiles.Add(new GogInstallerDownloadFile(
                resolvedLink.DownloadUrl,
                fileName,
                size,
                resolvedLink.ChecksumUrl));
        }

        if (resolvedFiles.Count == 0)
            return null;

        var package = new GogInstallerPackage(gameId, platform, installerName, installerVersion, resolvedFiles)
        {
            Language = GetString(selectedInstaller, "language"),
            GroupId = GetString(selectedInstaller, "id"),
            ProductTitle = GetString(productJson.RootElement, "title"),
            BaseProductId = productJson.RootElement.TryGetProperty("base_product", out var parent) &&
                parent.ValueKind == JsonValueKind.Object ? GetString(parent, "id") : null
        };
        _ = GogInstallerArchive.GetSafeFileNames(package);
        return await ResolvePackageChecksumsAsync(package, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GogInstallPlatform>> GetAvailableInstallerPlatformsAsync(
        string gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            throw new ArgumentException("Game ID is required.", nameof(gameId));

        var accessToken = await _authService.GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new HttpRequestException("GOG authentication is required.", null, HttpStatusCode.Unauthorized);

        var productUri = new Uri(ApiBaseUri, $"products/{Uri.EscapeDataString(gameId)}?expand=downloads");
        using var productRequest = CreateAuthorizedRequest(productUri, accessToken);
        using var productResponse = await _httpClient.SendAsync(productRequest, ct).ConfigureAwait(false);
        var productBody = await productResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!productResponse.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"GOG product request failed ({(int)productResponse.StatusCode} {productResponse.ReasonPhrase}): {ExtractErrorDetail(productBody)}");

        using var productJson = JsonDocument.Parse(productBody);
        return ExtractAvailableInstallerPlatforms(productJson.RootElement);
    }

    public async Task<IReadOnlyList<GogDlcCatalogItem>> GetOwnedDlcCatalogAsync(
        string gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            throw new ArgumentException("Game ID is required.", nameof(gameId));

        var accessToken = await _authService.GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new HttpRequestException("GOG authentication is required.", null, HttpStatusCode.Unauthorized);

        var productUri = new Uri(
            ApiBaseUri,
            $"products/{Uri.EscapeDataString(gameId)}?expand=downloads,expanded_dlcs");
        using var productRequest = CreateAuthorizedRequest(productUri, accessToken);
        using var productResponse = await _httpClient.SendAsync(productRequest, ct).ConfigureAwait(false);
        var productBody = await productResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!productResponse.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"GOG product request failed ({(int)productResponse.StatusCode} {productResponse.ReasonPhrase}): {ExtractErrorDetail(productBody)}");
        }

        using var productJson = JsonDocument.Parse(productBody);
        var product = productJson.RootElement;
        var ownedProductIds = await ReadOwnedProductIdsAsync(accessToken, ct).ConfigureAwait(false);
        var catalog = ParseOwnedDlcCatalog(product, ownedProductIds);
        if (ownedProductIds.Count == 0 ||
            !product.TryGetProperty("dlcs", out var dlcs) || dlcs.ValueKind != JsonValueKind.Object ||
            !dlcs.TryGetProperty("products", out var references) || references.ValueKind != JsonValueKind.Array)
        {
            return catalog;
        }

        var catalogIds = catalog.Select(static item => item.ProductId).ToHashSet(StringComparer.Ordinal);
        foreach (var reference in references.EnumerateArray())
        {
            if (reference.ValueKind != JsonValueKind.Object ||
                GetString(reference, "id") is not { Length: > 0 } productId ||
                !ownedProductIds.Contains(productId) ||
                !productId.All(char.IsAsciiDigit) ||
                !catalogIds.Add(productId))
            {
                continue;
            }

            var details = await GetDlcDetailsAsync(productId, accessToken, ct).ConfigureAwait(false);
            catalog.Add(details ?? new GogDlcCatalogItem(productId, GetDlcTitle(reference, productId), [])
            {
                DetailsUnavailable = true
            });
        }

        return catalog;
    }

    private async Task<GogDlcCatalogItem?> GetDlcDetailsAsync(
        string productId,
        string accessToken,
        CancellationToken ct)
    {
        var uri = new Uri(ApiBaseUri, $"products/{productId}?expand=downloads");
        using var request = CreateAuthorizedRequest(uri, accessToken);
        try
        {
            using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            var product = json.RootElement;
            return product.ValueKind == JsonValueKind.Object &&
                   string.Equals(GetString(product, "id"), productId, StringComparison.Ordinal)
                ? CreateDlcCatalogItem(product, productId)
                : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   ex is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // A missing DLC detail must not hide the rest of the catalog.
            return null;
        }
    }

    public async Task<GogUninstallResult> UninstallGogGameAsync(
        MediaItem item,
        CancellationToken ct = default,
        bool deletePrefix = true,
        Func<string, bool, Task<bool>>? preserveReferencedPath = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        var storedInstallPath = item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath);
        if (!GogInstallPathHelper.TryResolveStoredPath(storedInstallPath, out var installPath))
            throw new InvalidOperationException($"Cannot uninstall: the saved game folder is missing or invalid: '{storedInstallPath}'.");

        var storedPrefix = item.PrefixPath;
        var mutationBegan = false;
        StoreDirectoryDeletionHelper.DirectoryIdentity? prefix = null;
        try
        {
            await Task.Run(async () =>
            {
                StoreDirectoryDeletionHelper.DirectoryIdentity install;
                try { install = StoreMutationSafety.CaptureInstallDirectory(installPath, removeRoot: true); }
                catch (IOException ex) when (ex is not DirectoryNotFoundException)
                {
                    throw new InvalidOperationException(ex.Message, ex);
                }
                prefix = StoreMutationSafety.FindOwnedPrefix(item, install.Path, deletePrefix && preserveReferencedPath != null);
                if (StoreInstallPathSafety.IsDangerousInstallPath(install.Path) ||
                    !GogInstallDirectorySafety.HasOwnershipMarker(install.Path, item))
                    throw new InvalidOperationException($"The GOG installation is no longer owned by this item: '{install.Path}'.");

                if (!string.IsNullOrWhiteSpace(storedPrefix) && StoreMutationSafety.Contains(install.Path,
                        PrefixPathHelper.ResolveAbsolutePrefixPath(storedPrefix, AppPaths.LibraryRoot)))
                    throw new IOException($"The installation contains the configured Wine/Proton prefix: '{install.Path}'.");

                if (preserveReferencedPath != null && await preserveReferencedPath(install.Path, false).ConfigureAwait(false))
                    throw new InvalidOperationException($"The game folder is also used by another library item: '{install.Path}'.");

                ct.ThrowIfCancellationRequested();
                install.Verify();
                StoreDirectoryDeletionHelper.RequireNoMountedEntries(install.Path, includeRoot: true);
                if (storedInstallPath != item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) ||
                    storedPrefix != item.PrefixPath || !GogInstallDirectorySafety.HasOwnershipMarker(install.Path, item))
                    throw new IOException($"The GOG installation configuration changed: '{install.Path}'.");

                GogInstallDirectorySafety.WriteMarker(install.Path, item, incomplete: true, expected: install);
                mutationBegan = true;
                DeleteOwnedGameDirectory(install, item, ct);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (mutationBegan && ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return new(false, !string.IsNullOrWhiteSpace(storedPrefix), ex is OperationCanceledException, ex.Message);
        }

        // The game removal is confirmed. Optional prefix cleanup cannot undo this state change.
        var fieldsToRemove = new[]
        {
            CustomFieldKeyHelper.StoreInstallPath,
            CustomFieldKeyHelper.StoreInstallPlatform,
            CustomFieldKeyHelper.StoreInstallRunnerVersionId,
            CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference,
            CustomFieldKeyHelper.StoreUpdateAvailable,
            CustomFieldKeyHelper.StoreDlcUpdateAvailable,
            CustomFieldKeyHelper.StoreInstalledVersion,
            CustomFieldKeyHelper.StoreInstalledInstallerSignature,
            CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage,
            CustomFieldKeyHelper.StoreUpdateLastStatus,
            CustomFieldKeyHelper.StoreUpdateLastCheckedUtc,
            CustomFieldKeyHelper.StoreUpdateRetryAfterUtc
        };

        // Reassign the dictionary to trigger INotifyPropertyChanged.
        // In-place modifications (Remove) do not notify the UI, causing stale metadata display.
        item.CustomFields = item.CustomFields
            .Where(kv => !fieldsToRemove.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        item.GogDlcInstallations = null;

        GogLaunchConfigurationHelper.ClearAfterUninstall(item);

        var prefixPreserved = !string.IsNullOrWhiteSpace(storedPrefix);
        if (prefix is not { } target)
            return new(true, prefixPreserved);
        try
        {
            var removedPrefix = await Task.Run(async () =>
            {
                ct.ThrowIfCancellationRequested();
                if (preserveReferencedPath != null && await preserveReferencedPath(target.Path, true).ConfigureAwait(false))
                    return false;
                ct.ThrowIfCancellationRequested();
                if (storedPrefix != item.PrefixPath || StoreMutationSafety.FindOwnedPrefix(item, installPath, true) != target)
                    return false;
                StoreDirectoryDeletionHelper.DeleteDirectoryTree(target, ct);
                return true;
            }).ConfigureAwait(false);
            if (removedPrefix)
                item.PrefixPath = null;
            return new(true, !removedPrefix);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new(true, true, ex is OperationCanceledException, ex.Message);
        }
    }

    private static void DeleteOwnedGameDirectory(StoreDirectoryDeletionHelper.DirectoryIdentity install, MediaItem item,
        CancellationToken ct)
    {
        var marker = Path.Combine(install.Path, GogInstallDirectorySafety.MarkerFileName);
        foreach (var child in Directory.EnumerateFileSystemEntries(install.Path))
        {
            ct.ThrowIfCancellationRequested();
            if (!FileSystemPathIdentity.Equals(child, marker))
            {
                install.Verify();
                StoreDirectoryDeletionHelper.DeleteDirectoryEntryWithoutFollowingLinks(child, install.Entry, ct);
            }
        }

        ct.ThrowIfCancellationRequested();
        install.Verify();
        if (!GogInstallDirectorySafety.HasOwnershipMarker(install.Path, item) ||
            Directory.EnumerateFileSystemEntries(install.Path).Any(path => !FileSystemPathIdentity.Equals(path, marker)))
            throw new IOException($"The GOG game directory changed during removal: '{install.Path}'.");

        LinuxFileSystemHelper.Unlink(marker);
        try
        {
            install.Verify();
            Directory.Delete(install.Path, recursive: false);
        }
        catch (Exception deletionFailure) when (deletionFailure is IOException or UnauthorizedAccessException)
        {
            try
            {
                GogInstallDirectorySafety.WriteMarker(install.Path, item, incomplete: true, expected: install);
            }
            catch (Exception restoreFailure) when (restoreFailure is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Could not remove '{install.Path}' or restore its ownership marker. " +
                    $"{deletionFailure.Message} {restoreFailure.Message}", deletionFailure);
            }
            throw;
        }
    }

    public Task<GogDownloadedInstallerPackage> DownloadInstallerPackageAsync(
        GogInstallerPackage package,
        string stagingDirectory,
        IProgress<GogInstallerDownloadProgress>? progress = null,
        CancellationToken ct = default) =>
        DownloadInstallerPackageAsync(package, stagingDirectory, progress, null, null, ct);

    internal async Task<GogDownloadedInstallerPackage> DownloadInstallerPackageAsync(
        GogInstallerPackage package,
        string stagingDirectory,
        IProgress<GogInstallerDownloadProgress>? progress,
        DownloadRateLimiter? rateLimiter,
        string? cachedPackageDirectory,
        CancellationToken ct,
        string? archiveDirectory = null,
        bool requireCachedPayload = false,
        string? legacyArchiveDirectory = null,
        string? preparedPayloadRevision = null,
        string? legacyStagingDirectory = null,
        GogArchiveVolume? archiveVolume = null, GogArchiveDestination? registeredArchive = null,
        string? legacyGameDirectory = null, bool protectArchiveStaging = false)
    {
        ArgumentNullException.ThrowIfNull(package);
        package = await ResolvePackageChecksumsAsync(package, ct).ConfigureAwait(false);
        await _transfer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var providerIdentified = GogInstallerFingerprint.HasProviderIdentity(package);
            if (requireCachedPayload && preparedPayloadRevision != null && providerIdentified &&
                preparedPayloadRevision != GogInstallerArchive.GetRevision(package))
                throw new GogInstallerPayloadUnavailableException();

            var protectedStaging = GogInstallerPayload.HasArchiveRetry(stagingDirectory);
            if (protectedStaging && !providerIdentified)
            {
                var retained = GogInstallerPayload.ReadArchiveRetryRevision(stagingDirectory);
                if (retained == null && GogInstallerPayload.HasReservedArchiveRetry(stagingDirectory))
                    retained = await GogInstallerPayload.ReadStagedReceiptRevisionAsync(package, stagingDirectory, ct).ConfigureAwait(false);
                if (retained != null)
                {
                    if (preparedPayloadRevision != null && preparedPayloadRevision != retained ||
                        await GogInstallerPayload.VerifyAsync(package, stagingDirectory, retained, ct).ConfigureAwait(false) is not { } payload)
                        throw new GogArchivePublicationDeferred(DownloadReason.GogArchiveStagingProtected);
                    return RememberVerified(await PrepareLocalPayloadAsync(package, stagingDirectory, stagingDirectory, payload, ct)
                        .ConfigureAwait(false));
                }
                // A restart can leave all final names visible before its local receipt
                // survived. A reservation alone cannot authorize replacing that snapshot.
                if (!GogInstallerPayload.HasReservedArchiveRetry(stagingDirectory) ||
                    GogInstallerPayload.HasAllStagedParts(package, stagingDirectory))
                    throw new GogArchivePublicationDeferred(DownloadReason.GogArchiveStagingProtected);
            }
            if (protectArchiveStaging && !protectedStaging)
                GogInstallerPayload.ReserveArchiveRetry(stagingDirectory);

            using var archiveUse = GogArchiveManifestStore.HoldArchiveInstallerUse(registeredArchive?.Volume ?? archiveVolume);
            var cache = await FindArchivedPackageAsync(package, archiveDirectory, legacyArchiveDirectory, ct,
                preparedPayloadRevision, archiveVolume, registeredArchive).ConfigureAwait(false);
            if (cache == null && legacyGameDirectory != null && legacyGameDirectory != archiveDirectory)
                cache = await FindArchivedPackageAsync(package, legacyGameDirectory, null, ct,
                    preparedPayloadRevision, archiveVolume).ConfigureAwait(false);
            if (cache == null)
                archiveUse?.Dispose();
            if (!providerIdentified && preparedPayloadRevision != null)
            {
                foreach (var candidate in new[] { stagingDirectory, cache, cachedPackageDirectory }.OfType<string>().Distinct())
                {
                    if (await GogInstallerPayload.VerifyAsync(package, candidate, preparedPayloadRevision, ct).ConfigureAwait(false) is not { } receipt)
                        continue;
                    if (candidate == cache)
                        archiveVolume?.VerifyPath(candidate);
                    return RememberVerified(await PrepareLocalPayloadAsync(package, candidate, stagingDirectory, receipt, ct)
                        .ConfigureAwait(false));
                }
            }

            if (!providerIdentified && requireCachedPayload)
                throw new GogInstallerPayloadUnavailableException();

            var candidates = new[] { cache, cachedPackageDirectory, legacyStagingDirectory }
                .OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            return RememberVerified(await DownloadInstallerPackageCoreAsync(package, stagingDirectory, progress,
                rateLimiter, candidates, requireCachedPayload, ct).ConfigureAwait(false));

            GogDownloadedInstallerPackage RememberVerified(GogDownloadedInstallerPackage downloaded)
            {
                if (protectArchiveStaging || protectedStaging)
                    GogInstallerPayload.RememberArchiveRetry(stagingDirectory,
                        downloaded.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package));
                return downloaded;
            }
        }
        catch (Exception ex) when (requireCachedPayload &&
                                   (ex is UnauthorizedAccessException ||
                                    ex is IOException and not (GogInstallerPayloadUnavailableException or GogInsufficientDiskSpaceException or GogArchiveVolumeException)))
        {
            ct.ThrowIfCancellationRequested();
            throw new GogInstallerPayloadUnavailableException(ex);
        }
        finally
        {
            _transfer.Release();
        }
    }

    internal async Task<string> ArchivePackageAsync(GogInstallerPackage package, string archiveDirectory,
        GogDownloadedInstallerPackage downloaded, CancellationToken ct, bool releaseQueueStaging = false,
        GogArchiveVolume? archiveVolume = null, GogArchiveDestination? registeredArchive = null,
        GogArchiveDownload? order = null, Func<bool>? accountCurrent = null, Action<GogArchivePackageReceipt>? publishedReceipt = null,
        string? installedRevision = null, GogArchiveInstallAuthorization? installAuthorization = null, Guid? preparedOperation = null)
    {
        await _transfer.WaitAsync(ct).ConfigureAwait(false);
        string directory;
        try
        {
            directory = registeredArchive == null
                ? await GogInstallerArchive.PublishAsync(archiveDirectory, package, downloaded, ct, archiveVolume,
                    ArchivePublicationCheckpoint).ConfigureAwait(false)
                : await new GogArchiveManifestStore().PublishDownloadAsync(registeredArchive, package, downloaded, order, accountCurrent, ct,
                    publishedReceipt, installedRevision, installAuthorization, preparedOperation)
                    .ConfigureAwait(false);
            if (releaseQueueStaging && downloaded.StagingDirectory == GogInstallerArchive.GetStagingDirectory(package))
                ReleasePublishedStaging(package, downloaded, downloaded.LocalPayload?.Revision ?? GogInstallerArchive.GetRevision(package));
        }
        finally
        {
            _transfer.Release();
        }
        if (registeredArchive != null)
            ArchivePublished?.Invoke();
        return directory;
    }

    internal async Task ReleaseConfirmedQueuedArchiveAsync(GogInstallerPackage package, string payloadRevision)
    {
        await _transfer.WaitAsync().ConfigureAwait(false);
        try
        {
            var staging = GogInstallerArchive.GetStagingDirectory(package);
            if (GogInstallerPayload.ReadArchiveRetryRevision(staging) != payloadRevision)
                return;
            var files = GogInstallerArchive.GetSafeFileNames(package).Select(name => Path.Combine(staging, name)).ToArray();
            ReleasePublishedStaging(package, new(staging, files[0], files), payloadRevision);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A successful archive may still leave its retry staging behind.
        }
        finally
        {
            _transfer.Release();
        }
    }

    private void ReleasePublishedStaging(GogInstallerPackage package, GogDownloadedInstallerPackage downloaded, string payloadRevision)
    {
        ArchivePublicationCheckpoint?.Invoke(GogArchivePublicationStep.ReleasingStaging, downloaded.StagingDirectory);
        try
        {
            GogInstallerPayload.ClearArchiveRetry(downloaded.StagingDirectory, payloadRevision);
            GogInstallerArchive.DeleteArchivedQueuedFilesBestEffort(package, downloaded,
                removePayloadReceipt: payloadRevision != GogInstallerArchive.GetRevision(package));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Missing or unreadable staging metadata never authorizes removal.
        }
    }

    internal event Action? ArchivePublished;

    internal async Task<DownloadOutcome> UseQueuedStagingAsync(GogInstallerPackage package,
        Func<Task<DownloadOutcome>> transfer)
    {
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        lock (_queuedStagingGate)
            _activeQueuedStaging.Add(staging, false);

        var ready = false;
        try
        {
            var outcome = await transfer().ConfigureAwait(false);
            ready = outcome.State is DownloadState.Completed or DownloadState.InstallationPending && outcome.PayloadReady;
            return outcome;
        }
        finally
        {
            bool cleanupRequested;
            lock (_queuedStagingGate)
                _activeQueuedStaging.Remove(staging, out cleanupRequested);
            // Incomplete transfers and failed archive writes keep their files for retry.
            if (cleanupRequested && ready)
                await DeleteInstalledQueuedStagingAsync(package).ConfigureAwait(false);
        }
    }

    internal async Task<GogStagingCleanup> DeleteInstalledQueuedStagingAsync(GogInstallerPackage package)
    {
        var staging = GogInstallerArchive.GetStagingDirectory(package);
        lock (_queuedStagingGate)
        {
            if (DeferQueuedStagingCleanup(staging))
                return new(staging, GogStagingCleanupStatus.Deferred);
        }

        // A manual installation can also be reading the queue staging under this semaphore.
        await _transfer.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_queuedStagingGate)
            {
                return DeferQueuedStagingCleanup(staging)
                    ? new(staging, GogStagingCleanupStatus.Deferred)
                    : GogInstallerArchive.DeleteQueuedStagingBestEffort(package);
            }
        }
        finally
        {
            _transfer.Release();
        }
    }

    private bool DeferQueuedStagingCleanup(string staging)
    {
        if (!_activeQueuedStaging.ContainsKey(staging))
            return false;
        _activeQueuedStaging[staging] = true;
        return true;
    }

    private async Task<GogDownloadedInstallerPackage> DownloadInstallerPackageCoreAsync(
        GogInstallerPackage package,
        string stagingDirectory,
        IProgress<GogInstallerDownloadProgress>? progress,
        DownloadRateLimiter? rateLimiter,
        IReadOnlyList<string> cachedPackageDirectories,
        bool requireCachedPayload,
        CancellationToken ct)
    {
        if (package == null)
            throw new ArgumentNullException(nameof(package));

        if (string.IsNullOrWhiteSpace(stagingDirectory))
            throw new ArgumentException("Staging directory is required.", nameof(stagingDirectory));

        GogInstallerArchive.EnsureSafeDirectory(stagingDirectory);
        var fileNames = GogInstallerArchive.GetSafeFileNames(package);
        Directory.CreateDirectory(stagingDirectory);

        var downloadedFiles = new List<string>(package.Files.Count);
        var perFileDownloaded = new long[package.Files.Count];
        var fileSizes = package.Files.Select(file => file.ExpectedSize).ToArray();
        var transferredBytes = 0L;

        for (var index = 0; index < package.Files.Count; index++)
        {
            ct.ThrowIfCancellationRequested();

            var file = package.Files[index];
            var safeName = fileNames[index];
            var targetPath = Path.Combine(stagingDirectory, safeName);
            await DownloadFileWithResumeAsync(
                file,
                targetPath,
                (bytesDownloaded, expectedSize) =>
                {
                    fileSizes[index] = expectedSize;
                    perFileDownloaded[index] = Math.Max(0, bytesDownloaded);
                    var overallDownloadedBytes = perFileDownloaded.Sum();

                    progress?.Report(new GogInstallerDownloadProgress(
                        safeName,
                        index + 1,
                        package.Files.Count,
                        perFileDownloaded[index],
                        expectedSize,
                        overallDownloadedBytes,
                        fileSizes.All(size => size.HasValue)
                            ? fileSizes.Aggregate(0L, (total, size) => StoreDiskSpaceHelper.SaturatingAdd(total, size!.Value))
                            : null)
                    {
                        NetworkBytesOverall = transferredBytes
                    });
                },
                bytes => transferredBytes = StoreDiskSpaceHelper.SaturatingAdd(transferredBytes, bytes),
                rateLimiter,
                cachedPackageDirectories.Select(directory => Path.Combine(directory, safeName)),
                requireCachedPayload,
                ct).ConfigureAwait(false);
            downloadedFiles.Add(targetPath);
        }

        var entryFile = SelectPrimaryInstallerFile(downloadedFiles, package.Platform);
        var result = new GogDownloadedInstallerPackage(stagingDirectory, entryFile, downloadedFiles);
        if (!GogInstallerFingerprint.HasProviderIdentity(package))
        {
            var receipt = await GogInstallerPayload.CaptureAsync(package, stagingDirectory, ct).ConfigureAwait(false);
            receipt.Write(stagingDirectory);
            result = result with { LocalPayload = receipt };
        }
        return result;
    }

    private static async Task<GogDownloadedInstallerPackage> PrepareLocalPayloadAsync(GogInstallerPackage package,
        string source, string destination, GogInstallerPayload receipt, CancellationToken ct)
    {
        GogInstallerArchive.EnsureSafeDirectory(destination);
        var files = receipt.Files.Select(file => Path.Combine(destination, file.Name)).ToArray();
        if (!FileSystemPathIdentity.Equals(source, destination))
        {
            Directory.CreateDirectory(destination);
            foreach (var file in receipt.Files)
            {
                var target = Path.Combine(destination, file.Name);
                if (await GogInstallerPayload.MatchesFileAsync(target, file, ct).ConfigureAwait(false))
                    continue;
                GogInstallSpaceService.EnsureDownloadCanFit(target, file.Size);
                await GogInstallerArchive.CopyFileAsync(Path.Combine(source, file.Name), target, ct,
                    allowReplace: true, verify: path => GogInstallerPayload.MatchesFileAsync(path, file, ct))
                    .ConfigureAwait(false);
            }
            receipt.Write(destination);
        }
        return new GogDownloadedInstallerPackage(destination, SelectPrimaryInstallerFile(files, package.Platform), files)
        {
            LocalPayload = receipt
        };
    }

    public async Task<IReadOnlyList<GogPlayTaskInfo>> GetGameDetailsPlayTasksAsync(
        string gameId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(gameId))
            throw new ArgumentException("Game ID is required.", nameof(gameId));

        var accessToken = await _authService.GetValidAccessTokenAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(accessToken))
            throw new HttpRequestException("GOG authentication is required.", null, HttpStatusCode.Unauthorized);

        var gameDetailsUri = new Uri(EmbedBaseUri, $"account/gameDetails/{Uri.EscapeDataString(gameId)}.json");
        using var request = CreateAuthorizedRequest(gameDetailsUri, accessToken);
        using var response = await _httpClient.SendAsync(request, ct).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
            return Array.Empty<GogPlayTaskInfo>();

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return Array.Empty<GogPlayTaskInfo>();

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        if (!root.TryGetProperty("playTasks", out var playTasks) || playTasks.ValueKind != JsonValueKind.Array)
            return Array.Empty<GogPlayTaskInfo>();

        return GogPlayTaskParser.Parse(playTasks);
    }

    private async Task<GogResolvedDownloadLink?> ResolveDownlinkAsync(
        string downlinkEndpoint,
        string accessToken,
        CancellationToken ct)
    {
        var downlinkUri = RequireArchiveDownlinkUri(downlinkEndpoint);
        using var request = CreateAuthorizedRequest(downlinkUri, accessToken);
        using var response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        GogArchiveRateLimit.ThrowIfLimited(response);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden &&
            response.RequestMessage?.RequestUri is { } finalUri &&
            !string.Equals(finalUri.IdnHost, ApiBaseUri.IdnHost, StringComparison.OrdinalIgnoreCase))
            throw new GogInstallerLinkRejectedException();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("GOG installer link resolution failed.", null, response.StatusCode);

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var looksLikeJson = mediaType.IndexOf("json", StringComparison.OrdinalIgnoreCase) >= 0;

        if (!looksLikeJson)
        {
            var redirectedUrl = response.RequestMessage?.RequestUri?.ToString();
            return string.IsNullOrWhiteSpace(redirectedUrl)
                ? null
                : new GogResolvedDownloadLink(redirectedUrl, null);
        }

        var payload = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        return ParseResolvedDownlink(payload);
    }

    internal static GogResolvedDownloadLink? ParseResolvedDownlink(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
            return null;

        using var json = JsonDocument.Parse(payload);
        var root = json.RootElement;

        if (TryGetString(root, out var direct))
            return new GogResolvedDownloadLink(direct, null);

        if (root.ValueKind == JsonValueKind.Object)
        {
            var checksumUrl = root.TryGetProperty("checksum", out var checksum) &&
                              TryGetString(checksum, out var parsedChecksumUrl)
                ? parsedChecksumUrl
                : null;

            if (root.TryGetProperty("downlink", out var downlink) &&
                TryGetString(downlink, out var downlinkUrl))
            {
                return new GogResolvedDownloadLink(downlinkUrl, checksumUrl);
            }

            if (root.TryGetProperty("url", out var url) && TryGetString(url, out var directUrl))
                return new GogResolvedDownloadLink(directUrl, checksumUrl);

            if (root.TryGetProperty("urls", out var urls))
            {
                if (urls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var candidate in urls.EnumerateArray())
                    {
                        if (TryGetString(candidate, out var candidateUrl))
                            return new GogResolvedDownloadLink(candidateUrl, checksumUrl);

                        if (candidate.ValueKind == JsonValueKind.Object &&
                            candidate.TryGetProperty("url", out var nestedUrl) &&
                            TryGetString(nestedUrl, out candidateUrl))
                        {
                            return new GogResolvedDownloadLink(candidateUrl, checksumUrl);
                        }
                    }
                }
                else if (TryGetString(urls, out var urlsValue))
                {
                    return new GogResolvedDownloadLink(urlsValue, checksumUrl);
                }
            }
        }

        return null;
    }

    private async Task DownloadFileWithResumeAsync(
        GogInstallerDownloadFile file,
        string targetPath,
        Action<long, long?> reportProgress,
        Action<int> countNetworkBytes,
        DownloadRateLimiter? rateLimiter,
        IEnumerable<string> cachedFiles,
        bool requireCachedPayload,
        CancellationToken ct)
    {
        var original = GogInstallerArchive.EnsureSafeFile(targetPath);
        var partPath = targetPath + ".part";
        var identityPath = partPath + ".identity";
        var part = GogInstallerArchive.EnsureSafeFile(partPath);
        var savedIdentity = ReadResumeIdentity(identityPath);
        var expectedSize = file.ExpectedSize;
        var expectedMd5 = file.Checksum?.Md5;
        EnsureInstallerFileSizeAllowed(expectedSize, file.FileName);

        if (expectedMd5 != null && await IsDownloadedFileValidAsync(targetPath, expectedSize, expectedMd5, ct).ConfigureAwait(false))
        {
            var length = new FileInfo(targetPath).Length;
            reportProgress(length, length);
            return;
        }

        if (expectedMd5 != null)
        {
            foreach (var cachedFile in cachedFiles)
            {
                if (!await IsDownloadedFileValidAsync(cachedFile, expectedSize, expectedMd5, ct).ConfigureAwait(false))
                    continue;

                var length = new FileInfo(cachedFile).Length;
                GogInstallSpaceService.EnsureDownloadCanFit(targetPath, length);
                await GogInstallerArchive.CopyFileAsync(cachedFile, targetPath, ct, allowReplace: true,
                    verify: path => IsDownloadedFileValidAsync(path, expectedSize, expectedMd5, ct)).ConfigureAwait(false);
                reportProgress(length, length);
                return;
            }
        }

        if (requireCachedPayload)
            throw new GogInstallerPayloadUnavailableException();

        long offset = 0;
        using var partHash = expectedMd5 == null ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var requestUri = new Uri(file.Url, UriKind.Absolute);
        var requestKey = GetResourceKey(requestUri);
        if (part != null)
        {
            using (var input = LinuxFileSystemHelper.OpenRegularFile(partPath, FileMode.Open, FileAccess.Read, part))
                offset = input.Length;
            if (expectedMd5 != null && await IsDownloadedFileValidAsync(partPath, expectedSize, expectedMd5, ct).ConfigureAwait(false))
            {
                Publish(part.Value);
                reportProgress(offset, offset);
                return;
            }

            var boundToResource = savedIdentity is { Version: 1 } && savedIdentity.RequestKey == requestKey &&
                                  savedIdentity.PartEntry == part && savedIdentity.PartLength == offset &&
                                  IsStrongETag(savedIdentity.ETag) &&
                                  (savedIdentity.TotalSize == null || offset < savedIdentity.TotalSize) &&
                                  (partHash == null || await VerifyResumePrefixAsync(partPath, part.Value,
                                      partHash, savedIdentity.PartSha256, ct).ConfigureAwait(false));
            if ((expectedSize.HasValue && offset >= expectedSize.Value) || (expectedMd5 == null && !boundToResource))
                offset = 0;
        }

        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.AcceptEncoding.ParseAdd("identity");
            if (offset > 0)
            {
                request.Headers.Range = new RangeHeaderValue(offset, null);
                if (expectedMd5 == null)
                    request.Headers.IfRange = new RangeConditionHeaderValue(EntityTagHeaderValue.Parse(savedIdentity!.ETag));
            }

            using var response = await SendInstallerRequestAsync(request, ct).ConfigureAwait(false);
            GogArchiveRateLimit.ThrowIfLimited(response);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw new GogInstallerLinkRejectedException();
            if (offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && attempt == 0)
            {
                ResetResume();
                continue;
            }

            response.EnsureSuccessStatusCode();
            var responseKey = GetResourceKey(response.RequestMessage?.RequestUri ?? requestUri);
            var validator = response.Headers.ETag;
            var decision = ClassifyInstallerResponse(
                response.StatusCode, response.Content.Headers, offset, expectedSize, expectedMd5 != null,
                (responseKey, validator),
                savedIdentity is { } saved ? (saved.ResponseKey, saved.ETag, saved.TotalSize) : null);

            if (decision.Kind == InstallerResponseKind.Rejected)
            {
                if (attempt != 0)
                    throw new InvalidDataException("GOG returned an inconsistent installer response.");
                ResetResume();
                continue;
            }

            var append = decision.Kind == InstallerResponseKind.Append;
            if (!append)
                ResetResume();
            var start = offset;
            var responseLength = decision.ResponseLength;
            var requiredLength = decision.RequiredLength;
            var maximum = requiredLength ?? _maxInstallerFileDownloadBytes;
            EnsureInstallerFileSizeAllowed(maximum, file.FileName);
            EnsureResponseFitsDownloadLimit(start, responseLength, maximum, file.FileName);
            var planned = requiredLength.HasValue ? requiredLength.Value - start : (long?)null;
            const long spaceRecheckInterval = 8 * 1024 * 1024;
            GogInstallSpaceService.EnsureDownloadCanFit(targetPath, planned ?? spaceRecheckInterval);
            var bytesUntilSpaceCheck = spaceRecheckInterval;

            long written = start;
            LinuxFileSystemHelper.EntryIdentity? writtenPart = null;
            try
            {
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var destination = LinuxFileSystemHelper.OpenRegularFile(partPath,
                    append ? FileMode.Open : FileMode.CreateNew, FileAccess.Write, append ? part : null, out var opened);
                writtenPart = opened;
                if (GogInstallerArchive.EnsureSafeFile(partPath) != opened || destination.Length != start)
                    throw new IOException("The installer part changed before resuming.");
                destination.Position = start;

                reportProgress(written, requiredLength);
                var buffer = new byte[128 * 1024];
                while (true)
                {
                    var remaining = maximum - written;
                    var count = remaining >= buffer.Length ? buffer.Length : checked((int)remaining + 1);
                    var read = await ReadNetworkAsync(source, buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    if (read == 0)
                        break;
                    if (read > remaining)
                        throw CreateInstallerDownloadLimitException(file.FileName, maximum);

                    if (planned == null)
                    {
                        bytesUntilSpaceCheck -= read;
                        if (bytesUntilSpaceCheck <= 0)
                        {
                            GogInstallSpaceService.EnsureDownloadCanFit(targetPath, spaceRecheckInterval);
                            bytesUntilSpaceCheck = spaceRecheckInterval;
                        }
                    }
                    if (rateLimiter != null)
                        await rateLimiter.WaitAsync(read, ct).ConfigureAwait(false);
                    await destination.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    partHash?.AppendData(buffer, 0, read);
                    written += read;
                    countNetworkBytes(read);
                    reportProgress(written, requiredLength);
                }
                destination.Flush(flushToDisk: true);
            }
            catch (GogInstallerDownloadLimitExceededException)
            {
                if (append && attempt == 0)
                {
                    part = writtenPart;
                    ResetResume();
                    continue;
                }

                DeletePart();
                throw;
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or GogInstallerInactivityException)
            {
                if (partHash != null && written > start && writtenPart is { } entry &&
                    validator is { IsWeak: false } && IsStrongETag(validator.Tag))
                {
                    try
                    {
                        if (GogInstallerArchive.EnsureSafeFile(partPath) == entry && new FileInfo(partPath).Length == written)
                            GogInstallerArchive.WriteMetadata(identityPath, new ResumeIdentity(1, requestKey, responseKey,
                                validator.Tag, requiredLength, entry, written, Convert.ToHexString(partHash.GetCurrentHash())));
                    }
                    catch (Exception metadataError) when (metadataError is IOException or UnauthorizedAccessException)
                    {
                        // A failed checkpoint leaves the part untrusted. Keep the original transfer error.
                    }
                }
                throw;
            }

            if ((!responseLength.HasValue || written - start == responseLength) &&
                await IsDownloadedFileValidAsync(partPath, requiredLength, expectedMd5, ct).ConfigureAwait(false))
            {
                Publish(writtenPart!.Value);
                reportProgress(written, written);
                return;
            }

            part = writtenPart;
            ResetResume();
            if (attempt != 0)
                throw new InvalidOperationException($"Downloaded installer file '{file.FileName}' failed its integrity check.");

            void DeletePart()
            {
                if (writtenPart != null && GogInstallerArchive.EnsureSafeFile(partPath) == writtenPart)
                    LinuxFileSystemHelper.Unlink(partPath);
                GogInstallerArchive.DeleteRegularFile(identityPath);
            }
        }

        void ResetResume()
        {
            GogInstallerArchive.DeleteRegularFile(identityPath);
            if (part != null)
            {
                if (GogInstallerArchive.EnsureSafeFile(partPath) != part)
                    throw new IOException("The installer part changed.");
                LinuxFileSystemHelper.Unlink(partPath);
            }
            part = null;
            savedIdentity = null;
            offset = 0;
            _ = partHash?.GetHashAndReset();
        }

        void Publish(LinuxFileSystemHelper.EntryIdentity expectedPart)
        {
            ct.ThrowIfCancellationRequested();
            if (GogInstallerArchive.EnsureSafeFile(partPath) != expectedPart ||
                GogInstallerArchive.EnsureSafeFile(targetPath) != original)
                throw new IOException("The installer part or destination changed before publication.");
            File.Move(partPath, targetPath, overwrite: true);
            GogInstallerArchive.DeleteRegularFile(identityPath);
        }
    }

    private enum InstallerResponseKind { Rejected, Full, Append }

    private readonly record struct InstallerResponseDecision(
        InstallerResponseKind Kind, long? ResponseLength, long? RequiredLength);

    private static InstallerResponseDecision ClassifyInstallerResponse(
        HttpStatusCode status,
        HttpContentHeaders headers,
        long offset,
        long? expectedSize,
        bool hasProviderMd5,
        (string Key, EntityTagHeaderValue? Validator) responseIdentity,
        (string Key, string ETag, long? TotalSize)? savedResponse)
    {
        if (!headers.ContentEncoding.All(encoding =>
                string.Equals(encoding, "identity", StringComparison.OrdinalIgnoreCase)))
            return default;

        var responseLength = headers.ContentLength;
        var range = headers.ContentRange;
        if (status == HttpStatusCode.OK && range == null &&
            (!expectedSize.HasValue || !responseLength.HasValue || responseLength == expectedSize))
            return new(InstallerResponseKind.Full, responseLength, responseLength ?? expectedSize);

        if (status != HttpStatusCode.PartialContent || offset <= 0 ||
            !IsCompleteRange(range, offset, expectedSize, responseLength))
            return default;

        var total = range?.Length;
        if (!hasProviderMd5 &&
            (savedResponse is not { } saved || saved.Key != responseIdentity.Key ||
             responseIdentity.Validator is not { IsWeak: false } validator || validator.Tag != saved.ETag ||
             (saved.TotalSize.HasValue && total != saved.TotalSize)))
            return default;

        return new(InstallerResponseKind.Append, responseLength, total);
    }

    private static bool IsCompleteRange(ContentRangeHeaderValue? range, long offset, long? expected, long? length) =>
        range is { From: long start, To: long end, Length: long total } &&
        string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
        start == offset && start >= 0 && start <= end && total > 0 && end == total - 1 &&
        (!expected.HasValue || expected == total) && (!length.HasValue || length == total - start);

    private static bool IsStrongETag(string? value) =>
        EntityTagHeaderValue.TryParse(value, out var tag) && !tag.IsWeak && tag.Tag != "*";

    private sealed record ResumeIdentity(int Version, string RequestKey, string ResponseKey, string ETag, long? TotalSize,
        LinuxFileSystemHelper.EntryIdentity PartEntry, long PartLength, string PartSha256);

    private static async Task<bool> VerifyResumePrefixAsync(string path, LinuxFileSystemHelper.EntryIdentity entry,
        IncrementalHash hash, string expected, CancellationToken ct)
    {
        await using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer, 0, read);
        return Convert.ToHexString(hash.GetCurrentHash()) == expected;
    }

    // Hash the exact request and final resource separately. The short-lived URL is never written to disk.
    private static string GetResourceKey(Uri uri) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri)));

    private static ResumeIdentity? ReadResumeIdentity(string path)
    {
        if (GogInstallerArchive.EnsureSafeFile(path) is not { } entry)
            return null;
        using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (stream.Length is > 4096 or 0)
            return null;
        try { return JsonSerializer.Deserialize<ResumeIdentity>(stream); }
        catch (JsonException) { return null; }
    }

    private async Task<HttpResponseMessage> SendInstallerRequestAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(_bodyInactivityLimit);
        try
        {
            return await _downloadHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, waiting.Token)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException("The GOG installer server could not be reached.", null, ex.StatusCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GogInstallerInactivityException();
        }
    }

    private async ValueTask<int> ReadNetworkAsync(Stream source, Memory<byte> buffer, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(_bodyInactivityLimit);
        try { return await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && idle.IsCancellationRequested)
        {
            throw new GogInstallerInactivityException();
        }
    }

    private void EnsureInstallerFileSizeAllowed(long? totalSize, string fileName)
    {
        if (totalSize is > 0 && totalSize.Value > _maxInstallerFileDownloadBytes)
        {
            throw CreateInstallerDownloadLimitException(
                fileName,
                _maxInstallerFileDownloadBytes);
        }
    }

    private static void EnsureResponseFitsDownloadLimit(
        long responseStart,
        long? responseLength,
        long maximumTotalBytes,
        string fileName)
    {
        if (responseStart < 0 ||
            responseStart > maximumTotalBytes ||
            responseLength is < 0 ||
            (responseLength.HasValue && responseLength.Value > maximumTotalBytes - responseStart))
        {
            throw CreateInstallerDownloadLimitException(fileName, maximumTotalBytes);
        }
    }

    private static GogInstallerDownloadLimitExceededException CreateInstallerDownloadLimitException(
        string fileName,
        long maximumBytes) =>
        new(
            $"GOG installer file '{fileName}' exceeds the allowed download size of " +
            $"{GogInstallSpaceService.FormatByteSize(maximumBytes)}.");

    private async Task<GogInstallerPackage> ResolvePackageChecksumsAsync(GogInstallerPackage package,
        CancellationToken ct)
    {
        if (!package.Files.Any(file => file.Checksum == null && !string.IsNullOrWhiteSpace(file.ChecksumUrl)))
            return package;

        var files = new List<GogInstallerDownloadFile>(package.Files.Count);
        foreach (var file in package.Files)
        {
            var checksum = file.Checksum;
            if (checksum == null && !string.IsNullOrWhiteSpace(file.ChecksumUrl))
                checksum = await FetchDownloadChecksumAsync(file.ChecksumUrl, ct).ConfigureAwait(false);
            files.Add(file with { Checksum = checksum });
        }
        return package with { Files = files };
    }

    private async Task<GogDownloadChecksum> FetchDownloadChecksumAsync(string checksumUrl, CancellationToken ct)
    {
        if (!Uri.TryCreate(checksumUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            throw ChecksumError(invalid: true);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await SendInstallerRequestAsync(request, ct).ConfigureAwait(false);
            GogArchiveRateLimit.ThrowIfLimited(response);
            if (response.StatusCode != HttpStatusCode.OK)
                throw ChecksumError(invalid: false);

            var xml = await ReadLimitedChecksumMetadataAsync(response.Content, ct).ConfigureAwait(false);
            using var stream = new MemoryStream(xml, writable: false);
            using var reader = XmlReader.Create(stream, CreateChecksumXmlReaderSettings());
            return TryParseDownloadChecksum(reader, out var checksum) ? checksum : throw ChecksumError(invalid: true);
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException)
        {
            throw ChecksumError(invalid: true);
        }
        catch (Exception ex) when (ex is HttpRequestException and not GogArchiveRateLimit or HttpIOException)
        {
            throw ChecksumError(invalid: false);
        }
    }

    private static GogInstallerChecksumException ChecksumError(bool invalid)
    {
        var key = invalid ? "Downloads.Reason.GogChecksumInvalid" : "Downloads.Reason.GogChecksumUnavailable";
        return new GogInstallerChecksumException(Strings.ResourceManager.GetString(key, Strings.Culture) ??
            (invalid ? "GOG returned invalid installer checksum information." :
                "GOG installer checksum information is temporarily unavailable."), invalid);
    }

    internal static bool TryParseDownloadChecksum(string? xml, out GogDownloadChecksum checksum)
    {
        checksum = new GogDownloadChecksum(null, null);
        if (string.IsNullOrWhiteSpace(xml))
            return false;

        try
        {
            using var stringReader = new StringReader(xml);
            using var reader = XmlReader.Create(stringReader, CreateChecksumXmlReaderSettings());
            return TryParseDownloadChecksum(reader, out checksum);
        }
        catch
        {
            return false;
        }
    }

    private async Task<byte[]> ReadLimitedChecksumMetadataAsync(
        HttpContent content,
        CancellationToken ct,
        long? maximumBytes = null)
    {
        var limit = Math.Min(maximumBytes ?? _maxChecksumMetadataBytes, _maxChecksumMetadataBytes);
        var contentLength = content.Headers.ContentLength;
        if (contentLength > limit)
        {
            throw new InvalidDataException("GOG installer checksum metadata is too large.");
        }

        await using var source = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var destination = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var remainingBytes = limit - destination.Length;
            var bytesToRead = remainingBytes >= buffer.Length
                ? buffer.Length
                : checked((int)remainingBytes + 1);
            var bytesRead = await ReadNetworkAsync(source, buffer.AsMemory(0, bytesToRead), ct).ConfigureAwait(false);
            if (bytesRead == 0)
            {
                if (contentLength.HasValue && contentLength != destination.Length)
                    throw new InvalidDataException("GOG installer checksum metadata is incomplete.");
                return destination.ToArray();
            }
            if (bytesRead > remainingBytes)
                throw new InvalidDataException("GOG installer checksum metadata is too large.");

            destination.Write(buffer, 0, bytesRead);
        }
    }

    private static bool TryParseDownloadChecksum(
        XmlReader reader,
        out GogDownloadChecksum checksum)
    {
        checksum = new GogDownloadChecksum(null, null);
        var root = XDocument.Load(reader, LoadOptions.None).Root;
        if (root == null || !root.Name.LocalName.Equals("file", StringComparison.OrdinalIgnoreCase))
            return false;

        if (string.Equals(root.Attribute("available")?.Value, "0", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(root.Attribute("available")?.Value, "false", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        long? totalSize = null;
        if (long.TryParse(
                root.Attribute("total_size")?.Value,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var parsedSize) &&
            parsedSize > 0)
        {
            totalSize = parsedSize;
        }

        var md5 = NormalizeMd5(root.Attribute("md5")?.Value);
        if ((root.Attribute("md5") != null && md5 == null) ||
            (root.Attribute("total_size") != null && totalSize == null) ||
            (totalSize == null && md5 == null))
            return false;

        checksum = new GogDownloadChecksum(totalSize, md5);
        return true;
    }

    private static XmlReaderSettings CreateChecksumXmlReaderSettings() =>
        new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxChecksumMetadataBytes
        };

    internal async Task<string?> FindArchivedPackageAsync(GogInstallerPackage package, string? gameDirectory,
        string? legacyDirectory, CancellationToken ct, string? preparedPayloadRevision = null,
        GogArchiveVolume? archiveVolume = null, GogArchiveDestination? registeredArchive = null, bool confirmDurability = false) =>
        (await FindVerifiedArchiveAsync(package, gameDirectory, legacyDirectory, ct, preparedPayloadRevision,
            archiveVolume, registeredArchive, confirmDurability).ConfigureAwait(false))?.Directory;

    internal async Task<(string Directory, string PayloadRevision)?> FindVerifiedArchiveAsync(
        GogInstallerPackage package, string? gameDirectory, string? legacyDirectory, CancellationToken ct,
        string? preparedPayloadRevision = null, GogArchiveVolume? archiveVolume = null, GogArchiveDestination? registeredArchive = null,
        bool confirmDurability = false)
    {
        package = await ResolvePackageChecksumsAsync(package, ct).ConfigureAwait(false);
        var providerVerified = GogInstallerFingerprint.HasProviderIdentity(package);
        if (!providerVerified && preparedPayloadRevision == null)
            return null;

        using var archiveUse = GogArchiveManifestStore.HoldArchiveInstallerUse(registeredArchive?.Volume ?? archiveVolume);
        var candidates = new List<string>();
        if (registeredArchive != null)
            candidates.AddRange(new GogArchiveManifestStore().DownloadedGenerationDirectories(registeredArchive, package, ct));
        if (gameDirectory != null)
        {
            if (!providerVerified)
                candidates.Add(GogInstallerArchive.GetConflictDirectory(gameDirectory, package, preparedPayloadRevision));
            candidates.Add(GogInstallerArchive.GetConflictDirectory(gameDirectory, package));
            if (providerVerified)
                candidates.Add(GogInstallerArchive.GetConflictDirectory(gameDirectory, package,
                    GogInstallerArchive.GetLegacyRevision(package)));
            candidates.Add(gameDirectory);
        }
        if (legacyDirectory != null)
            candidates.Add(legacyDirectory);

        var expectedPayload = providerVerified ? GogInstallerArchive.GetRevision(package) : preparedPayloadRevision!;
        foreach (var directory in candidates)
        {
            archiveVolume?.VerifyPath(directory);
            GogInstallerArchive.EnsureSafeDirectory(directory);
            var verified = confirmDurability
                ? await VerifyAndSynchronizeAsync(directory).ConfigureAwait(false)
                : await VerifyPreparedPackageAsync(package, directory, expectedPayload, ct).ConfigureAwait(false);
            if (verified)
            {
                archiveVolume?.VerifyPath(directory);
                return (directory, expectedPayload);
            }
        }

        return null;

        async Task<bool> VerifyAndSynchronizeAsync(string path)
        {
            if (LinuxFileSystemHelper.ReadEntryIdentity(path) is not { IsDirectory: true } identity)
                return false;
            using var directory = new LinuxFileSystemHelper.DirectoryHandle(path, identity);
            var files = new Dictionary<string, LinuxFileSystemHelper.FileStamp>(StringComparer.Ordinal);
            foreach (var name in GogInstallerArchive.GetSafeFileNames(package))
            {
                if (directory.ObserveFile(name) is not { } before)
                    return false;
                files.Add(name, before);
            }
            var marker = Path.GetFileName(GogInstallerArchive.GetFlatPackageMarker(path, package));
            if (directory.ObserveFile(marker) is { } storedMarker)
            {
                if (storedMarker.Size != 0)
                    throw new IOException("The installer archive marker is invalid.");
                files.Add(marker, storedMarker);
            }
            if (!providerVerified)
            {
                var receipt = Path.GetFileName(GogInstallerPayload.ReceiptPath(path, GogInstallerArchive.GetRevision(package)));
                if (directory.ObserveFile(receipt) is not { } local)
                    return false;
                files.Add(receipt, local);
            }
            if (!await VerifyPreparedPackageAsync(package, path, expectedPayload, ct).ConfigureAwait(false))
                return false;
            GogInstallerArchive.ConfirmFiles(path, directory, files, ArchivePublicationCheckpoint, ct);
            GogArchivePublication.FlushDirectories(path, identity, ct, ArchivePublicationCheckpoint, archiveVolume);
            GogInstallerArchive.CheckFiles(directory, files, ct);
            ArchivePublicationCheckpoint?.Invoke(GogArchivePublicationStep.Durable, path);
            return true;
        }
    }

    private static async Task<bool> VerifyPreparedPackageAsync(GogInstallerPackage package, string directory,
        string payloadRevision, CancellationToken ct)
    {
        if (GogInstallerFingerprint.HasProviderIdentity(package))
            return payloadRevision == GogInstallerArchive.GetRevision(package) &&
                   await ValidateProviderFilesAsync(package, directory, ct).ConfigureAwait(false);
        return await GogInstallerPayload.VerifyAsync(package, directory, payloadRevision, ct).ConfigureAwait(false) != null;
    }

    internal async Task<bool> VerifyStagedPackageAsync(GogInstallerPackage package, string staging, string payloadRevision,
        CancellationToken ct)
    {
        await _transfer.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            GogInstallerArchive.EnsureSafeDirectory(staging);
            return await VerifyPreparedPackageAsync(package, staging, payloadRevision, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
        finally
        {
            _transfer.Release();
        }
    }

    private static async Task<bool> ValidateProviderFilesAsync(GogInstallerPackage package, string directory,
        CancellationToken ct)
    {
        var names = GogInstallerArchive.GetSafeFileNames(package);
        for (var index = 0; index < names.Length; index++)
        {
            var file = package.Files[index];
            if (!await IsDownloadedFileValidAsync(Path.Combine(directory, names[index]), file.ExpectedSize,
                    file.Checksum?.Md5, ct).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    internal static async Task<bool> IsDownloadedFileValidAsync(string path, long? expectedSize, string? expectedMd5,
        CancellationToken ct)
    {
        if (GogInstallerArchive.EnsureSafeFile(path) is not { } entry)
            return false;
        await using var stream = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, entry);
        if (stream.Length <= 0 || (expectedSize.HasValue && stream.Length != expectedSize.Value))
            return false;
        return expectedMd5 == null ||
               Convert.ToHexString(await MD5.HashDataAsync(stream, ct).ConfigureAwait(false)) == expectedMd5;
    }

    private static string? NormalizeMd5(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var normalized = value.Trim();
        if (normalized.Length != 32 || normalized.Any(character => !Uri.IsHexDigit(character)))
            return null;

        return normalized.ToUpperInvariant();
    }

    private static HttpRequestMessage CreateAuthorizedRequest(Uri uri, string accessToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static bool TrySelectInstaller(JsonElement productRoot, GogInstallPlatform platform, out JsonElement installer)
    {
        installer = default;

        if (!productRoot.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object)
            return false;

        if (!downloads.TryGetProperty("installers", out var installers) || installers.ValueKind != JsonValueKind.Array)
            return false;

        var osName = platform == GogInstallPlatform.Linux ? "linux" : "windows";
        var candidates = new List<JsonElement>();
        foreach (var candidate in installers.EnumerateArray())
        {
            if (!string.Equals(GetString(candidate, "os"), osName, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!HasInstallerFiles(candidate))
                continue;

            candidates.Add(candidate);
        }

        if (candidates.Count == 0)
            return false;

        installer = candidates
            .OrderByDescending(static c => IsPreferredLanguage(GetString(c, "language")))
            .First();
        return true;
    }

    private static IReadOnlyList<GogInstallPlatform> ExtractAvailableInstallerPlatforms(JsonElement productRoot)
    {
        var availablePlatforms = new HashSet<GogInstallPlatform>();

        if (!productRoot.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object)
            return Array.Empty<GogInstallPlatform>();

        if (!downloads.TryGetProperty("installers", out var installers) || installers.ValueKind != JsonValueKind.Array)
            return Array.Empty<GogInstallPlatform>();

        foreach (var candidate in installers.EnumerateArray())
        {
            if (!HasInstallerFiles(candidate))
                continue;

            var os = GetString(candidate, "os");
            if (string.Equals(os, "linux", StringComparison.OrdinalIgnoreCase))
                availablePlatforms.Add(GogInstallPlatform.Linux);
            else if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
                availablePlatforms.Add(GogInstallPlatform.Windows);
        }

        return availablePlatforms
            .OrderBy(static p => p == GogInstallPlatform.Linux ? 0 : 1)
            .ToArray();
    }

    internal static List<GogDlcCatalogItem> ParseOwnedDlcCatalog(
        JsonElement productRoot,
        IReadOnlySet<string> ownedProductIds)
    {
        var catalog = new List<GogDlcCatalogItem>();
        if (ownedProductIds.Count == 0 ||
            !productRoot.TryGetProperty("expanded_dlcs", out var dlcs) ||
            dlcs.ValueKind != JsonValueKind.Array)
        {
            return catalog;
        }

        var catalogIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dlc in dlcs.EnumerateArray())
        {
            if (dlc.ValueKind != JsonValueKind.Object ||
                GetString(dlc, "id") is not { Length: > 0 } productId ||
                !ownedProductIds.Contains(productId) ||
                !catalogIds.Add(productId))
            {
                continue;
            }

            catalog.Add(CreateDlcCatalogItem(dlc, productId));
        }

        return catalog;
    }

    private static GogDlcCatalogItem CreateDlcCatalogItem(JsonElement product, string productId)
    {
        var installerMetadata = ExtractDlcInstallerMetadata(product);
        return new GogDlcCatalogItem(
            productId,
            GetDlcTitle(product, productId),
            installerMetadata.Select(static metadata => metadata.Platform).ToArray(),
            installerMetadata);
    }

    private static string GetDlcTitle(JsonElement product, string productId)
    {
        var title = GetString(product, "title");
        return string.IsNullOrWhiteSpace(title) ? $"GOG DLC {productId}" : title;
    }

    private static IReadOnlyList<GogDlcInstallerMetadata> ExtractDlcInstallerMetadata(JsonElement productRoot)
    {
        var result = new List<GogDlcInstallerMetadata>(2);
        foreach (var platform in new[] { GogInstallPlatform.Linux, GogInstallPlatform.Windows })
        {
            if (!TrySelectInstaller(productRoot, platform, out var installer))
                continue;

            result.Add(new GogDlcInstallerMetadata(
                platform,
                GetString(installer, "version")?.Trim() ?? string.Empty,
                BuildDlcCatalogInstallerSignature(installer)));
        }

        return result;
    }

    private static string BuildDlcCatalogInstallerSignature(JsonElement installer)
    {
        if (!installer.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            return string.Empty;

        var parts = new List<string>();
        foreach (var file in files.EnumerateArray())
        {
            var downlink = GetString(file, "downlink")?.Trim() ?? string.Empty;
            var size = GetLong(file, "size")?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
            if (downlink.Length > 0)
                parts.Add($"{downlink}|{size}");
        }

        if (parts.Count == 0)
            return string.Empty;

        var payload = string.Join('\n', parts.OrderBy(static part => part, StringComparer.OrdinalIgnoreCase));
        return GogDlcUpdateComparer.CatalogSignaturePrefix +
               Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    private static HashSet<string> ExtractOwnedProductIds(JsonElement ownedProductsRoot)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (!ownedProductsRoot.TryGetProperty("owned", out var owned) || owned.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var productIdElement in owned.EnumerateArray())
        {
            if (TryGetString(productIdElement, out var productId))
                result.Add(productId);
        }

        return result;
    }

    private static bool HasInstallerFiles(JsonElement installer)
    {
        if (!installer.TryGetProperty("files", out var filesElement) || filesElement.ValueKind != JsonValueKind.Array)
            return false;

        foreach (var file in filesElement.EnumerateArray())
        {
            var downlink = GetString(file, "downlink");
            if (!string.IsNullOrWhiteSpace(downlink))
                return true;
        }

        return false;
    }

    private static bool IsPreferredLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return false;

        return string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(language, "en-US", StringComparison.OrdinalIgnoreCase);
    }

    private static string SelectPrimaryInstallerFile(IReadOnlyList<string> files, GogInstallPlatform platform)
    {
        if (files.Count == 0)
            throw new InvalidOperationException("No installer files were downloaded.");

        if (platform == GogInstallPlatform.Windows)
        {
            var exe = files.FirstOrDefault(f => f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(exe))
                return exe;
        }
        else
        {
            var shell = files.FirstOrDefault(f =>
                f.EndsWith(".sh", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".run", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(shell))
                return shell;
        }

        return files[0];
    }

    private static string ResolveFileName(string downloadUrl, string fallback)
    {
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
            return fallback;

        var name = Path.GetFileName(uri.AbsolutePath);
        if (string.IsNullOrWhiteSpace(name))
            return fallback;

        return Uri.UnescapeDataString(name);
    }

    private static string? GetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
            return null;

        return GetString(property);
    }

    private static string? GetString(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.GetRawText(),
            _ => null
        };
    }

    private static long? GetLong(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var property))
            return null;

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt64(out var value))
            return value;

        if (property.ValueKind == JsonValueKind.String &&
            long.TryParse(property.GetString(), out value))
        {
            return value;
        }

        return null;
    }

    private static bool TryGetString(JsonElement element, out string value)
    {
        value = string.Empty;
        var parsed = GetString(element);
        if (string.IsNullOrWhiteSpace(parsed))
            return false;

        value = parsed;
        return true;
    }

    private static string ExtractErrorDetail(string? jsonOrText)
    {
        if (string.IsNullOrWhiteSpace(jsonOrText))
            return "No response body.";

        try
        {
            using var json = JsonDocument.Parse(jsonOrText);
            var root = json.RootElement;
            var error = GetString(root, "error");
            var message = GetString(root, "message");
            var description = GetString(root, "error_description");

            if (!string.IsNullOrWhiteSpace(error) ||
                !string.IsNullOrWhiteSpace(message) ||
                !string.IsNullOrWhiteSpace(description))
            {
                var parts = new List<string>(3);
                if (!string.IsNullOrWhiteSpace(error))
                    parts.Add(error);
                if (!string.IsNullOrWhiteSpace(message))
                    parts.Add(message);
                if (!string.IsNullOrWhiteSpace(description))
                    parts.Add(description);
                return string.Join(" | ", parts);
            }
        }
        catch
        {
            // Ignore parse failures and fall back to raw text.
        }

        var trimmed = jsonOrText.Trim();
        return trimmed.Length <= 260 ? trimmed : trimmed[..260] + "...";
    }
    
}
