using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal enum GogInstallComponentState { Ready, Started, Applied, Failed, Skipped, Pending }

internal sealed record GogPreparedInstallPlan(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("base")] GogPreparedInstallComponent Base,
    [property: JsonPropertyName("dlc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogPreparedInstallComponent[]? Dlcs = null)
{
    internal bool IsValidFor(DownloadJob job) =>
        Version == 1 && job is { Store: DownloadStore.Gog, ArchiveDownload: null } &&
        Base?.IsValid == true && Base.Product == job.StoreGameId && Base.Platform == job.Platform &&
        Base.State is not (GogInstallComponentState.Skipped or GogInstallComponentState.Pending) &&
        Base.Revision == job.Revision && Base.Payload == job.PayloadRevision &&
        (Dlcs == null || Dlcs.Length <= 256 && Dlcs.All(part => part?.IsValid == true &&
            part.Product != Base.Product && part.Platform == Base.Platform) &&
            Dlcs.Select(part => part.Product).Distinct(StringComparer.Ordinal).Count() == Dlcs.Length);

    internal bool AppliesToBaseOnly => Dlcs is null or { Length: 0 };
    internal IEnumerable<GogPreparedInstallComponent> Components => (Dlcs ?? []).Prepend(Base);
}

internal sealed record GogPreparedInstallComponent(
    [property: JsonPropertyName("id")] string Product,
    [property: JsonPropertyName("os")] string Platform,
    [property: JsonPropertyName("rev")] string Revision,
    [property: JsonPropertyName("payload")] string Payload,
    [property: JsonPropertyName("a"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedArchiveSource? Archive = null,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedStagingSource? Staging = null,
    [property: JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GogPreparedInstaller? Installer = null,
    [property: JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    GogInstallComponentState State = GogInstallComponentState.Ready,
    [property: JsonPropertyName("done"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StoreInstallationReceipt? Completion = null)
{
    internal bool IsValid => GogInstallService.IsArchiveProductId(Product) && Platform is "linux" or "windows" &&
        (GogArchiveInstallCompletion.IsDigest(Revision) && GogArchiveInstallCompletion.IsDigest(Payload) ||
            State == GogInstallComponentState.Pending && Revision == "" && Payload == "" && Archive == null && Staging == null) &&
        (Archive != null || Staging != null || State is GogInstallComponentState.Pending or GogInstallComponentState.Skipped) &&
        (Archive == null || Archive.IsValid) &&
        (Staging == null || Staging.IsValid && Installer != null) &&
        (Installer == null || Installer.IsValid && GogInstallerArchive.GetRevision(CreatePackage(Installer)) == Revision) &&
        Enum.IsDefined(State) && (Completion == null || Completion.IsValid && Completion.Revision == Revision &&
            State == GogInstallComponentState.Applied);

    internal GogInstallerPackage CreatePackage(GogPreparedInstaller installer) =>
        new(Product, Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows,
            Product, installer.Version, installer.Parts.Select(part =>
                new GogInstallerDownloadFile("", part.Name, part.Size)
                {
                    Checksum = part.Md5 == null ? null : new(part.Size, part.Md5)
                }).ToArray())
        {
            Language = installer.Language, GroupId = installer.Group
        };
}

internal sealed record GogPreparedArchiveSource(
    [property: JsonPropertyName("id")] string Archive,
    [property: JsonPropertyName("g")] string Generation,
    [property: JsonPropertyName("b")] string Binding,
    [property: JsonPropertyName("dir")] string Directory)
{
    internal bool IsValid => Guid.TryParseExact(Archive, "N", out _) &&
        GogArchiveInstallCompletion.IsDigest(Generation) && GogArchiveInstallCompletion.IsDigest(Binding) &&
        GogArchiveManifestStore.IsRelativeDirectory(Directory);
}

internal sealed record GogPreparedStagingSource(
    [property: JsonPropertyName("owner")] Guid Owner,
    [property: JsonPropertyName("id")] Guid Evidence,
    [property: JsonPropertyName("b")] string Binding,
    [property: JsonPropertyName("try"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Attempt)
{
    internal bool IsValid => Owner != Guid.Empty && Evidence != Guid.Empty &&
        GogArchiveInstallCompletion.IsDigest(Binding) && Attempt >= 0;
}

internal sealed record GogPreparedInstaller(
    [property: JsonPropertyName("v")] string Version,
    [property: JsonPropertyName("lang"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Language,
    [property: JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Group,
    [property: JsonPropertyName("parts")] GogPreparedInstallerPart[] Parts)
{
    internal static GogPreparedInstaller Capture(GogInstallerPackage package) =>
        new(package.Version, package.Language, package.GroupId,
            package.Files.Select(file => new GogPreparedInstallerPart(file.FileName, file.ExpectedSize, file.Checksum?.Md5)).ToArray());

    internal bool IsValid => Version is { Length: <= 256 } && (Language == null || Language.Length <= 64) &&
        (Group == null || Group.Length <= 256) && Parts is { Length: > 0 and <= 256 } &&
        Parts.All(part => part?.IsValid == true) && Parts.Select(part => part.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Parts.Length;
}

internal sealed record GogPreparedInstallerPart(
    [property: JsonPropertyName("n")] string Name,
    [property: JsonPropertyName("s"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Size,
    [property: JsonPropertyName("m"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Md5)
{
    internal bool IsValid => Name is { Length: > 0 and <= 255 } && Name is not ("." or "..") &&
        Name.IndexOfAny(['/', '\\']) < 0 && !Name.Any(char.IsControl) &&
        (Size is null or > 0) && (Md5 == null || Md5.Length == 32 && Md5.All(Uri.IsHexDigit));
}
