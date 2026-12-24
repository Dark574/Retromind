using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Services.LocalInstall;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalArchive;

public enum LocalArchivePackageType { MainGame, Expansion, Patch, Other }

internal sealed record LocalArchiveFile(string Path, long Bytes, string Sha256, string? Observation = null, DateTimeOffset? CheckedAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Damaged = false,
    FileStamp? RecordedStamp = null, EntryIdentity? ParentIdentity = null);
internal sealed record LocalArchivePackage(Guid Id, LocalArchivePackageType Type, string Name,
    LocalInstallPlatform Platform, string Entry, string[] Companions, DateTimeOffset RegisteredAt,
    string? Version = null, string? Language = null, LocalArchiveGameLink? GameLink = null, string? OriginHint = null,
    string? ZipEntry = null);
internal sealed record LocalArchiveProduct(Guid Id, string Title, LocalArchivePackage[] Packages);
internal sealed record LocalArchiveManifest(int Version, Guid Archive, LocalArchiveProduct[] Products, LocalArchiveFile[] Files,
    ArchiveManifestRemoval? Removal = null, Guid? CompletedRemoval = null)
{
    internal const int LegacyVersion = 1;
    internal const int PreviousVersion = 3;
    internal const int CurrentVersion = 4;
    internal static bool SupportsVersion(int version) => version is LegacyVersion or PreviousVersion or CurrentVersion;
    internal const int MaxBytes = 64 * 1024 * 1024;
    internal const int MaxProducts = 10_000;
    internal const int MaxPackages = 50_000;
    internal const int MaxFiles = 200_000;
    internal const int MaxPackageFiles = 256;
    internal const string MetadataDirectory = ".retromind-local-archive";

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 16,
        RespectRequiredConstructorParameters = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal LocalArchiveIndex Index()
    {
        var products = new Dictionary<Guid, LocalArchiveProduct>();
        var entries = new Dictionary<string, LocalArchivePackage>(StringComparer.Ordinal);
        var files = new Dictionary<string, LocalArchiveFile>(StringComparer.Ordinal);
        var references = new Dictionary<string, int>(StringComparer.Ordinal);
        var claims = new ArchiveFileReferences();
        var packageIds = new HashSet<Guid>();

        if (!SupportsVersion(Version))
            throw new LocalArchiveException(LocalArchiveFailure.FormatVersion);
        if (CompletedRemoval == Guid.Empty || Version == LegacyVersion && (Removal != null || CompletedRemoval != null) ||
            Removal != null && !Removal.IsValid(DownloadStore.Local, Archive.ToString("N")))
            throw Corrupt();
        if (Archive == Guid.Empty || Products == null || Files == null ||
            Products.Length > MaxProducts || Files.Length > MaxFiles)
            throw Corrupt();

        foreach (var file in Files)
        {
            if (file == null || !IsPath(file.Path) || file.Bytes < 0 || !IsDigest(file.Sha256) ||
                file.Observation != null && !IsDigest(file.Observation) ||
                file.RecordedStamp is { } recorded && (!recorded.Identity.IsRegularFile || recorded.Size != file.Bytes) ||
                file.ParentIdentity is { IsDirectory: false } || !files.TryAdd(file.Path, file))
                throw Corrupt();
        }
        foreach (var product in Products)
        {
            if (product == null || product.Id == Guid.Empty || !IsLabel(product.Title, 256) ||
                product.Packages == null || !products.TryAdd(product.Id, product))
                throw Corrupt();
            foreach (var package in product.Packages)
            {
                if (package == null || package.Id == Guid.Empty || !packageIds.Add(package.Id) || packageIds.Count > MaxPackages ||
                    !Enum.IsDefined(package.Type) || !Enum.IsDefined(package.Platform) || !IsLabel(package.Name, 256) ||
                    !OptionalLabel(package.Version, 256) || !OptionalLabel(package.Language, 64) || !OptionalLabel(package.OriginHint, 256) ||
                    package.RegisteredAt == default || string.IsNullOrEmpty(package.Entry) || !entries.TryAdd(package.Entry, package) ||
                    package.Companions == null || package.Companions.Length >= MaxPackageFiles ||
                    package.ZipEntry != null && (!LocalArchiveZip.IsZip(package.Entry) || !IsPath(package.ZipEntry)))
                    throw Corrupt();

                var members = new HashSet<string>(StringComparer.Ordinal) { package.Entry };
                foreach (var part in package.Companions)
                {
                    if (string.IsNullOrEmpty(part) || !members.Add(part))
                        throw Corrupt();
                }
                foreach (var member in members)
                {
                    if (!files.ContainsKey(member))
                        throw Corrupt();
                    references.TryGetValue(member, out var consumers);
                    references[member] = consumers + 1;
                    claims.Add(package.Id.ToString("N"), member, files[member].RecordedStamp?.Identity, true, false);
                }
            }
        }
        if (references.Count != files.Count)
            throw Corrupt();
        return new(products, entries, files, references, claims);
    }

    internal static bool IsLabel(string? value, int limit) =>
        value is { Length: > 0 } && value.Length <= limit && !string.IsNullOrWhiteSpace(value) && !HasControl(value);

    internal static bool OptionalLabel(string? value, int limit) => value == null || IsLabel(value, limit);

    internal static bool IsPath(string? path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4095 || path.Contains('\\') || HasControl(path) ||
            Encoding.UTF8.GetByteCount(path) > 4095)
            return false;
        var value = path.AsSpan();
        if (value.StartsWith(".retromind-local-", StringComparison.OrdinalIgnoreCase))
            return false;
        foreach (var range in value.Split('/'))
        {
            var segment = value[range];
            if (segment is "" or "." or ".." || Encoding.UTF8.GetByteCount(segment) > 255)
                return false;
        }
        return true;
    }

    private static bool HasControl(string value)
    {
        foreach (var letter in value)
            if (char.IsControl(letter))
                return true;
        return false;
    }

    private static bool IsDigest(string? hash)
    {
        if (hash?.Length != 64)
            return false;
        foreach (var digit in hash)
            if (digit is not (>= '0' and <= '9' or >= 'A' and <= 'F'))
                return false;
        return true;
    }

    private static LocalArchiveException Corrupt() => new(LocalArchiveFailure.Damaged);
}

internal sealed record LocalArchiveIndex(IReadOnlyDictionary<Guid, LocalArchiveProduct> Products,
    IReadOnlyDictionary<string, LocalArchivePackage> Entries, IReadOnlyDictionary<string, LocalArchiveFile> Files,
    IReadOnlyDictionary<string, int> Consumers, ArchiveFileReferences References);

internal enum LocalArchiveFailure
{
    Unavailable, DifferentArchive, ProviderOverlap, Busy, Damaged, FormatVersion, ArchiveTooLarge, CannotSave,
    OutsideArchive, UnsafeFile, MissingFile, UnsupportedInstaller, MissingPart, UnconfirmedParts,
    ChangedFile, AlreadyRegistered, DifferentPackage, UnknownProduct, InvalidDetails, ActiveInstallation, UnsupportedFileSystem, TargetExists, InsufficientSpace,
    AssignmentChanged, AssignmentReferenced
}

internal sealed class LocalArchiveException(LocalArchiveFailure failure, string? subject = null, Exception? inner = null)
    : IOException(failure.ToString(), inner)
{
    internal LocalArchiveFailure Failure { get; } = failure;
    internal string? Subject { get; } = subject;
}
