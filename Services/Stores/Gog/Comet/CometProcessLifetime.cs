using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Retromind.Services.Stores.Gog.Comet;

// This handle covers only the executable started by the Comet runner. It never adopts a port owner or a game.
internal sealed class CometProcessLifetime(Process process) : IDisposable
{
    private readonly object _gate = new();
    private SafeFileHandle? _pidFd;
    private bool _disposed;
    private bool _stopRequested;
    private string? _signalFailure;

    internal Task Exit { get; private set; } = Task.CompletedTask;

    internal string? SignalFailure
    {
        get { lock (_gate) return _signalFailure; }
    }

    internal void Start()
    {
        lock (_gate)
        {
            try
            {
                using var owner = LinuxProcessSignal.Open(Environment.ProcessId);
                if (owner.IsInvalid || !LinuxProcessSignal.CanSignal(owner))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());

                if (!process.Start())
                    throw new CometProcessException("Comet could not be started.");
            }
            catch (Exception ex) when (ex is Win32Exception or EntryPointNotFoundException)
            {
                throw new CometProcessException("Comet could not be started with an owned Linux process handle.", ex);
            }

            Exit = process.WaitForExitAsync();
            try
            {
                _pidFd = LinuxProcessSignal.Open(process.Id);
                // .NET's child wait state checks this particular child even if it exited and the PID was reused.
                if (process.HasExited)
                {
                    _pidFd.Dispose();
                    _pidFd = null;
                    return;
                }

                if (_pidFd.IsInvalid || !LinuxProcessSignal.CanSignal(_pidFd))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            catch (Exception ex) when (ex is Win32Exception or EntryPointNotFoundException)
            {
                _pidFd?.Dispose();
                _pidFd = null;
                _signalFailure = ex.Message;
                // Comet requires a valid credential message before opening its listener.
                process.StandardInput.Close();
                throw new CometProcessException("Comet did not obtain an owned Linux process handle.", ex);
            }
        }
    }

    internal void RequestStop()
    {
        lock (_gate)
        {
            if (_disposed || _stopRequested || Exit.IsCompletedSuccessfully)
                return;

            _stopRequested = true;
            if (_pidFd == null)
                return;

            try
            {
                if (!LinuxProcessSignal.Kill(_pidFd))
                {
                    var errno = Marshal.GetLastPInvokeError();
                    if (!process.HasExited)
                        _signalFailure = new Win32Exception(errno).Message;
                }
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or EntryPointNotFoundException)
            {
                _signalFailure = ex.Message;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _pidFd?.Dispose();
            process.Dispose();
        }
    }
}
