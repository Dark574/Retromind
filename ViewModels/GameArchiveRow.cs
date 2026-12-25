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

public sealed class GameArchiveRow : ViewModelBase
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
            RefreshItchVersions();
            RefreshItchUpdates();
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
    private string _version = "", _versionDetails = "", _localDetails = "";
    public string Version { get => _version; internal set => SetProperty(ref _version, value); }
    public string VersionDetails { get => _versionDetails; internal set => SetProperty(ref _versionDetails, value); }
    private string _updates = "–", _updateDetails = "";
    private bool _updateAttention;
    public string Updates { get => _updates; internal set => SetProperty(ref _updates, value); }
    public string UpdateDetails { get => _updateDetails; internal set => SetProperty(ref _updateDetails, value); }
    public string Local { get; internal init; } = "";
    public string LocalDetails { get => _localDetails; internal set => SetProperty(ref _localDetails, value); }
    public bool UpdateAttention { get => _updateAttention; private set => SetProperty(ref _updateAttention, value); }
    public bool LocalAttention { get; }
    internal bool Context => GogGroup?.IsContext == true;

    internal void RefreshItchUpdates()
    {
        var variants = Packages.GroupBy(package => ItchArchiveVariant.From(package.Entry))
            .Select(group => group.First()).ToArray();
        var statuses = variants.Select(package => package.Update.Status).ToArray();
        var status = statuses.Contains(ItchArchiveUpdateStatus.UpdateAvailable) ? ItchArchiveUpdateStatus.UpdateAvailable :
            statuses.Contains(ItchArchiveUpdateStatus.MetadataError) ? ItchArchiveUpdateStatus.MetadataError :
            statuses.Contains(ItchArchiveUpdateStatus.NotComparable) ? ItchArchiveUpdateStatus.NotComparable :
            statuses.Contains(ItchArchiveUpdateStatus.Unchecked) ? ItchArchiveUpdateStatus.Unchecked : ItchArchiveUpdateStatus.Current;
        Updates = ItchArchivePackageRow.StatusText(status);
        UpdateDetails = string.Join(Environment.NewLine, variants.Select(package =>
            package.VariantName + " · " + package.UpdateStatus + " · " + package.UpdateDescription));
        UpdateAttention = status != ItchArchiveUpdateStatus.Current && status != ItchArchiveUpdateStatus.Unchecked ||
            variants.Any(package => package.Update.Failure != null);
    }

    internal void RefreshItchVersions()
    {
        Version = Summarize(Packages.Select(package => package.Version), out var versions);
        VersionDetails = versions;
        LocalDetails = string.Join(Environment.NewLine, Packages.Select(package => package.Version + " · " + package.Local));
    }

    private static string Summarize(IEnumerable<string> values, out string details)
    {
        var labels = values.Distinct(StringComparer.Ordinal).ToArray();
        details = string.Join(" / ", labels);
        return labels.Length == 1 ? labels[0] : GameArchiveStrings.Get("Multiple", "Multiple");
    }
}

public sealed class ItchArchivePackageRow : ViewModelBase
{
    internal ItchArchivePackageRow(ItchArchiveStore.Entry entry, bool historical = false)
    {
        Entry = entry;
        var receipt = entry.Receipt;
        Key = new(new(GameArchiveSource.Itch, entry.DisplayProductKey), receipt.Generation.ToString("N"));
        Platform = ItchPlatform.Label(receipt.Platform);
        Local = LocalStatusText(historical ? GameArchiveLocalState.Unavailable : entry.Local switch
        {
            ItchArchiveStore.Availability.Available => GameArchiveLocalState.Ok,
            ItchArchiveStore.Availability.Missing => GameArchiveLocalState.Incomplete,
            _ => GameArchiveLocalState.Problem
        });
        Size = GogInstallSpaceService.FormatByteSize(receipt.Length);
    }

    internal ItchArchiveStore.Entry Entry { get; private set; }
    internal bool UpdateCatalog(ItchArchiveStore.RemovalCatalog catalog)
    {
        var previous = Entry;
        Entry = Entry with { Catalog = catalog };
        var versionChanged = previous.ManualVersion != Entry.ManualVersion || previous.ProviderVersion != Entry.ProviderVersion ||
            previous.DisplayBuild != Entry.DisplayBuild;
        var detailsChanged = previous.Association != Entry.Association || previous.Observation != Entry.Observation;
        if (versionChanged) OnPropertyChanged(nameof(Version));
        if (detailsChanged) OnPropertyChanged(nameof(Details));
        return versionChanged || detailsChanged;
    }
    internal GameArchiveSetKey Key { get; }
    internal string PlatformKey => Entry.Receipt.Platform;
    public string Platform { get; }
    public string Version => GameArchiveStrings.FormatItchVersion(Entry.ManualVersion, Entry.ProviderVersion, Entry.DisplayBuild);
    public string Size { get; }
    public string Local { get; }
    public string Name => Path.GetFileName(Entry.Receipt.PackagePath);
    internal string VariantName => Platform +
        ((Entry.Observation?.Evidence.Offer ?? Entry.Association.Offer)?.Architecture(Entry.Receipt.Platform) is ("amd64" or "386") and var architecture
            ? " (" + (architecture == "amd64" ? "64-bit" : "32-bit") + ")" : "") + " · " +
        (Entry.Association.Offer?.Channel ?? Entry.Association.Offer?.DisplayName ?? Entry.Association.Offer?.Filename ?? Name);

