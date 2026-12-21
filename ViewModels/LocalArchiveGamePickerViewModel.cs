using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Resources;
using Retromind.Services.LocalArchive;

namespace Retromind.ViewModels;

public sealed partial class LocalArchiveGamePickerViewModel : ViewModelBase
{
    private readonly LocalArchiveGameChoice[] _choices;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private IReadOnlyList<LocalArchiveGameChoice> _rows = [];
    [ObservableProperty] private LocalArchiveGameChoice? _selected;

    internal LocalArchiveGamePickerViewModel(IEnumerable<LocalArchiveGameChoice> choices, LocalArchiveGameLink? current)
    {
        _choices = choices.OrderBy(choice => choice.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(choice => choice.Details, StringComparer.CurrentCultureIgnoreCase).ToArray();
        Rows = _choices;
        Selected = current == null ? null : _choices.FirstOrDefault(choice => choice.Link.Key == current.Key);
    }

    public string Title => LocalArchiveStrings.Get("LinkChoose");
    public string SearchLabel => LocalArchiveStrings.Get("LinkSearch");
    public string ConfirmLabel => LocalArchiveStrings.Get("LinkSelect");
    public string CancelLabel => Strings.Button_Cancel;
    public string EmptyLabel => LocalArchiveStrings.Get("LinkNoMatches");
    public bool CanConfirm => Selected != null && Rows.Contains(Selected);
    public bool IsEmpty => Rows.Count == 0;

    partial void OnSearchChanged(string value)
    {
        var search = value.Trim();
        var previous = Selected;
        Rows = search.Length == 0 ? _choices : _choices.Where(choice =>
            choice.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
            choice.Details.Contains(search, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        Selected = previous != null && Rows.Contains(previous) ? previous : null;
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(CanConfirm));
    }

    partial void OnSelectedChanged(LocalArchiveGameChoice? value) => OnPropertyChanged(nameof(CanConfirm));
}
