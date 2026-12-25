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
using Retromind.Resources;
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
        var version = receipt.Origin == ItchArchiveOrigin.Wharf
            ? GameArchiveStrings.FormatItchOfferVersion(entry.ManualVersion ?? entry.ProviderVersion, entry.DisplayBuild)
            : GameArchiveStrings.FormatItchVersion(entry.ManualVersion, entry.ProviderVersion, entry.DisplayBuild);
        var available = entry.Available
            ? T("Itch.Archive.Available", "Available locally")
            : T("Itch.Archive.Unavailable", "Missing or changed");
        return $"{receipt.Title} · {version} · {ItchPlatform.Label(receipt.Platform)} · " +
               $"{receipt.Length / (1024d * 1024d):N1} MiB\n{ArchiveOriginText(receipt.Origin)} · {available} · {receipt.ArchivedAt.ToLocalTime():g}";
    }

    private async Task<(bool Proceed, ItchArchiveStore.Entry? Entry)> ChooseArchivedSourceAsync(Window owner, string product,
        Func<ItchArchiveStore.Entry, bool>? compatible = null, bool allowOnline = true, bool allowLocalReplacement = false,
        Func<IReadOnlyList<ItchArchiveStore.Entry>, ItchArchiveStore.Entry?>? preferred = null)
    {
        var settings = Workspace.Settings.Downloads;
        if (settings.GameArchiveDisabled || settings.ItchArchiveIdentity == null)
            return (allowOnline || allowLocalReplacement, null);
        ItchArchiveStore.Entry[] entries;
        try { entries = await Task.Run(() => new ItchArchiveStore(AppPaths.DataRoot).ListProduct(settings, product, includeAssociated: true)); }
        catch (ItchException exception) when (ArchiveOutcome(exception.Failure) is { } problem)
        {
            if (allowLocalReplacement && (!allowOnline || provider == null || !ItchButler.IsAvailable))
                return (await ShowConfirmDialog(owner, ArchiveError(problem.Reason) + "\n\n" +
                    T("Itch.Archive.UseLocal", "Choose a local package instead?")), null);
            if (allowOnline && provider != null && ItchButler.IsAvailable)
                return (await ShowConfirmDialog(owner, ArchiveError(problem.Reason) + "\n\n" +
                    T("Itch.Archive.UseOnline", "Look up packages on itch.io")), null);
            await ShowInfoDialog(owner, ArchiveError(problem.Reason));
            return (false, null);
        }

        var choices = entries.Where(entry => compatible?.Invoke(entry) != false)
            .Select(entry => new ItchChoiceDialog.Choice<ItchArchiveStore.Entry?>(entry, ArchiveEntryText(entry), entry.Available)).ToList();
        if (choices.Count == 0)
        {
            if (!allowOnline && !allowLocalReplacement) await ShowInfoDialog(owner, T("Itch.Archive.Unavailable", "Missing or changed"));
            return (allowOnline || allowLocalReplacement, null);
        }
        if (allowOnline && provider != null && ItchButler.IsAvailable)
            choices.Add(new(null, T("Itch.Archive.UseOnline", "Look up packages on itch.io")));
        else if (allowLocalReplacement)
            choices.Add(new(null, T("Itch.Install.LocalPackage", "Install local package…")));
        var recommended = preferred?.Invoke(entries);
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Install.ChoosePackage", "Select an itch.io package"),
            choices, T("Itch.Archive.Continue", "Continue"), choices.FirstOrDefault(choice => choice.Available && recommended != null && choice.Value == recommended) ??
            choices.FirstOrDefault(choice => choice.Available));
        return (selected != null, selected?.Value);
    }

    private async Task<bool> QueueFromArchiveAsync(Window owner, ItchArchiveStore.Entry entry)
    {
        var receipt = entry.Receipt;
        var product = receipt.ProductKey;
        var categories = EnumerateArchiveCategories(RootItems, "").ToArray();
        var matches = categories.SelectMany(category => category.Value.Items).Where(item => ProductKey(item) == product).ToArray();
        if (matches.Length == 0 && entry.Association.GameId is { } associated)
            matches = categories.SelectMany(category => category.Value.Items)
                .Where(item => GameId(item) == associated.ToString(CultureInfo.InvariantCulture)).ToArray();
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
        var platform = ItchPlatform.Label(receipt.Platform);
        var newItem = ItchArchiveMetadata.IsLocalProduct(product) ||
            receipt.Origin == ItchArchiveOrigin.Manual && entry.Association.GameId != ItchArchiveMetadata.ProviderId(product)
            ? new MediaItem
            {
                Title = receipt.Title, Source = "itch.io", Platform = platform, MediaType = MediaType.Command,
                CustomFields = new(StringComparer.Ordinal)
                {
                    [CustomFieldKeyHelper.StoreProviderId] = StoreProviderIds.Itch,
                    [CustomFieldKeyHelper.StoreItchArchiveProduct] = product
                }
            }
            : CreateItem(new StoreGameRecord(StoreProviderIds.Itch, product, receipt.Title, platform, entry.DisplayVersion));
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

    internal static (string Title, string? Version, string? Platform) SuggestArchiveImport(string path)
    {
        var stem = Path.GetFileName(path);
        foreach (var suffix in new[] { ".tar.gz", ".tar.bz2", ".tar.xz" })
            if (stem.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                stem = stem[..^suffix.Length] + ".tar";
                break;
            }
        stem = Path.GetFileNameWithoutExtension(stem);
        var match = System.Text.RegularExpressions.Regex.Match(stem, @"[-_. ]+(linux|windows|win64|win32|win|html5|html)(?:[-_. ]+(?:x64|x86_64|amd64))?$",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var platform = match.Success ? match.Groups[1].Value.ToLowerInvariant() switch
        {
            "linux" => "linux",
            "html" or "html5" => ItchPlatform.Browser,
            _ => "windows"
        } : null;
        if (match.Success) stem = stem[..match.Index];
        if (platform != null && System.Text.RegularExpressions.Regex.IsMatch(stem, @"[A-Za-z][-_ ]v?\d{1,2}_\d{1,3}(?:_\d{1,3})?$"))
            stem = System.Text.RegularExpressions.Regex.Replace(stem, @"(?<=\d)_(?=\d)", ".");
        var suggestion = LocalArchiveImportSuggestions.FromPath(stem + ".zip");
        if (suggestion.Version is { } version && System.Text.RegularExpressions.Regex.IsMatch(version, @"^(?:19|20)\d{2}\.|^\d{4,}\."))
            return (stem.Replace('_', ' ').Trim().Length > 200 ? stem[..200] : stem.Replace('_', ' ').Trim(), null, platform);
        return (suggestion.Name.Length > 200 ? suggestion.Name[..200].TrimEnd() : suggestion.Name, suggestion.Version, platform);
    }

    private async Task<bool> ConfirmArchiveImportAsync(Window owner, ItchArchiveTarget target, ItchArchiveStore.Entry[] entries,
        ItchLocalPackageSource source, string path, string folder)
    {
        var suggested = SuggestArchiveImport(path);
        var title = new TextBox { MaxLength = 200, Text = suggested.Title };
        var version = new TextBox { MaxLength = 200, Text = suggested.Version };
        var platform = new ComboBox { ItemsSource = ItchPlatform.Labels(),
            SelectedIndex = ItchPlatform.Index(suggested.Platform) };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var inside = StoreMutationSafety.Contains(folder, path);
        var pending = downloads.Snapshot().Select(row => row.Job)
            .Where(job => job.Itch?.Archive is { Import: true } archive && archive.Target == target &&
                job.State is not (DownloadState.Completed or DownloadState.Cancelled or DownloadState.Failed))
            .Select(job => new ArchiveBinding(job.StoreGameId!, job.Itch!.Archive!.Title,
                job.Itch.Archive.Association ?? new(ItchArchiveMetadata.ProviderId(job.StoreGameId))))
            .ToArray();
        var binding = new ArchiveBinding(Guid.NewGuid().ToString("N"), "", new(null));
        var association = new TextBlock { Text = BindingText(binding.Association), TextWrapping = TextWrapping.Wrap };
        var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), RowSpacing = 6, ColumnSpacing = 8 };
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
        AddField(T("Itch.Archive.ImportTitle", "Game title"), title);
        AddField(T("Itch.Archive.ImportPlatform", "Platform"), platform);
        AddField(T("Itch.Archive.ImportVersion", "Version (optional)"), version);
        AddField(T("Itch.Archive.OptionalBinding", "itch.io association (optional)"), association);
        var mode = inside
            ? T("Itch.Archive.Adopt", "Register this package at its current archive path.")
            : T("Itch.Archive.Copy", "Copy this package into the archive and keep the original file.");
        void SetBinding(ArchiveBinding selected)
        {
            binding = selected;
            association.Text = BindingText(selected.Association, selected.Title);
            if (selected.Title.Length > 0 && title.Text == suggested.Title) title.Text = selected.Title;
        }
        platform.SelectionChanged += (_, _) =>
        {
            if (binding.Association.UploadId != null)
                SetBinding(binding with { Association = new(binding.Association.GameId, Title: binding.Association.Title) });
        };
        var details = new StackPanel
        {
            Spacing = 6,
            Children = { fields, new TextBlock { Text = mode, TextWrapping = TextWrapping.Wrap }, error }
        };
        var choice = new ItchChoiceDialog.Choice<string>(path, Path.GetFileName(path));
        var selected = await ItchChoiceDialog.ChooseAsync(owner, T("Itch.Archive.Import", "Import existing packages"), [choice],
            T("Itch.Archive.ConfirmImport", "Queue import"), choice, details, _ =>
            {
                var gameTitle = ItchArchiveMetadata.Label(title.Text);
                var versionLabel = string.IsNullOrWhiteSpace(version.Text) ? null : version.Text.Trim();
                if (gameTitle == null || !ItchArchiveMetadata.ValidVersion(versionLabel) || platform.SelectedIndex < 0)
                {
                    error.Text = T("Itch.Archive.InvalidAssignment", "Enter a game title and select a platform.");
                    return Task.FromResult(false);
                }
                var os = ItchPlatform.At(platform.SelectedIndex);
                var offer = binding.Association.Offer ?? new ItchArchiveOffer(ItchArchiveMetadata.Label(Path.GetFileName(path)), null, null, null, null);
                var plan = new ItchDownloadPlan(0, Guid.Empty, binding.Association.UploadId, binding.Association.BuildId, Guid.Empty, 0, 0, 0, null,
                    SharedStagingOnly: true, LocalSource: source, Archive: new(target, gameTitle, offer, Only: true, Import: true,
                        Association: binding.Association, ManualVersion: versionLabel));
                var key = "itch_import_" + StoreInstallationReceipt.Hash(source.Path);
                if (downloads.Enqueue(key, DownloadStore.Itch, DownloadKind.OfflineInstaller, platform: os,
                        storeGameId: binding.Product, itch: plan))
                    return Task.FromResult(true);
                error.Text = T("Itch.Archive.QueueUnavailable", "The archive order could not be queued. Check for an existing order in the Download Manager.");
                return Task.FromResult(false);
            }, extraActions:
            [
                new(T("Itch.Archive.ChooseExisting", "Choose archived game…"), _ => entries.Length > 0 || pending.Length > 0, async (window, _) =>
                {
                    if (await PickArchivedBindingAsync(window, entries, platform.SelectedIndex, pending) is { } picked) SetBinding(picked);
                    return false;
                }, false),
                new(T("Itch.Archive.ChooseCatalog", "Choose itch.io game…"), _ => true, async (window, _) =>
                {
                    if (await PickCatalogBindingAsync(window, entries, platform.SelectedIndex) is { } picked) SetBinding(picked);
                    return false;
                }, false),
                new(T("Itch.Archive.ClearBinding", "New unassigned game"), _ => true, (_, _) =>
                {
                    SetBinding(new(Guid.NewGuid().ToString("N"), "", new(null)));
                    return Task.FromResult(false);
                }, false)
            ], compactSingleChoice: true);
        return selected != null;
    }
}
