using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;

namespace Retromind.Services.Stores.Gog;

public enum GogDlcUpdateState
{
    Unknown,
    UpToDate,
    UpdateAvailable
}

public sealed record GogDlcReapplyTarget(
    GogDlcInstallationState Installed,
    GogDlcCatalogItem CatalogItem);

public sealed record GogDlcReapplyPlan(
    IReadOnlyList<GogDlcReapplyTarget> Targets,
    IReadOnlyList<GogDlcInstallationState> Unavailable);

public static class GogDlcUpdateComparer
{
    public const string CatalogSignaturePrefix = "catalog-v1:";

    public static GogDlcUpdateState Evaluate(
        GogDlcInstallationState installed,
        GogDlcInstallerMetadata? remote)
    {
        if (remote == null)
            return GogDlcUpdateState.Unknown;
        if (installed.Incomplete)
            return GogDlcUpdateState.UpdateAvailable;

        var installedVersion = Normalize(installed.InstalledVersion);
        var remoteVersion = Normalize(remote.Version);
        if (installedVersion.Length > 0 && remoteVersion.Length > 0 &&
            !string.Equals(installedVersion, remoteVersion, StringComparison.OrdinalIgnoreCase))
            return GogDlcUpdateState.UpdateAvailable;

        if (installed.InstalledProviderSignature != null && remote.ProviderSignature != null)
            return SignaturesEqual(installed.InstalledProviderSignature, remote.ProviderSignature)
                ? GogDlcUpdateState.UpToDate : GogDlcUpdateState.UpdateAvailable;
        if (IsCatalogSignature(installed.InstalledInstallerSignature) && IsCatalogSignature(remote.Signature) &&
            !SignaturesEqual(installed.InstalledInstallerSignature!, remote.Signature))
            return GogDlcUpdateState.UpdateAvailable;

        return GogDlcUpdateState.Unknown;
    }

    internal static async Task<IReadOnlyList<GogDlcCatalogItem>> ResolveInstalledIdentitiesAsync(
        IReadOnlyList<GogDlcCatalogItem> catalog, IEnumerable<GogDlcInstallationState> installed,
        GogInstallPlatform platform, Func<string, GogInstallPlatform, CancellationToken, Task<GogInstallerPackage?>> resolve,
        CancellationToken ct)
    {
        var known = installed.Where(entry => entry.InstalledProviderSignature != null &&
                entry.Platform == GogInstallerArchive.GetPlatformName(platform))
            .Select(entry => entry.ProductId).ToHashSet(StringComparer.Ordinal);
        if (known.Count == 0)
            return catalog;

        var resolved = new List<GogDlcCatalogItem>(catalog.Count);
        foreach (var item in catalog)
        {
            var metadata = item.GetInstallerMetadata(platform);
            if (metadata != null && known.Contains(item.ProductId))
            {
                var package = await resolve(item.ProductId, platform, ct).ConfigureAwait(false);
                if (package != null)
                {
                    var current = metadata with
                    {
                        Version = package.Version,
                        ProviderSignature = GogInstallerFingerprint.HasProviderIdentity(package)
                            ? GogInstallerFingerprint.BuildSignature(package) : null
                    };
                    resolved.Add(item with
                    {
                        InstallerMetadata = item.InstallerMetadata!.Select(entry => entry == metadata ? current : entry).ToArray()
                    });
                    continue;
                }
            }

            resolved.Add(item);
        }

        return resolved;
    }

    public static bool HasUpdate(
        IEnumerable<GogDlcInstallationState>? installedDlcs,
        IEnumerable<GogDlcCatalogItem> catalog,
        GogInstallPlatform platform) =>
        EvaluateAvailability(installedDlcs, catalog, platform) == GogDlcUpdateState.UpdateAvailable;

    internal static GogDlcUpdateState EvaluateAvailability(
        IEnumerable<GogDlcInstallationState>? installedDlcs,
        IEnumerable<GogDlcCatalogItem> catalog,
        GogInstallPlatform platform)
    {
        if (installedDlcs == null)
            return GogDlcUpdateState.UpToDate;

        var catalogById = catalog.ToDictionary(static item => item.ProductId, StringComparer.Ordinal);
        var result = GogDlcUpdateState.UpToDate;
        var platformName = GogInstallerArchive.GetPlatformName(platform);
        foreach (var installed in installedDlcs)
        {
            if (!string.IsNullOrEmpty(installed.Platform) &&
                !string.Equals(installed.Platform, platformName, StringComparison.OrdinalIgnoreCase))
                continue;

            var remote = catalogById.GetValueOrDefault(installed.ProductId)?.GetInstallerMetadata(platform);
            var state = Evaluate(installed, remote);
            if (state == GogDlcUpdateState.UpdateAvailable)
                return state;

            // Equal legacy catalog metadata is sufficient to clear a catalog flag, without promoting it to provider identity.
            if (state == GogDlcUpdateState.Unknown &&
                !(installed.InstalledProviderSignature == null &&
                  IsCatalogSignature(installed.InstalledInstallerSignature) && remote != null &&
                  SignaturesEqual(installed.InstalledInstallerSignature!, remote.Signature)))
                result = GogDlcUpdateState.Unknown;
        }
        return result;
    }

    /// <summary>
    /// Builds the set of already installed DLCs that must be reapplied after a
    /// GOG offline installation of the main game. Unowned DLCs are never
    /// added; installed DLCs without a current installer for the selected
    /// platform are reported separately.
    /// </summary>
    public static GogDlcReapplyPlan CreateReapplyPlan(
        IEnumerable<GogDlcInstallationState>? installedDlcs,
        IEnumerable<GogDlcCatalogItem> catalog,
        GogInstallPlatform platform)
    {
        if (installedDlcs == null)
            return new GogDlcReapplyPlan([], []);

        var catalogById = catalog
            .Where(static item => !string.IsNullOrWhiteSpace(item.ProductId))
            .GroupBy(static item => item.ProductId.Trim(), StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last(), StringComparer.Ordinal);
        var targets = new List<GogDlcReapplyTarget>();
        var unavailable = new List<GogDlcInstallationState>();
        var seenProductIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var installed in installedDlcs)
        {
            var productId = installed.ProductId?.Trim();
            if (string.IsNullOrWhiteSpace(productId) || !seenProductIds.Add(productId))
                continue;

            if (catalogById.TryGetValue(productId, out var remote) &&
                remote.AvailableInstallerPlatforms.Contains(platform))
            {
                targets.Add(new GogDlcReapplyTarget(installed, remote));
            }
            else
            {
                unavailable.Add(installed);
            }
        }

        return new GogDlcReapplyPlan(targets, unavailable);
    }

    private static string Normalize(string? value) => value?.Trim() ?? string.Empty;

    private static bool IsCatalogSignature(string? signature) =>
        !string.IsNullOrWhiteSpace(signature) &&
        signature.StartsWith(CatalogSignaturePrefix, StringComparison.Ordinal);

    private static bool SignaturesEqual(string installed, string remote) =>
        string.Equals(installed.Trim(), remote.Trim(), StringComparison.OrdinalIgnoreCase);
}
