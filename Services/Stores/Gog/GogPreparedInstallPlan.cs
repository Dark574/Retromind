using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using Retromind.Services.Downloads;

namespace Retromind.Services.Stores.Gog;

internal enum GogInstallComponentState { Ready, Started, Applied, Failed, Skipped, Pending, Retained, AppliedPendingSave,
    Uncertain, Blocked, Cancelled }

internal enum GogInstallProblem { None, Installer, Source, Storage, Prerequisite, UnverifiedDependency, UserSkipped, NoLongerRequired }

internal enum GogInstallDecision { None, Continue, Retry, Redownload, Skip, Save, Abandon, ReleaseBlocked, AcceptUnknown }

internal sealed record GogPreparedInstallPlan(
    [property: JsonPropertyName("v")] int Version,
    [property: JsonPropertyName("base")] GogPreparedInstallComponent Base,
    [property: JsonPropertyName("dlc"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogPreparedInstallComponent[]? Dlcs = null,
    [property: JsonPropertyName("scope"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonPropertyName("target"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Target = null,
    [property: JsonPropertyName("clean"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Clean = null,
    [property: JsonPropertyName("keep"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? KeepArchive = null,
    [property: JsonPropertyName("action"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    GogInstallDecision Decision = GogInstallDecision.None,
    [property: JsonPropertyName("stop"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool StopAfterCurrent = false,
    [property: JsonPropertyName("dependencyApproval"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? DependencyApproval = null,
    [property: JsonPropertyName("local"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    GogArchiveInstallTarget? Local = null)
{
    internal bool IsValidFor(DownloadJob job) =>
        Version is 1 or 2 or 3 && job is { Store: DownloadStore.Gog, ArchiveDownload: null } &&
        Base?.IsValid == true && Base.Product == job.StoreGameId && Base.Platform == job.Platform &&
        Base.State is not (GogInstallComponentState.Skipped or GogInstallComponentState.Pending or GogInstallComponentState.Retained) &&
        Base.Revision == job.Revision && Base.Payload == job.PayloadRevision &&
        Enum.IsDefined(Decision) && Decision is not (GogInstallDecision.Skip or GogInstallDecision.Abandon or
            GogInstallDecision.ReleaseBlocked or GogInstallDecision.AcceptUnknown) &&
        (DependencyApproval == null || Version == 2 && GogArchiveInstallCompletion.IsDigest(DependencyApproval)) &&
        (Version switch
        {
            1 => Scope == null && Target == null && Clean == null && Local == null,
            2 => Dlcs != null && (Dlcs.Length > 0 || Local != null) &&
                GogArchiveInstallCompletion.IsDigest(Scope) && GogArchiveInstallCompletion.IsDigest(Target),
            3 => Local is { Existing: true } && Dlcs == null && Clean == null && Base.Parent != null &&
                GogArchiveInstallCompletion.IsDigest(Scope) && GogArchiveInstallCompletion.IsDigest(Target) &&
                Decision is GogInstallDecision.None or GogInstallDecision.Continue or GogInstallDecision.Retry or GogInstallDecision.Save &&
                Base.State != GogInstallComponentState.Blocked &&
                (Base.State is GogInstallComponentState.Ready or GogInstallComponentState.Cancelled or GogInstallComponentState.Applied ||
                    Base.Operation != null && Base.Destination != null) &&
                (!(Base.State is GogInstallComponentState.Applied or GogInstallComponentState.AppliedPendingSave) ||
                    Base.Completion?.PathHash == Target),
            _ => false
        }) &&
        (Dlcs == null || Dlcs.Length <= 256 && Dlcs.All(part => part?.IsValid == true &&
            part.Product != Base.Product && part.Platform == Base.Platform && (Version == 1 || part.Parent == Base.Product) &&
            (part.Requires == null || part.Requires.All(id => Dlcs.Any(requirement => requirement?.Product == id)))) &&
            Dlcs.Select(part => part.Product).Distinct(StringComparer.Ordinal).Count() == Dlcs.Length) &&
        (Local == null || IsCheckpointed && Local.IsValidFor(job, this));

    // The existing "base" slot stores the primary executable component. In v3
    // that component is the DLC itself. Its installed parent is only a prerequisite.
    internal bool IsStandaloneDlc => Version == 3;
    internal bool IsCheckpointed => Version is 2 or 3;
    internal string TargetProduct => IsStandaloneDlc ? Base.Parent! : Base.Product;
    internal bool InstallsBase(GogPreparedInstallComponent part) => !IsStandaloneDlc && part.Product == Base.Product;

    internal bool AppliesToBaseOnly => !IsStandaloneDlc && Dlcs is null or { Length: 0 };
    internal IEnumerable<GogPreparedInstallComponent> Components => (Dlcs ?? []).Prepend(Base);
    internal bool IsReady => Base.State is GogInstallComponentState.Ready or GogInstallComponentState.Failed &&
        (Dlcs == null || Dlcs.All(part => part.State is GogInstallComponentState.Ready or GogInstallComponentState.Retained));
    internal bool IsApplied => Components.All(part => part.State is GogInstallComponentState.Applied or GogInstallComponentState.Retained);
    internal bool IsSettled => Base.State == GogInstallComponentState.Applied &&
        (Dlcs == null || Dlcs.All(part => part.IsSatisfied || part.State == GogInstallComponentState.Skipped));
    internal bool HasSavedWork => Components.Any(part => part.State == GogInstallComponentState.Applied);
    internal bool HasPendingSave => Components.Any(part => part.State == GogInstallComponentState.AppliedPendingSave);
    internal GogPreparedInstallComponent? Next => Components.FirstOrDefault(part => part.State is
            GogInstallComponentState.Failed or GogInstallComponentState.Uncertain or GogInstallComponentState.AppliedPendingSave)
        ?? Components.FirstOrDefault(part => part.State is GogInstallComponentState.Ready or GogInstallComponentState.Pending)
        ?? Components.FirstOrDefault(part => part.State == GogInstallComponentState.Blocked);
    internal bool HasStarted => Components.Any(part => part.State is
        GogInstallComponentState.Started or GogInstallComponentState.Applied or GogInstallComponentState.Failed or
        GogInstallComponentState.AppliedPendingSave or GogInstallComponentState.Uncertain or GogInstallComponentState.Skipped);

    internal GogInstallProblem DependencyProblem(GogPreparedInstallComponent part) =>
        DependencyProblem(part, UnknownDependenciesBlock());

    private GogInstallProblem DependencyProblem(GogPreparedInstallComponent part, bool unknownDependenciesBlock)
    {
        if (part.Requires?.Any(id => Dlcs?.SingleOrDefault(requirement => requirement.Product == id)?.IsSatisfied != true) == true)
            return GogInstallProblem.Prerequisite;
        if (part.Requires == null && unknownDependenciesBlock)
            return GogInstallProblem.UnverifiedDependency;
        return GogInstallProblem.None;
    }

    internal IEnumerable<GogPreparedInstallComponent> MissingDependencies =>
        (Dlcs ?? []).Where(part => part.State == GogInstallComponentState.Skipped);

    internal IEnumerable<GogPreparedInstallComponent> UnverifiedDependents =>
        UnknownDependenciesBlock() ? (Dlcs ?? []).Where(part => part.State is GogInstallComponentState.Ready or
            GogInstallComponentState.Blocked && part.Requires == null) : [];

    private bool UnknownDependenciesBlock() => MissingDependencies.Any() &&
        (DependencyApproval == null || DependencyApproval != DependencyBinding());

    internal string? DependencyBinding()
    {
        var missing = MissingDependencies.Select(part => part.Product).Order(StringComparer.Ordinal).ToArray();
        return missing.Length == 0 ? null : GogArchiveManifestStore.CheckKey(new
        {
            Local, Scope, Target, Clean, Missing = missing,
            Parts = Components.Select(part => new { part.Product, part.Revision, part.Payload, part.Archive, part.Staging, part.Requires }).ToArray()
        });
    }

    internal IReadOnlyList<GogPreparedInstallComponent> ExecutionOrder()
    {
        var candidates = Dlcs?.Where(part => part.State is GogInstallComponentState.Ready or GogInstallComponentState.Blocked).ToList() ?? [];
        var order = new List<GogPreparedInstallComponent>();
        var simulated = this;
        var unknownDependenciesBlock = UnknownDependenciesBlock();
        while (candidates.Find(part => simulated.DependencyProblem(part, unknownDependenciesBlock) == GogInstallProblem.None) is { } next)
        {
            candidates.Remove(next);
            order.Add(next);
            simulated = simulated.WithComponent(next with { State = GogInstallComponentState.Applied });
        }
        return order;
    }

    internal GogPreparedInstallPlan SettleBlocked()
    {
        var executable = ExecutionOrder().Select(part => part.Product).ToHashSet(StringComparer.Ordinal);
        var unknownDependenciesBlock = UnknownDependenciesBlock();
        return this with { Dlcs = Dlcs?.Select(part => part.State is GogInstallComponentState.Ready or GogInstallComponentState.Blocked
            ? executable.Contains(part.Product)
                ? part with { State = GogInstallComponentState.Ready, Problem = part.State == GogInstallComponentState.Blocked
                    ? GogInstallProblem.None : part.Problem }
                : part with { State = GogInstallComponentState.Blocked, Problem = DependencyProblem(part, unknownDependenciesBlock) }
            : part).ToArray() };
    }

    internal GogPreparedInstallPlan WithComponent(GogPreparedInstallComponent component) =>
        component.Product == Base.Product ? this with { Base = component } :
        this with { Dlcs = Dlcs?.Select(part => part.Product == component.Product ? component : part).ToArray() };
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
    StoreInstallationReceipt? Completion = null,
    [property: JsonPropertyName("parent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Parent = null,
    [property: JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Title = null,
    [property: JsonPropertyName("needs"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Requires = null,
    [property: JsonPropertyName("problem"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    GogInstallProblem Problem = GogInstallProblem.None,
    [property: JsonPropertyName("before"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Previous = null,
    [property: JsonPropertyName("op"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Operation = null,
    [property: JsonPropertyName("dir"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Destination = null,
    [property: JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArchiveVersion = null,
    [property: JsonPropertyName("bytes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long ArchiveBytes = 0,
    [property: JsonPropertyName("compat"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ArchiveCompatibilityApproval = null)
{
    internal bool IsSatisfied => State is GogInstallComponentState.Applied or GogInstallComponentState.Retained;

    internal bool IsValid => GogInstallService.IsArchiveProductId(Product) && Platform is "linux" or "windows" &&
        (Parent == null || GogInstallService.IsArchiveProductId(Parent) && Parent != Product) &&
        (Title == null || Title.Length <= 160 && !Title.Any(char.IsControl)) &&
        (ArchiveVersion == null || ArchiveVersion.Length <= 256 && !ArchiveVersion.Any(char.IsControl)) &&
        ArchiveBytes >= 0 && (ArchiveCompatibilityApproval == null || GogArchiveInstallCompletion.IsDigest(ArchiveCompatibilityApproval)) &&
        (GogArchiveInstallCompletion.IsDigest(Revision) && GogArchiveInstallCompletion.IsDigest(Payload) ||
            State == GogInstallComponentState.Pending && Revision == "" && Payload == "" && Archive == null && Staging == null) &&
        (Archive != null || Staging != null || State is GogInstallComponentState.Pending or GogInstallComponentState.Skipped or GogInstallComponentState.Retained) &&
        (Archive == null || Archive.IsValid) &&
        (Staging == null || Staging.IsValid && Installer != null) &&
        (Installer == null || Installer.IsValid && GogInstallerArchive.GetRevision(CreatePackage(Installer)) == Revision) &&
        Enum.IsDefined(State) && Enum.IsDefined(Problem) &&
        (Previous == null || GogArchiveInstallCompletion.IsDigest(Previous)) &&
        (Operation == null || Guid.TryParseExact(Operation, "N", out _)) &&
        (Destination == null || Operation != null && GogArchiveInstallCompletion.IsDigest(Destination)) &&
        (Requires == null || Requires.Length <= 32 && Requires.All(id => id != Product && GogInstallService.IsArchiveProductId(id)) &&
            Requires.Distinct(StringComparer.Ordinal).Count() == Requires.Length) &&
        (Completion == null || Completion.IsValid && Completion.Revision == Revision &&
            (Operation == null || Completion.Token == Operation) &&
            State is GogInstallComponentState.Applied or GogInstallComponentState.AppliedPendingSave);

    internal GogInstallerPackage CreatePackage(GogPreparedInstaller installer) =>
        new(Product, Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows,
            Title ?? Product, installer.Version, installer.Parts.Select(part =>
                new GogInstallerDownloadFile("", part.Name, part.Size)
                {
                    Checksum = part.Md5 == null ? null : new(part.Size, part.Md5)
                }).ToArray())
        {
            Language = installer.Language, GroupId = installer.Group, BaseProductId = Parent, ProductTitle = Title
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
