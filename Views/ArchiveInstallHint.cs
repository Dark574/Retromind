using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Media;
using Retromind.Resources;
using Retromind.Services.Stores;
using Retromind.Services.Stores.Itch;

namespace Retromind.Views;

internal sealed class ArchiveInstallHint : StackPanel
{
    private readonly CancellationTokenSource _stop = new();

    internal ArchiveInstallHint(bool itch, Func<bool> presented, Func<Window, CancellationToken, Task<bool>> setup)
    {
        Spacing = 5;
        var button = new Button { Content = GameArchiveStrings.SetupFromInstallation };
        var error = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
        Children.Add(new TextBlock
        {
            Text = itch ? GameArchiveStrings.KeepPackagePrompt : GameArchiveStrings.KeepInstallerPrompt,
            FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        Children.Add(new TextBlock
        {
            Text = itch ? GameArchiveStrings.KeepPackageDescription : GameArchiveStrings.KeepInstallerDescription,
            TextWrapping = TextWrapping.Wrap
        });
        Children.Add(button);
        Children.Add(error);

        LayoutUpdated += MarkVisible;
        void MarkVisible(object? sender, EventArgs args)
        {
            if (!IsEffectivelyVisible || Bounds.Height <= 0 || TopLevel.GetTopLevel(this) is not Window { IsVisible: true })
                return;
            LayoutUpdated -= MarkVisible;
            IsVisible = presented();
        }

        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(this) is not Window owner) return;
            button.IsEnabled = false;
            error.IsVisible = false;
            try
            {
                if (await setup(owner, _stop.Token)) IsVisible = false;
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ItchException)
            {
                error.Text = ex is GameArchiveConfigurationException failure
                    ? GameArchiveStrings.Get("Configuration." + failure.Connection, GameArchiveStrings.InstallSetupFailed)
                    : GameArchiveStrings.InstallSetupFailed;
                error.IsVisible = true;
            }
            finally { button.IsEnabled = true; }
        };
        DetachedFromVisualTree += Stop;

        void Stop(object? sender, Avalonia.VisualTreeAttachmentEventArgs args)
        {
            DetachedFromVisualTree -= Stop;
            LayoutUpdated -= MarkVisible;
            _stop.Cancel();
            _stop.Dispose();
        }
    }
}
