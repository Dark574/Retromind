using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using Retromind.Services.LocalArchive;
using static Retromind.Services.ArchiveRemoval.ArchiveRemovalBlock;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    internal sealed record RemovalPrompt(string Title, string Message, string Heading, string[] Files, string Confirm, bool ExpandFiles = false);
    private readonly DownloadManagerService? _removalQueue;
    private readonly Func<RemovalPrompt, Task<bool>> _confirmDeletion;
    internal Func<ArchiveRemovalPlan, GogArchiveOverview, IReadOnlyList<GogFamilyRemovalChoice>, Task<GogFamilyRemovalSelection[]?>>? ConfirmFamilyRemoval { get; set; }
    private Task<GogArchiveManifestStore.RemovalIndex>? _removalIndex;
    private CancellationTokenSource? _planning;
    private ArchiveRemovalPlan? _removal;
    private bool _planningFailed;
    private (object? Catalog, object? Row) _planningFor;
    internal Task RemovalReady { get; private set; } = Task.CompletedTask;

    private (object? Catalog, object? Row) RemovalSelection => SelectedGameArchiveRow?.Key.Source switch
    {
        GameArchiveSource.Local => (_localCatalog, SelectedLocalPackage),
        GameArchiveSource.Itch => (SelectedItchPackage?.Entry.Catalog, SelectedItchPackage),
        _ => (_cleanupPreview, SelectedOverviewGeneration)
    };

    private bool ExternalRemoval => ShowLocalDetails || ShowItchDetails;
    private bool CanEditSelectedRemoval => !ExternalRemoval ? CanEditCleanup() : !_disposed && IsArchiveHome && !IsTargetLocked &&
        (ShowLocalDetails ? _localConnected && !_localLoading && !_localBusy : _itchConnected && !_itchLoading);

    public bool ShowsInstallerRemoval => ExternalRemoval ? RemovalSelection.Row != null :
        SelectedOverviewGeneration is { } selected && (selected.Receipt is { IsFullyRemoved: false } || selected.Reference != null);
    public string RemovalLabel => _removal?.CanReturn == true && ExternalRemoval ? DeleteText("Return") :
        _removal?.MetadataOnly == true ? DeleteText("Finish") : _removal?.Operation != null ? DeleteText("Resume") :
        _removal?.RegistrationOnly == true ? DeleteText("EntryAction") :
        GogArchiveStrings.CleanupManualRemove;

    public string RemovalHint => !ShowsInstallerRemoval || IsTargetLocked ? "" :
        _removalQueue == null ? DeleteText("Queue") : _planningFailed ? DeleteText("Changed") : _removal == null ? DeleteText("Preparing") :
        _removal.Block == InUse ? DescribeUse(_removal, _removal.Use) :
        _removal.Block is PendingPublication or PendingRemoval && _removal.Use != ArchiveUse.None
            ? DescribeUse(_removal with { Title = _removal.ProtectionTitle ?? _removal.Title,
                Version = _removal.ProtectionVersion ?? _removal.Version }, _removal.Use) :
        _removal.Block == PendingPublication && _removal.ProtectionTitle != null
            ? Format("Delete.InstallationProtected", "{0} · {1}: an installation or its archive handoff is still open. Check the download manager.",
                _removal.ProtectionTitle, _removal.ProtectionVersion ?? "") :
        _removal.Block == PendingPublication ? DescribeUse(_removal, ArchiveUse.Completion) :
        _removal.Block == PendingRemoval && _removal.ProtectionTitle != null
            ? Format("Delete.CleanupProtected", "{0} · {1}: an earlier cleanup requires recovery. Check the technical details and any available retry action.",
                _removal.ProtectionTitle, _removal.ProtectionVersion ?? "") :
        _removal.Block == None && _removal.Operation != null ? DeleteText(_removal.MetadataOnly ? "PendingMetadata" : "PendingReview") :
        _removal.Block == Uncertain && _cleanupPreview?.Overview.Manifest.Document?.Removal is { } journal
            ? Format("Delete.Uncertain", "Check {0} and {1}.", journal.Directory, journal.Progress.Folder)
            : _removal.Block == Uncertain && ExternalRemoval && _removal.Operation is { } operation
                ? Format("Delete.Uncertain", "Check {0} and {1}.", _removal.Root, Services.ArchiveRemoval.RemovalProgress.WorkspaceName(operation))
                : RemovalReason(_removal.Block);

    private bool CanDeleteInstaller() => ShowsInstallerRemoval && CanEditSelectedRemoval && _removalQueue != null &&
        _removal is { } plan && (plan.CanPlan || ExternalRemoval && plan.CanReturn) &&
        _planningFor == RemovalSelection;

    private void ResetRemoval()
    {
        _planning?.Cancel();
        _planning?.Dispose();
        _planning = null;
        _removal = null;
        _planningFor = default;
        _planningFailed = false;
    }

    private void RemovalUsageChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || IsTargetLocked || _removal == null || _removalQueue == null) return;
        OnPropertyChanged(nameof(SelectedCleanupDetails));
        OnPropertyChanged(nameof(SelectedInstallerCleanup));
        if (_removalQueue.GetRemovalUse(_removal) != _removal.Use || _removal.Block == ArchiveBusy)
        {
            ResetRemoval();
            PrepareRemoval();
        }
    });

    private void PrepareRemoval()
    {
        if (_disposed) return;
        var selection = RemovalSelection;
        if (!IsTargetLocked && _planningFor == selection && _planning != null) return;
        ResetRemoval();
        if (CanEditSelectedRemoval && ShowsInstallerRemoval && _removalQueue is { } manager)
        {
            Func<CancellationToken, Task<ArchiveRemovalPlan>>? prepare = null;
            var settings = _settings();
            if (ShowLocalDetails && _localStore is { } local && _localCatalog is { } catalog && SelectedLocalPackage is { } row)
            {
                var store = local();
                prepare = ct => store.PrepareRemovalAsync(catalog, row.Key, manager, ct);
            }
            else if (ShowItchDetails && _itchArchiveStore is { } itch && SelectedItchPackage is { } package)
                prepare = ct => itch.PrepareRemovalAsync(settings, package.Entry, manager, ct);
            else if (!ExternalRemoval && _removalIndex is { } index && SelectedOverviewGeneration is { } selected &&
                ConfirmedSelectionFor(Root) is { } gogSettings)
                prepare = async ct =>
                {
                    var plan = await (await index).PrepareAsync(gogSettings, selected.ArchiveKey.Product.Id,
                        selected.Key, manager.GetManualArchiveUse, ct);
                    var use = manager.GetRemovalUse(plan);
                    return plan.CanPlan && use != ArchiveUse.None ? plan with { Block = InUse, Use = use } : plan;
                };
            if (prepare != null)
            {
                _planningFor = selection;
                _planning = new();
                RemovalReady = ObserveAsync(RemovalReady, _planning.Token);
            }

            async Task ObserveAsync(Task previous, CancellationToken ct)
            {
                try
                {
                    await previous;
                    ct.ThrowIfCancellationRequested();
                    for (var attempt = 0; ; attempt++)
                    {
                        var plan = await prepare!(ct);
                        if (_disposed || ct.IsCancellationRequested || selection != RemovalSelection || settings != _settings()) return;
                        if (plan.Block == ArchiveBusy && attempt < 2)
                        {
                            await Task.Delay(80, ct);
                            continue;
                        }
                        _removal = plan;
                        NotifyRemoval();
                        return;
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or ItchException)
                {
                    if (_disposed || ct.IsCancellationRequested) return;
                    _planningFailed = true;
                    NotifyRemoval();
                }
            }
        }
        NotifyRemoval();
    }

    private void NotifyRemoval()
    {
        OnPropertyChanged(nameof(SelectedCleanupDetails));
        OnPropertyChanged(nameof(SelectedInstallerCleanup));
        OnPropertyChanged(nameof(CanRetryCleanup));
        OnPropertyChanged(nameof(RetryCleanupLabel));
        RetryCleanup.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowsInstallerRemoval));
        OnPropertyChanged(nameof(RemovalLabel));
        OnPropertyChanged(nameof(RemovalHint));
        OnPropertyChanged(nameof(ItchCleanupHint));
        RemoveReviewedInstaller.NotifyCanExecuteChanged();
    }

    private Task DeleteInstallerAsync(CancellationToken ct) => RunRemovalAsync(ct, returning: false);

    private async Task RunRemovalAsync(CancellationToken ct, bool returning)
    {
        if (ExternalRemoval)
        {
            await RunExternalRemovalAsync(ct);
            return;
        }
        if (!(returning ? CanEditCleanup() && _removal?.CanReturn == true : CanDeleteInstaller()) || _removal is not { } plan || _removalQueue is not { } queue ||
            _removalIndex is not { } index || ConfirmedSelectionFor(Root) is not { } settings ||
            SelectedOverviewGeneration is not { } row || _cleanupPreview is not { } preview) return;
        var accountGeneration = _inventory.ComparisonAccountGeneration;
        IsPackageBusy = true;
        try
        {
            var service = await index;
            GogFamilyRemovalSelection[]? selectedChildren = null;
            if (returning)
            {
                if (!await _confirmDeletion(new(DeleteText("Return"), DeleteText("ReturnWarning"), DeleteText("Files"),
                    [.. plan.Files.Where(f => f.Exclusive).Select(f => f.Name)], DeleteText("ReturnConfirm")))) return;
            }
            else if (!plan.MetadataOnly)
            {
                var candidates = ConfirmFamilyRemoval != null ? await service.PrepareFamilyAsync(_manifestStore, settings, preview, plan, queue, ct,
                    _inventory.ArchiveAccount(accountGeneration)) : [];
                if (!Current()) return;
                if (candidates.Length != 0 && ConfirmFamilyRemoval != null)
                {
                    selectedChildren = await ConfirmFamilyRemoval(plan, preview.Overview, candidates);
                    if (selectedChildren == null || selectedChildren.Any(child => !candidates.Contains(child.Choice))) return;
                }
                else if (!await _confirmDeletion(DescribeRemoval(plan, preview.Overview))) return;
            }
            if (!Current() || ct.IsCancellationRequested) return;
            RemovalProgress = DeleteText(returning ? "Return" : "Working");
            if (!Current()) return;
            var batch = selectedChildren is { Length: > 0 } ? await service.RemoveFamilyAsync(_manifestStore, settings, preview,
                plan, selectedChildren, queue, Current, ct) : (await service.RemoveAsync(_manifestStore, settings, plan, queue, Current), 0);
            var result = batch.Item1;
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            _cleanupFeedback = null;
            _lastComparison = null;
            _knownUpdates = null;
            await ReadOverviewAsync(settings, Root, CancellationToken.None, changed: selectedChildren is { Length: > 0 } ? null : plan);
            if (_disposed || settings != ConfirmedSelectionFor(Root)) return;
            var reason = result == InUse ? DescribeUse(plan, queue.GetRemovalUse(plan)) : RemovalReason(result);
            if (selectedChildren is { Length: > 0 })
            {
                var ordered = selectedChildren.Select(child => child.Choice.Plan!).Append(plan).ToArray();
                var outcome = Format("Delete.FamilyResult", "Removed {0} of {1} selected installer sets. {2}",
                    batch.Item2, ordered.Length, result == None ? "" : reason);
                if (result != None)
                {
                    var names = ordered.Select(entry => $"{entry.Title} · {entry.Version}").ToArray();
                    if (batch.Item2 > 0)
                        outcome += "\n" + Format("Delete.FamilyDone", "Removed: {0}", string.Join(", ", names.Take(batch.Item2)));
                    outcome += "\n" + Format("Delete.FamilyOpen", "Still open: {0}. Open a new preview to continue.",
                        string.Join(", ", names.Skip(batch.Item2)));
                }
                SetManualCleanupOutcome(outcome);
            }
            else if (_overview?.Manifest.Document?.Removal != null && result != None)
                SetManualCleanupOutcome(reason + " " + CleanupNotice);
            else if (_overview?.Manifest.Document?.Removal == null)
                SetManualCleanupOutcome(result != None ? reason : returning ? DeleteText("Returned") :
                    Format("Delete.Success", "Removed {0} · {1}.", plan.Title, row.Version));
        }
        finally
        {
            RemovalProgress = string.Empty;
            IsPackageBusy = false;
        }

        bool Current() => !_disposed && ReferenceEquals(preview, _cleanupPreview) &&
            ReferenceEquals(row, SelectedOverviewGeneration) && settings == ConfirmedSelectionFor(Root) &&
            ReferenceEquals(accountGeneration, _inventory.ComparisonAccountGeneration);
    }

    private async Task RunExternalRemovalAsync(CancellationToken ct)
    {
        if (!CanDeleteInstaller() || _removal is not { } plan || _removalQueue is not { } queue) return;
        var selection = RemovalSelection;
        var provider = SelectedGameArchiveRow!.Key;
        var settings = _settings();
        var retry = false;
        var local = ShowLocalDetails;
        IsPackageBusy = true;
        try
        {
            if (plan.CanReturn)
            {
                if (!await _confirmDeletion(new(DeleteText("Return"), DeleteText("ReturnWarning"), DeleteText("Files"),
                    [.. plan.Files.Where(file => file.Exclusive).Select(file => file.Name)], DeleteText("ReturnConfirm")))) return;
            }
            else if (!plan.MetadataOnly && !await _confirmDeletion(DescribeRemoval(plan, null))) return;
            if (!Current() || ct.IsCancellationRequested) return;
            RemovalProgress = DeleteText(plan.CanReturn ? "Return" : "Working");
            ArchiveRemovalBlock result;
            if (local && selection is (LocalArchiveCatalog catalog, LocalArchivePackageRow row) && _localStore is { } store)
            {
                var removal = await store().RemoveAsync(catalog, row.Key, plan, queue, Current);
                result = removal.Block;
                if (removal.Catalog is { } updated && !_disposed)
                {
                    _localCatalog = updated;
                    if (_localStock != null)
                        _localStock = new(_localStock.Files.Where(pair => updated.Index.Files.ContainsKey(pair.Key)).ToDictionary(StringComparer.Ordinal));
                    UpdateLocalProducts(row.Key.Product);
                    RebuildGameArchiveRows(provider);
                }
                else retry = true;
            }
            else if (!local && selection.Row is ItchArchivePackageRow package && _itchArchiveStore is { } itch)
            {
                var removal = await itch.RemoveAsync(settings, package.Entry, plan, queue, Current);
                result = removal.Block;
                if (removal.Catalog is { } updated && !_disposed)
                {
                    var ids = updated.Manifest.Packages.Select(receipt => receipt.Generation).ToHashSet();
                    _itchPackages = _itchPackages.Where(row => ids.Contains(row.Entry.Receipt.Generation)).Select(row =>
                        new ItchArchivePackageRow(row.Entry with { Catalog = updated })).ToArray();
                    RefreshItchUpdateProjection();
                    RebuildGameArchiveRows(provider);
                    ItchArchiveChanged?.Invoke(package.Entry.ProductKey);
                }
                else retry = true;
            }
            else return;
            _externalRemovalFeedback = result == None ? Format("Delete.Success", "Removed {0} · {1}.", plan.Title,
                plan.Version ?? GameArchiveStrings.Get("Unknown", "Unknown")) : result == InUse
                    ? DescribeUse(plan, queue.GetRemovalUse(plan)) : result == Uncertain && plan.CanReturn
                        ? DeleteText("Returned") : RemovalReason(result);
            OnPropertyChanged(nameof(ExternalRemovalFeedback));
        }
        finally
        {
            RemovalProgress = string.Empty;
            IsPackageBusy = false;
            if (retry && !_disposed)
            {
                if (local) await LoadLocalArchiveAsync();
                else await RefreshItchArchiveAsync();
            }
        }

        bool Current() => !_disposed && selection == RemovalSelection && settings == _settings();
    }

    private string? _externalRemovalFeedback;
    public string? ExternalRemovalFeedback => _externalRemovalFeedback;

    private static string DeleteText(string key) => GogArchiveStrings.Get("Delete." + key, key);

    private static string DescribeUse(ArchiveRemovalPlan plan, ArchiveUse use) => use switch
    {
        ArchiveUse.None => DeleteText("Busy"),
        ArchiveUse.QueueUnavailable => DeleteText("Queue"),
        ArchiveUse.Reserved or ArchiveUse.ActiveTransfer => DeleteText("Use." + use),
        _ => Format("Delete.Use." + use, "{0}", string.IsNullOrWhiteSpace(plan.Version)
            ? plan.Title : $"{plan.Title} · {plan.Version}")
    };

    private static string RemovalReason(ArchiveRemovalBlock block) => block switch
    {
        None => "",
        InUse or ArchiveBusy or PendingPublication => DeleteText("Busy"),
        VolumeUnavailable => DeleteText("MediumMissing"),
        VolumeMismatch => DeleteText("MediumChanged"),
        MissingLease => DeleteText("LeaseMissing"),
        DirectoryUnavailable => DeleteText("DirectoryMissing"),
        PendingRemoval => DeleteText("Other"),
        StaleMetadata => DeleteText("Changed"),
        StorageFailure => DeleteText("Storage"),
        AccessDenied => DeleteText("NoAccess"),
        ReadFailure => DeleteText("ReadFailure"),
        ConflictingAssignment => DeleteText("Ambiguous"),
        UnsafePath => DeleteText("UnsafeEntry"),
        UnsupportedFileSystem => DeleteText("UnsupportedFileSystem"),
        _ => DeleteText("Identity")
    };

    private static string LanguageLabel(string language)
    {
        try { return CultureInfo.GetCultureInfo(language).DisplayName; }
        catch (CultureNotFoundException) { return language; }
    }

    internal static RemovalPrompt DescribeRemoval(ArchiveRemovalPlan plan, GogArchiveOverview? overview)
    {
        var count = plan.Files.Count(f => f.Exclusive);
        var shared = plan.Files.Count(f => f.Shared && f.Current != null);
        var last = overview != null && !overview.Receipts.Any(r => !r.IsFullyRemoved && r.Assignment.ProductId == plan.Key.Product &&
            r.GenerationId != plan.Key.Package && r.Language == plan.Language &&
            GogInstallerArchive.GetPlatformName(r.Platform) == plan.Platform);
        var platform = ItchPlatform.IsSupported(plan.Platform) ? ItchPlatform.Label(plan.Platform!) :
            GameArchiveStrings.Get("Unknown", "Unknown");
        var variant = string.IsNullOrEmpty(plan.Language) ? platform :
            platform + " · " + LanguageLabel(plan.Language);
        var lines = new List<string>
        {
            plan.Title,
            (plan.PackageType == null ? "" : LocalArchiveStrings.Get(plan.PackageType) + " · ") +
                (string.IsNullOrWhiteSpace(plan.Version) ? plan.Files.Single(f => f.EntryPoint).Name :
                    Format("Delete.Version", "Version {0}", plan.Version)) + " · " + variant,
            "",
            Format(count == 1 ? "Delete.Single" : "Delete.Count", "{0} files · {1}", count, Size(plan.ExpectedBytes)),
            "",
            DeleteText(count == 0 ? "EntryOnly" : plan.Key.Provider == DownloadStore.Itch ? "ItchWarning" : "Warning")
        };
        if (plan.SupersedesCleanup) lines.Add(DeleteText("SupersedeCleanup"));
        if (last) lines.Add(DeleteText(plan.Language == null ? "LastUnknown" : "Last"));
        if (shared > 0) lines.Add(Format(shared == 1 ? "Delete.OneShared" : "Delete.Shared", "{0} shared", shared));
        if (plan.Files.Any(f => f.Exclusive && f.State == ArchiveFileState.Changed)) lines.Add(DeleteText("Modified"));
        if (plan.Removed > 0) lines.Add(Format("Delete.Removed", "{0} already deleted", plan.Removed));
        if (plan.Files.Count(f => f.Current == null) > plan.Removed) lines.Add(DeleteText("Absent"));
        var files = plan.Files.Select(f => f.Name + " · " + (f.Current is not { } stamp ? DeleteText("NotPresent") :
            Size(stamp.Size) + " · " + DeleteText(f.Shared ? "Keep" : f.State == ArchiveFileState.Changed ? "ChangedFile" : "Remove"))).ToArray();
        return new(DeleteText(count == 0 ? "EntryTitle" : plan.Key.Provider == DownloadStore.Itch ? "ItchTitle" : "Title"), string.Join(Environment.NewLine, lines),
            DeleteText("Files"), files, DeleteText(count == 0 ? "EntryConfirm" : "Confirm"),
            plan.Files.Any(f => f.Exclusive && f.State == ArchiveFileState.Changed));

        static string Size(long bytes)
        {
            var units = new[] { "B", "KiB", "MiB", "GiB", "TiB" };
            var i = 0;
            var size = (decimal)bytes;
            while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
            return size.ToString("0.##", CultureInfo.CurrentCulture) + " " + units[i];
        }
    }

    internal static string DescribeFamilyChoice(GogFamilyRemovalChoice choice)
    {
        var installer = choice.Installer;
        var unknown = GameArchiveStrings.Get("Unknown", "Unknown");
        var title = choice.Assignment.ProductTitle ?? choice.Assignment.ProductId;
        var platform = installer.Platform is { } known
            ? CultureInfo.InvariantCulture.TextInfo.ToTitleCase(GogInstallerArchive.GetPlatformName(known)) : unknown;
        var language = installer.Language is { Length: > 0 } lang ? LanguageLabel(lang) : unknown;
        var size = installer.Receipt is { } receipt
            ? StoreDiskSpaceHelper.FormatByteSize(receipt.ActiveParts().Aggregate(0L, (total, file) =>
                StoreDiskSpaceHelper.SaturatingAdd(total, file.Size)))
            : installer.CheckedParts is { Count: > 0 } parts && parts.Values.All(part => part != null)
                ? StoreDiskSpaceHelper.FormatByteSize(parts.Values.Aggregate(0L, (total, part) =>
                    StoreDiskSpaceHelper.SaturatingAdd(total, part!.Value.Size))) : unknown;
        var label = $"{title} · {installer.Version ?? unknown} · {platform} · {language} · {size}";
        if (choice.Replacement is { } replacement)
            label += "\n" + Format("Delete.ReplacementVersion", "Replacement: {0}", replacement.VersionLabel ?? unknown);
        if (choice.Protection == GogFamilyRemovalProtection.Blocked && choice.Plan is { } plan)
            return label + "\n" + (plan.Use != ArchiveUse.None ? DescribeUse(plan, plan.Use) :
                plan.Block != None ? RemovalReason(plan.Block) : DeleteText("Busy"));
        if (!choice.CanSelect)
            return label + "\n" + DeleteText("FamilyProtection." + choice.Protection);
        if (!choice.CanSelectAll)
            label += "\n" + DeleteText(choice.UnclearOrder ? "FamilyUnclear" : "FamilyNoLink");
        return label;
    }

    internal static RemovalPrompt DescribeFamilyRemoval(ArchiveRemovalPlan main, GogArchiveOverview overview,
        IReadOnlyList<GogFamilyRemovalSelection> children)
    {
        var original = DescribeRemoval(main, overview);
        var entries = children.Select(child => child.Choice.Plan!).Prepend(main).SelectMany(plan => plan.Files.Select(file =>
            (Path: plan.Directory + "/" + file.Name, File: file))).GroupBy(item => item.Path, StringComparer.Ordinal).ToArray();
        var removable = entries.Where(group => group.All(item => item.File.Exclusive)).Select(group => group.First()).ToArray();
        var bytes = removable.Aggregate(0L, (total, entry) => Retromind.Services.Stores.StoreDiskSpaceHelper.SaturatingAdd(total, entry.File.Current!.Value.Size));
        var parts = entries.Select(group => group.First().Path + " · " + (group.All(item => item.File.Exclusive)
            ? DeleteText("Remove") : group.All(item => item.File.Current == null) ? DeleteText("NotPresent") : DeleteText("Keep"))).ToArray();
        return original with
        {
            Message = original.Message + "\n\n" + Format("Delete.FamilySummary", "{0} selected installer sets · {1} files · {2} releasable", children.Count + 1,
                removable.Length, Retromind.Services.Stores.StoreDiskSpaceHelper.FormatByteSize(bytes)),
            Files = parts, ExpandFiles = true
        };
    }
}
