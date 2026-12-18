using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Models.Stores;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using Retromind.Views;

namespace Retromind.ViewModels;

internal sealed partial class DesktopItchWorkflow
{
    private static FilePickerFileType ArchiveFileType() => new(T("Itch.Install.Archives", "Supported archives"))
    {
        Patterns = ["*.zip", "*.tar", "*.tar.gz", "*.tgz", "*.tar.bz2", "*.tbz2", "*.tar.xz", "*.txz", "*.7z", "*.rar"]
    };

    private static string ArchiveEntryText(ItchArchiveStore.Entry entry)
    {
        var receipt = entry.Receipt;
        var version = receipt.Evidence.Offer.Version ?? (receipt.BuildId is { } build
            ? string.Format(CultureInfo.CurrentCulture, T("Itch.Install.LocalBuild", "Build ID {0}"), build)
            : T("Itch.Archive.UnknownVersion", "Unknown version"));
        var available = entry.Available
            ? T("Itch.Archive.Available", "Available locally")
            : T("Itch.Archive.Unavailable", "Missing or changed");
        return $"{receipt.Title} · {version} · {(receipt.Platform == "linux" ? "Linux" : "Windows")} · " +
               $"{receipt.Length / (1024d * 1024d):N1} MiB\n{ArchiveOriginText(receipt.Origin)} · {available} · {receipt.ArchivedAt.ToLocalTime():g}";
    }

