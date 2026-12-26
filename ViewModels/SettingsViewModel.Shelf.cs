using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;

namespace Retromind.ViewModels;

public sealed record ShelfSettingChoice(string? Id, string Label);

public partial class SettingsViewModel
{
    public IReadOnlyList<ShelfSettingChoice> ShelfBoardChoices { get; } = Enum.GetValues<ShelfBoardKind>()
        .Select(kind => new ShelfSettingChoice(ShelfIds.Store(kind), ShelfStrings.Text("Board." + kind))).ToArray();

    public IReadOnlyList<ShelfSettingChoice> ShelfMotionChoices { get; } =
    [
        new(null, ShelfStrings.Text("Motion.System")),
        .. Enum.GetValues<ShelfMotionKind>()
            .Select(mode => new ShelfSettingChoice(ShelfIds.Store(mode), ShelfStrings.Text("Motion." + mode)))
    ];

    public ObservableCollection<ShelfTexture> ShelfTextures { get; } = new();
    private readonly HashSet<string> _shelfDraftCopies = new(StringComparer.Ordinal);
    private CancellationTokenSource? _shelfImportCancellation;
    private bool _initializingShelfSettings;
    private bool _shelfDraftEdited;
    internal bool HasShelfDraft => _shelfDraftEdited;
    internal ShelfSettings? SavedShelfDraft { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UsesShelfTexture))]
    private ShelfSettingChoice? _selectedShelfBoard;

    [ObservableProperty]
    private ShelfSettingChoice? _selectedShelfMotion;

    [ObservableProperty]
    private ShelfTexture? _selectedShelfTexture;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveShelfTextureCommand))]
    private ShelfTexture? _managedShelfTexture;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportShelfTextureCommand))]
    private bool _shelfImportBusy;

    [ObservableProperty]
    private string? _shelfTextureMessage;

    public bool UsesShelfTexture => ShelfIds.Parse<ShelfBoardKind>(SelectedShelfBoard?.Id) == ShelfBoardKind.Texture;

    public bool ShelfAutomaticGamePackaging
    {
        get => _appSettings.Shelf?.AutomaticGamePackaging != false;
        set
        {
            if (ShelfAutomaticGamePackaging == value)
                return;
            EditShelfSettings((_appSettings.Shelf ?? new()) with { AutomaticGamePackaging = value ? null : false });
            OnPropertyChanged();
        }
    }

    internal ShelfSystemSettingsViewModel CreateShelfSystemEditor() => new(_appSettings.Shelf?.SystemPackaging);

    internal void ApplyShelfSystemEditor(ShelfSystemSettingsViewModel editor)
    {
        if (_disposed || SaveCommand.IsRunning || !editor.CanApply)
            return;

        var old = _appSettings.Shelf?.SystemPackaging;
        var updated = editor.BuildOverrides();
        if ((old?.Count ?? 0) == updated.Count &&
            (old == null || old.All(pair => updated.TryGetValue(pair.Key, out var value) && value == pair.Value)))
            return;

        EditShelfSettings((_appSettings.Shelf ?? new()) with { SystemPackaging = updated.Count > 0 ? updated : null });
    }

    private void InitializeShelfSettings()
    {
        _initializingShelfSettings = true;
        var saved = _appSettings.Shelf;
        if (saved?.Textures is { } textures)
            foreach (var texture in textures)
                if (texture != null && !string.IsNullOrWhiteSpace(texture.Path))
                    ShelfTextures.Add(texture);

        var board = ShelfIds.Parse<ShelfBoardKind>(saved?.Board?.Kind) ?? ShelfBoardKind.Walnut;
        SelectedShelfBoard = ShelfBoardChoices.Single(choice => choice.Id == ShelfIds.Store(board));
        var motion = ShelfIds.Parse<ShelfMotionKind>(saved?.Motion);
        SelectedShelfMotion = ShelfMotionChoices.Single(choice => choice.Id == (motion is { } value ? ShelfIds.Store(value) : null));
        SelectedShelfTexture = ShelfTextures.FirstOrDefault(texture =>
            string.Equals(texture.Path, saved?.Board?.Texture, StringComparison.Ordinal));
        ManagedShelfTexture = SelectedShelfTexture ?? ShelfTextures.FirstOrDefault();
        _initializingShelfSettings = false;
    }

    partial void OnSelectedShelfBoardChanged(ShelfSettingChoice? value)
    {
        if (value?.Id != null)
            UpdateShelfBoardDraft();
    }

    partial void OnSelectedShelfMotionChanged(ShelfSettingChoice? value)
    {
        if (value != null)
            EditShelfSettings((_appSettings.Shelf ?? new()) with { Motion = value.Id });
    }

    partial void OnSelectedShelfTextureChanged(ShelfTexture? value)
    {
        if (UsesShelfTexture)
            UpdateShelfBoardDraft();
    }

    partial void OnShelfImportBusyChanged(bool value) => SaveCommand.NotifyCanExecuteChanged();

    private void UpdateShelfBoardDraft()
    {
        if (SelectedShelfBoard?.Id is not { } id)
            return;

        var board = new ShelfBoardPreference(id, UsesShelfTexture ? SelectedShelfTexture?.Path : null);
        EditShelfSettings((_appSettings.Shelf ?? new()) with { Board = board });
    }

    private void EditShelfSettings(ShelfSettings value)
    {
        if (_initializingShelfSettings)
            return;
        _shelfDraftEdited = true;
        _appSettings.Shelf = value;
    }

    private bool CanImportShelfTexture() => !ShelfImportBusy;
    private bool CanRemoveShelfTexture() => ManagedShelfTexture != null;

    [RelayCommand(CanExecute = nameof(CanImportShelfTexture))]
    private async Task ImportShelfTextureAsync()
    {
        if (_disposed || SaveCommand.IsRunning || ResolveStorageProvider() is not { } provider)
            return;

        using var operation = new CancellationTokenSource();
        _shelfImportCancellation = operation;
        ShelfImportBusy = true;
        ShelfTextureMessage = null;
        try
        {
            var files = await provider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = ShelfStrings.Text("ImportTexture"),
                FileTypeFilter = [new FilePickerFileType(ShelfStrings.Text("TextureFiles")) { Patterns = ShelfTextureStore.Patterns }]
            });
            if (files.FirstOrDefault() is not { } file || operation.IsCancellationRequested)
                return;
            using (file)
            await using (var stream = await file.OpenReadAsync())
                await AddShelfTextureAsync(stream, file.Name, operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (!_disposed)
                ShelfTextureMessage = ShelfStrings.Text("TextureImportFailed");
        }
        finally
        {
            _shelfImportCancellation = null;
            ShelfImportBusy = false;
        }
    }

    internal async Task AddShelfTextureAsync(Stream source, string name, CancellationToken token)
    {
        var texture = await ShelfTextureStore.ImportAsync(source, name, token);
        if (_disposed || token.IsCancellationRequested)
        {
            ShelfTextureStore.DeleteDraft(texture.Path);
            return;
        }

        _shelfDraftCopies.Add(texture.Path);
        ShelfTextures.Add(texture);
        SelectedShelfTexture = texture;
        ManagedShelfTexture = texture;
        SelectedShelfBoard = ShelfBoardChoices.Single(choice => choice.Id == ShelfIds.Store(ShelfBoardKind.Texture));
        EditShelfSettings((_appSettings.Shelf ?? new()) with { Textures = ShelfTextures.ToArray() });
    }

    [RelayCommand(CanExecute = nameof(CanRemoveShelfTexture))]
    private void RemoveShelfTexture()
    {
        if (ManagedShelfTexture is not { } texture || SaveCommand.IsRunning)
            return;
        if (ShelfTextureStore.IsUsedByBoard(texture.Path, _appSettings.Shelf?.Board, _rootNodes))
        {
            ShelfTextureMessage = ShelfStrings.Text("TextureInUse");
            return;
        }

        ShelfTextureMessage = null;
        if (ReferenceEquals(SelectedShelfTexture, texture))
            SelectedShelfTexture = null;
        ShelfTextures.Remove(texture);
        ManagedShelfTexture = ShelfTextures.FirstOrDefault();
        EditShelfSettings((_appSettings.Shelf ?? new()) with { Textures = ShelfTextures.ToArray() });
    }

    internal void FinishShelfDraft(bool retainPublishedOrAttemptedCopies)
    {
        if (!retainPublishedOrAttemptedCopies)
            foreach (var path in _shelfDraftCopies)
                if (!ShelfTextureStore.IsUsedByBoard(path, _targetSettings.Shelf?.Board, _rootNodes) &&
                    _targetSettings.Shelf?.Textures?.Any(texture => texture?.Path == path) != true)
                    ShelfTextureStore.DeleteDraft(path);

        _shelfDraftCopies.Clear();
    }

    private void DisposeShelfDraft()
    {
        _shelfImportCancellation?.Cancel();
        if (!IsSaved)
            FinishShelfDraft(retainPublishedOrAttemptedCopies: false);
    }
}
