using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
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

public sealed class DesktopGogUpgradeTests
{
    // The historical hashes use "setup.sh|10\n" and "setup.exe|10\n".
    // The v2 fixtures and expected revisions are fixed values computed independently
    // from the fixture inputs, including the checksum size of 12 and normalized MD5.
    private const string LegacyLinux = "F418EC74D4FDF9DD5F4D32B466690CC54D5FF940A7A1BFEC97984363E029A82D";
    private const string LegacyWindows = "041BE0EC2763F6F7DA342C9DCCAA9DD2D661F8E9B410B843487BD25A9F886677";

    private static readonly UpgradeCase[] Cases =
    [
        new("101", "Unchanged legacy Linux", "linux", " 1.0 ", LegacyLinux, "identity_unverified", false),
        new("102", "Legacy Windows with an outstanding update", "windows", "1.0", LegacyWindows,
            "identity_unverified", true, ExistingUpdate: true),
        new("103", "Legacy Windows with a newer version", "windows", "1.0", LegacyWindows,
            "available", true, ExistingUpdate: true, RemoteVersion: "2.0",
            NewRevision: "F765613957E9EC64AE84ED05761A78BDBEC03799537D288B5E74F5EA9B7EA1F7"),
        new("104", "Installation without a baseline", "linux", null, null, "no_baseline", false),
        new("105", "Verified Linux package replaced at the same version", "linux", "1.0",
            "gog-v2:979798036ECAB5A081D8309FA8AE97A1CE4DC3CE8816B0A0ABF3F77CC5317D1A",
            "available", true, VerifiedLanguage: "en", ChecksumDigit: 'b',
            NewRevision: "E7024DCD140B13F3F07FD912A901CF453D7803AD99D45954BB21982B69380254"),
        new("106", "Matching v2 Windows package", "windows", "1.0",
            "gog-v2:75C8218FDE043FF06A2A30442CC4761A8547EE7DAFE10A9EF7662EFA5C7E78B7",
            "up_to_date", false, ExistingUpdate: true, RemoteLanguage: " EN "),
        new("107", "Previously verified Linux package in a different language", "linux", "1.0",
            "gog-v2:A4F6F7D5A9DE33E7A42B87FDAE6D72AB8A70F0FB77875283052D3ED4DE4F77F4",
            "unknown", true, ExistingUpdate: true, VerifiedLanguage: "en",
            ExistingRevision: "DCFB52DD2C0A8E4A1EC811D08EFB848C2B89B01D178C6C45A6654E61E364DC88",
            RemoteVersion: "2.0", RemoteLanguage: "de")
    ];

    [Fact]
    public async Task HistoricalLibrary_AutomaticGogSweepPersistsMetadataAndKeepsQueueIdentityAcrossRestart()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var responses = new GogResponses();
        using var http = new HttpClient(responses, disposeHandler: false);
        WriteHistoricalLibrary(temp);

        var firstJobs = await RunDesktopSessionAsync(temp, http, waitForSweep: true);
        Assert.Equal(Cases.Where(game => game.Status != "unknown").Select(game => game.GameId).Order().ToArray(),
            responses.ChecksumRequests.Order().ToArray());
        AssertPublishedLibrary(Assert.Single(await new MediaDataService().LoadAsync()).Items);

        using (var queueStore = new DownloadQueueStore(temp.GetPath("State", "downloads.json")))
            AssertJobs(queueStore.Load().Jobs, firstJobs);

