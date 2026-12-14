using Retromind.Models.Stores;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class GogPickerDialogViewModelTests
{
    [Fact]
    public void BulkSelection_SelectsEveryNewFilteredGame()
    {
        StoreGameRecord[] games =
        [
            new("gog", "1", "First", "Windows", null),
            new("gog", "2", "Already imported", "Windows", null),
            new("gog", "3", "Third", "Linux", null)
        ];
        using var viewModel = new GogPickerDialogViewModel(
            games,
            new HashSet<string> { "2" },
            new Dictionary<string, int>());

        Assert.False(viewModel.ShowCollectionFilter);
        viewModel.SelectAllFilteredCommand.Execute(null);

        Assert.Equal(2, viewModel.SelectedCount);
        Assert.Equal(
            ["1", "3"],
            viewModel.GetSelectedGames().Select(game => game.StoreGameId).ToArray());
    }

    [Fact]
    public void ItchCollectionFilterKeepsSelectionsAndBulkCommandsAffectOnlyShownGames()
    {
        var firstCollection = new StoreGameCollection(10, "First collection", false);
        var secondCollection = new StoreGameCollection(20, "Second collection", true);
        StoreGameRecord[] games =
        [
            new("itch", "1", "A in first", null, null) { Collections = [firstCollection] },
            new("itch", "2", "B in second", null, null) { Collections = [secondCollection] },
            new("itch", "3", "C in both", null, null) { Collections = [firstCollection, secondCollection] },
            new("itch", "4", "D owned only", null, null) { Availability = StoreGameAvailability.Owned },
            new("itch", "5", "E already imported", null, null) { Collections = [firstCollection] }
        ];
        using var picker = new GogPickerDialogViewModel(games, new HashSet<string> { "5" }, new Dictionary<string, int>(),
            providerId: StoreProviderIds.Itch, providerDisplayName: "itch.io");
        var all = picker.CollectionFilters[0];
        var first = Assert.Single(picker.CollectionFilters, option => option.CollectionId == 10);
        var second = Assert.Single(picker.CollectionFilters, option => option.CollectionId == 20);
        Assert.True(picker.ShowCollectionFilter);
        Assert.Null(all.CollectionId);
        Assert.Same(all, picker.SelectedCollectionFilter);
        Assert.Equal(["1", "2", "3", "4", "5"], picker.FilteredGames.Select(game => game.StoreGameId));
        Assert.Empty(picker.GetSelectedGames());
        Assert.False(picker.ApplyCommand.CanExecute(null));

        Assert.Single(picker.FilteredGames, game => game.StoreGameId == "4").IsSelected = true;
        picker.SelectedCollectionFilter = first;
        Assert.Equal(["1", "3", "5"], picker.FilteredGames.Select(game => game.StoreGameId));
        picker.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(["1", "3", "4"], picker.GetSelectedGames().Select(game => game.StoreGameId));

        picker.SelectedCollectionFilter = second;
        Assert.Equal(["2", "3"], picker.FilteredGames.Select(game => game.StoreGameId));
        Assert.True(Assert.Single(picker.FilteredGames, game => game.StoreGameId == "3").IsSelected);
        picker.SelectAllFilteredCommand.Execute(null);
        Assert.Equal(["1", "2", "3", "4"], picker.GetSelectedGames().Select(game => game.StoreGameId));
        picker.ClearFilteredSelectionCommand.Execute(null);
        Assert.Equal(["1", "4"], picker.GetSelectedGames().Select(game => game.StoreGameId));

        bool? accepted = null;
        picker.RequestClose += result => accepted = result;
        picker.SelectedCollectionFilter = all;
        Assert.Equal(5, picker.FilteredCount);
        Assert.Null(accepted);
        picker.ApplyCommand.Execute(null);
        Assert.True(accepted);
        Assert.Equal(["1", "4"], picker.GetSelectedGames().Select(game => game.StoreGameId));
    }

    [Fact]
    public void ItchOwnedAndBundlesFilterUsesAvailabilityAndKeepsHiddenSelections()
    {
        var collection = new StoreGameCollection(10, "Collection", false);
        StoreGameRecord[] games =
        [
            new("itch", "1", "A owned", null, null) { Availability = StoreGameAvailability.Owned },
            new("itch", "2", "B owned in collection", null, null)
            {
                Availability = StoreGameAvailability.Owned | StoreGameAvailability.InCollection,
                Collections = [collection]
            },
            new("itch", "3", "C unclaimed bundle title", null, null) { Availability = StoreGameAvailability.UnclaimedBundle },
            new("itch", "4", "D free in collection", null, null)
            {
                Availability = StoreGameAvailability.Free | StoreGameAvailability.InCollection,
                Collections = [collection]
            },
            new("itch", "5", "E paid in collection", null, null)
            {
                Availability = StoreGameAvailability.InCollection,
                Collections = [collection]
            }
        ];
        using var picker = new GogPickerDialogViewModel(games, new HashSet<string>(), new Dictionary<string, int>(),
            providerId: StoreProviderIds.Itch, providerDisplayName: "itch.io");
        var all = picker.CollectionFilters[0];
        var ownedAndBundles = picker.CollectionFilters[1];
        Assert.True(picker.ShowCollectionFilter);
        Assert.Same(all, picker.SelectedCollectionFilter);
        Assert.True(ownedAndBundles.OwnedAndBundlesOnly);
        Assert.Equal(collection.Id, picker.CollectionFilters[2].CollectionId);
        Assert.Equal(["1", "2", "3", "4", "5"], picker.FilteredGames.Select(game => game.StoreGameId));

        Assert.Single(picker.FilteredGames, game => game.StoreGameId == "4").IsSelected = true;
        picker.SelectedCollectionFilter = ownedAndBundles;
        Assert.Equal(["1", "2", "3"], picker.FilteredGames.Select(game => game.StoreGameId));
        Assert.Equal("4", Assert.Single(picker.GetSelectedGames()).StoreGameId);

        picker.SelectAllFilteredCommand.Execute(null);
        picker.SelectedCollectionFilter = all;
        Assert.Equal(["1", "2", "3", "4"], picker.GetSelectedGames().Select(game => game.StoreGameId));
    }

    [Fact]
    public void SingleSelection_SelectingAnotherGameClearsPreviousSelection()
    {
        StoreGameRecord[] games =
        [
            new("gog", "1", "First", "Windows", null),
            new("gog", "2", "Second", "Windows", null)
        ];
        using var viewModel = new GogPickerDialogViewModel(
            games,
            new HashSet<string>(),
            new Dictionary<string, int>(),
            singleSelection: true);

        viewModel.FilteredGames[0].IsSelected = true;
        viewModel.FilteredGames[1].IsSelected = true;

        var selected = Assert.Single(viewModel.GetSelectedGames());
        Assert.Equal("2", selected.StoreGameId);
        Assert.Equal(1, viewModel.SelectedCount);
        Assert.False(viewModel.ShowBulkSelectionActions);
        Assert.False(viewModel.ShowOnlyNewInNodeFilter);
    }
}
