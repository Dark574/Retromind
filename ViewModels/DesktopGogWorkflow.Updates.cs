using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

internal sealed partial class DesktopGogWorkflow
{
    internal event Action<MediaItem, string>? UpdateFound;

    internal void ApplyGogUpdateSettings(DownloadSettings? settings) =>
        _gogUpdateChecks.SetUpdateInterval(settings?.GogUpdateCheckInterval ?? GogUpdateInterval.Hours24,
            wakeOnShorterInterval: settings?.AutomaticUpdates is AutomaticUpdateMode.DownloadOnly or AutomaticUpdateMode.DownloadAndInstall);

    internal void StartGogUpdateBackgroundLoop(bool requestImmediateSweep = false) =>
        _gogUpdateChecks.StartBackgroundChecks(
            () => UiThreadHelper.InvokeAsync(GetInstalledGogItems),
            (item, ct) => CheckGogUpdatesForItemCoreAsync(item, force: false, ct),
            requestImmediateSweep);

    private IReadOnlyList<MediaItem> GetInstalledGogItems()
    {
        if ((Workspace.Settings.Downloads?.AutomaticUpdates ?? AutomaticUpdateMode.Disabled) == AutomaticUpdateMode.Disabled)
            return [];

        var knownUpdates = new List<MediaItem>();
        var regularChecks = new List<MediaItem>();
        foreach (var root in RootItems)
            CollectInstalledGogItemsRecursive(root, knownUpdates, regularChecks);
        knownUpdates.AddRange(regularChecks);
        return knownUpdates;
    }

    private void CollectInstalledGogItemsRecursive(
        MediaNode node, ICollection<MediaItem> knownUpdates, ICollection<MediaItem> regularChecks)
    {
        foreach (var item in node.Items)
        {
            if (!CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields) &&
                CreateInstalledGogSnapshot(item) is { } snapshot && _gogUpdateChecks.IsAutomaticCheckDue(snapshot))
                (snapshot.NeedsAvailableRevision ? knownUpdates : regularChecks).Add(item);
        }

