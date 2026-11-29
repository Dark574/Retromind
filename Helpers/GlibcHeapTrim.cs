using System;
using System.Runtime.InteropServices;

namespace Retromind.Helpers;

internal static class GlibcHeapTrim
{
    private static readonly Lazy<Action?> NativeTrim = new(() =>
        Resolve(OperatingSystem.IsLinux(), LoadLibrary, NativeLibrary.GetMainProgramHandle, FindSymbol, NativeLibrary.Free,
            symbol => Marshal.GetDelegateForFunctionPointer<Trim>(symbol)));

    internal static Action? Operation => NativeTrim.Value;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int Trim(nuint pad);

    private static nint LoadLibrary(string name) =>
        NativeLibrary.TryLoad(name, out var library) ? library : 0;

    private static nint FindSymbol(nint library, string name) =>
        NativeLibrary.TryGetExport(library, name, out var symbol) ? symbol : 0;

    internal static Action? Resolve(bool linux, Func<string, nint> load, Func<nint> mainProgram, Func<nint, string, nint> find,
        Action<nint> free, Func<nint, Trim> bind)
    {
        if (!linux)
            return null;

        nint library = 0;
        try
        {
            library = load("libc.so.6");
            if (library == 0 || find(library, "gnu_get_libc_version") == 0)
                return null;

            // libc can be present even when another allocator supplies the process-wide entry points.
            var process = mainProgram();
            var malloc = find(library, "malloc");
            var freeMemory = find(library, "free");
            if (process == 0 || malloc == 0 || freeMemory == 0 ||
                malloc != find(process, "malloc") || freeMemory != find(process, "free"))
                return null;

            var symbol = find(library, "malloc_trim");
            if (symbol == 0)
                return null;

            var trim = bind(symbol);
            // The cached delegate needs the native library for the lifetime of the process.
            library = 0;
            return () => trim(0);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (library != 0)
            {
                try { free(library); }
                catch (Exception) { /* The optional allocator path stays disabled. */ }
            }
        }
    }
}
