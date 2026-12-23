using Avalonia.Controls;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.Services.Stores.Gog;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class GogArchiveColumnWidthTests
{
    [Theory]
    [InlineData(null)]
    [InlineData(new double[] { 0.30, 0.12, 0.12, 0.13, 0.20, 0.13 })]
    [InlineData(new double[] { 0.60, 0.01, 0.01, 0.11, 0.15, 0.12 })]
    public async Task GameArchiveWidthsArePreservedUntilAnExplicitResize(double[]? saved)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var settings = new AppSettings
        {
            GogArchiveOverviewColumnWidths = saved,
            GogArchiveImportColumnWidths = [0.15, 0.4, 0.25, 0.1, 0.1]
        };
        var scheduled = 0;
        using var model = CreateModel(api, settings, () => scheduled++);
        var import = model.ImportColumns.GetWidths(includeFolder: true);
        var ignored = model.IgnoredColumns.GetWidths(includeFolder: true);
        if (saved != null)
            Assert.Equal(saved, model.GameArchiveColumns.GetWidths(false, gameArchive: true).Select(width => width.Value));

        model.CompleteGameArchiveColumnResize();
        Assert.Equal(0, scheduled);
        Assert.Equal(saved, settings.GogArchiveOverviewColumnWidths);
        var adjusted = new[] { 145, 62, 70, 53, 78, 62 }.Select(width => Star(width)).ToArray();
        model.GameArchiveColumns.SetWidths(adjusted, false, gameArchive: true);
        model.CompleteGameArchiveColumnResize();
        Assert.Equal(1, scheduled);
        Assert.Equal(import, model.ImportColumns.GetWidths(true));
        Assert.Equal(ignored, model.IgnoredColumns.GetWidths(true));
        Assert.Equal([0.15, 0.4, 0.25, 0.1, 0.1], settings.GogArchiveImportColumnWidths);
        model.CompleteGameArchiveColumnResize();
        Assert.Equal(1, scheduled);
        await new SettingsService().SaveAsync(settings);
        var reloaded = await new SettingsService().LoadAsync();
        using var reopened = CreateModel(api, reloaded, () => scheduled++);
        Assert.Equal(settings.GogArchiveOverviewColumnWidths,
            reopened.GameArchiveColumns.GetWidths(false, gameArchive: true).Select(width => width.Value));
        reopened.CompleteGameArchiveColumnResize();
        Assert.Equal(1, scheduled);
        Assert.Empty(api.RequestPaths);
    }

    [Fact]
    public async Task PersistsEachLayoutOnlyWhenTheResizeFinishesAndReloadsBothLayouts()
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        var service = new SettingsService();
        var settings = await service.LoadAsync();
        var scheduled = 0;
        using var model = CreateModel(api, settings, () => scheduled++);

        model.CompleteColumnResize(isImport: false);
        model.CompleteColumnResize(isImport: true);
        Assert.Equal(0, scheduled);
        Assert.Equal(Star(2.7), model.ImportColumns.Installer);
        Assert.Equal(Star(1.6), model.ArchiveColumns.Status);

        model.ArchiveColumns.Installer = Star(290);
        model.ArchiveColumns.Kind = Star(60);
        model.ArchiveColumns.Product = Star(50);
        model.ArchiveColumns.Status = Star(100);
        Assert.Null(settings.GogArchiveOverviewColumnWidths);
        Assert.Equal(0, scheduled);
        model.CompleteColumnResize(isImport: false);
        Assert.NotNull(settings.GogArchiveOverviewColumnWidths);
        Assert.Equal([0.58, 0.12, 0.1, 0.2], settings.GogArchiveOverviewColumnWidths);
        Assert.Null(settings.GogArchiveImportColumnWidths);
        model.CompleteColumnResize(isImport: false);
        Assert.Equal(1, scheduled);

        model.ImportColumns.Folder = Star(120);
        model.ImportColumns.Installer = Star(320);
        model.ImportColumns.Product = Star(200);
        model.ImportColumns.Kind = Star(80);
        model.ImportColumns.Status = Star(80);
        Assert.Equal(1, scheduled);
        model.CompleteColumnResize(isImport: true);
        Assert.Equal(2, scheduled);
        Assert.NotNull(settings.GogArchiveImportColumnWidths);
        Assert.Equal([0.15, 0.4, 0.25, 0.1, 0.1], settings.GogArchiveImportColumnWidths);
        Assert.Equal([0.58, 0.12, 0.1, 0.2], settings.GogArchiveOverviewColumnWidths);

        await service.SaveAsync(settings);
        var reloaded = await new SettingsService().LoadAsync();
        using var reopened = CreateModel(api, reloaded, () => scheduled++);
        Assert.Equal(Star(0.58), reopened.ArchiveColumns.Installer);
        Assert.Equal(Star(0.12), reopened.ArchiveColumns.Kind);
        Assert.Equal(Star(0.1), reopened.ArchiveColumns.Product);
        Assert.Equal(Star(0.2), reopened.ArchiveColumns.Status);
        Assert.Equal(Star(0.15), reopened.ImportColumns.Folder);
        Assert.Equal(Star(0.4), reopened.ImportColumns.Installer);
        Assert.Equal(Star(0.25), reopened.ImportColumns.Product);
        Assert.Equal(Star(0.1), reopened.ImportColumns.Kind);
        Assert.Equal(Star(0.1), reopened.ImportColumns.Status);
        Assert.Equal(2, scheduled);
        Assert.Empty(api.RequestPaths);
    }

    [Theory]
    [InlineData("[0,0.25,0.25,0.5]")]
    [InlineData("[-1,0.4,0.4,0.2]")]
    [InlineData("[0.5,0.25,0.25]")]
    [InlineData("[0.4,0.4,0.4,0.4]")]
    [InlineData("[1e400,0.4,0.4,0.2]")]
    [InlineData("[\"NaN\",0.4,0.4,0.2]")]
    [InlineData("[null,0.4,0.4,0.2]")]
    [InlineData("{\"game\":0.5}")]
    public async Task InvalidOverviewWidthsKeepTheDefaultsAndPreserveTheImportLayoutAndOtherSettings(string widths)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null));
        using var api = new GogArchiveInventoryTests.Fixture([], [], signedIn: false);
        root.CreateFile(SettingsService.FileName,
            $$"""{"ItemWidth":231,"GogArchiveOverviewColumnWidths":{{widths}},"GogArchiveImportColumnWidths":[0.15,0.4,0.25,0.1,0.1]}""");
        var service = new SettingsService();
        var settings = await service.LoadAsync();
        Assert.False(service.HasLoadFailure);
        Assert.Equal(231, settings.ItemWidth);
        using var model = CreateModel(api, settings, () => throw new InvalidOperationException("Loading widths must not save settings."));

        Assert.Equal(Star(2), model.ArchiveColumns.Installer);
        Assert.Equal(Star(0.75), model.ArchiveColumns.Kind);
        Assert.Equal(Star(1), model.ArchiveColumns.Product);
        Assert.Equal(Star(1.6), model.ArchiveColumns.Status);
        Assert.Equal(Star(0.15), model.ImportColumns.Folder);
        Assert.Equal(Star(0.4), model.ImportColumns.Installer);
    }

    private static GogArchiveInventoryViewModel CreateModel(GogArchiveInventoryTests.Fixture api, AppSettings settings, Action save) =>
        new(api.Inventory, () => settings.Downloads, () => Task.FromResult<string?>(null), _ => Task.FromResult(false),
            profileSettings: settings, saveProfileSettings: save);

    private static GridLength Star(double value) => new(value, GridUnitType.Star);
}
