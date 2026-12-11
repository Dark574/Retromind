using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Retromind.Helpers;

internal static partial class LinuxHarfBuzz
{
    private const int RtldNow = 2;
    private const int RtldDeepBind = 8;
    private static readonly Lazy<nint> BundledLibrary = new(LoadBundledLibrary);
    private static int _registered;

    internal static void Register()
    {
        if (!OperatingSystem.IsLinux() ||
            RuntimeInformation.RuntimeIdentifier.StartsWith("linux-musl", StringComparison.Ordinal) ||
            Interlocked.Exchange(ref _registered, 1) != 0)
            return;

        NativeLibrary.SetDllImportResolver(typeof(HarfBuzzSharp.Buffer).Assembly, (name, _, _) =>
            name == "libHarfBuzzSharp" ? BundledLibrary.Value : 0);
    }

    private static nint LoadBundledLibrary()
    {
        var directories = (AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append(AppContext.BaseDirectory);
        foreach (var directory in directories)
        {
            if (!Path.IsPathFullyQualified(directory))
                continue;
            var path = Path.Combine(directory, "libHarfBuzzSharp.so");
            if (!File.Exists(path))
                continue;
            // Resolve the bundled font library's internal HarfBuzz symbols in its own scope.
            // Keep the handle local so desktop libraries continue to use their system HarfBuzz.
            var handle = Dlopen(path, RtldNow | RtldDeepBind);
            if (handle != 0)
                return handle;
        }
        return 0;
    }

    [LibraryImport("libdl.so.2", EntryPoint = "dlopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint Dlopen(string fileName, int flags);
}
