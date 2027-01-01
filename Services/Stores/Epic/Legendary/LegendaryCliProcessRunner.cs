using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Services.Downloads;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Epic.Legendary;

internal sealed record LegendaryCliCommand(
    string Operation,
    IReadOnlyList<string> Arguments,
    TimeSpan Timeout,
    Action<string>? OutputReceived = null,
    string? StandardInput = null,
    bool SuppressBrowserLaunch = false,
    bool IncludeErrorDetails = true,
    bool UseExactAppConfiguration = false,
    bool LimitStreamingOutput = false,
    bool PreserveLaunchConfiguration = false)
{
    public override string ToString()
    {
        return $"LegendaryCliCommand {{ Operation = {Operation}, ArgumentCount = {Arguments.Count}, " +
               $"StandardInput = {(StandardInput == null ? "<none>" : "<redacted>")} }}";
    }
}

internal sealed record LegendaryCliResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    string? DiagnosticOutput = null,
    bool OutputTruncated = false);

internal interface ILegendaryCliProcessRunner
{
    string? ConfigDirectory => null;
    Task<LegendaryCliResult> RunAsync(LegendaryCliCommand command, CancellationToken ct = default);
}

internal sealed class LegendaryCliProcessRunner : ILegendaryCliProcessRunner
{
    internal const int StreamingHistoryCharacters = 32 * 1024;
    internal const int StreamingLineCharacters = 4 * 1024;
    internal const string ConfigPathEnvironmentVariable = "LEGENDARY_CONFIG_PATH";

    private readonly LegendaryExecutableResolver _executableResolver;
    private readonly string _configDirectory;
    private readonly SemaphoreSlim _operation = new(1, 1);

    public string ConfigDirectory => _configDirectory;

