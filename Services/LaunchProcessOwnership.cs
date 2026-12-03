using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Services;

// A per-start marker follows local children even if their bootstrapper has exited.
// The marker proves attribution for ordinary launches. It is not a boundary between users sharing an account.
internal sealed partial class LaunchProcessOwnership
{
    private const string Variable = "RETROMIND_LAUNCH_SESSION";
    private static readonly TimeSpan ExitObservation = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private readonly string _token = Guid.NewGuid().ToString("N");
    private bool _marked;
    private ProcessIdentity? _root;

    internal readonly record struct ProcessIdentity(int Pid, ulong StartTime, string Name);

    internal bool IsMarked => _marked;

    internal void Mark(ProcessStartInfo startInfo)
    {
        if (!OperatingSystem.IsLinux() || startInfo.UseShellExecute)
            return;

        startInfo.Environment[Variable] = _token;
        _marked = true;
    }

    internal void AttachRoot(Process process)
    {
        if (_marked)
            _root = ReadIdentity(process.Id);
    }

    internal IReadOnlyList<ProcessIdentity> GetOwnedProcesses(bool includeRoot = true)
    {
        if (!_marked)
            return [];

        try
        {
            var matches = new List<ProcessIdentity>();
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                    ReadIdentity(pid) is not { } identity ||
                    _root is { } root && root.Pid == pid && (!includeRoot || root.StartTime != identity.StartTime))
                    continue;

                if (Owns(identity))
                    matches.Add(identity);
            }
            return matches;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private bool Owns(ProcessIdentity identity) =>
        (_root is { } root && root.Pid == identity.Pid && root.StartTime == identity.StartTime ||
         ReadProcFile(identity.Pid, "environ")?.Split('\0').Contains($"{Variable}={_token}", StringComparer.Ordinal) == true) &&
        !IsSharedRuntime(identity) &&
        ReadIdentity(identity.Pid) is { } current && current.StartTime == identity.StartTime;

    internal async Task<TimeSpan?> WaitForSuccessorsAsync(Stopwatch sessionClock, CancellationToken ct)
    {
        if (!_marked)
            return null;

        var lastObserved = sessionClock.Elapsed;
        TimeSpan? finalDuration = null;
        do
        {
            ct.ThrowIfCancellationRequested();
            if (GetOwnedProcesses(includeRoot: false).Count > 0)
                finalDuration = lastObserved = sessionClock.Elapsed;
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
        while (sessionClock.Elapsed - lastObserved < ExitObservation);
        return finalDuration;
    }

    internal bool TryStop(ProcessIdentity identity)
    {
        try
        {
            using var handle = OpenPid(identity.Pid, 0);
            return !handle.IsInvalid && Owns(identity) && SendSignal(handle, 9, IntPtr.Zero, 0) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static ProcessIdentity? ReadIdentity(int pid)
    {
        var stat = ReadProcFile(pid, "stat");
        var left = stat?.IndexOf('(') ?? -1;
        var right = stat?.LastIndexOf(')') ?? -1;
        if (stat == null || left < 0 || right <= left)
            return null;
        var fields = stat[(right + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 19 && fields[0] is not ("Z" or "X") &&
               ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var tick)
            ? new ProcessIdentity(pid, tick, stat[(left + 1)..right])
            : null;
    }

    private static bool IsSharedRuntime(ProcessIdentity identity)
    {
        try
        {
            var path = new FileInfo($"/proc/{identity.Pid}/exe").LinkTarget;
            return path == null || Path.GetFileName(path).StartsWith("wineserver", StringComparison.OrdinalIgnoreCase) ||
                   identity.Name.StartsWith("wineserver", StringComparison.OrdinalIgnoreCase) ||
                   identity.Name.ToLowerInvariant() is "services.exe" or "winedevice.exe" or "explorer.exe" or
                       "rpcss.exe" or "plugplay.exe" or "svchost.exe" or "wineboot.exe" or "steam" or "steamwebhelper";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string? ReadProcFile(int pid, string file)
    {
        try { return File.ReadAllText($"/proc/{pid}/{file}"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    [LibraryImport("libc", EntryPoint = "pidfd_open")]
    private static partial SafeFileHandle OpenPid(int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "pidfd_send_signal")]
    private static partial int SendSignal(SafeFileHandle fd, int signal, IntPtr info, uint flags);
}
