using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Retromind.Resources;
using Retromind.Services.Stores.Gog;
using Retromind.Services.Stores.Itch;
using static Retromind.ViewModels.GogArchiveInventoryViewModel;

namespace Retromind.ViewModels;

internal enum GameArchiveSource { Gog, Itch, Local }
internal enum GameArchiveLocalState { Ok, Incomplete, Problem, Unavailable, Unchecked }

internal readonly record struct GameArchiveProductKey(GameArchiveSource Source, string Id)
{
    internal string SourceName => Source switch
    {
        GameArchiveSource.Gog => "GOG",
        GameArchiveSource.Itch => "itch.io",
        _ => GameArchiveStrings.Get("Local", "Local")
    };
}

internal readonly record struct GameArchiveSetKey(GameArchiveProductKey Product, string Id);

public sealed class GameArchiveRow
{
    internal GameArchiveRow(GameArchiveProductKey key, string title, string group, string groupId,
        ImportColumnLayout columns, ArchiveTableRow? gog = null, IReadOnlyList<ItchArchivePackageRow>? packages = null,
        bool historical = false, LocalArchiveProductRow? local = null, IReadOnlyList<LocalArchivePackageRow>? localPackages = null,
        GameArchiveLocalState localState = GameArchiveLocalState.Unchecked)
    {
        Key = key;
        Title = title;
        Group = group;
        GroupId = groupId;
        Columns = columns;
        GogGroup = gog;
        Packages = packages ?? [];
        Historical = historical;
        LocalProduct = local;
        LocalPackages = localPackages ?? [];
        if (gog != null)
        {
            Platform = gog.Platform;
            PlatformDetails = gog.PlatformDetails;
            Version = gog.Version;
            VersionDetails = gog.VersionDetails;
            Updates = historical && gog.Product.Registered ? GameArchiveStrings.Get("Unchecked", "Unchecked") : gog.ShortOfferStatus;
            UpdateDetails = historical ? Updates : gog.StatusDetails;
            UpdateAttention = !historical && gog.OfferAttention;
            Local = gog.LocalStatus;
            LocalDetails = gog.LocalStatus;
            LocalAttention = gog.LocalAttention;
        }
        else if (Packages.Count > 0)
        {
            Platform = Summarize(Packages.Select(package => package.Platform), out var platforms);
            PlatformDetails = platforms;
            Version = Summarize(Packages.Select(package => package.Version), out var versions);
            VersionDetails = versions;
            Updates = UpdateDetails = GameArchiveStrings.Get("Unchecked", "Unchecked");
            LocalDetails = string.Join(Environment.NewLine, Packages.Select(package => package.Version + " · " + package.Local));
            Local = LocalStatusText(localState);
            LocalAttention = localState is GameArchiveLocalState.Problem or GameArchiveLocalState.Incomplete or GameArchiveLocalState.Unavailable;
        }
        else if (LocalPackages.Count > 0)
        {
            Platform = Summarize(LocalPackages.Select(package => package.Platform), out var platforms);
            PlatformDetails = platforms;
            Version = Summarize(LocalPackages.Select(package => package.Version), out var versions);
            VersionDetails = versions;
            Local = LocalStatusText(localState);
            LocalAttention = localState is GameArchiveLocalState.Problem or GameArchiveLocalState.Incomplete or GameArchiveLocalState.Unavailable;
            LocalDetails = string.Join(Environment.NewLine, LocalPackages.Select(package =>
                package.Name + " · " + package.Version + " · " + package.Integrity));
        }
        if (historical)
            LocalDetails = Local;
    }

