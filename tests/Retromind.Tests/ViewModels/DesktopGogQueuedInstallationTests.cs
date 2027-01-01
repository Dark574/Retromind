using Retromind.Tests.Services.Stores.Gog;
using System.Collections.ObjectModel;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed partial class DesktopGogQueuedInstallationTests
{
    private const string GameId = "123";
    private const string GameTitle = "GOG queue fixture";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("wine", "wine")]
    [InlineData("missing", null)]
    public async Task PreparationComparisonWindowsUpdatePreservesPreferencesBeforeDecline(
        string preferredRunner, string? selectedRunner)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(root.GetPath("starts"), "windows-dialog");
        using var http = new HttpClient(transport);
        var (settings, _, _) = await SeedAsync(root, http, "windows-dialog", repair: true, archive: false);
        settings.Downloads = settings.Downloads with { GameArchiveDisabled = true, KeepGogInstallers = true };
        settings.RunnerVersions = [new() { Id = "wine", Name = "Wine", Path = "/fixture/wine", Kind = RunnerVersionKind.Wine }];
        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: false);
        var fields = desktop.Item.CustomFields;
        fields[CustomFieldKeyHelper.StoreInstallPlatform] = "windows";
        fields[CustomFieldKeyHelper.StoreInstallRunnerVersionId] = preferredRunner;
        fields[CustomFieldKeyHelper.StoreInstallWindowsInstallerPreference] = "32";
        GogInstallDialogViewModel? dialog = null;
        desktop.DialogOpened = vm => dialog = vm;
        var result = await desktop.InstallDirectlyAsync();
        Assert.Equal(DesktopGogWorkflow.GogInstallationPhase.StoppedBeforeExecution, result.Phase);
        Assert.NotNull(dialog);
        Assert.Equal(GogInstallPlatform.Windows, dialog.SelectedPlatform?.Platform);
        Assert.Equal(selectedRunner, dialog.SelectedRunner?.Id);
        Assert.Equal(GogWindowsInstallerPreference.Prefer32, dialog.SelectedWindowsInstallerPreference?.Value);
        Assert.Equal(fields[CustomFieldKeyHelper.StoreInstallPath], dialog.InstallPath);
        Assert.False(dialog.ShowCleanInstallOption);
        Assert.False(dialog.CanArchiveInstallers);
        Assert.False(dialog.KeepOfflineInstallers);
        Assert.Equal(0, transport.Downloads);
        Assert.Equal(0, transport.Starts);
    }

    [Fact]
    public async Task PreparedUpdate_AmbiguousTargetKeepsTheOriginalInstallerForManualRetry()
    {
        using var root = new TemporaryDirectory();
        using var scope = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(root.GetPath("starts"), "declined");
        using var http = new HttpClient(transport);
        var (settings, job, _) = await SeedAsync(root, http, "declined", repair: false, archive: false);
        Assert.NotNull(job.GogPlan?.Base.Staging);
        var installer = Path.Combine(GogInstallerArchive.GetKnownStagingDirectory(job)!, "setup.sh");
        var original = await File.ReadAllBytesAsync(installer);
        using var denied = new DeniedFamilyRequests();
        using var offline = new HttpClient(denied);
        await using (var desktop = await DesktopSession.StartAsync(root, settings, offline, accept: false))
        {
            var duplicate = new MediaNode("Second") { Items = [new MediaItem("Other") { Id = job.ItemId }] };
            // The installed game still comes first, and only it matches the product.
            await UiThreadHelper.InvokeAsync(() => desktop.Roots.Insert(0, duplicate));
            var blocked = await desktop.RequestAsync(job, repair: false, viaDownloadManager: true);
            Assert.Equal(DownloadState.Failed, blocked.State);
            Assert.Equal(DownloadReason.GameUnavailable, blocked.Reason);
            Assert.Empty(desktop.StatesAtDialog);
            Assert.Null(blocked.PendingInstallation);
            Assert.False(blocked.RepairRequested);
            await UiThreadHelper.InvokeAsync(() => desktop.Roots.Remove(duplicate));
        }

        var saved = ReadStoredJob(root);
        Assert.Equal(JsonSerializer.Serialize(job with
        {
            State = DownloadState.Failed, Reason = DownloadReason.GameUnavailable,
            InstallRequested = true, OverrideWindow = true
        }), JsonSerializer.Serialize(saved));
        Assert.Equal(original, await File.ReadAllBytesAsync(installer));
        await using var reopened = await DesktopSession.StartAsync(root, settings, offline, accept: false);
        Assert.Equal(DownloadState.Failed, reopened.CurrentJob.State);
        Assert.True(reopened.RetryJob(job.Id));
        var declined = await WaitForFamilyAsync(reopened);
        Assert.Equal(DownloadState.InstallationPending, declined.State);
        Assert.Equal([DownloadState.Installing], reopened.StatesAtDialog);
        Assert.Equal(job.Id, reopened.JobAtDialog!.Id);
        Assert.Equal(job.GogPlan.Base.Staging, reopened.JobAtDialog.GogPlan!.Base.Staging);
        Assert.Equal(0, denied.Count);
        Assert.Equal(0, transport.Starts);
    }

    [Fact]
    public async Task PreparedUpdateInstallsFromHistoricalArchiveAfterRestart()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(root.GetPath("starts"), "registered-archive-update");
        using var http = new HttpClient(transport);
        var (settings, job, _) = await SeedAsync(root, http, "registered-archive-update", false, false);
        var receipt = Assert.Single((await new GogArchiveManifestStore().LoadOverviewAsync(settings.Downloads)).Receipts);
        var marker = root.GetPath("Offline", receipt.Assignment.RelativePath, receipt.FileName);
        var json = JsonNode.Parse(File.ReadAllBytes(marker))!;
        foreach (var part in json["files"]!.AsArray())
            part!["fileIdentity"]!.AsObject().Remove("mode");
        var historical = json.ToJsonString();
        File.WriteAllText(marker, historical);
        var before = transport.Downloads;

        await using var desktop = await DesktopSession.StartAsync(root, settings, http, accept: true);
        var installed = await desktop.RequestAsync(job, false);
        Assert.Equal(DownloadState.Completed, installed.State);
        Assert.Equal(DownloadReason.None, installed.Reason);
        Assert.False(installed.GogArchivePendingAfterInstall);
        Assert.Equal(1, transport.Starts);
        Assert.Equal(before, transport.Downloads);
        Assert.Equal(historical, File.ReadAllText(marker));
        Assert.False(Directory.Exists(GogInstallerArchive.GetKnownStagingDirectory(job)));
    }

    [Theory]
    [InlineData("declined", "InstallationPending", "ManualGogInstallation", true)]
    [InlineData("missing", "Failed", "GogPreparedSourceUnavailable", true)]
    [InlineData("changed", "Failed", "GogPreparedSourceUnavailable", true)]
    [InlineData("legacy-staging", "Failed", "GogPreparationRequired", true)]
    [InlineData("installer-failed", "RepairRequired", "InstallInterrupted", true)]
    [InlineData("repair-declined", "RepairRequired", "InstallInterrupted", true)]
    [InlineData("repair-other-revision", "Paused", "UpdatePendingAfterRepair", true)]
    [InlineData("post-save-fault", "Completed", "None", true)]
    [InlineData("archive-with-local-proof", "Completed", "None", true)]
    [InlineData("registered-archive-update", "Completed", "None", true)]
    public async Task ExplicitQueueInstallationPreservesItsOutcome(
        string scenario, string state, string reason, bool payloadReady)
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(temp.GetPath("starts"), scenario);
        using var http = new HttpClient(transport, disposeHandler: false);
        var repair = scenario.StartsWith("repair-", StringComparison.Ordinal);
        var archive = scenario == "archive-with-local-proof";
        var registered = scenario == "registered-archive-update";
        var badSource = scenario is "missing" or "changed";
        var legacyStaging = scenario == "legacy-staging";
        var declined = scenario.EndsWith("declined", StringComparison.Ordinal);
        var (settings, job, revision) = await SeedAsync(temp, http, scenario, repair, archive);
        var downloaded = transport.Downloads;

        await using (var desktop = await DesktopSession.StartAsync(temp, settings, http, accept: !declined,
                         failAfterSave: scenario == "post-save-fault"))
        {
            var result = await desktop.RequestAsync(job, repair);
            Assert.Equal((Enum.Parse<DownloadState>(state), Enum.Parse<DownloadReason>(reason), payloadReady),
                (result.State, result.Reason, result.PayloadReady));
            Assert.Equal(job.Id, result.Id);
            Assert.Null(result.PendingInstallation);
            Assert.False(result.RepairRequested);
            Assert.Equal(scenario == "installer-failed" || badSource || legacyStaging, result.InstallRequested);
            Assert.Equal(job.Revision, result.Revision);
            Assert.Equal(payloadReady ? job.PayloadRevision : null, result.PayloadRevision);
            Assert.Equal(legacyStaging ? [] : [DownloadState.Installing], desktop.StatesAtDialog);
            Assert.Equal(legacyStaging ? [] : [(archive || registered, !registered)], desktop.ArchivingAtDialog);
            if (badSource)
                Assert.Contains("is unavailable or has changed", Assert.Single(desktop.UnexpectedWindows), StringComparison.Ordinal);
            else
                Assert.Empty(desktop.UnexpectedWindows);
            Assert.Empty(desktop.Errors.WarningsAndErrors);

            var success = scenario is "repair-other-revision" or "post-save-fault" or "archive-with-local-proof" or
                "registered-archive-update";
            var saved = StoreInstallationReceipt.Read(Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items));
            Assert.Equal(success ? 1 : 0, desktop.Publications);
            if (success)
            {
                Assert.Equal(revision, saved?.Revision);
                Assert.Equal(GameId, saved?.StoreGameId);
                Assert.Equal("linux", saved?.Platform);
                Assert.Equal(["applied", "published", "confirmed"], desktop.PersistenceEvents);
                Assert.Equal(1, transport.Starts);
                Assert.Equal(scenario == "post-save-fault", desktop.PostSaveFaultReached);
                Assert.Equal([false], desktop.CancelAvailability);
                await WaitForStagingReleaseAsync(job);
            }
            else
            {
                Assert.Null(saved);
                if (scenario == "installer-failed")
                    Assert.True(transport.Starts > 0);
                else
                    Assert.Equal(0, transport.Starts);
            }

            // Only a repair has to fetch bytes during the installation request.
            Assert.Equal(repair && !declined ? 1 : 0, transport.Downloads - downloaded);
            if (archive || registered)
                Assert.Single(Directory.EnumerateFiles(GogInstallerArchive.GetArchiveRoot(settings.Downloads),
                    "setup.sh", SearchOption.AllDirectories));
        }

        Assert.Empty(transport.UnexpectedRequests);
        using var persisted = new DownloadQueueStore(QueuePath(temp));
        var stored = Assert.Single(persisted.Load().Jobs);
        Assert.Equal((job.Id, Enum.Parse<DownloadState>(state), Enum.Parse<DownloadReason>(reason)),
            (stored.Id, stored.State, stored.Reason));
    }



    [Fact]
    public async Task SavePendingKeepsTheAppliedProofAndStagingUntilALaterLibraryPublication()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var transport = new GogResponses(temp.GetPath("starts"), "save-pending");
        using var http = new HttpClient(transport, disposeHandler: false);
        var (settings, job, revision) = await SeedAsync(temp, http, "save-pending", repair: false, archive: false);
        var saveBlocker = temp.CreateDirectory("retromind_tree.tmp");
        var staging = GogInstallerArchive.GetKnownStagingDirectory(job);
        InstalledGameVersion? proof;
        await using (var desktop = await DesktopSession.StartAsync(temp, settings, http, accept: true))
        {
            var result = await desktop.RequestAsync(job, repair: false);
            proof = StoreInstallationReceipt.Read(desktop.Item);
            Assert.NotNull(proof?.Receipt);
            Assert.Equal(revision, proof.Revision);
            Assert.Equal((DownloadState.Completed, DownloadReason.SavePending), (result.State, result.Reason));
            Assert.Equal(proof.Receipt, result.PendingInstallation);
            Assert.Equal(JsonSerializer.Serialize(result), JsonSerializer.Serialize(ReadStoredJob(temp)));
            Assert.Null(StoreInstallationReceipt.Read(Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items)));
            Assert.Equal(0, desktop.Publications);
            Assert.Equal("Persistence.SaveFailed", Assert.Single(desktop.Errors.WarningsAndErrors).Code);
            Assert.Equal(["applied", "save failed", "save pending"], desktop.PersistenceEvents);
            Assert.Equal(proof.Receipt, desktop.ReceiptWhenSaveFailed);
            Assert.True(Directory.Exists(staging));
            Assert.Equal(1, transport.Starts);

            Directory.Delete(saveBlocker);
            await UiThreadHelper.InvokeAsync(() => desktop.Tracker.SaveIfDirtyAsync(force: false)).WaitAsync(Timeout);
            Assert.Equal(1, desktop.Publications);
            Assert.Equal(["applied", "save failed", "save pending", "published"], desktop.PersistenceEvents);
            Assert.Equal(proof, StoreInstallationReceipt.Read(Assert.Single(Assert.Single(await new MediaDataService().LoadAsync()).Items)));
            await WaitForStagingReleaseAsync(job);
            Assert.Equal(DownloadReason.None, desktop.CurrentJob.Reason);
            Assert.Null(desktop.CurrentJob.PendingInstallation);
            Assert.Equal(JsonSerializer.Serialize(desktop.CurrentJob), JsonSerializer.Serialize(ReadStoredJob(temp)));
            Assert.Equal(1, transport.Starts);
        }

        await using (var reopened = await DesktopSession.StartAsync(temp, settings, http, accept: false))
        {
            Assert.Equal(proof, StoreInstallationReceipt.Read(reopened.Item));
            Assert.Equal((job.Id, DownloadState.Completed, DownloadReason.None),
                (reopened.CurrentJob.Id, reopened.CurrentJob.State, reopened.CurrentJob.Reason));
            Assert.Empty(reopened.StatesAtDialog);
            Assert.Equal(1, transport.Starts);
            Assert.Equal(1, transport.Downloads);
        }
        Assert.Empty(transport.UnexpectedRequests);
    }

    private static string QueuePath(TemporaryDirectory temp) => temp.GetPath("State", "downloads.json");

    private static DownloadJob ReadStoredJob(TemporaryDirectory temp) =>
        Assert.Single(JsonSerializer.Deserialize<DownloadQueueStore.QueueState>(File.ReadAllText(QueuePath(temp)))!.Jobs);

    private static async Task WaitForStagingReleaseAsync(DownloadJob job)
    {
        var path = GogInstallerArchive.GetKnownStagingDirectory(job);
        if (path == null)
            return;
        using var timeout = new CancellationTokenSource(Timeout);
        while (Directory.Exists(path))
            await Task.Delay(20, timeout.Token);
    }

    private static async Task<(AppSettings Settings, DownloadJob Job, string InstalledRevision)> SeedAsync(
        TemporaryDirectory temp, HttpClient http, string scenario, bool repair, bool archive,
        string gameId = GameId, string gameTitle = GameTitle, List<GogDlcInstallationState>? dlcs = null,
        bool allowCleanupAtEnqueue = false, MediaItem? additionalItem = null)
    {
        var settings = new AppSettings
        {
            Downloads = new DownloadSettings { LimitToTimeWindow = true, KeepGogInstallers = archive }
        };
        var registered = scenario is "registered-archive-update" or "staged-archive-update";
        if (registered || archive)
            settings.Downloads = GogArchiveVolume.Confirm(settings.Downloads with { GogArchiveDirectory = "Offline", KeepGogInstallers = true });
        if (allowCleanupAtEnqueue)
            settings.Downloads = GogArchiveVolume.Validate(settings.Downloads).AllowFutureCleanup(settings.Downloads);
        var item = new MediaItem(gameTitle)
        {
            Id = "fixture",
            GogDlcInstallations = dlcs,
            CustomFields =
            {
                [CustomFieldKeyHelper.StoreProviderId] = "gog",
                [CustomFieldKeyHelper.StoreGameId] = gameId
            }
        };
        if (!archive)
        {
            var path = temp.CreateDirectory("Library", "Games", "GOG", gameTitle);
            item.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = path;
            item.CustomFields[CustomFieldKeyHelper.StoreInstallPlatform] = "linux";
            item.CustomFields[CustomFieldKeyHelper.StoreInstalledVersion] = "1.0";
            item.Files.Add(new MediaFileRef { Kind = MediaFileKind.Absolute, Path = Path.Combine(path, "start.sh") });
            File.WriteAllText(item.Files[0].Path, "old launch file");
            GogInstallDirectorySafety.WriteMarker(path, item);
        }
        var library = new MediaDataService();
        var node = new MediaNode("GOG") { Items = [item] };
        if (additionalItem != null)
            node.Items.Add(additionalItem);
        await library.SaveJsonAsync(library.Serialize([node]));

        using var provider = await CreateServicesAsync(temp, settings, http, new RecordingErrorService());
        var installer = provider.GetRequiredService<GogInstallService>();
        var package = await installer.ResolveInstallerPackageAsync(gameId, GogInstallPlatform.Linux);
        Assert.NotNull(package);
        Assert.Equal(!archive, GogInstallerFingerprint.HasProviderIdentity(package));
        var revision = GogInstallerArchive.GetRevision(package);
        var target = scenario == "repair-other-revision" ? new string('A', 64) : revision;
        var job = new DownloadJob(Guid.NewGuid(), item.Id, DownloadStore.Gog,
            archive ? DownloadKind.OfflineInstaller : DownloadKind.Update, target, false, false, false,
            repair ? DownloadState.RepairRequired : archive ? DownloadState.Completed : DownloadState.InstallationPending,
            repair ? DownloadReason.InstallInterrupted : archive ? DownloadReason.None : DownloadReason.ManualGogInstallation,
            PayloadReady: !repair, Platform: "linux", StoreGameId: gameId,
            ArchiveTarget: registered || archive ? GogArchiveTarget.Capture(settings.Downloads) : null,
            ArchiveInstallConsent: settings.Downloads.ConfirmedGogCleanupConsent);
        if (!repair && (archive || registered && scenario != "staged-archive-update"))
        {
            var service = provider.GetRequiredService<GogQueuedDownloadService>();
            var execution = new DownloadExecution(job, settings.Downloads, false, _ => { }, () => false);
            var outcome = await service.DownloadAsync(execution, gameId, GogInstallPlatform.Linux, null, null,
                CancellationToken.None, gameTitle);
            Assert.Equal(archive ? DownloadState.Completed : DownloadState.InstallationPending, outcome.State);
            Assert.NotNull(outcome.PayloadRevision);
            Assert.Equal(registered, revision == outcome.PayloadRevision);
            job = job with { PayloadRevision = outcome.PayloadRevision };
            Assert.False(Directory.Exists(GogInstallerArchive.GetStagingDirectory(package)));
            if (archive)
                settings.Downloads = settings.Downloads with { KeepGogInstallers = false };
        }
        else if (!repair)
        {
            job = job with { PayloadRevision = target };
            if (dlcs != null || scenario == "legacy-staging")
                await installer.DownloadInstallerPackageAsync(package, GogInstallerArchive.GetStagingDirectory(package));
            else
            {
                var outcome = await provider.GetRequiredService<GogQueuedDownloadService>().DownloadAsync(
                    new(job with { ArchiveTarget = null, ArchiveInstallConsent = null }, new DownloadSettings(),
                        false, _ => { }, () => false, QueueManagesGogStaging: true), gameId, GogInstallPlatform.Linux,
                    null, null, CancellationToken.None, gameTitle);
                Assert.Equal(DownloadState.InstallationPending, outcome.State);
                Assert.NotNull(outcome.GogPlan?.Base.Staging);
                job = job with { GogPlan = outcome.GogPlan };
                var source = Path.Combine(GogInstallerArchive.GetStagingDirectory(package), "setup.sh");
                if (scenario == "missing")
                    File.Delete(source);
                else if (scenario == "changed")
                    File.AppendAllText(source, "\n# changed by the fixture\n");
            }
        }

        using var queue = new DownloadQueueStore(QueuePath(temp));
        queue.Load();
        queue.Save([job], isPaused: !repair);
        return (settings, job, revision);
    }

    private static async Task<ServiceProvider> CreateServicesAsync(
        TemporaryDirectory temp, AppSettings settings, HttpClient http, RecordingErrorService errors,
        TimeProvider? clock = null, Action<DownloadQueueCheckpoint>? queueCheckpoint = null, bool authenticated = true)
    {
        var secrets = new InMemorySecretStore();
        if (authenticated)
            await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "fixture");
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SettingsService());
        App.ConfigureServices(services);
        services.AddSingleton(http);
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton<IErrorService>(errors);
        services.AddSingleton(new DownloadManagerService(QueuePath(temp), errors, clock ?? new OutsideWindowClock(), queueCheckpoint));
        services.AddSingleton(sp => new GogInstallService(sp.GetRequiredService<GogAuthService>(), http, http));
        return services.BuildServiceProvider();
    }

    private sealed class DesktopSession(TemporaryDirectory temp, ServiceProvider provider, LibraryChangeTracker tracker,
        ObservableCollection<MediaNode> roots, MediaItem item, RecordingErrorService errors) : IAsyncDisposable
    {
        private DesktopDownloadWorkflow _downloads = null!;
        private DesktopGogWorkflow _gog = null!;
        private ManagedTestWindows _windows = null!;
        private readonly DesktopPersistenceCoordinator _persistence = new(tracker, new SettingsService(), () => false,
            () => Task.FromResult("{}"), errors, _ => Task.FromResult(false));
        private readonly DownloadManagerService _manager = provider.GetRequiredService<DownloadManagerService>();
        internal LibraryChangeTracker Tracker => tracker;
        internal ObservableCollection<MediaNode> Roots => roots;
        internal MediaItem Item => item;
        internal RecordingErrorService Errors => errors;
        internal int Publications { get; private set; }
        internal StoreInstallationReceipt? ReceiptWhenSaveFailed { get; private set; }
        internal List<string> PersistenceEvents { get; } = [];
        internal bool PostSaveFaultReached { get; private set; }
        internal List<DownloadState> StatesAtDialog { get; } = [];
        internal Action<GogInstallDialogViewModel>? DialogOpened { get; set; }
        internal int CleanConfirmations { get; private set; }
        internal DownloadJob? JobAtDialog { get; private set; }
        internal List<(bool Archived, bool OffersOneTimeArchiving)> ArchivingAtDialog { get; } = [];
        internal List<bool> CancelAvailability { get; } = [];
        internal List<string> UnexpectedWindows { get; } = [];
        internal ProcessLogViewModel? LastProcessLog { get; private set; }
        internal void ResumeQueue()
        {
            if (_manager.IsQueuePaused)
                _manager.ToggleQueuePause();
        }
        internal Task StopQueueAsync() => UiThreadHelper.InvokeAsync(_downloads.StopAsync);
        internal bool RemoveFromHistory(Guid id) => _manager.Change(id, DownloadAction.Remove);
        internal bool DiscardRemaining(Guid id) => _manager.Change(id, DownloadAction.DiscardRepair);
        internal bool RetryJob(Guid id) => _manager.Change(id, DownloadAction.Retry);
        internal bool CanDecideRecovery(GogInstallDecision decision) => DownloadManagerService.CanDecideGogRecovery(CurrentJob, decision);
        internal bool DecideRecovery(GogInstallDecision decision) => _manager.DecideGogRecovery(CurrentJob.Id, decision);
        internal DownloadJob CurrentJob => Assert.Single(_manager.Snapshot()).Job;

        internal static async Task<DesktopSession> StartAsync(TemporaryDirectory temp, AppSettings settings, HttpClient http,
            bool accept, bool failAfterSave = false, Action<int>? beforeLibrarySave = null,
            Action<int>? libraryPublished = null, Action<DownloadQueueCheckpoint>? queueCheckpoint = null,
            TimeProvider? clock = null, bool authenticated = true, bool clean = false, string? itemId = null,
            Action<ObservableCollection<MediaNode>>? observePublication = null)
        {
            var errors = new RecordingErrorService();
            var provider = await CreateServicesAsync(temp, settings, http, errors, clock, queueCheckpoint, authenticated);
            var library = provider.GetRequiredService<MediaDataService>();
            var roots = await library.LoadAsync();
            var root = Assert.Single(roots);
            var tracker = new LibraryChangeTracker(library, (_, _) => { });
            var item = itemId == null ? Assert.Single(root.Items) : Assert.Single(root.Items, item => item.Id == itemId);
            var desktop = new DesktopSession(temp, provider, tracker, roots, item, errors);
            await UiThreadHelper.InvokeAsync(() => desktop.Start(settings, accept, failAfterSave, beforeLibrarySave,
                libraryPublished, clean, observePublication));
            return desktop;
        }

        private void Start(AppSettings settings, bool accept, bool failAfterSave, Action<int>? beforeLibrarySave,
            Action<int>? libraryPublished, bool clean, Action<ObservableCollection<MediaNode>>? observePublication)
        {
            _windows = new ManagedTestWindows(window =>
            {
                switch (window.DataContext)
                {
                    case GogInstallDialogViewModel install:
                        JobAtDialog = ReadStoredJob(temp);
                        StatesAtDialog.Add(JobAtDialog.State);
                        var archiveOption = Assert.Single(window.GetVisualDescendants().OfType<CheckBox>(),
                            box => Equals(box.Content, Retromind.Resources.DownloadStrings.KeepInstallers));
                        var archiveHint = Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                            text => text.Text == Retromind.Resources.DownloadStrings.ArchivedInstallerReady);
                        ArchivingAtDialog.Add((archiveHint.IsVisible, archiveOption.IsVisible));
                        DialogOpened?.Invoke(install);
                        if (!accept)
                        {
                            window.Close(false);
                            break;
                        }
                        install.CleanInstall = clean;
                        install.ConfirmCommand.Execute(window);
                        break;
                    case GogDlcDialogViewModel menu when _dlcMenuSelection != null:
                        _ = SelectDlcMenuAsync(window, menu);
                        break;
                    case ProcessLogViewModel progress:
                        LastProcessLog = progress;
                        CancelAvailability.Add(progress.CanCancel);
                        progress.PropertyChanged += (_, args) =>
                        {
                            if (args.PropertyName == nameof(progress.CanCancel))
                                CancelAvailability.Add(progress.CanCancel);
                            if (args.PropertyName == nameof(progress.IsRunning) && failAfterSave && Publications == 1)
                            {
                                PostSaveFaultReached = true;
                                throw new IOException("Synthetic post-save progress failure");
                            }
                        };
                        break;
                    default:
                        if (!ReferenceEquals(window, _windows.Owner))
                        {
                            if (clean && window is Retromind.Views.ConfirmView && window.DataContext is string prompt &&
                                Retromind.Resources.Strings.ResourceManager.GetString("Gog.Install.CleanInstallConfirmFormat",
                                    Retromind.Resources.Strings.Culture)?.Split("{0}", StringSplitOptions.None)[0] is { Length: > 0 } cleanPrompt &&
                                prompt.StartsWith(cleanPrompt, StringComparison.Ordinal))
                            {
                                CleanConfirmations++;
                                window.Close(true);
                                break;
                            }
                            UnexpectedWindows.Add(window.GetType().Name + " " + string.Join(" ",
                                window.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text)));
                            window.Close();
                        }
                        break;
                }
            });
            var inProgress = false;
            var workspace = new DesktopStoreWorkspace(settings, () => _windows.Owner, () => null, () => roots,
                () => false, () => inProgress, value => inProgress = value, _ => roots[0], _ => null,
                _persistence.SaveLibraryAsync, tracker.MarkDirty, tracker.MarkDirtyAndSaveSoon, () => { },
                _ => Task.CompletedTask, (_, _) => Task.CompletedTask, GetLibraryVersion: () => tracker.DirtyVersion,
                SaveStoreMetadataAsync: beforeLibrarySave == null ? null : () =>
                {
                    beforeLibrarySave(Publications + 1);
                    return _persistence.SaveLibraryAsync();
                });
            var (gog, _, downloads) = provider.GetRequiredService<DesktopStoreWorkflowFactory>().Create(workspace);
            _downloads = downloads;
            _gog = gog;
            tracker.Initialize(roots);
            tracker.SuspendSaveRetry();
            tracker.LibraryPublished += (_, snapshot) =>
            {
                Publications++;
                PersistenceEvents.Add("published");
                libraryPublished?.Invoke(Publications);
                observePublication?.Invoke(snapshot);
            };
            tracker.LibraryPublished += _downloads.OnLibraryPublished;
            tracker.SaveFailed += _ =>
            {
                ReceiptWhenSaveFailed = ReadStoredJob(temp).PendingInstallation;
                PersistenceEvents.Add("save failed");
            };
            gog.InstallationApplied += _ => PersistenceEvents.Add("applied");
            gog.InstallationCompleted += (_, saved) => PersistenceEvents.Add(saved ? "confirmed" : "save pending");
            _downloads.OnLibraryPublished(tracker.DirtyVersion, roots);
            _downloads.Start();
        }

        private HashSet<string>? _dlcMenuSelection;
        private TaskCompletionSource? _dlcMenuCompleted;

        internal async Task InstallDlcsFromMenuAsync(params string[] products)
        {
            _dlcMenuSelection = products.ToHashSet(StringComparer.Ordinal);
            _dlcMenuCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await UiThreadHelper.InvokeAsync(() => _gog.ShowGogDlcManagerAsync(item, _windows.Owner));
                await _dlcMenuCompleted.Task.WaitAsync(Timeout);
            }
            finally
            {
                _dlcMenuSelection = null;
                _dlcMenuCompleted = null;
            }
        }

        private async Task SelectDlcMenuAsync(Window window, GogDlcDialogViewModel menu)
        {
            try
            {
                using var timeout = new CancellationTokenSource(Timeout);
                while (menu.IsLoading || menu.FilteredDlcs.Count == 0)
                    await Task.Delay(20, timeout.Token);
                foreach (var product in _dlcMenuSelection!)
                {
                    var entry = Assert.Single(menu.FilteredDlcs, entry => entry.ProductId == product);
                    Assert.True(entry.IsSelectionEnabled, entry.StatusText);
                    entry.IsSelected = true;
                }
                Assert.True(menu.InstallSelectedCommand.CanExecute(null));
                await menu.InstallSelectedCommand.ExecuteAsync(null);
                _dlcMenuCompleted!.TrySetResult();
            }
            catch (Exception ex) { _dlcMenuCompleted!.TrySetException(ex); }
            finally { window.Close(); }
        }

        internal Task<DesktopGogWorkflow.GogInstallationResult> InstallDirectlyAsync() =>
            UiThreadHelper.InvokeAsync(() => _gog.InstallGogItemAsync(item, operation: DesktopGogWorkflow.GogInstallOperation.Update)).Unwrap();

        internal Task<DownloadOutcome> ExecuteAsync(DownloadExecution execution) =>
            UiThreadHelper.InvokeAsync(() => _gog.RunQueuedDownloadAsync(
                provider.GetRequiredService<GogQueuedDownloadService>(), item, execution, default)).Unwrap();

        internal async Task<DownloadJob> RequestAsync(DownloadJob job, bool repair, bool viaDownloadManager = false)
        {
            var settled = new TaskCompletionSource<DownloadJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reserved = false;
            void Observe()
            {
                var current = CurrentJob;
                if (current.State == DownloadState.Installing)
                    reserved = true;
                else if (reserved || current is { State: DownloadState.Failed, Reason: DownloadReason.GogPreparationRequired or DownloadReason.GameUnavailable } or
                         { State: DownloadState.InstallationPending, Reason: DownloadReason.GogPreparedScopeChanged })
                    settled.TrySetResult(current);
            }

            // A reserve may fail before the dialog has opened. Surface the queue state on timeout.

            _manager.Changed += Observe;
            try
            {
                await UiThreadHelper.InvokeAsync(async () =>
                {
                    if (viaDownloadManager)
                    {
                        using var viewModel = new DownloadManagerViewModel(_manager, _ => item.Title, item,
                            () => DownloadStore.Gog, _ => false, (_, _) => { }, _ => Task.FromResult(true),
                            reapplyProducts: _downloads.GetPreparedDlcProducts);
                        Assert.True(viewModel.Install.CanExecute(null));
                        await viewModel.Install.ExecuteAsync(null);
                    }
                    else
                        Assert.True(_manager.Change(job.Id, repair ? DownloadAction.Repair : DownloadAction.Install));
                });
                return await settled.Task.WaitAsync(Timeout);
            }
            catch (TimeoutException ex)
            {
                throw new TimeoutException($"Queue stayed in {CurrentJob.State}/{CurrentJob.Reason}. Dialogs: " +
                    $"{StatesAtDialog.Count}. Unexpected windows: {string.Join(", ", UnexpectedWindows)}.", ex);
            }
            finally
            {
                _manager.Changed -= Observe;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await UiThreadHelper.InvokeAsync(_downloads.StopAsync).WaitAsync(Timeout);
            _downloads.Release();
            await UiThreadHelper.InvokeAsync(() =>
            {
                _persistence.Dispose();
                tracker.StopTracking();
                _windows.Dispose();
            });
            provider.Dispose();
        }
    }

    private sealed class OutsideWindowClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class GogResponses(string starts, string scenario) : HttpMessageHandler
    {
        private readonly byte[] _installer = Encoding.UTF8.GetBytes($$"""
            #!/bin/sh
            printf 'start\n' >> '{{starts}}'
            {{(scenario == "installer-failed" ? "exit 17" : "")}}
            destination=
            while [ "$#" -gt 0 ]; do
                if [ "$1" = "--destination" ]; then
                    shift
                    destination="$1"
                fi
                shift
            done
            [ -d "$destination" ] || exit 9
            printf '#!/bin/sh\nexit 0\n' > "$destination/start.sh"
            chmod +x "$destination/start.sh"
            """);
        private int _downloads;
        internal int Downloads => Volatile.Read(ref _downloads);
        internal int Starts => File.Exists(starts) ? File.ReadAllLines(starts).Length : 0;
        internal System.Collections.Concurrent.ConcurrentQueue<Uri> UnexpectedRequests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            switch (uri.Host, uri.AbsolutePath)
            {
                case ("auth.gog.com", "/token"):
                    return Respond("""{"access_token":"fixture","refresh_token":"fixture","user_id":"fixture","expires_in":3600}""");
                case ("api.gog.com", "/products/123"):
                    var windows = scenario == "windows-dialog"
                        ? """{"os":"windows","files":[{"downlink":"https://api.gog.com/windows"}]},""" : "";
                    return Respond($$"""
                        {"downloads":{"installers":[{{windows}}{"id":"linux-english","os":"linux","version":"2.0","language":"en","files":[
                          {"size":{{_installer.Length}},"downlink":"https://api.gog.com/installer/123"}]}]} }
                        """);
                case ("api.gog.com", "/installer/123"):
                    return Respond(scenario == "archive-with-local-proof"
                        ? """{"downlink":"https://cdn.invalid/setup.sh"}"""
                        : """{"downlink":"https://cdn.invalid/setup.sh","checksum":"https://cdn.invalid/checksum.xml"}""");
                case ("cdn.invalid", "/checksum.xml"):
                    return Respond($"""<file total_size="{_installer.Length}" md5="{Convert.ToHexString(MD5.HashData(_installer))}" />""",
                        "application/xml");
                case ("cdn.invalid", "/setup.sh"):
                    Interlocked.Increment(ref _downloads);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_installer) });
                case ("embed.gog.com", "/account/gameDetails/123.json"):
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                default:
                    UnexpectedRequests.Enqueue(uri);
                    throw new InvalidOperationException($"Unexpected GOG fixture request: {uri}.");
            }
        }

        private static Task<HttpResponseMessage> Respond(string body, string mediaType = "application/json") =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            });
    }
}
