using System;
using System.Linq;
using Retromind.Services.Downloads;
using Retromind.Models;
using System.Text.Json.Serialization;

namespace Retromind.Services.Stores.Gog;

internal sealed record GogArchiveInstallCompletion(GogArchiveTarget Target, Guid Consent, Guid Operation,
    string ProductId, string Platform, string Revision, string Generation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Supersedes = false)
{
    internal bool IsValid => Target is { IsValid: true, IsConfirmed: true } && Consent != Guid.Empty &&
        Operation != Guid.Empty && GogInstallService.IsArchiveProductId(ProductId) && Platform is "windows" or "linux" &&
        IsDigest(Revision) && IsDigest(Generation);

    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);


}

internal sealed record GogArchiveLibraryCompletion(GogArchiveInstallCompletion Archive, string ItemId,
    StoreInstallationReceipt Installation, bool IsDlc, bool Published = false)
{
    internal bool IsValid => Archive?.IsValid == true && Installation?.IsValid == true &&
        Archive.Revision == Installation.Revision && DownloadQueueStore.IsIdentifier(ItemId) &&
        (!Archive.Supersedes || IsDlc && Guid.TryParseExact(Installation.Token, "N", out var successor) && successor != Guid.Empty);

}
