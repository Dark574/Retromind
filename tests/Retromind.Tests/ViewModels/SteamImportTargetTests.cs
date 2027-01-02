using System.Reflection;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.DependencyInjection;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.Stores.Security;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;
using Retromind.Views;

namespace Retromind.Tests.ViewModels;

public sealed class SteamImportTargetTests
{
    [Fact]
    public Task DetachedParameterDoesNotFallBackToSelectionWithSameId() =>
        WithLibraryAsync(async (vm, settings, dialogs) =>
        {
            var selected = vm.RootItems[0];
            var detached = new MediaNode(selected.Name) { Id = selected.Id };
            await vm.ImportSteamCommand.ExecuteAsync(detached);

            Assert.Empty(dialogs.Questions);
            dialogs.AssertTargetChanged();
            Assert.Same(selected, vm.SelectedNode);
            Assert.Empty(selected.Items);
            Assert.Empty(detached.Items);
            Assert.Empty(settings.SteamLibraryPaths);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ManualPromptDoesNotOpenPickerForChangedTarget(bool accept) =>
        WithLibraryAsync(async (vm, settings, dialogs) =>
        {
            var picker = DispatchProxy.Create<IStorageProvider, FolderPicker>();
            vm.StorageProvider = picker;
            var original = vm.RootItems[0];
            dialogs.BeforeAnswer = () => original.Name = "Renamed";
            dialogs.Accept = accept;

            await vm.ImportSteamCommand.ExecuteAsync(original);

            Assert.Equal(Strings.Dialog_NoSteamGamesFound_SelectPath, Assert.Single(dialogs.Questions));
            Assert.False(((FolderPicker)picker).Opened);
            if (accept)
                dialogs.AssertTargetChanged();
            else
                Assert.Empty(dialogs.Messages);
            Assert.Empty(settings.SteamLibraryPaths);
        }, installed: false);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ReplacingTargetDuringConfirmationDoesNotPublishOrRememberPath(bool accept) =>
        WithLibraryAsync(async (vm, settings, dialogs) =>
        {
            var original = vm.RootItems[0];
            var replacement = new MediaNode(original.Name) { Id = original.Id };
            dialogs.BeforeAnswer = () => vm.RootItems[0] = replacement;
            dialogs.Accept = accept;

            await vm.ImportSteamCommand.ExecuteAsync(original);

            Assert.Single(dialogs.Questions);
            if (accept)
                dialogs.AssertTargetChanged();
            else
                Assert.Empty(dialogs.Messages);
            Assert.Empty(original.Items);
            Assert.Empty(replacement.Items);
            Assert.Empty(settings.SteamLibraryPaths);
        });

    [Fact]
    public Task RenamingAncestorDuringConfirmationInvalidatesSameTargetInstance() =>
        WithLibraryAsync(async (vm, settings, dialogs) =>
        {
            var parent = vm.RootItems[0];
            var child = new MediaNode("Child");
            parent.Children.Add(child);
            dialogs.BeforeAnswer = () => parent.Name = "Renamed";

            await vm.ImportSteamCommand.ExecuteAsync(child);

            Assert.Single(dialogs.Questions);
            dialogs.AssertTargetChanged();
            Assert.Empty(child.Items);
            Assert.Empty(settings.SteamLibraryPaths);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task SelectionChangeKeepsOriginalTargetAndRechecksGamesAtConfirmation(bool addDuplicate) =>
        WithLibraryAsync(async (vm, settings, dialogs) =>
        {
            var original = vm.RootItems[0];
            var other = vm.RootItems[1];
            var existing = new MediaItem("Existing")
            {
                CustomFields =
                {
                    [CustomFieldKeyHelper.StoreProviderId] = "steam",
                    [CustomFieldKeyHelper.StoreGameId] = "78902"
                }
            };
            dialogs.BeforeAnswer = () =>
            {
                vm.SelectedNode = other;
                if (addDuplicate) original.Items.Add(existing);
            };

            await vm.ImportSteamCommand.ExecuteAsync(null);

            Assert.Single(dialogs.Questions);
            Assert.Empty(dialogs.Messages);
            Assert.Same(other, vm.SelectedNode);
            Assert.Empty(other.Items);
            var game = Assert.Single(original.Items);
            Assert.Equal("78902", game.CustomFields[CustomFieldKeyHelper.StoreGameId]);
            if (addDuplicate) Assert.Same(existing, game);
            Assert.Equal(Path.Combine(AppPaths.DataRoot, ".local/share/Steam/steamapps"),
                Assert.Single(settings.SteamLibraryPaths));
        });

    private static async Task WithLibraryAsync(Func<MainWindowViewModel, AppSettings, Dialogs, Task> test,
        bool installed = true)
    {
        using var root = new TemporaryDirectory();
        using var environment = new EnvironmentVariableScope(
            ("HOME", root.RootPath), ("APPIMAGE", root.GetPath("Retromind.AppImage")), ("APPDIR", null),
            ("XDG_CONFIG_HOME", root.GetPath("config")), ("XDG_DATA_HOME", root.GetPath("data")),
            ("XDG_CACHE_HOME", root.GetPath("cache")), ("XDG_STATE_HOME", root.GetPath("state")));
        Assert.Equal(root.RootPath, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Assert.Equal(root.RootPath, AppPaths.DataRoot);
        if (installed)
        {
            const string steamApps = ".local/share/Steam/steamapps";
            root.CreateDirectory(steamApps, "common", "Fixture");
            root.CreateFile($"{steamApps}/appmanifest_78902.acf", """
                "AppState" {
                  "appid" "78902" "name" "Fixture" "StateFlags" "4" "installdir" "Fixture"
                }
                """);
        }
        var library = new MediaDataService();
        await library.SaveJsonAsync(library.Serialize([new MediaNode("A"), new MediaNode("B")]));
        var settings = new AppSettings { UsePortableHomeInAppImage = false, EnableAutomaticMetadataBackups = false };
        var services = new ServiceCollection();
        services.AddSingleton(settings);
        services.AddSingleton(new SettingsService());
        App.ConfigureServices(services);
        services.AddSingleton<ISecretStore>(new InMemorySecretStore());
        services.AddSingleton<IErrorService>(new RecordingErrorService());
        using var provider = services.BuildServiceProvider();
        await UiThreadHelper.InvokeAsync(async () =>
        {
            var dialogs = new Dialogs();
            using var windows = new ManagedTestWindows(dialogs.Answer);
            windows.AttachRetromindTheme();
            var vm = provider.GetRequiredService<MainWindowViewModel>();
            try
            {
                await vm.LoadData();
                await test(vm, settings, dialogs);
            }
            finally
            {
                await vm.PrepareAndFlushForCloseAsync();
                await vm.CleanupAsync();
            }
        });
    }

    public class FolderPicker : DispatchProxy
    {
        public bool Opened { get; private set; }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method?.Name != nameof(IStorageProvider.OpenFolderPickerAsync))
                throw new NotSupportedException(method?.Name);
            Opened = true;
            return Task.FromResult<IReadOnlyList<IStorageFolder>>([]);
        }
    }

    private sealed class Dialogs
    {
        public readonly List<string?> Questions = [];
        public readonly List<string?> Messages = [];
        public Action? BeforeAnswer { get; set; }
        public bool Accept { get; set; } = true;

        public void Answer(Window window)
        {
            if (window is ConfirmView confirm)
            {
                Questions.Add(confirm.DataContext as string);
                BeforeAnswer?.Invoke();
                confirm.Close(Accept);
            }
            else if (window is InfoView info)
            {
                Messages.Add(info.DataContext as string);
                info.Close(true);
            }
        }

        public void AssertTargetChanged() =>
            Assert.Equal(Strings.ResourceManager.GetString("FolderImport.TargetChanged", Strings.Culture),
                Assert.Single(Messages));
    }
}
