using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal enum ItchRpcMethod
{
    Version,
    Profiles,
    Login,
    UseSavedLogin,
    OwnedKeys,
    Bundles,
    BundleGames,
    Collections,
    CollectionGames,
    Game,
    Ownership,
    Uploads
}

internal interface IItchButler : IAsyncDisposable
{
    Task<JsonElement> CallAsync(ItchRpcMethod method, object? parameters, CancellationToken ct);
}

internal sealed class ItchButler : IItchButler
{
    internal const string Version = "15.32.0";
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
    private const int MaxFrameChars = 4 * 1024 * 1024;
    private readonly Process _process;
    private readonly Task _discardErrors;
    private readonly char[] _buffer = new char[8192];
    private int _start;
    private int _end;
    private int _nextId;

    private ItchButler(Process process)
    {
        _process = process;
        _discardErrors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    }

    internal static string? FindExecutable(string name) => AppImageToolResolver.ResolveBundledExecutable(name) ??
        (File.Exists(Path.Combine(AppContext.BaseDirectory, name)) ? Path.Combine(AppContext.BaseDirectory, name) : null);

    internal static bool IsAvailable => OperatingSystem.IsLinux() &&
        FindExecutable("butler") != null && FindExecutable("retromind-butler-launch") != null;

    internal static async Task<IItchButler> StartAsync(ItchHostState.Workspace workspace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var launcher = FindExecutable("retromind-butler-launch");
        var executable = FindExecutable("butler");
        if (!OperatingSystem.IsLinux() || launcher == null || executable == null)
            throw new ItchException(ItchFailure.Unavailable);

        var info = new ProcessStartInfo(launcher)
        {
            WorkingDirectory = workspace.PathToSession,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        info.Environment["PATH"] = "/usr/bin:/bin";
        info.Environment["LANG"] = "C.UTF-8";
        info.Environment["HOME"] = workspace.PathToSession;
        info.Environment["XDG_CONFIG_HOME"] = Path.Combine(workspace.PathToSession, "config");
        info.Environment["XDG_DATA_HOME"] = Path.Combine(workspace.PathToSession, "data");
        info.Environment["XDG_CACHE_HOME"] = Path.Combine(workspace.PathToSession, "cache");
        info.Environment["XDG_STATE_HOME"] = Path.Combine(workspace.PathToSession, "state");
        info.Environment["GOPS_CONFIG_DIR"] = Path.Combine(workspace.PathToSession, "gops");
        info.Environment["TMPDIR"] = workspace.PathToSession;
        AppImageToolResolver.ConfigureBundledToolEnvironment(info, executable);
        foreach (var argument in new[]
                 {
                     Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), executable,
                     "daemon", "--transport", "stdio", "--json", "--dbpath", workspace.Database,
                     "--address", "https://itch.io", "--user-agent", "Retromind/itch.io"
                 })
            info.ArgumentList.Add(argument);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new ItchException(ItchFailure.Process);
        }
        catch (Win32Exception)
        {
            throw new ItchException(ItchFailure.Process);
        }

