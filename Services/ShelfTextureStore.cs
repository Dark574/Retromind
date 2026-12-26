using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

internal static class ShelfTextureStore
{
    private const string DirectoryName = "ShelfTextures";
    private const string Prefix = DirectoryName + "/";

    internal static IReadOnlyList<string> Patterns { get; } = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"];

    internal static string? Resolve(string? relative)
    {
        if (relative == null || !relative.StartsWith(Prefix, StringComparison.Ordinal))
            return null;

        var file = relative.AsSpan(Prefix.Length);
        if (file.IsEmpty || file.Contains('/') || file.Contains('\\') || !SupportedExtension(relative))
            return null;

        return AppPaths.TryResolveDataPathForMutation(relative, out var path) ? path : null;
    }

    internal static async Task<ShelfTexture> ImportAsync(Stream input, string name, CancellationToken token)
    {
        if (!SupportedExtension(name))
            throw new InvalidDataException("Unsupported shelf texture format.");

        var relative = Prefix + Guid.NewGuid().ToString("N") + Path.GetExtension(name).ToLowerInvariant();
        var staging = relative + ".tmp";
        var temporaryCreated = false;
        var published = false;
        try
        {
            if (!AppPaths.TryResolveDataPathForMutation(DirectoryName, out var directory))
                throw new IOException("The shelf texture directory is unavailable.");
            Directory.CreateDirectory(directory);

            if (!AppPaths.TryResolveDataPathForMutation(staging, out var temp))
                throw new IOException("The shelf texture import path is unavailable.");
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             65536, FileOptions.Asynchronous))
            {
                temporaryCreated = true;
                var buffer = new byte[65536];
                int count;
                while ((count = await input.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
                {
                    if (output.Length + count > AsyncImageHelper.MaximumHttpImageBytes)
                        throw new InvalidDataException("The shelf texture exceeds the image size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                }
                output.Flush(flushToDisk: true);
            }

            if (!AppPaths.TryResolveDataPathForMutation(staging, out temp))
                throw new IOException("The shelf texture import path changed.");
            using var decoded = await AsyncImageHelper.LoadBitmapAsync(temp, 768, false, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (decoded == null)
                throw new InvalidDataException("The shelf texture could not be decoded.");

            var destination = Resolve(relative) ?? throw new IOException("The shelf texture destination changed.");
            if (!AppPaths.TryResolveDataPathForMutation(staging, out temp))
                throw new IOException("The shelf texture import path changed.");
            File.Move(temp, destination, overwrite: false);
            temporaryCreated = false;
            published = true;
            LinuxFileSystemHelper.FlushDirectory(directory);
            return new ShelfTexture(relative, Path.GetFileNameWithoutExtension(name));
        }
        catch
        {
            if (published)
                DeleteDraft(relative);
            throw;
        }
        finally
        {
            if (temporaryCreated && AppPaths.TryResolveDataPathForMutation(staging, out var temp))
                MetadataFileStorage.TryDeleteTemporaryFile(temp);
        }
    }

    internal static void DeleteDraft(string relative)
    {
        // Only the calling draft can nominate its generated paths for deletion.
        if (Resolve(relative) is { } path && Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _))
            MetadataFileStorage.TryDeleteTemporaryFile(path);
    }

    internal static bool IsUsedByBoard(string path, ShelfBoardPreference? global, IEnumerable<MediaNode> roots) =>
        References(global, path) || roots.Any(node => ReferencedInNode(node, path));

    private static bool SupportedExtension(string path) =>
        Patterns.Any(pattern => string.Equals(Path.GetExtension(path), pattern[1..], StringComparison.OrdinalIgnoreCase));

    private static bool References(ShelfBoardPreference? board, string path) =>
        ShelfIds.Parse<ShelfBoardKind>(board?.Kind) == ShelfBoardKind.Texture &&
        string.Equals(board!.Texture, path, StringComparison.Ordinal);

    private static bool ReferencedInNode(MediaNode node, string path) =>
        References(node.ShelfBoard, path) || node.Children.Any(child => ReferencedInNode(child, path));

}
