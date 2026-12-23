using System;
using System.Threading;
using System.Collections.Generic;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Retromind.ViewModels;

/// <summary>
/// Simple log view model for long-running external processes.
/// </summary>
public partial class ProcessLogViewModel : ViewModelBase, IDisposable
{
    private readonly bool _newestFirst;
    private const int StreamingLogLimit = 64 * 1024;
    private readonly Queue<string> _streamingLines = new();
    private int _streamingCharacters;
    private bool _streamingPostPending;
    private bool _streamingLinesDropped;
    private bool _hasStreamingLog;
    public bool NewestFirst => _newestFirst;

    private CancellationTokenSource? _cts;
    private bool _disposed;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _logText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusText))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    private bool _isRunning = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _canCancel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasArchiveRetry))]
    private IAsyncRelayCommand? _retryArchiveCommand;

    public bool HasArchiveRetry => RetryArchiveCommand != null;

    [ObservableProperty]
    private bool _isCancelled;

    public string StatusText => IsCancelled
        ? "Cancelled."
        : IsRunning ? "Running..." : "Finished.";

    public IRelayCommand<Avalonia.Controls.Window?> CloseCommand { get; }
    public IRelayCommand CancelCommand { get; }

    public ProcessLogViewModel(string title, bool newestFirst = false)
    {
        Title = title;
        _newestFirst = newestFirst;
        _cts = new CancellationTokenSource();
        
        CloseCommand = new RelayCommand<Avalonia.Controls.Window?>(win => win?.Close());
        CancelCommand = new RelayCommand(CancelOperation, CanCancelOperation);
    }

    private void CancelOperation()
    {
        if (_cts is not null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
            IsCancelled = true;
            CanCancel = false;
            AppendLine("Cancellation requested by user...");
        }
    }

    private bool CanCancelOperation() => CanCancel && !IsCancelled;

    /// <summary>
    /// Returns the CancellationToken for the current operation.
    /// </summary>
    public CancellationToken Token => _cts?.Token ?? CancellationToken.None;

    internal bool BeginRetry()
    {
        if (_disposed) return false;
        DisposeCts();
        _cts = new CancellationTokenSource();
        IsCancelled = false;
        IsRunning = true;
        EnableCancel();
        return true;
    }

    /// <summary>
    /// Enables the cancel button for an operation that supports cancellation.
    /// </summary>
    public void EnableCancel()
    {
        CanCancel = true;
    }

    /// <summary>
    /// Marks the operation as finished (success or failure), disabling cancel.
    /// </summary>
    public void MarkFinished()
    {
        CanCancel = false;
        DisposeCts();
    }

    /// <summary>
    /// Marks the operation as canceled by the user.
    /// </summary>
    public void MarkCancelled(string? message = null)
    {
        IsCancelled = true;
        CanCancel = false;
        if (!string.IsNullOrWhiteSpace(message))
            AppendLine(message);
        DisposeCts();
    }

    private void DisposeCts()
    {
        if (_cts is not null)
        {
            _cts.Dispose();
            _cts = null;
        }
    }

    public void AppendLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        if (string.IsNullOrEmpty(LogText))
        {
            LogText = line;
            return;
        }

        AppendBlock(line);
    }

    internal void AppendStreamingLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        if (line.Length > StreamingLogLimit / 2)
            line = line[..(StreamingLogLimit / 2)] + " […]";
        lock (_streamingLines)
        {
            while (_streamingCharacters + line.Length + Environment.NewLine.Length > StreamingLogLimit)
            {
                _streamingCharacters -= _streamingLines.Dequeue().Length + Environment.NewLine.Length;
                _streamingLinesDropped = true;
            }
            _streamingLines.Enqueue(line);
            _streamingCharacters += line.Length + Environment.NewLine.Length;
            if (_streamingPostPending)
                return;
            _streamingPostPending = true;
        }

        Dispatcher.UIThread.Post(FlushStreamingLines, DispatcherPriority.Background);
    }

    private void FlushStreamingLines()
    {
        string[] lines;
        bool dropped;
        lock (_streamingLines)
        {
            lines = _streamingLines.ToArray();
            dropped = _streamingLinesDropped;
            _streamingLines.Clear();
            _streamingCharacters = 0;
            _streamingPostPending = false;
            _streamingLinesDropped = false;
        }

        if (_disposed || lines.Length == 0)
            return;
        _hasStreamingLog = true;
        if (dropped)
            AppendBlock(T("Downloads.LegendaryOutputTruncated", "Legendary output was shortened."));
        if (_newestFirst)
            Array.Reverse(lines);
        AppendBlock(string.Join(Environment.NewLine, lines));
    }

    private void AppendBlock(string block)
    {
        var text = string.IsNullOrEmpty(LogText) ? block : _newestFirst
            ? block + Environment.NewLine + LogText
            : LogText + Environment.NewLine + block;
        if (_hasStreamingLog && text.Length > StreamingLogLimit)
        {
            var notice = T("Downloads.LegendaryOutputTruncated", "Legendary output was shortened.") + Environment.NewLine;
            var limit = StreamingLogLimit - notice.Length;
            text = _newestFirst ? text[..limit] + Environment.NewLine + notice.TrimEnd() : notice + text[^limit..];
        }
        LogText = text;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _cts?.Cancel();
        DisposeCts();
    }
}