    internal LegendaryCliProcessRunner(
        LegendaryExecutableResolver executableResolver,
        string configDirectory)
    {
        _executableResolver = executableResolver ?? throw new ArgumentNullException(nameof(executableResolver));
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);
        _configDirectory = Path.GetFullPath(configDirectory);
    }

    internal static string GetDefaultConfigDirectory(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        return Path.Combine(Path.GetFullPath(dataRoot), "Tools", "Legendary", "Data");
    }

    public async Task<LegendaryCliResult> RunAsync(
        LegendaryCliCommand command,
        CancellationToken ct = default)
    {
        await _operation.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!command.UseExactAppConfiguration)
                return await RunProcessAsync(command, ct).ConfigureAwait(false);

            // Keep the real local registration while disabling aliases and Epic Launcher synchronization.
            var temporary = Directory.CreateTempSubdirectory("retromind-legendary-").FullName;
            var config = Path.Combine(temporary, "exact-app.ini");
            try
            {
                var contents = command.PreserveLaunchConfiguration
                    ? BuildExactLaunchConfiguration(File.Exists(Path.Combine(_configDirectory, "config.ini"))
                        ? await File.ReadAllLinesAsync(Path.Combine(_configDirectory, "config.ini"), ct).ConfigureAwait(false)
                        : [])
                    : """
                    [Legendary]
                    disable_auto_aliasing = true
                    egl_sync = false
                    disable_update_check = true
                    disable_update_notice = true
                    install_platform_fallback = false
                    """;
                await File.WriteAllTextAsync(config, contents, ct).ConfigureAwait(false);
                return await RunProcessAsync(command with
                {
                    Arguments = ["--config-file", config, .. command.Arguments]
                }, ct).ConfigureAwait(false);
            }
            finally
            {
                try { File.Delete(config); Directory.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { Debug.WriteLine("[Legendary] Temporary exact-app configuration could not be removed."); }
            }
        }
        finally
        {
            _operation.Release();
        }
    }

    // Legendary 0.21.1 treats an alternative INI as a replacement, not an overlay.
    // Keep launch options from the normal INI and disable only backend selection/synchronization.
    internal static string BuildExactLaunchConfiguration(IEnumerable<string> lines)
    {
        const string overrides = "disable_auto_aliasing = true\negl_sync = false\ndisable_update_check = true\ndisable_update_notice = true";
        string[] overridden = ["disable_auto_aliasing", "egl_sync", "disable_update_check", "disable_update_notice"];
        var result = new StringBuilder();
        var foundLegendary = false;
        var section = string.Empty;
        int? removedIndent = null;
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            var end = trimmed.StartsWith('[') ? trimmed.LastIndexOf(']') : -1;
            if (end > 0)
            {
                section = trimmed[1..end];
                removedIndent = null;
                if (section == "Legendary.aliases")
                    continue;
                result.AppendLine(line);
                if (section == "Legendary")
                {
                    result.AppendLine(overrides);
                    foundLegendary = true;
                }
                continue;
            }
            if (section == "Legendary.aliases")
                continue;
            var indent = line.Length - line.TrimStart().Length;
            if (removedIndent.HasValue && (trimmed.Length == 0 || trimmed.StartsWith('#') ||
                trimmed.StartsWith(';') || indent > removedIndent.Value))
                continue;
            removedIndent = null;
            var delimiter = trimmed.IndexOfAny(['=', ':']);
            if (section == "Legendary" && overridden.Contains(
                    (delimiter < 0 ? trimmed : trimmed[..delimiter]).TrimEnd(), StringComparer.OrdinalIgnoreCase))
            {
                removedIndent = indent;
                continue;
            }
            result.AppendLine(line);
        }
        if (!foundLegendary)
            result.AppendLine("[Legendary]").AppendLine(overrides);
        return result.ToString();
    }

    private async Task<LegendaryCliResult> RunProcessAsync(LegendaryCliCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(command);
        if (command.Timeout != Timeout.InfiniteTimeSpan && command.Timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(command), "The Legendary command timeout must be positive.");

        Directory.CreateDirectory(_configDirectory);
        var executablePath = _executableResolver.GetRequiredExecutable();
        var startInfo = CreateStartInfo(executablePath, command);
        var useParentPipe = command.StandardInput == null && command.Arguments.Contains("--update-only") &&
                            DownloadProcessLifetime.UseParentPipe(startInfo);

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new LegendaryCliException($"Legendary could not start the '{command.Operation}' operation.");
        }
        catch (Win32Exception ex)
        {
            throw new LegendaryCliException(
                $"Legendary could not start the '{command.Operation}' operation.",
                ex);
        }

        if (command.StandardInput != null)
        {
            try
            {
                await process.StandardInput
                    .WriteLineAsync(command.StandardInput.AsMemory(), ct)
                    .ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                TryKill(process);
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                throw new LegendaryCliException(
                    $"Legendary could not receive input for the '{command.Operation}' operation.",
                    ex);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (command.Timeout != Timeout.InfiniteTimeSpan)
            timeoutCts.CancelAfter(command.Timeout);

        var outputGate = new object();
        void ReportOutput(string line)
        {
            if (command.OutputReceived == null)
                return;

            lock (outputGate)
            {
                try
                {
                    command.OutputReceived(line);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[Legendary] Output callback failed: {ex.Message}");
                }
            }
        }

        var stdoutTask = ReadOutputAsync(
            process.StandardOutput,
            command.OutputReceived == null ? null : ReportOutput,
            command.LimitStreamingOutput,
            timeoutCts.Token);
        var stderrTask = ReadOutputAsync(
            process.StandardError,
            command.OutputReceived == null ? null : ReportOutput,
            command.LimitStreamingOutput,
            timeoutCts.Token);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            StopProcess(process, useParentPipe);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await ObserveOutputTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw new LegendaryCliException(
                $"Legendary's '{command.Operation}' operation timed out after {command.Timeout.TotalSeconds:0} seconds.");
        }
        catch (OperationCanceledException)
        {
            StopProcess(process, useParentPipe);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await ObserveOutputTasksAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var truncated = stdout.Truncated || stderr.Truncated;
        if (truncated)
            ReportOutput(TruncationNotice);
        return new LegendaryCliResult(process.ExitCode, stdout.Text, stderr.Text,
            stderr.Diagnostic ?? stdout.Diagnostic, truncated);
    }

    private static string TruncationNotice =>
        Resources.Strings.ResourceManager.GetString("Downloads.LegendaryOutputTruncated", Resources.Strings.Culture) ??
        "Legendary output was shortened.";

    private sealed record CapturedOutput(string Text, string? Diagnostic, bool Truncated);

    private static async Task<CapturedOutput> ReadOutputAsync(
        StreamReader reader, Action<string>? outputReceived, bool limited, CancellationToken ct)
    {
        var completeOutput = limited ? null : new StringBuilder();
        const int startingCharacters = 2048;
        var beginning = limited ? new StringBuilder(startingCharacters) : null;
        var history = limited ? new char[StreamingHistoryCharacters - startingCharacters] : null;
        var pendingLine = outputReceived != null || limited ? new StringBuilder() : null;
        var buffer = new char[2048];
        var position = 0;
        var retained = 0;
        var shortenedHistory = false;
        var shortenedLine = false;
        var shortenedAnyLine = false;
        string? firstDiagnostic = null;
        string? lastDiagnostic = null;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
                break;

            completeOutput?.Append(buffer, 0, read);
            if (history != null)
            {
                var startLength = Math.Min(read, startingCharacters - beginning!.Length);
                beginning.Append(buffer, 0, startLength);
                var remaining = read - startLength;
                var beforeWrap = Math.Min(remaining, history.Length - position);
                buffer.AsSpan(startLength, beforeWrap).CopyTo(history.AsSpan(position));
                buffer.AsSpan(startLength + beforeWrap, remaining - beforeWrap).CopyTo(history);
                position = (position + remaining) % history.Length;
                shortenedHistory |= remaining > history.Length - retained;
                retained = Math.Min(history.Length, retained + remaining);
            }

            if (pendingLine == null)
                continue;
            for (var index = 0; index < read; index++)
            {
                var character = buffer[index];
                if (character is '\r' or '\n')
                    ReportPendingLine();
                else if (limited && pendingLine.Length == StreamingLineCharacters)
                    shortenedLine = true;
                else
                    pendingLine.Append(character);
            }
        }

        ReportPendingLine();
        if (history == null)
            return new CapturedOutput(completeOutput!.ToString(), null, false);
        var start = (position + history.Length - retained) % history.Length;
        var firstPart = Math.Min(retained, history.Length - start);
        var notice = shortenedHistory || shortenedAnyLine ? Environment.NewLine + TruncationNotice + Environment.NewLine : string.Empty;
        var text = beginning!.ToString() + notice + new string(history, start, firstPart) + new string(history, 0, retained - firstPart);
        var diagnostic = lastDiagnostic == firstDiagnostic ? firstDiagnostic
            : lastDiagnostic + Environment.NewLine + firstDiagnostic;
        return new CapturedOutput(text, diagnostic, shortenedHistory || shortenedAnyLine);

        void ReportPendingLine()
        {
            if (pendingLine is not { Length: > 0 })
                return;

            var line = pendingLine.ToString().Trim();
            pendingLine.Clear();
            if (shortenedLine)
            {
                shortenedAnyLine = true;
                shortenedLine = false;
                line += " […]";
            }
            if (line.Length == 0)
                return;
            if (limited && IsDiagnosticLine(line))
            {
                firstDiagnostic ??= line;
                lastDiagnostic = line;
            }
            outputReceived?.Invoke(line);
        }
    }

    private static bool IsDiagnosticLine(string line) =>
        line.Contains("error", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("exception", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("critical", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("fatal", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("denied", StringComparison.OrdinalIgnoreCase) ||
        line.Contains("refused", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Traceback", StringComparison.Ordinal);

    private ProcessStartInfo CreateStartInfo(
        string executablePath,
        LegendaryCliCommand command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = command.StandardInput != null,
            CreateNoWindow = true
        };

        ChildProcessEnvironment.RemoveInheritedCredentials(startInfo);
        // Legendary supports this override natively and will keep config, credentials,
        // manifests and temporary metadata inside this Retromind-owned directory.
        startInfo.Environment[ConfigPathEnvironmentVariable] = _configDirectory;
        startInfo.Environment.Remove("VLC_PLUGIN_PATH");
        if (command.SuppressBrowserLaunch)
        {
            // Retromind already opened the Epic authorization page. Legendary's
            // interactive stdin flow would otherwise open it a second time.
            startInfo.Environment["BROWSER"] = "true";
        }
        AppImageToolResolver.ConfigureBundledToolEnvironment(startInfo, executablePath);

        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    private static async Task ObserveOutputTasksAsync(Task<CapturedOutput> stdoutTask, Task<CapturedOutput> stderrTask)
    {
        try
        {
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The caller's cancellation is already propagated by RunAsync.
        }
    }

    private static void StopProcess(Process process, bool useParentPipe)
    {
        if (useParentPipe)
            process.StandardInput.Close();
        else
            TryKill(process);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Best effort during cancellation/timeout.
        }
    }
}
