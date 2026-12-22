using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;

namespace Retromind.Tests.Services;

public sealed class MetadataRestoreTransactionTests
{
    [Theory]
    [InlineData("Preparing", false)]
    [InlineData("JournalPublished", true)]
    [InlineData("LibraryPublished", true)]
    [InlineData("BothPublished", true)]
    [InlineData("Cleanup", true)]
    public async Task F27_ActualProcessExitDuringProfilePairRestoreRecoversOnStartup(string boundary, bool applied)
    {
        using var root = new TemporaryDirectory();
        root.CreateFile(MediaDataService.FileName, "[{\"Name\":\"A\"}]");
        root.CreateFile(SettingsService.FileName, "{\"ItemWidth\":111}");
        var start = new System.Diagnostics.ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        { WorkingDirectory=root.RootPath, UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach(var argument in new[]{typeof(MetadataRestoreTransactionTests).Assembly.Location,"--metadata-pair-restore-probe",root.RootPath,boundary})
            start.ArgumentList.Add(argument);
        var (code, stdout, stderr) = await CometProbeProgram.RunProcessAsync(start, TimeSpan.FromSeconds(30));
        Assert.True(code==77,stdout+stderr);
        new MetadataRestoreTransaction(root.RootPath).Recover();
        Assert.Equal(applied ? "[{\"Name\":\"B\"}]" : "[{\"Name\":\"A\"}]", File.ReadAllText(root.GetPath(MediaDataService.FileName)));
        Assert.Equal(applied ? "{\"ItemWidth\":222}" : "{\"ItemWidth\":111}", File.ReadAllText(root.GetPath(SettingsService.FileName)));
        Assert.False(Directory.Exists(root.GetPath(MetadataRestoreTransaction.PendingDirectoryName)));
        Assert.False(Directory.Exists(root.GetPath(MetadataRestoreTransaction.PreparationDirectoryName)));
    }

    internal static async Task<int> RunPairRestoreProbeAsync(string root, string boundary)
    {
        var restore=new MetadataRestoreTransaction(root,phase=>{if(phase.ToString()==boundary)Environment.Exit(77);});
        await restore.RestoreAsync("[{\"Name\":\"B\"}]","{\"ItemWidth\":222}");
        return 2;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task PublicationFailureRestoresOriginalBytesOrAbsence(bool libraryExisted, bool settingsExisted)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var library = root.GetPath(MediaDataService.FileName);
        var settings = root.GetPath(SettingsService.FileName);
        if (libraryExisted)
            File.WriteAllText(library, "[{\"Name\":\"A\"}]");
        if (settingsExisted)
            File.WriteAllText(settings, "{\"ItemWidth\":111}");

        var obstruction = root.CreateDirectory("app_settings.json.tmp");
        var restore = new MetadataRestoreTransaction(root.RootPath);
        await Assert.ThrowsAsync<IOException>(() => restore.RestoreAsync("[{\"Name\":\"B\"}]", "{\"ItemWidth\":222}"));

        Assert.Equal(libraryExisted, File.Exists(library));
        Assert.Equal(settingsExisted, File.Exists(settings));
        if (libraryExisted)
            Assert.Equal("[{\"Name\":\"A\"}]", File.ReadAllText(library));
        if (settingsExisted)
            Assert.Equal("{\"ItemWidth\":111}", File.ReadAllText(settings));
        Assert.True(Directory.Exists(obstruction));
        Assert.False(Directory.Exists(root.GetPath(MetadataRestoreTransaction.PendingDirectoryName)));
    }

    [Theory]
    [InlineData("missing journal")]
    [InlineData("corrupt journal")]
    [InlineData("missing settings")]
    [InlineData("wrong library hash")]
    public async Task InvalidPendingRestoreBlocksLoadingAndWritingWithoutDeletingRecoveryFiles(string damage)
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var libraryTemp = root.CreateFile("retromind_tree.tmp", "library temporary");
        var settingsTemp = root.CreateFile("app_settings.json.tmp", "settings temporary");
        var pending = root.CreateDirectory(MetadataRestoreTransaction.PendingDirectoryName);
        var journal = Path.Combine(pending, "commit.json");
        var library = root.CreateFile("retromind_tree.json", "[]");
        var settings = root.CreateFile("app_settings.json", "{}");
        if (damage != "missing journal")
        {
            var emptyArray = "4F53CDA18C2BAA0C0354BB5F9A3ECBE5ED12AB4D8E11BA873C2F11161202B945";
            var emptyObject = "44136FA355B3678A1146AD16F7E8649E94FB4FC21FE77E8310C060F61CAAFF8A";
            var transaction = new
            {
                Version = 1,
                Id = Guid.NewGuid(),
                Library = new { Next = emptyArray, Previous = (string?)null },
                Settings = new { Next = emptyObject, Previous = (string?)null }
            };
            File.WriteAllText(journal, damage == "corrupt journal" ? "{" :
                System.Text.Json.JsonSerializer.Serialize(transaction));
            File.WriteAllText(Path.Combine(pending, "library.new"), damage == "wrong library hash" ? "[{}]" : "[]");
            if (damage != "missing settings")
                File.WriteAllText(Path.Combine(pending, "settings.new"), "{}");
        }

        Assert.Throws<IOException>(() => new MetadataRestoreTransaction(root.RootPath).Recover());
        var libraryService = new MediaDataService();
        var settingsService = new SettingsService();
        await Assert.ThrowsAsync<LibraryLoadException>(() => libraryService.LoadAsync());
        await Assert.ThrowsAsync<SettingsLoadException>(() => settingsService.LoadAsync());
        await Assert.ThrowsAsync<LibraryLoadException>(() => libraryService.LoadAsync());
        await Assert.ThrowsAsync<SettingsLoadException>(() => settingsService.SaveAsync(new AppSettings()));
        await Assert.ThrowsAsync<IOException>(() => libraryService.RestoreJsonAsync("[]"));
        Assert.Equal("[]", File.ReadAllText(library));
        Assert.Equal("{}", File.ReadAllText(settings));
        Assert.Equal("library temporary", File.ReadAllText(libraryTemp));
        Assert.Equal("settings temporary", File.ReadAllText(settingsTemp));
        Assert.True(Directory.Exists(pending));
    }

