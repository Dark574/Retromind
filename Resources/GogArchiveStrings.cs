using System.Globalization;
using Retromind.Services.Stores.Gog;

namespace Retromind.Resources;

public static class GogArchiveStrings
{
    public static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("GogArchive." + key, Strings.Culture) ?? fallback;

    public static string OverviewInstallerSets => Get("Manager.InstallerSets", "Installer sets");
    public static string ManageOriginalApprovals => Get("Original.Manage", "Manage automatic removal approvals");
    public static string ApproveAutomaticRemoval => Get("Original.AutomaticRemoval", "Approve automatic removal");
    public static string RevokeAutomaticRemoval => Get("Original.RevokeAutomaticRemoval", "Revoke removal approval");
    public static string CleanupAll => Get("Cleanup.All", "All cleanup statuses");
    public static string OriginalAllStatuses => Get("Original.AllStatuses", "All");
    public static string OriginalStatusFilter => Get("Original.StatusFilter", "Approval status");
    public static string OriginalOfferHint => Get("Original.OfferHint", "Review the original installers that can be approved for future replacement.");
    public static string OriginalProposedReplacement => Get("Original.ProposedReplacement", "Proposed replacement");
    public static string OriginalVariantUnproven => Get("Original.VariantUnproven", "The original installer’s language and group are unconfirmed.");
    public static string ConfirmOriginalApproval => Get("Original.ConfirmApproval", "Allow automatic removal of the listed original files once a verified replacement has been archived and any required installation has succeeded?");
    public static string ConfirmOriginalRevocation => Get("Original.ConfirmRevocation", "Revoke automatic removal approval for the listed installer sets?");
    public static string OriginalDone => Get("Original.Done", "Done");
    public static string OriginalLater => Get("Original.LaterAction", "Later");
    public static string OriginalGroup => Get("Original.Group", "Group {0}");
    public static string OriginalSelectWithVariant => Get("Original.SelectWithVariant", "Mark eligible sets");
    public static string OriginalProvenVariant => Get("Original.ProvenVariant", "The original variant is documented by a package receipt.");
    public static string OriginalEmpty => Get("Original.Empty", "No matching original installer sets.");
    public static string OriginalProgress => Get("Original.Progress", "{0} of {1} sets saved · {2} read");
    public static string OriginalCleanupHistory => Get("Original.CleanupHistory", "Cleanup history");
    public static string OriginalVariant => Get("Original.Variant", "Allowed replacement variant");
    public static string OriginalChoose => Get("Original.Choose", "Choose a variant");
    public static string OriginalLoad => Get("Original.Load", "Load variants for this product");
    public static string OriginalApprove => Get("Original.Approve", "Approve");
    public static string OriginalExclude => Get("Original.Exclude", "Exclude");
    public static string OriginalRevoke => Get("Original.Revoke", "Revoke approval");
    public static string OriginalCancel => Get("Original.Cancel", "Cancel operation");
    public static string OriginalOpen => Get("Original.Open", "Awaiting decision");
    public static string OriginalProtected => Get("Original.Protected", "Protected");
    public static string OriginalChanged => Get("Original.Changed", "Changed – approval invalid");
    public static string OriginalSaved => Get("Original.Saved", "Decision saved.");
    public static string OriginalNoVariants => Get("Original.NoVariants", "No suitable variant could be loaded. Check your GOG sign-in and the available offers.");
    public static string OriginalInterrupted => Get("Original.Interrupted", "Interrupted. Decisions for completed sets have been saved.");
    public static string OriginalError => Get("Original.Error", "Could not read or save the approvals. Check the archive medium, file changes and access, then reopen the list.");

