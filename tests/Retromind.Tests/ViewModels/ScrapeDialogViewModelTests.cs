using System.Net;
using System.Text;
using System.Collections.Concurrent;
using System.Reflection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Scrapers;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class ScrapeDialogViewModelTests
{
    [Fact]
    public async Task PackagingPreviewPreservesAnExplicitDeselectionWhenLateDetailsReplaceTheUrl()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var config = new ScraperConfig { Type = ScraperType.TheGamesDB };
            var settings = new AppSettings { Scrapers = [config], ScraperImport = new ScraperImportSettings
                { ImportBox3D = true, ImportCoverBack = true } };
            using var client = new HttpClient();
            var service = new MetadataService(settings, client);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetProvider(service, config, new Enricher(async (result, _) =>
            {
                await ready.Task;
                result.Box3DUrl = "https://example.test/other-url.png";
                result.CoverBackUrl = "https://example.test/rear.png";
                result.CoverSpineUrl = "https://example.test/side.png";
            }));
            using var vm = new ScrapeDialogViewModel(new MediaItem("Fixture"), settings, service);
            vm.SelectedResult = new ScraperSearchResult { Id = "game", Box3DUrl = "https://example.test/box.png" };
            Assert.True(vm.IsPreviewBusy);
            Assert.Single(vm.ArtworkChoices).IsSelected = false;
            ready.SetResult();
            for (var attempt = 0; vm.IsPreviewBusy && attempt < 100; attempt++)
                await Task.Delay(20);
            Assert.False(vm.IsPreviewBusy);
            Assert.False(vm.ArtworkChoices.Single(choice => choice.Type == AssetType.Box3D).IsSelected);
            Assert.False(vm.ArtworkChoices.Single(choice => choice.Type == AssetType.CoverSpine).IsSelected);
            Assert.True(vm.ArtworkChoices.Single(choice => choice.Type == AssetType.CoverBack).IsSelected);
            ScraperSearchResult? applied = null;
            vm.OnResultSelectedAsync += result => { applied = result; return Task.CompletedTask; };
            await vm.ApplyCommand.ExecuteAsync(null);
            Assert.NotNull(applied);
            Assert.Null(applied.Box3DUrl);
            Assert.Null(applied.CoverSpineUrl);
            Assert.Equal("https://example.test/rear.png", applied.CoverBackUrl);
        });
    }

    [Fact]
    public async Task Apply_RetryKeepsExplicitChoicesAndRequiresReviewOfNewFields()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var item = new MediaItem("Game") { Description = "Manual", CustomFields = { ["Edition"] = "Manual" } };
            var config = new ScraperConfig { Type = ScraperType.TheGamesDB };
            var settings = new AppSettings
            {
                Scrapers = [config],
                ScraperImport = new ScraperImportSettings { ExistingDataMode = ScraperExistingDataMode.OverwriteAlways }
            };
            using var client = new HttpClient();
            var service = new MetadataService(settings, client);
            var calls = 0;
            SetProvider(service, config, new Enricher((result, _) =>
            {
                if (result.Id != "first")
                    return Task.CompletedTask;
                if (++calls == 1)
                    throw new HttpRequestException("Preview unavailable");
                result.Description = "Updated description";
                result.CustomFields["Edition"] = "Updated edition";
                result.CustomFields["Language"] = "Updated language";
                result.Publisher = "New publisher";
                result.WallpaperUrl = "https://example.test/new.png";
                return Task.CompletedTask;
            }));
            using var dialog = new ScrapeDialogViewModel(item, settings, service);
            dialog.SelectedResult = new ScraperSearchResult
            {
                Id = "first", Description = "Description", CoverUrl = "https://example.test/cover.png",
                LogoUrl = "https://example.test/logo.png", CustomFields = { ["Edition"] = "Old", ["Language"] = "Old" }
            };
            Assert.False(dialog.IsPreviewBusy);
            dialog.MetadataChoices.Single(x => x.Field == ScrapeMetadataField.Description).IsSelected = false;
            dialog.MetadataChoices.Single(x => x.CustomFieldKey == "Edition").IsSelected = false;
            dialog.MetadataChoices.Single(x => x.CustomFieldKey == "Language").IsSelected = true;
            dialog.ArtworkChoices.Single(x => x.Type == AssetType.Cover).IsSelected = false;
            dialog.ArtworkChoices.Single(x => x.Type == AssetType.Logo).IsSelected = true;

            var applied = new List<ScraperSearchResult>();
            dialog.OnResultSelectedAsync += result => { applied.Add(result); return Task.CompletedTask; };
            await dialog.ApplyCommand.ExecuteAsync(null);
            Assert.Empty(applied);
            Assert.False(dialog.MetadataChoices.Single(x => x.Field == ScrapeMetadataField.Publisher).IsSelected);
            Assert.False(dialog.ArtworkChoices.Single(x => x.Type == AssetType.Wallpaper).IsSelected);
            await dialog.ApplyCommand.ExecuteAsync(null);
            var selected = Assert.Single(applied);
            Assert.Empty(selected.Description);
            Assert.False(selected.CustomFields.ContainsKey("Edition"));
            Assert.Equal("Updated language", selected.CustomFields["Language"]);
            Assert.Equal("https://example.test/logo.png", selected.LogoUrl);
            Assert.Null(selected.CoverUrl);
            Assert.Null(selected.WallpaperUrl);

            dialog.SelectedResult = new ScraperSearchResult { Id = "other", Description = "Different result" };
            Assert.True(dialog.MetadataChoices.Single(x => x.Field == ScrapeMetadataField.Description).IsSelected);
        });
    }

    [Theory]
    [InlineData("close")]
    [InlineData("result")]
    [InlineData("provider")]
    public async Task Apply_RejectsLateDetailsWhenTheOperationLosesItsSelection(string interruption)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var config = new ScraperConfig { Type = ScraperType.TheGamesDB };
            var otherProvider = new ScraperConfig { Type = ScraperType.TMDB };
            var settings = new AppSettings { Scrapers = [config, otherProvider] };
            using var client = new HttpClient();
            var service = new MetadataService(settings, client);
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = 0;
            SetProvider(service, config, new Enricher(async (result, token) =>
            {
                if (result.Id != "first") return;
                if (++calls == 1) throw new HttpRequestException("Preview unavailable");
                entered.SetResult(token);
                await release.Task; // Simulates a provider returning even after cancellation.
                result.Description = "Late provider text";
            }));
            using var dialog = new ScrapeDialogViewModel(new MediaItem("Game"), settings, service);
            var original = new ScraperSearchResult { Id = "first", Description = "Original response" };
            dialog.SelectedResult = original;
            var commits = 0;
            dialog.OnResultSelectedAsync += _ => { commits++; return Task.CompletedTask; };
            var apply = dialog.ApplyCommand.ExecuteAsync(null);
            var token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await dialog.ApplyCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));

            switch (interruption)
            {
                case "close": dialog.Dispose(); break;
                case "result": dialog.SelectedResult = new ScraperSearchResult { Id = "second" }; break;
                case "provider": dialog.SelectedScraper = otherProvider; break;
            }
            Assert.True(token.IsCancellationRequested);
            release.TrySetResult();
            await apply.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, calls);
            Assert.Equal(0, commits);
            Assert.Equal("Original response", original.Description);
        });
    }

    [Fact]
    public async Task Apply_AlreadyCommittedCallbackRunsToCompletion()
    {
        using var client = new HttpClient();
        var settings = new AppSettings();
        using var dialog = new ScrapeDialogViewModel(new MediaItem("Game"), settings, new MetadataService(settings, client));
        dialog.SelectedResult = new ScraperSearchResult { Description = "Selected" };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = false;
        dialog.OnResultSelectedAsync += async _ =>
        {
            Assert.True(dialog.IsCommitting);
            await release.Task;
            completed = true;
        };
        var apply = dialog.ApplyCommand.ExecuteAsync(null);
        Assert.True(dialog.IsCommitting);
        dialog.Dispose();
        release.SetResult();
        await apply.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(completed);
        Assert.False(dialog.IsCommitting);
    }

    private static void SetProvider(MetadataService service, ScraperConfig config, IMetadataProvider provider)
    {
        var cache = (ConcurrentDictionary<string, IMetadataProvider>)typeof(MetadataService)
            .GetField("_providerCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!;
        cache[config.Id] = provider;
    }

    private sealed class Enricher(Func<ScraperSearchResult, CancellationToken, Task> enrich) :
        IMetadataProvider, IMetadataResultEnricher
    {
        public Task<bool> ConnectAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<List<ScraperSearchResult>> SearchAsync(string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<ScraperSearchResult>>([]);
        public Task EnrichAsync(ScraperSearchResult result, CancellationToken cancellationToken = default) =>
            enrich(result, cancellationToken);
    }

    [Fact]
    public async Task ApplyCommand_FailureUsesImportStatusAndRetainsSelectionForRetry()
    {
        var settings = new AppSettings();
        using var client = new HttpClient();
        using var vm = new ScrapeDialogViewModel(new MediaItem("Game"), settings, new MetadataService(settings, client));
        vm.SelectedResult = new ScraperSearchResult
        {
            Title = "Game", Documents = [new ScraperDocument { Url = "https://example.test/manual.pdf" }]
        };
        var choice = Assert.Single(vm.ArtworkChoices);
        choice.IsSelected = true;
        const string details = "No PDF returned.\nOther changes remain available.";
        var fail = true;
        vm.OnResultSelectedAsync += _ => fail ? Task.FromException(new InvalidOperationException(details)) : Task.CompletedTask;

        await vm.ApplyCommand.ExecuteAsync(null);

        Assert.Equal(string.Format(Strings.ResourceManager.GetString("ScrapeDialog.ApplyFailedFormat", Strings.Culture)!, details), vm.StatusMessage);
        Assert.True(choice.IsSelected);
        Assert.False(vm.IsBusy);
        fail = false;
        await vm.ApplyCommand.ExecuteAsync(null);
        Assert.Empty(vm.StatusMessage);
        Assert.False(vm.IsBusy);
    }

    [Fact]
    public async Task ApplyCommand_SelectsDocumentsIndividuallyWithoutRequestingImagePreviews()
    {
        var settings = new AppSettings();
        Assert.False(settings.ScraperImport.ImportManuals);
        using var client = new HttpClient();
        using var vm = new ScrapeDialogViewModel(new MediaItem("Game"), settings, new MetadataService(settings, client));
        var manual = new ScraperDocument { Url = "https://example.test/manual.php", Region = "eu", Number = 1 };
        var keychart = new ScraperDocument { Url = "https://example.test/keys.pdf", Title = "Keychart", Region = "eu", Number = 2 };
        vm.SelectedResult = new ScraperSearchResult { Title = "Game", Documents = [manual, keychart] };

        Assert.Equal(2, vm.ArtworkChoices.Count);
        Assert.All(vm.ArtworkChoices, choice =>
        {
            Assert.False(choice.HasImagePreview);
            Assert.Null(choice.ImagePreviewUrl);
            Assert.False(choice.IsSelected);
            Assert.Contains("PDF", choice.Label);
            Assert.Contains("EU", choice.Label);
        });
        vm.ArtworkChoices[1].IsSelected = true;
        ScraperSearchResult? applied = null;
        vm.OnResultSelectedAsync += result => { applied = result; return Task.CompletedTask; };

        await vm.ApplyCommand.ExecuteAsync(null);

        Assert.NotNull(applied);
        Assert.Same(keychart, Assert.Single(applied.Documents));
        Assert.Null(applied.CoverUrl);
    }

    [Fact]
    public void ExistingManualDoesNotSuppressAdditionalDocumentsOrConfiguredSelection()
    {
        var settings = new AppSettings { ScraperImport = new ScraperImportSettings { ImportManuals = true } };
        var item = new MediaItem("Game");
        item.Assets.Add(new MediaAsset { Type = AssetType.Manual, RelativePath = "existing.pdf" });
        using var client = new HttpClient();
        using var vm = new ScrapeDialogViewModel(item, settings, new MetadataService(settings, client));
        vm.SelectedResult = new ScraperSearchResult
        {
            Title = "Game",
            Documents = [new ScraperDocument { Title = "Map", Url = "https://example.test/map.pdf" }]
        };

        Assert.True(Assert.Single(vm.ArtworkChoices).IsSelected);
        vm.ClearArtworkSelectionCommand.Execute(null);
        Assert.False(vm.ArtworkChoices[0].IsSelected);
        vm.SelectAllArtworkCommand.Execute(null);
        Assert.True(vm.ArtworkChoices[0].IsSelected);
        vm.SelectedResult = new ScraperSearchResult { Title = "Other" };
        Assert.Empty(vm.ArtworkChoices);
    }

    [Fact]
    public async Task ApplyCommand_PreservesAlreadyDecodedTextWithoutDecodingAgain()
    {
        var settings = new AppSettings();
        using var client = new HttpClient();
        var existing = new MediaItem("Existing game") { Description = "Existing &quot;description&quot;" };
        using var vm = new ScrapeDialogViewModel(existing, settings, new MetadataService(settings, client));
        vm.SelectedResult = new ScraperSearchResult
        {
            Title = "Literal &quot; and normal \"quotes\"",
            Description = "Already decoded <3 &lt;tag&gt;"
        };
        var descriptionChoice = Assert.Single(vm.MetadataChoices, choice => choice.Field == ScrapeMetadataField.Description);
        descriptionChoice.IsSelected = true;
        ScraperSearchResult? applied = null;
        vm.OnResultSelectedAsync += result => { applied = result; return Task.CompletedTask; };

        await vm.ApplyCommand.ExecuteAsync(null);

        Assert.NotNull(applied);
        Assert.Equal(vm.SelectedResult.Title, applied.Title);
        Assert.Equal("Already decoded <3 &lt;tag&gt;", applied.Description);
        Assert.Equal("Existing &quot;description&quot;", existing.Description);
    }

    [Fact]
    public void ChangingProvider_ClearsResultsFromPreviousProvider()
    {
        var firstProvider = new ScraperConfig { Type = ScraperType.IGDB };
        var secondProvider = new ScraperConfig { Type = ScraperType.TheGamesDB };
        var settings = new AppSettings
        {
            Scrapers = [firstProvider, secondProvider]
        };
        using var httpClient = new HttpClient();
        var metadataService = new MetadataService(settings, httpClient);
        using var viewModel = new ScrapeDialogViewModel(
            new MediaItem("Test Game"),
            settings,
            metadataService);
        var result = new ScraperSearchResult
        {
            Id = "provider-specific-id",
            Title = "Test Game"
        };
        viewModel.SearchResults.Add(result);
        viewModel.SelectedResult = result;

        viewModel.SelectedScraper = secondProvider;

        Assert.Empty(viewModel.SearchResults);
        Assert.Null(viewModel.SelectedResult);
    }

    [Fact]
    public void ScreenScraper_SelectsResolvedGameSystemAsDefaultFilter()
    {
        var screenScraper = new ScraperConfig
        {
            Type = ScraperType.ScreenScraper
        };
        var settings = new AppSettings
        {
            Scrapers = [screenScraper]
        };

        using var httpClient = new HttpClient();
        var metadataService = new MetadataService(settings, httpClient);
        using var viewModel = new ScrapeDialogViewModel(
            new MediaItem("Super Mario World"),
            settings,
            metadataService,
            gameSystemId: "nintendo.snes");

        Assert.True(viewModel.IsGameSystemFilterAvailable);
        Assert.Equal("nintendo.snes", viewModel.SelectedGameSystem?.Id);
        Assert.Contains(
            viewModel.AvailableGameSystems,
            option => option.Id == null);
    }

    [Fact]
    public async Task UnsupportedAssignedPlatformRequiresExplicitManualFilter()
    {
        var settings = new AppSettings { Scrapers = [new ScraperConfig { Type = ScraperType.ScreenScraper }] };
        using var httpClient = new HttpClient();
        using var viewModel = new ScrapeDialogViewModel(
            new MediaItem("Title"), settings, new MetadataService(settings, httpClient),
            gameSystemId: "microsoft.xbox-series");

        Assert.Null(viewModel.SelectedGameSystem);
        Assert.True(viewModel.IsGameSystemFilterAvailable);
        await viewModel.SearchCommand.ExecuteAsync(null);
        Assert.Contains("Series X/S", viewModel.StatusMessage);

        viewModel.SelectedGameSystem = Assert.Single(viewModel.AvailableGameSystems, option => option.Id == null);
        Assert.Empty(viewModel.StatusMessage);
    }

    [Fact]
    public async Task SearchCommand_UsesEditedQueryEvenWhenTheRomCanBeIdentified()
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var temp = new TemporaryDirectory();
        using var credentials = new EnvironmentVariableScope(
            ("RETROMIND_SCREENSCRAPER_DEVELOPER_ID", "test-developer"),
            ("RETROMIND_SCREENSCRAPER_DEVELOPER_PASSWORD", "test-password"));
        var rom = temp.CreateFile("game.sfc", "fingerprint fixture");
        var settings = new AppSettings { Scrapers = [new ScraperConfig { Type = ScraperType.ScreenScraper }] };
        using var handler = new ScreenScraperSearchHandler();
        using var httpClient = new HttpClient(handler);
        using var viewModel = new ScrapeDialogViewModel(new MediaItem("Original game"), settings,
            new MetadataService(settings, httpClient), "nintendo.snes", rom);

        await viewModel.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Identified ROM", Assert.Single(viewModel.SearchResults).Title);

        viewModel.SearchQuery = "  Alternate & title: Subtitle  ";
        await viewModel.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Alternate title result", Assert.Single(viewModel.SearchResults).Title);
        Assert.Equal("Alternate & title : Subtitle", handler.TitleQuery);
        Assert.Contains("Alternate & title : Subtitle", viewModel.StatusMessage);
        Assert.Equal("4", handler.TitleSystem);

        viewModel.SearchQuery = "Original game";
        await viewModel.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Identified ROM", Assert.Single(viewModel.SearchResults).Title);
        Assert.Equal(new[] { "ssinfraInfos.php", "jeuInfos.php", "jeuRecherche.php", "jeuInfos.php" }, handler.Endpoints);
    }

    private sealed class ScreenScraperSearchHandler : HttpMessageHandler
    {
        public List<string> Endpoints { get; } = [];
        public string? TitleQuery { get; private set; }
        public string? TitleSystem { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            var endpoint = uri.Segments[^1];
            Endpoints.Add(endpoint);
            if (endpoint == "jeuRecherche.php")
            {
                TitleQuery = ReadQueryParameter("recherche=");
                TitleSystem = ReadQueryParameter("systemeid=");
            }
            var body = endpoint switch
            {
                "ssinfraInfos.php" => """{"response":{"serveurs":{}}}""",
                "jeuInfos.php" => """{"response":{"jeu":{"id":1,"nom":"Identified ROM"}}}""",
                "jeuRecherche.php" => """{"response":{"jeux":[{"id":2,"nom":"Alternate title result"}]}}""",
                _ => throw new InvalidOperationException("Unexpected API endpoint.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });

            string ReadQueryParameter(string prefix) => Uri.UnescapeDataString(uri.Query.TrimStart('?').Split('&')
                .Single(part => part.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..]);
        }
    }

    [Fact]
    public void ProviderWithoutGameSystemSupport_HidesSystemFilter()
    {
        var screenScraper = new ScraperConfig
        {
            Type = ScraperType.ScreenScraper
        };
        var steamGridDb = new ScraperConfig
        {
            Type = ScraperType.SteamGridDB
        };
        var settings = new AppSettings
        {
            Scrapers = [screenScraper, steamGridDb]
        };

        using var httpClient = new HttpClient();
        var metadataService = new MetadataService(settings, httpClient);
        using var viewModel = new ScrapeDialogViewModel(
            new MediaItem("Test Game"),
            settings,
            metadataService,
            gameSystemId: "nintendo.snes");

        Assert.True(viewModel.IsGameSystemFilterAvailable);

        viewModel.SelectedScraper = steamGridDb;

        Assert.False(viewModel.IsGameSystemFilterAvailable);
        Assert.Empty(viewModel.AvailableGameSystems);
        Assert.Null(viewModel.SelectedGameSystem);
    }

    [Theory]
    [InlineData(true, "https://media.example/gameplay.mp4")]
    [InlineData(false, null)]
    public async Task ApplyCommand_UsesConfiguredVideoSelection(
        bool importVideo,
        string? expectedVideoUrl)
    {
        var settings = new AppSettings
        {
            ScraperImport = new ScraperImportSettings
            {
                ImportVideo = importVideo
            }
        };

        using var httpClient = new HttpClient();
        var metadataService = new MetadataService(settings, httpClient);
        using var viewModel = new ScrapeDialogViewModel(
            new MediaItem("Test Game"),
            settings,
            metadataService);

        viewModel.SelectedResult = new ScraperSearchResult
        {
            Id = "test-result",
            Title = "Test Game",
            VideoUrl = "https://media.example/gameplay.mp4"
        };

        var videoChoice = Assert.Single(
            viewModel.ArtworkChoices,
            choice => choice.Type == AssetType.Video);

        Assert.Equal(importVideo, videoChoice.IsSelected);
        Assert.False(videoChoice.HasImagePreview);
        Assert.Null(videoChoice.ImagePreviewUrl);

        ScraperSearchResult? appliedResult = null;
        viewModel.OnResultSelectedAsync += result =>
        {
            appliedResult = result;
            return Task.CompletedTask;
        };

        await viewModel.ApplyCommand.ExecuteAsync(null);

        Assert.NotNull(appliedResult);
        Assert.Equal(expectedVideoUrl, appliedResult.VideoUrl);
    }
}
