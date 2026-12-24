using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

internal sealed record LocalMediaCategory(MediaNode Node, string Name)
{
    public override string ToString() => Name;
}

internal sealed record LocalMediaUse(bool Install, string Name)
{
    public override string ToString() => Name;
}

internal sealed record LocalCopyOption(LocalCopyScope Scope, string Name)
{
    public override string ToString() => Name;
}

internal sealed partial class LocalMediaSetupViewModel : ViewModelBase
{
    private readonly LocalGameInstaller _installer;
    private readonly IReadOnlyDictionary<string, string>? _existingEnvironment;
    private readonly string _libraryRoot;
    private string? _suggestedDestination;
    private string? _suggestedPrefix;

    [ObservableProperty] private string _title = "";
    [ObservableProperty] private string _sourceFile = "";
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private string _prefix = "";
    [ObservableProperty] private string _arguments = "";
    [ObservableProperty] private string _workingDirectory = "";
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _windowsTarget = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _copy;
    [ObservableProperty] private LocalMediaCategory? _category;
    [ObservableProperty] private LocalMediaUse? _use;
    [ObservableProperty] private LocalCopyOption? _copyOption;
    [ObservableProperty] private LocalInstallStateOption? _platform;
    [ObservableProperty] private LocalInstallRunner? _runner;

    internal sealed record LocalInstallStateOption(LocalInstallPlatform Platform, string Name)
    {
        public override string ToString() => Name;
    }

    public IReadOnlyList<LocalMediaCategory> Categories { get; }
    public IReadOnlyList<LocalInstallRunner> Runners { get; }
    public IReadOnlyList<LocalMediaUse> Uses { get; } =
        [new(false, Get("Direct", "Use directly")), new(true, Get("Install", "Install"))];
    public IReadOnlyList<LocalInstallStateOption> Platforms { get; } = [new(LocalInstallPlatform.Linux, "Linux"), new(LocalInstallPlatform.Windows, "Windows")];
    public IReadOnlyList<LocalCopyOption> CopyOptions { get; } =
        [new(LocalCopyScope.File, Get("CopyFile", "Only the selected file")),
         new(LocalCopyScope.Folder, Get("CopyFolder", "Entire source folder and subfolders")),
         new(LocalCopyScope.Selection, Get("CopySelection", "Selected files and folders"))];

    internal IReadOnlyList<string> CopySelection { get; private set; } = [];
    public IEnumerable<string> CopySelectionDisplay => CopySelection.Select(path => Path.GetRelativePath(CopySourceDirectory, path));
    public string? SourceFolder { get; private set; }
    internal LocalInstallerSource? InstallerSource { get; private set; }
    public bool IsAdditional { get; }
    public bool IsGeneralAdditional { get; private set; }
    public string AdditionalGameLabel => Get("AdditionalGame", "Game");
    public bool ShowLegacyAdditionalPrefix => IsAdditional && !IsGeneralAdditional;
    public bool ShowAdditionalPrefixDetails => IsGeneralAdditional && ShowsWindows;
    public bool CanMakeWorkingCopy { get; private set; }
    [ObservableProperty] private bool _makeWorkingCopy;
    public string WorkingCopyLabel { get; private set; } = "";
    public string WorkingCopyHint => Get("AdditionalCopyHint",
        "Use a working copy for installers that write beside their files. Direct execution can write to the archive.");
    internal void ConfigureAdditionalSource(LocalInstallerSource source, string info, long? archiveBytes)
    {
        IsGeneralAdditional = true;
        CanMakeWorkingCopy = archiveBytes != null;
        WorkingCopyLabel = archiveBytes is { } bytes
            ? string.Format(Get("AdditionalCopy", "Create a temporary working copy ({0})"), StoreDiskSpaceHelper.FormatByteSize(bytes)) : "";
        SetArchiveSource(source, Title, info);
        RefreshPreview();
    }
    public bool IsNew => !IsAdditional;
    public bool HasSource => SourceFile.Length != 0;
    public bool ShowsUse => IsNew && InstallerSource != null && CanChooseSource;
    public bool IsInstalling => Use?.Install == true || IsAdditional;
    public bool ShowsCopy => IsNew && HasSource && !IsInstalling;
    public bool ShowsCopyOptions => ShowsCopy && Copy;
    public bool ShowsSelection => ShowsCopyOptions && CopyOption?.Scope == LocalCopyScope.Selection;
    public bool ShowsDestination => IsInstalling || ShowsCopyOptions;
    public bool ShowsWindows => IsInstalling && Platform?.Platform == LocalInstallPlatform.Windows;
    public bool CanChangeEnvironment => IsNew && ShowsWindows;
    public bool Ready => HasSource && !Busy;
    public string WindowTitle => IsAdditional ? Get("Additional", "Install additional software") : Strings.Ctx_Media_Add;
    public string DestinationLabel => IsInstalling ? Get("Destination", "Install directory") : Get("CopyDestination", "Copy destination");
    public string ActionLabel => IsInstalling ? Get("Install", "Install") : Get("Add", "Add to library");
    public string PrefixDisplay => IsAdditional && Runner != null ? EffectiveExistingPrefix(Runner) ?? Prefix : Prefix;
    public bool CanChooseSource => ArchiveSourceInfo.Length == 0;
    public string ArchiveSourceInfo { get; private set; } = "";

