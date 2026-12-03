using Retromind.Services;

namespace Retromind.Tests.TestInfrastructure;

internal static class ManagedPrefixFixture
{
    internal static void Create(string prefixPath, string libraryRoot, string? ownerId)
    {
        var prefix = WinePrefixService.ResolveManaged(prefixPath, WinePrefixRuntime.Wine, libraryRoot);
        WinePrefixService.PreparePortableProfile(prefix, libraryRoot, ownerId);
    }
}
