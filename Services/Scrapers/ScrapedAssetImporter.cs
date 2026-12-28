using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;

namespace Retromind.Services.Scrapers;

/// <summary>
/// Downloads scraper assets and adds them to the item using the library's asset storage.
/// </summary>
public sealed class ScrapedAssetImporter
{
    internal const int MaxVideoBytes = 512 * 1024 * 1024;
    private readonly HttpClient _httpClient;
    private readonly FileManagementService _fileService;
    private readonly IErrorService _errorService;
    private readonly ScrapedDocumentImporter _documentImporter;

    public ScrapedAssetImporter(HttpClient httpClient, FileManagementService fileService, IErrorService errorService)
    {
        _httpClient = httpClient;
        _fileService = fileService;
        _errorService = errorService;
        _documentImporter = new ScrapedDocumentImporter(httpClient, fileService);
    }

    internal async Task<(bool Changed, string? DocumentImportError)> ImportAsync(
        MediaItem item,
        ScraperSearchResult result,
        List<string> nodePath,
        ScraperImportSettings settings,
        bool appendAssetsWhenTypeExists,
        Action<AssetType>? onAssetImportFailed = null,
        Func<IReadOnlyList<MediaAsset>, CancellationToken, Task<bool>>? persist = null,
        Action<string>? onImageError = null,
        CancellationToken cancellationToken = default)
    {
        var owner = new MediaItem(item.Title) { Id = item.Id };
        var existing = item.Assets.Select(asset => new MediaAsset
            { Type = asset.Type, RelativePath = asset.RelativePath }).ToArray();
        var directory = await Task.Run(() => Directory.CreateTempSubdirectory("retromind-scraped-assets-"), cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var prepared = await Task.Run(() => DownloadSelectedAsync(directory.FullName, existing, result, settings,
                appendAssetsWhenTypeExists, onAssetImportFailed, onImageError, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            using var transaction = prepared.Imports.Count == 0 ? null : await Task.Run(() =>
                _fileService.PrepareAssetTransactionAsync(owner, nodePath, prepared.Imports, [],
                    protectScrapedPaths: persist != null, cancellationToken: cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            var assets = transaction?.ImportedAssets ?? Array.Empty<MediaAsset>();
            cancellationToken.ThrowIfCancellationRequested();

            if (persist == null)
            {
                if (assets.Count > 0)
                    await UiThreadHelper.InvokeAsync(() =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (var asset in assets)
                            item.Assets.Add(asset);
                    }).ConfigureAwait(false);
                transaction?.Commit();
                return (assets.Count > 0, prepared.DocumentError);
            }

            try
            {
                var changed = await persist(assets, cancellationToken).ConfigureAwait(false);
                if (changed)
                    transaction?.CommitAfterLibrarySave();
                return (changed, prepared.DocumentError);
            }
            catch (ArtworkLibraryRecoveryException)
            {
                // A failed rollback of the library file leaves its references uncertain.
                transaction?.CommitAfterLibrarySave(retainPendingMarkers: true);
                throw;
            }
        }
        finally
        {
            try { directory.Delete(recursive: true); }
            catch { /* The temporary files are outside all managed asset folders. */ }
        }
    }

    private async Task<(List<FileManagementService.AssetImportRequest> Imports, string? DocumentError)> DownloadSelectedAsync(
        string directory, IReadOnlyList<MediaAsset> existing, ScraperSearchResult result, ScraperImportSettings settings,
        bool append, Action<AssetType>? onAssetImportFailed, Action<string>? onImageError, CancellationToken token)
    {
        var imports = new List<FileManagementService.AssetImportRequest>();
        (AssetType Type, string? Url, bool Enabled)[] images =
        [
            (AssetType.Cover, result.CoverUrl, settings.ImportCover),
            (AssetType.Box3D, result.Box3DUrl, settings.ImportBox3D),
            (AssetType.CoverSpine, result.CoverSpineUrl, settings.ImportCoverSpine),
            (AssetType.CoverBack, result.CoverBackUrl, settings.ImportCoverBack),
            (AssetType.Wallpaper, result.WallpaperUrl, settings.ImportWallpaper),
            (AssetType.Screenshot, result.ScreenshotUrl, settings.ImportScreenshot),
            (AssetType.Logo, result.LogoUrl, settings.ImportLogo),
            (AssetType.Video, result.VideoUrl, settings.ImportVideo),
            (AssetType.Marquee, result.MarqueeUrl, settings.ImportMarquee),
            (AssetType.Bezel, result.BezelUrl, settings.ImportBezel),
            (AssetType.ControlPanel, result.ControlPanelUrl, settings.ImportControlPanel)
        ];
        foreach (var (type, url, enabled) in images)
        {
            token.ThrowIfCancellationRequested();
            if (!enabled || string.IsNullOrWhiteSpace(url) || !append && existing.Any(asset => asset.Type == type))
                continue;
            try
            {
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                    uri.UserInfo.Length != 0)
                    throw new InvalidDataException();
                var path = Path.Combine(directory, type + (type == AssetType.Video ? GetScrapedAssetExtension(url, type) : ".download"));
                await DownloadScrapedAssetAsync(url, path, type, token).ConfigureAwait(false);
                if (type != AssetType.Video)
                {
                    var extension = ValidateImage(path, token);
                    var renamed = Path.ChangeExtension(path, extension);
                    File.Move(path, renamed);
                    path = renamed;
                }
                if (!await ScrapedDocumentImporter.HasIdenticalAssetAsync(path,
                    ScrapedDocumentImporter.ExistingPaths(existing, type), token).ConfigureAwait(false))
                    imports.Add(new(path, type));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                onAssetImportFailed?.Invoke(type);
                onImageError?.Invoke(DescribeImageFailure(type, ex));
                Debug.WriteLine($"[Scraper] Could not download {type}: {ex.GetType().Name}");
            }
        }

        string? documentError = null;
        if (settings.ImportManuals)
        {
            var documents = ScrapedDocumentImporter.ExistingPaths(existing, AssetType.Manual).ToList();
            foreach (var document in result.Documents)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var documentDirectory = Path.Combine(directory, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(documentDirectory);
                    var path = await _documentImporter.PrepareAsync(document,
                        document.GetDisplayLabel(GetText("ScrapeDialog.Manual", "Manual")), documentDirectory, token)
                        .ConfigureAwait(false);
                    if (await ScrapedDocumentImporter.HasIdenticalAssetAsync(path, documents, token).ConfigureAwait(false))
                        continue;
                    documents.Add(path);
                    imports.Add(new(path, AssetType.Manual));
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    documentError ??= DescribeDocumentImportFailure(ex);
                    try
                    {
                        _errorService.Report(new ErrorReport("Scraper.DocumentImportFailed", ErrorSeverity.Warning,
                            nameof(ScrapedAssetImporter), "A scraper PDF document could not be downloaded or imported.",
                            Context: ScrapedDocumentImporter.GetFailureContext(ex)));
                    }
                    catch { /* Diagnostics must not interrupt remaining imports or saving. */ }
                }
            }
        }
        return (imports, documentError);
    }

    private static string ValidateImage(string path, CancellationToken token)
    {
        using var codec = SkiaSharp.SKCodec.Create(path) ?? throw new InvalidDataException();
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0 || info.Width > AsyncImageHelper.MaximumImageDimension ||
            info.Height > AsyncImageHelper.MaximumImageDimension ||
            (long)info.Width * info.Height > AsyncImageHelper.MaximumImagePixels)
            throw new InvalidDataException();

        var extension = codec.EncodedFormat switch
        {
            SkiaSharp.SKEncodedImageFormat.Png => ".png",
            SkiaSharp.SKEncodedImageFormat.Jpeg => ".jpg",
            SkiaSharp.SKEncodedImageFormat.Webp => ".webp",
            SkiaSharp.SKEncodedImageFormat.Gif => ".gif",
            SkiaSharp.SKEncodedImageFormat.Bmp => ".bmp",
            SkiaSharp.SKEncodedImageFormat.Ico => ".ico",
            SkiaSharp.SKEncodedImageFormat.Wbmp => ".wbmp",
            SkiaSharp.SKEncodedImageFormat.Heif => ".heif",
            SkiaSharp.SKEncodedImageFormat.Avif => ".avif",
            _ => throw new InvalidDataException()
        };
        token.ThrowIfCancellationRequested();
        var decoded = new SkiaSharp.SKImageInfo(info.Width, info.Height);
        using var bitmap = new SkiaSharp.SKBitmap(decoded);
        if (codec.GetPixels(decoded, bitmap.GetPixels()) != SkiaSharp.SKCodecResult.Success)
            throw new InvalidDataException();
        token.ThrowIfCancellationRequested();
        return extension;
    }

