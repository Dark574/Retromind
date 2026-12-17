using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Retromind.Helpers;
using Retromind.Services;
using Retromind.Services.Downloads;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Tests.Services.LocalInstall;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Api = Retromind.Tests.Services.Stores.Gog.GogArchiveInventoryTests.Fixture;
using static Retromind.Tests.Services.Stores.Gog.GogArchiveAdoptionTests;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed partial class GogArchiveDownloadTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task LocalArchiveFamilyPreflightsHistoricalMultipartSourcesAndRunsInPlace(int schema)
    {
        using var root = new TemporaryDirectory();
        using var api = new Api(["11", "12"], ["11", "12"]);
        api.AddProduct("11", "Game", ["12"], MakeGroup("archive/Game", "base", "english"));
        api.AddProduct("12", "Add-on", [], MakeGroup("archive/Game/Versions/Older", "dlc", "english"));
        var fixture = await Prepare(root, api, new("11", "Game", "Game", InstallerSets: [new("Game", "base.exe")]),
            new("12", "Add-on", "Game", "11", InstallerSets: [new("Game/Versions/Older", "dlc.exe")]));
        var adoption = await Adopt(api, fixture);
        Assert.Equal(2, adoption.Items.Count(item => item.Status == GogArchiveAdoptionStatus.Saved));
        foreach (var receipt in (await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts)
        {
            var path = root.GetPath("archive/Game", receipt.FileName);
            var json = JsonNode.Parse(File.ReadAllBytes(path))!;
            json["schemaVersion"] = schema;
            foreach (var file in json["files"]!.AsArray())
                file!["fileIdentity"]!.AsObject().Remove("mode");
            File.WriteAllText(path, json.ToJsonString());
        }
        var receipts = (await fixture.Store.LoadOverviewAsync(fixture.Settings)).Receipts;
        Assert.All(receipts, receipt => Assert.Equal(schema, receipt.SchemaVersion));
        var main = GogArchiveManifestStore.CaptureLocalArchiveComponent(receipts.Single(item => item.Assignment.ProductId == "11"), "Game", "1.0");
        var addon = GogArchiveManifestStore.CaptureLocalArchiveComponent(receipts.Single(item => item.Assignment.ProductId == "12"), "Add-on", "1.0");
        var plan = new GogPreparedInstallPlan(2, main, [addon]);
        var count = api.RequestPaths.Count;
        var calls = root.GetPath("runs");
        var runner = root.CreateFile("win/wine", $$"""
            #!/bin/sh
            set -eu
            stem=${1##*/}
            stem=${stem%.exe}
            test "$(cat "$PWD/$stem-1.bin")" = first
            test "$(cat "$PWD/$stem-2.bin")" = second
            printf '%s\n' "$stem" >> '{{calls}}'
            """);
        File.SetUnixFileMode(runner, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var library = root.CreateDirectory("library");
        var target = root.GetPath("library/Games/Game");
        var installRunner = new LocalInstallRunner("Test Wine", WinePrefixRuntime.Wine, runner);
        var engine = new LocalGameInstaller(library);
        var prefix = root.GetPath("library/Prefixes/Game");
        var all = plan.Components.ToArray();
        var files = receipts.SelectMany(receipt => receipt.Files.Select(part => root.GetPath("archive", receipt.SourceDirectory,
            part.RelativePath))).ToArray();
        using var opens = new GogArchiveManifestTests.OpenMonitor(files);
        using (var sources = await fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, all, default))
        {
            var preflightOpens = opens.CountOpens();
            Assert.All(preflightOpens.Where(pair => pair.Key.EndsWith(".bin", StringComparison.Ordinal)),
                pair => Assert.Equal(1, pair.Value));
            foreach (var part in all)
            {
                var source = sources[part.Product];
                var request = new LocalInstallRequest(source.Source, LocalInstallPlatform.Windows, target, "", null,
                    installRunner, prefix, engine.PreviewWindowsTarget(installRunner, prefix, target, null), AdditionalSoftware: part == addon);
                await engine.RunAsync(request, _ => { }, default, source.Lease);
            }
        }
        Assert.Equal(["base", "dlc"], File.ReadAllLines(calls));
        Assert.Equal(count, api.RequestPaths.Count);
        var missing = root.GetPath("archive/Game/Versions/Older/dlc-2.bin");
        File.Delete(missing);
        var failure = await Assert.ThrowsAsync<GogLocalArchiveSourceException>(() =>
            fixture.Store.OpenLocalArchiveFamilyAsync(fixture.Settings, plan, all, default));
        Assert.Equal("12", failure.Product);

        object MakeGroup(string directory, string name, string language)
        {
            var exe = LocalGameInstallerTests.MakePe(root, directory + "/" + name + ".exe");
            var header = File.ReadAllBytes(exe);
            header[68] = 0x4c;
            header[69] = 0x01;
            File.WriteAllBytes(exe, header);
            root.CreateFile(directory + "/" + name + "-1.bin", "first");
            root.CreateFile(directory + "/" + name + "-2.bin", "second");
            return api.Group("windows", language, name, "1.0", api.Part(name + ".exe", Encoding.ASCII.GetString(header)),
                api.Part(name + "-1.bin", "first"), api.Part(name + "-2.bin", "second"));
        }
    }

    [Fact]
    public async Task LocalArchiveFamilySelectionAndQueueSizeUseCompactGenerationReferences()
    {
        using var root = new TemporaryDirectory();
        var id = Guid.NewGuid().ToString("N");
        var archive = new GogArchiveTarget("Offline", $"v1:{id}:-1");
        var mainReceipt = Receipt("11", null, "Wartales");
        var addons = Enumerable.Range(20, 34).Select(index => Receipt($"{index}", "11", $"Add-on {index}")).ToArray();
        var main = GogArchiveManifestStore.CaptureLocalArchiveComponent(mainReceipt, "Wartales", "1.0");
        var physical = addons.Select(receipt => GogArchiveManifestStore.CaptureLocalArchiveComponent(receipt, receipt.Assignment.ProductTitle!, "2.0")).ToArray();
        var managedProof = new GogPreparedInstallPlan(2, Managed(main, mainReceipt),
            physical.Zip(addons).Select(pair => Managed(pair.First, pair.Second)).ToArray());
        var variants = addons.Select(receipt => new GogArchiveLocalDlc(receipt.Assignment.ProductId, receipt.Assignment.ProductTitle!,
            [new(receipt, "1.0", true), new(receipt with { GenerationId = StoreInstallationReceipt.Hash(receipt.GenerationId) }, "2.0", true)])).ToArray();
        var stopwatch = Stopwatch.StartNew();
        var selection = new ArchiveDlcSelectionViewModel(new(new(), mainReceipt, variants), [managedProof], new Dictionary<string, string?>(), false);
        selection.SelectCompatible.Execute(null);
        stopwatch.Stop();
        Assert.Equal(34, selection.Rows.Count);
        Assert.All(selection.Rows, row => Assert.Equal(GogArchiveDlcStatus.Confirmed, row.SelectedVariant?.Status));
        Assert.All(selection.Rows, row => Assert.True(row.Selected));
        selection.Clear.Execute(null);
        Assert.All(selection.Rows, row => Assert.False(row.Selected));
        Assert.Equal(GogArchiveDlcStatus.Unknown, GogArchiveDlcChoice.Classify(mainReceipt, addons[0], true, false));
        Assert.Equal(GogArchiveDlcStatus.WrongLanguage, GogArchiveDlcChoice.Classify(mainReceipt, addons[0] with { Language = "de" }, true, true));
        Assert.Equal(GogArchiveDlcStatus.Unknown, GogArchiveDlcChoice.Classify(mainReceipt, addons[0] with { Language = "neutral" }, true, false));
        Assert.Equal(GogArchiveDlcStatus.WrongPlatform, GogArchiveDlcChoice.Classify(mainReceipt,
            addons[0] with { Platform = GogInstallPlatform.Windows }, true, true));
        Assert.Equal(GogArchiveDlcStatus.WrongProduct, GogArchiveDlcChoice.Classify(mainReceipt,
            addons[0] with { Assignment = addons[0].Assignment with { BaseProductId = null } }, true, true));
        Assert.Equal(GogArchiveDlcStatus.Unavailable, GogArchiveDlcChoice.Classify(mainReceipt, addons[0], false, false));

        var choices = variants.Select((row, index) => row with
        {
            Variants = index switch
            {
                0 => row.Variants,
                1 => row.Variants,
                2 => [row.Variants[0] with { Available = false }],
                3 => [row.Variants[0] with { Receipt = row.Variants[0].Receipt with { Language = "de" } }],
                4 => [row.Variants[0] with { Receipt = row.Variants[0].Receipt with
                    { Assignment = row.Variants[0].Receipt.Assignment with { BaseProductId = null } } }],
                _ => [row.Variants[0]]
            }
        }).ToArray();
        var limitedProof = managedProof with { Dlcs = [managedProof.Dlcs![0], managedProof.Dlcs[5] with { Requires = ["999"] }] };
        var bulk = new ArchiveDlcSelectionViewModel(new(new(), mainReceipt, choices), [limitedProof],
            new Dictionary<string, string?>(), false);
        bulk.SelectCompatible.Execute(null);
        Assert.Equal([bulk.Rows[0]], bulk.Rows.Where(row => row.Selected).ToArray());
        var prompts = 0;
        await bulk.SelectAvailableAsync(details =>
        {
            prompts++;
            Assert.Equal(28, details.Length);
            return Task.FromResult(false);
        });
        Assert.Equal([bulk.Rows[0]], bulk.Rows.Where(row => row.Selected).ToArray());
        Assert.Null(bulk.Rows[1].SelectedVariant);
        bulk.Rows[1].SelectedVariant = bulk.Rows[1].Variants[1];
        await bulk.SelectAvailableAsync(details =>
        {
            prompts++;
            Assert.Equal(29, details.Length);
            Assert.Contains(details, detail => detail.Contains(bulk.Rows[1].Variants[1].ToString(), StringComparison.Ordinal));
            return Task.FromResult(true);
        });
        Assert.Equal(2, prompts);
        Assert.Equal(30, bulk.Rows.Count(row => row.Selected));
        Assert.All(bulk.Rows.Skip(2).Take(4), row => Assert.False(row.Selected));
        Assert.True(await bulk.ConfirmSelectedAsync(_ => throw new InvalidOperationException("The variants are already approved.")));
        var dlcs = physical.Select(part => part with { ArchiveCompatibilityApproval = GogArchiveDlcChoice.CompatibilityBinding(main, part) }).ToArray();
        var jobs = Enumerable.Range(1, 20).Select(CreateJob).ToArray();
        var queuePath = root.GetPath("queue", "downloads.json");
        using var queue = new DownloadQueueStore(queuePath);
        queue.Load();
        Assert.All(jobs, job => Assert.True(DownloadQueueStore.IsValid(job)));
        queue.Save(jobs);
        var prepared = File.ReadAllBytes(queuePath);
        var finished = jobs.Select(job =>
        {
            var plan = job.GogPlan!;
            foreach (var part in plan.Components)
            {
                var operation = Guid.NewGuid().ToString("N");
                plan = plan.WithComponent(part with { State = GogInstallComponentState.Applied, Operation = operation,
                    Previous = StoreInstallationReceipt.Hash(part.Product), Destination = plan.Target,
                    Completion = new(operation, part.Revision, plan.Target!) });
            }
            return job with { State = DownloadState.Completed, InstallRequested = false, OverrideWindow = false, GogPlan = plan };
        }).ToArray();
        queue.Save(finished);
        var saved = File.ReadAllBytes(queuePath);
        var compact = finished.Select(DownloadManagerService.CompactGogHistory).ToArray();
        Assert.All(compact, job => Assert.True(DownloadQueueStore.IsValid(job)));
        Assert.Equal(finished[0].GogPlan!.Components.Select(part => part.Completion), compact[0].GogPlan!.Components.Select(part => part.Completion));
        queue.Save(compact);
        var compactBytes = File.ReadAllBytes(queuePath);
        Assert.True(compactBytes.Length < saved.Length);
        Assert.Throws<GogQueueCapacityException>(() => queue.Save(Enumerable.Range(1, 40).Select(CreateJob).ToArray()));
        Assert.Equal(compactBytes, File.ReadAllBytes(queuePath));
        Assert.Throws<InvalidDataException>(() => queue.Save(Enumerable.Range(1, DownloadQueueStore.Capacity + 1).Select(CreateJob).ToArray()));
        Assert.Equal(compactBytes, File.ReadAllBytes(queuePath));
        Console.WriteLine($"E7b.5 local DLC selection 34 × 2: {stopwatch.Elapsed.TotalMilliseconds:F3} ms; " +
            $"20 jobs x 35 components: {prepared.Length} bytes ready; {saved.Length} bytes applied; {compactBytes.Length} bytes compacted; " +
            $"reserve={jobs.Sum(job => DownloadQueueStore.ReservedFamilyBytes(job.GogPlan!))}");
        queue.Dispose();
        var future = JsonNode.Parse(compactBytes)!;
        future["Jobs"]![0]!["GogPlan"]!["v"] = 99;
        var unknown = future.ToJsonString();
        File.WriteAllText(queuePath, unknown);
        Assert.Throws<InvalidDataException>(() => queue.Load());
        Assert.Equal(unknown, File.ReadAllText(queuePath));
        File.WriteAllBytes(queuePath, compactBytes);
        Assert.Equal(compact.Length, queue.Load().Jobs.Count);

        var singleJobs = Enumerable.Range(1, 200).Select(CreateStandaloneJob).ToArray();
        Assert.All(singleJobs, job => Assert.True(DownloadQueueStore.IsValid(job)));
        queue.Save(singleJobs);
        var singleBytes = File.ReadAllBytes(queuePath);
        var overBudget = Enumerable.Range(1, 450).Select(CreateStandaloneJob).ToArray();
        Assert.Throws<GogQueueCapacityException>(() => queue.Save(overBudget));
        Assert.Equal(singleBytes, File.ReadAllBytes(queuePath));
        Console.WriteLine($"E7b.6a local add-ons: {singleJobs.Length} jobs, {singleBytes.Length} bytes, " +
            $"reserve={singleJobs.Sum(job => DownloadQueueStore.ReservedFamilyBytes(job.GogPlan!))}");

        DownloadJob CreateStandaloneJob(int index)
        {
            var job = CreateJob(index);
            var family = job.GogPlan!;
            var addon = dlcs[0];
            var plan = new GogPreparedInstallPlan(3, addon with
            {
                ArchiveCompatibilityApproval = GogArchiveDlcChoice.StandaloneBinding(addon, family.Scope!)
            }, Scope: family.Scope, Target: family.Target, Local: family.Local! with
            {
                Anchor = family.Local.Path, Existing = true, TargetExists = true, ParentLanguage = "en"
            });
            return job with { StoreGameId = addon.Product, Revision = addon.Revision, PayloadRevision = addon.Payload, GogPlan = plan };
        }

        DownloadJob CreateJob(int index)
        {
            var path = $"Library/Games/Wartales {index}";
            var context = new GogArchiveInstallTarget("category", path, false, "Library/Games", StoreInstallationReceipt.Hash("anchor"),
                false, StoreInstallationReceipt.Hash("env"));
            return new(Guid.NewGuid(), "w" + index, DownloadStore.Gog, DownloadKind.Installation, main.Revision, false, true, true,
                DownloadState.Queued, PayloadReady: true, Platform: main.Platform, StoreGameId: main.Product, PayloadRevision: main.Payload,
                ArchiveTarget: archive, GogPlan: new(2, main, dlcs, StoreInstallationReceipt.Hash("scope"),
                    StoreInstallationReceipt.Hash(path), Clean: false, Local: context));
        }

        GogArchivePackageReceipt Receipt(string product, string? parent, string title)
        {
            var hash = StoreInstallationReceipt.Hash(product);
            return new(4, id, hash, new(product, title, "Wartales", parent), "Wartales", GogInstallPlatform.Linux,
                "en", product, "1.0", hash, hash,
                [new($"{product}.sh", 12000, hash, null, null, default(LinuxFileSystemHelper.FileStamp))],
                GogArchiveReceiptEvidence.Provider, DateTimeOffset.UtcNow, GogArchiveManagement.Confirmed);
        }

        static GogPreparedInstallComponent Managed(GogPreparedInstallComponent part, GogArchivePackageReceipt receipt) => part with
        { Archive = part.Archive! with { Binding = GogArchiveManifestStore.CheckReceiptKey(receipt) }, State = GogInstallComponentState.Applied };
    }
}