    internal MediaItem Draft { get; }
    internal ImportBatch? Batch { get; set; }
    internal ImportBatch? MultipartDirectBatch { get; set; }
    internal sealed record ImportBatch(IReadOnlyList<Avalonia.Platform.Storage.IStorageFile> Files);

    internal LocalMediaSetupViewModel(string libraryRoot, IReadOnlyList<LocalMediaCategory> categories,
        MediaNode node, IReadOnlyList<LocalInstallRunner> runners, LocalGameInstaller installer,
        MediaItem? existingItem = null, string? existingDestination = null, LocalInstallPlatform? existingPlatform = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        _libraryRoot = libraryRoot;
        _installer = installer;
        _existingEnvironment = environment;
        Categories = categories;
        Runners = runners;
        Draft = existingItem ?? new MediaItem();
        IsAdditional = existingItem != null;
        Category = Categories.FirstOrDefault(entry => ReferenceEquals(entry.Node, node));
        Destination = existingDestination ?? "";
        Title = existingItem?.Title ?? "";
        Runner = Runners.FirstOrDefault();
        Prefix = existingItem?.PrefixPath ?? "";
        Platform = Platforms.First(choice => choice.Platform == (existingPlatform ?? LocalInstallPlatform.Linux));
        Use = Uses[IsAdditional ? 1 : 0];
        CopyOption = CopyOptions[0];
    }

    internal void SetSource(string file, LocalInstallerSource? installer, string? folder = null)
    {
        var oldTitle = Path.GetFileNameWithoutExtension(SourceFile);
        var wasEmpty = !HasSource;
        SourceFile = file;
        SourceFolder = folder;
        InstallerSource = installer;
        MultipartDirectBatch = null;
        CopySelection = [];
        CopyOption = CopyOptions[folder == null ? 0 : 1];
        if (!IsAdditional)
        {
            if (wasEmpty || Title == oldTitle)
                Title = Path.GetFileNameWithoutExtension(file);
            Platform = Platforms.First(choice => choice.Platform == (installer?.Platform ?? LocalInstallPlatform.Linux));
            Use = Uses[installer?.RecommendInstall == true ? 1 : 0];
        }
        Refresh();
    }

    internal void SetArchiveSource(LocalInstallerSource source, string title, string info)
    {
        ArchiveSourceInfo = info;
        SetSource(source.Path, source);
        if (IsNew)
        {
            Title = title;
            Use = Uses[1];
            if (source.Platform == LocalInstallPlatform.Windows && !IsInstalledRunner(Runner))
                Runner = Runners.FirstOrDefault(IsInstalledRunner) ?? Runner;
        }
    }

