using System;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Retromind.ViewModels;

public sealed partial class FolderImportOptionsViewModel : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanImport))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private string _extensionsText = "iso,bin,cue,img,chd,rom,smc,sfc,nes,gb,gba,nds,md,n64,z64,v64,exe,sh";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanImport))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    private bool _includeFilesWithoutExtension;

    public string Title => T("FolderImport.Title", "Import ROM folder");
    public string IncludeFilesWithoutExtensionText => T(
        "FolderImport.IncludeFilesWithoutExtension", "Include files without a file extension");
    public string SelectionRequiredText => T(
        "FolderImport.SelectionRequired", "Enter at least one file extension or enable importing files without an extension.");

    public string[] Extensions => (ExtensionsText ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    public bool CanImport => IncludeFilesWithoutExtension || Extensions.Length > 0;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private void Confirm(Window? window) => window?.Close(true);

    [RelayCommand]
    private void Cancel(Window? window) => window?.Close(false);
}
