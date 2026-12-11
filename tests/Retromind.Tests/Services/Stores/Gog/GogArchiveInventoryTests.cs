using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Gog.Auth;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Xunit.Abstractions;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveInventoryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task DesktopSaveDuringAnActiveScanSurvivesCancellationAndReopening()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["123"], ["123"]);
        root.CreateFile("archive/Hand picked/MOD.exe", "user data");
        var settings = GogArchiveManifestTests.Confirm(root);
        fixture.AddProduct("123", "Catalog title", []);
        await fixture.SignInAsync();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeRequest = async (path, ct) =>
        {
            if (path == "/products/123")
            {
                waiting.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
        };
        var model = new GogArchiveInventoryViewModel(fixture.Inventory, () => settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(true));
        Task? scan = null;
        try
        {
            await Execute(model.LoadAssignments);
            Assert.Equal(0, fixture.MetadataRequests);
            await AvaloniaTestDispatcher.InvokeAsync(_ => scan = model.Scan.ExecuteAsync(null));
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await AvaloniaTestDispatcher.InvokeAsync(_ =>
            {
                Assert.True(model.IsScanning);
                model.AssignmentPath = "Hand picked";
                model.ManualId = "123";
                Assert.True(model.Assign.CanExecute(null));
            });
            await Execute(model.Assign);
            await AvaloniaTestDispatcher.InvokeAsync(_ => model.Cancel.Execute(null));
            await scan!.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await AvaloniaTestDispatcher.InvokeAsync(_ => model.Dispose()); }

        var loaded = await new GogArchiveManifestStore().LoadAsync(settings);
        Assert.Equal(GogArchiveManifestStatus.Ready, loaded.Status);
        Assert.Equal(new GogArchiveAssignment("123", null, "Hand picked"), Assert.Single(loaded.Assignments));
        Assert.Equal("user data", await File.ReadAllTextAsync(root.GetPath("archive", "Hand picked", "MOD.exe")));

        static async Task Execute(CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command)
        {
            Task? task = null;
            await AvaloniaTestDispatcher.InvokeAsync(_ => task = command.ExecuteAsync(null));
            await task!.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task AVerifiedDirectoryCanBeConfirmedBeforeTheRemainingFilesAreHashed()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["123", "124"], ["123", "124"]);
        root.CreateFile("archive/A/setup.sh", "first");
        root.CreateFile("archive/B/setup.sh", "second");
        var settings = GogArchiveManifestTests.Confirm(root);
        fixture.AddProduct("123", "First", [], fixture.Group("linux", "en", "one", "1", fixture.Part("setup.sh", "first")));
        fixture.AddProduct("124", "Second", [], fixture.Group("linux", "en", "two", "1", fixture.Part("setup.sh", "second")));
        await fixture.SignInAsync();
        using var stop = new CancellationTokenSource();
        using var inspected = new ManualResetEventSlim();
        var preview = new TaskCompletionSource<GogArchiveDirectoryResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = fixture.Inventory.ScanAsync(settings, ct: stop.Token,
            completedDirectories: new DirectoryProgress(rows =>
            {
                if (rows.FirstOrDefault(row => row.RelativePath == "A") is { } first && preview.TrySetResult(first))
                    inspected.Wait(TimeSpan.FromSeconds(10));
            }));
        GogArchiveManifestSnapshot saved;
        try
        {
            var folder = await preview.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(GogArchiveMappingStatus.Verified, folder.Mapping);
            Assert.False(scan.IsCompleted);
            var product = Assert.Single(folder.Products);
            var store = new GogArchiveManifestStore();
            saved = await GogArchiveManifestTests.Save(store, settings, await store.LoadAsync(settings),
                new GogArchiveAssignment(product.Id, product.Title, folder.RelativePath));
            stop.Cancel();
        }
        finally { inspected.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scan);

        Assert.Equal("A", Assert.Single(saved.Assignments).RelativePath);
        Assert.Equal("second", await File.ReadAllTextAsync(root.GetPath("archive", "B", "setup.sh")));
        Assert.Equal(saved.Assignments.ToArray(), (await new GogArchiveManifestStore().LoadAsync(settings)).Assignments.ToArray());
    }

    private sealed class DirectoryProgress(Action<IReadOnlyList<GogArchiveDirectoryResult>> action) :
        IProgress<IReadOnlyList<GogArchiveDirectoryResult>>
    {
        public void Report(IReadOnlyList<GogArchiveDirectoryResult> value) => action(value);
    }

    [Fact]
    public void DownloadManagerOffersInventoryWithoutASelectedGame()
    {
        using var root = new TemporaryDirectory();
        var manager = new DownloadManagerService(root.GetPath("downloads.json"), new RecordingErrorService(), TimeProvider.System);
        var opened = false;
        using var model = new DownloadManagerViewModel(manager, _ => null, null, () => null,
            _ => false, (_, _) => { }, _ => Task.FromResult(false), () => opened = true);

        Assert.False(model.HasSelectedGame);
        Assert.True(model.ShowGogArchive.CanExecute(null));
        model.ShowGogArchive.Execute(null);

        Assert.True(opened);
        Assert.Empty(Directory.GetFileSystemEntries(root.RootPath));
    }

    [Fact]
    public async Task ScanUsesAccountWithAnEmptyLocalLibraryAndVerifiesExactVariantsAndAnOwnedDlc()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["11", "12", "13", "14"], ["11", "13", "14"]);
        fixture.AddProduct("11", "New official title", ["12", "900"],
            fixture.Group("windows", "en", "en-win", "build A",
                fixture.Part("setup.exe", "main"), fixture.Part("setup-1.bin", "part one")),
            fixture.Group("windows", "de", "de-win", "build A", fixture.Part("setup_de.exe", "german")),
            fixture.Group("linux", "en", "en-linux", "1.0", fixture.Part("setup.sh", "linux")));
        fixture.AddProduct("12", "Standalone DLC", [], fixture.Group("windows", "en", "dlc-win", "0.1",
            fixture.Part("expansion.exe", "dlc")));
        fixture.AddProduct("13", "New official title", [], fixture.Group("windows", "en", "different", "1",
            fixture.Part("other.exe", "fake")));
        fixture.AddProduct("14", "Account-only product", []);
        root.CreateFile("Off-site backup/Original label/setup.exe", "main");
        root.CreateFile("Off-site backup/Original label/setup-1.bin", "part one");
        root.CreateFile("Off-site backup/Original label/expansion.exe", "dlc");
        root.CreateFile("Off-site backup/Original label/setup_de.exe", "german");
        root.CreateFile("Off-site backup/Original label/MOD.exe", "user");
        root.CreateFile("Off-site backup/Original label/Extras.zip", "bonus");
        root.CreateFile("Off-site backup/Second location/setup.sh", "linux");
        root.CreateFile("New official title/custom.bin", "other");
        var before = Snapshot(root.RootPath);

        var result = await fixture.ScanAsync(root.RootPath);

        Assert.Equal(GogArchiveCatalogStatus.Available, result.CatalogStatus);
        Assert.Equal(["11", "12", "13", "14"], result.Products.Select(product => product.Id).Order());
        Assert.DoesNotContain("900", fixture.ProductsRequested);
        var folder = Find(result, "Off-site backup/Original label");
        Assert.Equal(GogArchiveMappingStatus.Verified, folder.Mapping);
        Assert.Equal(["11", "12"], folder.Products.Select(product => product.Id).Order());
        Assert.Equal(["de-win", "dlc-win", "en-win"], folder.Packages
            .Where(package => package.Evidence == GogArchiveEvidence.Current).Select(package => package.Variant.GroupId).Order());
        var dlc = Assert.Single(folder.Packages, package => package.Product.Id == "12");
        Assert.Equal("11", dlc.Product.BaseProductId);
        Assert.Equal(["Extras.zip", "MOD.exe"], folder.ProtectedFiles);
        Assert.Equal(GogInstallPlatform.Linux,
            Assert.Single(Find(result, "Off-site backup/Second location").Packages).Variant.Platform);
        Assert.True(folder.SharesProductWithAnotherDirectory);
        Assert.Equal(GogArchiveMappingStatus.Ambiguous, Find(result, "New official title").Mapping);
        Assert.Equal(5, result.Metrics.InstallerOpens);
        Assert.Equal(5, result.Metrics.HashPasses);
        Assert.Equal(fixture.MetadataRequests, result.Metrics.MetadataRequests);
        Assert.Equal(before, Snapshot(root.RootPath));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public async Task ScanIsIndependentOfTheLocalLibraryAndInstallationState(bool hasLibraryItem, bool installed, bool linked)
    {
        using var root = new TemporaryDirectory();
        using var library = new TemporaryDirectory();
        using var fixture = new Fixture(["21"], ["21"]);
        fixture.AddProduct("21", "GOG title", [], fixture.Group("linux", "en", "exact", "latest",
            fixture.Part("game.sh", "installer")));
        root.CreateFile("Local display title/game.sh", "installer");
        if (hasLibraryItem)
        {
            var entry = new MediaItem { Title = "Local display title" };
            if (installed)
                entry.CustomFields[CustomFieldKeyHelper.StoreInstallPath] = "/synthetic/installed";
            if (linked)
            {
                entry.CustomFields[CustomFieldKeyHelper.StoreGameId] = "21";
                entry.CustomFields[CustomFieldKeyHelper.StoreProviderId] = "gog";
            }
            library.CreateFile("retromind_tree.json", JsonSerializer.Serialize(new[] { entry }));
        }
        var libraryBefore = Snapshot(library.RootPath);

        var result = await fixture.ScanAsync(root.RootPath);

        Assert.Equal(GogArchiveMappingStatus.Verified, Find(result, "Local display title").Mapping);
        Assert.Equal(libraryBefore, Snapshot(library.RootPath));
    }

    [Fact]
    public async Task MissingBinEqualLengthMismatchUnknownFilesAndMissingMd5StayProtected()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["31", "32", "33"], ["31", "32", "33"]);
        fixture.AddProduct("31", "Title", [], fixture.Group("windows", "en", "multi", "1",
            fixture.Part("setup.exe", "good"), fixture.Part("setup-1.bin", "required")));
        fixture.AddProduct("32", "Other title", [], fixture.Group("linux", "en-US", "missing-checksum", "1",
            fixture.Part("other.sh", "data", checksum: false)));
        fixture.AddProduct("33", "Metadata down", [], fixture.Group("linux", "de", "unavailable", "1",
            fixture.Part("unavailable.sh", "fail")));
        fixture.Failures["/products/33"] = HttpStatusCode.BadGateway;
        root.CreateFile("Title/setup.exe", "evil");
        root.CreateFile("Title/MOD.exe", "good");
        root.CreateFile("Title/unknown.bin", "ours");
        root.CreateFile("Other title/other.sh", "data");
        root.CreateFile("Metadata down/unavailable.sh", "fail");

        var result = await fixture.ScanAsync(root.RootPath);

        Assert.Equal(GogArchiveCatalogStatus.Partial, result.CatalogStatus);
        var incomplete = Assert.Single(Find(result, "Title").Packages);
        Assert.Equal(GogArchiveEvidence.IncompleteOrDamaged, incomplete.Evidence);
        Assert.Equal([GogArchivePartStatus.Different, GogArchivePartStatus.Missing],
            incomplete.Parts.Select(part => part.Status));
        Assert.Equal(["MOD.exe", "setup.exe", "unknown.bin"], Find(result, "Title").ProtectedFiles);
        Assert.Equal(GogArchiveEvidence.Unverified, Assert.Single(Find(result, "Other title").Packages).Evidence);
        Assert.Equal(GogArchiveMappingStatus.Suggested, Find(result, "Metadata down").Mapping);
        Assert.Equal(1, result.Metrics.HashPasses);
        Assert.Equal(4, result.Metrics.BytesRead);
    }

    [Fact]
    public async Task AmbiguousGroupsDoNotChooseAnExactVariantAndSharedDownlinksAreReadOnce()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["41"], ["41"]);
        var part = fixture.Part("same.exe", "same");
        fixture.AddProduct("41", "Multiple editions", [],
            fixture.Group("windows", "en", "edition-a", "part 2", part),
            fixture.Group("windows", "en", "edition-b", "part 1", part),
            fixture.Group("windows", "fr", "language", "part 1", part));
        root.CreateFile("Custom/same.exe", "same");

        var result = await fixture.ScanAsync(root.RootPath);

        var folder = Find(result, "Custom");
        Assert.Equal(GogArchiveMappingStatus.Verified, folder.Mapping);
        Assert.Equal(3, folder.Packages.Count);
        Assert.All(folder.Packages, package => Assert.True(package.VariantAmbiguous));
        Assert.Contains("same.exe", folder.ProtectedFiles);
        Assert.Equal(1, result.Metrics.HashPasses);
        Assert.Equal(1, fixture.DownlinksRequested);
        Assert.Equal(1, fixture.ChecksumsRequested);
    }

    [Fact]
    public async Task RepeatedQueriesVerifyBytesIndependentlyOfLabelsLinksIdsAndPartOrder()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["45"], ["45"]);
        fixture.AddProduct("45", "Game", [], fixture.Group("windows", "en", "former-id", "20",
            fixture.Part("setup.exe", "game"), fixture.Part("setup-1.bin", "extra")));
        root.CreateFile("Custom/setup.exe", "game");
        root.CreateFile("Custom/setup-1.bin", "extra");
        var before = Snapshot(root.RootPath);
        var first = Assert.Single(Find(await fixture.ScanAsync(root.RootPath), "Custom").Packages);

        fixture.AddProduct("45", "Game", [], fixture.Group("windows", "en", "new-id", "3",
            fixture.Part("setup-1.bin", "extra"), fixture.Part("setup.exe", "game")));
        var second = Assert.Single(Find(await fixture.ScanAsync(root.RootPath), "Custom").Packages);

        Assert.Equal(GogArchiveEvidence.Current, first.Evidence);
        Assert.Equal(GogArchiveEvidence.Current, second.Evidence);
        Assert.Equal("3", second.Variant.Version);
        Assert.Equal("new-id", second.Variant.GroupId);
        Assert.Equal(first.Parts.OrderBy(part => part.Name), second.Parts.OrderBy(part => part.Name));

        fixture.AddProduct("45", "Game", [], fixture.Group("windows", "en", "new-id", "3",
            fixture.Part("setup-1.bin", "extra"), fixture.Part("setup.exe", "edit")));
        var third = Assert.Single(Find(await fixture.ScanAsync(root.RootPath), "Custom").Packages);

        Assert.Equal(GogArchiveEvidence.DifferentFromCurrent, third.Evidence);
        Assert.Equal(GogArchivePartStatus.Different, Assert.Single(third.Parts, part => part.Name == "setup.exe").Status);
        Assert.Equal(before, Snapshot(root.RootPath));
    }

    [Fact]
    public async Task ConflictingProductsStayAmbiguousEvenWithAManualAssignment()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["51", "52"], ["51", "52"]);
        var part = fixture.Part("same.exe", "contents");
        fixture.AddProduct("51", "Same title", [], fixture.Group("windows", "en", "first", "1", part));
        fixture.AddProduct("52", "Same title", [], fixture.Group("windows", "en", "second", "2", part));
        root.CreateFile("Same title/same.exe", "contents");

        var result = await fixture.ScanAsync(root.RootPath, new Dictionary<string, string> { ["Same title"] = "51" });

        var folder = Find(result, "Same title");
        Assert.Equal(GogArchiveMappingStatus.Ambiguous, folder.Mapping);
        Assert.Equal(GogArchiveMappingStatus.Ambiguous, folder.EffectiveMapping);
        Assert.Equal(["51", "52"], folder.EffectiveProducts.Select(product => product.Id).Order());
        Assert.Equal(["same.exe"], folder.ProtectedFiles);
    }

    [Fact]
    public async Task InvalidAndUnmatchedManualMappingsNeverGrantEvidence()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture([], [], signedIn: false);
        root.CreateFile("User chosen/MOD.exe", "custom");
        root.CreateDirectory("Empty");
        var before = Snapshot(root.RootPath);

        var result = await fixture.ScanAsync(root.RootPath, new Dictionary<string, string>
        {
            ["User chosen"] = "61", ["Empty"] = "62", ["../outside"] = "63", ["/absolute"] = "64"
        });

        Assert.Equal(GogArchiveCatalogStatus.SignInRequired, result.CatalogStatus);
        var folder = Find(result, "User chosen");
        Assert.Equal(GogArchiveMappingStatus.Manual, folder.EffectiveMapping);
        Assert.Equal("61", Assert.Single(folder.EffectiveProducts).Id);
        Assert.Empty(folder.Packages);
        Assert.Equal(["MOD.exe"], folder.ProtectedFiles);
        Assert.Equal(GogArchiveMappingStatus.Manual, Find(result, "Empty").EffectiveMapping);
        Assert.DoesNotContain(result.Directories, row => row.EffectiveProducts.Any(product => product.Id is "63" or "64"));
        Assert.Equal(0, result.Metrics.InstallerOpens);
        Assert.Equal(before, Snapshot(root.RootPath));
    }

    [Fact]
    public async Task HistoricalReceiptsInOldFlatAndConflictLayoutsStayReadableAfterMovingTheRoot()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture([], [], signedIn: false);
        var original = root.CreateDirectory("original");
        var revision = new string('A', 64);
        var digest = Convert.ToHexString(SHA256.HashData("game"u8));
        var receipt = new GogInstallerPayload(1, revision, [new("game.sh", 4, digest)]);
        var layouts = new[] { "My old game", $"71/linux/{revision}", $"My backup/Versions/v1 (71-linux-{receipt.Revision})" };
        foreach (var layout in layouts)
        {
            root.CreateFile($"original/{layout}/game.sh", "game");
            root.CreateFile($"original/{layout}/.retromind-gog-payload-v1-{revision}.json", JsonSerializer.Serialize(receipt));
        }
        root.CreateFile($"original/My old game/.retromind-gog-71-linux-{revision}", string.Empty);
        var moved = root.GetPath("moved");
        Directory.Move(original, moved);
        var before = Snapshot(moved);

        var result = await fixture.ScanAsync(moved);

        foreach (var layout in layouts)
        {
            var folder = Find(result, layout);
            var package = Assert.Single(folder.Packages);
            Assert.Equal(GogArchiveEvidence.Historical, package.Evidence);
            Assert.Equal("71", package.Product.Id);
            Assert.Equal(string.Empty, package.Variant.Language);
            Assert.Equal(digest, Assert.Single(package.Parts).Sha256);
        }
        Assert.Equal(before, Snapshot(moved));
    }

    [Theory]
    [InlineData("bad-json", false)]
    [InlineData("unsafe-path", false)]
    [InlineData("missing-part", true)]
    [InlineData("changed-part", true)]
    public async Task DamagedOrIncompleteLegacyEvidenceNeverVerifiesAProduct(string scenario, bool hasValidReceipt)
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture([], [], signedIn: false);
        var revision = new string('B', 64);
        var receipt = new GogInstallerPayload(1, revision, [new(scenario == "unsafe-path" ? "../outside.exe" : "old.exe", 4,
            Convert.ToHexString(SHA256.HashData("good"u8)))]);
        root.CreateFile($"Custom/.retromind-gog-81-windows-{revision}", string.Empty);
        root.CreateFile($"Custom/.retromind-gog-payload-v1-{revision}.json",
            scenario == "bad-json" ? "{" : JsonSerializer.Serialize(receipt));
        if (scenario != "missing-part")
            root.CreateFile("Custom/old.exe", "evil");
        var before = Snapshot(root.RootPath);

        var result = await fixture.ScanAsync(root.RootPath);

        var folder = Find(result, "Custom");
        Assert.Equal(hasValidReceipt ? GogArchiveEvidence.IncompleteOrDamaged : GogArchiveEvidence.Unverified,
            Assert.Single(folder.Packages).Evidence);
        Assert.NotEqual(GogArchiveMappingStatus.Verified, folder.Mapping);
        Assert.Equal(before, Snapshot(root.RootPath));
    }

    [Fact]
    public async Task AccountChangeDuringMetadataLookupDiscardsProviderResults()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["91"], ["91"]);
        fixture.AddProduct("91", "From previous account", [], fixture.Group("windows", "en", "id", "1",
            fixture.Part("game.exe", "game")));
        root.CreateFile("From previous account/game.exe", "game");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.BeforeRequest = async (path, ct) =>
        {
            if (path == "/products/91")
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
            }
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = fixture.ScanAsync(root.RootPath, ct: timeout.Token);
        await entered.Task.WaitAsync(timeout.Token);
        await fixture.Auth.SignOutAsync(forgetPersistentToken: false, timeout.Token);
        await fixture.SignInAsync("other");
        release.SetResult();

        var result = await pending;

        Assert.Equal(GogArchiveCatalogStatus.AccountChanged, result.CatalogStatus);
        Assert.Empty(result.Products);
        Assert.Empty(Find(result, "From previous account").Packages);
        Assert.Equal(GogArchiveMappingStatus.Unknown, Find(result, "From previous account").Mapping);
    }

    [Fact]
    public async Task AccountChangeDuringLocalEnumerationDoesNotStartANewAccountLookup()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["92"], ["92"]);
        using var release = new ManualResetEventSlim();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await fixture.SignInAsync();
        root.CreateFile("Unknown/setup.exe", "data");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scan = fixture.ScanAsync(root.RootPath, progress: new InlineProgress(value =>
        {
            if (value.Phase == GogArchiveScanPhase.Enumerating && entered.TrySetResult())
                release.Wait(timeout.Token);
        }), ct: timeout.Token);

        try
        {
            await entered.Task.WaitAsync(timeout.Token);
            await fixture.Auth.SignOutAsync(forgetPersistentToken: false, timeout.Token);
            await fixture.SignInAsync("other");
        }
        finally
        {
            release.Set();
        }

        var result = await scan;
        Assert.Equal(GogArchiveCatalogStatus.AccountChanged, result.CatalogStatus);
        Assert.Equal(0, fixture.MetadataRequests);
        Assert.Equal(["setup.exe"], Find(result, "Unknown").ProtectedFiles);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task OwnershipEndpointFailureDoesNotConfirmEvenAnExactFileMatch(HttpStatusCode status)
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["101"], ["101"]);
        fixture.AddProduct("101", "Expected title", [], fixture.Group("linux", "en", "id", "1",
            fixture.Part("setup.sh", "game")));
        fixture.Failures["/user/data/games"] = status;
        root.CreateFile("Expected title/setup.sh", "game");

        var result = await fixture.ScanAsync(root.RootPath);

        Assert.Equal(status == HttpStatusCode.Forbidden ? GogArchiveCatalogStatus.AccessDenied :
            GogArchiveCatalogStatus.Unavailable, result.CatalogStatus);
        Assert.Empty(result.Products);
        Assert.Empty(Find(result, "Expected title").Packages);
        Assert.Equal(0, result.Metrics.HashPasses);
    }

    [Fact]
    public async Task ProviderRateLimitStopsAdditionalRequests()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["105", "106", "107"], ["105", "106", "107"]);
        fixture.AddProduct("105", "Matching product", [], fixture.Group("linux", "en", "id", "1",
            fixture.Part("setup.sh", "game")));
        fixture.Failures["/products/106"] = HttpStatusCode.TooManyRequests;
        root.CreateFile("Matching product/setup.sh", "game");

        var result = await fixture.ScanAsync(root.RootPath);

        Assert.Equal(GogArchiveCatalogStatus.RateLimited, result.CatalogStatus);
        Assert.Equal(4, fixture.MetadataRequests);
        Assert.Equal(0, result.Metrics.HashPasses);
        Assert.Equal(GogArchiveMappingStatus.Suggested, Find(result, "Matching product").Mapping);
    }

    [Fact]
    public async Task CancellationInterruptsAnActiveHashReadWithoutMutatingTheArchive()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["110"], ["110"]);
        var payload = new string('b', 512 * 1024);
        fixture.AddProduct("110", "Large file", [], fixture.Group("linux", "en", "id", "1", fixture.Part("setup.sh", payload)));
        root.CreateFile("Large file/setup.sh", payload);
        var before = Snapshot(root.RootPath);
        long bytesAtCancellation = 0;
        using var stop = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.ScanAsync(root.RootPath,
            progress: new InlineProgress(value =>
            {
                if (value.BytesRead <= 0)
                    return;
                bytesAtCancellation = value.BytesRead;
                stop.Cancel();
            }), ct: stop.Token));

        Assert.InRange(bytesAtCancellation, 1, payload.Length - 1);
        Assert.Equal(before, Snapshot(root.RootPath));
        output.WriteLine($"Cancelled while hashing after {bytesAtCancellation} of {payload.Length} bytes.");
    }

    [Fact]
    public async Task ScannerDoesNotFollowLinksOrUseAMissingOrReplacedConfirmedVolume()
    {
        using var root = new TemporaryDirectory();
        using var fixture = new Fixture(["111"], ["111"]);
        fixture.AddProduct("111", "Title", [], fixture.Group("linux", "en", "id", "1",
            fixture.Part("setup.sh", "game")));
        var target = root.CreateDirectory("target");
        var outside = root.CreateFile("outside/setup.sh", "game");
        Directory.CreateSymbolicLink(Path.Combine(target, "Linked folder"), Path.GetDirectoryName(outside)!);
        File.CreateSymbolicLink(Path.Combine(target, "setup.sh"), outside);
        var settings = GogArchiveVolume.Confirm(new DownloadSettings { GogArchiveDirectory = target });

        await fixture.SignInAsync();
        var scan = await fixture.Inventory.ScanAsync(settings);
        Assert.Empty(Find(scan, ".").Packages);
        Assert.Contains("setup.sh", Find(scan, ".").ProtectedFiles);
        Assert.Equal(0, scan.Metrics.HashPasses);

        Directory.Move(target, root.GetPath("original"));
        Assert.Equal(GogArchiveReadStatus.Missing, (await fixture.Inventory.ScanAsync(settings)).ReadStatus);
        Directory.CreateDirectory(target);
        var wrong = await fixture.Inventory.ScanAsync(settings);
        Assert.Equal(GogArchiveReadStatus.DifferentVolume, wrong.ReadStatus);
        Assert.Empty(wrong.Directories);
        Assert.Empty(Directory.GetFileSystemEntries(target));
    }

    [Fact]
    public async Task ScanRejectsReplacementOfTheDefaultArchiveDirectoryDuringTheScan()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")));
        using var fixture = new Fixture(["112"], ["112"]);
        fixture.AddProduct("112", "Title", [], fixture.Group("linux", "en", "variant", "1",
            fixture.Part("setup.sh", "game")));
        root.CreateFile("GogOfflineInstallers/setup.sh", "game");
        await fixture.SignInAsync();
        var oldArchive = GogInstallerArchive.DefaultRoot;
        var swapped = false;

        var result = await fixture.Inventory.ScanAsync(new DownloadSettings(), progress: new InlineProgress(value =>
        {
            if (value.Phase != GogArchiveScanPhase.Catalog || swapped)
                return;
            Directory.Move(oldArchive, root.GetPath("original"));
            Directory.CreateDirectory(oldArchive);
            swapped = true;
        }));

        Assert.True(swapped);
        Assert.Equal(GogArchiveReadStatus.UnsafeOrUnreadable, result.ReadStatus);
        Assert.Empty(result.Directories);
        Assert.Equal("game", File.ReadAllText(root.GetPath("original", "setup.sh")));
        Assert.Empty(Directory.GetFileSystemEntries(oldArchive));
    }

    [Fact]
    public async Task SyntheticLibraryReadsEachRelevantFileOnceAndReportsWorkAndCancellation()
    {
        using var root = new TemporaryDirectory();
        var ids = Enumerable.Range(200, 24).Select(id => id.ToString()).ToArray();
        using var fixture = new Fixture(ids, ids);
        const int copies = 8;
        long expectedBytes = 0;
        foreach (var id in ids)
        {
            var setup = $"setup_{id}.exe";
            var bin = $"setup_{id}-1.bin";
            var bytes = new string('b', 65536 + int.Parse(id));
            fixture.AddProduct(id, $"Stock title {id}", [], fixture.Group("windows", "en", "main", "A",
                fixture.Part(setup, id), fixture.Part(bin, bytes)));
            for (var copy = 0; copy < copies; copy++)
            {
                root.CreateFile($"Set {id}-{copy}/{setup}", id);
                root.CreateFile($"Set {id}-{copy}/{bin}", bytes);
                root.CreateFile($"Set {id}-{copy}/MOD.exe", "same extension, unknown file");
                root.CreateFile($"Set {id}-{copy}/Notes.txt", "protected");
                expectedBytes += id.Length + bytes.Length;
            }
        }
        var before = Snapshot(root.RootPath);
        var managedBefore = GC.GetTotalMemory(forceFullCollection: true);
        long managedPeak = managedBefore;

        var result = await fixture.ScanAsync(root.RootPath, progress: new InlineProgress(_ =>
            managedPeak = Math.Max(managedPeak, GC.GetTotalMemory(false))));

        managedPeak = Math.Max(managedPeak, GC.GetTotalMemory(false));
        var metrics = result.Metrics;
        Assert.Equal(ids.Length * copies + 1, metrics.Directories);
        Assert.Equal(ids.Length * copies * 4, metrics.Files);
        Assert.Equal(ids.Length * copies * 3, metrics.InstallerCandidates);
        Assert.Equal(ids.Length * copies * 2, metrics.InstallerOpens);
        Assert.Equal(metrics.InstallerOpens, metrics.HashPasses);
        Assert.Equal(expectedBytes, metrics.BytesRead);
        Assert.Equal(2 + ids.Length + ids.Length * 4, metrics.MetadataRequests);
        Assert.Equal(fixture.MetadataRequests, metrics.MetadataRequests);
        Assert.Equal(before, Snapshot(root.RootPath));
        output.WriteLine($"{metrics}; sampled managed memory baseline={managedBefore} bytes, peak={managedPeak} bytes");

        using var stop = new CancellationTokenSource();
        var phases = new List<GogArchiveScanPhase>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.ScanAsync(root.RootPath,
            progress: new InlineProgress(value =>
            {
                phases.Add(value.Phase);
                if (value.Phase == GogArchiveScanPhase.Verifying)
                    stop.Cancel();
            }), ct: stop.Token));
        Assert.Contains(GogArchiveScanPhase.Verifying, phases);
        Assert.Equal(before, Snapshot(root.RootPath));
        output.WriteLine("Cancellation at the start of verification returned without an inventory and left path/hash snapshot unchanged.");
    }

    [Theory]
    [InlineData(2_161_488, 2_097_152)]
    [InlineData(1_014_992, 1_048_576)]
    public async Task InitialInventoryFindsStandaloneExeDespiteRoundedCatalogSize(int size, long catalogSize)
    {
        using var root = new TemporaryDirectory();
        using var api = new Fixture(["123"], ["123"]);
        var content = new string('a', size);
        root.CreateFile("Unrelated/setup.exe", content);
        api.AddProduct("123", "Example Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", content, catalogSize: catalogSize)));

        var scan = await api.ScanAsync(root.RootPath);

        var package = Assert.Single(Find(scan, "Unrelated").Packages);
        Assert.Equal(GogArchiveEvidence.Current, package.Evidence);
        Assert.Equal(size, Assert.Single(package.Variant.Files).Size);
        Assert.Equal(GogArchivePartStatus.Verified, Assert.Single(package.Parts).Status);
    }

    [Fact]
    public async Task RoundedSizeFindsLargeBinButExactProviderSizeStillGatesVerification()
    {
        const long catalog = 4_293_918_720;
        const long local = 4_294_967_294;
        using var root = new TemporaryDirectory();
        using var api = new Fixture(["123"], ["123"]);
        var path = root.CreateFile("Unrelated/setup-1.bin", string.Empty);
        using (var stream = File.OpenWrite(path))
            stream.SetLength(local);
        api.AddProduct("123", "Example Game", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup-1.bin", "synthetic fixture", catalogSize: catalog, checksumSize: local + 1)));

        var scan = await api.ScanAsync(root.RootPath);

        var package = Assert.Single(Find(scan, "Unrelated").Packages);
        Assert.Equal(GogArchiveEvidence.DifferentFromCurrent, package.Evidence);
        var part = Assert.Single(package.Parts);
        Assert.Equal(GogArchivePartStatus.WrongSize, part.Status);
        Assert.Equal(local + 1, part.ExpectedSize);
        Assert.Equal(local, part.ObservedSize);
        Assert.Equal(0, scan.Metrics.BytesRead);
    }

    [Fact]
    public async Task ReusedCatalogFileAndGroupIdsKeepTheirDistinctDownlinks()
    {
        using var root = new TemporaryDirectory();
        using var api = new Fixture(["123", "456"], ["123", "456"]);
        root.CreateFile("First/setup.exe", "first");
        root.CreateFile("Second/setup.exe", "second");
        api.AddProduct("123", "First", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", "first", fileId: "installer0")));
        api.AddProduct("456", "Second", [], api.Group("windows", "en", "en1", "1",
            api.Part("setup.exe", "second", fileId: "installer0")));

        var scan = await api.ScanAsync(root.RootPath);

        Assert.Contains(Find(scan, "First").Packages, package => package.Product.Id == "123" &&
            package.Evidence == GogArchiveEvidence.Current);
        Assert.Contains(Find(scan, "Second").Packages, package => package.Product.Id == "456" &&
            package.Evidence == GogArchiveEvidence.Current);
        Assert.Equal(2, api.DownlinksRequested);
    }

    private static GogArchiveDirectoryResult Find(GogArchiveInventoryResult inventory, string path) =>
        Assert.Single(inventory.Directories, folder => folder.RelativePath == path);

    private static string[] Snapshot(string root) => Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(root, path) + (Directory.Exists(path)
            ? "/" : " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))))
        .Order(StringComparer.Ordinal).ToArray();

    private sealed class InlineProgress(Action<GogArchiveInventoryProgress> update) : IProgress<GogArchiveInventoryProgress>
    {
        public void Report(GogArchiveInventoryProgress value) => update(value);
    }

    internal sealed class Fixture : HttpMessageHandler
    {
        private readonly HttpClient _client;
        private readonly InMemorySecretStore _secrets = new();
        private readonly string[] _owned, _games;
        private readonly Dictionary<string, string> _responses = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _titles = new(StringComparer.Ordinal);
        private readonly bool _signedIn;
        private int _partId;
        private bool _initialized;
        internal GogArchiveInventory Inventory { get; }
        internal GogInstallService Installer { get; }
        internal GogAuthService Auth { get; }
        internal Dictionary<string, HttpStatusCode> Failures { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, Func<HttpResponseMessage>> Responses { get; } = new(StringComparer.Ordinal);
        internal List<string> RequestPaths { get; } = [];
        internal List<string> ProductsRequested { get; } = [];
        internal int MetadataRequests { get; private set; }
        internal int DownlinksRequested { get; private set; }
        internal int ChecksumsRequested { get; private set; }
        internal Func<string, CancellationToken, Task>? BeforeRequest { get; set; }
        internal Func<HttpResponseMessage>? TokenResponse { get; set; }
        internal Action<HttpRequestMessage>? InspectRequest { get; set; }
        internal RecordingErrorService InventoryErrors { get; } = new();

        internal Fixture(string[] owned, string[] games, bool signedIn = true)
        {
            _owned = owned;
            _games = games;
            _signedIn = signedIn;
            _client = new HttpClient(this, disposeHandler: false);
            Auth = new GogAuthService(_secrets, new GogOAuthClient(_client), new GogPkceService(), new RecordingErrorService());
            Installer = new GogInstallService(Auth, _client, _client, _client);
            Inventory = new GogArchiveInventory(Auth, new GogLibraryService(Auth, _client), Installer, InventoryErrors);
        }

        internal async Task SignInAsync(string account = "primary")
        {
            await StoreRefreshTokenAsync(account);
            Assert.True(await Auth.TryRefreshSessionAsync());
            _initialized = true;
        }

        internal Task StoreRefreshTokenAsync(string account = "primary") =>
            _secrets.SetAsync(new SecretKey("retromind:gog", "default"), $"fixture-{account}");

        internal async Task<GogArchiveInventoryResult> ScanAsync(string root,
            IReadOnlyDictionary<string, string>? mappings = null, IProgress<GogArchiveInventoryProgress>? progress = null,
            CancellationToken ct = default)
        {
            if (!_initialized && _signedIn)
                await SignInAsync();
            return await Inventory.ScanAsync(new DownloadSettings { GogArchiveDirectory = root }, mappings, progress, ct);
        }

        internal object Group(string platform, string language, string id, string version, params object[] files) =>
            new { os = platform, language, id, version, files, count = files.Length };

        internal object Part(string name, string content, bool checksum = true, long? catalogSize = null,
            long? checksumSize = null, string? fileId = null)
        {
            var id = ++_partId;
            var bytes = Encoding.UTF8.GetBytes(content);
            var downlink = "https://api.gog.com/downlink/" + id;
            var url = $"https://cdn.example.invalid/files/{id}/{name}";
            var checksumUrl = checksum ? $"https://cdn.example.invalid/checksum/{id}" : null;
            _responses.Add("/downlink/" + id, JsonSerializer.Serialize(new { downlink = url, checksum = checksumUrl }));
            if (checksum)
                _responses.Add("/checksum/" + id,
                    $"<file md5=\"{Convert.ToHexString(MD5.HashData(bytes))}\" total_size=\"{checksumSize ?? bytes.Length}\" />");
            return new { id = (object?)fileId ?? id, size = catalogSize ?? bytes.Length, downlink };
        }

        internal void AddProduct(string id, string title, string[] children, params object[] installers)
        {
            _titles[id] = title;
            _responses["/products/" + id] = JsonSerializer.Serialize(new
            {
                id, title, downloads = new { installers }, expanded_dlcs = children.Select(child => new { id = child })
            });
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/token")
            {
                if (TokenResponse != null)
                    return TokenResponse();
                var form = request.Content == null ? request.RequestUri.Query : await request.Content.ReadAsStringAsync(ct);
                var account = form.Contains("fixture-other", StringComparison.Ordinal) ? "2" : "1";
                return Json(JsonSerializer.Serialize(new
                {
                    access_token = "fixture-token-" + account, refresh_token = "fixture-refresh-" + account,
                    token_type = "bearer", expires_in = 3600, user_id = account
                }));
            }
            MetadataRequests++;
            RequestPaths.Add(path);
            InspectRequest?.Invoke(request);
            if (BeforeRequest != null)
                await BeforeRequest(path, ct);
            if (Responses.TryGetValue(path, out var respond))
                return respond();
            if (Failures.TryGetValue(path, out var failure))
                return new HttpResponseMessage(failure);
            if (path == "/account/getFilteredProducts")
                return Json(JsonSerializer.Serialize(new { totalPages = 1, products = _games.Select(id =>
                    new { id, title = _titles.GetValueOrDefault(id, "Catalog " + id) }) }));
            if (path == "/user/data/games")
                return Json(JsonSerializer.Serialize(new { owned = _owned }));
            if (path.StartsWith("/products/", StringComparison.Ordinal))
                ProductsRequested.Add(path["/products/".Length..]);
            if (path.StartsWith("/downlink/", StringComparison.Ordinal))
                DownlinksRequested++;
            if (path.StartsWith("/checksum/", StringComparison.Ordinal))
            {
                ChecksumsRequested++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_responses[path], Encoding.UTF8, "application/xml") };
            }
            return Json(_responses[path]); // Unexpected installer payload or unrelated requests fail the fixture.
        }

        private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(content, Encoding.UTF8, "application/json")
        };

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _client.Dispose();
            base.Dispose(disposing);
        }
    }
}
