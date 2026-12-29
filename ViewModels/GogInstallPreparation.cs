using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using static Retromind.ViewModels.DesktopGogWorkflow;
using static Retromind.ViewModels.GogInstallDialogViewModel;

namespace Retromind.ViewModels;

internal sealed class GogInstallPreparation(
    GogInstallOperation operation, QueuedGogPayload? payload, GogPreparedInstallPlan? plan)
{
    internal bool ReapplyInstalledDlcs => operation != GogInstallOperation.Install;
    internal GogPreparedInstallPlan? Family => plan is { Version: 2 } ? plan : null;
    internal QueuedGogPayload? ArchiveLookup => plan == null ? payload : null;

    internal IReadOnlyList<GogInstallPlatform>? Platforms(IReadOnlyList<GogInstallPlatform>? online)
    {
        IReadOnlyList<GogInstallPlatform>? available = plan == null ? online :
            [plan.Base.Platform == "linux" ? GogInstallPlatform.Linux : GogInstallPlatform.Windows];
        return payload == null ? available : available?.Where(platform => platform == payload.Platform).ToArray();
    }

    internal GogInstallOptions Options(DownloadSettings settings, bool queuedInstallerFound)
    {
        var archived = plan?.Base.Archive != null || ArchiveLookup != null && queuedInstallerFound;
        var keep = plan?.KeepArchive ?? settings.EffectiveKeepGogInstallers;
        // Only an undecided archive needs a legacy directory check in the workflow.
        bool? canArchive = null;
        if (settings.GameArchiveDisabled)
            canArchive = false;
        else if (plan?.KeepArchive == true || settings.GameArchiveRoot != null || settings.EffectiveKeepGogInstallers)
            canArchive = true;
        return new(IsUpdate: operation == GogInstallOperation.Update, AllowCleanUpdate: Family != null,
            CleanInstall: payload != null || plan != null ? plan?.Clean ?? false : null,
            KeepOfflineInstallers: keep, HasArchivedInstaller: archived, CanArchiveInstallers: canArchive,
            OfferArchiveSetup: operation == GogInstallOperation.Install && !archived);
    }

    internal bool MatchesScope(GogQueuedInstallScope current) =>
        Family == null || Family.Scope == current.Identity && Family.Target == current.Target;

    internal bool AcceptsTarget(string savedTarget, GogInstallDialogResult request) =>
        Family == null || FileSystemPathIdentity.Equals(savedTarget, request.InstallPath) &&
        !(request.CleanInstall && Family.Dlcs!.Any(part => part.State == GogInstallComponentState.Retained));

    internal GogInstallSelection Confirm(GogInstallDialogResult request, DownloadSettings settings,
        GogDlcInstallationState[] installedDlcs, Guid? directOperation, GogArchiveInstallAuthorization? queuedAuthorization)
    {
        var selected = settings with { KeepGogInstallers = request.KeepOfflineInstallers };
        // A queued repair can have neither a prepared plan nor a payload.
        var authorization = directOperation is { } id
            ? GogArchiveInstallAuthorization.Capture(selected, id) : queuedAuthorization;
        if (operation == GogInstallOperation.Reinstall && request.CleanInstall &&
            request.DlcProductIdsToReinstall is { } products)
        {
            var ids = products.ToHashSet(StringComparer.Ordinal);
            installedDlcs = installedDlcs.Where(state => ids.Contains(state.ProductId.Trim())).ToArray();
        }
        return new(selected, authorization, installedDlcs);
    }
}

internal sealed record GogInstallOptions(
    bool IsUpdate, bool AllowCleanUpdate, bool? CleanInstall, bool KeepOfflineInstallers,
    bool HasArchivedInstaller, bool? CanArchiveInstallers, bool OfferArchiveSetup);

internal sealed record GogInstallSelection(
    DownloadSettings Settings, GogArchiveInstallAuthorization? Authorization, GogDlcInstallationState[] Dlcs);
