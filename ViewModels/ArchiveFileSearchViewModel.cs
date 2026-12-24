using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores;

namespace Retromind.ViewModels;

internal sealed class ArchiveFileSearchViewModel : ViewModelBase, IDisposable
{
    private readonly ArchiveFileSearch _search;
    private readonly Func<DownloadSettings> _settings;
    private readonly Func<string, CancellationToken, Task<bool>> _openFolder;
    private ArchiveFileSearchResult? _result;
    private DownloadSettings? _searchedSettings;
    private bool _disposed;
    private bool _includeIgnored;
    private bool _running;
    private string _status = "";
    private SearchRow? _selected;

    internal ArchiveFileSearchViewModel(ArchiveFileSearch search, Func<DownloadSettings> settings,
        Func<string, CancellationToken, Task<bool>> openFolder)
    {
        _search = search;
        _settings = settings;
        _openFolder = openFolder;
        Search = new AsyncRelayCommand(RunAsync);
        Cancel = new RelayCommand(Search.Cancel);
        OpenFolder = new AsyncRelayCommand(OpenFolderAsync, () => !Running && Selected != null);
    }

    public IAsyncRelayCommand Search { get; }
    public IRelayCommand Cancel { get; }
    public IAsyncRelayCommand OpenFolder { get; }
    public bool Running
    {
        get => _running;
        private set { if (SetProperty(ref _running, value)) OpenFolder.NotifyCanExecuteChanged(); }
    }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool IncludeIgnored
    {
        get => _includeIgnored;
        set { if (SetProperty(ref _includeIgnored, value)) ProjectRows(); }
    }
    public SearchRow? Selected
    {
        get => _selected;
        set
        {
            if (!SetProperty(ref _selected, value)) return;
            OpenFolder.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(ImportHint));
            OnPropertyChanged(nameof(HasImportHint));
        }
    }

    public IReadOnlyList<SearchRow> Rows { get; private set; } = [];
    public IReadOnlyList<string> Limits { get; private set; } = [];
    public bool HasLimits => Limits.Count != 0;
    public string ImportHint => Selected?.ImportHint ?? "";
    public bool HasImportHint => ImportHint.Length > 0;

    private async Task RunAsync(CancellationToken ct)
    {
        var settings = _settings();
        Running = true;
        _result = null;
        _searchedSettings = null;
        Limits = [];
        OnPropertyChanged(nameof(Limits));
        OnPropertyChanged(nameof(HasLimits));
        ProjectRows();
        ReportProgress(new(0, 0));
        var progress = new Progress<ArchiveFileSearchProgress>(value =>
        {
            if (!_disposed && Running && !ct.IsCancellationRequested) ReportProgress(value);
        });
        try
        {
            var result = await _search.SearchAsync(settings, progress, ct);
            if (_disposed) return;
            if (settings != _settings() && !result.Cancelled)
                result = result with { Hits = [], Issues = [new(".", ArchiveFileSearchLimit.Changed)] };
            _searchedSettings = settings;
            _result = result;
            Limits = result.Issues.Select(issue => issue.Path + " · " + LimitText(issue.Limit)).ToArray();
            OnPropertyChanged(nameof(Limits));
            OnPropertyChanged(nameof(HasLimits));
            ProjectRows();
        }
        finally { Running = false; }
    }

    private void ReportProgress(ArchiveFileSearchProgress value) =>
        Status = string.Format(Text("Running", "Searching… {0:N0} folders, {1:N0} files"), value.Directories, value.Files);

    private void ProjectRows()
    {
        Selected = null;
        Rows = _result?.Hits.Where(hit => IncludeIgnored || hit.Finding != ArchiveFileSearchFinding.Ignored)
            .Select(hit => new SearchRow(hit)).ToArray() ?? [];
        OnPropertyChanged(nameof(Rows));
        if (_result is not { } result) return;
        Status = result.Cancelled ? Text("Cancelled", "Search cancelled.") :
            result.Issues.Count != 0 ? string.Format(Text("Partial", "{0:N0} results. Some locations could not be checked."), Rows.Count) :
            Rows.Count == 0 ? Text("Empty", "No unrecorded files found.") :
            string.Format(Text("Count", "{0:N0} results"), Rows.Count);
    }

    private async Task OpenFolderAsync()
    {
        if (Selected == null || _searchedSettings != _settings()) return;
        var hit = Selected.Hit;
        var folder = await Task.Run(() => ArchiveFileSearch.VerifiedParent(hit));
        if (_disposed) return;
        if (_searchedSettings != _settings() || folder == null || !await _openFolder(folder, CancellationToken.None))
            Status = Text("FolderUnavailable", "The folder changed or could not be opened. Search again to refresh the results.");
    }

    private static string LimitText(ArchiveFileSearchLimit limit) => limit switch
    {
        ArchiveFileSearchLimit.NoArchive => Text("NoArchive", "Set up the game archive before searching."),
        ArchiveFileSearchLimit.Changed => Text("Changed", "The location changed during the search."),
        ArchiveFileSearchLimit.Unsafe => Text("Unsafe", "Link, separate mount, or special file skipped."),
        ArchiveFileSearchLimit.Busy => Text("Busy", "An archive operation is in progress."),
        ArchiveFileSearchLimit.Metadata => Text("Metadata", "The archive records are missing, busy, or could not be verified."),
        _ => Text("Unavailable", "This location could not be read.")
    };

    private static string Text(string key, string fallback) => GameArchiveStrings.Get("FileSearch." + key, fallback);

    public void Dispose()
    {
        _disposed = true;
        Search.Cancel();
    }

    internal sealed record SearchRow(ArchiveFileSearchHit Hit)
    {
        public string Path => Hit.DisplayPath;
        public string Size => StoreDiskSpaceHelper.FormatByteSize(Hit.Stamp.Size);
        public string Finding => Hit.Finding switch
        {
            ArchiveFileSearchFinding.Changed => Text("ChangedFile", "File changed"),
            ArchiveFileSearchFinding.Ignored => Text("Ignored", "Ignored"),
            _ => Text("Unrecorded", "Unrecorded")
        };
        public string ImportHint
        {
            get
            {
                if (Hit.Finding != ArchiveFileSearchFinding.Unrecorded) return "";
                var extension = System.IO.Path.GetExtension(Hit.Path).ToLowerInvariant();
                if (Hit.Area == ArchiveFileSearchArea.Gog && extension is ".exe" or ".sh" or ".run" or ".bin")
                    return Text("ImportGog", "To register a GOG installer, return to the archive and choose Add → Import existing GOG installers.");
                if (Hit.Area == ArchiveFileSearchArea.Itch && extension is ".zip" or ".7z" or ".tar" or ".gz" or ".bz2" or ".xz")
                    return Text("ImportItch", "To register an itch.io package, return to the archive and choose Add → Import existing itch.io packages.");
                return extension is ".zip" or ".exe" or ".sh" or ".run" or ".msi"
                    ? Text("ImportLocal", "To review this file as a local installer, choose Add → Add local installer in the archive.") : "";
            }
        }
    }
}
