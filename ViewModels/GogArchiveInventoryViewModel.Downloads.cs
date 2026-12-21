using System;
using System.Collections.Generic;
using Avalonia.Threading;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    // null: no pending refresh; empty: a full refresh is required.
    private HashSet<string>? _pendingArchiveFolders;
    private DispatcherOperation? _archiveRefresh;
    private bool _refreshConfiguredArchive;
    private string _configuredArchiveRoot;

    internal void ArchivePublished() => ArchivePublished(null);

    internal void ArchivePublished(GogArchiveDestination? destination)
    {
        if (_disposed || ConfirmedSelectionFor(Root) is not { } settings)
            return;
        if (destination != null && GogArchiveTarget.Capture(settings) != GogArchiveTarget.Capture(destination.Settings))
            return;
        _lastComparison = null;
        InvalidateLocalArchiveCheck();
        if (destination == null)
            ArchiveMetadataChanged();
        else
        {
            if (_pendingArchiveFolders == null)
                _pendingArchiveFolders = new(StringComparer.Ordinal) { destination.RelativePath };
            else if (_pendingArchiveFolders.Count != 0)
                _pendingArchiveFolders.Add(destination.RelativePath);
            TryRefreshPublishedArchive();
        }
    }

    internal void ArchiveMetadataChanged()
    {
        if (_disposed) return;
        _pendingArchiveFolders = new(StringComparer.Ordinal);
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
            LoadAssignments.Execute(null);
        }, DispatcherPriority.Background);
    }

    private bool CanRefreshPublishedArchive() =>
        _pendingArchiveFolders != null && !_disposed && !LoadAssignments.IsRunning && LoadAssignments.CanExecute(null);

    private void ClearArchiveRefresh()
    {
        _pendingArchiveFolders = null;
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
