using System.Globalization;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.Resources;

public static class GogArchiveStrings
{
    public static string Get(string key, string fallback) =>
        Strings.ResourceManager.GetString("GogArchive." + key, Strings.Culture) ?? fallback;

    internal static string Format(string key, string fallback, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, Get(key, fallback), values);

    internal static string IntegrityFinding(GogArchiveIntegrityFinding finding) =>
        Get("Integrity.File." + finding, finding.ToString());

    public static string IgnoredTitle => Get("Ignored.Title", "Ignored files");
    public static string IgnoredExplanation => Get("Ignored.Explanation", "These files are skipped when detecting new GOG installers.");
    public static string IgnoredSizeTip => Get("Ignored.SizeTip", "Logical size of available files; shared inodes are counted once.");
    public static string IgnoredCounterTip => Get("Ignored.CounterTip", "Open ignored entries. Each entry may contain several files.");
    public static string IgnoredSearch => Get("Ignored.Search", "Name, path, title, extension");
    public static string IgnoredMissingOnly => Get("Ignored.MissingOnly", "Show missing files");
    public static string IgnoredRefresh => Get("Ignored.Refresh", "Refresh");
    public static string IgnoredName => Get("Ignored.Name", "File name");
    public static string IgnoredFolder => Get("Ignored.Folder", "Relative folder");
    public static string IgnoredSize => Get("Ignored.Size", "Size");
    public static string IgnoredState => Get("Ignored.State", "State");
    public static string IgnoredAllVisible => Get("Ignored.AllVisible", "Select all visible");
    public static string IgnoredClearSelection => Get("Ignored.ClearSelection", "Clear selection");
    public static string IgnoredRelease => Get("Ignored.Release", "Remove selected ignores…");
    public static string IgnoredOpenFolder => Get("Ignored.OpenFolder", "Open folder");
    public static string IgnoredAdd => Get("Ignored.Add", "Ignore…");

    public static string SearchProductUpdates => Get("Updates.SearchProduct", "Check for GOG updates");
    public static string RetryDirectArchive => Get("RetryDirectArchive", "Retry archiving");
    public static string ArchiveUpdateHint => Get("Updates.ArchiveHint", "Updates for archived GOG variants are added to the download queue automatically.");

    internal static string DescribeCheckProblem(GogArchiveCheckProblem problem) =>
        problem.Field == GogArchiveCheckField.FileList
            ? Get("Updates.Issue.FileList", "The provider returned an inconsistent installer file list. Retry or select the installer manually.")
            : problem.Endpoint == GogArchiveApiEndpoint.Checksum && problem.Issue is GogArchiveCheckIssue.Network or GogArchiveCheckIssue.HttpError
            ? Get("Updates.Issue.ChecksumRequestFailed", "The checksum document could not be retrieved. Retry the product check.")
            : Get("Updates.Issue." + problem.Issue, "The comparison could not be completed. Retry the product check.");

    internal static string CheckField(GogArchiveCheckField field) => field switch
    {
        GogArchiveCheckField.ChecksumLink => "checksum",
        GogArchiveCheckField.Document => Get("Updates.Field.Document", "Checksum document"),
        GogArchiveCheckField.Root => "file",
        GogArchiveCheckField.ContentType => "Content-Type",
        GogArchiveCheckField.ContentLength => "Content-Length",
        GogArchiveCheckField.ResponseHeaders => Get("Updates.Field.ResponseHeaders", "Response headers"),
        GogArchiveCheckField.TotalSize => "total_size",
        GogArchiveCheckField.Md5 => "md5",
        GogArchiveCheckField.Available => "available",
        GogArchiveCheckField.FileList => Get("Updates.Field.FileList", "Installer file list"),
        _ => Get("OverviewUnknown", "Unknown")
    };

    internal static string ChecksumFormat(GogChecksumResponseFormat format) => format switch
    {
        GogChecksumResponseFormat.Xml => "XML",
        GogChecksumResponseFormat.BinaryOctetStream => "binary/octet-stream",
        GogChecksumResponseFormat.ApplicationOctetStream => "application/octet-stream",
        GogChecksumResponseFormat.Missing => Get("Updates.Format.Missing", "Not specified"),
        _ => Get("Updates.Format.Other", "Other format")
    };

