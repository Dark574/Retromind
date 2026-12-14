using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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
    FormatUnverified,
    Unavailable
}

internal sealed record ItchUpload(long Id, long? BuildId, string Filename, long Size, string? Version,
    bool Linux, bool Windows, ItchUploadStatus Status, string? DisplayName = null, string? ChannelName = null,
    string? Host = null, bool Mac = false, bool Android = false)
{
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
            _ when HasSupportedExtension(filename) => ItchUploadStatus.Ready,
            _ => ItchUploadStatus.ProbeRequired
        };
        return new(ItchJson.Number(item, "id"), buildId > 0 ? buildId : null, filename, size,
            ReadLabel(build, "userVersion") ?? (buildId > 0 && ItchJson.Number(build, "version") is > 0 and var version
                ? version.ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
            linux, windows, status, ReadLabel(item, "displayName"), ReadLabel(item, "channelName"),
            ReadHost(item), HasPlatform(platforms, "osx"), HasPlatform(platforms, "android"));
    }

    private static bool HasSupportedExtension(string name) =>
        name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
        name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase);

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
