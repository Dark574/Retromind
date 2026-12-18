using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private Func<GogArchiveLocalInstaller, Task>? _installLocal;
    public IAsyncRelayCommand InstallSelectedArchive { get; private set; } = null!;
    public string ArchiveInstallLabel => GogArchiveStrings.Get("LocalInstall.Action", "Install…");

    public bool ShowsArchiveInstallation => _installLocal != null && SelectedOverviewGeneration?.Receipt is { } receipt &&
        GogArchiveManifestStore.LocalInstallEntry(receipt) != null;

    public string ArchiveInstallProblem => !ShowsArchiveInstallation ? "" :
        SelectedOverviewGeneration!.Presence?.State != GogArchivePresenceState.Complete
            ? GogArchiveStrings.Get("LocalInstall.Incomplete", "Installation requires a complete, unchanged installer set.")
            : HasCurrentInstallerDamage
                ? GogArchiveStrings.Get("LocalInstall.Damaged", "The existing integrity check found a damaged installer file.") : "";

    private bool HasCurrentInstallerDamage => SelectedOverviewGeneration?.Receipt is { } receipt &&
        _storedChecks.Content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var saved) &&
        !saved.Stale && saved.Observation.Parts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged);

    private void ConfigureLocalInstall(Func<GogArchiveLocalInstaller, Task>? install, Func<string, Task>? showError)
    {
        _installLocal = install;
        InstallSelectedArchive = new AsyncRelayCommand(async ct =>
        {
            if (SelectedOverviewGeneration is not { Receipt: { } receipt } row ||
                SelectedOverviewProduct is not { } product || ConfirmedSelectionFor(Root) is not { } settings)
                return;
            IsPackageBusy = true;
            try
            {
                // Setting IsPackageBusy cancels the passive removal preview. Its
                // exclusive lease must be released before opening the installer.
                await RemovalReady.WaitAsync(ct);
                if (_disposed || ct.IsCancellationRequested || !ReferenceEquals(row, SelectedOverviewGeneration) ||
                    settings != ConfirmedSelectionFor(Root)) return;
                var source = await _manifestStore.PrepareLocalInstallerAsync(settings, receipt, product.Title, row.Version, ct);
                if (!_disposed && !ct.IsCancellationRequested && ReferenceEquals(row, SelectedOverviewGeneration) &&
                    settings == ConfirmedSelectionFor(Root))
                    await install!(receipt.Assignment.BaseProductId is { } parent
                        ? source with { ParentGenerations = _archiveFamilies[parent]
                            .Where(member => member.Id == parent).SelectMany(member => member.InstallerSets)
                            .Select(set => set.Receipt).OfType<GogArchivePackageReceipt>().ToArray() }
                        : source with { Family = Family(settings, receipt) });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (!_disposed && showError != null)
                    await showError(ex.Message);
            }
            finally { IsPackageBusy = false; }
        }, () => !_disposed && IsArchiveHome && !IsTargetLocked && ShowsArchiveInstallation &&
            ArchiveInstallProblem.Length == 0 && ConfirmedSelectionFor(Root) != null);
    }

    private GogArchiveInstallSelection Family(Retromind.Models.DownloadSettings settings, GogArchivePackageReceipt main) =>
        new(settings, main, _archiveFamilies[main.Assignment.ProductId].Where(row => row.Id != main.Assignment.ProductId)
            .Select(row => new GogArchiveLocalDlc(row.Id, row.Title, row.InstallerSets
                .Where(set => set.Receipt?.Assignment.BaseProductId == main.Assignment.ProductId)
                .Select(set => new GogArchiveLocalVariant(set.Receipt!, set.Version,
                    set.Presence?.State == GogArchivePresenceState.Complete &&
                    !(_storedChecks.Content.TryGetValue((row.Id, set.Key), out var saved) && !saved.Stale &&
                        saved.Observation.Parts.Any(part => part.Finding == GogArchiveIntegrityFinding.Damaged))))
                .ToArray())).ToArray());

    private void RefreshArchiveInstallation()
    {
        OnPropertyChanged(nameof(ShowsArchiveInstallation));
        OnPropertyChanged(nameof(ArchiveInstallProblem));
        InstallSelectedArchive?.NotifyCanExecuteChanged();
    }
}
