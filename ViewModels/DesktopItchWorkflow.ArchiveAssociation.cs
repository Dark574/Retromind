using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Models.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    private sealed record ArchiveBinding(string Product, string Title, ItchArchiveAssociation Association);

    private static string BindingText(ItchArchiveAssociation association, string? title = null) =>
        ((title ?? association.Title) is { Length: > 0 } name ? name + " · " : "") +
        (association.GameId == null ? T("Itch.Archive.Unassigned", "Without provider association") :
            association.Offer?.DisplayName ?? association.Offer?.Filename ?? T("Itch.Archive.GameOnly", "Game selected, no specific upload"));

    private static async Task<StoreGameRecord?> PickBindingGameAsync(Window owner, IEnumerable<StoreGameRecord> games, string displayName)
    {
        using var picker = new GogPickerDialogViewModel(games, new HashSet<string>(), new Dictionary<string, int>(),
            singleSelection: true, providerId: StoreProviderIds.Itch, providerDisplayName: displayName,
            selectionText: T("Itch.Archive.AssignGame", "Select game"), showTechnicalIds: false);
        var dialog = new GogPickerDialogView { DataContext = picker };
        picker.RequestClose += accepted => dialog.Close(accepted);
        return await dialog.ShowDialog<bool>(owner) ? picker.GetSelectedGames().SingleOrDefault() : null;
    }

    private async Task<ArchiveBinding?> PickArchivedBindingAsync(Window owner, ItchArchiveStore.Entry[] entries, int platform, IReadOnlyList<ArchiveBinding>? pending = null)
    {
        var groups = entries.GroupBy(entry => entry.DisplayProductKey).ToDictionary(group => group.Key, group => group.ToArray());
        var games = groups.Select(group => new StoreGameRecord(StoreProviderIds.Itch, group.Key, group.Value[0].Receipt.Title,
            string.Join(", ", group.Value.Select(entry => entry.Receipt.Platform).Distinct()),
            string.Join(" · ", group.Value.Select(entry => entry.Receipt.DisplayVersion ?? System.IO.Path.GetFileName(entry.Receipt.PackagePath)).Distinct().Take(3))));
        var pendingGroups = (pending ?? []).Where(binding => !groups.ContainsKey(binding.Product))
            .DistinctBy(binding => binding.Product).ToDictionary(binding => binding.Product);
        var game = await PickBindingGameAsync(owner, games.Concat(pendingGroups.Values.Select(binding =>
            new StoreGameRecord(StoreProviderIds.Itch, binding.Product, binding.Title, null, T("Itch.Archive.PendingImport", "Import queued")))),
            T("Itch.Archive.ExistingGames", "itch.io archive"));
        if (game == null) return null;
        if (pendingGroups.TryGetValue(game.StoreGameId, out var queued))
            return queued with { Association = new(queued.Association.GameId, Title: queued.Association.Title) };
        var packages = groups[game.StoreGameId];
        var first = packages.FirstOrDefault(entry => entry.ProductKey == game.StoreGameId) ?? packages[0];
        var gameId = first.Association.GameId;
        if (gameId == null) return new(first.ProductKey, game.Title, new(null));
        var providerTitle = first.Association.Title ?? ItchArchiveMetadata.Label(game.Title);
        if (platform < 0) return new(first.ProductKey, game.Title, new(gameId, Title: providerTitle));
        var variants = packages.Where(entry => entry.Association.GameId == gameId && entry.Association.UploadId != null &&
            (platform < 0 || entry.Receipt.Platform == (platform == 0 ? "linux" : "windows")))
            .DistinctBy(entry => (entry.Association.UploadId, entry.Association.BuildId)).Select(entry =>
                new ItchChoiceDialog.Choice<ItchArchiveAssociation>(entry.Association with { Title = providerTitle }, ArchiveEntryText(entry) + "\n" +
                    (entry.Association.Offer?.DisplayName ?? entry.Association.Offer?.Filename ?? ""))).ToArray();
        var binding = await PickUploadBindingAsync(owner, gameId.Value, providerTitle, variants);
        return new(first.ProductKey, game.Title, binding);
    }

    private async Task<ArchiveBinding?> PickCatalogBindingAsync(Window owner, ItchArchiveStore.Entry[] entries, int platform)
    {
        var snapshot = await LoadAsync(owner);
        if (snapshot == null) return null;
        var game = await PickBindingGameAsync(owner, snapshot.Value.Catalog.Games, "itch.io");
        if (game == null || ItchArchiveMetadata.ProviderId(game.StoreGameId) is not { } gameId ||
            snapshot.Value.Revision != provider!.AccountRevision) return null;
        var providerTitle = ItchArchiveMetadata.Label(game.Title);
        var binding = new ItchArchiveAssociation(gameId, Title: providerTitle);
        if (platform >= 0 && await ShowConfirmDialog(owner, T("Itch.Archive.OfferLookup", "Look up optional upload variants?")))
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                ItchPackageList packages;
                using (BeginBusyCursor(owner))
                    packages = await provider.GetPackagesAsync(gameId, timeout.Token);
                var choices = UploadChoices(packages).Where(choice => choice.Value.Upload.Id > 0 && choice.Value.Platform is ("linux" or "windows") &&
                    (platform < 0 || choice.Value.Platform == (platform == 0 ? "linux" : "windows"))).Select(choice =>
                    new ItchChoiceDialog.Choice<ItchArchiveAssociation>(
                        new(gameId, choice.Value.Upload.Id, choice.Value.Upload.BuildId, ItchArchiveOffer.From(choice.Value.Upload), providerTitle),
                        choice.Label + (choice.Value.Upload.Filename.Length > 0 && choice.Value.Upload.Filename != choice.Value.Upload.Label
                            ? "\n" + choice.Value.Upload.Filename : "") +
                        (choice.Value.Upload.UpdatedAt is { } date ? " · " + date.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : ""), true)).ToArray();
                binding = await PickUploadBindingAsync(owner, gameId, providerTitle, choices);
            }
            catch (ItchException exception) { await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(exception.Failure)); }
            catch (OperationCanceledException) { await ShowInfoDialog(owner, ItchIntegrationViewModel.TextFor(ItchFailure.Offline)); }
        }
        if (snapshot.Value.Revision != provider.AccountRevision) return null;
        var product = entries.FirstOrDefault(entry => entry.ProductKey == game.StoreGameId)?.ProductKey ??
            entries.FirstOrDefault(entry => entry.Association.GameId == gameId)?.ProductKey ?? game.StoreGameId;
        return new(product, game.Title, binding);
    }

    private static async Task<ItchArchiveAssociation> PickUploadBindingAsync(Window owner, long gameId, string? providerTitle,
        IReadOnlyList<ItchChoiceDialog.Choice<ItchArchiveAssociation>> choices)
    {
        var gameOnly = new ItchChoiceDialog.Choice<ItchArchiveAssociation>(new(gameId, Title: providerTitle), T("Itch.Archive.GameOnly", "Game selected, no specific upload"));
        if (choices.Count == 0) return gameOnly.Value;
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.UploadVariant", "Optional upload variant"),
            new[] { gameOnly }.Concat(choices).ToArray(), T("Itch.Archive.Continue", "Continue"), gameOnly,
            new TextBlock { Text = T("Itch.Archive.ConfirmAssignment", "Confirm the association yourself. itch.io has not verified this file."),
                TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        return selected?.Value ?? gameOnly.Value;
    }

    private async Task EditArchiveAssociationAsync(Window owner, ItchArchiveStore store, ItchArchiveStore.Entry entry)
    {
        var settings = Workspace.Settings.Downloads;
        var entries = await Task.Run(() => store.List(settings));
        var association = entry.Association;
        var label = new TextBlock { Text = BindingText(association), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        void Set(ItchArchiveAssociation selected, string? title = null)
        {
            association = selected;
            label.Text = BindingText(selected, title);
        }
        var choice = new ItchChoiceDialog.Choice<ItchArchiveStore.Entry>(entry, ArchiveEntryText(entry));
        var platform = entry.Receipt.Platform == "linux" ? 0 : 1;
        var accepted = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.EditBinding", "Edit provider association"), [choice],
            T("Itch.Archive.Continue", "Continue"), choice, label, extraActions:
            [
                new(T("Itch.Archive.ChooseExisting", "Choose archived game…"), _ => entries.Length > 0, async (window, _) =>
                {
                    if (await PickArchivedBindingAsync(window, entries, platform) is { } selected) Set(selected.Association, selected.Title);
                    return false;
                }, false),
                new(T("Itch.Archive.ChooseCatalog", "Choose itch.io game…"), _ => true, async (window, _) =>
                {
                    if (await PickCatalogBindingAsync(window, entries, platform) is { } selected) Set(selected.Association, selected.Title);
                    return false;
                }, false),
                new(T("Itch.Archive.RemoveBinding", "Remove provider association"), _ => true, (_, _) =>
                {
                    Set(new(null));
                    return Task.FromResult(false);
                }, false)
            ], compactSingleChoice: true);
        if (accepted == null || association == entry.Association) return;
        var merge = association.GameId != null && entries.Any(other => other.ProductKey != entry.ProductKey && other.Association.GameId == association.GameId);
        if (merge && !await ShowConfirmDialog(owner, T("Itch.Archive.ConfirmMerge", "Show this package with the existing game in the archive? Its local identity and existing installations will be preserved."))) return;
        await Task.Run(() => store.SetAssociation(settings, entry, association, merge));
        ArchiveChanged?.Invoke(entry.ProductKey);
    }
}
