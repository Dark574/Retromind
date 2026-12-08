using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Services;

internal static partial class LinuxProcessSignal
{
    internal static SafeFileHandle Open(int pid) => OpenPid(pid, 0);

    internal static bool CanSignal(SafeFileHandle handle) => SendSignal(handle, 0, IntPtr.Zero, 0) == 0;

    internal static bool Kill(SafeFileHandle handle) => SendSignal(handle, 9, IntPtr.Zero, 0) == 0;

    [LibraryImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static partial SafeFileHandle OpenPid(int pid, uint flags);

    [LibraryImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static partial int SendSignal(SafeFileHandle fd, int signal, IntPtr info, uint flags);
}
