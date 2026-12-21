using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.LocalArchive;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using static Retromind.Resources.LocalArchiveStrings;

namespace Retromind.ViewModels;

public sealed partial class LocalArchiveImportViewModel : ViewModelBase
{
    public sealed record ProductChoice(Guid? Id, string Label);
    public sealed record TypeChoice(LocalArchivePackageType Type, string Label);

    public sealed partial class PartChoice : ObservableObject
    {
        internal PartChoice(LocalArchiveSelectionFile file, bool selected)
        {
            File = file;
            _selected = selected;
        }

        internal LocalArchiveSelectionFile File { get; }
        public string Name => File.Path;
        public string Size => StoreDiskSpaceHelper.FormatByteSize(File.Stamp.Size);
        [ObservableProperty] private bool _selected;
    }

    private readonly LocalArchiveStore _store;
    private readonly LocalArchivePackageEdit? _edit;
    private readonly Func<LocalArchivePackageKey, bool>? _packageInUse;
    private readonly Func<LocalArchiveManifest?, IReadOnlyList<LocalArchiveGameChoice>>? _gameChoices;
    private readonly Func<IReadOnlyList<LocalArchiveGameChoice>, LocalArchiveGameLink?, Task<LocalArchiveGameChoice?>>? _chooseGame;
    private LocalArchiveManifest? _productManifest;
    private IReadOnlyDictionary<LocalArchiveGameKey, LocalArchiveGameChoice> _games =
        new Dictionary<LocalArchiveGameKey, LocalArchiveGameChoice>();
    private LocalArchiveGameLink? _gameLink;
    internal LocalArchiveGameLink? GameLink => _gameLink;
    internal LocalArchiveEditResult? SavedEdit { get; private set; }
    internal event Action? EditSaved;
    internal bool Imported { get; private set; }
    private readonly ProductChoice _newProduct = new(null, Get("NewProduct"));
    private LocalArchiveSelection? _selection;
    private bool _canRead;
    private string? _suggestedTitle;
    private string? _suggestedName;

    [ObservableProperty] private IReadOnlyList<ProductChoice> _products = [];
    [ObservableProperty] private ProductChoice? _product;
    [ObservableProperty] private TypeChoice? _packageType;
    [ObservableProperty] private string? _title;
    [ObservableProperty] private string? _packageName;
    [ObservableProperty] private string? _version;
    [ObservableProperty] private string? _language;
    [ObservableProperty] private string? _originHint;
    [ObservableProperty] private bool _confirmedParts;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string? _progressText;

