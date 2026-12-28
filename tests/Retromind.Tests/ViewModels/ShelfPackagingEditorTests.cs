using System.Collections.ObjectModel;
using Avalonia.Media;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Services.GameSystems;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views.Shelf;

namespace Retromind.Tests.ViewModels;

public sealed class ShelfPackagingEditorTests
{
    [Fact]
    public async Task DraftResolvesEveryFieldFromItsOwnSourceWithoutChangingTheTree()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var item = new MediaItem("Dreamcast") { GameSystemId = "sega.dreamcast" };
            var origin = new MediaNode("Origin") { Items = [item], ShelfPackaging = new(Orientation: "portrait") };
            var parent = new MediaNode("Parent") { Children = [origin], ShelfPackaging = new(Thickness: .22), ShelfBoard = new("oak") };
            var other = new MediaNode("Other") { GameSystemId = "nintendo.game-boy" };
            var roots = new ObservableCollection<MediaNode> { parent, other };
            var preferences = new DesktopShelfPreferences(() => roots, new() { Board = new("white") });

            var draft = new ShelfPackagingEditor(preferences, item: item, systemId: () => item.GameSystemId);
            var active = draft.Resolve(ShelfPackageKind.Carton);
            Assert.Equal(ShelfPackageKind.Jewel, active.Kind);
            Assert.Equal(ShelfSourceKind.GameSystem, active.Model.Source.Kind);
            Assert.Equal("#3575B4", active.PlasticColor);
            Assert.Equal(new(ShelfSourceKind.Category, "Origin"), active.Orientation.Source);
            Assert.Equal(new(ShelfSourceKind.Category, "Parent"), active.Depth.Source);

            draft.ChooseColor("#3575b4");
            draft.Format = Option(draft.Formats, "model");
            draft.ThicknessSource = Option(draft.Sources, "model");
            var proposed = draft.BuildPatch().ApplyTo(item.ShelfPackaging);
            Assert.Equal(new(PlasticColor: "#3575B4", Orientation: "default", UseModelThickness: true), proposed);
            Assert.Null(item.ShelfPackaging);
            var preview = draft.Resolve(ShelfPackageKind.Carton);
            Assert.Equal(ShelfPackageFormat.Default, preview.Format);
            Assert.True(preview.UseModelThickness);
            Assert.Equal(.066f, ShelfPackageModel.Resolve(new ShelfArtwork(ShelfPackageKind.Jewel).WithResolution(preview, true)).Size.Z);

            item.ShelfPackaging = proposed;
            draft.ColorSource = Option(draft.Sources, "model");
            item.ShelfPackaging = draft.BuildPatch().ApplyTo(item.ShelfPackaging);
            Assert.True(item.ShelfPackaging!.UseModelColor);
            Assert.Equal(Color.Parse("#C4D8E0"), ShelfPackageModel.Resolve(ShelfArtwork.For(item, preferences, false)).Shell);

            item.GameSystemId = null;
            origin.Items.Remove(item);
            other.Items.Add(item);
            preferences.NotifyTreeChanged();
            var moved = preferences.PackagingFor(item);
            Assert.Equal(ShelfPackageKind.Universal, moved.Kind);
            Assert.Equal(ShelfPackageFormat.Default, moved.Format);
            Assert.True(moved.UseModelColor && moved.UseModelThickness);

            var restore = new ShelfPackagingEditor(preferences, item: item, systemId: () => item.GameSystemId);
            restore.ColorSource = Option(restore.Sources, "inherit");
            restore.ThicknessSource = Option(restore.Sources, "inherit");
            restore.Format = Option(restore.Formats, "inherit");
            item.ShelfPackaging = restore.BuildPatch().ApplyTo(item.ShelfPackaging);
            Assert.Null(item.ShelfPackaging);
            Assert.Equal(ShelfPackageFormat.Square, preferences.PackagingFor(item).Format);

