using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogInstallDialogViewModel : ViewModelBase
{
    public sealed record PlatformOption(GogInstallPlatform Platform, string Name);

    public sealed record RunnerOption(
        string Id,
        string Name,
        RunnerVersionKind Kind,
        string Path)
    {
        public string DisplayName => $"{Name} ({(Kind == RunnerVersionKind.Wine ? "Wine" : "Proton")})";
    }

    public sealed record WindowsInstallerPreferenceOption(GogWindowsInstallerPreference Value, string Name);

    public sealed record GogInstallDialogResult(
        string InstallPath,
        GogInstallPlatform Platform,
        RunnerOption? Runner,
        GogWindowsInstallerPreference WindowsInstallerPreference,
        bool CreateDesktopShortcut,
        bool CreateStartMenuShortcuts,
        bool CleanInstall,
        bool KeepOfflineInstallers,
        IReadOnlyList<string>? DlcProductIdsToReinstall = null);

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty]
    private string _installPath = string.Empty;

    [ObservableProperty]
    private PlatformOption? _selectedPlatform;

    [ObservableProperty]
    private RunnerOption? _selectedRunner;

    [ObservableProperty]
    private WindowsInstallerPreferenceOption? _selectedWindowsInstallerPreference;

    [ObservableProperty]
    private bool _createDesktopShortcut;

    [ObservableProperty]
    private bool _createStartMenuShortcuts;

    [ObservableProperty]
    private bool _cleanInstall = true;

    private bool _keepOfflineInstallers;
    private readonly bool _fixedDlcScope;

    [ObservableProperty]
    private string _validationMessage = string.Empty;

    public ObservableCollection<PlatformOption> Platforms { get; } = new();
    public ObservableCollection<RunnerOption> RunnerOptions { get; } = new();
    public ObservableCollection<WindowsInstallerPreferenceOption> WindowsInstallerPreferences { get; } = new();
    public ObservableCollection<GogInstallDlcOption> InstalledDlcOptions { get; } = new();

    public IAsyncRelayCommand BrowseInstallPathCommand { get; }
    public IRelayCommand SelectAllInstalledDlcsCommand { get; }
    public IRelayCommand ClearInstalledDlcSelectionCommand { get; }
    public IRelayCommand<Window?> ConfirmCommand { get; }
    public IRelayCommand<Window?> CancelCommand { get; }

    public event Func<Task<string?>>? RequestBrowseInstallPath;

    public GogInstallDialogResult? Result { get; private set; }

    public bool HasValidationMessage => !string.IsNullOrWhiteSpace(ValidationMessage);
    public bool IsWindowsPlatformSelected => SelectedPlatform?.Platform == GogInstallPlatform.Windows;
    public bool HasRunnerOptions => RunnerOptions.Count > 0;
    public bool ShowMissingRunnerHint => IsWindowsPlatformSelected && !HasRunnerOptions;
    public bool ShowCleanInstallOption { get; }
    public bool IsUpdate { get; }
    public bool ShowDlcReinstallSelection => !IsUpdate && !_fixedDlcScope && CleanInstall && InstalledDlcReinstallCount > 0;
    public bool ShowInstalledDlcReinstallNotice =>
        InstalledDlcReinstallCount > 0 && !ShowDlcReinstallSelection;
    public int InstalledDlcReinstallCount => InstalledDlcOptions.Count;
    public int SelectedDlcReinstallCount => InstalledDlcOptions.Count(static option => option.IsSelected);
    public string InstalledDlcReinstallNoticeText => string.Format(
        T(
            "Gog.Install.InstalledDlcReinstallNoticeFormat",
            "All {0:N0} DLC(s) currently registered as installed will also be reinstalled afterwards."),
        InstalledDlcReinstallCount);
    public string DlcReinstallSelectionHeaderText => string.Format(
        T(
            "Gog.Install.DlcSelectionHeaderFormat",
            "Reinstall DLCs: {0:N0} of {1:N0}"),
        SelectedDlcReinstallCount,
        InstalledDlcReinstallCount);
    public string DlcReinstallSelectionHintText => T(
        "Gog.Install.DlcSelectionHint",
        "Only the selected DLCs will be reinstalled after the clean main-game installation.");
    public string SelectAllInstalledDlcsText => T("Gog.Install.DlcSelectAll", "Select all");
    public string ClearInstalledDlcSelectionText => T("Gog.Install.DlcClearSelection", "Clear selection");
    public string InstallPathLabel => T("Gog.InstallPathLabel", "Install path");
    public string PlatformLabel => T("Gog.InstallPlatformLabel", "Version");
    public string RunnerLabel => T("Gog.InstallRunnerLabel", "Wine/Proton runner");
    public string RunnerMissingHintText => T(
        "Gog.InstallRunnerMissingHint",
        "No Wine/Proton runner configured yet. Configure one in Settings -> Runner.");
    public string WindowsInstallerPreferenceLabel => T("Gog.Install.WindowsInstallerPreferenceLabel", "Windows installer");
    public string CreateDesktopShortcutLabel => T(
        "Gog.Install.CreateDesktopShortcutLabel",
        "Create desktop shortcut");
    public string CreateDesktopShortcutHint => T(
        "Gog.Install.CreateDesktopShortcutHint",
        "Controls the desktop shortcut created by the Windows installer.");
    public string CreateStartMenuShortcutsLabel => T(
        "Gog.Install.CreateStartMenuShortcutsLabel",
        "Create application menu entries");
    public string CreateStartMenuShortcutsHint => T(
        "Gog.Install.CreateStartMenuShortcutsHint",
        "Creates GOG game shortcuts in the desktop environment's application menu.");
    public string CleanInstallLabel => T("Gog.Install.CleanInstallLabel", "Clean install");
    public string CleanInstallHint => T(
        "Gog.Install.CleanInstallHint",
        "Delete existing files in the target folder before installation.");
    public bool ShowOneTimeArchiving { get; }
    public bool CanArchiveInstallers { get; private set; }

    internal void EnableArchiveOption()
    {
        CanArchiveInstallers = true;
        OnPropertyChanged(nameof(CanArchiveInstallers));
        OnPropertyChanged(nameof(KeepOfflineInstallers));
        OnPropertyChanged(nameof(KeepOfflineInstallersHint));
        OnPropertyChanged(nameof(ShowAutomaticArchiving));
    }
    public bool ShowAutomaticArchiving => CanArchiveInstallers && !ShowOneTimeArchiving;
    public bool HasArchivedInstaller { get; }
    public bool KeepOfflineInstallers
    {
        get => CanArchiveInstallers && (!ShowOneTimeArchiving || _keepOfflineInstallers);
        set
        {
            if (CanArchiveInstallers && ShowOneTimeArchiving)
                SetProperty(ref _keepOfflineInstallers, value);
        }
    }

    public string KeepOfflineInstallersHint => !CanArchiveInstallers
        ? T("GameArchive.Configuration.OpenSettings", "Set up the game archive in Settings → Game archive.") : T(
        "Gog.Install.KeepOfflineInstallersHint",
        "Stores the installer for the game and any DLCs reinstalled with it in the configured GOG archive.");
    public string InstallButtonText => T("Button.Install", "Install");
    public string CancelButtonText => T("Button.Cancel", "Cancel");

    public GogInstallDialogViewModel(
        string gameTitle,
        string defaultInstallPath,
        IEnumerable<RunnerVersionConfig>? availableRunnerConfigs,
        IEnumerable<GogInstallPlatform>? availablePlatforms = null,
        GogInstallPlatform? preferredPlatform = null,
        string? preferredRunnerVersionId = null,
        GogWindowsInstallerPreference? preferredWindowsInstallerPreference = null,
        bool isUpdate = false,
        IEnumerable<GogDlcInstallationState>? installedDlcsToReinstall = null,
        bool keepOfflineInstallers = false,
        bool hasArchivedInstaller = false,
        bool allowCleanUpdate = false, bool canArchiveInstallers = true)
    {
        IsUpdate = isUpdate;
        _fixedDlcScope = allowCleanUpdate;
        ShowCleanInstallOption = !isUpdate || allowCleanUpdate;
        CleanInstall = !isUpdate;
        CanArchiveInstallers = canArchiveInstallers;
        ShowOneTimeArchiving = !keepOfflineInstallers;
        HasArchivedInstaller = hasArchivedInstaller;
        Title = T("Gog.Install.DialogTitle", "Install GOG game");
        Message = string.Format(
            T("Gog.Install.DialogMessageFormat", "Install \"{0}\""),
            string.IsNullOrWhiteSpace(gameTitle) ? "GOG" : gameTitle);

        InstallPath = defaultInstallPath ?? string.Empty;

        var platformSet = availablePlatforms?
            .Distinct()
            .ToHashSet() ??
            new HashSet<GogInstallPlatform>
            {
                GogInstallPlatform.Linux,
                GogInstallPlatform.Windows
            };

        if (platformSet.Contains(GogInstallPlatform.Linux))
        {
            Platforms.Add(new PlatformOption(
                GogInstallPlatform.Linux,
                T("Gog.Install.PlatformLinux", "Linux")));
        }

        if (platformSet.Contains(GogInstallPlatform.Windows))
        {
            Platforms.Add(new PlatformOption(
                GogInstallPlatform.Windows,
                T("Gog.Install.PlatformWindows", "Windows")));
        }

        SelectedPlatform = preferredPlatform.HasValue
            ? Platforms.FirstOrDefault(p => p.Platform == preferredPlatform.Value) ?? Platforms.FirstOrDefault()
            : Platforms.FirstOrDefault();

        if (availableRunnerConfigs != null)
        {
            foreach (var runner in availableRunnerConfigs
                         .Where(r => !string.IsNullOrWhiteSpace(r.Id))
                         .Where(r => !string.IsNullOrWhiteSpace(r.Name))
                         .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                         .OrderBy(r => r.Name, MediaSortHelper.NaturalStringComparer))
            {
                RunnerOptions.Add(new RunnerOption(
                    runner.Id.Trim(),
                    runner.Name.Trim(),
                    runner.Kind,
                    runner.Path.Trim()));
            }
        }

        var normalizedPreferredRunnerVersionId = preferredRunnerVersionId?.Trim();
        SelectedRunner = string.IsNullOrWhiteSpace(normalizedPreferredRunnerVersionId)
            ? RunnerOptions.FirstOrDefault()
            : RunnerOptions.FirstOrDefault(r => string.Equals(
                r.Id,
                normalizedPreferredRunnerVersionId,
                StringComparison.Ordinal));

        WindowsInstallerPreferences.Add(new WindowsInstallerPreferenceOption(
            GogWindowsInstallerPreference.AutoPrefer64,
            T("Gog.Install.WindowsInstallerPreference.AutoPrefer64", "Auto (prefer 64-bit)")));
        WindowsInstallerPreferences.Add(new WindowsInstallerPreferenceOption(
            GogWindowsInstallerPreference.Prefer64,
            T("Gog.Install.WindowsInstallerPreference.Prefer64", "64-bit installer")));
        WindowsInstallerPreferences.Add(new WindowsInstallerPreferenceOption(
            GogWindowsInstallerPreference.Prefer32,
            T("Gog.Install.WindowsInstallerPreference.Prefer32", "32-bit installer")));

        var preferredInstallerPreference = preferredWindowsInstallerPreference ?? GogWindowsInstallerPreference.AutoPrefer64;
        SelectedWindowsInstallerPreference = WindowsInstallerPreferences.FirstOrDefault(
            option => option.Value == preferredInstallerPreference) ?? WindowsInstallerPreferences.FirstOrDefault();

        if (installedDlcsToReinstall != null)
        {
            foreach (var state in installedDlcsToReinstall
                         .Where(static state => !string.IsNullOrWhiteSpace(state.ProductId))
                         .GroupBy(static state => state.ProductId.Trim(), StringComparer.Ordinal)
                         .Select(static group => group.Last())
                         .OrderBy(
                             static state => string.IsNullOrWhiteSpace(state.Title) ? state.ProductId : state.Title,
                             StringComparer.CurrentCultureIgnoreCase))
            {
                InstalledDlcOptions.Add(new GogInstallDlcOption(
                    state.ProductId.Trim(),
                    string.IsNullOrWhiteSpace(state.Title) ? state.ProductId.Trim() : state.Title.Trim(),
                    OnInstalledDlcSelectionChanged));
            }
        }

        BrowseInstallPathCommand = new AsyncRelayCommand(BrowseInstallPathAsync);
        SelectAllInstalledDlcsCommand = new RelayCommand(SelectAllInstalledDlcs);
        ClearInstalledDlcSelectionCommand = new RelayCommand(ClearInstalledDlcSelection);
        ConfirmCommand = new RelayCommand<Window?>(Confirm);
        CancelCommand = new RelayCommand<Window?>(window => window?.Close(false));
    }

    partial void OnSelectedPlatformChanged(PlatformOption? value)
    {
        if (!IsWindowsPlatformSelected)
            ValidationMessage = string.Empty;

        OnPropertyChanged(nameof(IsWindowsPlatformSelected));
        OnPropertyChanged(nameof(ShowMissingRunnerHint));
    }

    partial void OnValidationMessageChanged(string value)
    {
        OnPropertyChanged(nameof(HasValidationMessage));
    }

    partial void OnCleanInstallChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowDlcReinstallSelection));
        OnPropertyChanged(nameof(ShowInstalledDlcReinstallNotice));
    }

    private void OnInstalledDlcSelectionChanged()
    {
        OnPropertyChanged(nameof(SelectedDlcReinstallCount));
        OnPropertyChanged(nameof(DlcReinstallSelectionHeaderText));
    }

    private void SelectAllInstalledDlcs()
    {
        foreach (var option in InstalledDlcOptions)
            option.IsSelected = true;
    }

    private void ClearInstalledDlcSelection()
    {
        foreach (var option in InstalledDlcOptions)
            option.IsSelected = false;
    }

    private async Task BrowseInstallPathAsync()
    {
        var callback = RequestBrowseInstallPath;
        if (callback == null)
            return;

        var selectedPath = await callback().ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(selectedPath))
            InstallPath = selectedPath;
    }

    private void Confirm(Window? window)
    {
        ValidationMessage = string.Empty;

        var path = InstallPath?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            ValidationMessage = T("Gog.Install.ValidationPathRequired", "Install path is required.");
            return;
        }

        if (!Path.IsPathRooted(path))
        {
            ValidationMessage = T("Gog.Install.ValidationPathAbsolute", "Install path must be absolute.");
            return;
        }

        var platform = SelectedPlatform?.Platform ?? GogInstallPlatform.Linux;
        if (platform == GogInstallPlatform.Windows)
        {
            if (!HasRunnerOptions)
            {
                ValidationMessage = T(
                    "Gog.Install.ValidationRunnerMissing",
                    "No Wine/Proton runner is configured. Add one in Settings -> Runner.");
                return;
            }

            if (SelectedRunner == null)
            {
                ValidationMessage = T(
                    "Gog.Install.ValidationRunnerRequired",
                    "Select a Wine/Proton runner for Windows installation.");
                return;
            }

            if (SelectedRunner.Kind == RunnerVersionKind.Proton && !IsUmuRunAvailable())
            {
                ValidationMessage = T(
                    "Gog.Install.ValidationUmuRequired",
                    "Proton runner requires umu-run in PATH. Install umu or select a Wine runner.");
                return;
            }
        }

        var installerPreference = SelectedWindowsInstallerPreference?.Value ?? GogWindowsInstallerPreference.AutoPrefer64;
        var selectedDlcProductIds = IsUpdate || _fixedDlcScope || !CleanInstall
            ? InstalledDlcOptions.Select(static option => option.ProductId).ToArray()
            : InstalledDlcOptions
                .Where(static option => option.IsSelected)
                .Select(static option => option.ProductId)
                .ToArray();
        Result = new GogInstallDialogResult(
            path,
            platform,
            SelectedRunner,
            installerPreference,
            CreateDesktopShortcut,
            CreateStartMenuShortcuts,
            ShowCleanInstallOption && CleanInstall,
            KeepOfflineInstallers,
            selectedDlcProductIds);
        window?.Close(true);
    }

    private static bool IsUmuRunAvailable()
        => !string.IsNullOrWhiteSpace(EnvironmentPathHelper.TryFindExecutableInCurrentPath("umu-run"));
}

public sealed partial class GogInstallDlcOption : ObservableObject
{
    private readonly Action _selectionChanged;

    public string ProductId { get; }
    public string Title { get; }

    [ObservableProperty]
    private bool _isSelected = true;

    public GogInstallDlcOption(string productId, string title, Action selectionChanged)
    {
        ProductId = productId;
        Title = title;
        _selectionChanged = selectionChanged;
    }

    partial void OnIsSelectedChanged(bool value) => _selectionChanged();
}
