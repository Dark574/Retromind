using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    private static readonly TimeSpan DiscoveryInterval = TimeSpan.FromSeconds(2);
    private readonly string _token = Guid.NewGuid().ToString("N");
    private byte[]? _marker;
    private bool _marked;
    private ProcessIdentity? _root;

    internal readonly record struct ProcessIdentity(int Pid, ulong StartTime, string Name);

    internal bool IsMarked => _marked;

    internal void Mark(ProcessStartInfo startInfo)
    {
        if (!OperatingSystem.IsLinux() || startInfo.UseShellExecute)
            return;

        startInfo.Environment[Variable] = _token;
        _marker = Encoding.ASCII.GetBytes($"{Variable}={_token}");
        _marked = true;
    }

    internal void AttachRoot(Process process)
    {
        if (_marked)
            _root = ReadIdentity(process.Id);
    }

    internal List<ProcessIdentity> GetOwnedProcesses(bool includeRoot = true)
    {
        if (!_marked)
            return [];

        try
        {
            var matches = new List<ProcessIdentity>();
            foreach (var directory in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(directory.AsSpan()), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                    ReadIdentity(pid) is not { } identity ||
                    _root is { } root && (identity.StartTime < root.StartTime ||
                        root.Pid == pid && (!includeRoot || root.StartTime != identity.StartTime)))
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

    internal bool OwnsProcess(int pid) =>
        _marked && ReadIdentity(pid) is { } identity && Owns(identity);

    private bool Owns(ProcessIdentity identity) =>
        (_root is { } root && root.Pid == identity.Pid && root.StartTime == identity.StartTime ||
         (_root is not { } started || identity.StartTime >= started.StartTime) && HasMarker(identity.Pid)) &&
        !IsSharedRuntime(identity) &&
        ReadIdentity(identity.Pid) is { } current && current.StartTime == identity.StartTime;

    internal async Task<TimeSpan?> WaitForSuccessorsAsync(Stopwatch sessionClock, CancellationToken ct)
    {
        if (!_marked)
            return null;

        var lastObserved = sessionClock.Elapsed;
        TimeSpan? finalDuration = null;
        var known = new List<ProcessIdentity>();
        var nextDiscovery = TimeSpan.Zero;
        do
        {
            ct.ThrowIfCancellationRequested();
            var exited = known.RemoveAll(static identity =>
                ReadIdentity(identity.Pid) is not { } current ||
                current.StartTime != identity.StartTime || IsSharedRuntime(current));
            if (exited > 0 || sessionClock.Elapsed >= nextDiscovery)
            {
                // Discover replacements immediately on an exit. While known processes are
                // alive, only periodically look beyond their individual /proc entries.
                known = GetOwnedProcesses(includeRoot: false);
                nextDiscovery = sessionClock.Elapsed + (known.Count > 0 ? DiscoveryInterval : PollInterval);
            }
            if (known.Count > 0)
                finalDuration = lastObserved = sessionClock.Elapsed;
            else if (sessionClock.Elapsed - lastObserved >= ExitObservation)
                break;
            await Task.Delay(PollInterval, ct).ConfigureAwait(false);
        }
        while (true);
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
        Span<byte> buffer = stackalloc byte[1024];
        int length;
        try
        {
            using var stream = OpenProcFile(pid, "stat");
            length = stream.Read(buffer);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var stat = buffer[..length];
        var left = stat.IndexOf((byte)'(');
        var right = stat.LastIndexOf((byte)')');
        if (left < 0 || right <= left || right + 3 >= length)
            return null;

        var fields = stat[(right + 2)..];
        if (fields[0] is (byte)'Z' or (byte)'X')
            return null;
        // The start time is field 22, after the name and the 19 preceding fields.
        for (var index = 0; index < 19; index++)
        {
            var separator = fields.IndexOf((byte)' ');
            if (separator <= 0)
                return null;
            fields = fields[(separator + 1)..];
        }
        var end = fields.IndexOf((byte)' ');
        return end > 0 && Utf8Parser.TryParse(fields[..end], out ulong tick, out var consumed) && consumed == end
            ? new ProcessIdentity(pid, tick, Encoding.UTF8.GetString(stat[(left + 1)..right])) : null;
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

    private bool HasMarker(int pid)
    {
        if (_marker is not { } marker)
            return false;
        try
        {
            using var stream = OpenProcFile(pid, "environ");
            Span<byte> buffer = stackalloc byte[4096];
            var matched = 0;
            int length;
            while ((length = stream.Read(buffer)) > 0)
            {
                foreach (var value in buffer[..length])
                {
                    if (value == 0)
                    {
                        if (matched == marker.Length)
                            return true;
                        matched = 0;
                    }
                    else if (matched >= 0)
                    {
                        matched = matched < marker.Length && marker[matched] == value ? matched + 1 : -1;
                    }
                }
            }
            return matched == marker.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static FileStream OpenProcFile(int pid, string file) =>
        new($"/proc/{pid}/{file}", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);

    [LibraryImport("libc", EntryPoint = "pidfd_open")]
    private static partial SafeFileHandle OpenPid(int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "pidfd_send_signal")]
    private static partial int SendSignal(SafeFileHandle fd, int signal, IntPtr info, uint flags);
}
