using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores;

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

        GogUpdateMetadata? check = null;
        var result = await CheckGogUpdatesForItemCoreAsync(
                item,
                force: true,
                CancellationToken.None,
                observeMetadata: metadata => check = metadata)
            .ConfigureAwait(false);

        var hasAnyUpdate = await UiThreadHelper
            .InvokeAsync(() => GogMediaItemStateHelper.HasAnyUpdateAvailable(item))
            .ConfigureAwait(false);

        await ShowInfoDialog(owner, GogUpdateCheckMessage(result, check?.Status, hasAnyUpdate, check?.EqualLegacyVersions), showCopyButton: false).ConfigureAwait(false);
    }

    internal static string GogUpdateCheckMessage(GogUpdateResult result, string? status, bool hasAnyUpdate,
        GogEqualLegacyVersions? equalLegacyVersions = null)
    {
        if (result == GogUpdateResult.Unverified && status == "identity_legacy" && equalLegacyVersions is { } versions)
            return hasAnyUpdate ? T("Gog.Update.CheckAvailable", "A GOG update is available.") :
                string.Format(CultureInfo.CurrentCulture, T("Gog.Update.CheckLegacyEqualVersions",
                    "No newer version found.\n\nInstalled version: {0}\nAvailable version: {1}\n\nChanges to the installer without a change in the version number cannot be detected for this older installation."),
                    versions.Installed, versions.Available);
        var message = result switch
        {
            GogUpdateResult.UpdateAvailable =>
                T("Gog.Update.CheckAvailable", "A GOG update is available."),
            GogUpdateResult.UpToDate when hasAnyUpdate =>
                T("Gog.Update.CheckAvailable", "A GOG update is available."),
            GogUpdateResult.UpToDate =>
                T("Gog.Update.CheckUpToDate", "No update is currently available for the installed platform."),
            GogUpdateResult.Unverified => status switch
            {
                "identity_legacy" => T("Gog.Update.CheckLegacyIdentity", "The installed game has an older installer signature based on filenames and catalog sizes. Its exact revision cannot be verified even with a complete GOG offer."),
                "identity_installed_missing" => T("Gog.Update.CheckInstalledIdentityMissing", "The installed game has no usable installer signature. Its exact revision cannot be verified."),
                "identity_language_unknown" => T("Gog.Update.CheckInstalledLanguageUnknown", "The installed installer language could not be verified. The current offer cannot be reliably compared with the installation."),
                "identity_language_mismatch" => T("Gog.Update.CheckLanguageMismatch", "The GOG installer offer has a different language from the recorded installation."),
                "identity_provider_language_missing" => T("Gog.Update.CheckProviderLanguageMissing", "The GOG installer offer is missing language information needed for comparison."),
                _ => T("Gog.Update.CheckIdentityUnverified", "Installer checksums needed to verify the installed revision are missing from the current GOG offer.")
            },
            GogUpdateResult.NoBaseline =>
                T("Gog.Update.CheckNoBaseline", "The update status could not be determined because the installed version and installer signature are missing."),
            GogUpdateResult.NoAuth =>
                T("Gog.Update.CheckNoAuth", "Sign in to GOG before checking for updates."),
            GogUpdateResult.InFlight =>
                T("Gog.Update.CheckInFlight", "An update check is already running for this game."),
            GogUpdateResult.NotApplicable =>
                T("Gog.Update.CheckNotApplicable", "This game is not currently installed through GOG."),
            GogUpdateResult.Failed when status == "unknown" =>
                T("Gog.Update.CheckInstallerUnknown", "No suitable GOG installer was found for the installed platform and known language."),
            GogUpdateResult.Failed when status == "checksum_invalid" =>
                T("Gog.Update.CheckChecksumInvalid", "GOG returned invalid installer checksum information."),
            GogUpdateResult.Failed when status == "checksum_unavailable" =>
                T("Gog.Update.CheckChecksumUnavailable", "The GOG installer checksum information could not be retrieved."),
            _ =>
                T("Gog.Update.CheckFailed", "The GOG update check failed.")
        };

        if (hasAnyUpdate && result is (GogUpdateResult.Unverified or GogUpdateResult.NoBaseline or GogUpdateResult.Failed))
            message += "\n\n" + T("Gog.Update.CheckRetainedUpdate", "An update is still listed in the library.");
        return message;
    }

    internal async Task<GogUpdateResult> CheckGogUpdatesForItemCoreAsync(
        MediaItem item, bool force, CancellationToken ct, bool notifyUpdateFound = true,
        Action<GogUpdateMetadata>? observeMetadata = null)
    {
        var snapshot = await UiThreadHelper.InvokeAsync(() =>
                force || !CustomFieldKeyHelper.IsExcludedFromAutomaticUpdates(item.CustomFields) ? CreateInstalledGogSnapshot(item) : null)
            .ConfigureAwait(false);
        if (snapshot == null)
            return GogUpdateResult.NotApplicable;

        snapshot = await RecoverInstalledVersionAsync(item, snapshot, ct).ConfigureAwait(false);
        return await _gogUpdateChecks.CheckAsync(
                snapshot, force,
                metadata =>
                {
                    observeMetadata?.Invoke(metadata);
                    return ApplyGogUpdateCheckMetadataAsync(item, snapshot, metadata, notifyUpdateFound);
                },
                available => UiThreadHelper.InvokeAsync(() =>
                {
                    if (IsCurrentGogInstallation(item, snapshot))
                        SetGogDlcUpdateAvailability(item, available);
                }),
                ct, RecoverInstalledArchiveLanguageAsync)
            .ConfigureAwait(false);
    }

    private async Task<string?> RecoverInstalledArchiveLanguageAsync(GogInstalledSnapshot snapshot, CancellationToken ct)
    {
        var settings = await UiThreadHelper.InvokeAsync(() => Workspace.Settings.Downloads).ConfigureAwait(false);
        return settings == null ? null : await Task.Run(
            () => GogArchiveManifestStore.FindInstalledInstallerLanguage(settings, snapshot, ct), ct).ConfigureAwait(false);
    }

    private async Task<GogInstalledSnapshot> RecoverInstalledVersionAsync(MediaItem item, GogInstalledSnapshot snapshot, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(snapshot.InstalledVersion)) return snapshot;
        var stored = await UiThreadHelper.InvokeAsync(() => item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath));
        if (!StoreInstallPathHelper.TryResolveStoredPath(stored, out var path)) return snapshot;
        var version = await Task.Run(() => GogInstallDirectorySafety.ReadInstalledVersion(path, snapshot.StoreGameId, snapshot.Platform), ct);
        if (version == null) return snapshot;
        return await UiThreadHelper.InvokeAsync(() =>
        {
            if (!IsCurrentGogInstallation(item, snapshot) ||
                item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath) != stored ||
                GogInstallDirectorySafety.Assess(path, item, rejectSymbolicLinks: false).Status != GogInstallDirectoryStatus.OwnedDirectory)
                return snapshot;
            item.CustomFields = new Dictionary<string, string>(item.CustomFields, StringComparer.Ordinal)
            {
                [CustomFieldKeyHelper.StoreInstalledVersion] = version
            };
            Workspace.MarkLibraryDirtyAndSaveSoon();
            return snapshot with { InstalledVersion = version };
        });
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
            VerifiedInstallerLanguage: GogInstallerFingerprint.NormalizeOptionalLanguage(fields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage)),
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
            if (!IsCurrentGogInstallation(item, snapshot) ||
                metadata.CheckedUtc is { } at && ReadGogUpdateTimestamp(item.CustomFields,
                    CustomFieldKeyHelper.StoreUpdateLastCheckedUtc) > at)
                return false;
            var currentLanguage = GogInstallerFingerprint.NormalizeOptionalLanguage(
                item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage));
            if (currentLanguage != snapshot.VerifiedInstallerLanguage &&
                (metadata.VerifiedInstallerLanguage == null || currentLanguage != metadata.VerifiedInstallerLanguage))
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

    internal async Task ApplyObservedOfferAsync(MediaItem item, GogObservedOffer observed)
    {
        if (!GogMediaItemStateHelper.CanCheckUpdates(item) || CreateInstalledGogSnapshot(item) is not { } snapshot ||
            snapshot.Platform != observed.Offer.Platform ||
            snapshot.VerifiedInstallerLanguage != null && snapshot.VerifiedInstallerLanguage != observed.Offer.Language)
            return;

        if (snapshot.StoreGameId == observed.Product.Id)
        {
            snapshot = await RecoverInstalledVersionAsync(item, snapshot, CancellationToken.None);
            var package = observed.ToPackage();
            var matches = string.Equals(GogInstallerFingerprint.BuildSignature(package), snapshot.InstalledSignature,
                StringComparison.OrdinalIgnoreCase);
            var recoveredLanguage = snapshot.VerifiedInstallerLanguage == null && !matches &&
                GogInstallerFingerprint.IsProviderSignature(snapshot.InstalledSignature)
                ? await RecoverInstalledArchiveLanguageAsync(snapshot, CancellationToken.None) : null;
            var knownLanguage = snapshot.VerifiedInstallerLanguage ?? recoveredLanguage;
            if (knownLanguage != null && knownLanguage != observed.Offer.Language)
                return;
            if (knownLanguage != null ||
                observed.Offer.Language is "en" or "neutral" ||
                matches)
            {
                var (_, metadata) = GogUpdateCheckService.EvaluateOffer(
                    snapshot with { VerifiedInstallerLanguage = knownLanguage }, package, observed.CheckedAt);
                metadata = metadata with { VerifiedInstallerLanguage = metadata.VerifiedInstallerLanguage ?? recoveredLanguage };
                await ApplyGogUpdateCheckMetadataAsync(item, snapshot, metadata, notifyUpdateFound: false);
            }
            return;
        }

        if (snapshot.StoreGameId != observed.Product.BaseProductId ||
            !snapshot.InstalledDlcs.Any(dlc => dlc.ProductId == observed.Product.Id))
            return;

        var states = snapshot.InstalledDlcs.Where(dlc => dlc.Platform == GogInstallerArchive.GetPlatformName(snapshot.Platform))
            .Select(dlc =>
            {
                var known = _gogInstallService.FindUpdateOffer(dlc.ProductId, snapshot.Platform, snapshot.VerifiedInstallerLanguage);
                if (known == null || known.Product.BaseProductId != snapshot.StoreGameId) return GogDlcUpdateState.Unknown;
                var package = known.ToPackage();
                var signature = GogInstallerFingerprint.BuildSignature(package);
                if (snapshot.VerifiedInstallerLanguage == null && signature != dlc.InstalledProviderSignature &&
                    known.Offer.Language is not ("en" or "neutral")) return GogDlcUpdateState.Unknown;
                return GogDlcUpdateComparer.Evaluate(dlc, new(snapshot.Platform, package.Version, "")
                    { ProviderSignature = signature });
            }).ToArray();
        if (IsCurrentGogInstallation(item, snapshot))
        {
            if (states.Contains(GogDlcUpdateState.UpdateAvailable)) SetGogDlcUpdateAvailability(item, true);
            else if (states.All(state => state == GogDlcUpdateState.UpToDate)) SetGogDlcUpdateAvailability(item, false);
        }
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
        if (providerVerified && GogInstallerFingerprint.NormalizeOptionalLanguage(package.Language) is { } language)
            SetField(fields, CustomFieldKeyHelper.StoreGogVerifiedInstallerLanguage, language);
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
