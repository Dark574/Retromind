using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Models;

namespace Retromind.ViewModels;

public enum ScrapeMetadataField
{
    Description,
    ReleaseDate,
    Rating,
    Developer,
    Genre,
    Platform,
    Publisher,
    Series,
    ReleaseType,
    SortTitle,
    PlayMode,
    MaxPlayers,
    Source,
    CustomField
}

public partial class ScrapeMetadataChoice : ObservableObject
{
    public ScrapeMetadataChoice(
        ScrapeMetadataField field,
        string label,
        string currentValue,
        string incomingValue,
        bool isSelected,
        string? customFieldKey = null)
    {
        Field = field;
        Label = label;
        CurrentValue = currentValue;
        IncomingValue = incomingValue;
        _isSelected = isSelected;
        CustomFieldKey = customFieldKey;
    }

    public ScrapeMetadataField Field { get; }
    public string Label { get; }
    public string CurrentValue { get; }
    public string IncomingValue { get; }
    public string? CustomFieldKey { get; }

    [ObservableProperty]
    private bool _isSelected;

    internal bool IsExplicit { get; private set; }

    partial void OnIsSelectedChanged(bool value) => IsExplicit = true;

    internal void SetSelection(bool selected, bool explicitly)
    {
        IsSelected = selected;
        IsExplicit = explicitly;
    }
}

public partial class ScrapeArtworkChoice : ObservableObject
{
    public ScrapeArtworkChoice(
        AssetType type,
        string label,
        string url,
        string statusText,
        bool isSelected,
        ScraperDocument? document = null)
    {
        Type = type;
        Label = label;
        Url = url;
        StatusText = statusText;
        _isSelected = isSelected;
        Document = document;
    }

    public AssetType Type { get; }
    public string Label { get; }
    public string Url { get; }
    public ScraperDocument? Document { get; }
    public string? ImagePreviewUrl => Type is AssetType.Video or AssetType.Manual ? null : Url;
    public bool HasImagePreview => !string.IsNullOrWhiteSpace(ImagePreviewUrl);
    public string StatusText { get; }

    [ObservableProperty]
    private bool _isSelected;

    internal bool IsExplicit { get; private set; }

    partial void OnIsSelectedChanged(bool value) => IsExplicit = true;

    internal void SetSelection(bool selected, bool explicitly)
    {
        IsSelected = selected;
        IsExplicit = explicitly;
    }
}