    public static string OverviewInstallerSets => Get("Manager.InstallerSets", "Installer sets");
    public static string RevokeAutomaticRemoval => Get("Original.RevokeAutomaticRemoval", "Revoke removal approval");
    public static string CleanupAll => Get("Cleanup.All", "All installer sets");
    public static string ClearSearch => Get("ClearSearch", "Clear search");
    public static string ConfirmOriginalRevocation => Get("Original.ConfirmRevocation", "Revoke automatic removal approval for this installer set?");
    public static string OriginalCancel => Get("Original.Cancel", "Cancel operation");
    public static string OriginalSaving => Get("Original.Saving", "Saving decision…");
    public static string OriginalSaved => Get("Original.Saved", "Decision saved.");
    public static string OriginalInterrupted => Get("Original.Interrupted", "Operation cancelled.");
    public static string OriginalError => Get("Original.Error", "Could not read or save the approval. Check the archive medium, file changes and access, then reload the archive overview.");

    public static string OpenArchiveFolder => Get("OpenArchiveFolder", "Open archive folder");
    public static string ChangeArchiveFolder => Get("ChangeArchiveFolder", "Change folder assignment");
    public static string RemoveArchiveAssignment => Get("RemoveArchiveAssignment", "Remove assignment");
    public static string RestoreManifest => Get("RestoreManifest", "Restore previous archive state");
    public static string RecoveryFromBackup => Get("Recovery.FromBackup", "Restore from metadata backup");
    public static string ReconstructArchive => Get("Recovery.Reconstruct", "Reconstruct archive from package receipts");
    public static string RestoreManifestHint => Get("Recovery.PreviousHint", "Replaces the current archive manifest with the previous valid version.");
    public static string RestoreBackupHint => Get("Recovery.BackupHint", "Choose a backup for this archive and review the missing metadata before restoring it.");
    public static string ReconstructArchiveHint => Get("Recovery.ReconstructHint", "Use existing package receipts to recover folder assignments. Assignments without receipts may be lost.");
    public static string RecoveryManifestLabel => Get("Recovery.Manifest", "Archive manifest");
    public static string RecoveryRecordedLabel => Get("Recovery.Recorded", "Documented installer sets");
    public static string RecoveryIssuesLabel => Get("Recovery.Issues", "Metadata problems");
    public static string RecoveryPreviousLabel => Get("Recovery.Previous", "Previous archive state");
    public static string RecoveryBackupLabel => Get("Recovery.LastComplete", "Latest complete archive backup");
    public static string RecoveryNoSource => Get("Recovery.NoSource", "There is currently no validated recovery source for this archive.");
    public static string RecoveryChoose => Get("RecoveryChoose", "Choose the assignments to restore.");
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
    public static string CheckInstallerIntegrity => Get("Integrity.CheckInstaller", "Check installer");
    public static string CheckAllIntegrity => Get("Integrity.CheckAll", "Check entire archive");
    public static string IntegrityFindings => Get("Integrity.Findings", "Show findings");
    public static string RebindInstallerIdentities => Get("Integrity.Rebind", "Update file identities");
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
    public static string Updates => Get("Updates.Title", "Updates");
    public static string SearchUpdates => Get("Updates.Search", "Check for updates");
    public static string InstalledUpdates => Get("Updates.Installed", "Installed games");
    public static string QueueMarkedSelection => Get("Updates.QueueMarked", "Queue selected updates");
    public static string ReloadCatalog => Get("Picker.Reload", "Reload GOG library");
    public static string HideArchivedGames => Get("Picker.HideArchivedGames", "Hide games with complete local sets");
    public static string LocalInstallerPresence => Get("Picker.LocalInstallers", "Local installer sets");
    public static string ReloadOverview => Get("ReloadOverview", "Reload overview");
    public static string CleanupManualRemove => Get("Cleanup.ManualRemove", "Delete installer…");
    public static string CleanupSafety => Get("Cleanup.Safety", "Removal requires approval and a verified replacement.");
    public static string CleanupKeep => Get("Cleanup.Keep", "Keep all installer versions");
    public static string CleanupRemove => Get("Cleanup.Remove", "Remove superseded installers after successful archiving");
    public static string CleanupIncludeImported => Get("Cleanup.IncludeImported", "Also include imported installers verified against GOG");
    internal static string DescribeRetention(DownloadSettings selection, bool warningsOnly = false) => GogArchiveVolume.ReadRetentionStatus(selection) switch
    {
        GogArchiveRetentionStatus.CleanupEffective => warningsOnly ? string.Empty : CleanupRemove,
        GogArchiveRetentionStatus.ConsentInactive => Get("Cleanup.ConsentInactive",
            "Cleanup approval is saved. It does not apply to the currently connected archive drive."),
        GogArchiveRetentionStatus.VolumeUnavailable => Get("Cleanup.VolumeUnavailable",
            "The archive drive is unavailable or could not be verified. Automatic cleanup is paused."),
        _ => warningsOnly ? string.Empty : CleanupKeep
    };
    public static string CleanupRetry => Get("Cleanup.Retry", "Retry cleanup");
    public static string CleanupCheck => Get("Cleanup.Check", "Check predecessor and replacement");
    public static string CleanupPrevious => Get("Cleanup.Previous", "Predecessor");
    public static string CleanupReplacement => Get("Cleanup.Replacement", "Replacement");
    public static string SearchTitles => Get("SearchTitles", "Find a game by title");
    public static string AnyStatus => Get("AnyStatus", "All statuses");
    public static string AnyPlatform => Get("AnyPlatform", "All platforms");
    public static string AnyLanguage => Get("AnyLanguage", "All languages");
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
    public static string RunLocalCheck => Get("Manager.CheckLocal", "Check local archive");
    public static string VerifySelectedSet => Get("Manager.VerifySelected", "Verify selected installer set");
    public static string AnyLocalStatus => Get("Manager.AnyLocal", "All local statuses");
    public static string AnyOfferStatus => Get("Manager.AnyOffer", "All GOG statuses");
    public static string OfferAndLocal => Get("Manager.OfferAndLocal", "GOG / Local");
    public static string AssignmentEvidence => Get("Manager.AssignmentEvidence", "Assignment and evidence");
    public static string UnassignedInstallers => Get("Manager.UnassignedInstallers", "Unassigned installer sets and additional files");
    public static string ArchiveWideIssues => Get("Manager.ArchiveIssues", "Archive-wide issues");
    public static string ArchiveReview => Get("Manager.ArchiveReview", "Review archive-wide findings");
    public static string OpenImport => Get("Local.OpenImport", "Open import assistant");
    public static string VerifyLocalInstallers => Get("Local.Verify", "Verify installers in assigned folders");

