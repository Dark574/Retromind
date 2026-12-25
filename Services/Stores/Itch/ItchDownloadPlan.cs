using System;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Itch;

internal sealed record ItchDownloadPlan(long AccountId, Guid Session, long? UploadId, long? BuildId,
    Guid TargetId, ulong TargetInode, uint DeviceMajor, uint DeviceMinor, string? RunnerId, string? InstallPath = null, bool ChooseLaunchTarget = false, bool SharedStagingOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchLocalPackageSource? LocalSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ExternalDownload = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchReplacement? Replacement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveOrder? Archive = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchivedSource? ArchivedSource = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ItchArchiveOffer? SelectedOffer = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RunnerSelected = false)
{
    internal const string RelativeRoot = "Library/itchio";
    private const string TargetMarkerName = ".retromind-target.json";
    private sealed record TargetMarker(Guid Id);
    internal DownloadKind JobKind => Archive?.Only == true ? DownloadKind.OfflineInstaller :
        Replacement == null ? DownloadKind.Installation : DownloadKind.Update;
    internal bool IsValid => (SelectedOffer == null || SelectedOffer.IsValid) && (AccountId > 0 && Session != Guid.Empty ||
                             AccountId == 0 && Session == Guid.Empty &&
                             (ArchivedSource != null || LocalSource != null && (Replacement != null || Archive?.Only == true || UploadId == null && BuildId == null))) && (UploadId > 0 || UploadId == null && OfflineManual) &&
                             (BuildId == null || BuildId > 0 && UploadId > 0) &&
                             (Archive?.Only == true ? SharedStagingOnly && TargetId == Guid.Empty && TargetInode == 0 &&
                                InstallPath == null && Replacement == null && RunnerId == null && !RunnerSelected : TargetId != Guid.Empty && TargetInode != 0) &&
                             (Archive == null || Archive.IsValid && SharedStagingOnly && (Replacement == null || Replacement.RetainedFiles) &&
                                (!Archive.Import || Archive.Only && LocalSource != null) &&
                                (Archive.Validator == null || BuildId == null && LocalSource == null && !ExternalDownload) &&
                                (Archive.Cleanup == null || BuildId > 0 && LocalSource == null && !ExternalDownload) &&
                                (Archive.Update == null || Archive.Update.Variant.Upload == UploadId && Archive.Update.Offer?.Build == BuildId && LocalSource == null && !ExternalDownload) &&
                                (Archive.Association == null || Archive.Association.UploadId == UploadId && Archive.Association.BuildId == BuildId)) &&
                             (RunnerId == null || Retromind.Services.Downloads.DownloadQueueStore.IsIdentifier(RunnerId)) &&
                             (InstallPath == null || IsValidStoredPath(InstallPath)) &&
                             (Replacement == null || InstallPath != null && SharedStagingOnly && Replacement.IsValid(UploadId, BuildId)) &&
                             (!ExternalDownload || BuildId == null && LocalSource == null && SharedStagingOnly) &&
                             (LocalSource == null || SharedStagingOnly && LocalSource.IsValid) &&
                             (ArchivedSource == null || ArchivedSource.IsValid && AccountId == 0 && Session == Guid.Empty &&
                                SharedStagingOnly && Archive == null && LocalSource == null && !ExternalDownload);

    internal bool OfflineManual => AccountId == 0 && Session == Guid.Empty &&
        (Archive?.Import == true || ArchivedSource?.Origin == ItchArchiveOrigin.Manual ||
            LocalSource != null && (Replacement != null || UploadId == null && BuildId == null));

    internal bool ValidProduct(string? product) => ItchArchiveMetadata.IsProductKey(product) &&
        (ItchArchiveMetadata.ProviderId(product) != null || OfflineManual) &&
        (Archive?.Import != true || Archive.Association != null || ItchArchiveMetadata.ProviderId(product) != null) &&
        (Archive?.Update == null || Archive.Update.Variant.Product == product) &&
        (ArchivedSource?.Product == null || ArchivedSource.Product == product ||
            ArchivedSource.Origin == ItchArchiveOrigin.Manual && ArchivedSource.AssociatedGame != null &&
            ArchivedSource.AssociatedGame == ItchArchiveMetadata.ProviderId(product));

    internal string GetInstallPath(string gameId) => InstallPath ?? $"{RelativeRoot}/game-{gameId}";

    internal bool HasSameDestination(ItchDownloadPlan other, string gameId, string otherGameId) =>
        Archive?.Only != true && other.Archive?.Only != true &&
        TargetInode == other.TargetInode && DeviceMajor == other.DeviceMajor && DeviceMinor == other.DeviceMinor &&
        FileSystemPathIdentity.Equals(Path.GetFileName(GetInstallPath(gameId)), Path.GetFileName(other.GetInstallPath(otherGameId)));

    internal ItchArchiveOffer? SourceOffer => Archive?.Offer ?? SelectedOffer;

    internal string? TechnicalSourceKey(string product, string platform)
    {
        if (Archive?.Import == true || LocalSource != null || UploadId == null || ExternalDownload ||
            ArchivedSource != null || SourceOffer is not { } offer)
            return null;
        return StoreInstallationReceipt.Hash(JsonSerializer.Serialize(new
        {
            product, UploadId, platform, offer.Channel, Architecture = offer.Architecture(platform),
            BuildId,
            Size = BuildId == null ? offer.CatalogLength : null,
            Date = BuildId == null ? offer.UpdatedAt : null,
            Filename = BuildId == null ? offer.Filename : null
        }));
    }

    internal string? ArchiveVariantKey(string product, string platform) =>
        Archive != null && SourceOffer is { } offer && UploadId != null
            ? StoreInstallationReceipt.Hash(JsonSerializer.Serialize(new
                { product, UploadId, platform, offer.Channel, Architecture = offer.Architecture(platform),
                    BuildId, Archive.Target.Path, Archive.Target.Id, Archive.Target.Inode, Archive.Target.FileSystem }))
            : null;

    internal string? ArchiveSourceKey(string product, string platform) =>
        Archive != null && TechnicalSourceKey(product, platform) is { } source
            ? StoreInstallationReceipt.Hash(JsonSerializer.Serialize(new
                { source, Archive.Target.Path, Archive.Target.Id, Archive.Target.Inode, Archive.Target.FileSystem }))
            : null;

    internal static ItchDownloadPlan ForArchive(ItchPackageSelection selection, ItchArchiveOrder archive) =>
        new(selection.AccountId, selection.Session, selection.Upload.Id, selection.Upload.BuildId,
            Guid.Empty, 0, 0, 0, null, SharedStagingOnly: true, Archive: archive);

    private static bool IsValidStoredPath(string path) => path.Length is > 0 and <= 4096 &&
        path.Trim() == path && !path.Any(char.IsControl) && !path.Contains('\\') &&
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).All(part => part is not ("." or "..")) &&
        IsInstallName(Path.GetFileName(path));

    private static bool IsInstallName(string name) => !string.IsNullOrWhiteSpace(name) &&
        !name.StartsWith('.') && !name.EndsWith(' ') && !name.EndsWith('.') && !name.Contains(':');

    internal static string SuggestInstallPath(string parent, string title, string gameId, Func<string, bool>? reserved = null)
    {
        var name = SanitizeInstallName(title, gameId);
        for (var index = 1; index <= 1000; index++)
        {
            var candidate = Path.Combine(parent, index == 1 ? name : $"{name} ({index})");
            if (LinuxFileSystemHelper.ReadEntryIdentity(candidate) == null && reserved?.Invoke(candidate) != true)
                return candidate;
        }
        throw new ItchException(ItchFailure.TargetOccupied);
    }

    internal static string SanitizeInstallName(string title, string gameId, int maxBytes = 0)
    {
        var name = new string(title.Select(character => char.IsControl(character) || character is '/' or '\\' or ':' or
            '<' or '>' or '"' or '|' or '?' or '*' ? '_' : character).ToArray());
        if (maxBytes == 0) name = new string(name.Take(60).ToArray());
        name = name.Trim(' ', '.');
        while (maxBytes > 0 && System.Text.Encoding.UTF8.GetByteCount(name) > maxBytes)
            name = name[..(name.Length - (name.Length >= 2 && char.IsSurrogatePair(name, name.Length - 2) ? 2 : 1))];
        name = name.TrimEnd(' ', '.');
        return IsInstallName(name) ? name : $"game-{gameId}";
    }

    internal static ItchDownloadPlan Create(string dataRoot, ItchPackageSelection selection, string? runnerId,
        string? installPath = null, bool preferPortablePath = true,
        StoreDirectoryDeletionHelper.DirectoryIdentity? selectedParent = null, ItchReplacement? replacement = null,
        string? storedReplacementPath = null)
    {
        var defaultRoot = Path.Combine(dataRoot, RelativeRoot);
        if (installPath != null)
            installPath = Path.TrimEndingDirectorySeparator(installPath);
        if (installPath != null && (!Path.IsPathFullyQualified(installPath) || !IsValidStoredPath(installPath)))
            throw new ItchException(ItchFailure.TargetUnavailable);
        installPath = installPath == null ? null : Path.GetFullPath(installPath);
        if (storedReplacementPath != null && (replacement == null || installPath == null ||
            !StoreInstallPathHelper.TryResolveStoredPath(storedReplacementPath, out var resolved, dataRoot) ||
            !FileSystemPathIdentity.Equals(resolved, installPath)))
            throw new ItchException(ItchFailure.TargetUnavailable);
        var parent = installPath == null ? defaultRoot : Path.GetDirectoryName(installPath)!;
        StoreDirectoryDeletionHelper.DirectoryIdentity target;
        if (selectedParent is { } previouslySelected && FileSystemPathIdentity.Equals(previouslySelected.Path, parent))
        {
            previouslySelected.Verify();
            target = previouslySelected;
        }
        else if (FileSystemPathIdentity.Equals(parent, defaultRoot) && LinuxFileSystemHelper.ReadEntryIdentity(parent) == null)
        {
            var library = StoreDirectoryDeletionHelper.CaptureDirectory(Path.Combine(dataRoot, "Library"));
            using var handle = new LinuxFileSystemHelper.DirectoryHandle(library.Path, library.Entry);
            using var child = handle.CreateChildDirectory("itchio");
            handle.Flush();
            target = new(parent, child.Identity);
        }
        else
        {
            target = StoreDirectoryDeletionHelper.CaptureDirectory(parent);
        }

        using var root = new LinuxFileSystemHelper.DirectoryHandle(target.Path, target.Entry);
        if (installPath != null)
        {
            var existing = root.ReadEntry(Path.GetFileName(installPath), out _);
            if (replacement == null ? existing != null : existing is not { IsDirectory: true } ||
                existing.Value.Inode != replacement.Inode || existing.Value.MountId != root.Identity.MountId)
                throw new ItchException(ItchFailure.TargetOccupied);
        }
        var marker = ReadTargetMarker(root) ?? CreateTargetMarker(root);
        target.Verify();
        var entry = target.Entry;
        var storedPath = storedReplacementPath ?? (installPath == null ? null : StoreInstallPathHelper.ToStoredPath(installPath, preferPortablePath, dataRoot));
        return new(selection.AccountId, selection.Session, selection.Upload.Id, selection.Upload.BuildId,
            marker.Id, entry.Inode, entry.DeviceMajor, entry.DeviceMinor, runnerId, storedPath, SharedStagingOnly: true,
            Replacement: replacement, SelectedOffer: selection.AccountId > 0 ? ItchArchiveOffer.From(selection.Upload) : null);
    }

    private static TargetMarker? ReadTargetMarker(LinuxFileSystemHelper.DirectoryHandle parent)
    {
        var entry = parent.ReadRegularFile(TargetMarkerName);
        if (entry == null)
            return null;
        using var file = parent.OpenRegularFile(TargetMarkerName, FileMode.Open, FileAccess.Read, entry, out _);
        if (file.Length is <= 0 or > 1024)
            throw new ItchException(ItchFailure.Storage);
        try
        {
            var marker = JsonSerializer.Deserialize<TargetMarker>(file);
            return marker != null && marker.Id != Guid.Empty ? marker : throw new ItchException(ItchFailure.Storage);
        }
        catch (JsonException)
        {
            throw new ItchException(ItchFailure.Storage);
        }
    }

    private static TargetMarker CreateTargetMarker(LinuxFileSystemHelper.DirectoryHandle parent)
    {
        var marker = new TargetMarker(Guid.NewGuid());
        var temporary = $".retromind-target-{Guid.NewGuid():N}.tmp";
        LinuxFileSystemHelper.EntryIdentity? entry = null;
        try
        {
            using (var file = parent.OpenRegularFile(temporary, FileMode.CreateNew, FileAccess.Write, null, out var created))
            {
                entry = created;
                JsonSerializer.Serialize(file, marker);
                file.Flush(flushToDisk: true);
            }
            try
            {
                parent.PublishNew(temporary, entry.Value, TargetMarkerName);
                entry = null;
            }
            catch (IOException) when (parent.ReadRegularFile(TargetMarkerName) != null)
            {
                marker = ReadTargetMarker(parent) ?? throw new ItchException(ItchFailure.TargetUnavailable);
            }
            parent.Flush();
            return marker;
        }
        finally
        {
            if (entry is { } created)
                parent.RemoveTemporary(temporary, created);
        }
    }

    internal StoreDirectoryDeletionHelper.DirectoryIdentity OpenTarget(string dataRoot)
    {
        var storedParent = InstallPath == null ? RelativeRoot : Path.GetDirectoryName(InstallPath);
        if (!StoreInstallPathHelper.TryResolveStoredPath(string.IsNullOrEmpty(storedParent) ? "." : storedParent,
                out var fullPath, dataRoot))
            throw new ItchException(ItchFailure.TargetUnavailable);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(fullPath);
        var entry = directory.Entry;
        if (entry.Inode != TargetInode || entry.DeviceMajor != DeviceMajor || entry.DeviceMinor != DeviceMinor)
            throw new ItchException(ItchFailure.TargetUnavailable);
        using var parent = new LinuxFileSystemHelper.DirectoryHandle(directory.Path, entry);
        if (ReadTargetMarker(parent)?.Id != TargetId)
            throw new ItchException(ItchFailure.TargetUnavailable);
        directory.Verify();
        return directory;
    }
}

