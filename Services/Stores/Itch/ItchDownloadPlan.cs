using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Retromind.Helpers;
using Retromind.Services.Stores;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchDownloadPlan(long AccountId, Guid Session, long UploadId, long? BuildId,
    Guid TargetId, ulong TargetInode, uint DeviceMajor, uint DeviceMinor, string? RunnerId)
{
    internal const string RelativeRoot = "Library/itchio";
    private sealed record TargetMarker(Guid Id);
    internal bool IsValid => AccountId > 0 && Session != Guid.Empty && UploadId > 0 &&
                             (BuildId == null || BuildId > 0) && TargetId != Guid.Empty && TargetInode != 0 &&
                             (RunnerId == null || Retromind.Services.Downloads.DownloadQueueStore.IsIdentifier(RunnerId));

    internal static ItchDownloadPlan Create(string dataRoot, ItchPackageSelection selection, string? runnerId)
    {
        StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(dataRoot, "Library"));
        var target = StoreDirectoryDeletionHelper.PrepareDirectory(Path.Combine(dataRoot, RelativeRoot));
        var path = Path.Combine(target.Path, ".retromind-target.json");
        var marker = ItchPackageTransfer.ReadRecord<TargetMarker>(target, path);
        if (marker == null)
        {
            marker = new TargetMarker(Guid.NewGuid());
            ItchPackageTransfer.WriteRecord(target, path, marker);
        }
        var root = target.Entry;
        return new(selection.AccountId, selection.Session, selection.Upload.Id, selection.Upload.BuildId,
            marker.Id, root.Inode, root.DeviceMajor, root.DeviceMinor, runnerId);
    }

    internal StoreDirectoryDeletionHelper.DirectoryIdentity OpenTarget(string dataRoot)
    {
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(dataRoot, RelativeRoot));
        var entry = directory.Entry;
        if (entry.Inode != TargetInode || entry.DeviceMajor != DeviceMajor || entry.DeviceMinor != DeviceMinor ||
            ItchPackageTransfer.ReadRecord<TargetMarker>(directory, Path.Combine(directory.Path, ".retromind-target.json"))?.Id != TargetId)
            throw new ItchException(ItchFailure.TargetUnavailable);
        return directory;
    }
}

internal enum ItchUploadStatus
{
    Ready,
    ProbeRequired,
    External,
    UnknownStorage,
    MissingBuild,
    InconsistentBuild,
    BuildUnavailable,
    Demo,
    Extra,
    Preorder,
    UnsupportedPlatform,
    UnsupportedFormat,
    ArchiveReaderUnavailable,
    FormatUnverified,
    Unavailable
}

