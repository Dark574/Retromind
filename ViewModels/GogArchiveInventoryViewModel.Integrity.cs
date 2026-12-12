using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private readonly Dictionary<string, IntegrityPanel> _installerChecks = new(StringComparer.Ordinal);
    private IntegrityPanel? _archiveCheck;
    private IntegrityPanel? _runningInstallerCheck;
    private bool _confirmArchiveIntegrity;
    private bool _isIntegrityRunning;

    public IRelayCommand OpenProviderVerification { get; private set; } = null!;
    public IRelayCommand RequestArchiveIntegrity { get; private set; } = null!;
    public IRelayCommand DismissArchiveIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand CheckIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand CheckInstallerIntegrity { get; private set; } = null!;
    public bool ConfirmArchiveIntegrity
    {
        get => _confirmArchiveIntegrity;
        private set
        {
            if (SetProperty(ref _confirmArchiveIntegrity, value))
                CheckIntegrity.NotifyCanExecuteChanged();
        }
    }

    public bool IsIntegrityRunning { get => _isIntegrityRunning; private set => SetProperty(ref _isIntegrityRunning, value); }

    public IntegrityPanel? InstallerIntegrity => SelectedOverviewGeneration?.Receipt?.GenerationId is { } generation &&
        _installerChecks.TryGetValue(generation, out var panel) ? panel : null;

    // Keep an active check and its cancel button reachable when the user selects a different generation.
    public IntegrityPanel? HeaderIntegrity => _runningInstallerCheck is { } running && !ReferenceEquals(InstallerIntegrity, running)
        ? running : _archiveCheck?.ArchiveId == _overview?.Manifest.ArchiveId ? _archiveCheck : null;
    public bool CanDismissArchiveIntegrity => HeaderIntegrity is { } panel && ReferenceEquals(panel, _archiveCheck) && !panel.IsRunning;

    private void ConfigureIntegrity()
    {
        CheckIntegrity = new AsyncRelayCommand(ct => RunIntegrityAsync(null, ct), () => CanCheckIntegrity() && ConfirmArchiveIntegrity);
        CheckInstallerIntegrity = new AsyncRelayCommand(ct => SelectedOverviewGeneration is { } generation
            ? RunIntegrityAsync(generation, ct) : Task.CompletedTask, CanCheckInstallerIntegrity);
        RequestArchiveIntegrity = new RelayCommand(() => ConfirmArchiveIntegrity = true, CanCheckIntegrity);
        DismissArchiveIntegrity = new RelayCommand(() =>
        {
            if (ConfirmArchiveIntegrity)
                ConfirmArchiveIntegrity = false;
            else if (CanDismissArchiveIntegrity)
            {
                _archiveCheck = null;
                RefreshIntegrityPresentation();
            }
        });
        OpenProviderVerification = new RelayCommand(() => SelectedArchiveTab = 6, () => !IsTargetLocked);
    }

    private bool CanCheckIntegrity() => !_disposed && IsArchiveHome && !IsTargetLocked &&
        RegisteredArchiveProducts > 0 && ConfirmedSelectionFor(Root) != null;

    private bool CanCheckInstallerIntegrity() => CanCheckIntegrity() &&
        SelectedOverviewGeneration?.Receipt is { Files.IsDefaultOrEmpty: false, IsFullyRemoved: false } receipt &&
        receipt.ArchiveId == _overview?.Manifest.ArchiveId;

    private async Task RunIntegrityAsync(OverviewGenerationRow? generation, CancellationToken ct)
    {
        if (ConfirmedSelectionFor(Root) is not { } settings ||
            (generation == null ? !CanCheckIntegrity() || !ConfirmArchiveIntegrity : !CanCheckInstallerIntegrity()))
            return;

        var receipt = generation?.Receipt;
        var panel = new IntegrityPanel(_overview!.Manifest.ArchiveId!, receipt == null ? GogArchiveStrings.CheckAllIntegrity
            : Format("Integrity.Generation", "Installer check · {0} · {1} · {2}",
                receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId, generation!.Version,
                receipt.Files.FirstOrDefault(file => !file.RelativePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))?.RelativePath
                    ?? receipt.Files[0].RelativePath),
            receipt == null ? CheckIntegrity.Cancel : CheckInstallerIntegrity.Cancel, showFindingsByDefault: receipt != null);
        if (receipt == null)
        {
            ConfirmArchiveIntegrity = false;
            _archiveCheck = panel;
        }
        else
        {
            _installerChecks[receipt.GenerationId] = panel;
            _runningInstallerCheck = panel;
        }
        IsPackageBusy = true;
        IsIntegrityRunning = true;
        RefreshIntegrityPresentation();
        try
        {
            var progress = new Progress<GogArchiveIntegrityProgress>(value =>
            {
                if (!_disposed && panel.IsRunning)
                    panel.UpdateProgress(value);
            });
            var result = receipt == null
                ? await _manifestStore.CheckIntegrityAsync(settings, new HashSet<string>(), progress, ct)
                : await _manifestStore.CheckGenerationIntegrityAsync(settings, receipt, progress, ct);
            if (!_disposed)
                panel.Complete(result, Equals(settings, ConfirmedSelectionFor(Root)) ? result.Status : GogArchiveIntegrityStatus.Changed);
        }
        finally
        {
            panel.Stop();
            _runningInstallerCheck = null;
            IsIntegrityRunning = false;
            RefreshIntegrityPresentation();
            IsPackageBusy = false;
        }
    }

    private void RefreshIntegrityPresentation()
    {
        OnPropertyChanged(nameof(InstallerIntegrity));
        OnPropertyChanged(nameof(HeaderIntegrity));
        OnPropertyChanged(nameof(CanDismissArchiveIntegrity));
    }

    private void ResetIntegrityPresentation()
    {
        ConfirmArchiveIntegrity = false;
        _archiveCheck = null;
        _installerChecks.Clear();
        RefreshIntegrityPresentation();
    }

    public sealed class IntegrityPanel : ViewModelBase
    {
        private string _progress = string.Empty, _result = string.Empty, _findingsSummary = string.Empty;
        private double _percent;
        private bool _isRunning = true, _isIndeterminate = true;

        internal IntegrityPanel(string archiveId, string title, Action cancel, bool showFindingsByDefault)
        {
            ArchiveId = archiveId;
            Title = title;
            Cancel = new RelayCommand(cancel);
            ShowFindingsByDefault = showFindingsByDefault;
            UpdateProgress(new(0, 0, 0));
        }

        internal string ArchiveId { get; }
        public string Title { get; }
        public IRelayCommand Cancel { get; }
        public string Progress { get => _progress; private set => SetProperty(ref _progress, value); }
        public string Result { get => _result; private set => SetProperty(ref _result, value); }
        public string FindingsSummary { get => _findingsSummary; private set => SetProperty(ref _findingsSummary, value); }
        public double Percent { get => _percent; private set => SetProperty(ref _percent, value); }
        public bool IsIndeterminate { get => _isIndeterminate; private set => SetProperty(ref _isIndeterminate, value); }
        public bool IsRunning { get => _isRunning; private set => SetProperty(ref _isRunning, value); }
        public IReadOnlyList<IntegrityRow> Issues { get; private set; } = [];
        public bool HasIssues => Issues.Count != 0;
        public bool ShowFindingsByDefault { get; }

        internal void UpdateProgress(GogArchiveIntegrityProgress value)
        {
            IsIndeterminate = value.TotalFiles == 0;
            Percent = value.TotalFiles == 0 ? 0 : 100d * value.CheckedFiles / value.TotalFiles;
            Progress = Format("Integrity.Progress", "{0} of {1} file paths checked · {2} read",
                value.CheckedFiles, value.TotalFiles, FormatInstallerSize(value.BytesRead, includeExactBytes: false));
        }

        internal void Complete(GogArchiveIntegrityResult result, GogArchiveIntegrityStatus status)
        {
            UpdateProgress(result.Progress);
            var findings = result.Files.Where(file => file.Finding != GogArchiveIntegrityFinding.Match).ToArray();
            Issues = findings.Select(file => new IntegrityRow(file)).ToArray();
            OnPropertyChanged(nameof(Issues));
            OnPropertyChanged(nameof(HasIssues));
            FindingsSummary = string.Join(" · ", findings.GroupBy(file => file.Finding)
                .Select(group => $"{FindingLabel(group.Key)} ({group.Count():N0})"));
            Result = status == GogArchiveIntegrityStatus.Complete && result.Files.Count > 0 && !HasIssues
                ? GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed")
                : GogArchiveStrings.Get("Integrity.Status." + status, status.ToString());
        }

        internal void Stop() => IsRunning = false;
    }

    public sealed class IntegrityRow
    {
        private readonly GogArchiveIntegrityFile _file;
        internal IntegrityRow(GogArchiveIntegrityFile file) => _file = file;
        public string Product => _file.Product;
        public string Path => _file.RelativePath;
        public string Version => _file.Version ?? string.Empty;
        public string Status => FindingLabel(_file.Finding) +
            (_file.ReceiptProblem is { } problem ? " · " + GogArchiveStrings.Get("ReceiptProblem." + problem, problem.ToString()) : string.Empty);
    }

    private static string FindingLabel(GogArchiveIntegrityFinding finding) => GogArchiveStrings.Get("Integrity.File." + finding, finding.ToString());
}
