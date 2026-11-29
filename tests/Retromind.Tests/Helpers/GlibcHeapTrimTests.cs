using Retromind.Helpers;

namespace Retromind.Tests.Helpers;

public sealed class GlibcHeapTrimTests
{
    [Fact]
    public void UnsupportedPlatformsDoNotLoadLibc()
    {
        Assert.Null(GlibcHeapTrim.Resolve(false, _ => throw new InvalidOperationException(),
            () => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), _ => throw new InvalidOperationException(),
            _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("libc")]
    [InlineData("gnu_get_libc_version")]
    [InlineData("malloc_trim")]
    [InlineData("bind")]
    [InlineData("different-malloc")]
    [InlineData("different-free")]
    public void UnsupportedAllocatorOrSymbolDisablesTrimAndReleasesProbedLibrary(string missing)
    {
        var freed = new List<nint>();
        var operation = GlibcHeapTrim.Resolve(true,
            name => { Assert.Equal("libc.so.6", name); return missing == "libc" ? 0 : 1; },
            () => 3,
            (handle, name) => name == missing ? 0
                : handle == 3 && missing == "different-" + name ? 4 : 2,
            freed.Add, _ => throw new InvalidOperationException("Synthetic binding failure."));
        Assert.Null(operation);
        Assert.Equal(missing == "libc" ? Array.Empty<nint>() : [(nint)1], freed);
    }

    [Fact]
    public void SupportedSymbolTrimsWithZeroPadAndZeroResultIsNormal()
    {
        var calls = 0;
        var operation = GlibcHeapTrim.Resolve(true, _ => 1, () => 2,
            (_, name) => name == "malloc_trim" ? 3 : 2,
            _ => throw new InvalidOperationException("The bound delegate must keep the library loaded."),
            symbol =>
            {
                Assert.Equal((nint)3, symbol);
                return pad =>
                {
                    Assert.Equal(0U, pad);
                    calls++;
                    return 0;
                };
            });
        Assert.NotNull(operation);
        operation();
        Assert.Equal(1, calls);
    }
}
