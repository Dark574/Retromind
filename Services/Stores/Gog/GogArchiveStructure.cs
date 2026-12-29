using System;
using System.IO;
using System.Linq;

namespace Retromind.Services.Stores.Gog;

// Shared structural rules for manifest assignments, archive paths and package receipts.
internal static class GogArchiveStructure
{
    internal static bool IsArchiveProductId(string? id) =>
        id is { Length: > 0 and <= 24 } && id.All(char.IsAsciiDigit);

    internal static bool IsAssignment(GogArchiveAssignment? entry) =>
        entry != null && IsArchiveProductId(entry.ProductId) &&
        (entry.ProductTitle == null || entry.ProductTitle.Length <= 512 && !string.IsNullOrWhiteSpace(entry.ProductTitle)) &&
        (entry.BaseProductId == null || IsArchiveProductId(entry.BaseProductId) &&
                                        entry.BaseProductId != entry.ProductId) &&
        IsRelativeDirectory(entry.RelativePath) && entry.BoundInstallers.All(reference =>
            reference != null && IsRelativeDirectory(reference.Directory) &&
            ContainsDirectory(entry.RelativePath, reference.Directory) && IsReceiptPart(reference.FileName));

    internal static bool IsRelativeDirectory(string? path)
    {
        if (path == ".")
            return true;
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || path.Contains('\\') || path.Any(char.IsControl))
            return false;
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
            return false;
        return path.Split('/').All(component => component.Length > 0 && component is not ("." or "..") &&
            !IsReserved(component));
    }

    internal static bool IsReserved(string component) =>
        component.StartsWith(".retromind-", StringComparison.OrdinalIgnoreCase) ||
        component.StartsWith(".incoming-", StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(component.AsSpan(".incoming-".Length), "N", out _);

    internal static bool IsReceiptPart(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && !name.Contains('/') && IsRelativeDirectory(name);

    internal static bool IsHex(string? value, int size) => value?.Length == size && value.All(Uri.IsHexDigit);

    internal static bool ContainsDirectory(string root, string source) =>
        root == "." || root == source || source.StartsWith(root + "/", StringComparison.Ordinal);

    internal static bool IsPublishedGenerationPath(GogArchivePackageReceipt receipt) => receipt.Layout switch
    {
        GogArchivePublicationLayout.Flat => receipt.SourceDirectory == receipt.Assignment.RelativePath,
        GogArchivePublicationLayout.SeparateDirectory => receipt.SourceDirectory != receipt.Assignment.RelativePath &&
            ContainsDirectory(receipt.Assignment.RelativePath, receipt.SourceDirectory),
        _ => false
    };

    internal static bool OwnsGenerationDirectory(GogArchivePackageReceipt receipt) =>
        receipt.Layout == GogArchivePublicationLayout.SeparateDirectory && IsPublishedGenerationPath(receipt);

    internal static string FromDirectory(string directory, string name) => directory == "." ? name : directory + "/" + name;

    internal static bool IsInstallerEntry(string name) =>
        Path.GetExtension(name)?.ToLowerInvariant() is ".exe" or ".sh" or ".run";

    internal static bool SameBinding(GogArchiveAssignment left, GogArchiveAssignment right) =>
        left.ProductId == right.ProductId && left.RelativePath == right.RelativePath && left.BaseProductId == right.BaseProductId;

    internal static bool IsManagedPublishedGeneration(GogArchivePackageReceipt receipt) =>
        receipt.Origin == GogArchiveReceiptOrigin.Downloaded && receipt.Pending == null &&
        receipt.SourceIdentity != null && IsPublishedGenerationPath(receipt);
}
