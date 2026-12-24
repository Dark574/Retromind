using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Helpers;

internal static class SystemFileManagerLauncher
{
    internal static Task<bool> OpenLinuxDirectoryAsync(string path, CancellationToken ct) => OpenLinuxPathAsync(path, ct);

    internal static async Task<bool> OpenLinuxPathAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (CreateLinuxStartInfo(path) is not { } startInfo)
                return false;
            using var process = Process.Start(startInfo);
            if (process == null)
                return false;

            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
                return process.ExitCode == 0;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Some desktop handlers keep xdg-open attached until the window closes.
                return !process.HasExited || process.ExitCode == 0;
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static ProcessStartInfo? CreateLinuxStartInfo(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return null;

        var startInfo = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true };
        HostProcessEnvironmentSanitizer.Sanitize(startInfo);
        startInfo.Environment.TryGetValue("PATH", out var hostPath);
        if (EnvironmentPathHelper.TryFindExecutableInPath("xdg-open", hostPath) is not { } opener)
            return null;

        startInfo.FileName = opener;
        startInfo.ArgumentList.Add(path);
        return startInfo;
    }
}
