namespace Retromind.Models.Stores;

public sealed record StoreGameRecord(
    string ProviderId,
    string StoreGameId,
    string Title,
    string? Platform,
    string? Version)
{
    public string? Description { get; init; }
    public System.Uri? CoverUri { get; init; }
    public System.Uri? StorePage { get; init; }
    public StoreGameAvailability Availability { get; init; }
    internal System.Collections.Generic.IReadOnlyList<StoreGameCollection> Collections { get; init; } = [];
}

internal sealed record StoreGameCollection(long Id, string Title, bool IsPrivate);

[System.Flags]
public enum StoreGameAvailability
{
    Unknown = 0,
    Owned = 1,
    UnclaimedBundle = 2,
    Free = 4,
    InCollection = 8
}
