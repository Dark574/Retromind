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
    DateTimeOffset? UpdatedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? CatalogLength = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? BuildNumber = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? ParentBuildId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DeveloperVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LinuxArchitecture = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WindowsArchitecture = null)
{
    internal static ItchArchiveOffer From(ItchUpload upload) => new(ItchArchiveMetadata.Label(upload.Filename),
        ItchArchiveMetadata.Label(upload.DisplayName), ItchArchiveMetadata.Label(upload.ChannelName),
        ItchArchiveMetadata.Label(upload.Version), upload.UpdatedAt,
        upload.Size > 0 ? upload.Size : null, upload.BuildNumber, upload.ParentBuildId, ItchArchiveMetadata.Label(upload.DeveloperVersion),
        upload.LinuxArchitecture, upload.WindowsArchitecture);

    internal bool IsValid => new[] { Filename, DisplayName, Channel, Version, DeveloperVersion }.All(ItchArchiveMetadata.ValidLabel) &&
        CatalogLength is null or > 0 && BuildNumber is null or > 0 && ParentBuildId is null or > 0 &&
        LinuxArchitecture is null or "all" or "386" or "amd64" && WindowsArchitecture is null or "all" or "386" or "amd64";

    internal string? Architecture(string platform) => platform == "linux" ? LinuxArchitecture : platform == "windows" ? WindowsArchitecture : null;

    internal bool MatchesArchitecture(ItchArchiveOffer other, string platform) =>
        Architecture(platform) is not { } prior || other.Architecture(platform) is not { } current || prior == current;
}

internal sealed record ItchArchiveEvidence(ItchArchiveOffer Offer, ItchPackageTransfer.PartialIdentity? Validator)
{
    internal bool IsValid(long size) => Offer?.IsValid == true && (Validator == null || Validator.Length == size &&
        ItchPackageTransfer.IsValidHash(Validator.Validator) && ItchPackageTransfer.IsValidHash(Validator.Resource));
}

internal sealed record ItchArchiveOrder(ItchArchiveTarget Target, string Title, ItchArchiveOffer Offer, bool Only,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Import = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveAssociation? Association = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManualVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveCheck? Update = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchPackageTransfer.PartialIdentity? Validator = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchCleanupAuthorization? Cleanup = null)
{
    internal ItchPackageTransfer.PartialIdentity? SourceValidator => Update?.Offer?.Validator ?? Validator;
    internal bool IsValid => Target?.IsValid == true && Title != null && ItchArchiveMetadata.Label(Title) == Title && Offer?.IsValid == true &&
        (Association == null || Association.IsValid) && ItchArchiveMetadata.ValidVersion(ManualVersion) &&
        (Import || Association == null && ManualVersion == null) &&
        (Validator == null || !Import && Update == null && Validator.Length is > 0 and <= ItchPackageTransfer.MaxPackageBytes &&
            ItchPackageTransfer.IsValidHash(Validator.Resource) && ItchPackageTransfer.IsValidHash(Validator.Validator)) &&
        (Update == null || Only && !Import && Update.IsValid && Update.Failure == null && Update.Offer?.Metadata == Offer &&
            Update.Variant.Origin is ItchArchiveOrigin.Classic or ItchArchiveOrigin.Wharf &&
            ItchArchiveMetadata.ProviderId(Update.Variant.Product) == Update.Variant.Game) &&
        (Cleanup == null || !Import && Cleanup.IsValid && (Update == null ? Cleanup.Basis != null : Cleanup.Basis == null &&
            Update.Variant.Origin == ItchArchiveOrigin.Wharf));
}

