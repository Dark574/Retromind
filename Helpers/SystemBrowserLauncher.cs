using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace Retromind.Helpers;

public static class SystemBrowserLauncher
{
    public static bool TryOpen(Uri uri, out Exception? error)
    {
        try
        {
            using var process = Process.Start(CreateStartInfo(uri));
            if (process == null)
                throw new InvalidOperationException("Browser process could not be started.");

            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = ex;
            return false;
        }
    }

    internal static async Task<bool> TryOpenQuietlyAsync(Uri uri, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsLinux())
            return TryOpen(uri, out _);

        try
        {
            using var process = Process.Start(CreateQuietLinuxStartInfo(uri));
            if (process == null)
                return false;

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal static ProcessStartInfo CreateQuietLinuxStartInfo(Uri uri)
    {
        var startInfo = CreateStartInfo(uri);
        // Desktop helpers may echo their URL. Pass it as a positional argument and discard their output.
        startInfo.FileName = "/bin/sh";
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("exec xdg-open \"$1\" </dev/null >/dev/null 2>&1");
        startInfo.ArgumentList.Add("retromind-browser");
        startInfo.ArgumentList.Add(uri.AbsoluteUri);
        return startInfo;
    }

    internal static ProcessStartInfo CreateStartInfo(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri)
            throw new ArgumentException("Browser URI must be absolute.", nameof(uri));

        if (OperatingSystem.IsLinux())
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "xdg-open",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add(uri.AbsoluteUri);
            HostProcessEnvironmentSanitizer.Sanitize(startInfo);
            startInfo.Environment.Remove("RETROMIND_GOG_CLIENT_SECRET");
            return startInfo;
        }

        return new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true
        };
    }
}
