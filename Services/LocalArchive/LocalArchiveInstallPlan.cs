using System;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;

namespace Retromind.Services.LocalArchive;

internal enum LocalArchiveInstallPhase { Ready, Started, ChooseStart, SavePending, Applied, Uncertain, Failed }

internal sealed record LocalArchiveFamilyStep(LocalArchivePackageRef Source, string Name, string? Version, string? Language,
    LocalArchiveInstallPhase Phase = LocalArchiveInstallPhase.Ready, int? ExitCode = null)
{
    internal bool IsValid(Guid archive) => Source?.Key is { } key && key.Archive == archive && key.Package != Guid.Empty && key.Product != Guid.Empty &&
        LocalArchiveInstallPlan.Digest(Source.Revision) && LocalArchiveManifest.IsLabel(Name, 256) &&
        LocalArchiveManifest.OptionalLabel(Version, 256) && LocalArchiveManifest.OptionalLabel(Language, 64) &&
        Phase is LocalArchiveInstallPhase.Ready or LocalArchiveInstallPhase.Started or LocalArchiveInstallPhase.Applied or LocalArchiveInstallPhase.Uncertain or LocalArchiveInstallPhase.Failed &&
        (ExitCode == null || Phase == LocalArchiveInstallPhase.Failed);
}

internal sealed record LocalArchiveInstallPlan(int Version, LocalArchivePackageRef? Source, string Title, string? InstalledVersion,
    string Category, string Target, string Anchor, string AnchorIdentity, bool TargetExists, string? ExistingBinding,
    LocalInstallRunner? Runner, string? Prefix, string? WindowsTarget, string EnvironmentBinding, string? Arguments,
    string? WorkingDirectory, string? PrefixIdentity, LocalArchiveInstallPhase Phase = LocalArchiveInstallPhase.Ready,
    string? TargetIdentity = null, string? Start = null, string? StartIdentity = null,
    bool Additional = false, LocalAdditionalSource? External = null, string? ComponentName = null,
    string? RunnerIdentity = null, bool WorkingCopy = false, int? ExitCode = null,
    LocalArchiveFamilyStep[]? Family = null)
{
    internal string Revision => Source?.Revision ?? External!.Revision;
    internal bool Existing => ExistingBinding != null;
    internal bool HasResult => Phase is LocalArchiveInstallPhase.ChooseStart or LocalArchiveInstallPhase.SavePending;
    internal LocalArchiveFamilyStep? NextFamilyStep => Family?.FirstOrDefault(step => step.Phase != LocalArchiveInstallPhase.Applied);
    internal LocalArchiveInstallPhase ActionPhase => Phase == LocalArchiveInstallPhase.Applied && NextFamilyStep is { } step ? step.Phase : Phase;
    internal LocalArchiveInstallPlan ChangeFamilyStep(LocalArchiveFamilyStep step) => this with
    {
        Family = Family!.Select(old => old.Source.Key == step.Source.Key ? step : old).ToArray()
    };
    internal static string ProductKey(Guid product) => "local:" + product.ToString("N");

    internal StoreInstallationReceipt Receipt(Guid job) => new(job.ToString("N"), Revision, StoreInstallationReceipt.Hash(Target));

    internal bool IsValidFor(DownloadJob job) =>
        (Version == 1 && !Additional || Version == 2 && Additional) &&
        (Source?.Key is { } key && key.Archive != Guid.Empty && key.Product != Guid.Empty && key.Package != Guid.Empty &&
            Digest(Source.Revision) && External == null ||
            Source == null && Additional && External is { } file && Text(file.Entry) && Digest(file.Revision) &&
            (file.Identities == null || file.Identities is { Length: > 0 and <= LocalArchiveManifest.MaxPackageFiles } &&
                file.Identities.All(identity => identity.IsRegularFile && identity.Inode != 0))) &&
        job is { Store: DownloadStore.Local, Kind: DownloadKind.Installation, Automatic: false, RepairRequested: false,
            Platform: "linux" or "windows", StoreGameId: null, GogPlan: null, Itch: null, ArchiveTarget: null,
            ArchiveDownload: null, PendingInstallation: null, PayloadRevision: null, PayloadReady: true } &&
        job.Revision == Revision &&
        LocalArchiveManifest.IsLabel(Title, 256) && LocalArchiveManifest.OptionalLabel(InstalledVersion, 256) &&
        DownloadQueueStore.IsIdentifier(Category) && Text(Target) && Text(Anchor) && Digest(AnchorIdentity) &&
        (ExistingBinding == null || TargetExists && Digest(ExistingBinding)) &&
        (job.Platform == "linux" ? Runner == null && Prefix == null && WindowsTarget == null && PrefixIdentity == null
            : Runner is { } runner && Enum.IsDefined(runner.Runtime) && Text(runner.Executable) &&
                Optional(runner.Name) && Optional(runner.ProfileId) && Optional(runner.RunnerId) && Optional(runner.ProtonPath) &&
                Optional(Prefix) && Text(WindowsTarget) && (Existing || HasResult || Phase == LocalArchiveInstallPhase.Applied
                    ? Digest(PrefixIdentity) : PrefixIdentity == null)) &&
        Digest(EnvironmentBinding) && Optional(Arguments) && Optional(WorkingDirectory) && Enum.IsDefined(Phase) &&
        (TargetIdentity == null ? Additional || Phase is LocalArchiveInstallPhase.Ready or LocalArchiveInstallPhase.Started or LocalArchiveInstallPhase.Uncertain
            : Digest(TargetIdentity) && Phase != LocalArchiveInstallPhase.Ready) &&
        (Additional
            ? Existing && LocalArchiveManifest.IsLabel(ComponentName, 256) &&
                (Runner == null ? RunnerIdentity == null : Digest(RunnerIdentity)) &&
                Phase is not (LocalArchiveInstallPhase.ChooseStart or LocalArchiveInstallPhase.SavePending) &&
                Start == null && StartIdentity == null && (ExitCode == null || Phase == LocalArchiveInstallPhase.Failed) &&
                (!WorkingCopy || Source != null)
            : External == null && ComponentName == null && RunnerIdentity == null && !WorkingCopy && ExitCode == null &&
                Phase != LocalArchiveInstallPhase.Failed &&
                (Phase is LocalArchiveInstallPhase.SavePending or LocalArchiveInstallPhase.Applied
                    ? Text(Start) && Digest(StartIdentity) : Start == null && StartIdentity == null)) &&
        (Family == null || !Additional && Source != null && Family is { Length: > 0 and <= 128 } &&
            Family.All(step => step != null && step.IsValid(Source.Key.Archive) && step.Source.Key.Package != Source.Key.Package) &&
            Family.Select(step => step.Source.Key.Package).Distinct().Count() == Family.Length &&
            (Phase == LocalArchiveInstallPhase.Applied ? Family.SkipWhile(step => step.Phase == LocalArchiveInstallPhase.Applied)
                .Skip(1).All(step => step.Phase == LocalArchiveInstallPhase.Ready) : Family.All(step => step.Phase == LocalArchiveInstallPhase.Ready))) &&
        (job.State != DownloadState.Completed || Phase == LocalArchiveInstallPhase.Applied && NextFamilyStep == null) &&
        (job.State != DownloadState.Cancelled || !HasResult);

    internal static bool Digest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static bool Text(string? value) => value is { Length: > 0 and <= 4096 } && !value.Any(char.IsControl);
    private static bool Optional(string? value) => string.IsNullOrEmpty(value) || Text(value);
}