    internal static string LocalFinding(GogArchiveLocalFinding finding)
    {
        var label = finding.Installer switch
        {
            { AdditionalPart: true } => Get("Local.AdditionalInstallerPart", "Additional installer part to review"),
            { HasExplicitBinding: true } => Get("Local.AssignedInstallerWithoutReceipt", "Assigned installer set without a package receipt"),
            _ => Get("Local." + finding.Kind, finding.Kind.ToString())
        };
        return finding.Installer?.HasNumberingGap == true ? label + " · " + IncompleteInstallerParts : label;
    }

    internal static string IncompleteInstallerParts =>
        Get("Local.IncompleteInstallerParts", "Numbered installer parts are missing or ambiguous");

    internal static string DescribeLocalCheck(GogArchiveLocalCheck report)
    {
        if (report.Status == GogArchiveLocalStatus.Running)
            return Get("Manager.LocalRunning", "Local archive check is running…");
        var status = string.Format(CultureInfo.CurrentCulture, Get("Local.Status." + report.Status, report.Status.ToString()),
            report.ProductCount, report.Findings.Count);
        if (report.ManifestStatus is { } manifest)
            status += " " + Get("Manifest." + manifest, manifest.ToString());
        return $"{report.CheckedAt.ToLocalTime():g} · {status}";
    }

    public static string ImportSave => Get("Import.Save", "Save assignments only");
    public static string GogColumn => Get("Presentation.GogColumn", "GOG");
    public static string LocalColumn => Get("Presentation.LocalColumn", "Local");
    public static string ProductGogStatus => Get("Presentation.ProductGogStatus", "GOG status");
    public static string ProductLocalStatus => Get("Presentation.ProductLocalStatus", "Local files");
    public static string ProductArchiveSize => Get("Presentation.ProductArchiveSize", "Archive size");
    public static string CompactCheckInstaller => Get("Presentation.CompactCheckInstaller", "Check installer");
    public static string InstallerLanguage => Get("Presentation.InstallerLanguage", "Language");
    public static string InstallerSize => Get("Presentation.InstallerSize", "Size");
    public static string SelectedInstaller => Get("Presentation.SelectedInstaller", "Selected installer");
    public static string InstallerIntegrity => Get("Presentation.InstallerIntegrity", "Integrity");
    public static string ImportInstallersCompact => Get("Presentation.ImportInstallers", "Import installers");
    public static string InstallerPlatform => Get("Presentation.InstallerPlatform", "Platform");
}