        var restartedJobs = await RunDesktopSessionAsync(temp, http, waitForSweep: false);
        AssertJobs(restartedJobs, firstJobs);
        Assert.Empty(responses.UnexpectedRequests);
    }

    private static void WriteHistoricalLibrary(TemporaryDirectory temp)
    {
        var items = Cases.Select(game =>
        {
            temp.CreateFile(game.LaunchPath);
            // Write the persisted contract directly, without today's library serializer.
            var fields = new Dictionary<string, string>
            {
                ["Store.ProviderId"] = "gog",
                ["Store.GameId"] = game.GameId,
                ["Store.InstallPath"] = game.InstallPath,
                ["Store.InstallPlatform"] = game.Platform
            };
            if (game.InstalledVersion != null)
                fields.Add("Store.InstalledVersion", game.InstalledVersion);
            if (game.InstalledSignature != null)
                fields.Add("Store.InstalledInstallerSignature", game.InstalledSignature);
            if (game.VerifiedLanguage != null)
                fields.Add("Store.GogVerifiedInstallerLanguage", game.VerifiedLanguage);
            if (game.ExistingUpdate)
                fields.Add("Store.UpdateAvailable", "true");
            if (game.ExistingRevision != null)
                fields.Add("Store.AvailableRevision", game.ExistingRevision);

            return new
            {
                Id = game.ItemId,
                game.Title,
                WorkingDirectory = game.InstallPath,
                Files = new[] { new { Kind = 2, Path = game.LaunchPath } },
                CustomFields = fields
            };
        }).ToArray();
        temp.CreateFile("retromind_tree.json",
            JsonSerializer.Serialize(new[] { new { Name = "GOG", Type = 1, Items = items } }));
    }

    private static async Task<DownloadJob[]> RunDesktopSessionAsync(
        TemporaryDirectory temp, HttpClient http, bool waitForSweep)
    {
        var settings = new AppSettings
        {
            Downloads = new DownloadSettings
            {
                AutomaticUpdates = AutomaticUpdateMode.DownloadOnly,
                LimitToTimeWindow = true,
                WindowStart = new TimeOnly(0, 0),
                WindowEnd = new TimeOnly(6, 0)
            }
        };
        var errors = new RecordingErrorService();
        var manager = new DownloadManagerService(temp.GetPath("State", "downloads.json"), errors, new OutsideWindowClock());
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(new SecretKey("retromind:gog", "default"), "fixture");
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        App.ConfigureServices(services);
        services.AddSingleton(http);
        services.AddSingleton<ISecretStore>(secrets);
        services.AddSingleton<IErrorService>(errors);
        services.AddSingleton(manager);
        // The metadata and installer HTTP clients both use the same offline transport.
        services.AddSingleton(sp => new GogInstallService(sp.GetRequiredService<GogAuthService>(), http, http));
        using var provider = services.BuildServiceProvider();

        var library = provider.GetRequiredService<MediaDataService>();
        var roots = await library.LoadAsync();
        var category = Assert.Single(roots);
        var tracker = new LibraryChangeTracker(library, (_, _) => { });
        var workspace = new DesktopStoreWorkspace(settings, () => null, () => null, () => roots,
            () => false, () => false, _ => { }, item => category.Items.Contains(item) ? category : null, _ => null,
            async () =>
            {
                await tracker.SaveIfDirtyAsync(force: false);
                return !tracker.IsDirty;
            },
            tracker.MarkDirty, tracker.MarkDirtyAndSaveSoon, () => { },
            _ => Task.CompletedTask, (_, _) => Task.CompletedTask);
        var (_, _, downloads) = provider.GetRequiredService<DesktopStoreWorkflowFactory>().Create(workspace);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tracker.LibraryPublished += downloads.OnLibraryPublished;
        tracker.LibraryPublished += (_, snapshot) =>
        {
            // Wait for the real save of the complete sweep, even if a check published an error status.
            if (snapshot.Single().Items.All(item => item.CustomFields.ContainsKey(CustomFieldKeyHelper.StoreUpdateLastStatus)))
                published.TrySetResult();
        };
        tracker.SaveFailed += ex => published.TrySetException(ex);

        try
        {
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                tracker.Initialize(roots);
                downloads.OnLibraryPublished(tracker.DirtyVersion, roots);
                downloads.Start();
            });
            if (waitForSweep)
                await published.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            await UiThreadHelper.InvokeAsync(downloads.StopAsync).WaitAsync(TimeSpan.FromSeconds(5));
            downloads.Release();
            await tracker.SaveIfDirtyAsync(force: false);
            await AvaloniaTestDispatcher.InvokeAsync(_ => tracker.StopTracking());
        }

        Assert.Empty(errors.WarningsAndErrors);
        return manager.Snapshot().Select(row => row.Job).ToArray();
    }

    private static void AssertPublishedLibrary(IEnumerable<MediaItem> items)
    {
        var reloaded = items.ToDictionary(item => item.Id);
        Assert.Equal(Cases.Length, reloaded.Count);
        foreach (var game in Cases)
        {
            var item = reloaded[game.ItemId];
            var fields = item.CustomFields;
            Assert.Equal(game.Status, fields.GetValueOrDefault("Store.LastUpdateCheckStatus"));
            Assert.Equal(game.Status != "unknown", DateTimeOffset.TryParse(fields.GetValueOrDefault("Store.LastUpdateCheckUtc"), out _));
            Assert.Equal(game.ExpectedUpdate ? "true" : "false", fields.GetValueOrDefault("Store.UpdateAvailable"));
            Assert.Equal(game.ExpectedRevision, fields.GetValueOrDefault("Store.AvailableRevision"));
            Assert.Equal(game.ExpectedLanguage, fields.GetValueOrDefault("Store.GogVerifiedInstallerLanguage"));
            Assert.Equal(game.InstalledVersion, fields.GetValueOrDefault("Store.InstalledVersion"));
            Assert.Equal(game.InstalledSignature, fields.GetValueOrDefault("Store.InstalledInstallerSignature"));
            Assert.Equal("gog", fields["Store.ProviderId"]);
            Assert.Equal(game.GameId, fields["Store.GameId"]);
            Assert.Equal(game.Platform, fields["Store.InstallPlatform"]);
            Assert.Equal(game.InstallPath, fields["Store.InstallPath"]);
            Assert.Equal(game.InstallPath, item.WorkingDirectory);
            var file = Assert.Single(item.Files);
            Assert.Equal(MediaFileKind.LibraryRelative, file.Kind);
            Assert.Equal(game.LaunchPath, file.Path);
        }
    }

    private static void AssertJobs(IReadOnlyCollection<DownloadJob> storedJobs, IReadOnlyCollection<DownloadJob> firstJobs)
    {
        var expected = Cases.Where(game => game.ExpectedRevision != null).ToDictionary(game => game.ItemId);
        Assert.Equal(expected.Count, firstJobs.Count);
        Assert.Equal(expected.Count, storedJobs.Count);
        foreach (var original in firstJobs)
        {
            var game = expected[original.ItemId];
            var stored = Assert.Single(storedJobs, job => job.ItemId == game.ItemId);
            Assert.Equal(original.Id, stored.Id);
            Assert.Equal(game.GameId, stored.StoreGameId);
            Assert.Equal(game.ExpectedRevision, stored.Revision);
            Assert.Equal(DownloadStore.Gog, stored.Store);
            Assert.Equal(DownloadKind.Update, stored.Kind);
            Assert.True(stored.Automatic);
            Assert.False(stored.PayloadReady);
        }
    }

    private sealed record UpgradeCase(
        string GameId, string Title, string Platform, string? InstalledVersion, string? InstalledSignature,
        string Status, bool ExpectedUpdate, bool ExistingUpdate = false, string? VerifiedLanguage = null,
        string? ExistingRevision = null, string RemoteVersion = "1.0", string RemoteLanguage = "en",
        char ChecksumDigit = 'a', string? NewRevision = null)
    {
        internal string ItemId => "gog-" + GameId;
        internal string InstallPath => "Library/Games/" + GameId;
        internal string Extension => Platform == "linux" ? "sh" : "exe";
        internal string LaunchPath => InstallPath + "/game." + Extension;
        internal string? ExpectedRevision => NewRevision ?? ExistingRevision;
        internal string? ExpectedLanguage => Status == "up_to_date" ? "en" : VerifiedLanguage;
    }

    private sealed class OutsideWindowClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private sealed class GogResponses : HttpMessageHandler
    {
        internal ConcurrentQueue<string> ChecksumRequests { get; } = new();
        internal ConcurrentQueue<string> UnexpectedRequests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            if (uri.Host == "auth.gog.com" && uri.AbsolutePath == "/token")
                return Respond("""{"access_token":"fixture","refresh_token":"fixture","user_id":"fixture","expires_in":3600}""");

            foreach (var game in Cases)
            {
                if (uri.Host == "api.gog.com" && uri.AbsolutePath == "/products/" + game.GameId)
                {
                    return Respond($$"""
                        {"downloads":{"installers":[{"os":"{{game.Platform}}","version":"{{game.RemoteVersion}}",
                          "language":"{{game.RemoteLanguage}}","files":[
                          {"size":10,"downlink":"https://api.gog.com/installer/{{game.GameId}}"}
                        ]}]}
                        }
                        """);
                }
                if (uri.Host == "api.gog.com" && uri.AbsolutePath == "/installer/" + game.GameId)
                {
                    return Respond($$"""
                        {"downlink":"https://cdn.invalid/{{game.GameId}}/setup.{{game.Extension}}",
                         "checksum":"https://cdn.invalid/{{game.GameId}}/checksum.xml"}
                        """);
                }
                if (uri.Host == "cdn.invalid" && uri.AbsolutePath == $"/{game.GameId}/checksum.xml")
                {
                    ChecksumRequests.Enqueue(game.GameId);
                    return Respond($"""<file total_size="12" md5="{new string(game.ChecksumDigit, 32)}" />""", "application/xml");
                }
            }

            UnexpectedRequests.Enqueue(uri.AbsoluteUri);
            throw new InvalidOperationException($"Unexpected GOG fixture request: {uri}.");
        }

        private static Task<HttpResponseMessage> Respond(string body, string mediaType = "application/json") =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, mediaType)
            });
    }
}
