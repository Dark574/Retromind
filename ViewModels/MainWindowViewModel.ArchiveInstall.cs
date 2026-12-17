using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Gog;
using Retromind.Views;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

public partial class MainWindowViewModel
{
    private async Task InstallArchivedGameAsync(Window owner, GogArchiveLocalInstaller installer)
    {
        if (!CanStartLocalInstallation())
        {
            await ShowInfoDialog(owner, Get("Busy", "Wait for the current game or installation to finish."));
            return;
        }

        var parentalFilter = ParentalControlHelper.IsFilterActive(_currentSettings);
        var categories = LocalCategories(RootItems, "", parentalFilter).ToArray();
        var targetProduct = installer.BaseProductId ?? installer.ProductId;
        var lookupKey = "gog:" + targetProduct;
        var matches = categories.SelectMany(category => category.Node.Items.Select(item => (category, item)))
            .Where(pair => !ParentalControlHelper.IsPlaybackBlocked(_currentSettings, pair.item) &&
                (IsArchiveInstallMatch(pair.item, targetProduct) ||
                    installer.BaseProductId == null && string.Equals(pair.item.Title, installer.Title, StringComparison.CurrentCultureIgnoreCase)))
            .ToArray();
        var available = matches.Where(pair => IsAdditionalSoftwareTarget(pair.item))
            .Select(pair => (pair.category, pair.item, launch: pair.item.GetPrimaryLaunchPath()))
            .Where(pair => ExistingLocalInstallPlatform(pair.item, pair.launch) == installer.Source.Platform)
            .Select(pair => (pair.category, pair.item, path: ExistingLocalInstallDirectory(pair.item, pair.launch)))
            .Where(pair => Directory.Exists(pair.path)).ToArray();

        MediaItem? existing = null;
        if (installer.BaseProductId != null)
        {
            if (available.Length == 0)
            {
                await ShowInfoDialog(owner, Get("ArchiveBaseMissing", "Install the matching base game for this platform before installing the add-on."));
                return;
            }
            if (available.Length == 1)
                existing = available[0].item;
        }
        if (existing == null && matches.Length > 0)
        {
            var choices = available.Select(pair => new ItchChoiceDialog.Choice<MediaItem?>(pair.item,
                string.Format(Get("ArchiveExisting", "Use {0} · {1}"), pair.item.Title, pair.category.Name) +
                Environment.NewLine + pair.path)).ToList();
            if (installer.BaseProductId == null)
                choices.Add(new(null, Get("ArchiveSeparate", "Install as a separate library entry")));
            var choice = await ItchChoiceDialog.ChooseAsync(owner,
                string.Format(Get("ArchiveChooseTarget", "Installation target for {0}"), installer.Title), choices,
                Get("ArchiveContinue", "Continue"));
            if (choice == null)
                return;
            existing = choice.Value;
        }

        var version = string.Join(" · ", new[] { installer.Title, installer.Version, installer.Source.Platform.ToString(), installer.Language }
            .Where(value => !string.IsNullOrEmpty(value)));
        var info = version + Environment.NewLine + (installer.ContentConfirmed
            ? Get("ArchiveVerified", "The saved content check still applies to this installer.")
            : Get("ArchiveCheckOptional", "Content integrity is unconfirmed. Use Check installer in the archive to verify the files before installing."));
        if (existing != null)
        {
            await InstallAdditionalSoftwareAsync(owner, existing, installer.Source,
                info + Environment.NewLine + Get("ArchiveExistingHint",
                    "This installer can change files in the selected game folder. Retromind keeps the existing launch and store settings."),
                installer);
            return;
        }

        var node = categories.FirstOrDefault(category => ReferenceEquals(category.Node, SelectedNode))?.Node ??
            categories.FirstOrDefault()?.Node;
        if (node == null)
        {
            await ShowInfoDialog(owner, Get("ArchiveCategoryRequired", "Create a library category before installing from the archive."));
            return;
        }
        var setup = CreateLocalMediaSetup(node);
        setup.SetArchiveSource(installer.Source, installer.Title, info);
        ConfigureArchiveFamily(setup, installer, null);
        if (installer.ProviderMatched)
            setup.Draft.CustomFields[CustomFieldKeyHelper.LocalArchiveProduct] = lookupKey;
        var view = new LocalMediaSetupView { DataContext = setup };
        if (await view.OpenAsync(owner, StorageProvider, selectFileImmediately: false))
        {
            if (!await QueueLocalArchiveInstallationAsync(owner, setup, installer, null, null))
                await AddSelectedLocalMediaAsync(owner, setup);
        }
    }

    internal static bool IsArchiveInstallMatch(MediaItem item, string productId) =>
        GogMediaItemStateHelper.TryGetGameId(item) == productId ||
        item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.LocalArchiveProduct) == "gog:" + productId;
}
