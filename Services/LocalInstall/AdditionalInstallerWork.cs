using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Helpers;
using Retromind.Services.LocalArchive;
using Retromind.Services.Stores;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Services.LocalInstall;

internal sealed class AdditionalInstallerWork(Guid operation, StoreDirectoryDeletionHelper.DirectoryIdentity directory,
    LocalInstallerSource source) : IDisposable
{
    internal LocalInstallerSource Source { get; } = source;

    internal static async Task<AdditionalInstallerWork> CopyAsync(Guid operation, LocalArchiveStore.VerifiedSource original,
        CancellationToken ct)
    {
        var path = Path.Combine(AppPaths.DataRoot, "State", "LocalInstallerWork", operation.ToString("N"));
        var plan = LocalMediaCopy.Plan(original.Source.Path, original.Root, path, LocalCopyScope.Selection,
            original.Paths.Select(file => Path.Combine(original.Root, file)).ToArray(), ct);
        original.Verify();
        var entry = await LocalMediaCopy.CopyAsync(plan, ct).ConfigureAwait(false);
        var directory = StoreDirectoryDeletionHelper.CaptureDirectory(path);
        try
        {
            original.Verify();
            var source = LocalInstallerSource.Inspect(entry) ??
                throw new IOException(Get("SourceChanged", "The selected files changed."));
            return new(operation, directory, source);
        }
        catch
        {
            StoreDirectoryDeletionHelper.DeleteDirectoryTree(directory, CancellationToken.None);
            throw;
        }
    }

    public void Dispose()
    {
        if (LaunchProcessOwnership.HasRunningSession(operation))
            return;
        try { StoreDirectoryDeletionHelper.DeleteDirectoryTree(directory, CancellationToken.None); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
