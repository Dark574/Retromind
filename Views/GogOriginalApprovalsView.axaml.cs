using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Retromind.Resources;
using Retromind.ViewModels;

namespace Retromind.Views;

public partial class GogOriginalApprovalsView : Window
{
    private bool _closing;
    private bool _finished;
    public GogOriginalApprovalsView()
    {
        InitializeComponent();
        Opened += (_, _) => CloseAction.Content = DataContext is GogOriginalApprovalsViewModel { IsOffer: true }
            ? GogArchiveStrings.OriginalLater : GogArchiveStrings.OriginalClose;
        Closing += async (_, e) =>
        {
            if (_finished || DataContext is not GogOriginalApprovalsViewModel vm) return;
            if (_closing || vm.Busy)
            {
                e.Cancel = true;
                return;
            }
            if (!vm.IsOffer || vm.Rows.Count == 0) return;
            e.Cancel = true;
            _closing = true;
            var deferred = await vm.DeferAsync();
            _closing = false;
            _finished = true;
            if (deferred) Dispatcher.UIThread.Post(Close);
            else CloseAction.Content = GogArchiveStrings.OriginalClose;
        };
    }

    private void CloseClicked(object? sender, RoutedEventArgs e) => Close();
}