    internal GameArchiveProductKey Key { get; }
    internal string Group { get; }
    internal string GroupId { get; }
    internal bool Historical { get; }
    internal LocalArchiveProductRow? LocalProduct { get; }
    internal IReadOnlyList<LocalArchivePackageRow> LocalPackages { get; }
    internal IReadOnlyList<ItchArchivePackageRow> Packages { get; }
    internal ArchiveTableRow? Gog => Historical ? null : GogGroup;
    public ArchiveTableRow? GogGroup { get; }
    public ImportColumnLayout Columns { get; }
    public string Source => Key.SourceName;
    public string Title { get; }
    public string DisplayTitle
    {
        get
        {
            if (LocalProduct is not { } product || product.Packages.Any(package => package.IsMainGame))
                return Title;
            if (product.Packages.Count != 1)
                return LocalArchiveStrings.Get("AdditionalPackages") + " · " + Title;
            var package = product.Packages[0];
            return package.Type + " · " + (package.Name == Title ? Title : Title + " · " + package.Name);
        }
    }
    public string Platform { get; internal init; } = "";
    public string PlatformDetails { get; internal init; } = "";
    public string Version { get; internal init; } = "";
    public string VersionDetails { get; internal init; } = "";
    public string Updates { get; internal init; } = "–";
    public string UpdateDetails { get; internal init; } = "";
    public string Local { get; internal init; } = "";
    public string LocalDetails { get; internal init; } = "";
    public bool UpdateAttention { get; }
    public bool LocalAttention { get; }
    internal bool Context => GogGroup?.IsContext == true;

    private static string Summarize(IEnumerable<string> values, out string details)
    {
        var labels = values.Distinct(StringComparer.Ordinal).ToArray();
        details = string.Join(" / ", labels);
        return labels.Length == 1 ? labels[0] : GameArchiveStrings.Get("Multiple", "Multiple");
    }
}

public sealed class ItchArchivePackageRow
{
    internal ItchArchivePackageRow(ItchArchiveStore.Entry entry, bool historical = false)
    {
        Entry = entry;
        var receipt = entry.Receipt;
        Key = new(new(GameArchiveSource.Itch, entry.DisplayProductKey), receipt.Generation.ToString("N"));
        Platform = receipt.Platform == "linux" ? "Linux" : "Windows";
        Version = receipt.DisplayVersion ?? (receipt.BuildId is { } build
            ? string.Format(CultureInfo.CurrentCulture, GameArchiveStrings.Get("Build", "Build {0}"), build)
            : GameArchiveStrings.Get("Unknown", "Unknown"));
        Local = LocalStatusText(historical ? GameArchiveLocalState.Unavailable : entry.Local switch
        {
            ItchArchiveStore.Availability.Available => GameArchiveLocalState.Ok,
            ItchArchiveStore.Availability.Missing => GameArchiveLocalState.Incomplete,
            _ => GameArchiveLocalState.Problem
        });
        Size = GogInstallSpaceService.FormatByteSize(receipt.Length);
    }

    internal ItchArchiveStore.Entry Entry { get; }
    internal GameArchiveSetKey Key { get; }
    public string Platform { get; }
    public string Version { get; }
    public string Size { get; }
    public string Local { get; }
    public string Name => Path.GetFileName(Entry.Receipt.PackagePath);
    public string Details
    {
        get
        {
            var receipt = Entry.Receipt;
            return string.Join(Environment.NewLine, receipt.PackagePath,
                Entry.Association.GameId is { } game ? (Entry.Association.Title is { } title ? title + " · " : "") + $"Game ID {game}" +
                    (Entry.Association.UploadId is { } upload ? $" · Upload ID {upload}" : "") +
                    (Entry.Association.BuildId is { } id ? $" · Build ID {id}" : "") :
                    GameArchiveStrings.Get("ItchUnassigned", "Without provider association"),
                receipt.ArchivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                GameArchiveStrings.Get("Origin." + receipt.Origin, receipt.Origin.ToString()) +
                    (receipt.Origin == ItchArchiveOrigin.Manual && Entry.Association.GameId != null
                        ? " · " + GameArchiveStrings.Get("ItchAssigned", "Associated with itch.io") : ""),
                receipt.Evidence.Validator == null ? GameArchiveStrings.Get("NoValidator", "No strong HTTP validator recorded.")
                    : GameArchiveStrings.Get("Validator", "Strong HTTP validator recorded."),
                "SHA-256 · " + receipt.Sha256);
        }
    }
}
