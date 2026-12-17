using System;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;

namespace Retromind.Services.Stores.Gog;

// Archive origin is represented by the presence of this local execution descriptor.
// The profile supplies the environment again on resume; only its binding is stored here.
internal sealed record GogArchiveInstallTarget(string Category, string Path, bool Existing, string Anchor,
    string AnchorIdentity, bool TargetExists, string EnvironmentBinding, LocalInstallRunner? Runner = null,
    string? Prefix = null, string? WindowsTarget = null, string? Arguments = null, string? WorkingDirectory = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ParentLanguage = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PrefixIdentity = null)
{
    internal bool IsValidFor(DownloadJob job, GogPreparedInstallPlan plan) =>
        job is { Kind: DownloadKind.Installation, ArchiveTarget.IsConfirmed: true, Automatic: false, RepairRequested: false,
            ArchiveInstallConsent: null, ArchiveImportedCleanupConsent: null, PreparedOriginals: null, PreparedDlcs: null,
            OriginalScope: null, ArchiveInstallApplied: false, InstalledArchiveGeneration: null,
            GogArchivePendingAfterInstall: false, GogRecoveryAttempt: 0 } &&
        plan.Decision != GogInstallDecision.Redownload && plan.KeepArchive == null &&
        DownloadQueueStore.IsIdentifier(Category) && Valid(Path) && Valid(Anchor) &&
        GogArchiveInstallCompletion.IsDigest(AnchorIdentity) && GogArchiveInstallCompletion.IsDigest(EnvironmentBinding) &&
        plan.Target == StoreInstallationReceipt.Hash(Path) && (!Existing || TargetExists) &&
        (plan.Clean != true || Existing) && Optional(Arguments) && Optional(WorkingDirectory) &&
        (plan.Base.Platform == "linux" ? Runner == null && Prefix == null && WindowsTarget == null :
            Runner is { } runner && Enum.IsDefined(runner.Runtime) && Valid(runner.Executable) &&
            Optional(runner.Name) && Optional(runner.ProfileId) && Optional(runner.RunnerId) && Optional(runner.ProtonPath) &&
            Optional(Prefix) && Valid(WindowsTarget)) &&
        (plan.IsStandaloneDlc
            ? Existing && TargetExists && Optional(ParentLanguage) && ParentLanguage == GogInstallerFingerprint.NormalizeLanguage(ParentLanguage) &&
                (plan.Base.Platform == "windows" ? GogArchiveInstallCompletion.IsDigest(PrefixIdentity) : PrefixIdentity == null) &&
                plan.Base.ArchiveCompatibilityApproval == GogArchiveDlcChoice.StandaloneBinding(plan.Base, plan.Scope!)
            : plan.Base.Parent == null && ParentLanguage == null && PrefixIdentity == null &&
                plan.Dlcs!.All(part => part.ArchiveCompatibilityApproval == GogArchiveDlcChoice.CompatibilityBinding(plan.Base, part))) &&
        plan.Components.All(part => part is { Archive: not null, Staging: null, Installer: null, ArchiveBytes: > 0 } &&
            job.ArchiveTarget!.Identity!.Split(':')[1] == part.Archive.Archive);

    private static bool Valid(string? value) => value is { Length: > 0 and <= 4096 } && !value.Any(char.IsControl);
    private static bool Optional(string? value) => string.IsNullOrEmpty(value) || Valid(value);
}
