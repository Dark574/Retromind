using System;
using System.IO;

namespace Retromind.Services;

internal static class MetadataSaveRetry
{
    internal static readonly TimeSpan[] Delays =
        [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    internal static bool IsRetryable(Exception exception) =>
        exception is (IOException or UnauthorizedAccessException) and not (LibraryLoadException or SettingsLoadException);
}
