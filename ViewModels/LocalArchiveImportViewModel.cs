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
    [ObservableProperty] private bool _confirmedParts;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private string? _progressText;

    internal LocalArchiveImportViewModel(LocalArchiveStore store, Func<bool, Task<string[]>> chooseFiles,
        Func<string, CancellationToken, Task<bool>> openFolder)
    {
        _store = store;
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
        Import = new AsyncRelayCommand(ImportAsync, CanImport);
        CancelImport = new RelayCommand(Import.Cancel, () => Import.CanBeCanceled);
        Import.PropertyChanged += (_, _) => CancelImport.NotifyCanExecuteChanged();
    }

    public IReadOnlyList<TypeChoice> PackageTypes { get; } = Enum.GetValues<LocalArchivePackageType>()
        .Select(type => new TypeChoice(type, Get(type.ToString()))).ToArray();
    public ObservableCollection<PartChoice> Parts { get; } = [];
    public IAsyncRelayCommand Refresh { get; }
    public IAsyncRelayCommand SelectInstaller { get; }
    public IAsyncRelayCommand SelectParts { get; }
    public IAsyncRelayCommand OpenFolder { get; }
    public IAsyncRelayCommand Import { get; }
    public IRelayCommand CancelImport { get; }

    public string DialogTitle => Get("Add");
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
    public string AddLabel => Get("Register");
    public string CloseLabel => Get("Close");
    public string CancelLabel => Get("CancelImport");
    public string IntegrityHint => Get("IntegrityHint");
    public bool IsNewProduct => Product?.Id == null;
    public bool HasInstaller => _selection != null;
    public string? Installer => _selection?.Entry.Path;
    public string? Platform => _selection?.Platform switch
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
        IsNewProduct && string.IsNullOrWhiteSpace(Title) ? Get("NeedTitle") :
        string.IsNullOrWhiteSpace(PackageName) ? Get("NeedName") : null;

    partial void OnProductChanged(ProductChoice? value) => FormChanged(nameof(IsNewProduct));
    partial void OnPackageTypeChanged(TypeChoice? value) => FormChanged();
    partial void OnTitleChanged(string? value) => FormChanged();
    partial void OnPackageNameChanged(string? value) => FormChanged();
    partial void OnVersionChanged(string? value) => FormChanged();
    partial void OnLanguageChanged(string? value) => FormChanged();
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
        var ordered = (manifest?.Products ?? []).OrderBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(product => product.Title, StringComparer.CurrentCultureIgnoreCase)
            .SelectMany(group => group.Select(product => new ProductChoice(product.Id,
                group.Count() > 1 ? product.Title + " · " + product.Packages[0].Entry : product.Title)));
        Products = [_newProduct, .. ordered];
        var choice = Products.FirstOrDefault(entry => entry.Id == selected) ?? _newProduct;
        if (Product == choice)
            OnPropertyChanged(nameof(Product));
        else
            Product = choice;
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

    private bool CanImport() => !Busy && _canRead && _selection != null && PackageType != null && Product != null &&
        (!IsNewProduct || LocalArchiveManifest.IsLabel(Title?.Trim(), 256)) && LocalArchiveManifest.IsLabel(PackageName?.Trim(), 256) &&
        LocalArchiveManifest.OptionalLabel(Optional(Version), 256) && LocalArchiveManifest.OptionalLabel(Optional(Language), 64) &&
        (!NeedsConfirmation || ConfirmedParts);

    private Task ImportAsync(CancellationToken ct) => PerformAsync(async () =>
    {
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
            Product!.Id, Title?.Trim(), PackageType!.Type, PackageName!.Trim(), Optional(Version), Optional(Language), ConfirmedParts),
            progress, ct);
        ClearSelection();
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
            var message = Get(ex.Failure.ToString());
            Status = ex.Subject == null ? message : message + Environment.NewLine + ex.Subject;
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
