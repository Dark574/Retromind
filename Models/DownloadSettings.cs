using System;
using System.Text.Json.Serialization;

namespace Retromind.Models;

public enum AutomaticUpdateMode
{
    Disabled,
    DownloadOnly,
    DownloadAndInstall
}

public enum GogInstallerRetention { KeepAll, RemoveSuperseded }

public enum GameplayDownloadMode { Continue, PauseForAll, PauseForSelected }

public enum GogUpdateInterval
{
    Hours3 = 3,
    Hours6 = 6,
    Hours12 = 12,
    Hours24 = 24,
    Hours48 = 48,
    Days7 = 168
}

public sealed record DownloadSettings
{
    public AutomaticUpdateMode AutomaticUpdates { get; init; } = AutomaticUpdateMode.Disabled;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GameplayDownloadMode GameplayDownloads { get; init; }
    public GogUpdateInterval GogUpdateCheckInterval { get; init; } = GogUpdateInterval.Hours24;
    public bool LimitToTimeWindow { get; init; }
    public TimeOnly WindowStart { get; init; } = new(0, 0);
    public TimeOnly WindowEnd { get; init; } = new(6, 0);
    public decimal MegabytesPerSecond { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItchArchiveDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ItchArchiveIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ulong ItchArchiveInode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ItchArchiveFileSystem { get; init; }
    public string? GogArchiveDirectory { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GogArchiveIdentity { get; init; }
    public bool KeepGogInstallers { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public GogInstallerRetention GogRetention { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? GogCleanupConsent { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GogCleanupArchiveId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GogCleanupFileSystem { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GogCleanupNewProfileDefault { get; init; }

    internal static GogUpdateInterval NormalizeGogUpdateInterval(GogUpdateInterval interval) =>
        Enum.IsDefined(interval) ? interval : GogUpdateInterval.Hours24;

    internal Guid? CleanupConsentFor(string archiveId) =>
        GogRetention == GogInstallerRetention.RemoveSuperseded && GogCleanupArchiveId == archiveId &&
        GogCleanupConsent is { } consent && consent != Guid.Empty ? consent : null;

    internal DownloadSettings ProtectExistingInstallers() => this with
    {
        GogRetention = GogInstallerRetention.KeepAll, GogCleanupConsent = null,
        GogCleanupArchiveId = null, GogCleanupFileSystem = null, GogCleanupNewProfileDefault = false
    };

    internal DownloadSettings AllowFutureCleanup(string archiveId, string? fileSystem = null) => this with
    {
        GogRetention = GogInstallerRetention.RemoveSuperseded, GogCleanupConsent = Guid.NewGuid(),
        GogCleanupArchiveId = archiveId, GogCleanupFileSystem = fileSystem, GogCleanupNewProfileDefault = false
    };

    internal long BytesPerSecond => MegabytesPerSecond <= 0
        ? 0
        : (long)Math.Max(1, Math.Min(MegabytesPerSecond, 100_000) * 1_000_000);
}