// The update check already carries the generation's observation hash. Only
// individually selected downloads need the additional hash in the queue.
internal sealed record ItchCleanupAuthorization(
    [property: JsonPropertyName("c")] Guid Consent,
    [property: JsonPropertyName("p")] Guid Previous,
    [property: JsonPropertyName("b"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Basis = null)
{
    internal bool IsValid => Consent != Guid.Empty && Previous != Guid.Empty && (Basis == null || ItchPackageTransfer.IsValidHash(Basis));
}

// Keyed by the newly published generation. This is outstanding work only;
// the shared removal journal takes over the actual file transaction.
internal sealed record ItchPendingCleanup(Guid Consent, Guid Previous, string Basis,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PreviousBuildNumber = null)
{
    internal bool IsValid => Consent != Guid.Empty && Previous != Guid.Empty && ItchPackageTransfer.IsValidHash(Basis) &&
        PreviousBuildNumber is null or > 0;
}

internal enum ItchArchiveOrigin { Classic, Wharf, External, Manual }
internal sealed record ItchArchivedSource(ItchArchiveTarget Target, Guid Generation, string Sha256, ItchArchiveOrigin Origin,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Product = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? AssociatedGame = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderVersion = null)
{
    internal bool IsValid => Target?.IsValid == true && Generation != Guid.Empty &&
        ItchPackageTransfer.IsValidHash(Sha256) && Enum.IsDefined(Origin) &&
        (Product == null || ItchArchiveMetadata.IsProductKey(Product)) && AssociatedGame is null or > 0 &&
        (AssociatedGame == null || Origin == ItchArchiveOrigin.Manual) && ItchArchiveMetadata.ValidVersion(DisplayVersion) && ItchArchiveMetadata.ValidVersion(ProviderVersion);
}

internal sealed record ItchArchiveReceipt(Guid Generation, long? GameId, string Title, long? UploadId, long? BuildId,
    string Platform, string PackagePath, ItchArchiveFormat Format, long Length, string Sha256, ItchArchiveOrigin Origin,
    ItchArchiveEvidence Evidence, DateTimeOffset ArchivedAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool InPlace = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Product = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManualVersion = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReadablePath = false)
{
    internal string ProductKey => Product ?? GameId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
    internal string? DisplayVersion => ManualVersion ?? Evidence.Offer.Version;
    internal ItchArchiveAssociation OriginalAssociation => new(GameId, UploadId, BuildId, UploadId == null ? null : Evidence?.Offer, ProviderTitle);

    internal bool IsValid => Generation != Guid.Empty && ItchArchiveMetadata.IsProductKey(ProductKey) &&
        (Product == null || ItchArchiveMetadata.IsProductKey(Product) && Origin == ItchArchiveOrigin.Manual) &&
        OriginalAssociation.IsValid && (Origin == ItchArchiveOrigin.Manual || GameId > 0 && UploadId > 0 && ManualVersion == null) &&
        ItchArchiveMetadata.ValidVersion(ManualVersion) && (Origin == ItchArchiveOrigin.Manual || ProviderTitle == null) &&
        ItchPlatform.IsSupported(Platform) && Title != null && ItchArchiveMetadata.Label(Title) == Title &&
        Format != ItchArchiveFormat.Unknown && Enum.IsDefined(Format) && Enum.IsDefined(Origin) &&
        (InPlace ? !ReadablePath && Origin == ItchArchiveOrigin.Manual && ItchArchiveMetadata.IsAdoptablePath(PackagePath) :
            ReadablePath ? ItchArchiveMetadata.IsReadablePackagePath(PackagePath, Platform, Format) :
            PackagePath == ItchArchiveMetadata.PackagePath(Title, ProductKey, Generation, Format)) &&
        Length is > 0 and <= ItchPackageTransfer.MaxPackageBytes && ItchPackageTransfer.IsValidHash(Sha256) &&
        Evidence?.IsValid(Length) == true && ArchivedAt != default &&
        (Origin != ItchArchiveOrigin.Manual || Evidence.Validator == null) &&
        (Origin != ItchArchiveOrigin.Wharf || BuildId != null) &&
        (Origin is not (ItchArchiveOrigin.Classic or ItchArchiveOrigin.External) || BuildId == null);

    internal ItchLocalPackage Package => new(Length, Sha256, null,
        Origin is ItchArchiveOrigin.Classic or ItchArchiveOrigin.Wharf
            ? ItchInstalledUpload.FromArchive(Evidence)
            : null, Evidence);
}

// Only manual associations may change. The original receipt and source path remain immutable.
internal sealed record ItchArchiveAssociation(long? GameId, long? UploadId = null, long? BuildId = null, ItchArchiveOffer? Offer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Revision = null)
{
    internal bool IsValid => (Revision == null || Revision != Guid.Empty) && GameId is null or > 0 && UploadId is null or > 0 && BuildId is null or > 0 &&
        (GameId != null || UploadId == null && BuildId == null && Offer == null && Title == null) &&
        ItchArchiveMetadata.ValidLabel(Title) &&
        (UploadId != null || BuildId == null && Offer == null) && (Offer == null || Offer.IsValid);
}

internal sealed record ItchArchiveObservation(long? BuildId, ItchArchiveEvidence Evidence);

internal sealed record ItchArchiveFileBinding(FileStamp Stamp, EntryIdentity Parent);

internal sealed record ItchArchiveManifest(int Version, Guid Archive, ItchArchiveReceipt[] Packages,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, ItchArchiveFileBinding>? FileBindings = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ArchiveManifestRemoval? Removal = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? CompletedRemoval = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, ItchArchiveAssociation>? Associations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, string?>? VersionOverrides = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, ItchArchiveObservation>? Observations = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<Guid, ItchPendingCleanup>? Cleanup = null);

internal static class ItchArchiveMetadata
{
    internal static string? Label(string? value) => value?.Trim() is { Length: > 0 and <= 200 } label &&
        !label.Any(char.IsControl) && !label.Contains("://", StringComparison.Ordinal) &&
        !label.Contains('?') && !label.Contains('\\') && !label.Contains('/') ? label : null;

    internal static long? ProviderId(string? key) => long.TryParse(key, System.Globalization.NumberStyles.None,
        System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 &&
        key == id.ToString(System.Globalization.CultureInfo.InvariantCulture) ? id : null;

    internal static bool IsLocalProduct(string? key) => Guid.TryParseExact(key, "N", out var id) && id != Guid.Empty && key == id.ToString("N");
    internal static bool IsProductKey(string? key) => ProviderId(key) != null || IsLocalProduct(key);

    internal static string? NormalizeVersion(string? value)
    {
        var version = value?.Trim();
        if (string.IsNullOrEmpty(version)) return null;
        if (!ValidVersion(version)) throw new ArgumentException("Invalid version label.", nameof(value));
        return version;
    }

    internal static bool ValidVersion(string? value) => value == null || value is { Length: > 0 and <= 200 } &&
        value == value.Trim() && !value.Any(char.IsControl);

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

    internal static string FolderName(string title, long gameId) => FolderName(title, gameId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    internal static string FolderName(string title, string product) =>
        ItchDownloadPlan.SanitizeInstallName(title, product) + $"-{product}";

    internal static string PackagePath(string title, long gameId, Guid generation, ItchArchiveFormat format) =>
        PackagePath(title, gameId.ToString(System.Globalization.CultureInfo.InvariantCulture), generation, format);

    internal static string PackagePath(string title, string product, Guid generation, ItchArchiveFormat format) =>
        $"Games/{FolderName(title, product)}/{generation:N}/{FileName(format)}";

    internal static bool IsReadablePackagePath(string? path, string platform, ItchArchiveFormat format)
    {
        if (!IsAdoptablePath(path)) return false;
        var parts = path!.Split('/');
        return parts.Length == 5 && parts[0] == "Games" && parts[2] == ItchPlatform.Folder(platform) &&
            parts.Skip(1).All(part => part == ItchDownloadPlan.SanitizeInstallName(part, "Package", 240)) &&
            !parts[4].Equals("receipt.json", StringComparison.OrdinalIgnoreCase) &&
            PackageSuffix(parts[4], format) != null;
    }

    internal static string? PackageSuffix(string name, ItchArchiveFormat format)
    {
        var canonical = FileName(format)[7..];
        if (name.EndsWith(canonical, StringComparison.OrdinalIgnoreCase)) return canonical;
        var alternative = format switch
        {
            ItchArchiveFormat.TarGzip => ".tgz",
            ItchArchiveFormat.TarBzip2 => ".tbz2",
            ItchArchiveFormat.TarXz => ".txz",
            _ => null
        };
        return alternative != null && name.EndsWith(alternative, StringComparison.OrdinalIgnoreCase) ? alternative : null;
    }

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