    private static string DescribeImageFailure(AssetType type, Exception error)
    {
        var label = ShelfStrings.ArtworkName(type);
        return error switch
        {
            HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } =>
                string.Format(GetText("ScrapeDialog.MediaUnavailable", "{0}: The provider no longer has this file."), label),
            HttpRequestException { StatusCode: { } status } =>
                string.Format(GetText("ScrapeDialog.MediaHttpError", "{0}: The provider returned HTTP {1}."), label, (int)status),
            InvalidDataException =>
                string.Format(GetText("ScrapeDialog.MediaInvalid", "{0}: The download is invalid, incomplete or too large."), label),
            _ => string.Format(GetText("ScrapeDialog.MediaDownloadError", "{0}: Could not download or read the file."), label)
        };
    }

    internal static string DescribeDocumentImportFailure(Exception exception)
    {
        return exception switch
        {
            ScrapedDocumentDownloadException { Reason: "NotPdf" } =>
                GetText("ScrapeDialog.DocumentNotPdf", "The provider returned no valid PDF file."),
            ScrapedDocumentDownloadException { Reason: "SizeLimitExceeded" } =>
                GetText("ScrapeDialog.DocumentTooLarge", "The document exceeds the 100 MiB limit."),
            ScrapedDocumentDownloadException { Reason: "IncompleteDownload" } =>
                GetText("ScrapeDialog.DocumentIncomplete", "The document download is incomplete."),
            HttpRequestException { StatusCode: { } status } =>
                string.Format(GetText("ScrapeDialog.DocumentHttpFailedFormat", "The server returned HTTP {0}."), (int)status),
            _ => GetText("ScrapeDialog.DocumentDownloadFailed", "The document could not be downloaded or processed.")
        };
    }

    private static string GetScrapedAssetExtension(string url, AssetType type)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri)
            ? uri.AbsolutePath
            : url.Split('?', '#')[0];

        var extension = Path.GetExtension(path).ToLowerInvariant();

        if (type != AssetType.Video)
            return string.IsNullOrWhiteSpace(extension) ? ".jpg" : extension;

        return extension switch
        {
            ".mp4" or
            ".mkv" or
            ".avi" or
            ".mov" or
            ".wmv" or
            ".webm" or
            ".m4v" or
            ".mpg" or
            ".mpeg" => extension,

            _ => ".mp4"
        };
    }

    private async Task DownloadScrapedAssetAsync(
        string url,
        string destinationPath,
        AssetType type,
        CancellationToken ct)
    {
        var isVideo = type == AssetType.Video;
        var maximumBytes = isVideo ? MaxVideoBytes : AsyncImageHelper.MaximumHttpImageBytes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(isVideo ? TimeSpan.FromMinutes(5) : _httpClient.Timeout);

        using var response = await _httpClient.GetAsync(
            url,
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);

        response.EnsureSuccessStatusCode();
        var expectedBytes = response.Content.Headers.ContentLength;
        if (expectedBytes > maximumBytes)
            throw new InvalidDataException("The scraper asset exceeds the download size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var destination = new FileStream(
            destinationPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            options: FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[81920];
        var total = 0;
        while (true)
        {
            var count = Math.Min(buffer.Length, maximumBytes - total + 1);
            var read = await source.ReadAsync(buffer.AsMemory(0, count), timeout.Token);
            if (read == 0)
                break;
            total += read;
            if (total > maximumBytes)
                throw new InvalidDataException("The scraper asset exceeds the download size limit.");
            await destination.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
        }

        if (expectedBytes.HasValue && expectedBytes.Value != total)
            throw new InvalidDataException("The scraper asset download is incomplete.");
    }

    internal Task<bool> ImportCoverAsync(Uri uri, MediaItem item, List<string> nodePath, CancellationToken ct) =>
        DownloadAndSetAssetAsync(uri.AbsoluteUri, item, nodePath, AssetType.Cover, ct);

    private async Task<bool> DownloadAndSetAssetAsync(string url, MediaItem item, List<string> nodePath, AssetType type,
        CancellationToken ct = default)
    {
        DirectoryInfo? tempDirectory = null;
        try
        {
            tempDirectory = Directory.CreateTempSubdirectory("retromind-scraped-asset-");
            var tempPathWithExt = Path.Combine(tempDirectory.FullName, "asset" + GetScrapedAssetExtension(url, type));
            // Preview bitmaps may have been resized. Persist the original response.
            await DownloadScrapedAssetAsync(url, tempPathWithExt, type, ct);
            ct.ThrowIfCancellationRequested();

            var imported = await _fileService.ImportAssetAsync(tempPathWithExt, item, nodePath, type);
            if (imported != null)
            {
                await UiThreadHelper.InvokeAsync(() => item.Assets.Add(imported));
                return true;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Debug.WriteLine($"[Scraper] Could not import {type}: {ex.GetType().Name}");
        }
        finally
        {
            try
            {
                tempDirectory?.Delete(recursive: true);
            }
            catch
            {
                // best effort cleanup
            }
        }

        return false;
    }

    private static string GetText(string key, string fallback)
    {
        var value = Strings.ResourceManager.GetString(key, Strings.Culture);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }
}
