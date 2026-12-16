using System;
using Avalonia.Controls;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class DownloadUpdatesView : Window
{
    public DownloadUpdatesView() => InitializeComponent();

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is DownloadUpdatesViewModel model)
            model.Close();
        base.OnClosed(e);
    }
}