            var category = new ShelfPackagingEditor(preferences, category: origin);
            Assert.Equal("oak", preferences.ResolveBoard(origin, category.CategoryDraft().Board).Value?.Kind);
            category.Board = category.Boards.Single(choice => choice.Value?.Kind == "none");
            category.OriginalPreference = category.OriginalChoices.Single(choice => choice.Value == false);
            var categoryDraft = category.CategoryDraft();
            Assert.Equal("none", preferences.ResolveBoard(origin, categoryDraft.Board).Value?.Kind);
            Assert.False(preferences.PackagingFor(origin, categoryDraft, null).PreferOriginal);
            Assert.Null(origin.ShelfBoard);
            Assert.Null(origin.ShelfPreferOriginal);
        });
    }

    [Fact]
    public async Task ModelThicknessKeepsBookPagesAndStoredColorSurvivesMaterialChanges()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var item = new MediaItem("Book") { ShelfPackaging = new(Kind: "hardcover", PlasticColor: "#153586", UseModelThickness: true) };
            ShelfArtwork.SetPreview(item, new(ShelfPackageKind.Hardcover, Thickness: .34, Pages: 300, Box: "/original-box.png"));
            var root = new MediaNode("Books") { Items = [item], ShelfPackaging = new(Thickness: .27) };
            var prefs = new DesktopShelfPreferences(() => [root], null);
            var art = ShelfArtwork.For(item, prefs, false);
            Assert.Equal("/original-box.png", art.Box);
            var book = ShelfPackageModel.Resolve(art);
            Assert.InRange(book.Size.Z, .118f, .12f);
            Assert.NotEqual(Color.Parse("#153586"), book.Shell);

            var draft = new ShelfPackagingEditor(prefs, item: item);
            draft.Model = Option(draft.Models, "dvd");
            item.ShelfPackaging = draft.BuildPatch().ApplyTo(item.ShelfPackaging);
            Assert.Equal("#153586", item.ShelfPackaging!.PlasticColor);
            Assert.Equal(Color.Parse("#153586"), ShelfPackageModel.Resolve(ShelfArtwork.For(item, prefs, false)).Shell);
            root.ShelfPreferOriginal = false;
            Assert.Null(ShelfArtwork.For(item, prefs, false).Box);
            Assert.Equal("/original-box.png", ShelfArtwork.For(item, prefs, true).Box);
        });
    }

    [Fact]
    public async Task BulkColorWriteAndRestartPreserveTwoHundredIndependentRecords()
    {
        using var temp = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));
        var storage = new MediaDataService();
        var children = Enumerable.Range(0, 5).Select(group => new MediaNode($"Origin {group}")
        {
            GameSystemId = GameSystemCatalog.All[group].Id,
            Items = new ObservableCollection<MediaItem>(Enumerable.Range(0, 40).Select(i =>
                new MediaItem($"Game {group}/{i}")
                {
                    ShelfPackaging = new(ShelfIds.Store(ShelfSystemPackaging.Models[i % 11]), i % 2 == 0 ? "#327851" : null,
                        (.04 + i * .005), ShelfIds.Store((ShelfPackageFormat)(i % 4)), UseModelColor: i % 5 == 1)
                }))
        }).ToArray();
        var unaffected = new MediaItem("Outside selection") { ShelfPackaging = new("dvd", "#123456", .19, "square") };
        var roots = new ObservableCollection<MediaNode>
        {
            new("Games") { Children = new(children), Items = [unaffected] }
        };
        var original = children.SelectMany(node => node.Items).ToDictionary(item => item.Id, item => item.ShelfPackaging!);
        await storage.SaveJsonAsync(storage.Serialize(roots));

        Task? run = null;
        await AvaloniaTestDispatcher.InvokeAsync(_ => { run = EditAsync(); });
        await run!;

        async Task EditAsync()
        {
            var tracker = new LibraryChangeTracker(storage, (_, _) => { }, null, null, null);
            tracker.Initialize(roots);
            try
            {
                var publications = 0;
                var visuals = 0;
                tracker.LibraryPublished += (_, _) => publications++;
                tracker.ShelfAppearanceChanged += () => visuals++;
                var selection = children.SelectMany(node => node.Items).ToArray();
                var preferences = new DesktopShelfPreferences(() => roots, null);
                var vm = new BulkEditMediaViewModel(selection.Length, roots);
                vm.SetShelfSelection(preferences, selection);
                Assert.False(vm.ApplyCommand.CanExecute(null));
                Assert.All(selection, item => Assert.Same(original[item.Id], item.ShelfPackaging));
                Assert.True(await tracker.CommitShelfEditAsync(() => new(new Dictionary<MediaItem, ShelfPackaging?>())));
                Assert.Equal(0, publications);

                vm.ShelfEditor!.ChooseColor("#D39059");
                vm.ApplyCommand.Execute(null);
                var patch = Assert.IsType<MediaBulkEditPatch>(vm.ResultPatch);
                Assert.True(await tracker.CommitShelfEditAsync(() => new(selection.ToDictionary(item => item,
                    item => patch.ShelfPackaging.ApplyTo(item.ShelfPackaging)))));
                Assert.Equal(1, publications);
                Assert.Equal(1, visuals);
                await CheckRestart("#D39059", unaffected.ShelfPackaging);

                var inherit = new ShelfPackagingPatch(Color: new(ShelfFieldAction.Inherit));
                Assert.True(await tracker.CommitShelfEditAsync(() => new(selection.ToDictionary(item => item,
                    item => inherit.ApplyTo(item.ShelfPackaging)))));
                Assert.Equal(2, publications);
                Assert.Equal(2, visuals);
                await CheckRestart(null, unaffected.ShelfPackaging);

                Directory.CreateDirectory(temp.GetPath("retromind_tree.tmp"));
                var exception = await Record.ExceptionAsync(() => tracker.CommitShelfEditAsync(() => new(selection.ToDictionary(
                    item => item, item => patch.ShelfPackaging.ApplyTo(item.ShelfPackaging)))));
                Assert.True(exception is IOException or UnauthorizedAccessException);
                Assert.All(selection, item => Assert.Null(item.ShelfPackaging!.PlasticColor));
                Assert.Equal(2, visuals);
                await CheckRestart(null, unaffected.ShelfPackaging);
            }
            finally
            {
                tracker.StopTracking();
            }
        }

        async Task CheckRestart(string? color, ShelfPackaging? outside)
        {
            var loaded = await new MediaDataService().LoadAsync();
            Assert.Equal(outside, loaded[0].Items.Single().ShelfPackaging);
            var selected = loaded[0].Children.SelectMany(node => node.Items).ToArray();
            Assert.Equal(200, selected.Length);
            Assert.All(selected, item => Assert.Equal(original[item.Id] with { PlasticColor = color, UseModelColor = false },
                item.ShelfPackaging));
        }
    }

    private static ShelfSettingChoice Option(IReadOnlyList<ShelfSettingChoice> choices, string id)
        => choices.Single(choice => choice.Id == id);
}
