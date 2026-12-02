using System;
using Avalonia.Controls;

namespace Retromind.Views;

public partial class FolderImportOptionsView : Window
{
    public FolderImportOptionsView() => InitializeComponent();

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ExtensionsBox.Focus();
    }
}
