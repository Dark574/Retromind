using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Retromind.Models;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;

namespace Retromind.ViewModels;

public sealed partial class GogArchiveInventoryViewModel
{
    private StoredChecks _storedChecks = StoredChecks.Empty;

    internal sealed record StoredOffer(GogArchiveOfferObservation Observation, bool Stale, bool Historical);
    private sealed record StoredContent(GogArchiveContentObservation Observation, bool Stale, bool Historical);
    private sealed record StoredChecks(GogArchiveLocalDisplay? Local, object? AccountGeneration,
        ILookup<string, StoredOffer> Offers, IReadOnlyDictionary<(string Product, string Generation), StoredContent> Content)
    {
        internal static readonly StoredChecks Empty = new(null, null, Array.Empty<StoredOffer>().ToLookup(row => row.Observation.ProductId),
            new Dictionary<(string, string), StoredContent>());
    }

    private async Task<StoredChecks> ReadStoredChecksAsync(DownloadSettings? settings, GogArchiveOverview? overview,
        GogArchivePresence presence, CancellationToken ct)
    {
        if (_inventory.CheckStore is not { } store || settings == null || overview == null)
            return StoredChecks.Empty;
        var target = GogArchiveTarget.Capture(settings);
        var generation = _inventory.ComparisonAccountGeneration;
        var account = _inventory.ArchiveAccount(generation);
        var data = await store.ReadAsync(target, ct).ConfigureAwait(false);
        var local = await _manifestStore.ReadLocalCheckDisplayAsync(settings, overview, presence, data.Local, ct).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var basis = new GogArchiveOfferBasis(overview);
            var now = DateTimeOffset.UtcNow;
            var maxAge = TimeSpan.FromHours((int)DownloadSettings.NormalizeGogUpdateInterval(settings.GogUpdateCheckInterval));
            var current = overview.CheckBinding;
            var offers = data.Shards.SelectMany(shard => shard.Offers.Select(row =>
                {
                    var stored = row.Binding ?? shard.OfferBinding;
                    var historical = account == null || account != shard.Account || current?.Continues(stored) != true;
                    var expired = historical || now - row.AttemptedAt >= maxAge || row.AttemptedAt > now;
                    var display = expired ? row : basis.RecognizePublishedOffer(row, presence);
                    return new StoredOffer(display, expired ||
                        (display == row ? !basis.IsCurrent(row, presence, stored) : !basis.IsCurrent(display, presence)), historical);
                }))
                .DistinctBy(row => (row.Observation.ProductId, row.Observation.Platform, row.Observation.Language))
                .ToLookup(row => row.Observation.ProductId, StringComparer.Ordinal);
            var sets = presence.DocumentedSets.ToLookup(set => (set.ProductId, set.Receipt!.GenerationId));
            var content = new Dictionary<(string, string), StoredContent>();
            foreach (var shard in data.Shards)
                foreach (var row in shard.Content.Where(row => row is { ProductId: not null, Generation: not null, Parts: not null }))
                {
                    ct.ThrowIfCancellationRequested();
                    var key = (row.ProductId, row.Generation);
                    var set = sets[key].FirstOrDefault();
                    var stored = row.Binding ?? shard.ContentBinding;
                    var historical = current?.Continues(stored) != true;
                    var stale = historical || row.AttemptedAt > now ||
                        set?.Receipt is not { } receipt || row.ReceiptKey != GogArchiveManifestStore.CheckReceiptKey(receipt) ||
                        row.Parts.Length != 0 && (set.CheckedParts == null ||
                            row.Directory != current!.InPreviousMount(set.CheckedDirectory, stored!) ||
                            row.Parts.Any(part => !set.CheckedParts.TryGetValue(part.Name, out var stamp) ||
                                !current.Matches(stamp, part.Stamp, stored!)));
                    content.TryAdd(key, new(row, stale, historical));
                }
            return new StoredChecks(local, generation, offers, content);
        }, ct).ConfigureAwait(false);
    }

    private async Task ReloadStoredChecksAsync(DownloadSettings settings, GogArchiveOverview overview, CancellationToken ct)
    {
        if (_inventory.CheckStore == null)
            return;
        var account = _inventory.ComparisonAccountGeneration;
        var display = await ReadStoredChecksAsync(settings, overview, InstallerPresence, ct);
        if (!_disposed && !ct.IsCancellationRequested && ReferenceEquals(overview, _overview) &&
            ReferenceEquals(account, _inventory.ComparisonAccountGeneration) && settings == ConfirmedSelectionFor(Root))
        {
            _storedChecks = display;
            RefreshLocalArchiveCheck();
            RebuildOverview();
        }
    }

    private string StoredIntegrityText(GogArchivePackageReceipt receipt)
    {
        if (!_storedChecks.Content.TryGetValue((receipt.Assignment.ProductId, receipt.GenerationId), out var saved))
            return GogArchiveStrings.Get("Manager.IntegrityUnknown", "Contents not checked");
        var observation = saved.Observation;
        var outcome = observation.Parts.Length == 0
            ? GogArchiveStrings.Get("Integrity.Status." + observation.Status, observation.Status.ToString())
            : observation.Status == GogArchiveIntegrityStatus.Complete && observation.Parts.Length == receipt.Files.Length &&
                observation.Parts.All(part => part.Finding == GogArchiveIntegrityFinding.Match)
                ? GogArchiveStrings.Get("Integrity.Confirmed", "Integrity confirmed")
                : DescribeNonMatchingContent(observation);
        if (saved.Stale)
            outcome = saved.Historical
                ? Format("Manager.HistoricalContent", "Historical content result: {0}", outcome)
                : Format("Manager.StaleContent", "Outdated content result: {0}", outcome);
        var result = Format("Manager.CheckedAt", "{0} · checked {1:g}", outcome, observation.AttemptedAt.ToLocalTime());
        if (observation.SucceededAt is { } success && success != observation.AttemptedAt)
            result += " · " + Format("Manager.LastContentSuccess", "Last successful check {0:g}", success.ToLocalTime());
        return result;
    }

    private static string DescribeNonMatchingContent(GogArchiveContentObservation observation)
    {
        var findings = observation.Parts.Where(part => part != null && part.Finding != GogArchiveIntegrityFinding.Match)
            .Select(part => FindingLabel(part.Finding)).Distinct().ToArray();
        return findings.Length != 0 ? string.Join(" · ", findings) :
            GogArchiveStrings.Get("Integrity.Status." + observation.Status, observation.Status.ToString());
    }
}
