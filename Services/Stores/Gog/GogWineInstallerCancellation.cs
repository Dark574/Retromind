using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogWineInstallerCancellation(string installerPath, string? originalPath = null)
{
    internal const string OperationVariable = "RETROMIND_GOG_INSTALLER_RUN";
    private readonly string _operation = Guid.NewGuid().ToString("N");
    private readonly string _windowsInstallerPath = GogInstallerExecutionService.ToWineWindowsAbsolutePath(installerPath);
    private readonly string? _originalWindowsPath = originalPath == null
        ? null : GogInstallerExecutionService.ToWineWindowsAbsolutePath(originalPath);

    internal void Mark(ProcessStartInfo info) => info.Environment[OperationVariable] = _operation;

    internal void StopKnownProcesses(Process? launcher, Action<string> log)
    {
        var signaled = 0;
        var launcherId = launcher?.Id;
        try
        {
            var parents = new Dictionary<int, int>();
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) &&
                    ReadParent(directory) is { } parent)
                    parents[pid] = parent;
            }

            foreach (var pid in parents.Keys)
            {
                if (pid == Environment.ProcessId || pid == launcherId)
                    continue;
                var directory = $"/proc/{pid}";
                var descendant = launcherId is { } root && IsDescendant(pid, root, parents);
                if (!descendant && !HasInstallerArgument(directory))
                    continue;

                using var handle = OpenPid(pid, 0);
                if (handle.IsInvalid || !HasInstallerTag(directory) || IsWineInfrastructure(directory) ||
                    (!descendant && !HasInstallerArgument(directory)))
                    continue;
                if (Signal(handle, 9, IntPtr.Zero, 0) == 0)
                    signaled++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EntryPointNotFoundException)
        {
            // Process visibility and pidfd availability can vary. Use the existing direct process handle below.
        }
        finally
        {
            try
            {
                if (launcher is { HasExited: false })
                    launcher.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }

        try
        {
            log($"[Windows installer] Sent termination to {signaled} associated child process(es). " +
                "Detached processes that could not be tied to this installer may still be running. " +
                "Check for the installer window and close it if necessary.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private static bool IsDescendant(int pid, int root, Dictionary<int, int> parents)
    {
        // A live /proc snapshot can contain different generations of a reused PID.
        for (var depth = 0; depth < parents.Count && pid > 1 && parents.TryGetValue(pid, out var parent); depth++)
        {
            if (parent == root)
                return true;
            pid = parent;
        }
        return false;
    }

    private bool HasInstallerTag(string directory) =>
        ReadProcFile(directory, "environ")?.Split('\0').Contains($"{OperationVariable}={_operation}", StringComparer.Ordinal) == true;

    private bool HasInstallerArgument(string directory) =>
        ReadProcFile(directory, "cmdline")?.Split('\0').Any(argument =>
            argument == installerPath || argument == originalPath ||
            string.Equals(argument, _windowsInstallerPath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(argument, _originalWindowsPath, StringComparison.OrdinalIgnoreCase)) == true;

    private static bool IsWineInfrastructure(string directory)
    {
        var name = ReadProcFile(directory, "comm")?.Trim();
        string? executable;
        try { executable = Path.GetFileName(new FileInfo(Path.Combine(directory, "exe")).LinkTarget); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        return string.IsNullOrEmpty(name) || string.IsNullOrEmpty(executable) ||
               name.StartsWith("wineserver", StringComparison.OrdinalIgnoreCase) ||
               executable.StartsWith("wineserver", StringComparison.OrdinalIgnoreCase) ||
               name.ToLowerInvariant() is "services.exe" or "winedevice.exe" or "explorer.exe" or
                   "rpcss.exe" or "plugplay.exe" or "svchost.exe" or "wineboot.exe";
    }

    private static int? ReadParent(string directory)
    {
        var stat = ReadProcFile(directory, "stat");
        var end = stat?.LastIndexOf(')') ?? -1;
        if (stat == null || end < 0)
            return null;
        var fields = stat[(end + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 && int.TryParse(fields[1], out var parent) ? parent : null;
    }

    private static string? ReadProcFile(string directory, string name)
    {
        try { return File.ReadAllText(Path.Combine(directory, name)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [LibraryImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static partial SafeFileHandle OpenPid(int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static partial int Signal(SafeFileHandle fd, int signal, IntPtr info, uint flags);
}
