using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Retromind.Views;

public partial class GogAuthenticationView : Window
{
    private Uri _redirectUri = new("https://embed.gog.com/on_login_success");
    private string? _sessionDirectory;
    private string? _dataDirectory;
    private string? _cacheDirectory;
    private NativeWebView _loginWebView = null!;
    private TextBlock _statusTextBlock = null!;
    private bool _finished;
    private bool _wpeRequested;

    public GogAuthenticationView()
    {
        InitializeComponent();
    }

    public GogAuthenticationView(Uri authorizeUri, Uri redirectUri, string title, string message)
        : this()
    {
        _redirectUri = redirectUri;
        Title = title;
        _statusTextBlock.Text = message;

        CreateSessionDirectories();
        try
        {
            _loginWebView.Source = authorizeUri;
        }
        catch
        {
            TryDeleteSessionDirectory(_sessionDirectory);
            throw;
        }
    }

    public Uri? CallbackUri { get; private set; }
    public Exception? InitializationException { get; private set; }

    public async Task<bool> AuthenticateAsync(Window owner, CancellationToken ct)
    {
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
        try
        {
            ct.ThrowIfCancellationRequested();
            using var cancellationRegistration = ct.Register(() =>
                Dispatcher.UIThread.Post(() => Finish()));
            return await ShowDialog<bool>(owner);
        }
        finally
        {
            _finished = true;
            Dispatcher.UIThread.UnhandledException -= OnDispatcherUnhandledException;
            await DeleteSessionDirectoryAsync();
        }
    }

    private void OnEnvironmentRequested(object? sender, WebViewEnvironmentRequestedEventArgs e)
    {
        if (e is not LinuxWpeWebViewEnvironmentRequestedEventArgs wpe)
            return;

        _wpeRequested = true;
        wpe.DataDirectory = _dataDirectory;
        wpe.CacheDirectory = _cacheDirectory;
        wpe.RenderingMode = WpeRenderingMode.Shm;
    }

    private void OnAdapterCreated(object? sender, WebViewAdapterEventArgs e)
    {
        if (_loginWebView.AdapterInfo?.Type != WebViewAdapterType.WpeWebKit)
        {
            Finish(error: new PlatformNotSupportedException("The GOG login dialog requires WPE WebKit."));
            return;
        }

        _statusTextBlock.IsVisible = false;
    }

    internal void OnNavigationStarted(object? sender, WebViewNavigationStartingEventArgs e)
    {
        if (e.Request == null || !IsCallbackUri(e.Request, _redirectUri))
            return;

        e.Cancel = true;
        Finish(callback: e.Request);
    }

    internal void OnNavigationCompleted(object? sender, WebViewNavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
            Finish(error: new InvalidOperationException("The embedded GOG login page could not be loaded."));
    }

    internal void OnProcessTerminated(object? sender, WebViewProcessTerminatedEventArgs e)
    {
        Finish(error: new InvalidOperationException("The embedded GOG login web process terminated."));
    }

