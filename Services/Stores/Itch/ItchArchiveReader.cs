using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal enum ItchArchiveFormat { Unknown, Zip, TarGzip, TarBzip2, TarXz, Tar, SevenZip, Rar }

internal sealed class ItchArchiveReader : IDisposable
{
    private const string Executable = "retromind-itch-archive";
    private readonly Process process;
    private readonly CancellationTokenRegistration cancellation;
    private readonly CancellationToken token;

    private ItchArchiveReader(Process process, CancellationToken token)
    {
        this.process = process;
        this.token = token;
        cancellation = token.UnsafeRegister(static state => Stop((Process)state!), process);
    }

    internal Stream Output => process.StandardOutput.BaseStream;
    private static string? ToolPath => AppImageToolResolver.ResolveBundledExecutable(Executable) ??
                                       (File.Exists(Path.Combine(AppContext.BaseDirectory, Executable))
                                           ? Path.Combine(AppContext.BaseDirectory, Executable) : null);

    private static string? SevenZipPath => AppImageToolResolver.ResolveBundledExecutable("7zz") ??
                                           EnvironmentPathHelper.TryFindExecutableInCurrentPath("7zz") ??
                                           EnvironmentPathHelper.TryFindExecutableInCurrentPath("7z");

    internal static bool IsAvailable(ItchArchiveFormat format) => OperatingSystem.IsLinux() && ToolPath != null &&
        (format != ItchArchiveFormat.Rar || SevenZipPath != null);

    internal static ItchArchiveFormat FromName(string name)
    {
        bool Ends(string suffix) => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);
        if (Ends(".zip")) return ItchArchiveFormat.Zip;
        if (Ends(".tar.gz") || Ends(".tgz")) return ItchArchiveFormat.TarGzip;
        if (Ends(".tar.bz2") || Ends(".tbz2")) return ItchArchiveFormat.TarBzip2;
        if (Ends(".tar.xz") || Ends(".txz")) return ItchArchiveFormat.TarXz;
        if (Ends(".tar")) return ItchArchiveFormat.Tar;
        if (Ends(".7z")) return ItchArchiveFormat.SevenZip;
        if (Ends(".rar")) return ItchArchiveFormat.Rar;
        return ItchArchiveFormat.Unknown;
    }

    internal static ItchArchiveFormat FromMagic(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith("PK\u0003\u0004"u8)) return ItchArchiveFormat.Zip;
        if (prefix.StartsWith(new byte[] { 0x1f, 0x8b })) return ItchArchiveFormat.TarGzip;
        if (prefix.StartsWith("BZh"u8) && prefix.Length >= 4 && prefix[3] is >= (byte)'1' and <= (byte)'9')
            return ItchArchiveFormat.TarBzip2;
        if (prefix.StartsWith(new byte[] { 0xfd, 0x37, 0x7a, 0x58, 0x5a, 0 })) return ItchArchiveFormat.TarXz;
        if (prefix.StartsWith(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c })) return ItchArchiveFormat.SevenZip;
        if (prefix.StartsWith("Rar!\u001a\u0007\0"u8) || prefix.StartsWith("Rar!\u001a\u0007\u0001\0"u8))
            return ItchArchiveFormat.Rar;
        return ItchArchiveFormat.Unknown;
    }

    internal static bool RequiresReader(ItchArchiveFormat format) =>
        format is ItchArchiveFormat.TarBzip2 or ItchArchiveFormat.TarXz or ItchArchiveFormat.SevenZip or ItchArchiveFormat.Rar;

    internal static ItchArchiveReader Open(ItchArchiveFormat format, FileStream input, CancellationToken token)
    {
        // Reopen the already verified file descriptor with an independent offset, irrespective of path replacement.
        var path = $"/proc/{Environment.ProcessId}/fd/{input.SafeFileHandle.DangerousGetHandle()}";
        return Start(format, path, token);
    }

    internal static bool TryReadTarPrefix(ItchArchiveFormat format, byte[] input, int count, Span<byte> header, CancellationToken token)
    {
        if (!IsAvailable(format))
            return false;
        using var reader = Start(format, "-", token);
        try
        {
            using (var stdin = reader.process.StandardInput.BaseStream)
                stdin.Write(input, 0, count);
        }
        catch (IOException)
        {
            token.ThrowIfCancellationRequested();
        }
        var read = reader.Output.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        token.ThrowIfCancellationRequested();
        return read == header.Length;
    }

    private static ItchArchiveReader Start(ItchArchiveFormat format, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var executable = ToolPath ?? throw new ItchException(ItchFailure.InvalidPackage);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = path == "-",
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        ChildProcessEnvironment.RemoveInheritedCredentials(start);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(format switch
        {
            ItchArchiveFormat.TarBzip2 => "bzip2",
            ItchArchiveFormat.TarXz => "xz",
            ItchArchiveFormat.SevenZip => "7z",
            ItchArchiveFormat.Rar => "rar",
            _ => throw new ItchException(ItchFailure.InvalidPackage)
        });
        start.ArgumentList.Add(path);
        if (format == ItchArchiveFormat.Rar)
            start.ArgumentList.Add(SevenZipPath ?? throw new ItchException(ItchFailure.InvalidPackage));
        // AppRun already includes the bundled libarchive and its dependencies in the VLC library path.
        try
        {
            return new ItchArchiveReader(Process.Start(start) ?? throw new ItchException(ItchFailure.InvalidPackage), token);
        }
        catch (Win32Exception)
        {
            throw new ItchException(ItchFailure.InvalidPackage);
        }
    }

    internal void Complete()
    {
        process.WaitForExit();
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
            throw new ItchException(ItchFailure.InvalidPackage);
    }

    public void Dispose()
    {
        cancellation.Dispose();
        Stop(process);
        process.WaitForExit();
        process.Dispose();
    }

    private static void Stop(Process child)
    {
        try { child.Kill(); }
        catch (InvalidOperationException) { }
        catch (Win32Exception) when (child.HasExited) { }
    }
}
