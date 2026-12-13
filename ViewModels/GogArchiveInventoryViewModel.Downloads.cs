using System;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private bool _refreshPublishedArchive;
    private bool _refreshConfiguredArchive;
    private string _configuredArchiveRoot;

    internal void ArchivePublished()
    {
        if (_disposed || ConfirmedSelectionFor(Root) == null)
            return;
        _lastComparison = null;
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
        if (!_refreshPublishedArchive || _disposed || LoadAssignments.IsRunning || !LoadAssignments.CanExecute(null))
            return;
        _refreshPublishedArchive = false;
        LoadAssignments.Execute(null);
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

        var configured = _settings().GogArchiveDirectory;
        _configuredArchiveRoot = string.IsNullOrWhiteSpace(configured) ? GogInstallerArchive.DefaultRoot : configured;
        Root = _configuredArchiveRoot;
        if (ConfirmedSelectionFor(Root) != null)
            ArchivePublished();
    }
}