    public ArchiveDlcSelectionViewModel? ArchiveDlcs { get; internal set; }
    public LocalArchiveFamilySelectionViewModel? LocalFamily { get; internal set; }
    internal Func<Avalonia.Controls.Window, Task<bool>>? ConfirmArchiveInstall { get; set; }

    private static bool IsInstalledRunner(LocalInstallRunner? runner) =>
        runner != null && LocalGameInstaller.ResolveTool(runner.Executable) != null &&
        (runner.Runtime != WinePrefixRuntime.Umu ||
            RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, runner.ProtonPath) != null);

    internal void AddCopySelection(IEnumerable<string> paths)
    {
        CopySelection = CopySelection.Concat(paths).Distinct(StringComparer.Ordinal).ToArray();
        OnPropertyChanged(nameof(CopySelectionDisplay));
    }

    internal string CopySourceDirectory => SourceFolder ?? Path.GetDirectoryName(SourceFile)!;

    internal LocalInstallRequest GetInstallRequest()
    {
        if (InstallerSource == null || Platform == null || Platform.Platform != InstallerSource.Platform)
            throw new IOException(Get("UnsupportedInstaller", "Select an executable installer for the chosen platform."));
        if (string.IsNullOrWhiteSpace(Destination) || !Path.IsPathFullyQualified(Destination))
            throw new IOException(Get("UnsafeTarget", "Choose a separate, safe installation directory."));

        var windows = ShowsWindows;
        if (windows && (Runner == null || LocalGameInstaller.ResolveTool(Runner.Executable) == null))
            throw new IOException(Get("MissingRunner", "Select an installed Windows runner."));
        if (windows && Runner!.Runtime == WinePrefixRuntime.Umu &&
            RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, Runner.ProtonPath) == null)
            throw new IOException(Get("MissingProton", "Select an installed Proton version."));
        if (windows && string.IsNullOrWhiteSpace(WindowsTarget))
            throw new IOException(Get("MappingUnavailable", "No usable Windows drive mapping reaches the selected directory."));

        return new(InstallerSource, Platform.Platform, Destination.Trim(), Arguments, WorkingDirectory.Trim(),
            windows ? Runner : null, windows ? Prefix : null, windows ? WindowsTarget : null, GetInstallEnvironment(windows), IsAdditional);
    }

    internal IReadOnlyDictionary<string, string> GetInstallEnvironment(bool windows)
    {
        var environment = _existingEnvironment?.ToDictionary(StringComparer.Ordinal) ?? new Dictionary<string, string>();
        if (windows && !IsAdditional && Runner!.ProfileId != null && Category is { } category &&
            EnvironmentForRunner?.Invoke(Runner, category.Node) is { } overrides)
            foreach (var (key, value) in overrides)
                // A new game uses the prefix the user chose in this dialog.
                if (key is not ("WINEPREFIX" or "STEAM_COMPAT_DATA_PATH"))
                    environment[key] = value;

        return environment;
    }

    internal Func<LocalInstallRunner, MediaNode, IReadOnlyDictionary<string, string>>? EnvironmentForRunner { get; set; }

    internal void Validate()
    {
        if (!HasSource || Category == null || string.IsNullOrWhiteSpace(Title))
            throw new IOException(Get("Required", "Choose a file and category and enter a title."));
        if (IsInstalling)
            _ = GetInstallRequest();
        if (ShowsCopyOptions && !Path.IsPathFullyQualified(Destination))
            throw new IOException(Get("CopyDestinationRequired", "Enter an absolute path for the copy destination."));
    }

    private string? EffectiveExistingPrefix(LocalInstallRunner runner)
    {
        if (_existingEnvironment == null)
            return null;
        return WinePrefixService.ResolveExplicitOverride(runner.Runtime, _existingEnvironment, out _)?.CompatRoot;
    }

    partial void OnTitleChanged(string value) => Refresh();
    partial void OnCategoryChanged(LocalMediaCategory? value) => Refresh();
    partial void OnUseChanged(LocalMediaUse? value) => Refresh();
    partial void OnCopyChanged(bool value) => Refresh();
    partial void OnCopyOptionChanged(LocalCopyOption? value) => Refresh();
    partial void OnRunnerChanged(LocalInstallRunner? value) => Refresh();
    partial void OnPlatformChanged(LocalInstallStateOption? value) => Refresh();
    partial void OnDestinationChanged(string value) => RefreshPreview();
    partial void OnPrefixChanged(string value) => RefreshPreview();
    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(Ready));

    private void Refresh()
    {
        if (IsNew && HasSource)
        {
            if (Destination.Length == 0 || Destination == _suggestedDestination)
            {
                _suggestedDestination = DefaultDestination();
                Destination = _suggestedDestination;
            }
            if (Prefix.Length == 0 || Prefix == _suggestedPrefix)
            {
                _suggestedPrefix = Path.Combine("Prefixes", Draft.Id + "_" + PrefixPathHelper.SanitizePrefixFolderName(Title));
                Prefix = _suggestedPrefix;
            }
        }

        RefreshPreview();
        foreach (var property in new[] { nameof(HasSource), nameof(Ready), nameof(ShowsUse), nameof(IsInstalling), nameof(ShowsCopy),
            nameof(ShowsCopyOptions), nameof(ShowsSelection), nameof(ShowsDestination), nameof(ShowsWindows), nameof(CanChangeEnvironment),
            nameof(DestinationLabel), nameof(ActionLabel), nameof(PrefixDisplay), nameof(CopySelectionDisplay) })
            OnPropertyChanged(property);
    }

    private string DefaultDestination()
    {
        var parent = PathHelper.ResolveNodeFolder([Category?.Node.Name ?? ""], Path.Combine(_libraryRoot, "Games"));
        var name = PrefixPathHelper.SanitizePrefixFolderName(Title);
        var target = Path.Combine(parent, name);
        for (var index = 2; PrefixPathHelper.FileSystemEntryExists(target); index++)
            target = Path.Combine(parent, $"{name} ({index})");
        return target;
    }

    private void RefreshPreview()
    {
        try
        {
            WindowsTarget = ShowsWindows && Runner != null && Path.IsPathFullyQualified(Destination)
                ? (IsGeneralAdditional
                    ? _installer.PreviewAdditionalWindowsTarget(Runner, Prefix, Destination.Trim(), _existingEnvironment)
                    : _installer.PreviewWindowsTarget(Runner, Prefix, Destination.Trim(), _existingEnvironment)) ?? "" : "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            WindowsTarget = "";
        }
    }

    public string FileLabel => Get("Source", "Source file");
    public string SelectFilesLabel => Get("ChooseFiles", "Choose file…");
    public string SelectFolderLabel => Get("ChooseFolder", "Choose source folder…");
    public string ChooseLabel => Get("Browse", "Browse…");
    public string UseLabel => Get("Use", "Use");
    public string CategoryLabel => Get("Category", "Category");
    public string RunnerLabel => Get("Runner", "Windows runner");
    public string WindowsTargetLabel => Get("WindowsTarget", "Windows destination");
    public string CopyLabel => Get("CopyToLibrary", "Copy into the library");
    public string AddFilesLabel => Get("CopyAddFiles", "Select files…");
    public string AddFoldersLabel => Get("CopyAddFolders", "Select folders…");
    public string AdvancedLabel => Get("Advanced", "Advanced settings");
    public string PrefixLabel => Get("Prefix", "Prefix");
    public string ArgumentsLabel => Get("Arguments", "Installer arguments");
    public string WorkingDirectoryLabel => Get("WorkingDirectory", "Installer working directory");
    public string PlatformLabel => Get("Platform", "Installer platform");
    public string InstallerHint => IsGeneralAdditional
        ? Get("AdditionalTargetHint", "Choose this existing game directory in the installer. The game's launch settings are kept.")
        : Get("InstallerHint", "Choose this destination in the installer. If you use another folder, select the installed start file afterwards.");
}
