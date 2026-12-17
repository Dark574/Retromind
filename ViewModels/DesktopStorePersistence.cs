using System;
using System.Collections.Generic;
using System.Linq;
using Retromind.Models;
using Retromind.Services.Downloads;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Gog;
using Retromind.Helpers;

namespace Retromind.ViewModels;

// Lives with the desktop library, including while a DLC manager window is closed.
internal sealed class DesktopStorePersistence
{
    private readonly Dictionary<(MediaItem Item, string Product), DlcSave> _dlcs = new();
    private readonly Dictionary<MediaItem, BaseSave> _baseGames = new();
    private IReadOnlyDictionary<string, InstalledGameVersion> _publishedInstallations =
        new Dictionary<string, InstalledGameVersion>(StringComparer.Ordinal);
    internal event Action<MediaItem>? DlcSaveChanged;

    internal bool IsDlcSavePending(MediaItem item) => _dlcs.Keys.Any(key => ReferenceEquals(key.Item, item));

    internal void TrackDlc(MediaItem item, GogDlcInstallationState state, int version,
        StoreDirectoryDeletionHelper.DirectoryIdentity target, Action? release)
    {
        _dlcs[(item, state.ProductId)] = new DlcSave(version, DlcProof.Capture(item, state), target, release);
        DlcSaveChanged?.Invoke(item);
    }

    internal void TrackBase(MediaItem item, InstalledGameVersion proof, int version, Action release) =>
        _baseGames[item] = new BaseSave(version, proof, release);

    internal bool IsPublished(InstalledGameVersion? proof) =>
        proof != null && _publishedInstallations.TryGetValue(proof.ItemId, out var saved) && saved == proof;

    internal void Confirm(int version, IEnumerable<MediaItem> published, Func<MediaItem, MediaNode?> findParent,
        IReadOnlyDictionary<string, InstalledGameVersion>? installations = null)
    {
        if (installations != null)
            _publishedInstallations = installations;
        if (_dlcs.Count == 0 && _baseGames.Count == 0)
            return;

        var byId = published.ToLookup(item => item.Id, StringComparer.Ordinal);
        foreach (var (item, pending) in _baseGames.ToArray())
        {
            if (version < pending.Version)
                continue;
            var live = findParent(item) != null && pending.Proof == StoreInstallationReceipt.Read(item);
            if (live && !byId[item.Id].Any(saved => StoreInstallationReceipt.Read(saved) == pending.Proof))
                continue;
            _baseGames.Remove(item);
            if (live && byId[item.Id].Count() == 1)
                pending.Release();
        }

        foreach (var (key, pending) in _dlcs.ToArray())
        {
            if (version < pending.Version)
                continue;
            var (item, product) = key;
            var live = findParent(item) != null && pending.Proof.Matches(item, product);
            var saved = byId[item.Id];
            if (live && (saved.Count() != 1 || !pending.Proof.Matches(saved.Single(), product)))
                continue;

            _dlcs.Remove(key);
            DlcSaveChanged?.Invoke(item);
            if (!live || pending.Release == null)
                continue;
            try
            {
                pending.Target.Verify();
                pending.Release();
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                // A different installation may now own this path. Keep the staged files.
            }
        }
    }

    private sealed record BaseSave(int Version, InstalledGameVersion Proof, Action Release);
    private sealed record DlcSave(int Version, DlcProof Proof,
        StoreDirectoryDeletionHelper.DirectoryIdentity Target, Action? Release);

    private sealed record DlcProof(string? BaseProduct, string? BasePlatform, string? BasePath,
        string? BaseReceipt, string Platform, bool Incomplete, string? Version, string? Signature, string? ProviderSignature,
        string? InstallationReceipt, string? LocalRevision)
    {
        internal static DlcProof Capture(MediaItem item, GogDlcInstallationState dlc) => new(
            GogMediaItemStateHelper.TryGetGameId(item),
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPlatform),
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallPath),
            item.CustomFields.GetValueOrDefault(CustomFieldKeyHelper.StoreInstallationReceipt),
            dlc.Platform, dlc.Incomplete, dlc.InstalledVersion, dlc.InstalledInstallerSignature, dlc.InstalledProviderSignature,
            dlc.InstallationReceipt, dlc.InstalledLocalRevision);

        internal bool Matches(MediaItem item, string product)
        {
            var states = item.GogDlcInstallations?.Where(dlc => dlc.ProductId == product).ToArray();
            return states is { Length: 1 } && this == Capture(item, states[0]);
        }
    }
}
