using Retromind.Services.ArchiveRemoval;
using Retromind.Services.Stores.Gog;
using static Retromind.Helpers.LinuxFileSystemHelper;
using static Retromind.Services.Stores.Gog.GogArchivePublicationLayout;
using static Retromind.Services.Stores.Gog.GogArchiveReceiptEvidence;
using static Retromind.Services.Stores.Gog.GogArchiveReceiptOrigin;

namespace Retromind.Tests.Services.Stores.Gog;

public sealed class GogArchiveReceiptValidatorTests
{
    private const string Archive = "00112233445566778899aabbccddeeff";
    private const string Folder = "Games/11";
    private static readonly EntryIdentity Source = new(1, 2, 8, 1, 0x4000);
    private static readonly EntryIdentity Staging = Source with { Inode = 3 };
    private static readonly Guid Operation = Guid.Parse("12345678-1111-2222-3333-444444444444");
    private static readonly Guid Consent = Guid.Parse("12345678-5555-6666-7777-888888888888");
    private static readonly string OtherGeneration = new('A', 64);

    [Theory]
    [InlineData("provider in place", true)]
    [InlineData("provider flat", true)]
    [InlineData("provider separate", true)]
    [InlineData("local flat", true)]
    [InlineData("local separate", true)]
    [InlineData("historical in place", true)]
    [InlineData("provider without language", false)]
    [InlineData("provider without digest", false)]
    [InlineData("local with provider size", false)]
    [InlineData("local with provider digest", false)]
    [InlineData("historical with version", false)]
    [InlineData("historical with language", false)]
    [InlineData("historical with group", false)]
    [InlineData("historical with provider digest", false)]
    [InlineData("local payload revision", false)]
    [InlineData("provider payload revision", false)]
    [InlineData("provider package revision", false)]
    public void EvidenceAndRevisions(string scenario, bool expected)
    {
        var provider = Create(Provider, InPlace);
        var local = Create(LocalDownload, Flat);
        var historical = Create(Historical, InPlace);
        var receipt = scenario switch
        {
            "provider in place" => provider,
            "provider flat" => Create(Provider, Flat),
            "provider separate" => Create(Provider, SeparateDirectory),
            "local flat" => local,
            "local separate" => Create(LocalDownload, SeparateDirectory),
            "historical in place" => historical,
            "provider without language" => Recalculate(provider with { Language = " " }),
            "provider without digest" => WithFirst(provider, provider.Files[0] with { ProviderMd5 = null }),
            "local with provider size" => WithFirst(local, local.Files[0] with { ProviderSize = 10 }),
            "local with provider digest" => WithFirst(local, local.Files[0] with { ProviderMd5 = new('A', 32) }),
            "historical with version" => historical with { VersionLabel = "1" },
            "historical with language" => Recalculate(historical with { Language = "de" }),
            "historical with group" => historical with { GroupId = "group" },
            "historical with provider digest" => WithFirst(historical, historical.Files[0] with { ProviderMd5 = new('A', 32) }),
            "local payload revision" => local with { PayloadRevision = new('B', 64) },
            "provider payload revision" => provider with { PayloadRevision = new('B', 64) },
            "provider package revision" => Recalculate(provider, packageRevision: new('B', 64)),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Equal(expected, GogArchiveReceiptValidator.Validate(receipt, Archive, Folder, receipt.FileName));
    }

    [Theory]
    [InlineData("foreign archive")]
    [InlineData("different folder")]
    [InlineData("different filename")]
    [InlineData("schema")]
    [InlineData("assignment")]
    [InlineData("installer outside assignment")]
    [InlineData("reserved directory")]
    [InlineData("sibling directory")]
    [InlineData("nested filename")]
    [InlineData("duplicate part")]
    [InlineData("zero size")]
    [InlineData("stamp size")]
    [InlineData("generation")]
    public void RejectsMismatchedBindingsAndParts(string scenario)
    {
        var valid = Create(Provider, SeparateDirectory);
        var first = valid.Files[0];
        var receipt = scenario switch
        {
            "foreign archive" or "different folder" or "different filename" => valid,
            "schema" => valid with { SchemaVersion = 5 },
            "assignment" => valid with { Assignment = valid.Assignment with { BaseProductId = "11" } },
            "installer outside assignment" => valid with
            {
                Assignment = valid.Assignment with { InstallerSets = [new("Games/12", first.RelativePath)] }
            },
            "reserved directory" => Recalculate(valid with { SourceDirectory = Folder + "/.retromind-work" }),
            "sibling directory" => Recalculate(valid with { SourceDirectory = Folder + "0" }),
            "nested filename" => WithFirst(valid, first with { RelativePath = "child/setup.sh" }),
            "duplicate part" => WithFirst(valid, first with { RelativePath = valid.Files[1].RelativePath }),
            "zero size" => WithFirst(valid, first with
            {
                Size = 0, ProviderSize = 0, FileIdentity = first.FileIdentity with { Size = 0 }
            }),
            "stamp size" => WithFirst(valid, first with { FileIdentity = first.FileIdentity with { Size = 11 } }),
            "generation" => valid with { GenerationId = OtherGeneration },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        var archive = scenario == "foreign archive" ? "other" : Archive;
        var folder = scenario == "different folder" ? "." : Folder;
        var name = scenario == "different filename" ? GogArchivePackageReceipt.Prefix + OtherGeneration + ".json" : receipt.FileName;
        Assert.False(GogArchiveReceiptValidator.Validate(receipt, archive, folder, name));
    }

    [Theory]
    [InlineData("pending flat", true)]
    [InlineData("pending separate", true)]
    [InlineData("pending local", true)]
    [InlineData("repair adopted", true)]
    [InlineData("repair separate", true)]
    [InlineData("previous only", true)]
    [InlineData("previous with operation", true)]
    [InlineData("previous is current", false)]
    [InlineData("missing consent", false)]
    [InlineData("different operation", false)]
    [InlineData("separate wrong identity", false)]
    [InlineData("flat in subdirectory", false)]
    [InlineData("download in place", false)]
    [InlineData("local without payload", false)]
    [InlineData("provider with local payload", false)]
    [InlineData("repair with cleanup", false)]
    public void PublicationAndReplacement(string scenario, bool expected)
    {
        var flat = Create(Provider, Flat);
        var separate = Create(Provider, SeparateDirectory);
        var local = Create(LocalDownload, Flat);
        var pending = new GogArchivePendingPublication(".incoming-" + Operation.ToString("N"), Staging);
        var repair = pending with { Repair = true };
        var previous = new GogArchivePredecessor(OtherGeneration, new('C', 64), new('D', 64));
        var replacement = new GogArchiveReplacement(previous, Consent, Operation);
        var receipt = scenario switch
        {
            "pending flat" => flat with { Pending = pending },
            "pending separate" => separate with { Pending = pending, SourceIdentity = Staging },
            "pending local" => local with { Pending = pending with { LocalPayload = local.Files[0].FileIdentity } },
            "repair adopted" => Create(Provider, InPlace) with { Pending = repair },
            "repair separate" => separate with { Pending = repair },
            "previous only" => flat with { Replacement = new(previous) },
            "previous with operation" => flat with { Pending = pending, Replacement = replacement },
            "previous is current" => flat with { Replacement = new(GogArchivePredecessor.From(flat)) },
            "missing consent" => flat with { Replacement = replacement with { Consent = null } },
            "different operation" => flat with { Pending = pending, Replacement = replacement with { Operation = Consent } },
            "separate wrong identity" => separate with { Pending = pending },
            "flat in subdirectory" => separate with { Layout = Flat },
            "download in place" => flat with { Layout = InPlace },
            "local without payload" => local with { Pending = pending },
            "provider with local payload" => flat with { Pending = pending with { LocalPayload = flat.Files[0].FileIdentity } },
            "repair with cleanup" => separate with { Pending = repair, Cleanup = new(Operation, OtherGeneration, Consent, []) },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Equal(expected, GogArchiveReceiptValidator.Validate(receipt, Archive, Folder, receipt.FileName));
    }

    [Theory]
    [InlineData("workspace", true)]
    [InlineData("unknown mode", true)]
    [InlineData("explicit zero", false)]
    [InlineData("wrong workspace part", false)]
    [InlineData("missing observation", false)]
    [InlineData("duplicate step", false)]
    [InlineData("two pending steps", false)]
    [InlineData("adopted without consent", false)]
    [InlineData("adopted with consent", true)]
    public void CleanupProgress(string scenario, bool expected)
    {
        var valid = Create(Provider, Flat);
        var first = valid.Files[0];
        var reviewed = first.FileIdentity;
        var pending = new GogArchiveCleanupStep(0, GogArchiveCleanupStepState.Pending, ReviewedStamp: reviewed);
        var part = new RemovalPart(first.RelativePath, reviewed);
        var progress = new RemovalProgress(Operation, Staging, [part]);
        var cleanup = new GogArchiveCleanupProgress(Operation, OtherGeneration, Consent, [pending]);
        var changedMode = cleanup with { Steps = [pending with { ReviewedStamp = reviewed with { Mode = UnixFileMode.UserRead } }] };
        var receipt = scenario switch
        {
            "workspace" => valid with { Cleanup = cleanup with { Workspace = new(Source, null, progress) } },
            "unknown mode" => WithFirst(valid, first with { RecordedFileIdentity = new(reviewed, HasMode: false) })
                with { Cleanup = changedMode },
            "explicit zero" => valid with { Cleanup = changedMode },
            "wrong workspace part" => valid with
            {
                Cleanup = cleanup with { Workspace = new(Source, null, progress with { Parts = [part with { Name = "other" }] }) }
            },
            "missing observation" => valid with { Cleanup = cleanup with { Steps = [pending with { ReviewedStamp = null }] } },
            "duplicate step" => valid with
            {
                Cleanup = cleanup with { Steps = [pending, new(0, GogArchiveCleanupStepState.Removed)] }
            },
            "two pending steps" => valid with
            {
                Cleanup = cleanup with { Steps = [pending, pending with { Index = 1, ReviewedStamp = valid.Files[1].FileIdentity }] }
            },
            "adopted without consent" => Create(Provider, InPlace) with { Cleanup = cleanup },
            "adopted with consent" => Create(Provider, InPlace) with { Cleanup = cleanup with { ImportedConsent = Consent } },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Equal(expected, GogArchiveReceiptValidator.Validate(receipt, Archive, Folder, receipt.FileName));
    }

    [Theory]
    [InlineData("confirmed", true)]
    [InlineData("uncertain", true)]
    [InlineData("mixed", true)]
    [InlineData("managed complete", true)]
    [InlineData("managed incomplete", false)]
    [InlineData("managed flat", false)]
    [InlineData("overlapping results", false)]
    [InlineData("outside files", false)]
    [InlineData("source still bound", false)]
    [InlineData("history with cleanup", false)]
    public void RestoredRemovalHistory(string scenario, bool expected)
    {
        var history = new GogArchiveRemovalHistory([0], OtherGeneration);
        var restored = Create(Provider, SeparateDirectory) with { Origin = Restored, SourceIdentity = null, RemovalHistory = history };
        var complete = history with { ManagedGeneration = true, RemovedParts = [0, 1] };
        var receipt = scenario switch
        {
            "confirmed" => restored,
            "uncertain" => restored with { RemovalHistory = history with { RemovedParts = [], UncertainParts = [0] } },
            "mixed" => restored with { RemovalHistory = history with { UncertainParts = [1] } },
            "managed complete" => restored with { RemovalHistory = complete },
            "managed incomplete" => restored with { RemovalHistory = history with { ManagedGeneration = true } },
            "managed flat" => Create(Provider, Flat) with { Origin = Restored, SourceIdentity = null, RemovalHistory = complete },
            "overlapping results" => restored with { RemovalHistory = history with { UncertainParts = [0] } },
            "outside files" => restored with { RemovalHistory = history with { UncertainParts = [2] } },
            "source still bound" => restored with { SourceIdentity = Source },
            "history with cleanup" => restored with { Cleanup = new(Operation, OtherGeneration, Consent, []) },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.Equal(expected, GogArchiveReceiptValidator.Validate(receipt, Archive, Folder, receipt.FileName));
    }

    private static GogArchivePackageReceipt Create(GogArchiveReceiptEvidence evidence, GogArchivePublicationLayout layout)
    {
        var historical = evidence == Historical;
        var directory = layout == SeparateDirectory ? Folder + "/Versions/1" : Folder;
        return Recalculate(new(6, Archive, "", new("11", "Game", Folder), directory, GogInstallPlatform.Linux,
            historical ? null : "de", historical ? null : "group", historical ? null : "1",
            new('E', 64), new('F', 64), [Part("setup.sh", 4, '1'), Part("data.bin", 5, '2')], evidence,
            DateTimeOffset.UnixEpoch, layout == InPlace ? Adopted : Downloaded, SourceIdentity: Source, Layout: layout));

        GogArchiveReceiptPart Part(string name, ulong inode, char digest) => new(name, 10, new(digest, 64),
            evidence == Provider ? new(digest, 32) : null, evidence == Provider ? 10 : null,
            new FileStamp(new(1, inode, 8, 1, 0x8000), 10, 100, 0, 100, 0));
    }

    private static GogArchivePackageReceipt WithFirst(GogArchivePackageReceipt receipt, GogArchiveReceiptPart part) =>
        Recalculate(receipt with { Files = receipt.Files.SetItem(0, part) });

    // Keep dependent identities consistent when a case changes a single input.
    private static GogArchivePackageReceipt Recalculate(GogArchivePackageReceipt receipt, string? packageRevision = null)
    {
        if (receipt.Evidence == Provider)
            packageRevision ??= GogArchivePackageReceipt.CurrentRevision(receipt.Assignment.ProductId,
                new(receipt.Platform, receipt.Language!, receipt.GroupId, receipt.VersionLabel!,
                    receipt.Files.Select(file => new GogArchiveFileMetadata(null, file.RelativePath, file.ProviderSize, file.ProviderMd5)).ToArray()));
        packageRevision ??= receipt.PackageRevision;
        var payload = new GogInstallerPayload(1, packageRevision,
            receipt.Files.Select(file => new GogInstallerPayload.FileDigest(file.RelativePath, file.Size, file.Sha256)).ToArray());
        return receipt with
        {
            GenerationId = receipt.ComputeGenerationId(), PackageRevision = packageRevision,
            PayloadRevision = receipt.Evidence == Historical ? receipt.PayloadRevision : payload.Revision
        };
    }
}
