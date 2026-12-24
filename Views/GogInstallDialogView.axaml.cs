using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace Retromind.Views;

public partial class GogInstallDialogView : Window
{
    private readonly ContentControl _archiveSetupHintHost;

    public GogInstallDialogView()
    {
        InitializeComponent();
        _archiveSetupHintHost = this.FindControl<ContentControl>("ArchiveSetupHintHost")!;
    }

    internal void SetArchiveSetupHint(Control? hint)
    {
        _archiveSetupHintHost.Content = hint;
        _archiveSetupHintHost.IsVisible = hint != null;
    }

    private void InitializeComponent()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
