using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Retromind.Services.LocalInstall;
using Retromind.Services.Stores.Itch;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.ViewModels;

internal sealed record LocalStartFile(string Path, string Directory, IReadOnlyList<string> Arguments, string Name)
{
    public override string ToString() => Name;
}

internal sealed partial class LocalInstallFinishViewModel : ViewModelBase
{
    [ObservableProperty] private LocalStartFile? _selected;
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _startAfterSave;
    public IReadOnlyList<LocalStartFile> Candidates { get; private set; }
    public string StartFile => Selected?.Path ?? "";
    public bool CanUse => Selected != null && !Busy;
    public string Title { get; }
    public string Destination { get; }
    public string Instructions => Candidates.Count == 0
        ? Get("NoCandidates", "No start file was found in the selected directory. Choose the installed start file manually.")
        : Get("SelectStartFile", "Confirm the start file or choose another installed executable.");
    public string Browse => Get("ChooseStartFile", "Choose start file…");
    public string Test => Get("TestStart", "Test launch");
    public string StartAfterSaveLabel => Get("StartAfterSave", "Start the game after finishing");
    public bool CanStartAfterSave { get; init; } = true;
    public string Finish => Get("Finish", "Finish");
    internal Func<LocalStartFile, Task<string?>> TestLaunch { get; }

    internal LocalInstallFinishViewModel(string title, string destination, IReadOnlyList<ItchLaunchTarget> candidates,
        Func<LocalStartFile, Task<string?>> testLaunch)
    {
        Title = title;
        Destination = destination;
        TestLaunch = testLaunch;
        var playable = candidates.Where(candidate => !candidate.Helper).ToArray();
        Candidates = playable.Select(candidate =>
            new LocalStartFile(Path.Combine(destination, candidate.Path), Path.Combine(destination, candidate.Directory),
                candidate.Arguments, candidate.Path)).ToArray();
        var recommended = ItchLaunchTarget.AutomaticChoice(playable) ?? playable.FirstOrDefault();
        Selected = recommended == null ? null : Candidates.FirstOrDefault(candidate =>
            candidate.Path == Path.Combine(destination, recommended.Path));
    }

    internal void SelectManual(string file)
    {
        var choice = Candidates.FirstOrDefault(candidate => candidate.Path == file) ??
                     new LocalStartFile(file, Path.GetDirectoryName(file)!, [], Path.GetFileName(file));
        if (!Candidates.Contains(choice))
        {
            Candidates = [..Candidates, choice];
            OnPropertyChanged(nameof(Candidates));
        }
        Selected = choice;
        Error = "";
    }

    partial void OnSelectedChanged(LocalStartFile? value)
    {
        OnPropertyChanged(nameof(CanUse));
        OnPropertyChanged(nameof(StartFile));
    }

    partial void OnBusyChanged(bool value) => OnPropertyChanged(nameof(CanUse));
}