internal sealed record ItchReplacement(Guid PreviousJob, string PreviousSha256, ulong Inode, long? Upload, long? Build,
    string? Channel, bool ConfirmedOlder = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RetainedFiles = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ConfirmedNewer = false)
{
    internal bool IsValid(long? selectedUpload, long? selectedBuild) => PreviousJob != Guid.Empty && Inode != 0 && Upload is null or > 0 &&
        (Build == null || Upload > 0) &&
        ItchPackageTransfer.IsValidHash(PreviousSha256) &&
        (Channel == null || ItchUpload.ReadDisplayLabel(Channel) == Channel) &&
        (RetainedFiles || (Upload == null ? Build == null && (selectedUpload == null || ConfirmedOlder) : Build is { } old ? old > 0 && Upload == selectedUpload && selectedBuild is { } build &&
            (build >= old || ConfirmedOlder || ConfirmedNewer) : selectedBuild == null && (Upload == selectedUpload || ConfirmedOlder)));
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

internal sealed partial record ItchUpload(long? Id, long? BuildId, string Filename, long Size, string? Version,
    bool Linux, bool Windows, ItchUploadStatus Status, string? DisplayName = null, string? ChannelName = null,
    string? Host = null, bool Mac = false, bool Android = false, bool Html = false)
{
    internal ItchLaunchHint[]? LaunchTargets { get; init; }
    internal string? Storage { get; init; }
    internal string? DeveloperVersion { get; init; }
    internal string? LinuxArchitecture { get; init; }
    internal string? WindowsArchitecture { get; init; }
    internal long? BuildNumber { get; init; }
    internal long? ParentBuildId { get; init; }
    internal DateTimeOffset? CreatedAt { get; init; }
    internal DateTimeOffset? UpdatedAt { get; init; }
    internal Version? VersionOrder { get; init; }
    internal bool Prerelease { get; init; }
    internal bool MatchesPlatform(string platform) => platform switch
    {
        "linux" => Linux,
        "windows" => Windows,
        ItchPlatform.Browser => Html,
        _ => false
    };
    internal bool Supported => Status == ItchUploadStatus.Ready;
    internal bool CanTransfer => Status is ItchUploadStatus.Ready or ItchUploadStatus.ProbeRequired;
    internal bool CanProbeExternal => Status == ItchUploadStatus.External && (Linux || Windows || Html) && BuildId == null &&
                                     !ItchExternalHttp.RequiresBrowser(Host);
    internal bool CanUseLocalPackage => (Linux || Windows || Html) && Status is
        ItchUploadStatus.Ready or ItchUploadStatus.ProbeRequired or ItchUploadStatus.External or
        ItchUploadStatus.BuildUnavailable or ItchUploadStatus.UnsupportedFormat or
        ItchUploadStatus.ArchiveReaderUnavailable or ItchUploadStatus.FormatUnverified;
    internal string? Label => DisplayName ?? (Filename.Contains('.') ? Filename : ChannelName) ??
                              (Filename.Length > 0 ? Filename : null);

    internal ItchUpload? ForHistoricalBuild(JsonElement build)
    {
        var id = ItchJson.Number(build, "id");
        if (Storage != "build" || id <= 0 || ItchJson.Number(build, "uploadId") != Id ||
            ItchJson.Text(build, "state") != "completed")
            return null;
        var files = ItchJson.Items(build, "files");
        var full = ArchiveFile(files);
        if (files.Length != 0 && full.ValueKind == JsonValueKind.Undefined)
            return null;
        var version = ReadLabel(build, "userVersion");
        var (number, prerelease) = ParseVersion(version, "");
        return this with
        {
            BuildId = id,
            DeveloperVersion = version,
            BuildNumber = PositiveNumber(build, "version"),
            ParentBuildId = PositiveNumber(build, "parentBuildId"),
            Size = ItchJson.Number(full, "size"),
            Version = version ?? (ItchJson.Number(build, "version") is > 0 and var buildNumber
                ? buildNumber.ToString(CultureInfo.InvariantCulture) : null),
            VersionOrder = number,
            Prerelease = prerelease,
            LaunchTargets = null,
            Status = ItchUploadStatus.Ready
        };
    }

    internal static ItchUpload Parse(JsonElement item) => Parse(item, false);

    internal static ItchUpload Parse(JsonElement item, bool browserGame)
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
        var uploadType = ItchJson.Text(item, "type");
        var hints = ItchLaunchHint.Parse(item);
        var html = uploadType == "html" || HasPlatform(platforms, "html") ||
            hints?.Any(hint => hint.Flavor == ItchPlatform.Browser && !hint.Helper) == true ||
            browserGame && uploadType is null or "" or "default" && !linux && !windows &&
            !HasPlatform(platforms, "osx") && !HasPlatform(platforms, "android");
        var archiveFiles = ItchJson.Items(build, "files");
        var completeArchive = ArchiveFile(archiveFiles);
        var size = ItchJson.Number(item, "size");
        if (size <= 0)
            size = ItchJson.Number(completeArchive, "size");

        var format = ItchArchiveReader.FromName(filename);
        var userVersion = ReadLabel(build, "userVersion");
        var (versionOrder, prerelease) = ParseVersion(userVersion, filename);
        var status = storage switch
        {
            "external" when ItchJson.Field(item, "demo").ValueKind == JsonValueKind.True => ItchUploadStatus.Demo,
            "external" when ItchJson.Field(item, "preorder").ValueKind == JsonValueKind.True => ItchUploadStatus.Preorder,
            "external" when uploadType is not (null or "" or "default" or "html") => ItchUploadStatus.Extra,
            "external" => ItchUploadStatus.External,
            not ("hosted" or "build") => ItchUploadStatus.UnknownStorage,
            _ when ItchJson.Field(item, "demo").ValueKind == JsonValueKind.True => ItchUploadStatus.Demo,
            _ when uploadType is not (null or "" or "default" or "html") => ItchUploadStatus.Extra,
            _ when ItchJson.Field(item, "preorder").ValueKind == JsonValueKind.True => ItchUploadStatus.Preorder,
            _ when !linux && !windows && !html => ItchUploadStatus.UnsupportedPlatform,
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
            ReadHost(item), HasPlatform(platforms, "osx"), HasPlatform(platforms, "android"), html)
        {
            LaunchTargets = hints,
            Storage = storage,
            DeveloperVersion = userVersion,
            LinuxArchitecture = ReadArchitecture(platforms, "linux"),
            WindowsArchitecture = ReadArchitecture(platforms, "windows"),
            BuildNumber = PositiveNumber(build, "version"),
            ParentBuildId = PositiveNumber(build, "parentBuildId"),
            VersionOrder = versionOrder,
            Prerelease = prerelease,
            CreatedAt = ReadDate(item, "createdAt"),
            UpdatedAt = ReadDate(item, "updatedAt")
        };
    }

    private static long? PositiveNumber(JsonElement item, string field) =>
        ItchJson.Number(item, field) is > 0 and var value ? value : null;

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

    private static JsonElement ArchiveFile(JsonElement[] files) => files.FirstOrDefault(file =>
        ItchJson.Text(file, "type") == "archive" && ItchJson.Text(file, "subType") is null or "" or "default" &&
        ItchJson.Text(file, "state") is null or "" or "uploaded");

    private static DateTimeOffset? ReadDate(JsonElement item, string name) =>
        ItchJson.Field(item, name) is { ValueKind: JsonValueKind.String } date && date.TryGetDateTimeOffset(out var value)
            ? value : null;

    private static string? ReadHost(JsonElement item)
    {
        var host = ReadLabel(item, "host");
        return host != null && Uri.CheckHostName(host) == UriHostNameType.Dns ? host : null;
    }

    private static string? ReadArchitecture(JsonElement item, string platform) =>
        ItchJson.Text(item, platform) is ("all" or "386" or "amd64") and var architecture ? architecture : null;

    private static bool HasPlatform(JsonElement item, string platform) =>
        ItchJson.Field(item, platform).ValueKind == JsonValueKind.True || !string.IsNullOrEmpty(ItchJson.Text(item, platform));
}

internal sealed record ItchPackageSelection(long AccountId, Guid Session, ItchUpload Upload, string Platform);
internal sealed record ItchPackageList(long AccountId, Guid Session, bool RequiresClaim, ItchUpload[] Uploads, Uri? StorePage,
    bool HistoryUnavailable = false);
