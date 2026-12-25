using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Retromind.Services.Stores.Itch;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchUploadTests
{
    [Fact]
    public void LiveTownUncoveredUploadsUseNamesAndExplainExternalDownloads()
    {
        // Sanitized Fetch.GameUploads from pinned Butler 15.32.0 for the reported title.
        using var snapshot = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestData", "ItchATownUncoveredUploads.json")));
        Assert.Equal(112210, snapshot.RootElement.GetProperty("gameId").GetInt64());
        var uploads = ItchJson.Items(snapshot.RootElement, "uploads").Select(ItchUpload.Parse).ToArray();
        Assert.Equal(3, uploads.Length);
        Assert.All(uploads, upload =>
        {
            Assert.Equal(ItchUploadStatus.External, upload.Status);
            Assert.Equal("mega.nz", upload.Host);
            Assert.Null(upload.BuildId);
            Assert.False(upload.CanTransfer);
            Assert.False(upload.CanProbeExternal);
        });

        var choices = DesktopItchWorkflow.UploadChoices(new(42, Guid.NewGuid(), false, uploads,
            new Uri("https://example.itch.io/game"))).ToArray();
        Assert.Equal(4, choices.Length);
        Assert.All(choices, choice =>
        {
            Assert.True(choice.Available);
            Assert.Contains("OFFICIAL DEMO", choice.Label);
            Assert.Contains("mega.nz", choice.Label);
            Assert.DoesNotContain(choice.Value.Upload.Filename, choice.Label);
        });
        var pc = choices.Where(choice => choice.Value.Upload.Id == 10091846).ToArray();
        Assert.Equal(["linux", "windows"], pc.Select(choice => choice.Value.Platform));
        Assert.All(pc, choice => Assert.True(choice.Value.Upload.CanUseLocalPackage));
        Assert.All(choices.Except(pc), choice => Assert.False(choice.Value.Upload.CanUseLocalPackage));
        Assert.Contains("Linux", pc[0].Label);
        Assert.Contains("Windows", pc[1].Label);
        Assert.Contains("macOS", Assert.Single(choices, x => x.Value.Upload.Id == 10091853).Label);
    }

    [Fact]
    public void HostedAndWharfUploadsHaveDistinctIdentityAndDisplayFallback()
    {
        var classic = Parse("""
            {"id":20,"storage":"hosted","type":"default","filename":"game.zip","size":120,"platforms":{"linux":"all"}}
            """);
        Assert.True(classic.Supported);
        Assert.True(classic.CanUseLocalPackage);
        Assert.Null(classic.BuildId);
        Assert.Equal("game.zip", classic.Label);

        var wharf = Parse("""
            {"id":21,"storage":"build","type":"default","filename":"opaque","channelName":"windows-beta",
             "platforms":{"windows":"all"},"buildId":46,
             "build":{"id":46,"uploadId":21,"state":"completed","userVersion":"1.0-beta",
                      "files":[{"type":"patch","size":7},{"type":"archive","subType":"default","state":"uploaded","size":310}]}}
            """);
        Assert.True(wharf.Supported);
        Assert.Equal(46, wharf.BuildId);
        Assert.Equal("1.0-beta", wharf.Version);
        Assert.Equal("windows-beta", wharf.Label);
        Assert.Equal(310, wharf.Size);
    }

    [Theory]
    [InlineData("game.tar.bz2")]
    [InlineData("game.TBZ2")]
    [InlineData("game.tar.xz")]
    [InlineData("game.TXZ")]
    [InlineData("game.tar")]
    [InlineData("game.7z")]
    [InlineData("game.RAR")]
    public void HostedArchiveSuffixesAreSelectable(string filename)
    {
        var upload = Parse($$"""
            {"id":201,"storage":"hosted","type":"default","filename":"{{filename}}","platforms":{"linux":"all"} }
            """);
        Assert.True(upload.Supported);
    }

    [Fact]
    public void PackageChoicesPreferSupportedNativePackagesAndSortVersionsNumerically()
    {
        // Filenames from Dwarf Fortress's public itch.io catalog, with additional sorting cases.
        var uploads = new[]
        {
            Parse(""" {"id":1,"storage":"hosted","filename":"dwarf_fortress_50_09.zip","platforms":{"windows":true}} """),
            Parse(""" {"id":2,"storage":"hosted","filename":"dwarf_fortress_53_09_linux.tar.bz2","platforms":{"linux":true}} """),
            Parse(""" {"id":3,"storage":"hosted","filename":"dwarf_fortress_53_17_linux(1).tar.bz2","platforms":{"linux":true,"windows":true}} """),
            Parse(""" {"id":4,"storage":"hosted","filename":"dwarf_fortress_53_17_windows.zip","platforms":{"windows":true}} """),
            Parse(""" {"id":5,"storage":"hosted","filename":"dwarf_fortress_53_10_linux.tar.bz2","platforms":{"linux":true}} """),
            Parse(""" {"id":6,"storage":"external","filename":"dwarf_fortress_53_18_linux.tar.bz2","platforms":{"linux":true}} """),
            Parse(""" {"id":7,"storage":"build","build":{"id":47,"userVersion":"53.17-beta"},"platforms":{"linux":true}} """),
            Parse(""" {"id":8,"storage":"hosted","filename":"unknown.zip","createdAt":"2026-02-01T12:00:00Z","platforms":{"linux":true}} """),
            Parse(""" {"id":9,"storage":"hosted","filename":"older.zip","createdAt":"2025-02-01T12:00:00Z","platforms":{"linux":true}} """)
        };
        var choices = DesktopItchWorkflow.UploadChoices(new(42, Guid.NewGuid(), false, uploads, null)).ToArray();
        Assert.Equal([3L, 7L, 5L, 2L, 8L, 9L, 3L, 4L, 1L, 6L], choices.Select(choice => choice.Value.Upload.Id));
        Assert.All(choices.Take(6), choice => Assert.Equal("linux", choice.Value.Platform));
        Assert.All(choices.Skip(6).Take(3), choice => Assert.Equal("windows", choice.Value.Platform));
        Assert.True(choices[^1].Available);
        Assert.True(choices[^1].Value.Upload.CanProbeExternal);
        Assert.Equal(ItchUploadStatus.External, choices[^1].Value.Upload.Status);
    }

    [Theory]
    [InlineData("build", """ "build":{"state":"completed"} """, "MissingBuild")]
    [InlineData("build", """ "buildId":46,"build":{"id":47} """, "InconsistentBuild")]
    [InlineData("build", """ "buildId":46,"build":{"id":46,"uploadId":22} """, "InconsistentBuild")]
    [InlineData("build", """ "buildId":46,"build":{"id":46,"state":"processing"} """, "BuildUnavailable")]
    [InlineData("build", """ "buildId":46,"build":{"id":46,"files":[{"type":"patch"}]} """, "BuildUnavailable")]
    [InlineData("hosted", """ "buildId":46 """, "InconsistentBuild")]
    [InlineData("hosted", """ "preorder":true """, "Preorder")]
    [InlineData("hosted", """ "demo":true """, "Demo")]
    [InlineData("build", """ "demo":true,"buildId":46,"build":{"id":46} """, "Demo")]
    [InlineData("external", """ "demo":true """, "Demo")]
    [InlineData("mirror", """ "displayName":"Awesome ZIP" """, "UnknownStorage")]
    [InlineData("external", """ "preorder":true """, "Preorder")]
    public void UnusableMetadataHasSpecificReasons(string storage, string extraFields, string status)
    {
        var upload = Parse($$"""
            {"id":21,"storage":"{{storage}}","type":"default","filename":"game.zip","platforms":{"linux":"all"},{{extraFields}}}
            """);
        Assert.Equal(status, upload.Status.ToString());
        Assert.False(upload.CanTransfer);
        Assert.False(upload.CanProbeExternal);
    }

    [Theory]
    [InlineData("zip", true, true)]
    [InlineData("tar", true, true)]
    [InlineData("gzip", false, false)]
    [InlineData("executable", true, false)]
    public async Task HostedOpaqueFilesRequireSupportedContent(string format, bool partial, bool supported)
    {
        var upload = Parse("""
            {"id":201,"storage":"hosted","type":"default","filename":"opaque","displayName":"Linux edition",
             "platforms":{"linux":"all"}}
            """);
        Assert.False(upload.Supported);
        Assert.Equal(ItchUploadStatus.ProbeRequired, upload.Status);
        var bytes = MakeContent(format);
        var inspected = new CountingStream(bytes);
        var total = bytes.Length + 100L;
        var requests = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            requests++;
            Assert.Equal("bytes=0-16383", request.Headers.Range?.ToString());
            if (request.RequestUri!.Host == "api.itch.io")
            {
                Assert.Equal(new AuthenticationHeaderValue("Bearer", "fixture-key"), request.Headers.Authorization);
                Assert.Equal("/uploads/201/download", request.RequestUri.AbsolutePath);
                Assert.Equal("?download_key_id=300", request.RequestUri.Query);
                return new HttpResponseMessage(HttpStatusCode.Redirect)
                    { Headers = { Location = new Uri("https://cdn.itch.zone/download") } };
            }

            Assert.Null(request.Headers.Authorization);
            var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
                { Content = new StreamContent(inspected) };
            response.Content.Headers.ContentLength = partial ? bytes.Length : total;
            if (partial)
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, bytes.Length - 1, total);
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment")
                { FileNameStar = format == "tar" ? "verified.tar.gz" : "claimed.zip" };
            return response;
        }));
        var result = await new ItchPackageTransfer(http, new Uri("https://api.itch.io/"))
            .ProbeHostedArchiveAsync(upload, 300, "fixture-key", CancellationToken.None);
        Assert.Equal(2, requests);
        Assert.Equal(supported, result.Supported);
        Assert.Equal(supported ? ItchUploadStatus.Ready : ItchUploadStatus.UnsupportedFormat, result.Status);
        Assert.Equal(total, result.Size);
        Assert.Equal("Linux edition", result.Label);
        Assert.True(inspected.BytesRead <= (format is "zip" or "executable" ? 8 : 16 * 1024));
    }

    private static ItchUpload Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return ItchUpload.Parse(document.RootElement);
    }

    private static byte[] MakeContent(string format)
    {
        if (format is "zip" or "executable")
        {
            var bytes = new byte[12000];
            (format == "zip" ? "PK\x03\x04"u8 : "MZ\x00\x00"u8).CopyTo(bytes);
            return bytes;
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
        {
            if (format == "tar")
            {
                using var tar = new TarWriter(gzip, leaveOpen: true);
                using var data = new MemoryStream(Encoding.UTF8.GetBytes("#!/bin/sh"));
                tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "start.sh") { DataStream = data });
            }
            else
                gzip.Write("This is not a TAR archive."u8);
        }
        return output.ToArray();
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class CountingStream(byte[] content) : MemoryStream(content, writable: false)
    {
        internal long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }
}