internal sealed partial record ItchUpload(long Id, long? BuildId, string Filename, long Size, string? Version,
    bool Linux, bool Windows, ItchUploadStatus Status, string? DisplayName = null, string? ChannelName = null,
    string? Host = null, bool Mac = false, bool Android = false)
{
    internal DateTimeOffset? CreatedAt { get; init; }
    internal Version? VersionOrder { get; init; }
    internal bool Prerelease { get; init; }
    internal bool Supported => Status == ItchUploadStatus.Ready;
    internal bool CanTransfer => Status is ItchUploadStatus.Ready or ItchUploadStatus.ProbeRequired;
    internal string? Label => DisplayName ?? (Filename.Contains('.') ? Filename : ChannelName) ??
                              (Filename.Length > 0 ? Filename : null);

    internal static ItchUpload Parse(JsonElement item)
    {
        var build = ItchJson.Field(item, "build");
        var nestedBuild = ItchJson.Number(build, "id");
        var advertisedBuild = ItchJson.Number(item, "buildId");
        var buildId = nestedBuild > 0 ? nestedBuild : advertisedBuild;
        var storage = ItchJson.Text(item, "storage");
        var filename = ReadLabel(item, "filename") ?? "";
        var platforms = ItchJson.Field(item, "platforms");
        var linux = HasPlatform(platforms, "linux");
        var windows = HasPlatform(platforms, "windows");
        var archiveFiles = ItchJson.Items(build, "files");
        var completeArchive = archiveFiles.FirstOrDefault(file =>
            ItchJson.Text(file, "type") == "archive" &&
            ItchJson.Text(file, "subType") is null or "" or "default" &&
            ItchJson.Text(file, "state") is null or "" or "uploaded");
        var size = ItchJson.Number(item, "size");
        if (size <= 0)
            size = ItchJson.Number(completeArchive, "size");

        var format = ItchArchiveReader.FromName(filename);
        var userVersion = ReadLabel(build, "userVersion");
        var (versionOrder, prerelease) = ParseVersion(userVersion, filename);
        var status = storage switch
        {
            "external" => ItchUploadStatus.External,
            not ("hosted" or "build") => ItchUploadStatus.UnknownStorage,
            _ when ItchJson.Field(item, "demo").ValueKind == JsonValueKind.True => ItchUploadStatus.Demo,
            _ when ItchJson.Text(item, "type") is not (null or "" or "default") => ItchUploadStatus.Extra,
            _ when ItchJson.Field(item, "preorder").ValueKind == JsonValueKind.True => ItchUploadStatus.Preorder,
            _ when !linux && !windows => ItchUploadStatus.UnsupportedPlatform,
            "build" when buildId <= 0 => ItchUploadStatus.MissingBuild,
            "build" when nestedBuild > 0 && advertisedBuild > 0 && nestedBuild != advertisedBuild ||
                         ItchJson.Number(build, "uploadId") is > 0 and var buildUpload &&
                         buildUpload != ItchJson.Number(item, "id") => ItchUploadStatus.InconsistentBuild,
            "hosted" when buildId > 0 => ItchUploadStatus.InconsistentBuild,
            "build" when ItchJson.Text(build, "state") is not (null or "" or "completed") ||
                         archiveFiles.Length != 0 && completeArchive.ValueKind == JsonValueKind.Undefined =>
                ItchUploadStatus.BuildUnavailable,
            "build" => ItchUploadStatus.Ready,
            _ when ItchArchiveReader.RequiresReader(format) && !ItchArchiveReader.IsAvailable(format) => ItchUploadStatus.ArchiveReaderUnavailable,
            _ when format != ItchArchiveFormat.Unknown => ItchUploadStatus.Ready,
            _ => ItchUploadStatus.ProbeRequired
        };
        return new(ItchJson.Number(item, "id"), buildId > 0 ? buildId : null, filename, size,
            userVersion ?? (buildId > 0 && ItchJson.Number(build, "version") is > 0 and var version
                ? version.ToString(CultureInfo.InvariantCulture) : null),
            linux, windows, status, ReadLabel(item, "displayName"), ReadLabel(item, "channelName"),
            ReadHost(item), HasPlatform(platforms, "osx"), HasPlatform(platforms, "android"))
        {
            VersionOrder = versionOrder,
            Prerelease = prerelease,
            CreatedAt = ItchJson.Field(item, "createdAt") is { ValueKind: JsonValueKind.String } created &&
                        created.TryGetDateTimeOffset(out var timestamp) ? timestamp : null
        };
    }

    private static (Version? Number, bool Prerelease) ParseVersion(string? userVersion, string filename)
    {
        var version = userVersion != null ? PublishedVersion().Match(userVersion) : VersionInFilename().Match(filename);
        if (!version.Success)
            return (null, false);
        var number = version.Groups["number"].Value.Replace('_', '.');
        if (!number.Contains('.'))
            number += ".0";
        return System.Version.TryParse(number, out var parsed)
            ? (new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0), Math.Max(parsed.Revision, 0)),
                version.Groups["prerelease"].Success)
            : (null, false);
    }

    [GeneratedRegex(@"^[vV]?(?<number>[0-9]{1,6}(?:[._][0-9]{1,6}){0,3})(?<prerelease>-[a-zA-Z0-9.-]+)?(?:\+[a-zA-Z0-9.-]+)?$")]
    private static partial Regex PublishedVersion();

    // Compare version-shaped filename tokens with an explicit v marker, a platform suffix or an archive suffix.
    [GeneratedRegex(@"(?:^|[-_ .])(?<![0-9][._])(?:v(?<number>[0-9]{1,3}(?:[._][0-9]{1,3}){1,3})(?=[._ -])|(?<number>[0-9]{1,3}(?:[._][0-9]{1,3}){1,3})(?=[-_ ](?:linux|windows)(?:[._ (-]|$)|\.(?:zip|tar(?:\.gz|\.xz|\.bz2)?|tgz|tbz2|txz|7z|rar)\z))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionInFilename();

    internal static string? ReadDisplayLabel(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl) &&
        !value.Contains("://", StringComparison.Ordinal) ? value.Trim() : null;

    private static string? ReadLabel(JsonElement item, string name) => ReadDisplayLabel(ItchJson.Text(item, name));

    private static string? ReadHost(JsonElement item)
    {
        var host = ReadLabel(item, "host");
        return host != null && Uri.CheckHostName(host) == UriHostNameType.Dns ? host : null;
    }

    private static bool HasPlatform(JsonElement item, string platform) =>
        ItchJson.Field(item, platform).ValueKind == JsonValueKind.True || !string.IsNullOrEmpty(ItchJson.Text(item, platform));
}

internal sealed record ItchPackageSelection(long AccountId, Guid Session, ItchUpload Upload, string Platform);
internal sealed record ItchPackageList(long AccountId, Guid Session, bool RequiresClaim, ItchUpload[] Uploads, Uri? StorePage);