    internal LocalArchiveImportViewModel(LocalArchiveStore store, Func<bool, Task<string[]>> chooseFiles,
        Func<string, CancellationToken, Task<bool>> openFolder, LocalArchivePackageEdit? edit = null,
        LocalArchiveCatalog? catalog = null, Func<LocalArchivePackageKey, bool>? packageInUse = null,
        Func<LocalArchiveManifest?, IReadOnlyList<LocalArchiveGameChoice>>? gameChoices = null,
        Func<IReadOnlyList<LocalArchiveGameChoice>, LocalArchiveGameLink?, Task<LocalArchiveGameChoice?>>? chooseGame = null)
    {
        _store = store;
        _edit = edit;
        _packageInUse = packageInUse;
        _gameChoices = gameChoices;
        _chooseGame = chooseGame;
        _gameLink = edit?.GameLink;
        OriginHint = edit?.OriginHint;
        Products = [_newProduct];
        Product = _newProduct;
        PackageType = PackageTypes[0];
        Refresh = new AsyncRelayCommand(RefreshAsync, () => !Busy);
        SelectInstaller = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var files = await chooseFiles(false);
            if (files is [var path])
                await SelectAsync(path, ct);
        }), () => !Busy && _canRead);
        SelectParts = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var files = await chooseFiles(true);
            if (files.Length != 0)
                await AddPartsAsync(files, ct);
        }), () => !Busy && _canRead && _selection != null);
        OpenFolder = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var folder = await _store.PrepareFolderAsync(ct);
            if (!await openFolder(folder, ct))
                Status = Get("FolderUnavailable");
        }), () => !Busy);
        ChooseGame = new AsyncRelayCommand(async () =>
        {
            if (_chooseGame == null || Busy) return;
            RefreshGameChoices();
            if (await _chooseGame(_games.Values.ToArray(), _gameLink) is { } choice)
                SetGameLink(choice.Link);
        }, () => !Busy && _canRead && _chooseGame != null);
        ClearGame = new RelayCommand(() => SetGameLink(null), () => !Busy && _gameLink != null);
        Import = new AsyncRelayCommand(ImportAsync, CanImport);
        CancelImport = new RelayCommand(Import.Cancel, () => Import.CanBeCanceled);
        Import.PropertyChanged += (_, _) => CancelImport.NotifyCanExecuteChanged();
        if (edit != null && catalog != null)
        {
            SetProducts(catalog.Manifest, edit.Key.Product);
            Title = edit.Title;
            PackageName = edit.Name;
            Version = edit.Version;
            Language = edit.Language;
            PackageType = PackageTypes.First(choice => choice.Type == edit.Type);
            _canRead = true;
        }
    }

    public IReadOnlyList<TypeChoice> PackageTypes { get; } = Enum.GetValues<LocalArchivePackageType>()
        .Select(type => new TypeChoice(type, Get(type.ToString()))).ToArray();
    public ObservableCollection<PartChoice> Parts { get; } = [];
    public IAsyncRelayCommand Refresh { get; }
    public IAsyncRelayCommand SelectInstaller { get; }
    public IAsyncRelayCommand SelectParts { get; }
    public IAsyncRelayCommand OpenFolder { get; }
    public IAsyncRelayCommand Import { get; }
    public IAsyncRelayCommand ChooseGame { get; }
    public IRelayCommand ClearGame { get; }
    public bool HasGamePicker => _chooseGame != null;
    public string GameLinkText => LocalArchiveGameChoices.Describe(_gameLink, _games);
    public string LinkLabel => Get("LinkLabel");
    public string LinkHint => Get("LinkHint");
    public string ChooseGameLabel => Get("LinkChoose");
    public string ClearGameLabel => Get("LinkClear");
    public string OriginLabel => Get("OriginHint");
    public IRelayCommand CancelImport { get; }

    public string DialogTitle => Get(IsEdit ? "Edit" : "Add");
    public bool IsEdit => _edit != null;
    public bool ShowTitle => IsNewProduct || Product?.Id == _edit?.Key.Product;
    public string? EditCompanions => _edit == null ? null : string.Join(Environment.NewLine, _edit.Original.Companions);
    public string LocationHint => Get("LocationHint");
    public string ArchivePath => _store.ArchiveFolder;
    public string OpenLabel => Get("OpenFolder");
    public string RefreshLabel => Get("Refresh");
    public string ProductLabel => Get("Product");
    public string TitleLabel => Get("Title");
    public string TypeLabel => Get("PackageType");
    public string NameLabel => Get("Name");
    public string VersionLabel => Get("Version");
    public string UnknownVersion => GameArchiveStrings.Get("Unknown", "Unknown");
    public string LanguageLabel => Get("Language");
    public string InstallerLabel => Get("Installer");
    public string PickInstallerLabel => Get("PickInstaller");
    public string CompanionLabel => Get("Companions");
    public string PickPartsLabel => Get("PickParts");
    public string PlatformLabel => Get("Platform");
    public string ConfirmationLabel => Get("ConfirmParts");
    public string AddLabel => Get(IsEdit ? "Save" : "Register");
    public string CloseLabel => Get("Close");
    public string CancelLabel => Get("CancelImport");
    public string IntegrityHint => Get("IntegrityHint");
    public bool IsNewProduct => Product?.Id == null;
    public bool HasInstaller => _selection != null || IsEdit;
    public string? Installer => _selection?.Entry.Path ?? _edit?.Original.Entry;
    public string? Platform => (_selection?.Platform ?? _edit?.Original.Platform) switch
    {
        LocalInstallPlatform.Windows => "Windows",
        LocalInstallPlatform.Linux => "Linux",
        _ => null
    };
    public bool NeedsConfirmation => _selection is { } selection &&
        (selection.LargeFolder || selection.Candidates.Any(candidate => !candidate.Suggested ||
            !Parts.Any(part => part.Selected && part.File.Path == candidate.File.Path)));
    public string? TotalSize => _selection == null ? null : string.Format(Get("Size"),
        StoreDiskSpaceHelper.FormatByteSize(_selection.Entry.Stamp.Size + Parts.Where(part => part.Selected).Sum(part => part.File.Stamp.Size)));
    public string? RequiredDetails => !HasInstaller ? null :
        ShowTitle && string.IsNullOrWhiteSpace(Title) ? Get("NeedTitle") :
        string.IsNullOrWhiteSpace(PackageName) ? Get("NeedName") : null;

    partial void OnProductChanged(ProductChoice? value)
    {
        OnPropertyChanged(nameof(IsNewProduct));
        FormChanged(nameof(ShowTitle));
    }
    partial void OnPackageTypeChanged(TypeChoice? value) => FormChanged();
    partial void OnTitleChanged(string? value) => FormChanged();
    partial void OnPackageNameChanged(string? value) => FormChanged();
    partial void OnVersionChanged(string? value) => FormChanged();
    partial void OnLanguageChanged(string? value) => FormChanged();
    partial void OnOriginHintChanged(string? value) => FormChanged();
    partial void OnConfirmedPartsChanged(bool value) => FormChanged();
    partial void OnBusyChanged(bool value) => RefreshCommands();

    private void FormChanged(string? property = null)
    {
        if (property != null)
            OnPropertyChanged(property);
        OnPropertyChanged(nameof(RequiredDetails));
        Import?.NotifyCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        Refresh.NotifyCanExecuteChanged();
        SelectInstaller.NotifyCanExecuteChanged();
        SelectParts.NotifyCanExecuteChanged();
        OpenFolder.NotifyCanExecuteChanged();
        ChooseGame.NotifyCanExecuteChanged();
        ClearGame.NotifyCanExecuteChanged();
        Import.NotifyCanExecuteChanged();
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        _canRead = false;
        await PerformAsync(async () =>
        {
            await LoadProductsAsync(Product?.Id, ct);
            _canRead = true;
        });
    }

    private async Task LoadProductsAsync(Guid? selected, CancellationToken ct)
    {
        var manifest = await _store.BrowseAsync(ct);
        SetProducts(manifest, selected);
    }

    private void SetProducts(LocalArchiveManifest? manifest, Guid? selected)
    {
        _productManifest = manifest;
        RefreshGameChoices();
        var ordered = (manifest?.Products ?? []).OrderBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(group => group.Select((product, index) => new ProductChoice(product.Id,
                group.Count() > 1 ? product.Title + " · " +
                    (product.Packages.FirstOrDefault()?.Entry ?? Get("NoPackages") + " " + (index + 1)) : product.Title)));
        Products = [_newProduct, .. ordered];
        var choice = Products.FirstOrDefault(entry => entry.Id == selected) ?? _newProduct;
        if (Product == choice)
            OnPropertyChanged(nameof(Product));
        else
            Product = choice;
    }

    private void RefreshGameChoices()
    {
        if (_gameChoices != null)
            _games = _gameChoices(_productManifest).DistinctBy(choice => choice.Link.Key).ToDictionary(choice => choice.Link.Key);
        OnPropertyChanged(nameof(GameLinkText));
    }

    private void SetGameLink(LocalArchiveGameLink? link)
    {
        _gameLink = link;
        OnPropertyChanged(nameof(GameLinkText));
        ClearGame.NotifyCanExecuteChanged();
        FormChanged();
    }

    private async Task SelectAsync(string path, CancellationToken ct)
    {
        ClearSelection();
        var selection = await _store.InspectAsync(path, ct);
        _selection = selection;
        foreach (var candidate in selection.Candidates)
            AddPart(candidate.File, candidate.Suggested);
        var name = Path.GetFileNameWithoutExtension(selection.Entry.Path);
        var title = Path.GetFileName(Path.GetDirectoryName(selection.Entry.Path));
        if (string.IsNullOrWhiteSpace(title))
            title = name;
        if (string.IsNullOrWhiteSpace(Title) || Title == _suggestedTitle)
            Title = title;
        if (string.IsNullOrWhiteSpace(PackageName) || PackageName == _suggestedName)
            PackageName = name;
        _suggestedTitle = title;
        _suggestedName = name;
        SelectionChanged();
    }

    private async Task AddPartsAsync(string[] paths, CancellationToken ct)
    {
        var added = await _store.InspectCompanionsAsync(paths, ct);
        var members = Parts.Select(part => part.File.Path).Append(_selection!.Entry.Path).Concat(added.Select(file => file.Path))
            .Distinct(StringComparer.Ordinal).Count();
        if (members > LocalArchiveManifest.MaxPackageFiles)
            throw new LocalArchiveException(LocalArchiveFailure.InvalidDetails);
        foreach (var file in added)
        {
            if (file.Path == _selection.Entry.Path)
                continue;
            if (Parts.FirstOrDefault(part => part.File.Path == file.Path) is { } existing)
                existing.Selected = true;
            else
                AddPart(file, selected: true);
        }
        SelectionChanged();
    }

    private void AddPart(LocalArchiveSelectionFile file, bool selected)
    {
        var part = new PartChoice(file, selected);
        part.PropertyChanged += OnPartChanged;
        Parts.Add(part);
    }

    private void OnPartChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => SelectionChanged();

    private void ClearSelection()
    {
        _selection = null;
        foreach (var part in Parts)
            part.PropertyChanged -= OnPartChanged;
        Parts.Clear();
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        ConfirmedParts = false;
        foreach (var property in new[] { nameof(Installer), nameof(Platform), nameof(TotalSize), nameof(NeedsConfirmation), nameof(HasInstaller), nameof(RequiredDetails) })
            OnPropertyChanged(property);
        RefreshCommands();
    }

    private bool CanImport() => !Busy && _canRead && HasInstaller && PackageType != null && Product != null &&
        (!ShowTitle || LocalArchiveManifest.IsLabel(Title?.Trim(), 256)) && LocalArchiveManifest.IsLabel(PackageName?.Trim(), 256) &&
        LocalArchiveManifest.OptionalLabel(Optional(Version), 256) && LocalArchiveManifest.OptionalLabel(Optional(Language), 64) &&
        LocalArchiveManifest.OptionalLabel(Optional(OriginHint), 256) &&
        (!NeedsConfirmation || ConfirmedParts);

    private Task ImportAsync(CancellationToken ct) => PerformAsync(async () =>
    {
        if (_edit != null)
        {
            SavedEdit = await _store.EditAsync(_edit with
            {
                Destination = Product!.Id, Title = ShowTitle ? Title!.Trim() : _edit.Title,
                Name = PackageName!.Trim(), Type = PackageType!.Type, Version = Optional(Version), Language = Optional(Language),
                GameLink = _gameLink, OriginHint = Optional(OriginHint)
            }, _packageInUse!, ct);
            EditSaved?.Invoke();
            return;
        }
        ProgressPercent = 0;
        ProgressText = Get("Checking");
        var progress = new Progress<LocalArchiveProgress>(state =>
        {
            if (!Import.IsRunning || ct.IsCancellationRequested)
                return;
            ProgressPercent = state.Total == 0 ? 0 : (double)state.Processed / state.Total * 100;
            ProgressText = string.Format(Get("CheckingFile"), Path.GetFileName(state.File),
                StoreDiskSpaceHelper.FormatByteSize(state.Processed), StoreDiskSpaceHelper.FormatByteSize(state.Total));
        });
        var result = await _store.ImportAsync(new(_selection!, Parts.Where(part => part.Selected).Select(part => part.File).ToArray(),
            Product!.Id, Title?.Trim(), PackageType!.Type, PackageName!.Trim(), Optional(Version), Optional(Language), ConfirmedParts, _gameLink, Optional(OriginHint)),
            progress, ct);
        Imported = true;
        ClearSelection();
        SetGameLink(null);
        OriginHint = null;
        Version = null;
        Status = Get("Registered");
        try { await LoadProductsAsync(result.Product, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _canRead = false;
            Status = Get("RegisteredRefresh");
        }
    });

    private async Task PerformAsync(Func<Task> action)
    {
        Busy = true;
        Status = null;
        try { await action(); }
        catch (OperationCanceledException) { Status = Get("Cancelled"); }
        catch (LocalArchiveException ex)
        {
            Status = Message(ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = Get("Unavailable");
        }
        finally
        {
            Busy = false;
            ProgressText = null;
        }
    }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
