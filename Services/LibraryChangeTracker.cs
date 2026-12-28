using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

/// <summary>
/// Tracks changes to the library tree and triggers debounced saves.
/// </summary>
public class LibraryChangeTracker
{
    private readonly MediaDataService _dataService;
    private readonly Func<Task>? _saveOperationOverride;
    
    // Callbacks
    private readonly Action<object?, PropertyChangedEventArgs> _onItemPropertyChanged;
    private readonly Action? _onStructureChanged;
    private readonly Action<MediaItem>? _onItemProtectionChanged;
    private readonly Func<ObservableCollection<MediaNode>, int>? _onBeforeSaveMigration;

    // Dirty state
    private readonly object _stateLock = new();
    private bool _isLibraryDirty;
    private int _libraryDirtyVersion;
    
    // Tracked collections
    private readonly HashSet<MediaItem> _trackedItems = new();
    private readonly HashSet<MediaNode> _trackedNodes = new();
    private ObservableCollection<MediaNode>? _trackedRoots;
    
    // Debounced save
    private Timer? _saveTimer;
    private int _retryAttempt;
    private bool _autosaveSuspended;
    private DateTime _saveDueAtUtc;
    private readonly TimeSpan _saveDebounce = TimeSpan.FromMilliseconds(800);
    private readonly LibrarySaveSequencer _saveSequencer = new();
    private bool _publishingShelfEdit;
    
    private static readonly HashSet<string> DirtyTrackedItemProperties = new(StringComparer.Ordinal)
    {
        nameof(MediaItem.IsFavorite),
        nameof(MediaItem.ShelfPackaging),
        nameof(MediaItem.GameSystemId)
    };
    
    public event Action? LibraryDirtyStateChanged;
    public event Action<Exception>? SaveFailed;
    public event Action? SaveSucceeded;

    internal bool IsTracking => _trackedRoots != null;
    internal bool IsTrackingItem(MediaItem item) => _trackedItems.Contains(item);
    internal event Action<int, ObservableCollection<MediaNode>>? LibraryPublished;
    internal event Action? ShelfAppearanceChanged;

    internal bool IsDirty
    {
        get
        {
            lock (_stateLock)
                return _isLibraryDirty;
        }
    }

    internal int DirtyVersion
    {
        get
        {
            lock (_stateLock)
                return _libraryDirtyVersion;
        }
    }
    
    public LibraryChangeTracker(
        MediaDataService dataService,
        Action<object?, PropertyChangedEventArgs> onItemPropertyChanged,
        Action? onStructureChanged = null,
        Action<MediaItem>? onItemProtectionChanged = null,
        Func<ObservableCollection<MediaNode>, int>? onBeforeSaveMigration = null)
    {
        _dataService = dataService;
        _onItemPropertyChanged = onItemPropertyChanged;
        _onStructureChanged = onStructureChanged;
        _onItemProtectionChanged = onItemProtectionChanged;
        _onBeforeSaveMigration = onBeforeSaveMigration;
    }

    internal LibraryChangeTracker(
        MediaDataService dataService,
        Action<object?, PropertyChangedEventArgs> onItemPropertyChanged,
        Action? onStructureChanged,
        Action<MediaItem>? onItemProtectionChanged,
        Func<ObservableCollection<MediaNode>, int>? onBeforeSaveMigration,
        Func<Task> saveOperationOverride)
        : this(
            dataService,
            onItemPropertyChanged,
            onStructureChanged,
            onItemProtectionChanged,
            onBeforeSaveMigration)
    {
        _saveOperationOverride = saveOperationOverride ??
            throw new ArgumentNullException(nameof(saveOperationOverride));
    }
    
    public void Initialize(ObservableCollection<MediaNode> roots)
    {
        ResetState();
        _trackedRoots = roots;
        _trackedRoots.CollectionChanged += OnRootItemsChanged;
        
        foreach (var node in _trackedRoots)
            TrackNodeRecursive(node);
    }
    
