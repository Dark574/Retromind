using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveF12Tests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeNamedBinaryChecksumDocumentsMatchCompleteV6ReceiptsWithoutOpeningInstallers(bool multipart)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        var assignment = new GogArchiveAssignment("123", "Synthetic game", "Game");
        var platform = multipart ? GogInstallPlatform.Windows : GogInstallPlatform.Linux;
        (string Name, long Catalog, long Exact)[] files = multipart
            ? [("setup.exe", 1_048_576, 1_014_992), ("setup-1.bin", 4_294_967_296, 4_295_712_737), ("setup-2.bin", 6_204_424_192, 6_205_000_000)]
            : [("setup_large.sh", 18_083_741_696, 18_084_487_137)];
        var md5 = Convert.ToHexString(MD5.HashData("synthetic"u8));
        var sha = Convert.ToHexString(SHA256.HashData("synthetic"u8));
        var folder = root.CreateDirectory("archive", "Game");
        foreach (var file in files)
        {
            // Logical sizes only. No installer content is generated or hashed.
            using var stream = File.Create(Path.Combine(folder, file.Name));
            stream.SetLength(file.Exact);
        }
        api.AddProduct("123", "Synthetic game", [], api.Group(multipart ? "windows" : "linux", "en", "group", "1",
            files.Select(file => api.Part(file.Name, "synthetic", catalogSize: file.Catalog, checksumSize: file.Exact)).ToArray()));
        var setup = await Prepare(root, api, assignment);
        using (var directory = new LinuxFileSystemHelper.DirectoryHandle(folder, LinuxFileSystemHelper.ReadEntryIdentity(folder)!.Value))
        {
            var variant = new GogArchiveVariant(platform, "en", "group", "1",
                files.Select(file => new GogArchiveFileMetadata(null, file.Name, file.Exact, md5)).ToArray());
            var receipt = GogArchivePackageReceipt.Create(setup.Snapshot.ArchiveId!, assignment, "Game",
                new(new("123", "Synthetic game", null), variant, GogArchiveEvidence.Current,
                    files.Select(file => new GogArchivePartResult(file.Name, GogArchivePartStatus.Verified, sha, directory.ObserveFile(file.Name))).ToArray()))
                with { SourceIdentity = directory.Identity, Origin = GogArchiveReceiptOrigin.Adopted };
            File.WriteAllText(Path.Combine(folder, receipt.FileName), JsonSerializer.Serialize(receipt,
                new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull }));
        }
        for (var index = 0; index < files.Length; index++)
        {
            var file = files[index];
            var checksumPath = "/checksums/" + file.Name + ".xml";
            var xml = ChecksumDocument(file.Name, file.Exact, md5, multipart ? null : 183_256);
            if (!multipart) Assert.Equal(183_256, Encoding.UTF8.GetByteCount(xml));
            api.Responses["/downlink/" + (index + 1)] = () => Downlink(file.Name, checksumPath);
            api.Responses[checksumPath] = () => Response(xml, "binary/octet-stream");
        }
        using var monitor = new GogArchiveManifestTests.OpenMonitor(files.Select(file => Path.Combine(folder, file.Name)));
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var result = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        var row = Assert.Single(result.Variants);
        Assert.Equal(GogArchiveUpdateStatus.Current, row.Status);
        Assert.Null(row.Problem);
        Assert.Equal(files.Select(file => file.Exact).Order(), row.ObservedOffer!.Files.Select(file => file.Size).Order());
        Assert.Equal(files.Length, result.Metrics.ChecksumRequests);
        Assert.DoesNotContain(api.RequestPaths, path => path.StartsWith("/files/", StringComparison.Ordinal));
        Assert.False(monitor.HasActivity());
    }

    [Theory]
    [InlineData("empty", GogArchiveCheckIssue.ChecksumDocumentEmpty, GogArchiveCheckField.Document, 200)]
    [InlineData("malformed", GogArchiveCheckIssue.ChecksumDocumentInvalid, GogArchiveCheckField.Document, 200)]
    [InlineData("wrong-root", GogArchiveCheckIssue.ChecksumDocumentInvalid, GogArchiveCheckField.Root, 200)]
    [InlineData("unavailable", GogArchiveCheckIssue.ChecksumUnavailable, GogArchiveCheckField.Available, 200)]
    [InlineData("missing-size", GogArchiveCheckIssue.ChecksumSizeMissing, GogArchiveCheckField.TotalSize, 200)]
    [InlineData("negative-size", GogArchiveCheckIssue.ChecksumSizeInvalid, GogArchiveCheckField.TotalSize, 200)]
    [InlineData("overflow-size", GogArchiveCheckIssue.ChecksumSizeInvalid, GogArchiveCheckField.TotalSize, 200)]
    [InlineData("missing-digest", GogArchiveCheckIssue.ChecksumDigestMissing, GogArchiveCheckField.Md5, 200)]
    [InlineData("invalid-digest", GogArchiveCheckIssue.ChecksumDigestInvalid, GogArchiveCheckField.Md5, 200)]
    [InlineData("unsupported-format", GogArchiveCheckIssue.ChecksumFormatUnsupported, GogArchiveCheckField.ContentType, 200)]
    [InlineData("oversize", GogArchiveCheckIssue.ChecksumMetadataTooLarge, GogArchiveCheckField.ContentLength, 200)]
    [InlineData("truncated", GogArchiveCheckIssue.ChecksumMetadataIncomplete, GogArchiveCheckField.ContentLength, 200)]
    [InlineData("conflicting-size", GogArchiveCheckIssue.ConflictingEvidence, GogArchiveCheckField.TotalSize, null)]
    [InlineData("missing-link", GogArchiveCheckIssue.MissingChecksumLink, GogArchiveCheckField.ChecksumLink, null)]
    [InlineData("same-link", GogArchiveCheckIssue.ChecksumLinkInvalid, GogArchiveCheckField.ChecksumLink, null)]
    [InlineData("http", GogArchiveCheckIssue.HttpError, null, 503)]
    [InlineData("timeout", GogArchiveCheckIssue.Timeout, null, null)]
    public async Task ChecksumFailuresPersistSpecificDiagnosticsPreserveSuccessAndClearOnRetry(string scenario,
        object issue, object? field, int? status)
    {
        using var root = new TemporaryDirectory();
        var checks = new GogArchiveCheckStore(root.RootPath);
        using var api = new Api(["123"], ["123"], checkStore: checks);
        api.AddProduct("123", "Game", [], api.Group("linux", "en", "group", "1", api.Part("setup.sh", "game")));
        var file = root.CreateFile("archive/Game/setup.sh", "game");
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        Saved(await Adopt(api, setup));
        var store = new GogArchiveManifestStore(checks: checks);
        var overview = await store.LoadOverviewAsync(setup.Settings);
        var target = GogArchiveTarget.Capture(setup.Settings);
        using var monitor = new GogArchiveManifestTests.OpenMonitor([file]);
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single((await Compare()).Variants).Status);
        var saved = Assert.Single(checks.ReadOffers(target, new HashSet<string> { "123" }));
        var md5 = Convert.ToHexString(MD5.HashData("game"u8));
        var valid = $"<file total_size=\"4\" md5=\"{md5}\"/>";
        const string path = "/checksum/1";
        switch (scenario)
        {
            case "empty": api.Responses[path] = () => Response(""); break;
            case "malformed": api.Responses[path] = () => Response("<file>"); break;
            case "wrong-root": api.Responses[path] = () => Response("<checksum/>"); break;
            case "unavailable": api.Responses[path] = () => Response("<file available=\"false\"/>"); break;
            case "missing-size": api.Responses[path] = () => Response($"<file md5=\"{md5}\"/>"); break;
            case "negative-size": api.Responses[path] = () => Response($"<file total_size=\"-1\" md5=\"{md5}\"/>"); break;
            case "overflow-size": api.Responses[path] = () => Response($"<file total_size=\"9223372036854775808\" md5=\"{md5}\"/>"); break;
            case "missing-digest": api.Responses[path] = () => Response("<file total_size=\"4\"/>"); break;
            case "invalid-digest": api.Responses[path] = () => Response("<file total_size=\"4\" md5=\"invalid\"/>"); break;
            case "unsupported-format": api.Responses[path] = () => Response(valid, "application/octet-stream"); break;
            case "oversize": api.Responses[path] = () => Response(valid, length: GogInstallService.MaxChecksumMetadataBytes + 1); break;
            case "truncated": api.Responses[path] = () => Response(valid, length: valid.Length + 10); break;
            case "conflicting-size": api.Responses[path] = () => Response($"<file total_size=\"5\" md5=\"{md5}\"/>"); break;
            case "missing-link": api.Responses["/downlink/1"] = () => Downlink("setup.sh", null); break;
            case "same-link": api.Responses["/downlink/1"] = () => Downlink("setup.sh", "/files/setup.sh"); break;
            case "http": api.Failures[path] = HttpStatusCode.ServiceUnavailable; break;
            case "timeout": api.BeforeRequest = (p, _) => p == path ? Task.FromException(new TaskCanceledException("synthetic")) : Task.CompletedTask; break;
        }
        var failed = Assert.Single((await Compare()).Variants);
        Assert.Equal(GogArchiveUpdateStatus.Unverifiable, failed.Status);
        Assert.Null(failed.Plan);
        var problem = Assert.IsType<GogArchiveCheckProblem>(failed.Problem);
        Assert.Equal((GogArchiveCheckIssue)issue, problem.Issue);
        Assert.Equal((GogArchiveCheckField?)field, problem.Field);
        Assert.Equal(GogArchiveApiEndpoint.Checksum, problem.Endpoint);
        Assert.Equal(status, problem.HttpStatus);
        if (scenario == "conflicting-size")
        {
            Assert.False(problem.IsFailure);
            Assert.Equal(4, problem.ExpectedBytes);
            Assert.Equal(5, problem.ObservedBytes);
        }
        if (scenario == "oversize")
        {
            Assert.Equal(GogInstallService.MaxChecksumMetadataBytes, problem.ExpectedBytes);
            Assert.Equal(GogInstallService.MaxChecksumMetadataBytes + 1, problem.ObservedBytes);
        }
        var restored = Assert.Single(new GogArchiveCheckStore(root.RootPath).ReadOffers(target, new HashSet<string> { "123" }));
        Assert.Equal(problem, restored.Problem);
        Assert.Equal(saved.SucceededAt, restored.SucceededAt);
        using var model = new GogArchiveInventoryViewModel(api.Inventory, () => setup.Settings,
            () => Task.FromResult<string?>(null), _ => Task.FromResult(false), store);
        await model.LoadAssignments.ExecuteAsync(null);
        var displayed = Assert.Single(Assert.Single(model.OverviewProducts).Variants);
        Assert.Equal(GogArchiveUpdateStatus.Current, displayed.Status);
        Assert.Equal(problem.IsFailure, displayed.HasProviderError);
        Assert.Contains(problem.Issue.ToString(), displayed.TechnicalOffer);
        if (problem.Field is { } actualField) Assert.Contains(GogArchiveStrings.CheckField(actualField), displayed.TechnicalOffer);
        if (status.HasValue) Assert.Contains("HTTP " + status.Value, displayed.TechnicalOffer);

        api.BeforeRequest = null;
        api.Responses.Clear();
        api.Failures.Clear();
        Assert.Equal(GogArchiveUpdateStatus.Current, Assert.Single((await Compare()).Variants).Status);
        await model.RefreshArchiveOffersAsync(new HashSet<string> { "123" });
        Assert.False(Assert.Single(Assert.Single(model.OverviewProducts).Variants).HasProviderError);
        Assert.Null(Assert.Single(checks.ReadOffers(target, new HashSet<string> { "123" })).Problem);
        Assert.False(monitor.HasActivity());

        Task<GogArchiveComparison> Compare() => api.Inventory.CompareArchiveAsync(store, setup.Settings, overview,
            productCompared: _ => Task.CompletedTask);
    }

    [Fact]
    public async Task ReusedChecksumDocumentRetainsItsSpecificFailureWithoutAnotherRequest()
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["123"], ["123"]);
        root.CreateDirectory("archive/Game");
        api.AddProduct("123", "Game", [],
            api.Group("linux", "en", "one", "1", api.Part("setup.sh", "fixture")),
            api.Group("linux", "de", "two", "1", api.Part("setup.sh", "fixture")));
        var setup = await Prepare(root, api, new GogArchiveAssignment("123", "Game", "Game"));
        const string checksum = "/checksums/setup.sh.xml";
        api.Responses["/downlink/1"] = () => Downlink("setup.sh", checksum);
        api.Responses["/downlink/2"] = () => Downlink("setup.sh", checksum);
        api.Responses[checksum] = () => Response("<file total_size=\"invalid\"/>");
        var overview = await setup.Store.LoadOverviewAsync(setup.Settings);
        var result = await api.Inventory.CompareArchiveAsync(setup.Store, setup.Settings, overview);
        Assert.Equal(2, result.Variants.Count);
        Assert.Equal(1, result.Metrics.ChecksumRequests);
        Assert.All(result.Variants, variant =>
        {
            Assert.Equal(GogArchiveCheckIssue.ChecksumSizeInvalid, variant.Problem?.Issue);
            Assert.Equal(GogArchiveCheckField.TotalSize, variant.Problem?.Field);
            Assert.Equal(200, variant.Problem?.HttpStatus);
        });
    }

    internal static string ChecksumDocument(string name, long size, string md5, int? documentBytes = null)
    {
        const long chunkSize = 10 * 1024 * 1024;
        var count = (size + chunkSize - 1) / chunkSize;
        var xml = new StringBuilder(FormattableString.Invariant($"<file name=\"{name}\" md5=\"{md5}\" total_size=\"{size}\" chunks=\"{count}\">"));
        for (long index = 0; index < count; index++)
            xml.Append(FormattableString.Invariant($"<chunk id=\"{index}\" from=\"{index * chunkSize}\" to=\"{Math.Min(size, (index + 1) * chunkSize) - 1}\" method=\"md5\">{md5}</chunk>"));
        xml.Append("</file>");
        if (documentBytes is { } length)
            xml.Append(' ', length - xml.Length);
        return xml.ToString();
    }

    internal static HttpResponseMessage Response(string xml, string mediaType = "application/xml", long? length = null)
    {
        var content = new StringContent(xml, Encoding.UTF8, mediaType);
        if (length.HasValue) content.Headers.ContentLength = length;
        return new(HttpStatusCode.OK) { Content = content };
    }

    internal static HttpResponseMessage Downlink(string name, string? checksumPath) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            downlink = "https://cdn.example.invalid/files/" + name,
            checksum = checksumPath == null ? null : "https://cdn.example.invalid" + checksumPath
        }), Encoding.UTF8, "application/json")
    };
}