    [Fact]
    public async Task RestoreLeavesPriorBackupAndLegacyRollbackFilesIntact()
    {
        using var root = new TemporaryDirectory();
        using var environment = UseDataRoot(root);
        var oldLibrary = root.CreateFile("retromind_tree.json", "[{\"Name\":\"A\"}]");
        var oldSettings = root.CreateFile("app_settings.json", "{\"ItemWidth\":111}");
        var libraryBackup = root.CreateFile("retromind_tree.bak", "[]");
        var settingsBackup = root.CreateFile("app_settings.json.bak", "{}");
        var legacy = root.CreateFile("retromind_tree.json.old.rollback", "[{\"Name\":\"Legacy\"}]");

        await new MetadataRestoreTransaction(root.RootPath)
            .RestoreAsync("[{\"Name\":\"B\"}]", "{\"ItemWidth\":222}");
        new MetadataRestoreTransaction(root.RootPath).Recover();

        Assert.Equal("[{\"Name\":\"B\"}]", File.ReadAllText(oldLibrary));
        Assert.Equal("{\"ItemWidth\":222}", File.ReadAllText(oldSettings));
        Assert.Equal("[]", File.ReadAllText(libraryBackup));
        Assert.Equal("{}", File.ReadAllText(settingsBackup));
        Assert.Equal("[{\"Name\":\"Legacy\"}]", File.ReadAllText(legacy));
        Assert.False(Directory.Exists(root.GetPath(MetadataRestoreTransaction.PendingDirectoryName)));
        Assert.False(Directory.Exists(root.GetPath(MetadataRestoreTransaction.PreparationDirectoryName)));
    }

    [Theory]
    [InlineData("primary", true, true, true)]
    [InlineData("corrupt", true, true, true)]
    [InlineData("missing", true, true, true)]
    [InlineData("primary", true, false, false)]
    [InlineData("primary", false, true, false)]
    [InlineData("corrupt", false, false, false)]
    public async Task BootstrapUsesTheValidatedSettingsForHomeAndXdg(string primaryState,
        bool usePortableHome, bool force, bool redirects)
    {
        using var root = new TemporaryDirectory();
        var external = root.CreateDirectory("external");
        using var environment = new EnvironmentVariableScope(
            ("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null), ("HOME", external),
            ("XDG_CONFIG_HOME", external), ("XDG_DATA_HOME", null), ("XDG_CACHE_HOME", external),
            ("XDG_STATE_HOME", external), ("DOTNET_CLI_HOME", external));
        var serialized = new SettingsService().Serialize(new AppSettings
        {
            ItemWidth = 234,
            UsePortableHomeInAppImage = usePortableHome,
            ForcePortableHomeInAppImage = force
        });
        if (primaryState == "primary")
            root.CreateFile("app_settings.json", serialized);
        else if (usePortableHome)
            root.CreateFile("app_settings.json.bak", serialized);
        if (primaryState == "corrupt")
            root.CreateFile("app_settings.json", "{");

        using var lease = ApplicationInstanceLock.Acquire(root.RootPath);
        var (service, settings) = await Program.PrepareStartupSettingsAsync();

        Assert.Equal(redirects ? root.GetPath("Home") : external, Environment.GetEnvironmentVariable("HOME"));
        Assert.Equal(redirects ? root.GetPath("Home", ".config") : external,
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
        if (primaryState == "corrupt" && !usePortableHome)
        {
            Assert.Null(settings);
            Assert.True(service.HasLoadFailure);
        }
        else
        {
            Assert.NotNull(settings);
            Assert.False(service.HasLoadFailure);
            Assert.Equal(234, settings.ItemWidth);
            Assert.Equal(usePortableHome, settings.UsePortableHomeInAppImage);
            Assert.Equal(force, settings.ForcePortableHomeInAppImage);
            Assert.Equal(usePortableHome ? root.GetPath("Home", ".local", "share") : null,
                Environment.GetEnvironmentVariable("XDG_DATA_HOME"));
        }
    }

    private static EnvironmentVariableScope UseDataRoot(TemporaryDirectory root) =>
        new(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
}
