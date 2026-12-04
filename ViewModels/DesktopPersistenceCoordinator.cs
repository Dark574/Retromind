using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Retromind.Helpers;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services;

namespace Retromind.ViewModels;

internal sealed class DesktopPersistenceCoordinator : IDisposable
{
    private static readonly TimeSpan SettingsSaveDelay = TimeSpan.FromMilliseconds(500);

    internal static string OperationSavePendingMessage() => ViewModelBase.T(
        "Persistence.OperationSavePending",
        "The operation completed, but its changes could not be fully saved. Changes remain in memory; completed work was retained.");

    private readonly LibraryChangeTracker _libraryTracker;
    private readonly SettingsService _settingsService;
    private readonly Func<bool> _libraryLoadFailed;
    private readonly Func<Task<string>> _captureSettings;
    private readonly IErrorService _errorService;
    private readonly Func<string, Task<bool>> _tryShowSaveFailure;

    private readonly object _stateLock = new();
    private CancellationTokenSource? _settingsSaveCancellation;
    private int _settingsDirtyVersion;
    internal int SettingsVersion => Volatile.Read(ref _settingsDirtyVersion);
    private int _settingsPublishedVersion;
    private int _settingsRetryAttempt;
    private bool _shutdown;
    private bool _disposed;
    private bool _librarySaveFailed;
    private bool _settingsSaveFailed;
    private int _saveFailureNoticeShown;
    private int _suppressSaveFailureNotice;

    internal event Action? SaveStatusChanged;

    internal (bool Library, bool Settings) PendingFailures
    {
        get
        {
            lock (_stateLock)
                return (_librarySaveFailed, _settingsSaveFailed);
        }
    }

    internal DesktopPersistenceCoordinator(
        LibraryChangeTracker libraryTracker,
        SettingsService settingsService,
        Func<bool> libraryLoadFailed,
        Func<Task<string>> captureSettings,
        IErrorService errorService,
        Func<string, Task<bool>> tryShowSaveFailure)
    {
        _libraryTracker = libraryTracker;
        _settingsService = settingsService;
        _libraryLoadFailed = libraryLoadFailed;
        _captureSettings = captureSettings;
        _errorService = errorService;
        _tryShowSaveFailure = tryShowSaveFailure;

        _libraryTracker.SaveFailed += OnLibrarySaveFailed;
        _libraryTracker.SaveSucceeded += OnLibrarySaveSucceeded;
    }

    // Settings credential changes depend on the actual settings write, even during a partial save.
    internal Task<(bool AllSaved, bool SettingsSaved)> SaveAsync() => SaveAsync(null);

    internal async Task<(bool AllSaved, bool SettingsSaved)> SaveAsync(Action? afterLibrarySave)
    {
        var librarySaved = false;
        if (!_libraryLoadFailed() && _libraryTracker.IsTracking)
        {
            try
            {
                if (afterLibrarySave == null)
                {
                    await _libraryTracker.SaveIfDirtyAsync(force: false).ConfigureAwait(false);
                    librarySaved = _libraryTracker.IsTracking && !_libraryTracker.IsDirty;
                }
                else
                {
                    librarySaved = await _libraryTracker.SaveAndConfirmAsync(afterLibrarySave).ConfigureAwait(false);
                }
            }
            catch
            {
                // The tracker retains dirty state and its SaveFailed event owns the report.
                return (false, false);
            }
        }

        if (_settingsService.HasLoadFailure)
            return (false, false);

        var saveVersion = Volatile.Read(ref _settingsDirtyVersion);
        try
        {
            await SaveSettingsSnapshotAsync(saveVersion).ConfigureAwait(false);
            lock (_stateLock)
                return (librarySaved && !_libraryLoadFailed() && _libraryTracker.IsTracking && !_libraryTracker.IsDirty &&
                        !_librarySaveFailed && !_settingsSaveFailed &&
                        Volatile.Read(ref _settingsDirtyVersion) == saveVersion, true);
        }
        catch (OperationCanceledException)
        {
            // Restore deliberately rejects regular settings writes.
            return (false, false);
        }
        catch (Exception)
        {
            return (false, false);
        }
    }