    public void ResetState()
    {
        StopDebouncedSave();

        if (_trackedRoots != null)
            _trackedRoots.CollectionChanged -= OnRootItemsChanged;

        UntrackAllNodesAndItems();
        
        _trackedRoots = null;
        _trackedItems.Clear();
        _trackedNodes.Clear();

        lock (_stateLock)
        {
            _isLibraryDirty = false;
            _libraryDirtyVersion = 0;
            _retryAttempt = 0;
            _autosaveSuspended = false;
        }
    }
    
    public void StopTracking()
    {
        ResetState();
    }
    
    public void MarkDirty()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(MarkDirty, Avalonia.Threading.DispatcherPriority.Background);
            return;
        }

        if (IsTracking)
            MarkDirtyCore();
    }

    private int MarkDirtyCore()
    {
        int version;
        lock (_stateLock)
        {
            _isLibraryDirty = true;
            version = ++_libraryDirtyVersion;

            _retryAttempt = 0;
            ScheduleSave(_saveDebounce);
        }

        LibraryDirtyStateChanged?.Invoke();
        return version;
    }
    
    // Called under _stateLock.
    private void ScheduleSave(TimeSpan delay)
    {
        if (_autosaveSuspended)
            return;
        _saveDueAtUtc = DateTime.UtcNow + delay;
        _saveTimer ??= new Timer(
            static state => ((LibraryChangeTracker)state!).OnSaveTimerElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        _saveTimer.Change(delay, Timeout.InfiniteTimeSpan);
    }

    internal void SuspendSaveRetry()
    {
        lock (_stateLock)
        {
            _autosaveSuspended = true;
            _saveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    internal void ResumeSaveRetry()
    {
        lock (_stateLock)
        {
            _autosaveSuspended = false;
            if (IsTracking && _isLibraryDirty)
                ScheduleSave(MetadataSaveRetry.Delays[0]);
        }
    }

    public void MarkDirtyAndSaveSoon()
    {
        if (!UiThreadHelper.CheckAccess())
        {
            UiThreadHelper.Post(MarkDirtyAndSaveSoon, Avalonia.Threading.DispatcherPriority.Background);
            return;
        }
        
        if (!IsTracking)
            return;
        var version = MarkDirtyCore();
        lock (_stateLock)
            if (_autosaveSuspended)
                return;
        _ = ObserveImmediateSaveAsync(version);
    }

    private async Task ObserveImmediateSaveAsync(int expectedVersion)
    {
        try
        {
            await SaveIfDirtyAsync(force: false, expectedVersion: expectedVersion).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // SaveIfDirtyAsync already retained the dirty state and raised SaveFailed.
            Debug.WriteLine($"[LibraryTracker] Immediate save failed: {ex.Message}");
        }
    }
    
    private void OnSaveTimerElapsed()
    {
        int version;
        lock (_stateLock)
        {
            if (_autosaveSuspended || _saveTimer == null || !_isLibraryDirty)
                return;

            var remaining = _saveDueAtUtc - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                _saveTimer.Change(remaining, Timeout.InfiniteTimeSpan);
                return;
            }

            version = _libraryDirtyVersion;
        }

        _ = ObserveDebouncedSaveAsync(version);
    }

    private async Task ObserveDebouncedSaveAsync(int expectedVersion)
    {
        try
        {
            await _saveSequencer.RunAsync(() => SaveIfDirtyCoreAsync(
                force: false, expectedVersion: expectedVersion, respectDebounce: true)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LibraryTracker] Debounced save failed: {ex.Message}");
        }
    }

    private void StopDebouncedSave()
    {
        lock (_stateLock)
        {
            _saveDueAtUtc = DateTime.MaxValue;
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }
    
    public Task SaveIfDirtyAsync(bool force, int? expectedVersion = null)
        => _saveSequencer.RunAsync(() => SaveIfDirtyCoreAsync(force, expectedVersion));

    internal async Task<bool> SaveAndConfirmAsync(Action afterSave)
    {
        var confirmed = false;
        await _saveSequencer.RunAsync(async () =>
        {
            await SaveIfDirtyCoreAsync(force: false, expectedVersion: null).ConfigureAwait(false);
            await UiThreadHelper.InvokeAsync(() =>
            {
                // Check against the live tree before another save can replace the snapshot.
                if (_trackedRoots == null || IsDirty)
                    return;
                afterSave();
                confirmed = true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return confirmed;
    }

    internal async Task<bool> CommitShelfEditAsync(Func<ShelfLibraryEdit> createEdit)
    {
        var saved = false;
        await _saveSequencer.RunAsync(async () =>
        {
            var prepared = await UiThreadHelper.InvokeAsync(() =>
            {
                var edit = createEdit();
                var roots = _trackedRoots;
                if (!edit.HasChanges)
                {
                    saved = true;
                    return (Edit: edit, Roots: roots, Snapshot: (ObservableCollection<MediaNode>?)null, Version: 0);
                }
                if (roots == null || edit.Category is { } category && !_trackedNodes.Contains(category.Node) ||
                    edit.Artwork is { } artwork && !_trackedItems.Contains(artwork.Item) ||
                    edit.Scrape is { } scrape && !_trackedItems.Contains(scrape.Item) ||
                    !edit.Items.Keys.All(_trackedItems.Contains))
                    return (Edit: edit, Roots: roots, Snapshot: (ObservableCollection<MediaNode>?)null, Version: 0);

                _onBeforeSaveMigration?.Invoke(roots);
                return (Edit: edit, Roots: roots, Snapshot: _dataService.CreateSnapshot(roots, edit), Version: DirtyVersion);
            }).ConfigureAwait(false);
            if (prepared.Snapshot == null)
                return;

            var json = await Task.Run(() => _dataService.Serialize(prepared.Snapshot)).ConfigureAwait(false);
            if (prepared.Edit.Artwork != null || prepared.Edit.Scrape != null)
                await _dataService.SaveArtworkEditAsync(json).ConfigureAwait(false);
            else
                await _dataService.SaveJsonAsync(json).ConfigureAwait(false);
            await UiThreadHelper.InvokeAsync(() =>
            {
                if (!ReferenceEquals(prepared.Roots, _trackedRoots))
                    return;

                _publishingShelfEdit = true;
                try
                {
                    if (prepared.Edit.Category is { } category && _trackedNodes.Contains(category.Node))
                        prepared.Edit.Apply(category.Node, category.Node);
                    foreach (var item in prepared.Edit.Items.Keys)
                        if (_trackedItems.Contains(item))
                            prepared.Edit.Apply(item, item);
                    if (prepared.Edit.Artwork is { } artwork && _trackedItems.Contains(artwork.Item))
                        artwork.Publish();
                    if (prepared.Edit.Scrape is { } scrape && _trackedItems.Contains(scrape.Item))
                        scrape.Apply(scrape.Item);
                }
                finally
                {
                    _publishingShelfEdit = false;
                }

                var publishedVersion = prepared.Version;
                lock (_stateLock)
                {
                    if (_libraryDirtyVersion == prepared.Version)
                    {
                        publishedVersion = ++_libraryDirtyVersion;
                        _isLibraryDirty = false;
                        _retryAttempt = 0;
                    }
                }

                NotifyLibraryPublished(publishedVersion, prepared.Snapshot);
                ShelfAppearanceChanged?.Invoke();
                SaveSucceeded?.Invoke();
                saved = true;
            }).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return saved;
    }

    internal async Task<bool> TrySealAsync(Func<bool> canSeal)
    {
        var sealedLibrary = false;
        await _saveSequencer.RunAsync(() => UiThreadHelper.InvokeAsync(() =>
        {
            if (!canSeal())
                return;
            StopTracking();
            sealedLibrary = true;
        })).ConfigureAwait(false);
        return sealedLibrary;
    }

    internal Task RunRestoreAsync(Func<Task> restore, bool flushCurrentChanges) =>
        _saveSequencer.RunAsync(async () =>
        {
            if (flushCurrentChanges)
                await SaveIfDirtyCoreAsync(force: false, expectedVersion: null).ConfigureAwait(false);
            await restore().ConfigureAwait(false);
        });

    private async Task SaveIfDirtyCoreAsync(bool force, int? expectedVersion, bool respectDebounce = false)
    {
        // Re-check after waiting: a newer queued save may already have persisted
        // this version, or this expected version may have become obsolete.
        int saveVersion;
        lock (_stateLock)
        {
            if (!IsTracking || !force && !_isLibraryDirty) return;
            if (respectDebounce && (_autosaveSuspended || _saveTimer == null || DateTime.UtcNow < _saveDueAtUtc)) return;
            if (expectedVersion.HasValue && expectedVersion.Value != _libraryDirtyVersion) return;

            saveVersion = expectedVersion ?? _libraryDirtyVersion;
        }

        try
        {
            if (_saveOperationOverride != null)
                await _saveOperationOverride().ConfigureAwait(false);
            else
            {
                var published = await PersistLibraryAsync().ConfigureAwait(false);
                if (published.Roots == null)
                    return;
                saveVersion = published.Version;
                // The observer receives the detached snapshot which was actually written.
                // Keep it ordered with later publications and run UI follow-up on the dispatcher.
                await UiThreadHelper.InvokeAsync(() => NotifyLibraryPublished(saveVersion, published.Roots))
                    .ConfigureAwait(false);
            }

            lock (_stateLock)
            {
                if (_libraryDirtyVersion == saveVersion)
                {
                    _isLibraryDirty = false;
                    _retryAttempt = 0;
                }
            }

            SaveSucceeded?.Invoke();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LibraryTracker] Save failed: {ex.Message}");
            lock (_stateLock)
            {
                _isLibraryDirty = true;
                if (IsTracking && !_autosaveSuspended && saveVersion == _libraryDirtyVersion &&
                    MetadataSaveRetry.IsRetryable(ex) && _retryAttempt < MetadataSaveRetry.Delays.Length)
                    ScheduleSave(MetadataSaveRetry.Delays[_retryAttempt++]);
                else if (saveVersion == _libraryDirtyVersion)
                    _saveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            SaveFailed?.Invoke(ex);
            throw;
        }
    }

    private void NotifyLibraryPublished(int version, ObservableCollection<MediaNode> roots)
    {
        try { LibraryPublished?.Invoke(version, roots); }
        catch (Exception ex) { Debug.WriteLine($"[LibraryTracker] Save follow-up failed: {ex.Message}"); }
    }

    private async Task<(int Version, ObservableCollection<MediaNode>? Roots)> PersistLibraryAsync()
    {
        var snapshot = await UiThreadHelper.InvokeAsync<(int Version, ObservableCollection<MediaNode>? Roots)>(() =>
        {
            if (_trackedRoots == null)
                return (DirtyVersion, null);

            _onBeforeSaveMigration?.Invoke(_trackedRoots);
            return (DirtyVersion, _dataService.CreateSnapshot(_trackedRoots));
        }).ConfigureAwait(false);

        if (snapshot.Roots == null)
            return snapshot;

        var json = await Task.Run(() => _dataService.Serialize(snapshot.Roots)).ConfigureAwait(false);
        await _dataService.SaveJsonAsync(json).ConfigureAwait(false);
        return snapshot;
    }

    // --- Recursive tracking ---
    
    private void TrackNodeRecursive(MediaNode node)
    {
        if (!_trackedNodes.Add(node))
            return;
        
        node.Items.CollectionChanged += OnNodeItemsChanged;
        node.Children.CollectionChanged += OnNodeChildrenChanged;
        node.PropertyChanged += OnNodePropertyChanged;
        
        foreach (var item in node.Items)
            TrackItem(item);
        
        foreach (var child in node.Children)
            TrackNodeRecursive(child);
    }
    
    private void UntrackNodeRecursive(MediaNode node)
    {
        if (!_trackedNodes.Remove(node))
            return;
        
        node.Items.CollectionChanged -= OnNodeItemsChanged;
        node.Children.CollectionChanged -= OnNodeChildrenChanged;
        node.PropertyChanged -= OnNodePropertyChanged;
        
        foreach (var item in node.Items)
            UntrackItem(item);
        
        foreach (var child in node.Children)
            UntrackNodeRecursive(child);
    }
    
    private void TrackItem(MediaItem item)
    {
        if (!_trackedItems.Add(item))
            return;
        
        item.PropertyChanged += OnItemPropertyChanged;
    }
    
    private void UntrackItem(MediaItem item)
    {
        if (!_trackedItems.Remove(item))
            return;
        
        item.PropertyChanged -= OnItemPropertyChanged;
    }

    private void RebuildTrackedTree()
    {
        UntrackAllNodesAndItems();

        if (_trackedRoots == null)
            return;

        foreach (var node in _trackedRoots)
            TrackNodeRecursive(node);
    }

    private void UntrackAllNodesAndItems()
    {
        foreach (var item in _trackedItems)
            item.PropertyChanged -= OnItemPropertyChanged;

        foreach (var node in _trackedNodes)
        {
            node.Items.CollectionChanged -= OnNodeItemsChanged;
            node.Children.CollectionChanged -= OnNodeChildrenChanged;
            node.PropertyChanged -= OnNodePropertyChanged;
        }

        _trackedItems.Clear();
        _trackedNodes.Clear();
    }
    
    // --- Event handlers ---
    
    private void OnRootItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RebuildTrackedTree();
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (var oldItem in e.OldItems)
                {
                    if (oldItem is MediaNode node)
                        UntrackNodeRecursive(node);
                }
            }

            if (e.NewItems != null)
            {
                foreach (var newItem in e.NewItems)
                {
                    if (newItem is MediaNode node)
                        TrackNodeRecursive(node);
                }
            }
        }
        
        _onStructureChanged?.Invoke();
        MarkDirtyCore();
    }
    
    private void OnNodeItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RebuildTrackedTree();
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (var oldItem in e.OldItems)
                {
                    if (oldItem is MediaItem item)
                        UntrackItem(item);
                }
            }

            if (e.NewItems != null)
            {
                foreach (var newItem in e.NewItems)
                {
                    if (newItem is MediaItem item)
                        TrackItem(item);
                }
            }
        }
        
        _onStructureChanged?.Invoke();
        MarkDirtyCore();
    }
    
    private void OnNodeChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            RebuildTrackedTree();
        }
        else
        {
            if (e.OldItems != null)
            {
                foreach (var oldItem in e.OldItems)
                {
                    if (oldItem is MediaNode node)
                        UntrackNodeRecursive(node);
                }
            }

            if (e.NewItems != null)
            {
                foreach (var newItem in e.NewItems)
                {
                    if (newItem is MediaNode node)
                        TrackNodeRecursive(node);
                }
            }
        }
        
        _onStructureChanged?.Invoke();
        MarkDirtyCore();
    }
    
    private void OnNodePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_publishingShelfEdit && e.PropertyName is nameof(MediaNode.ShelfPackaging) or
                nameof(MediaNode.ShelfBoard) or nameof(MediaNode.ShelfPreferOriginal))
            return;
        if (e.PropertyName == nameof(MediaNode.ShelfView))
            MarkDirtyAndSaveSoon();
        else if (e.PropertyName is nameof(MediaNode.ShelfBoard) or nameof(MediaNode.ShelfPackaging) or
                 nameof(MediaNode.ShelfPreferOriginal) or nameof(MediaNode.GameSystemId))
        {
            MarkDirtyAndSaveSoon();
            ShelfAppearanceChanged?.Invoke();
        }
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MediaItem item)
            return;
        var publishingShelfProperty = _publishingShelfEdit &&
            e.PropertyName is nameof(MediaItem.ShelfPackaging) or nameof(MediaItem.GameSystemId);
        
        var isProtectionProperty = e.PropertyName == nameof(MediaItem.IsProtected);
        var skipDirtyTracking = isProtectionProperty;
        
        if (!publishingShelfProperty && !skipDirtyTracking &&
            (string.IsNullOrWhiteSpace(e.PropertyName) ||
             DirtyTrackedItemProperties.Contains(e.PropertyName)))
        {
            MarkDirtyAndSaveSoon();
        }
        if (!publishingShelfProperty && e.PropertyName is nameof(MediaItem.ShelfPackaging) or nameof(MediaItem.GameSystemId))
            ShelfAppearanceChanged?.Invoke();
        
        // 2. Parental Refresh
        if (isProtectionProperty)
        {
            _onItemProtectionChanged?.Invoke(item);
        }

        // Forward other item changes to the UI coordinator.
        if (!isProtectionProperty)
            _onItemPropertyChanged?.Invoke(sender, e);
    }
}
