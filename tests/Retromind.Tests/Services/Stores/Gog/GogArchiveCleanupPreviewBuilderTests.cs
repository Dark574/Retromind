using Retromind.Models;
using Retromind.Services.Stores.Gog;
using static Retromind.Helpers.LinuxFileSystemHelper;
using Reason = Retromind.Services.Stores.Gog.GogArchiveCleanupReason;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveCleanupPreviewBuilderTests
{
    private const string Archive = "00112233445566778899aabbccddeeff";
    private const string Identity = "v1:" + Archive + ":0";
    private static readonly Guid Consent = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Imported = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid Operation = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly DownloadSettings Settings = new()
    {
        GogArchiveDirectory = "Archive", GogArchiveIdentity = Identity, GogCleanupArchiveId = Archive,
        GogRetention = GogInstallerRetention.RemoveSuperseded, GogCleanupConsent = Consent,
        GogCleanupExplicitConfirmation = new(Consent, "Archive", Identity, null, "medium"),
        GogImportedCleanupConsent = Imported
    };

    [Theory]
    [InlineData("alone", nameof(Reason.NoReplacement))]
    [InlineData("newer without link", nameof(Reason.UnlinkedReplacement))]
    [InlineData("unclear without link", nameof(Reason.UnclearVersionOrder))]
    [InlineData("unclear with link", nameof(Reason.InvalidRelationship))]
    [InlineData("multiple successors", nameof(Reason.InvalidRelationship))]
    [InlineData("renamed identical bytes", nameof(Reason.InvalidRelationship))]
    [InlineData("one successor", nameof(Reason.None))]
    public void OnlyOneProvenSuccessorCanReplaceAPackage(string scenario, string expected)
    {
        var old = Package(1);
        var next = Package(2, old);
        GogArchivePackageReceipt[] receipts = scenario switch
        {
            "alone" => [old],
            "newer without link" => [old, Package(2)],
            "unclear without link" => [old, Package(2) with { VersionLabel = "unknown" }],
            "unclear with link" => [old, next with { VersionLabel = "unknown" }],
            "multiple successors" => [old, next, Package(3, old)],
            "renamed identical bytes" => [old, next with
            {
                Files = [next.Files[0] with { RelativePath = "renamed.sh", Sha256 = old.Files[0].Sha256 }]
            }],
            "one successor" => [old, next],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var preview = Calculate(receipts);
        Assert.Equal(Consent, preview.Consent);
        Assert.Equal(receipts, preview.Rows.Select(row => row.Previous));
        var row = preview.Rows[0];
        Assert.Equal(expected, row.Reason.ToString());
        Assert.Same(receipts.SingleOrDefault(r => r.Replacement != null && receipts.Length == 2), row.Replacement);
        Assert.Equal(row.Replacement != null, row.CanCheck);
        Assert.Equal(scenario == "one successor", row.IsCandidate);
        Assert.Equal(row.IsCandidate ? 10 : 0, preview.PotentialBytes);
    }

    [Fact]
    public void NeededMiddleGenerationIsProtectedEvenWhenListedFirst()
    {
        var first = Package(1);
        var middle = Package(2, first);
        var last = Package(3, middle);
        var preview = Calculate([middle, last, first]);
        Assert.True(preview.Rows[2].IsCandidate);
        Assert.Same(middle, preview.Rows[2].Replacement);
        var needed = preview.Rows[0];
        Assert.Same(last, needed.Replacement);
        Assert.Equal(Reason.ReplacementInUse, needed.Reason);
        Assert.Equal(GogArchiveCleanupStatus.Protected, needed.Status);
        Assert.False(needed.IsCandidate);
        Assert.False(needed.CanCheck);
        Assert.Equal(10, preview.PotentialBytes);
    }

    [Theory]
    [InlineData("granted", nameof(Reason.None))]
    [InlineData("disabled", nameof(Reason.ImportCleanupDisabled))]
    [InlineData("revoked", nameof(Reason.AdoptedConsentRequired))]
    [InlineData("missing successor grant", nameof(Reason.AdoptedConsentRequired))]
    [InlineData("missing predecessor grant", nameof(Reason.AdoptedConsentRequired))]
    public void ImportedPackagesRequireBothGrants(string scenario, string expected)
    {
        var old = Package(1) with
        {
            Origin = GogArchiveReceiptOrigin.Adopted, Layout = GogArchivePublicationLayout.InPlace,
            ImportCleanupConsent = scenario == "missing predecessor grant" ? null : Imported
        };
        var next = Package(2, old);
        if (scenario == "missing successor grant")
            next = next with { Replacement = next.Replacement! with { ImportedConsent = null } };
        var settings = scenario switch
        {
            "disabled" => Settings with { GogImportedCleanupConsent = null },
            "revoked" => Settings with { GogImportedCleanupConsent = Operation },
            _ => Settings
        };
        var preview = Calculate([old, next], settings);
        Assert.Equal(expected, preview.Rows[0].Reason.ToString());
        Assert.Equal(scenario == "granted" ? Imported : (Guid?)null, preview.Rows[0].ImportedConsent);
        Assert.Equal(scenario == "granted", preview.Rows[0].IsCandidate);
    }

    [Theory]
    [InlineData("unknown", nameof(Reason.OriginalDecisionProtected))]
    [InlineData("empty", nameof(Reason.None))]
    [InlineData("unrelated", nameof(Reason.None))]
    [InlineData("suppressed", nameof(Reason.OriginalDecisionProtected))]
    [InlineData("rollback before suppression", nameof(Reason.ProviderRollback))]
    [InlineData("no consent before rollback", nameof(Reason.NoCurrentConsent))]
    [InlineData("retention before consent", nameof(Reason.RetentionDisabled))]
    [InlineData("archive issue before retention", nameof(Reason.ArchiveChanged))]
    public void FirstApplicableProtectionWins(string scenario, string expected)
    {
        var old = Package(1);
        var next = Package(2, old);
        var settings = scenario switch
        {
            "no consent before rollback" => Settings with { GogCleanupConsent = null },
            "retention before consent" or "archive issue before retention" => Settings with { GogRetention = GogInstallerRetention.KeepAll },
            _ => Settings
        };
        var suppressed = scenario is "empty" or "unknown" ? null : scenario == "unrelated" ? next : old;
        var preview = Calculate([old, next], settings, suppressed: suppressed, unknown: scenario == "unknown",
            rollback: scenario.Contains("rollback", StringComparison.Ordinal), conflict: scenario == "archive issue before retention");
        Assert.Equal(expected, preview.Rows[0].Reason.ToString());
        if (scenario == "unknown") Assert.Null(preview.Suppressions);
        else if (suppressed == null) Assert.Empty(preview.Suppressions!);
        else Assert.Equal(Key(suppressed), Assert.Single(preview.Suppressions!));
    }

    [Theory]
    [InlineData("same path", nameof(Reason.SharedFiles))]
    [InlineData("same object", nameof(Reason.SharedFiles))]
    [InlineData("replacement shared", nameof(Reason.SharedFiles))]
    [InlineData("ignored before shared", nameof(Reason.IgnoredFiles))]
    [InlineData("ignored replacement", nameof(Reason.IgnoredFiles))]
    public void PathsAndObjectsProtectBothSides(string scenario, string expected)
    {
        var old = Package(1);
        var next = Package(2, old);
        var other = Package(3, product: "22");
        var owner = scenario == "replacement shared" ? next : old;
        if (scenario == "same object")
            other = other with { Files = old.Files };
        else if (scenario != "ignored replacement")
            other = other with { SourceDirectory = owner.SourceDirectory };
        GogArchiveIgnoredImport? ignored = scenario switch
        {
            "ignored before shared" => new(old.SourceDirectory, ["SETUP.SH"]),
            "ignored replacement" => new(next.SourceDirectory, ["setup.sh"]),
            _ => null
        };
        var preview = Calculate([old, next, other], ignored: ignored);
        Assert.Equal(expected, preview.Rows[0].Reason.ToString());
        var path = owner.SourceDirectory + "/setup.sh";
        var identity = owner.Files[0].FileIdentity.Identity;
        var shared = scenario != "ignored replacement";
        Assert.Equal(shared, preview.References.SharedForCleanup(path, identity));
        Assert.Equal(shared, preview.References.OutsidePair(path, identity, old.GenerationId, next.GenerationId));
        Assert.Equal(scenario == "same object" ? null : shared ? 1 : 0, preview.References.OtherOwners(owner.GenerationId, path, identity));
    }

    [Theory]
    [InlineData("partial", nameof(Reason.None), true)]
    [InlineData("pending", nameof(Reason.None), true)]
    [InlineData("blocked", nameof(Reason.None), false)]
    [InlineData("uncertain before archive issue", nameof(Reason.UncertainOutcome), false)]
    [InlineData("restored uncertain", nameof(Reason.UncertainOutcome), false)]
    public void ProgressChangesActiveBytesAndEligibility(string scenario, string expected, bool candidate)
    {
        var old = Package(1);
        var extra = Part(100, "part.bin", 7);
        old = old with { Files = [old.Files[0], extra] };
        var next = Package(2, old);
        var progress = new GogArchiveCleanupProgress(Operation, next.GenerationId, Consent,
            [new(0, GogArchiveCleanupStepState.Removed)]);
        old = scenario switch
        {
            "partial" => old with { Cleanup = progress },
            "pending" => old with { Cleanup = progress with
            {
                Steps = [.. progress.Steps, new(1, GogArchiveCleanupStepState.Pending, ReviewedStamp: extra.FileIdentity)]
            }},
            "blocked" => old with { Cleanup = progress with { Block = GogArchiveCleanupBlock.Parts } },
            "uncertain before archive issue" => old with { Cleanup = progress with
            {
                Steps = [.. progress.Steps, new(1, GogArchiveCleanupStepState.Uncertain)]
            }},
            "restored uncertain" => old with
            {
                Origin = GogArchiveReceiptOrigin.Restored, SourceIdentity = null,
                RemovalHistory = new([0], next.GenerationId, UncertainParts: [1])
            },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var preview = Calculate([old, next], conflict: scenario == "uncertain before archive issue");
        var row = preview.Rows[0];
        Assert.Equal(expected, row.Reason.ToString());
        Assert.Equal(7, row.DocumentedBytes);
        Assert.Equal(candidate, row.IsCandidate);
        Assert.Equal(candidate ? 7 : 0, preview.PotentialBytes);
        Assert.Equal(Reason.ReplacementInUse, preview.Rows[1].Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothPartAndCandidateTotalsSaturate(bool overflowWithinPackage)
    {
        var old = Package(1, size: long.MaxValue - 1);
        if (overflowWithinPackage)
            old = old with { Files = [old.Files[0], Part(100, "part.bin", 7)] };
        var other = Package(3, product: "22");
        var preview = Calculate([old, Package(2, old), other, Package(4, other, "22")]);
        Assert.Equal(overflowWithinPackage ? long.MaxValue : long.MaxValue - 1, preview.Rows[0].DocumentedBytes);
        Assert.True(preview.Rows[0].IsCandidate);
        Assert.True(preview.Rows[2].IsCandidate);
        Assert.Equal(long.MaxValue, preview.PotentialBytes);
    }

    [Fact]
    public void CancellationIsObservedWhenBuildingRows()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => Calculate([Package(1)], ct: source.Token));
        Assert.Equal(source.Token, error.CancellationToken);
    }

    private static GogArchiveCleanupPreview Calculate(GogArchivePackageReceipt[] receipts, DownloadSettings? settings = null,
        GogArchiveIgnoredImport? ignored = null, GogArchivePackageReceipt? suppressed = null, bool unknown = false,
        bool rollback = false, bool conflict = false, CancellationToken ct = default)
    {
        var manifest = new GogArchiveManifest(2, Archive, [.. receipts.Select(r => r.Assignment).Distinct()],
            ignored == null ? [] : [ignored]);
        var overview = new GogArchiveOverview(new(GogArchiveManifestStatus.Ready, ArchiveId: Archive, Document: manifest),
            receipts, conflict ? [new("other", GogArchiveReceiptProblem.Conflicting)] : [],
            new Dictionary<string, GogArchiveDirectoryObservation>());
        Dictionary<GogArchiveSuppressionKey, GogArchiveSuppression>? decisions = unknown ? null : [];
        if (suppressed != null)
            decisions!.Add(Key(suppressed), new(Key(suppressed), GogArchiveSuppressionReason.Revoked));
        HashSet<string> rollbacks = rollback ? [receipts[0].GenerationId] : [];
        return GogArchiveCleanupPreviewBuilder.Build(settings ?? Settings, overview, decisions, rollbacks, ct);
    }

    private static GogArchiveSuppressionKey Key(GogArchivePackageReceipt receipt) =>
        new(receipt.Assignment.ProductId, new(receipt.SourceDirectory, receipt.Files[0].RelativePath));

    private static GogArchivePackageReceipt Package(int id, GogArchivePackageReceipt? previous = null,
        string product = "11", long size = 10)
    {
        var folder = "Games/" + product;
        return new(6, Archive, id.ToString("X64"), new(product, null, folder), folder + "/" + id,
            GogInstallPlatform.Linux, "en", "group", id + ".0", (id + 10).ToString("X64"), (id + 20).ToString("X64"),
            [Part(id, "setup.sh", size)], GogArchiveReceiptEvidence.Provider, DateTimeOffset.UnixEpoch,
            GogArchiveReceiptOrigin.Downloaded, previous == null ? null :
                new(GogArchivePredecessor.From(previous), Consent, Operation, previous.ImportCleanupConsent),
            SourceIdentity: new(1, (ulong)id + 1000, 8, 1, 0x4000), Layout: GogArchivePublicationLayout.SeparateDirectory);
    }

    private static GogArchiveReceiptPart Part(int id, string name, long size) =>
        new(name, size, (id + 30).ToString("X64"), id.ToString("X32"), size,
            new FileStamp(new(1, (ulong)id, 8, 1, 0x8000), size, 1, 0, 1, 0));
}
