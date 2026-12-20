using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using Retromind.Helpers;
using Retromind.Services.Stores.Gog;

namespace Retromind.Tests.Services.Stores.Gog;

internal static class GogHistoricalArchiveFixture
{
    // Construct the legacy on-disk layout in an isolated test archive.
    internal static GogArchivePackageReceipt UseVersionsDirectory(string root, GogArchivePackageReceipt receipt)
    {
        if (receipt.Layout == GogArchivePublicationLayout.InPlace)
            return receipt;
        Assert.True(receipt.Assignment.HasDirectoryScope);
        var name = PrefixPathHelper.SanitizePrefixFolderName(GogInstallerFingerprint.NormalizeVersion(receipt.VersionLabel));
        var platform = GogInstallerArchive.GetPlatformName(receipt.Platform);
        var relative = $"{receipt.Assignment.RelativePath}/Versions/{name} ({receipt.Assignment.ProductId}-{platform}-{receipt.PayloadRevision})";
        var destination = Directory.CreateDirectory(Path.Combine(root, relative)).FullName;
        foreach (var part in receipt.Files)
            File.Move(Path.Combine(root, receipt.SourceDirectory, part.RelativePath), Path.Combine(destination, part.RelativePath));
        using var directory = new LinuxFileSystemHelper.DirectoryHandle(destination, LinuxFileSystemHelper.ReadEntryIdentity(destination)!.Value);
        var historical = receipt with
        {
            SchemaVersion = GogArchivePackageReceipt.CurrentSchema,
            SourceDirectory = relative,
            SourceIdentity = directory.Identity,
            Layout = GogArchivePublicationLayout.SeparateDirectory,
            Files = receipt.Files.Select(part => part with
                { RecordedFileIdentity = new(directory.ObserveFile(part.RelativePath)!.Value, HasMode: true) }).ToImmutableArray()
        };
        historical = historical with { GenerationId = historical.ComputeGenerationId() };
        var assigned = Path.Combine(root, receipt.Assignment.RelativePath);
        File.Delete(Path.Combine(assigned, receipt.FileName));
        File.WriteAllText(Path.Combine(assigned, historical.FileName), JsonSerializer.Serialize(historical, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault }));
        return historical;
    }
}