        foreach (var child in node.Children)
            CollectInstalledGogItemsRecursive(child, knownUpdates, regularChecks);
    }

    internal bool CanCheckGogUpdatesForItem(MediaItem? item)
    {
        if (item == null || IsLaunchInProgress)
            return false;

        return GogMediaItemStateHelper.CanCheckUpdates(item) &&
               !GogMediaItemStateHelper.HasAnyUpdateAvailable(item);
    }

    private static bool ShouldOfferGogUpdateForItem(MediaItem? item) =>
        GogMediaItemStateHelper.HasUpdateAvailable(item);

    internal async Task CheckGogUpdatesNowAsync(MediaItem? item)
    {
        if (item == null || CurrentWindow is not { } owner)
            return;

        await CheckGogUpdatesNowAsync(item, owner);
    }

    internal async Task CheckGogUpdatesNowAsync(MediaItem item, Avalonia.Controls.Window owner)
    {
        if (!CanCheckGogUpdatesForItem(item))
            return;

        var result = await CheckGogUpdatesForItemCoreAsync(
                item,
                force: true,
                CancellationToken.None)
            .ConfigureAwait(false);

        var hasAnyUpdate = await UiThreadHelper
            .InvokeAsync(() => GogMediaItemStateHelper.HasAnyUpdateAvailable(item))
            .ConfigureAwait(false);

        var message = result switch
        {
            GogUpdateResult.UpdateAvailable =>
                T("Gog.Update.CheckAvailable", "A GOG update is available."),
            GogUpdateResult.UpToDate or GogUpdateResult.Unverified when hasAnyUpdate =>
                T("Gog.Update.CheckAvailable", "A GOG update is available."),
            GogUpdateResult.UpToDate =>
                T("Gog.Update.CheckUpToDate", "No update is currently available for the installed platform."),
            GogUpdateResult.Unverified =>
                T("Gog.Update.CheckIdentityUnverified", "GOG did not provide enough information to verify the installed revision."),
            GogUpdateResult.NoBaseline =>
                T("Gog.Update.CheckNoBaseline", "The update status could not be determined because the installed version is unknown."),
            GogUpdateResult.NoAuth =>
                T("Gog.Update.CheckNoAuth", "Sign in to GOG before checking for updates."),
            GogUpdateResult.InFlight =>
                T("Gog.Update.CheckInFlight", "An update check is already running for this game."),
            GogUpdateResult.NotApplicable =>
                T("Gog.Update.CheckNotApplicable", "This game is not currently installed through GOG."),
            _ =>
                T("Gog.Update.CheckFailed", "The GOG update check failed.")
        };

        await ShowInfoDialog(owner, message, showCopyButton: false).ConfigureAwait(false);
    }

    internal async Task<GogUpdateResult> CheckGogUpdatesForItemCoreAsync(
        MediaItem item, bool force, CancellationToken ct, bool notifyUpdateFound = true)
    {
        var snapshot = await UiThreadHelper.InvokeAsync(() =>
                force || !CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields) ? CreateInstalledGogSnapshot(item) : null)
            .ConfigureAwait(false);
        if (snapshot == null)
            return GogUpdateResult.NotApplicable;

        return await _gogUpdateChecks.CheckAsync(
                snapshot, force,
                metadata => ApplyGogUpdateCheckMetadataAsync(item, snapshot, metadata, notifyUpdateFound),
                available => UiThreadHelper.InvokeAsync(() =>
                {
                    if (IsCurrentGogInstallation(item, snapshot))
                        SetGogDlcUpdateAvailability(item, available);
                }),
                ct)
            .ConfigureAwait(false);
    }

    private GogInstalledSnapshot? CreateInstalledGogSnapshot(MediaItem item)
    {
        var storeGameId = GogMediaItemStateHelper.TryGetGameId(item);
        if (string.IsNullOrWhiteSpace(storeGameId))
            return null;

        if (ShouldOfferInstallForItem(item))
            return null;

        var platform = GetPreferredInstalledGogPlatform(item);
        if (!platform.HasValue)
            return null;

        var fields = item.CustomFields;
        fields.TryGetValue(CustomFieldKeyHelper.StoreInstalledVersion, out var installedVersion);
        fields.TryGetValue(CustomFieldKeyHelper.StoreInstalledInstallerSignature, out var installedSignature);
        fields.TryGetValue(CustomFieldKeyHelper.StoreUpdateLastStatus, out var lastStatus);
        fields.TryGetValue(CustomFieldKeyHelper.StoreAvailableRevision, out var availableRevision);
        var hasUpdate = GogMediaItemStateHelper.HasUpdateAvailable(item);
        var needsAvailableRevision =
            Workspace.Settings.Downloads?.AutomaticUpdates is (AutomaticUpdateMode.DownloadOnly or AutomaticUpdateMode.DownloadAndInstall) &&
            string.IsNullOrWhiteSpace(availableRevision) &&
            hasUpdate &&
            GogMediaItemStateHelper.IsRetromindManagedInstallation(item);

        return new GogInstalledSnapshot(
            item.Id,
            storeGameId,
            platform.Value,
            installedVersion,
            installedSignature,
            item.GogDlcInstallations?
                .Select(static state => new GogDlcInstallationState
                {
                    ProductId = state.ProductId,
                    Title = state.Title,
                    Platform = state.Platform,
                    Incomplete = state.Incomplete,
                    InstalledVersion = state.InstalledVersion,
                    InstalledInstallerSignature = state.InstalledInstallerSignature,
                    InstalledProviderSignature = state.InstalledProviderSignature
                })
                .ToArray() ?? Array.Empty<GogDlcInstallationState>(),
            ReadGogUpdateTimestamp(fields, CustomFieldKeyHelper.StoreUpdateLastCheckedUtc),
            ReadGogUpdateTimestamp(fields, CustomFieldKeyHelper.StoreUpdateRetryAfterUtc),
            lastStatus,
            needsAvailableRevision,
            HasExistingUpdate: hasUpdate,
            VerifiedInstallerLanguage: fields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage),
            HasExistingDlcUpdate: GogMediaItemStateHelper.IsTruthyCustomField(
                fields.GetValueOrDefault(CustomFieldKeyHelper.StoreDlcUpdateAvailable)));
    }

    private static DateTimeOffset? ReadGogUpdateTimestamp(IReadOnlyDictionary<string, string> fields, string key) =>
        fields.TryGetValue(key, out var value) &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var timestamp)
            ? timestamp
            : null;

    private bool IsCurrentGogInstallation(MediaItem item, GogInstalledSnapshot snapshot) =>
        Workspace.FindParentNode(item) != null && item.Id == snapshot.ItemId &&
        GogMediaItemStateHelper.TryGetGameId(item) == snapshot.StoreGameId &&
        GetPreferredInstalledGogPlatform(item) == snapshot.Platform &&
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledVersion) == snapshot.InstalledVersion &&
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstalledInstallerSignature) == snapshot.InstalledSignature;

    private async Task ApplyGogUpdateCheckMetadataAsync(MediaItem item, GogInstalledSnapshot snapshot, GogUpdateMetadata metadata,
        bool notifyUpdateFound)
    {
        var changed = await UiThreadHelper.InvokeAsync(() =>
        {
            if (!IsCurrentGogInstallation(item, snapshot))
                return false;

            var fields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal);
            var hasChanged = false;

            hasChanged |= SetField(fields, CustomFieldKeyHelper.StoreUpdateLastStatus, metadata.Status);
            if (metadata.CheckedUtc is { } checkedUtc)
                hasChanged |= SetField(fields, CustomFieldKeyHelper.StoreUpdateLastCheckedUtc,
                    checkedUtc.ToString("O", CultureInfo.InvariantCulture));

            if (metadata.VerifiedInstallerLanguage is { } language)
                hasChanged |= SetField(fields, CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage, language);

            hasChanged |= metadata.RetryAfterUtc is { } retryAfter
                ? SetField(fields, CustomFieldKeyHelper.StoreUpdateRetryAfterUtc, retryAfter.ToString("O", CultureInfo.InvariantCulture))
                : fields.Remove(CustomFieldKeyHelper.StoreUpdateRetryAfterUtc);

            if (metadata.UpdateAvailable is { } available)
                hasChanged |= SetField(fields, CustomFieldKeyHelper.StoreUpdateAvailable, available ? "true" : "false");

            var availableRevision = metadata.UpdateAvailable == true ? metadata.AvailableRevision : null;
            if (availableRevision != null)
                hasChanged |= SetField(fields, CustomFieldKeyHelper.StoreAvailableRevision, availableRevision);
            else if (metadata.UpdateAvailable == false)
                hasChanged |= fields.Remove(CustomFieldKeyHelper.StoreAvailableRevision);

            if (hasChanged)
            {
                item.CustomFields = fields;
                NotifyPlayAvailabilityChanged();
            }
            if (notifyUpdateFound && availableRevision != null)
                UpdateFound?.Invoke(item, availableRevision);
            return hasChanged;
        }).ConfigureAwait(false);

        if (changed)
            Workspace.MarkLibraryDirtyAndSaveSoon();
    }

    private void SetGogDlcUpdateAvailability(MediaItem item, bool updateAvailable)
    {
        var fields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal);
        var changed = updateAvailable
            ? SetField(fields, CustomFieldKeyHelper.StoreDlcUpdateAvailable, "true")
            : fields.Remove(CustomFieldKeyHelper.StoreDlcUpdateAvailable);
        if (!changed)
            return;

        item.CustomFields = fields;
        NotifyPlayAvailabilityChanged();
        Workspace.MarkLibraryDirtyAndSaveSoon();
    }

    private static bool SetField(IDictionary<string, string> fields, string key, string value)
    {
        if (fields.TryGetValue(key, out var existing) &&
            string.Equals(existing, value, StringComparison.Ordinal))
        {
            return false;
        }

        fields[key] = value;
        return true;
    }

    internal void UpdateInstalledGogFingerprint(MediaItem item, GogInstallerPackage package, bool checkedCurrentOffer = true)
    {
        var version = GogInstallerFingerprint.NormalizeVersion(package.Version);
        var signature = GogInstallerFingerprint.BuildSignature(package);
        var providerVerified = GogInstallerFingerprint.HasProviderIdentity(package);
        var fields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal);
        fields.Remove(CustomFieldKeyHelper.LocalArchiveInstallReceipt);
        fields.Remove(CustomFieldKeyHelper.LocalArchiveVersion);
        SetField(fields, CustomFieldKeyHelper.StoreInstalledVersion, version);
        SetField(fields, CustomFieldKeyHelper.StoreInstalledInstallerSignature, signature);
        if (providerVerified)
            SetField(fields, CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage,
                GogInstallerFingerprint.NormalizeLanguage(package.Language));
        else
            fields.Remove(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage);
        var knownOffer = fields.GetValueOrDefault(CustomFieldKeyHelper.StoreAvailableRevision);
        if (checkedCurrentOffer || knownOffer == null || knownOffer == GogInstallerArchive.GetRevision(package))
        {
            SetField(fields, CustomFieldKeyHelper.StoreUpdateAvailable, "false");
            fields.Remove(CustomFieldKeyHelper.StoreAvailableRevision);
        }
        if (checkedCurrentOffer)
        {
            SetField(fields, CustomFieldKeyHelper.StoreUpdateLastStatus,
                providerVerified ? "up_to_date" : "identity_unverified");
            SetField(fields, CustomFieldKeyHelper.StoreUpdateLastCheckedUtc, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            fields.Remove(CustomFieldKeyHelper.StoreUpdateRetryAfterUtc);
        }
        else if (!providerVerified)
            SetField(fields, CustomFieldKeyHelper.StoreUpdateLastStatus, "identity_unverified");
        item.CustomFields = fields;
    }
}