    private void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_finished || !IsWebViewException(e.Exception))
            return;

        e.Handled = true;
        Finish(error: e.Exception);
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e)
    {
        Finish();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
            _finished = true;
    }

    private void Finish(Uri? callback = null, Exception? error = null)
    {
        if (_finished)
            return;

        _finished = true;
        CallbackUri = callback;
        InitializationException = error;

        // Let the native callback return before detaching its adapter.
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible)
                Close(callback != null);
        });
    }

    private void CreateSessionDirectories()
    {
        _sessionDirectory = Path.Combine(
            Path.GetTempPath(),
            "retromind-gog-auth",
            Guid.NewGuid().ToString("N"));
        _dataDirectory = Path.Combine(_sessionDirectory, "data");
        _cacheDirectory = Path.Combine(_sessionDirectory, "cache");

        try
        {
            Directory.CreateDirectory(_dataDirectory);
            Directory.CreateDirectory(_cacheDirectory);

            if (OperatingSystem.IsLinux())
            {
                File.SetUnixFileMode(
                    _sessionDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch
        {
            TryDeleteSessionDirectory(_sessionDirectory);
            throw;
        }
    }

    private async Task DeleteSessionDirectoryAsync()
    {
        var sessionDirectory = _sessionDirectory;
        _sessionDirectory = null;
        _dataDirectory = null;
        _cacheDirectory = null;

        if (string.IsNullOrWhiteSpace(sessionDirectory))
            return;

        if (_wpeRequested)
            await Task.Run(() => RetireSessionDirectoryAsync(sessionDirectory));
        else
            TryDeleteSessionDirectory(sessionDirectory);
    }

    internal static async Task RetireSessionDirectoryAsync(string sessionDirectory)
    {
        // WPE's shared network process can recreate a closed profile even after
        // AdapterDestroyed. Arm the watch before deleting, scoped to this login.
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(Path.GetDirectoryName(sessionDirectory)!, Path.GetFileName(sessionDirectory))
            {
                NotifyFilter = NotifyFilters.DirectoryName
            };
            watcher.Created += (_, _) => _ = RemoveProfileAsync(sessionDirectory);
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Debug.WriteLine($"[GOG] Could not watch temporary WPE login data: {ex.Message}");
        }

        await RemoveProfileAsync(sessionDirectory).ConfigureAwait(false);
        _ = FinishCleanupAsync(sessionDirectory, watcher);
    }

    private static async Task RemoveProfileAsync(string sessionDirectory)
    {
        // A creation event can arrive while WPE is still populating the directory.
        // Cope with files added during recursive deletion.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await Task.Delay(40).ConfigureAwait(false);
            TryDeleteSessionDirectory(sessionDirectory);
            if (!Directory.Exists(sessionDirectory))
                break;
        }
    }

    private static async Task FinishCleanupAsync(string sessionDirectory, FileSystemWatcher? watcher)
    {
        // Cover missed notifications and unavailable watches without holding up a new login.
        using (watcher)
        {
            foreach (var delay in new[] { 250, 500, 1000, 2000, 4000 })
            {
                await Task.Delay(delay).ConfigureAwait(false);
                TryDeleteSessionDirectory(sessionDirectory);
            }
        }
    }

    private static void TryDeleteSessionDirectory(string? sessionDirectory)
    {
        if (string.IsNullOrWhiteSpace(sessionDirectory) || !Directory.Exists(sessionDirectory))
            return;

        try
        {
            Directory.Delete(sessionDirectory, recursive: true);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[GOG] Could not remove temporary WPE login data: {ex.Message}");
        }
    }

    internal static bool IsCallbackUri(Uri candidate, Uri callback)
    {
        if (!string.Equals(candidate.Scheme, callback.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(candidate.Host, callback.Host, StringComparison.OrdinalIgnoreCase) ||
            candidate.Port != callback.Port ||
            !string.Equals(candidate.AbsolutePath, callback.AbsolutePath, StringComparison.Ordinal))
        {
            return false;
        }

        var expectedQuery = HttpUtility.ParseQueryString(callback.Query);
        var candidateQuery = HttpUtility.ParseQueryString(candidate.Query);
        foreach (var key in expectedQuery.AllKeys)
        {
            if (key == null || !string.Equals(expectedQuery[key], candidateQuery[key], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static bool IsWebViewException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current.StackTrace?.Contains("Avalonia.Controls.WebView", StringComparison.Ordinal) == true ||
                current.Message.Contains("WPE", StringComparison.OrdinalIgnoreCase) ||
                current.Message.Contains("WebKit", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
        _loginWebView = FindRequiredControl<NativeWebView>("LoginWebView");
        _loginWebView.AdapterPreference = [WebViewAdapterType.WpeWebKit];
        _statusTextBlock = FindRequiredControl<TextBlock>("StatusTextBlock");
    }

    private TControl FindRequiredControl<TControl>(string name)
        where TControl : Control
    {
        return this.FindControl<TControl>(name)
               ?? throw new InvalidOperationException($"Required control '{name}' was not found.");
    }
}
