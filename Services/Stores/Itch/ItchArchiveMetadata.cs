using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.ArchiveRemoval;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchArchiveTarget(string Path, Guid Id, ulong Inode, string? FileSystem)
{
    internal bool IsValid => ItchArchiveMetadata.SafePath(Path) && Id != Guid.Empty && Inode != 0 &&
        FileSystem is { Length: 34 } && FileSystem[0] is 'E' or 'D' && FileSystem[17] == ':' &&
        FileSystem.Skip(1).Where((_, index) => index != 16).All(Uri.IsHexDigit);
}

internal sealed record ItchArchiveOffer(string? Filename, string? DisplayName, string? Channel, string? Version,
    DateTimeOffset? UpdatedAt)
{
    internal static ItchArchiveOffer From(ItchUpload upload) => new(ItchArchiveMetadata.Label(upload.Filename),
        ItchArchiveMetadata.Label(upload.DisplayName), ItchArchiveMetadata.Label(upload.ChannelName),
        ItchArchiveMetadata.Label(upload.Version), upload.UpdatedAt);

    internal bool IsValid => new[] { Filename, DisplayName, Channel, Version }.All(ItchArchiveMetadata.ValidLabel);
}

internal sealed record ItchArchiveEvidence(ItchArchiveOffer Offer, ItchPackageTransfer.PartialIdentity? Validator)
{
    internal bool IsValid(long size) => Offer?.IsValid == true && (Validator == null || Validator.Length == size &&
        ItchPackageTransfer.IsValidHash(Validator.Validator) && ItchPackageTransfer.IsValidHash(Validator.Resource));
}

internal sealed record ItchArchiveOrder(ItchArchiveTarget Target, string Title, ItchArchiveOffer Offer, bool Only,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Import = false)
{
    internal bool IsValid => Target?.IsValid == true && Title != null && ItchArchiveMetadata.Label(Title) == Title && Offer?.IsValid == true;
}

internal enum ItchArchiveOrigin { Classic, Wharf, External, Manual }
internal sealed record ItchArchivedSource(ItchArchiveTarget Target, Guid Generation, string Sha256, ItchArchiveOrigin Origin)
{
    internal bool IsValid => Target?.IsValid == true && Generation != Guid.Empty &&
        ItchPackageTransfer.IsValidHash(Sha256) && Enum.IsDefined(Origin);
}

internal sealed record ItchArchiveReceipt(Guid Generation, long GameId, string Title, long UploadId, long? BuildId,
    string Platform, string PackagePath, ItchArchiveFormat Format, long Length, string Sha256, ItchArchiveOrigin Origin,
    ItchArchiveEvidence Evidence, DateTimeOffset ArchivedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool InPlace = false)
{
    internal bool IsValid => Generation != Guid.Empty && GameId > 0 && UploadId > 0 && BuildId is null or > 0 &&
        Platform is "linux" or "windows" && Title != null && ItchArchiveMetadata.Label(Title) == Title &&
        Format != ItchArchiveFormat.Unknown && Enum.IsDefined(Format) && Enum.IsDefined(Origin) &&
        (InPlace ? Origin == ItchArchiveOrigin.Manual && ItchArchiveMetadata.IsAdoptablePath(PackagePath) :
            PackagePath == ItchArchiveMetadata.PackagePath(Title, GameId, Generation, Format)) &&
        Length is > 0 and <= ItchPackageTransfer.MaxPackageBytes && ItchPackageTransfer.IsValidHash(Sha256) &&
        Evidence?.IsValid(Length) == true && ArchivedAt != default &&
        (Origin != ItchArchiveOrigin.Manual || Evidence.Validator == null) &&
        (Origin != ItchArchiveOrigin.Wharf || BuildId != null) &&
        (Origin is not (ItchArchiveOrigin.Classic or ItchArchiveOrigin.External) || BuildId == null);

    internal ItchLocalPackage Package => new(Length, Sha256, null,
        Origin is ItchArchiveOrigin.Classic or ItchArchiveOrigin.Wharf
            ? new(Evidence.Offer.Channel, Evidence.Offer.Filename == null ? null : Downloads.StoreInstallationReceipt.Hash(Evidence.Offer.Filename),
                0, Evidence.Offer.UpdatedAt, Origin == ItchArchiveOrigin.Classic ? Evidence.Validator : null)
            : null, Evidence);
}

internal sealed record ItchArchiveFileBinding(FileStamp Stamp, EntryIdentity Parent);

internal sealed record ItchArchiveManifest(int Version, Guid Archive, ItchArchiveReceipt[] Packages,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, ItchArchiveFileBinding>? FileBindings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveManifestRemoval? Removal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CompletedRemoval = null);

internal static class ItchArchiveMetadata
{
    internal static string? Label(string? value) => value?.Trim() is { Length: > 0 and <= 200 } label &&
        !label.Any(char.IsControl) && !label.Contains("://", StringComparison.Ordinal) &&
        !label.Contains('?') && !label.Contains('\\') && !label.Contains('/') ? label : null;

    internal static bool ValidLabel(string? value) => value == null || Label(value) == value;

    internal static bool SafePath(string? value) => value is { Length: > 0 and <= 4096 } && value.Trim() == value &&
        !value.Any(char.IsControl) && !value.Contains("://", StringComparison.Ordinal) && !value.Contains('\\') &&
        value.Split('/', StringSplitOptions.RemoveEmptyEntries).All(part => part is not ("." or ".."));

    internal static bool IsAdoptablePath(string? path)
    {
        if (!SafePath(path) || Path.IsPathRooted(path) || path!.EndsWith('/'))
            return false;
        var parts = path.Split('/');
        return parts.All(part => part.Length > 0 && !part.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase) &&
            !part.StartsWith(".pending-", StringComparison.OrdinalIgnoreCase)) &&
            !(parts.Length >= 3 && parts[0].Equals("Games", StringComparison.OrdinalIgnoreCase) &&
              Guid.TryParseExact(parts[2], "N", out _));
    }

    internal static string FolderName(string title, long gameId) =>
        ItchDownloadPlan.SanitizeInstallName(title, gameId.ToString(System.Globalization.CultureInfo.InvariantCulture)) +
        $"-{gameId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

    internal static string PackagePath(string title, long gameId, Guid generation, ItchArchiveFormat format) =>
        $"Games/{FolderName(title, gameId)}/{generation:N}/{FileName(format)}";

    internal static string FileName(ItchArchiveFormat format) => "package." + (format switch
    {
        ItchArchiveFormat.Zip => "zip",
        ItchArchiveFormat.Tar => "tar",
        ItchArchiveFormat.TarGzip => "tar.gz",
        ItchArchiveFormat.TarBzip2 => "tar.bz2",
        ItchArchiveFormat.TarXz => "tar.xz",
        ItchArchiveFormat.SevenZip => "7z",
        ItchArchiveFormat.Rar => "rar",
        _ => throw new ItchException(ItchFailure.InvalidPackage)
    });
}
