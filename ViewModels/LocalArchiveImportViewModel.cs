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
    public sealed record ProductChoice(Guid? Id, string Label, string? Title = null);
    public sealed record TypeChoice(LocalArchivePackageType Type, string Label);
    public sealed record ZipChoice(string Path, string Platform);
    public IReadOnlyList<ZipChoice> ZipChoices { get; private set; } = [];
    public bool ShowZipChoices => ZipChoices.Count != 0;
    public string ZipEntryLabel => Get("ZipEntry");
    public string? RegisteredZipEntry => _edit?.Original.ZipEntry;
    [ObservableProperty] private ZipChoice? _zipInstaller;

    partial void OnZipInstallerChanged(ZipChoice? value)
    {
        if (_selection?.ZipEntries == null) return;
        var selected = _selection.ZipEntries.FirstOrDefault(entry => entry.Path == value?.Path);
        _selection = _selection with { ZipEntry = selected?.Path, Platform = selected?.Platform ?? _selection.Platform };
        SelectionChanged();
    }

    public sealed partial class PartChoice : ObservableObject
    {
        internal PartChoice(LocalArchiveSelectionFile file, string installer, bool selected)
        {
            File = file;
            Name = Path.GetRelativePath(Path.GetDirectoryName(installer) is { Length: > 0 } directory ? directory : ".", file.Path);
            _selected = selected;
        }

        internal LocalArchiveSelectionFile File { get; }
        public string Name { get; }
        public string FullPath => File.Path;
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
    private readonly Func<LocalArchiveSelection, LocalArchiveGameLink?>? _suggestGame;
    private LocalArchiveGameLink? _gameLink, _mainGameLink;
    private LocalArchiveMainChoice? _mainChoice;
    private bool _mainChoiceChanged, _newIndependentGame, _choosingProduct, _productChosen;
    private bool _linkChosen;
    internal LocalArchiveGameLink? GameLink => IsMainGame ? _mainGameLink : _gameLink;
    internal LocalArchiveEditResult? SavedEdit { get; private set; }
    internal event Action? EditSaved;
    internal bool Imported => ImportedResults.Count != 0;
    internal List<LocalArchiveImportResult> ImportedResults { get; } = [];
    [ObservableProperty] private string? _targetFolder;
    [ObservableProperty] private string? _pendingTransfer;
    [ObservableProperty] private bool _canReturn;
    private bool _returning, _registeredPending;
    private readonly ProductChoice _newProduct = new(null, Get("NewProduct"));
    private LocalArchiveSelection? _selection;
    private bool _canRead;
    private string? _suggestedTitle, _suggestedName, _suggestedVersion, _suggestedTarget;
    private bool _settingSuggestions, _checkingTarget, _targetEdited;
    private int _targetRevision;
    internal Task TargetSuggestionReady { get; private set; } = Task.CompletedTask;
    [ObservableProperty] private bool _showVariantName;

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
        Func<IReadOnlyList<LocalArchiveGameChoice>, LocalArchiveGameLink?, Task<LocalArchiveGameChoice?>>? chooseGame = null,
        Func<Task<string?>>? chooseTarget = null, Func<LocalArchiveSelection, LocalArchiveGameLink?>? suggestGame = null)
    {
        _store = store;
        _edit = edit;
        _packageInUse = packageInUse;
        _gameChoices = gameChoices;
        _chooseGame = chooseGame;
        _suggestGame = suggestGame;
        if (edit?.Type == LocalArchivePackageType.MainGame) _mainGameLink = edit.GameLink;
        _gameLink = edit?.GameLink;
        _linkChosen = edit != null;
        OriginHint = edit?.OriginHint;
        Products = [_newProduct];
        Product = _newProduct;
        PackageType = PackageTypes[0];
        Refresh = new AsyncRelayCommand(RefreshAsync, () => !Busy);
        ChooseTarget = new AsyncRelayCommand(async () =>
        {
            if (chooseTarget == null) return;
            var selected = await chooseTarget();
            if (selected == null) return;
            var relative = Path.GetRelativePath(_store.ArchiveFolder, selected);
            if (relative != "." && !LocalArchiveStore.TransferPath(relative))
            {
                Status = Get("OutsideArchive");
                return;
            }
            TargetFolder = relative == "." ? Path.GetFileName(TargetFolder ?? "Installer") :
                Path.Combine(relative, Path.GetFileName(TargetFolder ?? "Installer"));
        }, () => !Busy && NeedsTarget && chooseTarget != null);
        SelectInstaller = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var files = await chooseFiles(false);
            if (files is [var path])
                await SelectAsync(path, ct);
        }), () => !Busy && _canRead && PendingTransfer == null);
        SelectParts = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var files = await chooseFiles(true);
            if (files.Length != 0)
                await AddPartsAsync(files, ct);
        }), () => !Busy && _canRead && _selection != null && PendingTransfer == null);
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
            var localGames = (_productManifest?.Products ?? []).Where(IsIndependentGroup)
                .Select(product => product.Id.ToString("N")).ToHashSet(StringComparer.Ordinal);
            var choices = _games.Values.Where(choice => IsMainGame ? choice.Link.Key.Kind == LocalArchiveGameKind.Library :
                choice.Link.Key.Kind != LocalArchiveGameKind.Local || localGames.Contains(choice.Link.Key.Id) ||
                choice.Link.Key == GameLink?.Key).ToArray();
            if (await _chooseGame(choices, GameLink) is { } choice)
                SetGameLink(choice.Link);
        }, () => !Busy && _canRead && ShowGamePicker);
        ClearGame = new RelayCommand(() => SetGameLink(null), () => !Busy && ShowGamePicker && GameLink != null);
        NewMainGame = new RelayCommand(() =>
        {
            _mainChoiceChanged = _newIndependentGame = true;
            _mainGameLink = null;
            _productChosen = false;
            UpdateProductChoices(null);
            GameLinkChanged();
        }, () => !Busy && _canRead && IsMainGame);
        Import = new AsyncRelayCommand(ImportAsync, CanImport);
        ReturnTransfer = new AsyncRelayCommand(ct => PerformAsync(async () =>
        {
            var retained = await _store.ReturnTransferAsync(ct);
            PendingTransfer = null;
            CanReturn = false;
            ClearSelection();
            Status = retained == null ? Get("Returned") : string.Format(Get("ReturnedCopiesRetained"), retained);
        }), () => !Busy && CanReturn && PendingTransfer != null);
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
            ShowVariantName = edit.Type == LocalArchivePackageType.MainGame && edit.Name != edit.Title;
            // Populate the form from the already loaded metadata. Only a membership
            // change will require inspecting or hashing the actual files.
            LocalArchiveSelectionFile Recorded(string path)
            {
                var file = catalog.Index.Files[path];
                return new(path, file.RecordedStamp ?? new(default, file.Bytes, 0, 0, 0, 0), file.ParentIdentity);
            }
            var existing = edit.Original.Companions.Select(path => new LocalArchivePartCandidate(Recorded(path), true)).ToArray();
            _selection = new(Recorded(edit.Original.Entry), edit.Original.Platform, existing, false, ZipEntry: edit.Original.ZipEntry);
            foreach (var part in existing) AddPart(part.File, true);
            SelectionChanged();
            _canRead = true;
            RefreshCommands();
        }
    }

    public IReadOnlyList<TypeChoice> PackageTypes { get; } = Enum.GetValues<LocalArchivePackageType>()
        .Select(type => new TypeChoice(type, Get(type.ToString()))).ToArray();
    public ObservableCollection<PartChoice> Parts { get; } = [];
    public IAsyncRelayCommand Refresh { get; }
    public IAsyncRelayCommand ChooseTarget { get; }
    public IAsyncRelayCommand ReturnTransfer { get; }
    public string ReturnLabel => Get("ReturnTransfer");
    public IAsyncRelayCommand SelectInstaller { get; }
    public IAsyncRelayCommand SelectParts { get; }
    public IAsyncRelayCommand OpenFolder { get; }
    public IAsyncRelayCommand Import { get; }
    public IAsyncRelayCommand ChooseGame { get; }
    public IRelayCommand ClearGame { get; }
    public bool ShowGamePicker => _chooseGame != null;
    public IRelayCommand NewMainGame { get; }
    public string NewMainGameLabel => Get("NewMainGame");
    public string? MainChoiceText
    {
        get
        {
            if (!IsMainGame || _mainChoice?.Preview is not { } target) return null;
            if (target.Conflict) return Get("AssignmentChanged");
            if (target.Group is not { } group) return Get("NewMainGamePreview");
            var title = _productManifest?.Products.FirstOrDefault(entry => entry.Id == group)?.Title ?? MainTitle;
            var text = string.Format(Get("MainGameTarget"), title);
            return target.RemoveSource ? text + "\n" + Get("MainGameRemoveEmpty") : text;
        }
    }
    public bool HasGameLink => GameLink != null;
    public bool HasContextSuggestion => !IsMainGame && !_linkChosen && GameLink != null;
    public string GameLinkText => LocalArchiveGameChoices.Describe(GameLink, _games);
    public string LinkLabel => Get("LinkLabel");
    public string ContextSuggestionLabel => Get("ContextSuggestion");
    public string ChooseGameLabel => Get(IsMainGame ? "LinkExistingGame" : "LinkChoose");
    public string ClearGameLabel => Get("LinkClear");
    public string OriginLabel => Get("OriginHint");
    public IRelayCommand CancelImport { get; }

    public string DialogTitle => Get(IsEdit ? "Edit" : "Add");
    public bool IsEdit => _edit != null;
    public bool IsMainGame => PackageType?.Type == LocalArchivePackageType.MainGame;
    public bool ShowProductChoice => IsMainGame && Products.Count > 1;
    public bool ShowTitle => IsMainGame && (IsNewProduct || IsEdit && Product?.Id == _edit?.Key.Product);
    public bool ShowPackageName => !IsMainGame || ShowVariantName;
    public string VariantNameLabel => Get("VariantName");
    private string? MainTitle => ShowTitle ? Title?.Trim() : Product?.Title;
    private string? EffectiveName => IsMainGame ? ShowVariantName ? Optional(PackageName) ?? MainTitle : MainTitle : PackageName?.Trim();
    private string? LinkedTitle
    {
        get
        {
            if (GameLink is not { IsValid: true } link) return null;
            var title = Optional(_games.GetValueOrDefault(link.Key)?.Title);
            return LocalArchiveManifest.IsLabel(title, 256) ? title : link.TitleHint;
        }
    }
    private string? GroupTitle => IsMainGame ? MainTitle : Optional(LinkedTitle) ?? EffectiveName;
    private Guid? MainDestination => Product?.Id ?? (_edit is { Original.Type: not LocalArchivePackageType.MainGame } ? _edit.Key.Product : null);
    public string ArchivePath => _store.ArchiveFolder;
    public string OpenLabel => Get("OpenFolder");
    public string RefreshLabel => Get("Refresh");
    public string ProductLabel => Get(_mainGameLink == null ? "Product" : "ArchiveGroup");
    public string TitleLabel => Get("GameTitle");
    public string TypeLabel => Get("PackageType");
    public string NameLabel => Get("Name");
    public string VersionLabel => Get("Version");
    public string UnknownVersion => GameArchiveStrings.Get("Unknown", "Unknown");
    public string LanguageLabel => Get("Language");
    public string InstallerLabel => Get("Installer");
    public string PickInstallerLabel => Get("PickInstaller");
    public string PickPartsLabel => Get("PickParts");
    public string PlatformLabel => Get("Platform");
    public string ConfirmationLabel => Get("ConfirmParts");
    public string AddLabel => Get(IsEdit ? "Save" : PendingTransfer != null ? "ResumeTransfer" :
        _selection?.Transfer?.Kind == LocalTransferKind.External ? "CopyRegister" :
        NeedsTarget ? "MoveRegister" : "Register");
    public bool NeedsTarget => _selection?.Transfer != null;
    public bool ShowForm => PendingTransfer == null;
    public string TargetLabel => Get("TargetFolder");
    public string ChooseTargetLabel => Get("ChooseTarget");
    public string? TargetPath => NeedsTarget ? Path.Combine(_store.ArchiveFolder, TargetFolder ?? "") : null;
    public string? TransferHint => _selection == null ? null : Get(_selection.Transfer?.Kind switch
    {
        LocalTransferKind.External => "CopyHint",
        LocalTransferKind.Gog => "MoveGogHint",
        LocalTransferKind.Itch => "MoveItchHint",
        _ => "RegisterHint"
    });
    public string PendingHint => Get(_returning ? "PendingReturn" : _registeredPending ?
        "PendingRegistered" : "PendingTransfer") + Environment.NewLine + PendingTransfer;
    public string CloseLabel => Get("Close");
    public string CancelLabel => Get("CancelImport");
    public bool IsNewProduct => Product?.Id == null;
    public bool HasInstaller => _selection != null || IsEdit;
    public bool CanEditParts => HasInstaller;
    public string? Installer => _selection?.Entry.Path ?? _edit?.Original.Entry;
    public string? InstallerName => Installer == null ? null : Path.GetFileName(Installer);
    public string? InstallerDirectory => Installer == null ? null : Path.GetDirectoryName(Installer);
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
    public string? RequiredDetails => !HasInstaller ? null : _selection?.ZipEntries != null && _selection.ZipEntry == null ? Get("ZipChooseEntry") :
        IsMainGame && !LocalArchiveManifest.IsLabel(MainTitle, 256) ? Get("NeedTitle") :
        !LocalArchiveManifest.IsLabel(EffectiveName, 256) ? Get("NeedName") : null;

    partial void OnProductChanged(ProductChoice? value)
    {
        OnPropertyChanged(nameof(IsNewProduct));
        OnPropertyChanged(nameof(ShowTitle));
        if (value?.Id != null) _newIndependentGame = false;
        if (!_choosingProduct && !Busy && IsMainGame && value != null)
            _productChosen = true;
        RefreshMainChoice();
        FormChanged();
    }

    partial void OnProductsChanged(IReadOnlyList<ProductChoice> value) => OnPropertyChanged(nameof(ShowProductChoice));

    partial void OnPackageTypeChanged(TypeChoice? value)
    {
        if (IsMainGame && !IsEdit && !ShowVariantName && IsNewProduct &&
            Title == _suggestedTitle && !string.IsNullOrWhiteSpace(PackageName))
        {
            Title = PackageName;
        }
        if (IsMainGame && !string.IsNullOrWhiteSpace(PackageName) &&
            PackageName != MainTitle && (IsEdit || PackageName != _suggestedName))
            ShowVariantName = true;
        foreach (var property in new[] { nameof(IsMainGame), nameof(ShowProductChoice), nameof(ShowTitle),
            nameof(ShowPackageName), nameof(ShowGamePicker), nameof(ChooseGameLabel) })
            OnPropertyChanged(property);
        GameLinkChanged();
    }

    partial void OnTitleChanged(string? value)
    {
        if (!_settingSuggestions && !IsEdit && IsMainGame && PackageName == _suggestedName)
        {
            _suggestedName = value;
            PackageName = value;
        }
        FormChanged();
    }

    partial void OnPackageNameChanged(string? value) => FormChanged();
    partial void OnShowVariantNameChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowPackageName));
        FormChanged();
    }
    partial void OnVersionChanged(string? value) => FormChanged();
    partial void OnLanguageChanged(string? value) => FormChanged();
    partial void OnOriginHintChanged(string? value) => FormChanged();
    partial void OnConfirmedPartsChanged(bool value) => FormChanged();
    partial void OnBusyChanged(bool value) => RefreshCommands();
    partial void OnTargetFolderChanged(string? value)
    {
        if (value != _suggestedTarget)
        {
            _targetEdited = true;
            _targetRevision++;
            _checkingTarget = false;
        }
        OnPropertyChanged(nameof(TargetPath));
        Import?.NotifyCanExecuteChanged();
    }
    partial void OnCanReturnChanged(bool value) => ReturnTransfer?.NotifyCanExecuteChanged();
    partial void OnPendingTransferChanged(string? value)
    {
        OnPropertyChanged(nameof(ShowForm));
        OnPropertyChanged(nameof(PendingHint));
        OnPropertyChanged(nameof(AddLabel));
        RefreshCommands();
    }

    private void FormChanged()
    {
        OnPropertyChanged(nameof(RequiredDetails));
        UpdateTargetSuggestion();
        Import?.NotifyCanExecuteChanged();
    }

    private void UpdateTargetSuggestion()
    {
        if (_settingSuggestions || !NeedsTarget || _targetEdited)
            return;
        var name = IsMainGame ? MainTitle : EffectiveName;
        if (string.IsNullOrWhiteSpace(name)) return;
        var group = IsMainGame ? null : LinkedTitle;
        // An existing main game can have multiple independent installer
        // versions without forcing an existing package directory to be reused.
        if (IsMainGame && Product?.Id != null && ShowVariantName && !string.IsNullOrWhiteSpace(PackageName))
            name = PackageName.Trim();
        var proposal = LocalArchiveStore.SuggestedTargetPath(name, group);
        if (proposal == _targetProposal) return;
        _targetProposal = proposal;
        _suggestedTarget = proposal;
        TargetFolder = proposal;
        _checkingTarget = true;
        TargetSuggestionReady = CheckTargetSuggestionAsync(name, group, ++_targetRevision);
    }

    private string? _targetProposal;
    private async Task CheckTargetSuggestionAsync(string name, string? group, int revision)
    {
        try
        {
            var next = await _store.SuggestTargetAsync(name, parentTitle: group);
            if (revision == _targetRevision && TargetFolder == _suggestedTarget)
            {
                _suggestedTarget = next;
                TargetFolder = next;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The import's existing no-replace checks remain authoritative.
            // Keep the readable proposed path available for correction.
        }
        finally
        {
            if (revision == _targetRevision)
            {
                _checkingTarget = false;
                Import?.NotifyCanExecuteChanged();
            }
        }
    }

    private void RefreshCommands()
    {
        Refresh.NotifyCanExecuteChanged();
        SelectInstaller.NotifyCanExecuteChanged();
        ChooseTarget.NotifyCanExecuteChanged();
        ReturnTransfer?.NotifyCanExecuteChanged();
        SelectParts.NotifyCanExecuteChanged();
        OpenFolder.NotifyCanExecuteChanged();
        ChooseGame.NotifyCanExecuteChanged();
        ClearGame.NotifyCanExecuteChanged();
        NewMainGame.NotifyCanExecuteChanged();
        Import.NotifyCanExecuteChanged();
    }

    private async Task RefreshAsync(CancellationToken ct)
    {
        _canRead = false;
        await PerformAsync(async () =>
        {
            await LoadProductsAsync(Product?.Id, ct);
            await RefreshPendingAsync(ct);
            _canRead = true;
        });
    }

    private async Task RefreshPendingAsync(CancellationToken ct)
    {
        var pending = await _store.PendingTransferAsync(ct);
        _returning = pending?.Returning == true;
        _registeredPending = pending?.Registered == true;
        PendingTransfer = pending?.Description;
        CanReturn = pending is { Registered: false };
        OnPropertyChanged(nameof(PendingHint));
        FormChanged();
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
        UpdateProductChoices(selected);
    }

    private static bool IsIndependentGroup(LocalArchiveProduct product) =>
        product.Packages.Any(package => package.Type == LocalArchivePackageType.MainGame && package.GameLink?.IsValid != true);

    private void UpdateProductChoices(Guid? selected)
    {
        var link = _mainGameLink is { IsValid: true } valid ? valid.Key : (LocalArchiveGameKey?)null;
        var libraryGroup = link is { } key ? _games.GetValueOrDefault(key)?.LocalProduct : null;
        var eligible = (_productManifest?.Products ?? []).Where(product => link is { } target
            ? (LocalArchiveMainChoice.HasMainLink(product, target) || product.Id == libraryGroup) &&
                LocalArchiveMainChoice.CanLinkMain(product, target, _edit?.Key.Package)
            : IsIndependentGroup(product)).ToArray();
        var ordered = eligible
            .OrderBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(group => group.Select((product, index) => new ProductChoice(product.Id,
                group.Count() > 1 ? product.Title + " · " +
                    (product.Packages.FirstOrDefault(package => package.Type == LocalArchivePackageType.MainGame)?.Entry ?? Get("NoPackages") + " " + (index + 1)) : product.Title,
                product.Title)));
        var choices = link == null ? [_newProduct, .. ordered] : ordered.ToArray();
        var choice = choices.FirstOrDefault(entry => entry.Id == selected);
        if (choice == null && selected.HasValue && _edit?.Key.Product == selected &&
            _productManifest?.Products.FirstOrDefault(entry => entry.Id == selected) is { } source)
            choice = new ProductChoice(source.Id, source.Title, source.Title);
        choice ??= link != null && choices.Length == 1 ? choices[0] : _newProduct;
        _choosingProduct = true;
        try
        {
            Products = choices;
            if (Product == choice)
                OnPropertyChanged(nameof(Product));
            else
                Product = choice;
        }
        finally { _choosingProduct = false; }
        OnPropertyChanged(nameof(ProductLabel));
        RefreshMainChoice();
    }

    private void RefreshGameChoices()
    {
        if (_gameChoices != null)
            _games = _gameChoices(_productManifest).DistinctBy(choice => choice.Link.Key).ToDictionary(choice => choice.Link.Key);
        OnPropertyChanged(nameof(GameLinkText));
    }

    private void SetGameLink(LocalArchiveGameLink? link)
    {
        if (IsMainGame)
        {
            _mainGameLink = link;
            _mainChoiceChanged = true;
            _newIndependentGame = false;
            _productChosen = false;
            UpdateProductChoices(link == null ? _edit?.Key.Product : Product?.Id);
        }
        else
        {
            _linkChosen = true;
            _gameLink = link;
        }
        GameLinkChanged();
    }

    private void GameLinkChanged()
    {
        OnPropertyChanged(nameof(GameLinkText));
        OnPropertyChanged(nameof(HasGameLink));
        OnPropertyChanged(nameof(HasContextSuggestion));
        RefreshMainChoice();
        ChooseGame?.NotifyCanExecuteChanged();
        ClearGame?.NotifyCanExecuteChanged();
        FormChanged();
    }

    private void RefreshMainChoice()
    {
        _mainChoice = null;
        if (IsMainGame && (_mainChoiceChanged || _productChosen || _edit == null && _mainGameLink != null))
        {
            var manifest = _productManifest ?? new LocalArchiveManifest(LocalArchiveManifest.CurrentVersion, Guid.Empty, [], []);
            var preferred = _productChosen || Product?.Id != _edit?.Key.Product ? Product?.Id : null;
            if (preferred == null && _mainGameLink is { } link && _games.GetValueOrDefault(link.Key)?.LocalProduct is { } known &&
                Products.Any(product => product.Id == known))
                preferred = known;
            var newGroup = _newIndependentGame || _productChosen && Product?.Id == null && _edit != null && _mainGameLink == null;
            var result = LocalArchiveMainChoice.Resolve(manifest, _mainGameLink, preferred, newGroup, _edit?.OriginalProduct, _edit?.Key.Package);
            _mainChoice = new(preferred, newGroup, result);
        }
        OnPropertyChanged(nameof(MainChoiceText));
        NewMainGame?.NotifyCanExecuteChanged();
    }

    private async Task SelectAsync(string path, CancellationToken ct)
    {
        ClearSelection();
        var selection = await _store.InspectImportAsync(path, ct);
        _selection = selection;
        ZipChoices = selection.ZipEntries?.Select(entry => new ZipChoice(entry.Path, entry.Platform.ToString())).ToArray() ?? [];
        OnPropertyChanged(nameof(ZipChoices));
        OnPropertyChanged(nameof(ShowZipChoices));
        ZipInstaller = ZipChoices.SingleOrDefault(choice => choice.Path == selection.ZipEntry);
        foreach (var candidate in selection.Candidates)
            AddPart(candidate.File, candidate.Suggested);
        var proposal = LocalArchiveImportSuggestions.FromPath(selection.Entry.Path);
        _settingSuggestions = true;
        try
        {
            if (Title == _suggestedTitle)
            {
                _suggestedTitle = proposal.Name;
                Title = proposal.Name;
            }
            if (PackageName == _suggestedName)
            {
                _suggestedName = proposal.Name;
                PackageName = proposal.Name;
            }
            if (Version == _suggestedVersion)
            {
                _suggestedVersion = proposal.Version;
                Version = proposal.Version;
            }
            if (!_linkChosen) _gameLink = _suggestGame?.Invoke(selection);
        }
        finally { _settingSuggestions = false; }
        GameLinkChanged();
        SelectionChanged();
        await TargetSuggestionReady;
    }

    internal Task PrefillAsync(string[] paths) => PerformAsync(async () =>
    {
        if (!_canRead || PendingTransfer != null || paths.Length == 0) return;
        var entries = paths.Length == 1 && LocalArchiveZip.IsZip(paths[0]) ? paths : paths.Where(LocalArchiveZip.IsInstaller).ToArray();
        if (entries.Length != 1)
        {
            Status = Get("SelectOneInstaller") + Environment.NewLine + string.Join(Environment.NewLine, entries);
            return;
        }
        await SelectAsync(entries[0], CancellationToken.None);
        await AddPartsAsync(paths, CancellationToken.None);
    });

    private async Task AddPartsAsync(string[] paths, CancellationToken ct)
    {
        var added = await _store.InspectImportCompanionsAsync(_selection!, paths, ct);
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
        var part = new PartChoice(file, _selection!.Entry.Path, selected);
        part.PropertyChanged += OnPartChanged;
        Parts.Add(part);
    }

    private void OnPartChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => SelectionChanged();

    private void ClearSelection()
    {
        _selection = null;
        ZipChoices = [];
        ZipInstaller = null;
        OnPropertyChanged(nameof(ZipChoices));
        OnPropertyChanged(nameof(ShowZipChoices));
        _targetRevision++;
        _checkingTarget = false;
        _targetProposal = null;
        foreach (var part in Parts)
            part.PropertyChanged -= OnPartChanged;
        Parts.Clear();
        SelectionChanged();
    }

    private void SelectionChanged()
    {
        ConfirmedParts = false;
        foreach (var property in new[] { nameof(Installer), nameof(InstallerName), nameof(InstallerDirectory), nameof(Platform), nameof(TotalSize), nameof(NeedsConfirmation), nameof(HasInstaller), nameof(CanEditParts), nameof(RequiredDetails), nameof(NeedsTarget), nameof(TransferHint), nameof(TargetPath), nameof(AddLabel) })
            OnPropertyChanged(property);
        RefreshCommands();
    }

    private bool CanImport() => !Busy && _canRead && (PendingTransfer != null ? !_returning : HasInstaller && PackageType != null &&
        !_checkingTarget && _mainChoice?.Preview.Conflict != true && LocalArchiveManifest.IsLabel(GroupTitle, 256) && LocalArchiveManifest.IsLabel(EffectiveName, 256) &&
        (_selection?.ZipEntries == null || _selection.ZipEntry != null) &&
        LocalArchiveManifest.OptionalLabel(Optional(Version), 256) && LocalArchiveManifest.OptionalLabel(Optional(Language), 64) &&
        LocalArchiveManifest.OptionalLabel(Optional(OriginHint), 256) &&
        (!NeedsConfirmation || ConfirmedParts) && (!NeedsTarget || LocalArchiveStore.TransferPath(TargetFolder ?? "")));

    private Task ImportAsync(CancellationToken ct) => PerformAsync(async () =>
    {
        if (_edit != null)
        {
            SavedEdit = await _store.EditAsync(_edit with
            {
                Destination = IsMainGame ? MainDestination : _edit.Key.Product,
                Title = IsMainGame ? MainTitle! : EditedAdditionalTitle(),
                Name = EffectiveName!, Type = PackageType!.Type, Version = Optional(Version), Language = Optional(Language),
                GameLink = GameLink, MainChoice = IsMainGame ? _mainChoice : null,
                OriginHint = Optional(OriginHint), ConfirmedParts = ConfirmedParts,
                CompanionSelection = CanEditParts ? Parts.Where(part => part.Selected).Select(part => part.File).ToArray() : null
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
        var result = PendingTransfer != null ? await _store.ResumeTransferAsync(progress, ct) : await _store.ImportAsync(new(_selection!, Parts.Where(part => part.Selected).Select(part => part.File).ToArray(),
            IsMainGame ? Product?.Id : null, GroupTitle, PackageType!.Type, EffectiveName!, Optional(Version), Optional(Language),
            ConfirmedParts, GameLink, Optional(OriginHint), TargetFolder) { MainChoice = IsMainGame ? _mainChoice : null },
            progress, ct, groupAdditional: true);
        ImportedResults.Add(result);
        PendingTransfer = null;
        ClearSelection();
        _mainGameLink = _gameLink = null;
        _mainChoiceChanged = _newIndependentGame = _productChosen = false;
        UpdateProductChoices(null);
        _linkChosen = false;
        _suggestedTitle = _suggestedName = _suggestedVersion = _suggestedTarget = null;
        Title = PackageName = Version = Language = OriginHint = TargetFolder = null;
        _targetEdited = false;
        ShowVariantName = false;
        GameLinkChanged();
        Status = Get("Registered");
        try { await LoadProductsAsync(null, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _canRead = false;
            Status = Get("RegisteredRefresh");
        }
    });

    private string EditedAdditionalTitle()
    {
        var original = _edit!.OriginalProduct;
        // A singleton with a formerly derived title can keep its identity
        // while its visible label follows the edited package or association.
        // Existing custom or shared group titles remain intact.
        return original.Packages.Length == 1 && _edit.Original.Type != LocalArchivePackageType.MainGame &&
            (original.Title == _edit.Original.Name || original.Title == _edit.Original.GameLink?.TitleHint)
            ? GroupTitle! : original.Title;
    }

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
            Status = (Import.IsRunning || ReturnTransfer.IsRunning) && (_selection?.Transfer != null || PendingTransfer != null)
                ? Get("TransferFailed") + Environment.NewLine + ex.Message : Get("Unavailable");
        }
        finally
        {
            if (!IsEdit && (Import.IsRunning || ReturnTransfer.IsRunning))
            {
                try
                {
                    await RefreshPendingAsync(CancellationToken.None);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            }
            Busy = false;
            ProgressText = null;
        }
    }

    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
