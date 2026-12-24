using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Retromind.Resources;
using Retromind.Services.LocalArchive;

namespace Retromind.ViewModels;

public sealed partial class LocalArchiveFamilySelectionViewModel
{
    public sealed partial class Row : ObservableObject
    {
        internal Row(LocalArchiveFamilyStep step, LocalArchiveFamilySelectionViewModel owner)
        {
            Step = step;
            Earlier = new RelayCommand(() => owner.Move(this, -1));
            Later = new RelayCommand(() => owner.Move(this, 1));
        }
        internal LocalArchiveFamilyStep Step { get; }
        public string Description => string.Join(" · ", Step.Name,
            Step.Version ?? GameArchiveStrings.Get("Unknown", "Unknown"), Step.Language ?? GameArchiveStrings.Get("Unknown", "Unknown"));
        [ObservableProperty] private bool _selected;
        public IRelayCommand Earlier { get; }
        public IRelayCommand Later { get; }
        public string EarlierLabel => LocalArchiveStrings.Get("FamilyEarlier");
        public string LaterLabel => LocalArchiveStrings.Get("FamilyLater");
    }

    internal LocalArchiveFamilySelectionViewModel(IEnumerable<LocalArchiveFamilyStep> steps)
    {
        Rows = new(steps.Select(step => new Row(step, this)));
        All = new RelayCommand(() =>
        {
            foreach (var group in Rows.GroupBy(row => row.Step.Name, StringComparer.CurrentCultureIgnoreCase))
                foreach (var row in group) row.Selected = group.Count() == 1;
        });
        Clear = new RelayCommand(() => { foreach (var row in Rows) row.Selected = false; });
    }

    public ObservableCollection<Row> Rows { get; }
    public IRelayCommand All { get; }
    public IRelayCommand Clear { get; }
    public string Title => LocalArchiveStrings.Get("FamilyTitle");
    public string AllLabel => LocalArchiveStrings.Get("FamilyAll");
    public string ClearLabel => LocalArchiveStrings.Get("FamilyOnlyMain");
    public string Explanation => LocalArchiveStrings.Get("FamilyDependencies");
    internal LocalArchiveFamilyStep[] Selected => Rows.Where(row => row.Selected).Select(row => row.Step).ToArray();

    private void Move(Row row, int direction)
    {
        var index = Rows.IndexOf(row);
        var target = index + direction;
        if (target >= 0 && target < Rows.Count) Rows.Move(index, target);
    }
}
