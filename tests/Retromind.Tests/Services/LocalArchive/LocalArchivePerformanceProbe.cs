using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services.LocalArchive;

public sealed partial class LocalArchiveStoreTests
{
    internal static async Task<int> MeasureAsync(string mode)
    {
        using var root = new TemporaryDirectory();
        var store = Existing(root);
        await AddAsync(store, Native(root, "Archive/initial.sh"));
        if (mode == "hash")
        {
            await MeasureHashAsync(root, store);
            return 0;
        }

        var count = int.Parse(mode, System.Globalization.CultureInfo.InvariantCulture);
        var original = (await store.BrowseAsync())!;
        var manifest = BuildSnapshot(original.Archive, count);
        var manifestPath = ManifestPath(store);
        await using (var stream = File.Create(manifestPath))
            await JsonSerializer.SerializeAsync(stream, manifest, LocalArchiveManifest.Json);
        var bytes = new FileInfo(manifestPath).Length;

        // Measure the actual reader and validation with synthetic metadata for the larger catalogue.
        var samples = new List<double>();
        var memoryBefore = GC.GetTotalMemory(forceFullCollection: true);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        var snapshot = (await store.BrowseAsync())!;
        clock.Stop();
        samples.Add(clock.Elapsed.TotalMilliseconds);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore;
        var retained = GC.GetTotalMemory(forceFullCollection: true) - memoryBefore;
        for (var index = 0; index < 4; index++)
        {
            clock.Restart();
            Assert.Equal(count, (await store.BrowseAsync())!.Products.Length);
            clock.Stop();
            samples.Add(clock.Elapsed.TotalMilliseconds);
        }

        var firstPath = Native(root, "Archive/new/measure-product.sh");
        var secondPath = Native(root, "Archive/new/deep/measure-version.sh");
        clock.Restart();
        var product = await AddAsync(store, firstPath, "Measured game");
        clock.Stop();
        var addProduct = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var version = await AddAsync(store, secondPath, version: "Build 4711", product: product.Product);
        clock.Stop();
        var addVersion = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        await Fails(LocalArchiveFailure.AlreadyRegistered, () => AddAsync(store, secondPath, product: product.Product));
        clock.Stop();
        var duplicate = clock.Elapsed.TotalMilliseconds;
        var parts = snapshot.Products.Sum(item => item.Packages.Length);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            products = count, packages = parts, files = snapshot.Files.Length, bytes, samplesMs = samples,
            managedAllocatedBytes = allocated, managedRetainedBytes = retained, processPeakRssBytes = process.PeakWorkingSet64,
            addProductMs = addProduct, addVersionMs = addVersion, duplicateMs = duplicate,
            addProductHashOpens = product.FilesHashed, addVersionHashOpens = version.FilesHashed
        }));
        GC.KeepAlive(snapshot);
        return 0;
    }

    private static LocalArchiveManifest BuildSnapshot(Guid archive, int count)
    {
        var products = new LocalArchiveProduct[count];
        var files = new List<LocalArchiveFile>();
        var when = DateTimeOffset.UtcNow;
        var proof = new string('A', 64);
        var observation = new string('B', 64);
        for (var product = 0; product < count; product++)
        {
            var location = $"Strategy/Subgroups/Collections/Ältere Titel/Region 1/Études/世界/Titles/Game {product:D5}";
            var packages = new LocalArchivePackage[3];
            for (var version = 0; version < packages.Length; version++)
            {
                var windows = version != 2;
                var entry = $"{location}/Build {version}/setup." + (windows ? "exe" : "run");
                var parts = windows ? Enumerable.Range(1, 3).Select(part => $"{location}/Build {version}/setup-{part}.bin").ToArray() : [];
                files.Add(new(entry, 500L * 1024 * 1024, proof, observation));
                files.AddRange(parts.Select(path => new LocalArchiveFile(path, 8L * 1024 * 1024 * 1024, proof, observation)));
                var type = version == 0 ? LocalArchivePackageType.MainGame : (LocalArchivePackageType)(product % 4);
                packages[version] = new(Guid.NewGuid(), type, version == 0 ? "Original installer" : "Additional installer",
                    windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux, entry, parts, when,
                    version == 2 ? null : "Build " + version, version == 0 ? "en" : null);
            }
            products[product] = new(Guid.NewGuid(), $"Game {product:D5}", packages);
        }
        return new(LocalArchiveManifest.CurrentVersion, archive, products, files.ToArray());
    }

    private static async Task MeasureHashAsync(TemporaryDirectory root, LocalArchiveStore store)
    {
        const int length = 512 * 1024 * 1024;
        var path = root.GetPath("Archive", "measure-hash.sh");
        var buffer = new byte[1024 * 1024];
        new Random(705).NextBytes(buffer);
        Encoding.ASCII.GetBytes("#!/bin/sh\nexit 0\n").CopyTo(buffer, 0);
        await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            for (var written = 0; written < length; written += buffer.Length)
                await stream.WriteAsync(buffer);
            stream.Flush(flushToDisk: true);
        }

        var clock = Stopwatch.StartNew();
        var inspected = await store.InspectAsync(path);
        clock.Stop();
        var preview = clock.Elapsed.TotalMilliseconds;
        long started = 0;
        long completed = 0;
        clock.Restart();
        var result = await store.ImportAsync(Request(inspected), new InlineProgress(state =>
        {
            if (state.Processed == 0)
                started = Stopwatch.GetTimestamp();
            if (state.Processed == state.Total)
                completed = Stopwatch.GetTimestamp();
        }));
        clock.Stop();
        var hashTime = Stopwatch.GetElapsedTime(started, completed).TotalMilliseconds;
        Assert.Equal(length, result.BytesHashed);
        Assert.Equal(1, result.FilesHashed);
        var endToEnd = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        await Fails(LocalArchiveFailure.AlreadyRegistered, () => store.ImportAsync(Request(inspected)));
        clock.Stop();
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            physicallyWrittenBytes = length, result.BytesHashed, hashOpens = result.FilesHashed,
            previewMs = preview, hashMs = hashTime, importMs = endToEnd, duplicateMs = clock.Elapsed.TotalMilliseconds,
            hashMiBPerSecond = length / (1024d * 1024d) / (hashTime / 1000)
        }));
    }
}