        var session = new ItchButler(process);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var result = await session.CallAsync(ItchRpcMethod.Version, null, timeout.Token).ConfigureAwait(false);
            if (ItchJson.Text(result, "version") != $"v{Version}")
                throw new ItchException(ItchFailure.Unavailable);
            return session;
        }
        catch (Exception ex)
        {
            await session.DisposeAsync().ConfigureAwait(false);
            if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                throw new ItchException(ItchFailure.Process);
            throw;
        }
    }

    public async Task<JsonElement> CallAsync(ItchRpcMethod method, object? parameters, CancellationToken ct)
    {
        var id = ++_nextId;
        var name = method switch
        {
            ItchRpcMethod.Version => "Version.Get",
            ItchRpcMethod.Profiles => "Profile.List",
            ItchRpcMethod.Login => "Profile.LoginWithAPIKey",
            ItchRpcMethod.UseSavedLogin => "Profile.UseSavedLogin",
            ItchRpcMethod.OwnedKeys => "Fetch.ProfileOwnedKeys",
            ItchRpcMethod.Bundles => "Fetch.ProfileOwnedBundles",
            ItchRpcMethod.BundleGames => "Fetch.BundleGames",
            ItchRpcMethod.Collections => "Fetch.ProfileCollections",
            ItchRpcMethod.CollectionGames => "Fetch.Collection.Games",
            ItchRpcMethod.Game => "Fetch.Game",
            ItchRpcMethod.Ownership => "Fetch.GameOwnership",
            ItchRpcMethod.Uploads => "Fetch.GameUploads",
            _ => throw new ArgumentOutOfRangeException(nameof(method))
        };
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method = name, @params = parameters ?? new { } });
        try
        {
            await _process.StandardInput.WriteLineAsync(request.AsMemory(), ct).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            while (true)
            {
                using var reply = JsonDocument.Parse(await ReadFrameAsync(ct).ConfigureAwait(false));
                var root = reply.RootElement;
                if (ItchJson.Field(root, "method").ValueKind != JsonValueKind.Undefined)
                {
                    if (ItchJson.Field(root, "id").ValueKind != JsonValueKind.Undefined)
                        throw new ItchException(ItchFailure.Process);
                    continue;
                }
                if (ItchJson.Number(root, "id") != id)
                    throw new ItchException(ItchFailure.Process);
                var error = ItchJson.Field(root, "error");
                if (error.ValueKind == JsonValueKind.Object)
                    throw new ItchException(ErrorFailure(error));
                var result = ItchJson.Field(root, "result");
                if (result.ValueKind != JsonValueKind.Object)
                    throw new ItchException(ItchFailure.Process);
                return result.Clone();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
        {
            throw new ItchException(ItchFailure.Process);
        }
    }

    private static ItchFailure ErrorFailure(JsonElement error)
    {
        var status = ItchJson.Number(ItchJson.Field(ItchJson.Field(error, "data"), "apiError"), "statusCode");
        return status switch
        {
            401 => ItchFailure.InvalidCredentials,
            403 => ItchFailure.Forbidden,
            404 => ItchFailure.NotFound,
            429 => ItchFailure.RateLimited,
            >= 500 and <= 599 => ItchFailure.Offline,
            _ when ItchJson.Number(error, "code") == 9000 => ItchFailure.Offline,
            _ => ItchFailure.Catalog
        };
    }

    private async Task<string> ReadFrameAsync(CancellationToken ct)
    {
        var line = new System.Text.StringBuilder();
        while (true)
        {
            if (_start == _end)
            {
                _end = await _process.StandardOutput.ReadAsync(_buffer.AsMemory(), ct).ConfigureAwait(false);
                _start = 0;
                if (_end == 0)
                    throw new EndOfStreamException();
            }
            var newline = Array.IndexOf(_buffer, '\n', _start, _end - _start);
            var count = (newline < 0 ? _end : newline) - _start;
            if (count > MaxFrameChars - line.Length)
                throw new ItchException(ItchFailure.Process);
            line.Append(_buffer, _start, count);
            _start += count;
            if (newline >= 0)
            {
                _start++;
                return line.ToString();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // EOF is Butler's clean stdio shutdown. Closing stdout also unblocks an interrupted reply.
            var input = _process.StandardInput;
            input.BaseStream.Dispose();
            try { input.Dispose(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            _process.StandardOutput.Dispose();
            using var timeout = new CancellationTokenSource(ShutdownTimeout);
            try
            {
                await _process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { _process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (_process.HasExited) { }
                using var killedTimeout = new CancellationTokenSource(ShutdownTimeout);
                try { await _process.WaitForExitAsync(killedTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw new ItchException(ItchFailure.Process); }
            }
        }
        finally
        {
            _process.StandardError.Dispose();
            try { await _discardErrors.ConfigureAwait(false); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            _process.Dispose();
        }
    }
}
