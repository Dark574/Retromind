using System;
using Avalonia.Threading;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private bool _refreshPublishedArchive;
    private DispatcherOperation? _archiveRefresh;
    private bool _refreshConfiguredArchive;
    private string _configuredArchiveRoot;

    internal void ArchivePublished()
    {
        if (_disposed || ConfirmedSelectionFor(Root) == null)
            return;
        _lastComparison = null;
        InvalidateLocalArchiveCheck();
        ArchiveMetadataChanged();
    }

    internal void ArchiveMetadataChanged()
    {
        if (_disposed) return;
        _refreshPublishedArchive = true;
        TryRefreshPublishedArchive();
    }

    private void TryRefreshPublishedArchive()
    {
        if (_archiveRefresh != null || !CanRefreshPublishedArchive())
            return;

        // Let publication and cleanup notifications already queued on the dispatcher share a load.
        _archiveRefresh = Dispatcher.UIThread.InvokeAsync(() =>
        {
            _archiveRefresh = null;
            if (!CanRefreshPublishedArchive())
                return;
            _refreshPublishedArchive = false;
            LoadAssignments.Execute(null);
        }, DispatcherPriority.Background);
    }

    private bool CanRefreshPublishedArchive() =>
        _refreshPublishedArchive && !_disposed && !LoadAssignments.IsRunning && LoadAssignments.CanExecute(null);

    private void ClearArchiveRefresh()
    {
        _refreshPublishedArchive = false;
        _archiveRefresh?.Abort();
        _archiveRefresh = null;
    }

    internal void RefreshConfiguredArchive()
    {
        _refreshConfiguredArchive = true;
        TryRefreshConfiguredArchive();
    }

    private void TryRefreshConfiguredArchive()
    {
        if (!_refreshConfiguredArchive || _disposed || IsTargetLocked)
            return;
        _refreshConfiguredArchive = false;
        if (!string.Equals(Root, _configuredArchiveRoot, StringComparison.Ordinal))
            return;

        var configured = _settings().EffectiveGogArchiveDirectory;
        _configuredArchiveRoot = string.IsNullOrWhiteSpace(configured) ? GogInstallerArchive.DefaultRoot : configured;
        Root = _configuredArchiveRoot;
        _lastComparison = null;
        ArchiveMetadataChanged();
    }
}
