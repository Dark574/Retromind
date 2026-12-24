using System;
using System.Text.Json.Serialization;
using System.IO;

namespace Retromind.Models;

public enum AutomaticUpdateMode
{
    Disabled,
    DownloadOnly,
    DownloadAndInstall
}

public enum GogInstallerRetention { KeepAll, RemoveSuperseded }

public sealed record GogCleanupConfirmation(Guid Consent, string? Directory, string Identity, string? FileSystem, string Medium);

public sealed record ItchCleanupConfirmation(Guid Consent, string Directory, Guid Archive, ulong Inode, string FileSystem, string? Position);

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
    // Fixed names form the on-disk contract, independent of UI language.
    internal const string DefaultGameArchiveRoot = "Spielearchiv";
    internal const string GogArchiveFolder = "GOG";
    internal const string ItchArchiveFolder = "itch.io";
    internal const string LocalArchiveFolder = "Lokal";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GameArchiveDisabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DownloadManagerDisabled { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FirstArchiveInstallHintPending { get; init; }

    internal static DownloadSettings ForNewProfile() => new()
    {
        GameArchiveDisabled = true,
        FirstArchiveInstallHintPending = true
    };

    internal bool EffectiveKeepGogInstallers => !GameArchiveDisabled && KeepGogInstallers;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameArchiveRoot { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GameArchivePosition { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int GameArchiveMountDepth { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? LocalArchiveIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ArchiveRemovalLimited { get; init; }

    internal string? EffectiveGogArchiveDirectory => GameArchiveRoot is { } root
        ? Path.Combine(root, GogArchiveFolder) : GogArchiveDirectory;
    internal string? EffectiveItchArchiveDirectory => GameArchiveRoot is { } root
        ? Path.Combine(root, ItchArchiveFolder) : ItchArchiveDirectory;
    internal string EffectiveLocalArchiveDirectory => Path.Combine(GameArchiveRoot ?? DefaultGameArchiveRoot, LocalArchiveFolder);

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ItchCleanupConfirmation? ItchCleanupApproval { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GogCleanupConfirmation? GogCleanupExplicitConfirmation { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? GogImportedCleanupConsent { get; init; }
    // Older profiles used this flag before the archive folder was confirmed.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GogCleanupNewProfileDefault { get; init; }

    internal static GogUpdateInterval NormalizeGogUpdateInterval(GogUpdateInterval interval) =>
        Enum.IsDefined(interval) ? interval : GogUpdateInterval.Hours24;

    internal Guid? ConfirmedGogCleanupConsent =>
        !GameArchiveDisabled && GogRetention == GogInstallerRetention.RemoveSuperseded && !GogCleanupNewProfileDefault &&
        GogCleanupConsent is { } consent && consent != Guid.Empty &&
        GogCleanupExplicitConfirmation is { Medium.Length: > 0 } confirmed &&
        confirmed.Consent == consent && confirmed.Directory == EffectiveGogArchiveDirectory &&
        confirmed.Identity == GogArchiveIdentity && confirmed.FileSystem == GogCleanupFileSystem &&
        confirmed.Identity?.Split(':') is ["v1", var marker, var depth] && marker == GogCleanupArchiveId &&
        Guid.TryParseExact(marker, "N", out _) && int.TryParse(depth, out var boundary) && boundary is >= -1 and <= 1024
            ? consent : null;

    internal Guid? CleanupConsentFor(string archiveId) => GogCleanupArchiveId == archiveId ? ConfirmedGogCleanupConsent : null;

    internal Guid? ConfirmedGogImportedCleanupConsent => ConfirmedGogCleanupConsent != null &&
        GogImportedCleanupConsent is { } consent && consent != Guid.Empty ? consent : null;

    internal Guid? ConfirmedItchCleanupConsent => !GameArchiveDisabled && ItchCleanupApproval is { } approval && approval.Consent != Guid.Empty &&
        !ArchiveRemovalLimited && approval.Directory == EffectiveItchArchiveDirectory && approval.Archive == ItchArchiveIdentity &&
        approval.Inode == ItchArchiveInode && approval.FileSystem == ItchArchiveFileSystem && approval.Position == GameArchivePosition &&
        !string.IsNullOrEmpty(approval.Directory) && approval.Archive != Guid.Empty && approval.Inode != 0 && approval.FileSystem is { Length: 34 }
        ? approval.Consent : null;

    internal DownloadSettings ProtectItchPackages() => this with { ItchCleanupApproval = null };

    internal DownloadSettings ProtectExistingInstallers() => this with
    {
        GogRetention = GogInstallerRetention.KeepAll, GogCleanupConsent = null,
        GogCleanupArchiveId = null, GogCleanupFileSystem = null,
        GogCleanupExplicitConfirmation = null, GogCleanupNewProfileDefault = false, GogImportedCleanupConsent = null
    };

    internal DownloadSettings AllowFutureCleanup(string archiveId, string? fileSystem, string medium)
    {
        if (GogArchiveIdentity == null)
            return ProtectExistingInstallers();
        var consent = Guid.NewGuid();
        return this with
        {
            GogRetention = GogInstallerRetention.RemoveSuperseded, GogCleanupConsent = consent,
            GogCleanupArchiveId = archiveId, GogCleanupFileSystem = fileSystem, GogCleanupNewProfileDefault = false,
            GogImportedCleanupConsent = null,
            GogCleanupExplicitConfirmation = new(consent, EffectiveGogArchiveDirectory, GogArchiveIdentity, fileSystem, medium)
        };
    }

    internal long BytesPerSecond => MegabytesPerSecond <= 0
        ? 0
        : (long)Math.Max(1, Math.Min(MegabytesPerSecond, 100_000) * 1_000_000);
}
