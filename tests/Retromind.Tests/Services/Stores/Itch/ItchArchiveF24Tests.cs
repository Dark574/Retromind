using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores.Itch;
using Retromind.Services.Stores;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed partial class ItchArchiveStoreTests
{
    private static readonly DateTimeOffset F24Date = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(10L, 10L, 5L, 5L, null, (int)ItchArchiveUpdateReason.SameBuild)]
    [InlineData(90L, 10L, 5L, 6L, null, (int)ItchArchiveUpdateReason.NewBuild)]
    [InlineData(10L, 90L, 6L, 5L, null, (int)ItchArchiveUpdateReason.OlderBuild)]
    [InlineData(10L, 90L, null, null, null, (int)ItchArchiveUpdateReason.UnknownBuildOrder)]
    [InlineData(90L, 10L, null, null, 90L, (int)ItchArchiveUpdateReason.NewBuild)]
    [InlineData(10L, 90L, 7L, 5L, 10L, (int)ItchArchiveUpdateReason.ConflictingBuild)]
    [InlineData(10L, 10L, 5L, 6L, null, (int)ItchArchiveUpdateReason.ConflictingBuild)]
    [InlineData(10L, 90L, 5L, 5L, null, (int)ItchArchiveUpdateReason.ConflictingBuild)]
    [InlineData(10L, null, 5L, null, null, (int)ItchArchiveUpdateReason.UnavailableBuild)]
    public void F24_WharfUsesChannelOrderAndParentRelationship(long prior, long? latest, long? oldNumber,
        long? number, long? parent, int expected)
    {
        var entry = F24Entry(build: prior, number: oldNumber);
        var offer = new ItchArchiveOnlineOffer(latest, entry.Receipt.Evidence.Offer with
        { BuildNumber = number, ParentBuildId = parent }, null);
        Assert.Equal((ItchArchiveUpdateReason)expected, ItchArchiveUpdate.Compare(entry, offer).Reason);
    }

    [Fact]
    public void F24_ExplicitDeveloperLabelDoesNotControlTechnicalReleaseOrder()
    {
        var entry = F24Entry(build: 90, number: 5);
        var old = entry.Receipt.Evidence with { Offer = entry.Receipt.Evidence.Offer with { DeveloperVersion = "2.9" } };
        entry = entry with { Receipt = entry.Receipt with { Evidence = old } };
        var offer = new ItchArchiveOnlineOffer(10, old.Offer with { BuildNumber = 6 }, null);
        Assert.Equal(ItchArchiveUpdateReason.NewBuild, ItchArchiveUpdate.Compare(entry, offer).Reason);
        var contradictory = entry with { Receipt = entry.Receipt with { Evidence = old with { Offer = old.Offer with { ParentBuildId = 50 } } } };
        Assert.Equal(ItchArchiveUpdateReason.ConflictingBuild, ItchArchiveUpdate.Compare(contradictory,
            new(90, old.Offer with { ParentBuildId = 51 }, null)).Reason);
        Assert.Equal(ItchArchiveUpdateReason.NewBuildVersionConflict,
            ItchArchiveUpdate.Compare(entry, offer with { Metadata = offer.Metadata with { DeveloperVersion = "1.1" } }).Reason);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable,
            ItchArchiveUpdate.Compare(entry, offer with { Metadata = offer.Metadata with { DeveloperVersion = "earlier edition" } }).Status);
    }

    [Theory]
    [InlineData("same", (int)ItchArchiveUpdateReason.SameMetadata)]
    [InlineData("size", (int)ItchArchiveUpdateReason.ChangedSize)]
    [InlineData("filename", (int)ItchArchiveUpdateReason.ChangedMetadata)]
    [InlineData("date", (int)ItchArchiveUpdateReason.ChangedMetadata)]
    [InlineData("both", (int)ItchArchiveUpdateReason.ChangedMetadata)]
    [InlineData("editorial", (int)ItchArchiveUpdateReason.SameMetadata)]
    [InlineData("unknown", (int)ItchArchiveUpdateReason.InsufficientMetadata)]
    [InlineData("missing-size", (int)ItchArchiveUpdateReason.InsufficientMetadata)]
    [InlineData("same-validator", (int)ItchArchiveUpdateReason.SameValidator)]
    [InlineData("changed-validator", (int)ItchArchiveUpdateReason.ChangedValidator)]
    [InlineData("new-resource", (int)ItchArchiveUpdateReason.SameMetadata)]
    [InlineData("contradiction", (int)ItchArchiveUpdateReason.InsufficientMetadata)]
    public void F24_ClassicMetadataAndScopedRepresentations(string scenario, int expected)
    {
        var original = F24Entry();
        var evidence = original.Receipt.Evidence;
        var validator = new ItchPackageTransfer.PartialIdentity(new string('A', 64), new string('B', 64), 100);
        var entry = original with { Receipt = original.Receipt with { Evidence = evidence with { Validator = validator } } };
        var old = evidence.Offer;
        var offer = new ItchArchiveOnlineOffer(null, scenario switch
        {
            "size" or "contradiction" => old with { CatalogLength = 200 },
            "filename" => old with { Filename = "renamed.zip" },
            "date" => old with { UpdatedAt = F24Date.AddDays(1) },
            "both" => old with { Filename = "renamed.zip", UpdatedAt = F24Date.AddDays(1) },
            "editorial" => old with { DisplayName = "new description" },
            "unknown" => old with { UpdatedAt = null },
            "missing-size" => old with { CatalogLength = null },
            _ => old
        }, scenario switch
        {
            "same-validator" or "contradiction" => validator,
            "changed-validator" => validator with { Validator = new string('C', 64) },
            "new-resource" => validator with { Resource = new string('D', 64) },
            _ => null
        });
        Assert.Equal((ItchArchiveUpdateReason)expected, ItchArchiveUpdate.Compare(entry, offer).Reason);
    }

    [Fact]
    public void F24_ArchitectureEvidenceDistinguishesARepurposedUploadSlot()
    {
        var entry = F24Entry();
        var evidence = entry.Receipt.Evidence;
        var offer = new ItchArchiveOnlineOffer(null, evidence.Offer with { LinuxArchitecture = "amd64", CatalogLength = 200 }, null);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, ItchArchiveUpdate.Compare(entry, offer).Status);
        entry = entry with { Receipt = entry.Receipt with { Evidence = evidence with { Offer = evidence.Offer with { LinuxArchitecture = "386" } } } };
        Assert.Equal(ItchArchiveUpdateReason.VariantChanged, ItchArchiveUpdate.Compare(entry, offer).Reason);
        Assert.Equal("amd64", ItchUpload.Parse(F24Wharf(17, 10, 6)).LinuxArchitecture);
    }

    [Fact]
    public void F24_VariantWithCurrentGenerationDoesNotOfferItsHistoricalGenerations()
    {
        var older = F24Entry(build: 90, number: 5);
        var current = F24Entry(build: 10, number: 6);
        var variant = ItchArchiveVariant.From(older);
        var now = DateTimeOffset.UtcNow;
        var check = new ItchArchiveCheck(variant, ItchArchiveUpdate.Basis([older, current]), now, now,
            new(10, current.Receipt.Evidence.Offer, null), ItchArchiveUpdateReason.Unchecked);
        Assert.Equal(ItchArchiveUpdateStatus.Current, ItchArchiveUpdate.Evaluate(variant, [older, current], check).Status);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, ItchArchiveUpdate.Evaluate(variant, [older], check).Status);
        Assert.Equal(ItchArchiveUpdateStatus.NotComparable, ItchArchiveUpdate.Evaluate(variant, [current with { Available = false }], check).Status);
        var different = F24Entry(build: 30, number: 10);
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdate.Evaluate(variant, [older, different], check).Status);
        Assert.Equal(ItchArchiveUpdateStatus.Current, ItchArchiveUpdate.Evaluate(variant, [current, different], check).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task F24_RepeatedCheckAndRestartRemainAvailableUntilConfirmedPublication(bool identical)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var first = await F24Publish(root, store, settings, target, "first", "content", build: 90, number: 5);
        var bytes = File.ReadAllBytes(Path.Combine(first.Directory.Path, Path.GetFileName(first.Receipt.PackagePath)));
        var manifestPath = root.GetPath("archive", ItchArchiveStore.ManifestName);
        var original = File.ReadAllBytes(manifestPath);
        var calls = 0;
        var fail = false;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException("Unexpected HTTP.")));
        var provider = F24Provider(root, http, (_, _) =>
        {
            calls++;
            if (fail) throw new ItchException(ItchFailure.Forbidden);
            return Task.FromResult(F24Uploads(F24Wharf(17, 10, 6)));
        });

        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Checked().Status);
        await store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
        Assert.Equal(2, calls);
        Assert.Equal(original, File.ReadAllBytes(manifestPath));
        store = new(root.RootPath);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Checked().Status);
        store.SetVersion(settings, Assert.Single(store.List(settings)), "display only");
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Checked().Status);
        store.SetVersion(settings, Assert.Single(store.List(settings)), null);
        fail = true;
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Checked().Status);
        Assert.Equal(ItchFailure.Forbidden, Checked().Failure);
        fail = false;

        // A failed publish cannot discharge the available update.
        var interrupted = Work(root, "interrupted");
        CreateZip(interrupted.Path, "unpublished");
        using (var input = ItchPackageFile.Open(interrupted, "package"))
        {
            var unpublished = await input.HashAsync(null, null, default);
            await Assert.ThrowsAsync<IOException>(() => store.PublishAsync(Order(F24Plan(target, 10, 6)), input,
                unpublished, settings, default, beforePublish: () => throw new IOException("interrupted")));
        }
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, Checked().Status);

        var second = await F24Publish(root, store, settings, target, "second", "different", 10, 6,
            identical ? bytes : null);
        Assert.Equal(identical, first.Receipt.Generation == second.Receipt.Generation);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Checked().Status);
        store = new(root.RootPath);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Checked().Status);
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Checked().Status);
        if (identical)
        {
            Assert.Equal(90L, first.Receipt.BuildId);
            Assert.Equal(10L, Assert.Single(store.List(settings)).Observation?.BuildId);
            Assert.Single(store.Browse(settings).Packages);
            var entry = Assert.Single(store.List(settings));
            Assert.Equal(ItchArchiveUpdateStatus.Current, ItchArchiveUpdate.Compare(entry,
                new(90, entry.Receipt.Evidence.Offer, null)).Status);
        }
        else Assert.Equal(2, store.Browse(settings).Packages.Length);

        ItchArchiveUpdate Checked() => Assert.Single(F24Statuses(store, settings, provider)).Value;
    }

    [Fact]
    public async Task F24_ManualStrikeAlertRemainsLocalAcrossAssociationAndSignOut()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/local"), "Strike Alert", "StrikeAlert-windows.zip");
        var plan = ImportPlan(root, target, path);
        plan = plan with { UploadId = null, Archive = plan.Archive! with { Title = "Strike Alert",
            Association = new(null), ManualVersion = "personal" } };
        var product = Guid.NewGuid().ToString("N");
        await ImportAsync(store, root, Order(plan) with { StoreGameId = product, Platform = "windows" }, settings);
        var calls = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (_, _) =>
        {
            calls++;
            return Task.FromResult(F24Uploads(F24Classic(17, 100, platform: "windows")));
        });

        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(0, calls);
        Assert.Equal(ItchArchiveUpdateReason.Unassigned, Checked().Reason);
        store.SetAssociation(settings, Entry(), new(2), false);
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(0, calls);
        Assert.Equal(ItchArchiveUpdateReason.GameOnly, Checked().Reason);
        store.SetAssociation(settings, Entry(), new(2, 17), false);
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(1, calls);
        Assert.Equal(ItchArchiveUpdateReason.ManualContent, Checked().Reason);
        store.SetVersion(settings, Entry(), "new label");
        Assert.Equal(ItchArchiveUpdateReason.ManualContent, Checked().Reason);
        store.SetAssociation(settings, Entry(), new(2, 18), false);
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, Checked().Status);
        store.SetAssociation(settings, Entry(), new(null), false);
        Assert.Equal(ItchArchiveUpdateReason.Unassigned, Checked().Reason);
        store.SetAssociation(settings, Entry(), new(2, 17), false);
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, Checked().Status);
        await provider.SignOutAsync(true);
        Assert.Empty(store.ReadUpdateChecks(settings, provider.ArchiveAccountContext));
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchFailure.SignedOut, Checked().Failure);
        Assert.Equal(1, calls);
        Assert.True(Entry().Available);
        Assert.Equal("new label", Entry().ManualVersion);
        Assert.True(File.Exists(path));

        ItchArchiveStore.Entry Entry() => Assert.Single(new ItchArchiveStore(root.RootPath).ListProduct(settings));
        ItchArchiveUpdate Checked() => Assert.Single(F24Statuses(store, settings, provider)).Value;
    }

    [Fact]
    public async Task F24_GroupedFreshRequestsVariantChangesAndCancellation()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "one", "one", 90, 5);
        await F24Publish(root, store, settings, target, "two", "two", 91, 4);
        await F24Publish(root, store, settings, target, "win", "win", 90, 5, platform: "windows");
        await F24Publish(root, store, settings, target, "other", "other", 100, 1, product: "3");
        var calls = new List<long>();
        using var cancel = new CancellationTokenSource();
        var stage = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (game, token) =>
        {
            calls.Add(game);
            if (stage == 2 && game == 2)
            {
                cancel.Cancel();
                token.ThrowIfCancellationRequested();
            }
            return Task.FromResult(stage == 1 ? JsonSerializer.SerializeToElement(new { uploads = new[] { F24Wharf(17, 10, 6) }, partial = true }) :
                F24Uploads(F24Wharf(17, 10, 6), F24Wharf(18, 30, 7)));
        });

        await store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
        Assert.Equal([2L], calls);
        var statuses = F24Statuses(store, settings, provider);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, statuses.Single(pair => pair.Key.Game == 2 && pair.Key.Platform == "linux").Value.Status);
        Assert.Equal(ItchArchiveUpdateReason.VariantChanged, statuses.Single(pair => pair.Key.Platform == "windows").Value.Reason);
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, statuses.Single(pair => pair.Key.Game == 3).Value.Status);
        stage = 1;
        await store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
        Assert.Equal(ItchFailure.Catalog, F24Statuses(store, settings, provider).Single(pair => pair.Key.Game == 2 && pair.Key.Platform == "linux").Value.Failure);
        stage = 2;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CheckUpdatesAsync(settings, provider, null, _ => { }, cancel.Token));
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, F24Statuses(store, settings, provider).Single(pair => pair.Key.Game == 2 && pair.Key.Platform == "linux").Value.Status);
        Assert.Equal(ItchArchiveUpdateStatus.UpdateAvailable, F24Statuses(store, settings, provider).Single(pair => pair.Key.Game == 3).Value.Status);
        Assert.Empty(store.ReadUpdateChecks(settings, new string('9', 64)));
        File.WriteAllText(root.GetPath("archive", ItchArchiveStore.UpdateFileName), "{broken");
        Assert.Empty(store.ReadUpdateChecks(settings, provider.ArchiveAccountContext));
        Assert.Equal(4, store.List(settings).Length);
    }

    [Theory]
    [InlineData(10, 6, (int)ItchArchiveUpdateStatus.Current)]
    [InlineData(50, 8, (int)ItchArchiveUpdateStatus.Unchecked)]
    public async Task F24_LateResponseReevaluatesTheActualPublishedContent(long publishedBuild, int number, int expected)
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, async (_, ct) =>
        {
            requested.SetResult();
            await release.Task.WaitAsync(ct);
            return F24Uploads(F24Wharf(17, 10, 6));
        });
        var check = store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try { await F24Publish(root, store, settings, target, "new", "new", publishedBuild, number); }
        finally { release.SetResult(); }
        await check;
        Assert.Equal((ItchArchiveUpdateStatus)expected, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
    }

    [Fact]
    public async Task F24_ClassicValidatorProbeDoesNotReadResponseBodyAndOldWharfBuildUsesExactLookup()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var wharf = await F24Publish(root, store, settings, target, "wharf", "wharf", 90, null);
        var path = new Uri("https://cdn.example/game.zip");
        var classicWork = Work(root, "classic");
        CreateZip(classicWork.Path, "classic");
        using (var input = ItchPackageFile.Open(classicWork, "package"))
        {
            var digest = await input.HashAsync(null, null, default);
            var classic = F24Plan(target, null, null) with { UploadId = 18 };
            var offer = classic.Archive!.Offer with { CatalogLength = digest.Length, UpdatedAt = F24Date };
            classic = classic with { Archive = classic.Archive with { Offer = offer } };
            var evidence = new ItchArchiveEvidence(offer, new(StoreInstallationReceipt.Hash(path.AbsoluteUri),
                StoreInstallationReceipt.Hash("\"old\""), digest.Length));
            await store.PublishAsync(Order(classic), input, digest with { ArchiveEvidence = evidence }, settings, default);
        }
        var entries = store.List(settings);
        var classicLength = entries.Single(entry => entry.Receipt.UploadId == 18).Receipt.Length;
        var httpCalls = new List<string>();
        using var http = new HttpClient(new F24Http(request =>
        {
            httpCalls.Add(request.RequestUri!.AbsolutePath);
            if (request.RequestUri.AbsolutePath.EndsWith("/builds/90"))
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new
                { build = new { id = 90, uploadId = 17, state = "completed", version = 5 } })) };
            Assert.Equal("bytes=0-0", request.Headers.Range?.ToString());
            if (request.RequestUri.Host == "api.itch.io")
                return new(HttpStatusCode.Redirect) { Headers = { Location = path } };
            Assert.Null(request.Headers.Authorization);
            var content = new F24Unreadable();
            content.Headers.ContentRange = new ContentRangeHeaderValue(0, 0, classicLength);
            return new(HttpStatusCode.PartialContent) { Content = content, Headers = { ETag = new EntityTagHeaderValue("\"new\"") } };
        }));
        var provider = F24Provider(root, http, (_, _) =>
            Task.FromResult(F24Uploads(F24Wharf(17, 10, 6), F24Classic(18, classicLength, channel: "linux"))));
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        var checks = F24Statuses(store, settings, provider);
        Assert.Equal(ItchArchiveUpdateReason.NewBuild, checks.Single(pair => pair.Key.Upload == 17).Value.Reason);
        Assert.Equal(ItchArchiveUpdateReason.ChangedValidator, checks.Single(pair => pair.Key.Upload == 18).Value.Reason);
        Assert.Equal(3, httpCalls.Count);
        Assert.Equal(90, wharf.Receipt.BuildId);
    }

    [Fact]
    public async Task F24_ClassicIdenticalPublicationConfirmsChangedCatalogSizeOnlyAfterTransfer()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var work = Work(root, "first");
        var path = CreateZip(work.Path, "same");
        var bytes = File.ReadAllBytes(path);
        var first = await Publish("first", bytes, bytes.LongLength);
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (_, _) =>
            Task.FromResult(F24Uploads(F24Classic(17, bytes.LongLength + 20, channel: "linux"))));
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateReason.ChangedSize, Assert.Single(F24Statuses(store, settings, provider)).Value.Reason);
        var reused = await Publish("second", bytes, bytes.LongLength + 20);
        Assert.Equal(first.Receipt, reused.Receipt);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateStatus.Current,
            Assert.Single(F24Statuses(new(root.RootPath), settings, provider)).Value.Status);

        async Task<ItchArchiveStore.Published> Publish(string name, byte[] payload, long catalogLength)
        {
            var directory = name == "first" ? work : Work(root, name);
            if (name != "first") File.WriteAllBytes(Path.Combine(directory.Path, "package"), payload);
            using var input = ItchPackageFile.Open(directory, "package");
            var digest = await input.HashAsync(null, null, default);
            var plan = Plan(target);
            plan = plan with { Archive = plan.Archive! with { Offer = plan.Archive.Offer with
                { CatalogLength = catalogLength, UpdatedAt = F24Date } } };
            return await store.PublishAsync(Order(plan), input, digest, settings, default);
        }
    }

    [Fact]
    public async Task F24_UploadReplacementIsOnlySuggestedAndIncompleteOrDeniedListsAreErrors()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var mode = 0;
        var calls = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (_, _) =>
        {
            calls++;
            return Task.FromResult(mode switch
            {
                0 => F24Uploads(F24Wharf(17, 90, 5), F24Wharf(18, 200, 30)),
                1 => F24Uploads(F24Wharf(18, 200, 30), F24Wharf(19, 201, 31)),
                2 => JsonSerializer.SerializeToElement(new { uploads = Array.Empty<object>(), stale = true }),
                _ => throw new ItchException(ItchFailure.Forbidden)
            });
        });
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Status().Status);
        mode = 1;
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateReason.UploadMissing, Status().Reason);
        Assert.Equal(2, Status().AlternativeUploads);
        Assert.Equal(17L, Assert.Single(store.List(settings)).Association.UploadId);
        mode = 2;
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchArchiveUpdateReason.UploadMissing, Status().Reason);
        Assert.Equal(ItchFailure.Offline, Status().Failure);
        mode = 3;
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(ItchFailure.Forbidden, Status().Failure);
        Assert.Equal(4, calls);

        ItchArchiveUpdate Status() => Assert.Single(F24Statuses(store, settings, provider)).Value;
    }

    [Fact]
    public async Task F24_RepeatedGlobalSignInOrRateLimitFailureStopsFurtherRequests()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        await F24Publish(root, store, settings, target, "second", "second", 90, 5, product: "3");
        var requests = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, (_, _) =>
        {
            requests++;
            throw new ItchException(ItchFailure.RateLimited);
        });
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(1, requests);
        Assert.All(F24Statuses(store, settings, provider).Values, update =>
        {
            Assert.Equal(ItchArchiveUpdateStatus.MetadataError, update.Status);
            Assert.Equal(ItchFailure.RateLimited, update.Failure);
        });
    }

    [Fact]
    public async Task F24_RetryAfterFromTransportStopsExplicitRetriesAndSurvivesProcessRestart()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var requests = 0;
        using var http = new HttpClient(new F24Http(_ => new(HttpStatusCode.TooManyRequests)
        { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(2)) } }));
        var failure = await Assert.ThrowsAsync<ItchException>(() => new ItchPackageTransfer(http, new("https://api.itch.io/"))
            .ReadBuildsAsync(17, 90, null, "fixture", default));
        Assert.Equal(ItchFailure.RateLimited, failure.Failure);
        Assert.True(failure.RetryAt > DateTimeOffset.UtcNow);
        var provider = F24Provider(root, http, (_, _) =>
        {
            requests++;
            throw failure;
        });
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        Assert.Equal(1, requests);
        var reopened = F24Provider(root, http, (_, _) => throw new InvalidOperationException("Retry-After was ignored."), signedIn: false);
        await new ItchArchiveStore(root.RootPath).CheckUpdatesAsync(settings, reopened, null, _ => { }, default);
        Assert.Equal(failure.RetryAt, Assert.Single(F24Statuses(store, settings, reopened)).Value.RetryAt);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task F24_DelayedCheckCannotWriteToAReplacementArchiveVolume()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, async (_, ct) =>
        {
            requested.SetResult();
            await release.Task.WaitAsync(ct);
            return F24Uploads(F24Wharf(17, 10, 6));
        });
        var check = store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var archive = root.GetPath("archive");
        var former = root.GetPath("formerly-connected");
        Directory.Move(archive, former);
        try
        {
            Directory.CreateDirectory(archive);
            foreach (var file in Directory.EnumerateFiles(former))
                File.Copy(file, Path.Combine(archive, Path.GetFileName(file)));
            release.SetResult();
            Assert.Equal(ItchFailure.ArchiveChanged, (await Assert.ThrowsAsync<ItchException>(() => check)).Failure);
            Assert.False(File.Exists(Path.Combine(archive, ItchArchiveStore.UpdateFileName)));
            Assert.False(File.Exists(Path.Combine(former, ItchArchiveStore.UpdateFileName)));
        }
        finally
        {
            Directory.Delete(archive, true);
            Directory.Move(former, archive);
        }
        Assert.True(Assert.Single(store.List(settings)).Available);
    }

    [Fact]
    public async Task F24_ManualAssociationRevisionRetiresDelayedChecksEvenAfterReturningToSameUpload()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var path = CreateZip(root.CreateDirectory("archive/local"), "manual", "StrikeAlert-windows.zip");
        var plan = ImportPlan(root, target, path);
        await ImportAsync(store, root, Order(plan) with { Platform = "windows" }, settings);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, async (_, ct) =>
        {
            requested.SetResult();
            await release.Task.WaitAsync(ct);
            return F24Uploads(F24Classic(17, 100, "windows"));
        });
        var check = store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            var original = Assert.Single(store.List(settings)).Association;
            store.SetAssociation(settings, Assert.Single(store.List(settings)), new(2, 18), false);
            store.SetAssociation(settings, Assert.Single(store.List(settings)), original, false);
            Assert.NotEqual(original.Revision, Assert.Single(store.List(settings)).Association.Revision);
        }
        finally { release.SetResult(); }
        await check;
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
        Assert.True(Assert.Single(store.List(settings)).Available);
    }

    [Fact]
    public async Task F24_AccountRetirementWhileARequestIsPendingInvalidatesItsResults()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, async (_, ct) =>
        {
            requested.SetResult();
            await release.Task.WaitAsync(ct);
            return F24Uploads(F24Wharf(17, 10, 6));
        });
        var check = store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var logout = provider.SignOutAsync(true);
        release.SetResult();
        await check;
        await logout;
        Assert.Null(provider.ArchiveAccountContext);
        Assert.Empty(store.ReadUpdateChecks(settings, provider.ArchiveAccountContext));
        Assert.Equal(ItchArchiveUpdateStatus.Unchecked, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
        Assert.True(Assert.Single(store.List(settings)).Available);
    }

    [Fact]
    public async Task F24_ConcurrentExplicitChecksCannotReplaceTheLaterOfferWithAnEarlierResult()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        await F24Publish(root, store, settings, target, "first", "first", 90, 5);
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var http = new HttpClient(new F24Http(_ => throw new InvalidOperationException()));
        var provider = F24Provider(root, http, async (_, ct) =>
        {
            if (++calls == 1)
            {
                requested.SetResult();
                await release.Task.WaitAsync(ct);
                return F24Uploads(F24Wharf(17, 10, 6));
            }
            return F24Uploads(F24Wharf(17, 90, 5));
        });
        var earlier = store.CheckUpdatesAsync(settings, provider, null, _ => { }, default);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var later = store.CheckUpdatesAsync(settings, provider, "2", _ => { }, default);
        release.SetResult();
        await Task.WhenAll(earlier, later);
        Assert.Equal(2, calls);
        Assert.Equal(ItchArchiveUpdateStatus.Current, Assert.Single(F24Statuses(store, settings, provider)).Value.Status);
    }

    [Fact]
    public async Task F24_KnownDistinctArchitecturesDoNotReuseOneGenerationEvenWithIdenticalBytes()
    {
        using var root = new TemporaryDirectory();
        var (store, settings, target) = Configure(root);
        var work = Work(root, "first");
        var source = CreateZip(work.Path, "same");
        var bytes = File.ReadAllBytes(source);
        var first = await Publish(work, "386");
        var other = Work(root, "other");
        File.WriteAllBytes(Path.Combine(other.Path, "package"), bytes);
        var second = await Publish(other, "amd64");
        Assert.NotEqual(first.Receipt.Generation, second.Receipt.Generation);
        Assert.Equal(first.Receipt.Sha256, second.Receipt.Sha256);
        Assert.Equal(2, store.List(settings).Length);

        async Task<ItchArchiveStore.Published> Publish(StoreDirectoryDeletionHelper.DirectoryIdentity directory, string architecture)
        {
            using var input = ItchPackageFile.Open(directory, "package");
            var plan = Plan(target);
            plan = plan with { Archive = plan.Archive! with { Offer = plan.Archive.Offer with { LinuxArchitecture = architecture } } };
            return await store.PublishAsync(Order(plan), input, await input.HashAsync(null, null, default), settings, default);
        }
    }

    private static ItchArchiveStore.Entry F24Entry(long? build = null, long? number = null)
    {
        var receipt = new ItchArchiveReceipt(Guid.NewGuid(), 2, "Dwarf Fortress", 17, build, "linux", "package.zip",
            ItchArchiveFormat.Zip, 100, new string('A', 64), build == null ? ItchArchiveOrigin.Classic : ItchArchiveOrigin.Wharf,
            new(new("game.zip", null, "linux", "label", F24Date, 100, number), null), F24Date);
        return new(new("archive", Guid.NewGuid(), 1, "D0000000000000000:0000000000000001"), receipt, true);
    }

    internal static Dictionary<ItchArchiveVariant, ItchArchiveUpdate> F24Statuses(ItchArchiveStore store, DownloadSettings settings, ItchProvider provider)
    {
        var checks = store.ReadUpdateChecks(settings, provider.ArchiveAccountContext);
        return store.List(settings).GroupBy(ItchArchiveVariant.From).ToDictionary(group => group.Key, group =>
            ItchArchiveUpdate.Evaluate(group.Key, group.ToArray(), checks.GetValueOrDefault(group.Key)));
    }

    private static ItchDownloadPlan F24Plan(ItchArchiveTarget target, long? build, long? number)
    {
        var plan = Plan(target, build);
        return plan with { Archive = plan.Archive! with { Offer = plan.Archive.Offer with { BuildNumber = number } } };
    }

    internal static async Task<ItchArchiveStore.Published> F24Publish(TemporaryDirectory root, ItchArchiveStore store,
        DownloadSettings settings, ItchArchiveTarget target, string workName, string payload, long? build, long? number,
        byte[]? bytes = null, string platform = "linux", string product = "2", long upload = 17)
    {
        var work = Work(root, workName);
        if (bytes == null) CreateZip(work.Path, payload);
        else File.WriteAllBytes(Path.Combine(work.Path, "package"), bytes);
        using var input = ItchPackageFile.Open(work, "package");
        return await store.PublishAsync(Order(F24Plan(target, build, number) with { UploadId = upload }) with { Platform = platform, StoreGameId = product },
            input, await input.HashAsync(null, null, default), settings, default);
    }

    internal static JsonElement F24Wharf(long upload, long build, long number, string platform = "linux", string channel = "linux") =>
        JsonSerializer.SerializeToElement(new { id = upload, storage = "build", filename = "game.zip", channelName = channel,
            platforms = new Dictionary<string, string> { [platform] = "amd64" }, build = new { id = build, uploadId = upload, state = "completed", version = number, userVersion = "1.3" } });

    internal static JsonElement F24Classic(long upload, long size, string platform = "linux", string? channel = null) =>
        JsonSerializer.SerializeToElement(new { id = upload, storage = "hosted", filename = "game.zip", size, channelName = channel,
            updatedAt = F24Date, platforms = new Dictionary<string, string> { [platform] = "amd64" } });

    internal static JsonElement F24Uploads(params JsonElement[] uploads) => JsonSerializer.SerializeToElement(new { uploads });

    internal static ItchProvider F24Provider(TemporaryDirectory root, HttpClient http,
        Func<long, CancellationToken, Task<JsonElement>> uploads, bool online = true, bool signedIn = true, Action<ItchRpcMethod>? record = null)
    {
        var state = new ItchHostState(root.GetPath("host"), root.RootPath + "-portable");
        if (signedIn)
            using (var workspace = state.Open())
            {
                workspace.PrepareSession();
                ItchDownloadCredentialTests.CreateProfile(workspace.Database);
            }
        return new(state, new ItchOAuth(http, (_, _) => throw new InvalidOperationException()), (_, _) =>
            Task.FromResult<IItchButler>(new FakeButler(async (method, parameters, ct) =>
            {
                record?.Invoke(method);
                return method switch
                {
                ItchRpcMethod.Profiles => JsonSerializer.SerializeToElement(new { profiles = new[] { new { id = 42, lastConnected = "saved" } } }),
                ItchRpcMethod.UseSavedLogin => JsonSerializer.SerializeToElement(new { profile = new { id = 42, lastConnected = online ? "new" : "saved" } }),
                ItchRpcMethod.Uploads => await uploads(parameters.GetProperty("gameId").GetInt64(), ct),
                ItchRpcMethod.Ownership => JsonSerializer.SerializeToElement(new { downloadKeyId = 303 }),
                ItchRpcMethod.Game => JsonSerializer.SerializeToElement(new { game = new { id = parameters.GetProperty("gameId").GetInt64(), type = "default" } }),
                _ => throw new InvalidOperationException("Unexpected provider request.")
                };
            })), new ItchPackageTransfer(http, new("https://api.itch.io/")));
    }

    internal sealed class F24Http(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class F24Unreadable : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("Archive update check attempted to read package bytes.");
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
    }
}