    private async Task<(bool Proceed, ItchArchiveStore.Entry? Entry)> ChooseArchivedSourceAsync(Window owner, long gameId,
        Func<ItchArchiveStore.Entry, bool>? compatible = null)
    {
        var settings = Workspace.Settings.Downloads;
        if (settings.ItchArchiveIdentity == null)
            return (true, null);
        ItchArchiveStore.Entry[] entries;
        try { entries = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot).List(settings, gameId)); }
        catch (ItchException exception) when (ArchiveOutcome(exception.Failure) is { } problem)
        {
            if (provider != null && ItchButler.IsAvailable)
                return (await ShowConfirmDialog(owner, ArchiveError(problem.Reason) + "\n\n" +
                    T("Itch.Archive.UseOnline", "Look up packages on itch.io")), null);
            await ShowInfoDialog(owner, ArchiveError(problem.Reason));
            return (false, null);
        }

        var choices = entries.Where(entry => compatible?.Invoke(entry) != false)
            .Select(entry => new ItchChoiceDialog.Choice<ItchArchiveStore.Entry?>(entry, ArchiveEntryText(entry), entry.Available)).ToList();
        if (choices.Count == 0)
            return (true, null);
        if (provider != null && ItchButler.IsAvailable)
            choices.Add(new(null, T("Itch.Archive.UseOnline", "Look up packages on itch.io")));
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChoosePackage", "Select an itch.io package"),
            choices, T("Itch.Archive.Continue", "Continue"), choices.FirstOrDefault(choice => choice.Available));
        return (selected != null, selected?.Value);
    }

    private async Task<bool> QueueFromArchiveAsync(Window owner, ItchArchiveStore.Entry entry)
    {
        var receipt = entry.Receipt;
        var archiveGameId = receipt.GameId.ToString(CultureInfo.InvariantCulture);
        var categories = EnumerateArchiveCategories(RootItems, "").ToArray();
        var matches = categories.SelectMany(category => category.Value.Items).Where(item => GameId(item) == archiveGameId).ToArray();
        if (matches.Length > 0)
        {
            var item = matches.Length == 1 ? matches[0] : (await ItchChoiceDialog.ChooseAsync(owner,
                T("Itch.Archive.ChooseItem", "Choose a library item"), matches.Select(item =>
                    new ItchChoiceDialog.Choice<MediaItem>(item, $"{Workspace.FindParentNode(item)?.Name} / {item.Title}")).ToArray(),
                T("Itch.Archive.Continue", "Continue")))?.Value;
            if (item == null)
                return false;
            if (CanReplace(item))
                return await QueueReplacementCoreAsync(item, owner, CancellationToken.None, entry);
            if (ShouldOfferInstall(item))
                return await QueueInstallCoreAsync(item, owner, entry);
            await ShowInfoDialog(owner, T("Itch.Archive.ItemUnavailable", "The linked library item cannot currently be installed or replaced."));
            return false;
        }

        if (categories.Length == 0)
        {
            await ShowInfoDialog(owner, T("Itch.Archive.NoCategory", "Create a library category before adding this archived game."));
            return false;
        }
        var category = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.ChooseCategory", "Add archived game to a library category"),
            categories, T("Itch.Archive.Continue", "Continue"), details: new TextBlock { Text = ArchiveEntryText(entry) });
        if (category == null)
            return false;
        var newItem = CreateItem(new StoreGameRecord(StoreProviderIds.Itch, archiveGameId, receipt.Title,
            receipt.Platform == "linux" ? "Linux" : "Windows", receipt.Evidence.Offer.Version));
        return await QueueInstallCoreAsync(newItem, owner, entry, category.Value);
    }

    private static IEnumerable<ItchChoiceDialog.Choice<MediaNode>> EnumerateArchiveCategories(IEnumerable<MediaNode> nodes, string prefix)
    {
        foreach (var node in nodes)
        {
            var label = prefix + node.Name;
            yield return new(node, label);
            foreach (var child in EnumerateArchiveCategories(node.Children, label + " / "))
                yield return child;
        }
    }

    private async Task<bool> ImportArchivePackagesAsync(Window owner, ItchArchiveStore store)
    {
        var settings = Workspace.Settings.Downloads;
        var target = await Task.Run(() => store.Current(settings));
        var entries = await Task.Run(() => store.List(settings));
        var portable = Workspace.Settings.PreferPortableLaunchPaths;
        var provider = StorageProvider ?? owner.StorageProvider;
        var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            SuggestedStartLocation = await provider.TryGetFolderFromPathAsync(GameArchiveConfiguration.Resolve(target.Path, AppPaths.DataRoot)),
            Title = T("Itch.Archive.Import", "Import existing packages"), AllowMultiple = true,
            FileTypeFilter = [ArchiveFileType(), FilePickerFileTypes.All]
        });
        var queued = false;
        foreach (var file in files)
        {
            if (!owner.IsVisible)
                break;
            try
            {
                if (file.TryGetLocalPath() is not { } path)
                    throw new ItchException(ItchFailure.LocalSourceUnavailable);
                var captured = await Task.Run(() => ItchLocalPackageSource.Capture(AppPaths.DataRoot, path, portable));
                var folder = await Task.Run(() => store.Open(target, settings).Path);
                queued |= await ConfirmArchiveImportAsync(owner, target, entries, captured, path, folder);
            }
            catch (ItchException exception)
            {
                await ShowInfoDialog(owner, ArchiveOutcome(exception.Failure) is { } problem
                    ? ArchiveError(problem.Reason) : ItchIntegrationViewModel.TextFor(exception.Failure));
            }
        }
        return queued;
    }

    private async Task<bool> ConfirmArchiveImportAsync(Window owner, ItchArchiveTarget target, ItchArchiveStore.Entry[] entries,
        ItchLocalPackageSource source, string path, string folder)
    {
        var title = new TextBox { MaxLength = 200 };
        var gameId = new TextBox { MaxLength = 19 };
        var uploadId = new TextBox { MaxLength = 19 };
        var buildId = new TextBox { MaxLength = 19 };
        var version = new TextBox { MaxLength = 200 };
        var platform = new ComboBox { ItemsSource = new[] { "Linux", "Windows" } };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var inside = StoreMutationSafety.Contains(folder, path);
        var options = entries.Select(entry => entry.Receipt).DistinctBy(entry => (entry.GameId, entry.UploadId, entry.BuildId, entry.Platform))
            .Select(entry => new ItchChoiceDialog.Choice<ItchArchiveReceipt>(entry,
                $"{entry.Title} · {entry.GameId}/{entry.UploadId} · {entry.Platform} · {entry.BuildId?.ToString(CultureInfo.InvariantCulture) ?? entry.Evidence.Offer.Version}")).ToArray();
        var suggestion = new ComboBox { ItemsSource = options.Select(option => option.Label).ToArray() };
        suggestion.SelectionChanged += (_, _) =>
        {
            if (suggestion.SelectedIndex < 0)
                return;
            var selected = options[suggestion.SelectedIndex].Value;
            title.Text = selected.Title;
            gameId.Text = selected.GameId.ToString(CultureInfo.InvariantCulture);
            uploadId.Text = selected.UploadId.ToString(CultureInfo.InvariantCulture);
            buildId.Text = selected.BuildId?.ToString(CultureInfo.InvariantCulture);
            version.Text = selected.Evidence.Offer.Version;
            platform.SelectedIndex = selected.Platform == "linux" ? 0 : 1;
        };
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 4, ColumnSpacing = 8 };
        void AddField(string label, Control field)
        {
            var row = fields.RowDefinitions.Count;
            fields.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var text = new TextBlock { Text = label, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            Avalonia.Automation.AutomationProperties.SetName(field, label);
            Grid.SetRow(text, row);
            Grid.SetRow(field, row);
            Grid.SetColumn(field, 1);
            fields.Children.Add(text);
            fields.Children.Add(field);
        }
        if (options.Length > 0)
            AddField(T("Itch.Archive.Suggestion", "Existing association"), suggestion);
        AddField(T("Itch.Archive.ImportTitle", "Game title"), title);
        AddField(T("Itch.Archive.ImportGameId", "Game ID"), gameId);
        AddField(T("Itch.Archive.ImportUploadId", "Upload ID"), uploadId);
        AddField(T("Itch.Archive.ImportBuild", "Build ID (optional)"), buildId);
        AddField(T("Itch.Archive.ImportVersion", "Version (optional)"), version);
        AddField(T("Itch.Archive.ImportPlatform", "Platform"), platform);
        var mode = inside
            ? T("Itch.Archive.Adopt", "Register this package at its current archive path.")
            : T("Itch.Archive.Copy", "Copy this package into the archive and keep the original file.");
        var details = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new TextBlock { Text = mode + "\n" + T("Itch.Archive.ConfirmAssignment",
                    "Confirm the association yourself. itch.io has not verified this file."), TextWrapping = TextWrapping.Wrap },
                fields, error
            }
        };
        var choice = new ItchChoiceDialog.Choice<string>(path, Path.GetFileName(path));
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.Import", "Import existing packages"), [choice],
            T("Itch.Archive.ConfirmImport", "Confirm association and queue"), choice, details, _ =>
            {
                var gameTitle = ItchArchiveMetadata.Label(title.Text);
                var versionLabel = ItchArchiveMetadata.Label(version.Text);
                long? build = ReadId(buildId.Text, out var parsedBuild) ? parsedBuild : null;
                if (gameTitle == null || !ReadId(gameId.Text, out var game) || !ReadId(uploadId.Text, out var upload) ||
                    (!string.IsNullOrWhiteSpace(buildId.Text) && build == null) ||
                    (!string.IsNullOrWhiteSpace(version.Text) && versionLabel == null) || platform.SelectedIndex < 0)
                {
                    error.Text = T("Itch.Archive.InvalidAssignment", "Enter a game title, valid game and upload IDs, and select a platform.");
                    return Task.FromResult(false);
                }
                var os = platform.SelectedIndex == 0 ? "linux" : "windows";
                var offer = new ItchArchiveOffer(ItchArchiveMetadata.Label(Path.GetFileName(path)), null, null, versionLabel, null);
                var plan = new ItchDownloadPlan(0, Guid.Empty, upload, build, Guid.Empty, 0, 0, 0, null,
                    SharedStagingOnly: true, LocalSource: source, Archive: new(target, gameTitle, offer, Only: true, Import: true));
                var key = "itch_import_" + StoreInstallationReceipt.Hash(source.Path);
                if (downloads.Enqueue(key, DownloadStore.Itch, DownloadKind.OfflineInstaller, platform: os,
                        storeGameId: game.ToString(CultureInfo.InvariantCulture), itch: plan))
                    return Task.FromResult(true);
                error.Text = T("Itch.Archive.QueueUnavailable", "The archive order could not be queued. Check for an existing order in the Download Manager.");
                return Task.FromResult(false);
            });
        return selected != null;

        static bool ReadId(string? value, out long id) =>
            long.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;
    }
}
