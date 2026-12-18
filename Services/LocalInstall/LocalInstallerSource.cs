using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;
using static Retromind.Helpers.LinuxFileSystemHelper;

namespace Retromind.Services.LocalInstall;

internal enum LocalInstallPlatform { Linux, Windows }

internal abstract class LocalInstallerLease : IDisposable
{
    internal abstract string Root { get; }
    internal virtual string? ArchiveRoot => Root;
    internal abstract void Verify();
    public abstract void Dispose();
}

internal sealed record LocalInstallerSource(string Path, StoreDirectoryDeletionHelper.DirectoryIdentity Directory,
    FileStamp Stamp, LocalInstallPlatform Platform, bool RecommendInstall, string? Interpreter, string? InterpreterOption,
    bool NeedsShell = false, Func<CancellationToken, Task<LocalInstallerLease>>? AcquireLease = null)
{
    internal static LocalInstallerSource? Inspect(string path)
    {
        if (!OperatingSystem.IsLinux() || !System.IO.Path.IsPathFullyQualified(path))
            return null;

        var extension = System.IO.Path.GetExtension(path);
        if (extension.Length != 0 && !new[] { ".exe", ".sh", ".run" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
            return null;
        try
        {
            var directory = StoreDirectoryDeletionHelper.CaptureDirectory(System.IO.Path.GetDirectoryName(path)!);
            var file = StoreDirectoryDeletionHelper.ReadRegularChild(directory, path, singleLink: true);
            if (file == null)
                return null;

            var relative = System.IO.Path.GetFileName(path);
            var target = new ItchLaunchTarget(relative, "", []);
            var windows = ItchLaunchTarget.InspectFile(target, directory, "windows", out _, out _, requireExeExtension: false)
                == ItchExecutableKind.Windows;
            var platform = windows ? LocalInstallPlatform.Windows : LocalInstallPlatform.Linux;
            var kind = windows ? ItchExecutableKind.Windows : ItchLaunchTarget.InspectFile(target, directory, "linux", out _, out _);
            var maybeShell = kind == ItchExecutableKind.Unknown && extension.Equals(".sh", StringComparison.OrdinalIgnoreCase);
            if (kind == ItchExecutableKind.Unknown && !maybeShell)
                return null;

            using var handle = new DirectoryHandle(directory.Path, directory.Entry);
            if (handle.ObserveFile(relative) is not { } stamp || stamp.Identity != file)
                return null;

            using var stream = handle.OpenRegularFile(relative, FileMode.Open, FileAccess.Read, stamp.Identity, out _);
            var bytes = new byte[(int)Math.Min(stream.Length, 64 * 1024)];
            stream.ReadExactly(bytes);
            if (handle.ObserveFile(relative) != stamp)
                return null;

            var header = bytes.AsSpan();
            if (maybeShell && (header.Length == 0 || header.Contains((byte)0)))
                return null;
            var known = windows
                ? header.IndexOf("Inno Setup Setup Data"u8) >= 0 || header.IndexOf("NullsoftInst"u8) >= 0
                  || HasAdjacentParts(directory.Path, relative)
                : header.IndexOf("Makeself"u8) >= 0 || header.IndexOf("MojoSetup"u8) >= 0;
            string[] interpreter = maybeShell ? ["/bin/sh"] : [];
            if (kind == ItchExecutableKind.Script)
            {
                var end = header.IndexOf((byte)'\n');
                if (end is > 2 and <= 255)
                    interpreter = System.Text.Encoding.UTF8.GetString(header[2..end])
                        .Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            }

            return new(path, directory, stamp, platform, known, interpreter.FirstOrDefault(), interpreter.ElementAtOrDefault(1), maybeShell);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool HasAdjacentParts(string directory, string entry)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(entry);
        return new[] { name + "-1.bin", name + "-01.bin" }.Any(part => File.Exists(System.IO.Path.Combine(directory, part)));
    }

    internal void Verify()
    {
        Directory.Verify();
        using var handle = new DirectoryHandle(Directory.Path, Directory.Entry);
        if (handle.ObserveFile(System.IO.Path.GetFileName(Path)) != Stamp)
            throw new IOException(LocalInstallText.Get("SourceChanged", "The selected installer has changed."));
    }
}
