using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Retromind.Services.Stores.Gog;

internal sealed partial class GogArchiveCheckStore
{
    private sealed record CleanupObservation(DateTimeOffset At, bool Protect);
    private sealed record CleanupDocument(GogArchiveCheckBinding Binding, Dictionary<string, CleanupObservation> Replacements);

    // Disk failures protect the affected product for the lifetime of the process.
    private static readonly ConcurrentDictionary<string, byte> CleanupWriteFailures = new(StringComparer.Ordinal);

    internal static bool IsCompleteProviderOffer(GogArchiveOffer offer) =>
        !offer.Files.IsDefaultOrEmpty &&
        offer.Files.All(part => part is { Name.Length: > 0, Size: > 0, Md5.Length: 32 } && part.Md5.All(Uri.IsHexDigit));

    internal void RecordCleanupOffers(GogArchiveTarget target, GogArchiveCheckBinding binding,
        IReadOnlyList<GogArchiveOfferObservation> observations, IReadOnlyList<GogArchivePackageReceipt> receipts)
    {
        if (!target.IsConfirmed || observations.Count == 0) return;
        var byProduct = observations.ToLookup(row => row.ProductId, StringComparer.Ordinal);
        var scoped = receipts.Where(receipt => byProduct.Contains(receipt.Assignment.ProductId))
            .ToLookup(receipt => receipt.GenerationId, StringComparer.Ordinal);
        var pending = scoped.SelectMany(group => group).Where(receipt => receipt.Pending == null && !receipt.HasRemoval)
            .SelectMany(replacement => replacement.Replaces.SelectMany(edge => scoped[edge.GenerationId]
                .Where(previous => !previous.IsFullyRemoved && GogArchivePredecessor.From(previous) == edge &&
                    replacement.IsReplacementFor(previous)),
                (edge, previous) => (Previous: previous, Replacement: replacement)))
            .GroupBy(pair => pair.Previous.Assignment.ProductId);
        foreach (var product in pending)
        {
            var name = CleanupName(product.Key);
            var directory = CleanupDirectory(target);
            try
            {
                lock (_gate)
                {
                    using var lease = Lease(directory);
                    var saved = ReadCleanupDocument(directory, name, binding);
                    var updates = saved?.Replacements ?? new(StringComparer.Ordinal);
                    var changed = false;
                    foreach (var (previous, replacement) in product)
                    foreach (var row in byProduct[product.Key])
                    {
                        if (row.Platform != previous.Platform || row.Language != previous.Language ||
                            row.GroupId != null && row.GroupId != previous.GroupId ||
                            row.AttemptedAt < replacement.VerifiedUtc)
                            continue;
                        var key = CleanupKey(previous, replacement);
                        var prior = updates.GetValueOrDefault(key);
                        if (prior?.At > row.AttemptedAt)
                            continue;
                        var complete = row.SucceededAt == row.AttemptedAt &&
                            row.Offer is { } offer && IsCompleteProviderOffer(offer);
                        var matchesPrevious = complete && GogArchiveOfferBasis.MatchesOffer(previous, row);
                        var matchesReplacement = complete && GogArchiveOfferBasis.MatchesOffer(replacement, row);
                        if (matchesPrevious == matchesReplacement &&
                            (complete || row.CheckProblem is not { IsFailure: true, Endpoint: GogArchiveApiEndpoint.Checksum }))
                            continue;
                        var next = new CleanupObservation(row.AttemptedAt, !matchesReplacement);
                        if (next == prior) continue;
                        updates[key] = next;
                        changed = true;
                    }
                    if (changed)
                    {
                        Write(directory, name, new CleanupDocument(binding, updates), presentation: false);
                        CleanupWriteFailures.TryRemove(Path.Combine(directory, name), out _);
                    }
                }
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                CleanupWriteFailures.TryAdd(Path.Combine(directory, name), 0);
                Report("Write", name, ex);
            }
        }
    }

    // Unknown means a pre-existing archive may still have a decisive legacy observation.
    internal bool? CleanupOfferProtection(GogArchiveTarget target, GogArchiveCheckBinding binding,
        GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement)
    {
        if (!target.IsConfirmed) return true;
        var directory = CleanupDirectory(target);
        var name = CleanupName(previous.Assignment.ProductId);
        lock (_gate)
        {
            try
            {
                if (CleanupWriteFailures.ContainsKey(Path.Combine(directory, name)))
                    return true;
                return ReadCleanupDocument(directory, name, binding)?.Replacements
                    .GetValueOrDefault(CleanupKey(previous, replacement))?.Protect;
            }
            catch (Exception ex) when (IsCacheError(ex))
            {
                Report("Read", name, ex);
                return true;
            }
        }
    }

    private CleanupDocument? ReadCleanupDocument(string directory, string name, GogArchiveCheckBinding binding)
    {
        var document = Read<CleanupDocument>(directory, name, strict: true);
        if (document == null) return null;
        if (document.Binding == null || !binding.Continues(document.Binding) ||
            document.Replacements == null || document.Replacements.Any(pair => pair.Key.Length != 64 || pair.Value == null))
            throw new InvalidDataException("Invalid stored GOG cleanup observations.");
        return document;
    }

    private static string CleanupName(string product) => "cleanup-" + GogArchiveImportCheckpoint.Hash(product);
    private string CleanupDirectory(GogArchiveTarget target) => Path.Combine(_cleanupRoot, GogArchiveImportCheckpoint.Hash(target.Identity!));

    private static string CleanupKey(GogArchivePackageReceipt previous, GogArchivePackageReceipt replacement) =>
        GogArchiveManifestStore.CheckKey(new
        {
            Previous = GogArchivePredecessor.From(previous),
            Replacement = GogArchivePredecessor.From(replacement),
            Authority = replacement.Replacement,
            replacement.Assignment.ProductId,
            replacement.Assignment.BaseProductId,
            replacement.Platform,
            replacement.Language,
            replacement.GroupId,
            replacement.VerifiedUtc
        });
}