    internal async Task<bool> SaveLibraryAsync()
    {
        if (_libraryLoadFailed() || !_libraryTracker.IsTracking)
            return false;
        try
        {
            await _libraryTracker.SaveIfDirtyAsync(force: false).ConfigureAwait(false);
            return _libraryTracker.IsTracking && !_libraryTracker.IsDirty;
        }
        catch
        {
            return false;
        }
    }

    internal Task ScheduleSettingsSave()
    {
        if (_settingsService.HasLoadFailure)
            return Task.CompletedTask;

        lock (_stateLock)
        {
            var version = Interlocked.Increment(ref _settingsDirtyVersion);
            _settingsRetryAttempt = 0;
            return _shutdown || _disposed ? Task.CompletedTask : ScheduleSettingsWrite(version, SettingsSaveDelay);
        }
    }

    // Called under _stateLock. Both a newer edit and a restore cancel the active debounce.
    private Task ScheduleSettingsWrite(int version, TimeSpan delay)
    {
        CancelSettingsWrite();
        _settingsSaveCancellation = new CancellationTokenSource();
        var token = _settingsSaveCancellation.Token;
        return Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
                await SaveSettingsSnapshotAsync(version, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // A later edit, restore or shutdown owns persistence now.
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Settings] Debounced save failed: {ex.Message}");
            }
        });
    }

    internal void CancelPendingSettingsSave()
    {
        lock (_stateLock)
            CancelSettingsWrite();
    }

    private void CancelSettingsWrite()
    {
        _settingsSaveCancellation?.Cancel();
        _settingsSaveCancellation?.Dispose();
        _settingsSaveCancellation = null;
    }

    internal void ResumeAfterCancelledShutdown()
    {
        Interlocked.Exchange(ref _suppressSaveFailureNotice, 0);
        lock (_stateLock)
        {
            _shutdown = false;
            if (!_settingsService.HasLoadFailure && (_settingsSaveFailed || SettingsVersion != _settingsPublishedVersion))
            {
                _settingsRetryAttempt = 0;
                _ = ScheduleSettingsWrite(SettingsVersion, MetadataSaveRetry.Delays[0]);
            }
        }
        _libraryTracker.ResumeSaveRetry();
    }

    internal void BeginShutdown()
    {
        Interlocked.Exchange(ref _suppressSaveFailureNotice, 1);
        _libraryTracker.SuspendSaveRetry();
        lock (_stateLock)
        {
            _shutdown = true;
            CancelSettingsWrite();
        }
    }

    internal async Task FlushAsync(Func<bool>? captureFinalSettings = null)
    {
        BeginShutdown();

        int CaptureSettingsVersion()
        {
            if (captureFinalSettings?.Invoke() == true)
                _ = ScheduleSettingsSave();
            return SettingsVersion;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var saveLibrary = !_libraryLoadFailed() && _libraryTracker.IsTracking;
            if (saveLibrary)
                await _libraryTracker.SaveIfDirtyAsync(force: attempt == 0).ConfigureAwait(false);

            var settingsVersion = SettingsVersion;
            if (!_settingsService.HasLoadFailure)
            {
                settingsVersion = await UiThreadHelper.InvokeAsync(CaptureSettingsVersion).ConfigureAwait(false);
                await SaveSettingsSnapshotAsync(settingsVersion).ConfigureAwait(false);
            }

            // Recheck the live settings and library on the dispatcher before committing to exit.
            // Capture may record a newer BigMode selection made while the previous write was in flight.
            if (await _libraryTracker.TrySealAsync(() =>
                (!saveLibrary || !_libraryTracker.IsDirty) &&
                (_settingsService.HasLoadFailure || CaptureSettingsVersion() == settingsVersion))
                .ConfigureAwait(false))
                return;
        }

        throw new IOException("Retromind metadata kept changing during the final save.");
    }

    private async Task SaveSettingsSnapshotAsync(int saveVersion, CancellationToken token = default)
    {
        var reported = false;
        try
        {
            await _settingsService.RunSavePipelineAsync(async () =>
            {
                try
                {
                    var json = await _captureSettings().ConfigureAwait(false);
                    await _settingsService.SaveJsonAsync(json, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !token.IsCancellationRequested)
                {
                    // Report before releasing the pipeline gate so a later successful
                    // publication always supersedes this attempt's failure.
                    reported = true;
                    OnSettingsSaveFailed(ex, saveVersion, token);
                    throw;
                }
                lock (_stateLock)
                {
                    if (SettingsVersion == saveVersion)
                    {
                        _settingsPublishedVersion = saveVersion;
                        _settingsSaveFailed = false;
                        _settingsRetryAttempt = 0;
                        CancelSettingsWrite();
                        TryClearSaveFailureNotice();
                    }
                }
                SaveStatusChanged?.Invoke();
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!reported && ex is not OperationCanceledException && !token.IsCancellationRequested)
        {
            OnSettingsSaveFailed(ex, saveVersion, token);
            throw;
        }
    }

    private void OnLibrarySaveFailed(Exception exception)
    {
        lock (_stateLock) _librarySaveFailed = true;
        SaveStatusChanged?.Invoke();
        if (exception is not OperationCanceledException)
            ReportSaveFailure(exception);
    }

    private void OnLibrarySaveSucceeded()
    {
        lock (_stateLock)
        {
            if (!_libraryTracker.IsDirty)
                _librarySaveFailed = false;
            TryClearSaveFailureNotice();
        }
        SaveStatusChanged?.Invoke();
    }

    private void OnSettingsSaveFailed(Exception exception, int version, CancellationToken token = default)
    {
        lock (_stateLock)
        {
            _settingsSaveFailed = true;
            if (!_disposed && !_shutdown && !token.IsCancellationRequested && version == SettingsVersion &&
                MetadataSaveRetry.IsRetryable(exception) && _settingsRetryAttempt < MetadataSaveRetry.Delays.Length)
                _ = ScheduleSettingsWrite(version, MetadataSaveRetry.Delays[_settingsRetryAttempt++]);
        }
        SaveStatusChanged?.Invoke();
        ReportSaveFailure(exception);
    }

    // Called under _stateLock. A successful write only resolves its own store's failure.
    private void TryClearSaveFailureNotice()
    {
        if (!_librarySaveFailed && !_settingsSaveFailed && !_libraryLoadFailed() && !_settingsService.HasLoadFailure &&
            _libraryTracker.IsTracking && !_libraryTracker.IsDirty)
            ResetSaveFailureNotice();
    }

    private void ReportSaveFailure(Exception exception)
    {
        var showNotice = Volatile.Read(ref _suppressSaveFailureNotice) == 0 &&
                         Interlocked.CompareExchange(ref _saveFailureNoticeShown, 1, 0) == 0;
        var format = Strings.ResourceManager.GetString("Persistence.SaveFailedFormat", Strings.Culture);
        if (string.IsNullOrWhiteSpace(format))
            format = "Retromind could not save its data.\n\n{0}\n\nUnsaved changes remain in memory. Please check free disk space and write permissions.";
        var message = string.Format(format, exception.Message);

        _errorService.Report(new ErrorReport(
            "Persistence.SaveFailed",
            ErrorSeverity.Error,
            nameof(MainWindowViewModel),
            message,
            exception,
            Context: new Dictionary<string, string> { ["Operation"] = "Save" }),
            notifyUser: showNotice ? () => ShowSaveFailureAsync(message) : null);
    }

    private async Task ShowSaveFailureAsync(string message)
    {
        try
        {
            if (await _tryShowSaveFailure(message))
                return;
        }
        catch (Exception dialogException)
        {
            Debug.WriteLine($"[Persistence] Could not show save failure: {dialogException.Message}");
        }

        ResetSaveFailureNotice();
    }

    private void ResetSaveFailureNotice() => Interlocked.Exchange(ref _saveFailureNoticeShown, 0);

    public void Dispose()
    {
        _libraryTracker.SaveFailed -= OnLibrarySaveFailed;
        _libraryTracker.SaveSucceeded -= OnLibrarySaveSucceeded;
        lock (_stateLock)
        {
            _disposed = true;
            CancelSettingsWrite();
        }
    }
}
