using Avalonia.Threading;
using Retromind.Tests.TestInfrastructure;
using Retromind.ViewModels;

namespace Retromind.Tests.ViewModels;

public sealed class LegendaryStreamingLogTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BusyDispatcherKeepsOnlyABoundedLegendaryLog(bool newestFirst)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        using var model = new ProcessLogViewModel("Fixture", newestFirst);
        var progress = "Downloading " + new string('.', 300);
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            for (var index = 0; index < 50_000; index++)
                model.AppendStreamingLine(progress + index.ToString(System.Globalization.CultureInfo.InvariantCulture));

            Assert.Equal(string.Empty, model.LogText);
        });
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            Assert.True(model.LogText.Length <= 64 * 1024);
            Assert.Contains(progress + "49999", model.LogText);
            Assert.DoesNotContain(progress + "42\n", model.LogText);
            Assert.Contains(ViewModelBase.T("Downloads.LegendaryOutputTruncated", "Legendary output was shortened."), model.LogText);
        }, DispatcherPriority.Background);
    }
}