    internal ItchArchiveUpdate Update { get; private set; } = new(ItchArchiveUpdateStatus.Unchecked, ItchArchiveUpdateReason.Unchecked);
    internal void SetUpdate(ItchArchiveUpdate update)
    {
        if (Update == update) return;
        Update = update;
        OnPropertyChanged(nameof(UpdateStatus));
        OnPropertyChanged(nameof(UpdateDescription));
        OnPropertyChanged(nameof(Details));
    }

    internal static string StatusText(ItchArchiveUpdateStatus status) => status switch
    {
        ItchArchiveUpdateStatus.Current => GogArchiveStrings.Get("Update.Current", "Current"),
        ItchArchiveUpdateStatus.UpdateAvailable => GogArchiveStrings.Get("Update.UpdateAvailable", "Update available"),
        ItchArchiveUpdateStatus.NotComparable => GogArchiveStrings.Get("Updates.FilterNotComparable", "Not comparable"),
        ItchArchiveUpdateStatus.MetadataError => GogArchiveStrings.Get("Updates.FilterFailed", "Check failed"),
        _ => GameArchiveStrings.Get("Unchecked", "Unchecked")
    };

    public string UpdateStatus => StatusText(Update.Status);
    public string UpdateDescription
    {
        get
        {
            var reason = GameArchiveStrings.Get("ItchUpdates.Reason." + Update.Reason, Update.Reason.ToString());
            var time = Update.CheckedAt is { } checkedAt ? string.Format(GameArchiveStrings.Get("ItchUpdates.CheckedAt", "Checked {0:g}"), checkedAt.ToLocalTime()) : null;
            var failure = Update.Failure is { } failed ? GameArchiveStrings.Get("ItchUpdates.Failure." + failed,
                GameArchiveStrings.Get("ItchUpdates.Failed", "The itch.io archive check could not be completed.")) : null;
            return string.Join(" · ", new[] { reason,
                Update.AlternativeUploads > 0 ? string.Format(GameArchiveStrings.Get("ItchUpdates.Alternatives",
                    "{0:N0} other uploads for this platform are listed. Choose a suitable package explicitly."),
                    Update.AlternativeUploads) : null, time, failure,
                Update.FailedAt is { } failedAt ? failedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : null,
                Update.RetryAt is { } retry ? string.Format(GameArchiveStrings.Get("ItchUpdates.RetryAfter", "Retry after {0:g}"), retry.ToLocalTime()) : null }
                .Where(text => !string.IsNullOrEmpty(text)));
        }
    }
    public string Details
    {
        get
        {
            var receipt = Entry.Receipt;
            return string.Join(Environment.NewLine, new[] { receipt.PackagePath,
                Entry.Association.GameId is { } game ? (Entry.Association.Title is { } title ? title + " · " : "") + $"Game ID {game}" +
                    (Entry.Association.UploadId is { } upload ? $" · Upload ID {upload}" : "") +
                    (Entry.Association.BuildId is { } id ? $" · Build ID {id}" : "") :
                    GameArchiveStrings.Get("ItchUnassigned", "Without provider association"),
                GameArchiveStrings.Get("OriginalVersion", "Original version") + " · " +
                    (Entry.ProviderVersion ?? GameArchiveStrings.Get("Unknown", "Unknown")),
                Entry.Observation is { } observation ? GameArchiveStrings.Get("LatestObservation", "Latest confirmed offer") + " · " +
                    (observation.Evidence.Offer.Version ?? GameArchiveStrings.Get("Unknown", "Unknown")) +
                    (observation.BuildId is { } observedBuild ? " · Build ID " + observedBuild : "") : null,
                receipt.ArchivedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                GameArchiveStrings.Get("Origin." + receipt.Origin, receipt.Origin.ToString()) +
                    (receipt.Origin == ItchArchiveOrigin.Manual && Entry.Association.GameId != null
                        ? " · " + GameArchiveStrings.Get("ItchAssigned", "Associated with itch.io") : ""),
                receipt.Evidence.Validator == null ? GameArchiveStrings.Get("NoValidator", "No strong HTTP validator recorded.")
                    : GameArchiveStrings.Get("Validator", "Strong HTTP validator recorded."),
                Update.Offer is { } current ? GameArchiveStrings.Get("ItchUpdates.Offered", "Observed offer") + " · " +
                    string.Join(" · ", new[] { current.Metadata.Filename, current.Metadata.Version,
                        current.Build is { } build ? "Build ID " + build : null,
                        current.Metadata.BuildNumber is { } number ? "Build " + number : null,
                        current.Metadata.CatalogLength is { } length ? GogInstallSpaceService.FormatByteSize(length) : null,
                        current.Metadata.UpdatedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) }
                        .Where(text => !string.IsNullOrEmpty(text))) : null,
                "SHA-256 · " + receipt.Sha256 }.Where(line => !string.IsNullOrEmpty(line)));
        }
    }
}