    public static string Scan => Get("Scan", "Scan archive");
    public static string ManualId => Get("ManualId", "GOG title or product ID");
    public static string Assign => Get("Assign", "Save assignment");
    public static string AssignFolderDirectly => Get("AssignFolderDirectly", "Assign a folder directly");
    public static string ChooseAssignmentFolder => Get("ChooseAssignmentFolder", "Choose folder");
    public static string OpenArchiveFolder => Get("OpenArchiveFolder", "Open archive folder");
    public static string ChangeArchiveFolder => Get("ChangeArchiveFolder", "Change folder assignment");
    public static string RemoveArchiveAssignment => Get("RemoveArchiveAssignment", "Remove assignment");
    public static string Installers => Get("Installers", "Installer sets");
    public static string Protected => Get("Protected", "Unverified or protected files");
    public static string AssignmentPath => Get("AssignmentPath", "Relative folder path");
    public static string RestoreManifest => Get("RestoreManifest", "Restore previous manifest");
    public static string Packages => Get("Packages", "Package receipts");
    public static string AdoptSelected => Get("AdoptSelected", "Verify and take over selected set");
    public static string AdoptBulk => Get("AdoptBulk", "Verify and take over confirmed scope");
    public static string LoadReceipts => Get("LoadReceipts", "Load package receipts");
    public static string FindRecovery => Get("FindRecovery", "Find recovery proposals");
    public static string RecoverSelected => Get("RecoverSelected", "Restore selected assignments");
    public static string Overview => Get("Overview", "Archive overview");
    public static string Attention => Get("Manager.Attention", "Needs attention");
    public static string DownloadInstaller => Get("Manager.Download", "Download installer");
    public static string ImportExisting => Get("Manager.Import", "Import existing installers");
    public static string Manage => Get("Manager.Manage", "Manage");
    public static string RestoreArchive => Get("Manager.Restore", "Restore archive metadata");
    public static string ArchiveAttention => Get("Manager.ArchiveAttention", "Archive-wide findings");
    public static string ProductFindings => Get("Manager.ProductFindings", "Package receipt findings");
    public static string VerificationFindings => Get("Manager.VerificationFindings", "Findings from the last verification");
    public static string OfflineIntegrityScope => Get("Integrity.Scope", "Checks documented generations against stored SHA-256 values.");
    public static string CheckInstallerIntegrity => Get("Integrity.CheckInstaller", "Check installer");
    public static string CheckAllIntegrity => Get("Integrity.CheckAll", "Check entire archive");
    public static string IntegrityFindings => Get("Integrity.Findings", "Show findings");
    public static string ProviderVerification => Get("Integrity.Provider", "Compare installers with GOG");
    public static string SelectAll => Get("Updates.SelectAll", "Select all");
    public static string SetupTitle => Get("Manager.SetupTitle", "Set up the installer archive");
    public static string LoadingArchive => Get("Manager.LoadingArchive", "Loading archive…");
    public static string BackToArchive => Get("Manager.Back", "Back to archive overview");
    public static string GameColumn => Get("Manager.Game", "Game");
    public static string PlatformColumn => Get("Manager.Platform", "Platform");
    public static string VersionColumn => Get("Manager.Version", "Version");
    public static string ToggleDlcs => Get("Manager.ToggleDlcs", "Show or hide DLCs");
    public static string OfferStatus => Get("Manager.Offer", "GOG availability");
    public static string TechnicalDetails => Get("Manager.Technical", "Technical details");
    public static string OverviewProductId => Get("OverviewProductId", "GOG product ID");
    public static string IntegrityScope => Get("Manager.IntegrityScope", "Verify installers against available provider checksums or documented historical packages.");
    public static string Updates => Get("Updates.Title", "Updates");
    public static string SearchUpdates => Get("Updates.Search", "Check for updates");
    public static string InstalledUpdates => Get("Updates.Installed", "Installed games");
    public static string ArchiveUpdates => Get("Updates.Archive", "GOG offline installers");
    public static string QueueMarkedSelection => Get("Updates.QueueMarked", "Queue selected updates");
    public static string ResolveVariants => Get("Picker.Resolve", "Show variants and owned DLCs");
    public static string ReloadCatalog => Get("Picker.Reload", "Reload GOG library");
    public static string InventoryActions => Get("InventoryActions", "Inventory and management");
    public static string ReloadOverview => Get("ReloadOverview", "Reload overview");
    public static string CheckUpdates => Get("CheckUpdates", "Check for installer updates");
    public static string QueueMarkedUpdates => Get("Queue.Marked", "Queue marked updates");
    public static string QueueAllUpdates => Get("Queue.All", "Queue all archive updates");
    public static string QueueMarkUpdate => Get("Queue.Mark", "Mark archive update");
    public static string CleanupManualRemove => Get("Cleanup.ManualRemove", "Remove old installer");
    public static string CleanupSafety => Get("Cleanup.Safety", "Removal requires approval and a verified replacement.");
    public static string CleanupKeep => Get("Cleanup.Keep", "Keep all installer versions");
    public static string CleanupRemove => Get("Cleanup.Remove", "Remove superseded installers after successful replacement");
    public static string CleanupRetry => Get("Cleanup.Retry", "Retry cleanup");
    public static string CleanupCheck => Get("Cleanup.Check", "Check predecessor and replacement");
    public static string CleanupPrevious => Get("Cleanup.Previous", "Predecessor");
    public static string CleanupReplacement => Get("Cleanup.Replacement", "Replacement");
    public static string CheckProductOffer => Get("CheckProductOffer", "Check selected GOG offer");
    public static string IntegrityNote => Get("IntegrityNote", "The overview uses saved receipts. File integrity has not been rechecked.");
    public static string SearchTitles => Get("SearchTitles", "Find a game by title");
    public static string AnyStatus => Get("AnyStatus", "All statuses");
    public static string AnyPlatform => Get("AnyPlatform", "All platforms");
    public static string AnyLanguage => Get("AnyLanguage", "All languages");
    public static string MetadataProblems => Get("MetadataProblems", "Metadata problems");
    public static string ImportTitle => Get("Import.Title", "Import assistant");
    public static string ImportCandidates => Get("Import.Candidates", "Product candidates");
    public static string ImportVerificationResults => Get("Import.VerificationResults", "Verification results");
    public static string ImportShowResults => Get("Import.Results.Show", "Show results");
    public static string ImportResultsOpenFailed => Get("Import.Results.OpenFailed",
        "The results window could not open. The report is still available. Try opening it again.");
    public static string ImportResultProduct => Get("Import.Results.Product", "Game or DLC");
    public static string ImportResultInstaller => Get("Import.Results.Installer", "Local installer");
    public static string ImportResultStatus => Get("Import.Results.Status", "Result");
    public static string ImportResultFinding => Get("Import.Results.Finding", "Finding");
    public static string ImportResultEmpty => Get("Import.Results.Empty", "No results match this filter.");
    public static string ImportCopyReport => Get("Import.Results.Copy", "Copy report");
    public static string ImportFind => Get("Import.Find", "Find folder suggestions");
    public static string ImportReviewMenu => Get("Import.ReviewMenu", "Review open assignments");
    public static string ImportReviewOpen => Get("Import.ReviewOpen", "Check open cases");
    public static string ImportContinueReview => Get("Import.ContinueReview", "Continue metadata check");
    public static string ImportDiscard => Get("Import.Discard", "Discard preview");
    public static string ImportIgnoreSelected => Get("Import.IgnoreSelected", "Ignore selected");
    public static string ImportShowIgnored => Get("Import.ShowIgnored", "Show ignored entries");
    public static string ImportRestoreIgnored => Get("Import.RestoreIgnored", "Stop ignoring selected");
    public static string ImportProductColumn => Get("Import.ProductColumn", "GOG product");
    public static string ImportStatusColumn => Get("Import.StatusColumn", "Status");
    public static string ImportFolderColumn => Get("Import.FolderColumn", "Folder");
    public static string ImportInstallerColumn => Get("Import.InstallerColumn", "Local installer");
    public static string ImportKindColumn => Get("Import.KindColumn", "Type");
    public static string ImportSearchProducts => Get("Import.SearchProducts", "Find title or GOG product ID");
    public static string ImportLibraryProducts => Get("Import.LibraryProducts", "Candidate products and GOG library");
    public static string ImportUseChoice => Get("Import.UseChoice", "Use this product");
    public static string ImportRemoveChoice => Get("Import.RemoveChoice", "Remove assignment");
    public static string ImportFetchDlcs => Get("Import.FetchDlcs", "Retry loading DLCs");
    public static string ImportFetchTitle => Get("Import.FetchTitle", "Load GOG title");
    public static string ImportSelectAll => Get("Import.SelectAll", "Mark all unambiguous suggestions");
    public static string ImportResume => Get("Import.Resume", "Resume pending verifications");
    public static string ImportSaveAndVerify => Get("Import.SaveAndVerify", "Save and verify");
    public static string ImportMoreActions => Get("Import.MoreActions", "More import actions");
    public static string LocalCheck => Get("Local.Title", "Local archive check");
    public static string OpenImport => Get("Local.OpenImport", "Open import assistant");
    public static string VerifyLocalInstallers => Get("Local.Verify", "Verify installers in assigned folders");

    internal static string LocalFinding(GogArchiveLocalFindingKind kind) => Get("Local." + kind, kind.ToString());

    internal static string DescribeLocalCheck(GogArchiveLocalCheck report)
    {
        var status = string.Format(CultureInfo.CurrentCulture, Get("Local.Status." + report.Status, report.Status.ToString()),
            report.ProductCount, report.Findings.Count);
        if (report.ManifestStatus is { } manifest)
            status += " " + Get("Manifest." + manifest, manifest.ToString());
        return $"{report.CheckedAt.ToLocalTime():g} · {status}";
    }

    public static string ImportSave => Get("Import.Save", "Save assignments only");
}
