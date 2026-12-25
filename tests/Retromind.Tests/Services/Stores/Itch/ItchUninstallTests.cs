using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.Services.Stores.Itch;

public sealed class ItchUninstallTests
{
    private const string GamePath = "games/Game";

    [Fact]
    public async Task UnchangedGameIsRemovedAndLibraryPublicationCanBeRetried()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var item = Item(receipt);
        var target = ItchUpdateTarget.Capture(item)!;
        var path = root.GetPath(GamePath);
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [])!;
        Assert.Equal(4, plan.Remove.Length);
        Assert.Empty(plan.Keep);
        ItchUninstall.Confirm(root.RootPath, plan);

        Assert.False(ItchUninstall.Execute(root.RootPath, path, plan).Leftovers);
        Assert.False(Directory.Exists(path));
        Assert.True(File.Exists(root.GetPath("original.zip")));
        Assert.True(ItchUninstall.IsPending(root.RootPath, target));

        // The on-disk removal can be followed by a failed library write or an application restart.
        var resumed = Assert.IsType<ItchRemovalPlan>(ItchUninstall.ReadPlan(root.RootPath, target));
        Assert.False(ItchUninstall.Execute(root.RootPath, path, resumed).Leftovers);
        DesktopItchWorkflow.ApplyUninstalledState(item, "-");
        ItchUninstall.Release(root.RootPath, target);
        Assert.False(ItchUninstall.IsPending(root.RootPath, target));
        Assert.Null(StoreInstallationReceipt.Read(item));
        Assert.True(DesktopItchWorkflow.ShouldOfferInstall(item));
        Assert.False(DesktopItchWorkflow.HasUninstallAction(item));
        Assert.Equal("runner", item.RunnerVersionId);
        Assert.Equal("--custom", item.LauncherArgs);
        Assert.Equal("my-prefix", item.PrefixPath);
        Assert.Equal("101", item.CustomFields[CustomFieldKeyHelper.StoreGameId]);
        Assert.Equal(GamePath, item.CustomFields[CustomFieldKeyHelper.StoreItchRetainedPath]);
    }

    [Fact]
    public async Task KeepsSavesModsModifiedOriginalsLinksAndTheManualArchive()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, 30);
        var path = root.GetPath(GamePath);
        var target = ItchUpdateTarget.Capture(Item(receipt))!;
        var mod = root.CreateFile(GamePath + "/mods/custom.dat", "mod");
        var save = root.CreateFile(GamePath + "/saves/player.dat", "save");
        var prefix = root.CreateFile(GamePath + "/pfx/drive_c/files/game.cfg", "prefix");
        var link = root.GetPath(GamePath + "/outside");
        File.CreateSymbolicLink(link, root.GetPath("original.zip"));
        var changed = root.CreateFile(GamePath + "/settings.ini", "mine");
        var changedMode = root.GetPath(GamePath + "/game.sh");
        File.SetUnixFileMode(changedMode, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        var managed = root.CreateDirectory(GamePath + "/managed");
        File.SetUnixFileMode(managed, ItchOriginalFiles.DirectoryMode);
        var managedFile = root.CreateFile(GamePath + "/managed/resource", "package");
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        var entries = ItchOriginalFiles.Read(directory, receipt);
        entries["pfx/drive_c/files/game.cfg"] = Original("pfx/drive_c/files/game.cfg", prefix);
        entries["managed"] = new("managed", 0, null, ItchOriginalFiles.DirectoryMode);
        entries["managed/resource"] = Original("managed/resource", managedFile);
        receipt = receipt with { FilesSha256 = ItchOriginalFiles.Write(directory, entries.Values) };
        WriteReceipt(root, receipt);
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [Path.Combine(path, "pfx")])!;
        Assert.Contains("mods", plan.Keep);
        Assert.Contains("settings.ini", plan.Keep);
        Assert.DoesNotContain(plan.Remove, entry => entry.Path == "game.sh");
        ItchUninstall.Confirm(root.RootPath, plan);
        Assert.True(ItchUninstall.Execute(root.RootPath, path, plan).Leftovers);
        Assert.False(File.Exists(root.GetPath(GamePath + "/obsolete.txt")));
        Assert.False(Directory.Exists(managed));
        Assert.Equal("save", File.ReadAllText(save));
        Assert.Equal("mod", File.ReadAllText(mod));
        Assert.Equal("mine", File.ReadAllText(changed));
        Assert.Equal("prefix", File.ReadAllText(prefix));
        Assert.Equal(root.GetPath("original.zip"), new FileInfo(link).LinkTarget);
        Assert.True(File.Exists(root.GetPath("original.zip")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyAndDamagedProofsDoNotAuthorizeFileRemoval(bool legacy)
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(Item(receipt))!;
        var path = root.GetPath(GamePath);
        if (legacy)
        {
            WriteReceipt(root, receipt with { Version = 0, FilesSha256 = null });
            Assert.Null(ItchUninstall.Preview(root.RootPath, target, path, []));
        }
        else
        {
            root.CreateFile(GamePath + "/" + ItchOriginalFiles.Name, "corrupt");
            Assert.Throws<ItchException>(() => ItchUninstall.Preview(root.RootPath, target, path, []));
        }
        Assert.False(ItchUninstall.IsPending(root.RootPath, target));
        Assert.True(File.Exists(root.GetPath(GamePath + "/game.sh")));
    }

    [Fact]
    public async Task AReplacementDirectoryWithCopiedReceiptsIsNotTheConfirmedInstallation()
    {
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(Item(receipt))!;
        var path = root.GetPath(GamePath);
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [])!;
        ItchUninstall.Confirm(root.RootPath, plan);
        var moved = root.GetPath("games/Original");
        Directory.Move(path, moved);
        Assert.Throws<DirectoryNotFoundException>(() => ItchUninstall.Execute(root.RootPath, path, plan));
        Directory.CreateDirectory(path);
        foreach (var file in Directory.EnumerateFiles(moved))
            File.Copy(file, Path.Combine(path, Path.GetFileName(file)));
        Assert.Throws<ItchException>(() => ItchUninstall.Execute(root.RootPath, path, plan));
        Assert.True(File.Exists(Path.Combine(path, "game.sh")));
        Assert.True(File.Exists(Path.Combine(moved, "game.sh")));
    }

    [Fact]
    public async Task ANewFileAtAConfirmedNameAndLateChangesArePreservedAfterProcessDeath()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var root = new TemporaryDirectory();
        var receipt = await ItchReplacementTests.InitialInstall(root, null);
        var target = ItchUpdateTarget.Capture(Item(receipt))!;
        var path = root.GetPath(GamePath);
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [])!;
        ItchUninstall.Confirm(root.RootPath, plan);
        var fixture = root.CreateFile("uninstall-target.json", JsonSerializer.Serialize(target));
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { typeof(ItchUninstallTests).Assembly.Location, "--itch-removal-probe", root.RootPath, fixture })
            start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        try
        {
            var line = await child.StandardOutput.ReadLineAsync(timeout.Token);
            if (line == null)
                Assert.Fail(await child.StandardError.ReadToEndAsync(timeout.Token));
            Assert.Equal("moved", line);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(timeout.Token);
        }
        var first = plan.Remove[0].Path;
        var second = plan.Remove[1].Path;
        root.CreateFile(GamePath + "/" + first, "replacement");
        root.CreateFile(GamePath + "/" + second, "late change");
        var resumed = ItchUninstall.ReadPlan(root.RootPath, target)!;
        Assert.True(ItchUninstall.Execute(root.RootPath, path, resumed).Leftovers);
        Assert.Equal("replacement", File.ReadAllText(Path.Combine(path, first)));
        Assert.Equal("late change", File.ReadAllText(Path.Combine(path, second)));
        Assert.All(plan.Remove.Skip(2), entry => Assert.False(File.Exists(Path.Combine(path, entry.Path))));
    }

    [Fact]
    public async Task ReinstallTreatsRetainedEvenByteIdenticalFilesAsUserData()
    {
        using var root = new TemporaryDirectory();
        var previous = await ItchReplacementTests.InitialInstall(root, null);
        var path = root.GetPath(GamePath);
        var item = Item(previous);
        var target = ItchUpdateTarget.Capture(item)!;
        var original = File.ReadAllText(root.GetPath(GamePath + "/settings.ini"));
        var plan = ItchUninstall.Preview(root.RootPath, target, path, [])!;
        ItchUninstall.Confirm(root.RootPath, plan);
        var save = root.CreateFile(GamePath + "/saves/player.dat", "save");
        File.WriteAllText(root.GetPath(GamePath + "/settings.ini"), original + "c");
        Assert.True(ItchUninstall.Execute(root.RootPath, path, plan).Leftovers);
        DesktopItchWorkflow.ApplyUninstalledState(item, previous.Job.ToString("N"), previous.Sha256);
        ItchUninstall.Release(root.RootPath, target);
        File.WriteAllText(root.GetPath(GamePath + "/settings.ini"), original);

        var job = ItchReplacementTests.PlanReplacement(root, previous, null, "reinstall", new()
        {
            ["game.sh"] = "#!/bin/sh\necho reinstalled\n",
            ["settings.ini"] = original
        });
        var retained = job.Itch! with { Replacement = job.Itch.Replacement! with { RetainedFiles = true } };
        job = job with { Kind = retained.JobKind, Itch = retained };
        Assert.Equal(DownloadKind.Update, job.Kind);
        Assert.True(DownloadQueueStore.IsValid(job));
        var install = new ItchInstallation(root.RootPath, job);
        var parent = install.Target();
        var work = await install.OpenWorkAsync(parent, default);
        using var source = install.OpenPackage(work);
        var package = await source.HashAsync(null, null, default);
        var candidate = install.Extract(parent, work, source, default);
        var (old, prior) = install.OpenPrevious(parent);
        var merge = new ItchReplacementTree(old, prior, candidate, default, retainedFiles: true);
        Assert.Contains(merge.Conflicts, conflict => conflict.Incoming == "settings.ini");
        merge.Merge(ItchConflictResolution.KeepExisting, default);
        var receipt = install.PublishReplacement(parent, work, candidate, merge, package, previous.Launch, source);
        DesktopItchWorkflow.ApplyInstallation(item, install, receipt, null, null);
        Assert.Equal("--custom", item.LauncherArgs);
        Assert.Equal("runner", item.RunnerVersionId);
        Assert.Equal("save", File.ReadAllText(save));
        Assert.Equal(original, File.ReadAllText(root.GetPath(GamePath + "/settings.ini")));
        var originals = ItchOriginalFiles.Read(StoreDirectoryDeletionHelper.CaptureDirectory(path), receipt);
        Assert.DoesNotContain("settings.ini", originals.Keys);
        Assert.DoesNotContain("saves/player.dat", originals.Keys);
    }

    internal static int RunRemovalProbe(string directory, string fixture)
    {
        var root = Path.GetFullPath(directory);
        if (Path.GetDirectoryName(root) != Path.TrimEndingDirectorySeparator(Path.GetTempPath()) ||
            !Path.GetFileName(root).StartsWith("retromind-tests-", StringComparison.Ordinal) ||
            fixture != Path.Combine(root, "uninstall-target.json"))
            return 2;
        var target = JsonSerializer.Deserialize<ItchUpdateTarget>(File.ReadAllText(fixture))!;
        var plan = ItchUninstall.ReadPlan(root, target)!;
        ItchUninstall.Execute(root, Path.Combine(root, GamePath), plan, afterMove: () =>
        {
            Console.WriteLine("moved");
            Console.Out.Flush();
            Thread.Sleep(Timeout.Infinite);
        });
        return 2;
    }

    internal static MediaItem Item(ItchInstallReceipt receipt) => new()
    {
        Id = receipt.Item,
        Title = "Game",
        RunnerVersionId = "runner",
        LauncherArgs = "--custom",
        PrefixPath = "my-prefix",
        Files = [new MediaFileRef { Path = GamePath + "/game.sh", Kind = MediaFileKind.LibraryRelative }],
        CustomFields = new()
        {
            [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
            [CustomFieldKeyHelper.StoreGameId] = receipt.Game!,
            [CustomFieldKeyHelper.StoreInstallPath] = GamePath,
            [CustomFieldKeyHelper.StoreInstallPlatform] = receipt.Platform,
            [CustomFieldKeyHelper.StoreInstalledVersion] = receipt.Sha256,
            [CustomFieldKeyHelper.StoreInstallationReceipt] = receipt.Job.ToString("N")
        }
    };

    private static void WriteReceipt(TemporaryDirectory root, ItchInstallReceipt receipt) =>
        File.WriteAllText(root.GetPath(GamePath + "/" + ItchPackageExtractor.ReceiptName), JsonSerializer.Serialize(receipt));

    private static ItchOriginalEntry Original(string relative, string physical) =>
        new(relative, new FileInfo(physical).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(physical))),
            File.GetUnixFileMode(physical));
}
