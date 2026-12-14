using System;
using System.IO;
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

internal sealed record ItchUpload(long Id, long? BuildId, string Filename, long Size, string? Version,
    bool Linux, bool Windows, bool Supported, bool Demo, bool Extra)
{
    internal static ItchUpload Parse(JsonElement item)
    {
        var build = ItchJson.Field(item, "build");
        var buildId = ItchJson.Number(build, "id");
        if (buildId <= 0)
            buildId = ItchJson.Number(item, "buildId");
        var storage = ItchJson.Text(item, "storage");
        var filename = ItchJson.Text(item, "filename") ?? "";
        var platforms = ItchJson.Field(item, "platforms");
        var linux = HasPlatform(platforms, "linux");
        var windows = HasPlatform(platforms, "windows");
        var demo = ItchJson.Field(item, "demo").ValueKind == JsonValueKind.True;
        var extra = ItchJson.Text(item, "type") is not (null or "" or "default");
        var supported = !extra && !demo && (linux || windows) &&
            ItchJson.Field(item, "preorder").ValueKind != JsonValueKind.True &&
            (storage == "build" && buildId > 0 ||
             storage == "hosted" && buildId == 0 && (filename.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                 filename.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
                 filename.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)));
        return new(ItchJson.Number(item, "id"), buildId > 0 ? buildId : null, filename, ItchJson.Number(item, "size"),
            ItchJson.Text(build, "userVersion") ?? (buildId > 0 && ItchJson.Number(build, "version") is > 0 and var version
                ? version.ToString(System.Globalization.CultureInfo.InvariantCulture) : null),
            linux, windows, supported, demo, extra);
    }

    private static bool HasPlatform(JsonElement item, string platform) =>
        ItchJson.Field(item, platform).ValueKind == JsonValueKind.True || !string.IsNullOrEmpty(ItchJson.Text(item, platform));
}

internal sealed record ItchPackageSelection(long AccountId, Guid Session, ItchUpload Upload, string Platform);
internal sealed record ItchPackageList(long AccountId, Guid Session, bool RequiresClaim, ItchUpload[] Uploads, Uri? StorePage);
