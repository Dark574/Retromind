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
    private bool _isIntegrityRunning;

    public IRelayCommand DismissArchiveIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand CheckIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand CheckInstallerIntegrity { get; private set; } = null!;
    public IAsyncRelayCommand<IntegrityPanel> RebindIntegrity { get; private set; } = null!;
    public bool IsIntegrityRunning { get => _isIntegrityRunning; private set => SetProperty(ref _isIntegrityRunning, value); }

    public IntegrityPanel? InstallerIntegrity => SelectedOverviewGeneration?.Receipt?.GenerationId is { } generation &&
        _installerChecks.TryGetValue(generation, out var panel) ? panel : null;

    // Keep an active check and its cancel button reachable when the user selects a different generation.
    public IntegrityPanel? HeaderIntegrity => _runningInstallerCheck is { } running && !ReferenceEquals(InstallerIntegrity, running)
        ? running : _archiveCheck?.ArchiveId == _overview?.Manifest.ArchiveId ? _archiveCheck : null;
    public bool CanDismissArchiveIntegrity => HeaderIntegrity is { } panel && ReferenceEquals(panel, _archiveCheck) && !panel.IsRunning;

    private void ConfigureIntegrity()
    {
        CheckIntegrity = new AsyncRelayCommand(ct => RunIntegrityAsync(null, ct), CanCheckIntegrity);
        CheckInstallerIntegrity = new AsyncRelayCommand(ct => SelectedOverviewGeneration is { } generation
            ? RunIntegrityAsync(generation, ct) : Task.CompletedTask, CanCheckInstallerIntegrity);
        RebindIntegrity = new AsyncRelayCommand<IntegrityPanel>(RebindIntegrityAsync, panel =>
            panel?.CanRebind == true && CanCheckIntegrity());
        DismissArchiveIntegrity = new RelayCommand(() =>
        {
            if (!CanDismissArchiveIntegrity) return;
            _archiveCheck = null;
            RefreshIntegrityPresentation();
        });
    }

    private bool CanCheckIntegrity() => !_disposed && IsArchiveHome && !IsTargetLocked &&
        RegisteredArchiveProducts > 0 && ConfirmedSelectionFor(Root) != null;

    private bool CanCheckInstallerIntegrity() => CanCheckIntegrity() &&
        SelectedOverviewGeneration?.Receipt is { Files.IsDefaultOrEmpty: false, IsFullyRemoved: false } receipt &&
        receipt.ArchiveId == _overview?.Manifest.ArchiveId;

    private async Task RunIntegrityAsync(OverviewGenerationRow? generation, CancellationToken ct)
    {
        if (ConfirmedSelectionFor(Root) is not { } settings ||
            (generation == null ? !CanCheckIntegrity() : !CanCheckInstallerIntegrity()))
            return;

        var receipt = generation?.Receipt;
        var observedBinding = _overview?.CheckBinding;
        var panel = new IntegrityPanel(_overview!.Manifest.ArchiveId!, receipt == null ? GogArchiveStrings.CheckAllIntegrity
            : Format("Integrity.Generation", "Installer check · {0} · {1} · {2}",
                receipt.Assignment.ProductTitle ?? receipt.Assignment.ProductId, generation!.Version,
                receipt.Files.FirstOrDefault(file => !file.RelativePath.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))?.RelativePath
                    ?? receipt.Files[0].RelativePath),
            receipt == null ? CheckIntegrity.Cancel : CheckInstallerIntegrity.Cancel, RebindIntegrity, showFindingsByDefault: receipt != null);
        if (receipt == null)
            _archiveCheck = panel;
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
            if (_inventory.CheckStore is { } store && (result.CheckBinding ?? observedBinding) is { } binding)
            {
                var observations = result.Observations;
                if (observations.Count == 0 && receipt != null)
                    observations = [new(receipt.Assignment.ProductId, receipt.GenerationId,
                        GogArchiveManifestStore.CheckReceiptKey(receipt), null, DateTimeOffset.UtcNow, null, [], result.Status)];
                await store.RecordContentAsync(GogArchiveTarget.Capture(settings), binding, observations);
                if (!_disposed && _overview is { } overview && Equals(settings, ConfirmedSelectionFor(Root)))
                    await ReloadStoredChecksAsync(settings, overview, CancellationToken.None);
            }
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

    private async Task RebindIntegrityAsync(IntegrityPanel? panel, CancellationToken ct)
    {
        if (panel?.Rebinding is not { } plan || !CanCheckIntegrity() ||
            ConfirmedSelectionFor(Root) is not { } settings || GogArchiveTarget.Capture(settings) != plan.Target ||
            !ReferenceEquals(panel, _archiveCheck) && !_installerChecks.ContainsValue(panel))
            return;

        IsPackageBusy = true;
        try
        {
            if (!await _confirm(Format("Integrity.RebindConfirm",
                "Update the file identities for {0} installer sets with matching SHA-256 checksums? Existing original installer deletion approvals in this archive will be revoked. Installer files will stay as they are.",
                plan.Generations.Count)) || !Current() || ct.IsCancellationRequested)
                return;

            panel.StartRebinding(RebindIntegrity.Cancel, plan.Generations.Count);
            if (!ReferenceEquals(panel, _archiveCheck))
                _runningInstallerCheck = panel;
            IsIntegrityRunning = true;
            RefreshIntegrityPresentation();
            var progress = new Progress<int>(value =>
            {
                if (!_disposed && panel.IsRunning)
                    panel.UpdateRebindingProgress(value, plan.Generations.Count);
            });
            var result = await _manifestStore.RebindVerifiedInstallersAsync(settings, plan, Current, progress, ct);
            if (!_disposed)
                panel.CompleteRebinding(result);
            if (Current() && result.Updated.Count > 0)
            {
                foreach (var other in _installerChecks.Values.Append(_archiveCheck).OfType<IntegrityPanel>())
                    if (!ReferenceEquals(other, panel))
                        other.ApplyUpdatedIdentities(result.Updated);
                await ReadOverviewAsync(settings, Root, CancellationToken.None);
            }
        }
        finally
        {
            panel.Stop();
            _runningInstallerCheck = null;
            IsIntegrityRunning = false;
            RefreshIntegrityPresentation();
            IsPackageBusy = false;
        }

        bool Current() => !_disposed && Equals(settings, ConfirmedSelectionFor(Root));
    }

    private void RefreshIntegrityPresentation()
    {
        OnPropertyChanged(nameof(InstallerIntegrity));
        OnPropertyChanged(nameof(HeaderIntegrity));
        OnPropertyChanged(nameof(CanDismissArchiveIntegrity));
    }

    private void ResetIntegrityPresentation()
    {
        _archiveCheck = null;
        _installerChecks.Clear();
        RefreshIntegrityPresentation();
    }

    public sealed class IntegrityPanel : ViewModelBase
    {
        private string _progress = string.Empty, _result = string.Empty, _findingsSummary = string.Empty;
        private double _percent;
        private bool _isRunning = true, _isIndeterminate = true;
        private Action _cancel;

        internal IntegrityPanel(string archiveId, string title, Action cancel, IAsyncRelayCommand<IntegrityPanel> rebind,
            bool showFindingsByDefault)
        {
            ArchiveId = archiveId;
            Title = title;
            _cancel = cancel;
            Cancel = new RelayCommand(() => _cancel());
            Rebind = rebind;
            ShowFindingsByDefault = showFindingsByDefault;
            UpdateProgress(new(0, 0, 0));
        }

        internal string ArchiveId { get; }
        internal GogArchiveRebindingPlan? Rebinding { get; private set; }
        public string Title { get; }
        public IRelayCommand Cancel { get; }
        public IAsyncRelayCommand<IntegrityPanel> Rebind { get; }
        public bool CanRebind => !IsRunning && Rebinding != null;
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
            Rebinding = status is GogArchiveIntegrityStatus.Complete or GogArchiveIntegrityStatus.Incomplete ? result.Rebinding : null;
            SetIssues(result.Files.Where(file => file.Finding != GogArchiveIntegrityFinding.Match).Select(file => new IntegrityRow(file)));
            Result = status == GogArchiveIntegrityStatus.Complete && result.Files.Count > 0 && !HasIssues
                ? GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed")
                : GogArchiveStrings.Get("Integrity.Status." + status, status.ToString());
        }

        internal void StartRebinding(Action cancel, int total)
        {
            _cancel = cancel;
            IsRunning = true;
            OnPropertyChanged(nameof(CanRebind));
            UpdateRebindingProgress(0, total);
        }

        internal void UpdateRebindingProgress(int processed, int total)
        {
            IsIndeterminate = false;
            Percent = 100d * processed / total;
            Progress = Format("Integrity.RebindProgress", "{0} of {1} installer sets processed", processed, total);
        }

        internal void CompleteRebinding(GogArchiveRebindingResult result)
        {
            if (result.Status != GogArchiveIntegrityStatus.Busy)
                Rebinding = null;
            ApplyUpdatedIdentities(result.Updated);
            Result = Format("Integrity.RebindResult", "File identities updated for {0} of {1} installer sets", result.Updated.Count, result.Total);
            if (result.Status != GogArchiveIntegrityStatus.Complete)
                Result += " · " + GogArchiveStrings.Get("Integrity.Status." + result.Status, result.Status.ToString());
        }

        internal void ApplyUpdatedIdentities(IReadOnlySet<string> updated)
        {
            if (updated.Count == 0)
                return;
            SetIssues(Issues.Where(row => row.File.Finding != GogArchiveIntegrityFinding.IdentityChanged ||
                row.File.Generation == null || !updated.Contains(row.File.Generation)));
            if (Rebinding is { } plan)
            {
                var remaining = plan.Generations.Where(candidate => !updated.Contains(candidate.Receipt.GenerationId)).ToArray();
                Rebinding = remaining.Length == 0 ? null : plan with { Generations = remaining };
            }
            OnPropertyChanged(nameof(CanRebind));
        }

        private void SetIssues(IEnumerable<IntegrityRow> issues)
        {
            Issues = issues.ToArray();
            OnPropertyChanged(nameof(Issues));
            OnPropertyChanged(nameof(HasIssues));
            FindingsSummary = string.Join(" · ", Issues.GroupBy(row => row.File.Finding)
                .Select(group => $"{FindingLabel(group.Key)} ({group.Count():N0})"));
        }

        internal void Stop()
        {
            IsRunning = false;
            OnPropertyChanged(nameof(CanRebind));
        }
    }

    public sealed class IntegrityRow
    {
        private readonly GogArchiveIntegrityFile _file;
        internal IntegrityRow(GogArchiveIntegrityFile file) => _file = file;
        internal GogArchiveIntegrityFile File => _file;
        public string Product => _file.Product;
        public string Path => _file.RelativePath;
        public string Version => _file.Version ?? string.Empty;
        public string Status => FindingLabel(_file.Finding) +
            (_file.ReceiptProblem is { } problem ? " · " + GogArchiveStrings.Get("ReceiptProblem." + problem, problem.ToString()) : string.Empty);
    }

    private static string FindingLabel(GogArchiveIntegrityFinding finding) => GogArchiveStrings.Get("Integrity.File." + finding, finding.ToString());
}
