using Avalonia.Controls;
using Retromind.Helpers;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;

namespace Retromind.Tests.Views;

public sealed class GogAuthenticationViewTests
{
    private static readonly Uri ExpectedCallback =
        new("https://embed.gog.com/on_login_success?origin=client");

    [Fact]
    public void IsCallbackUri_AcceptsExpectedEndpointWithOAuthParameters()
    {
        var candidate = new Uri(
            "https://embed.gog.com/on_login_success?origin=client&code=abc&state=xyz");

        Assert.True(GogAuthenticationView.IsCallbackUri(candidate, ExpectedCallback));
    }

    [Theory]
    [InlineData("http://embed.gog.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://example.com/on_login_success?origin=client&code=abc")]
    [InlineData("https://embed.gog.com/other?origin=client&code=abc")]
    [InlineData("https://embed.gog.com:8443/on_login_success?origin=client&code=abc")]
    [InlineData("https://embed.gog.com/on_login_success?code=abc")]
    public void IsCallbackUri_RejectsDifferentEndpoint(string candidate)
    {
        Assert.False(GogAuthenticationView.IsCallbackUri(new Uri(candidate), ExpectedCallback));
    }

    [Fact]
    public Task CallbackWinsOverDuplicateNavigationAndLateWebProcessFailure()
        => WithDialogAsync(async (dialog, result) =>
        {
            var unexpected = new WebViewNavigationStartingEventArgs { Request = new Uri("about:blank") };
            dialog.OnNavigationStarted(null, unexpected);
            Assert.False(unexpected.Cancel);
            Assert.False(result.IsCompleted);

            var first = Callback("first");
            var second = Callback("second");
            dialog.OnNavigationStarted(null, first);
            dialog.OnNavigationStarted(null, second);
            ReportFailure(dialog);

            Assert.True(await result.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(first.Cancel);
            Assert.True(second.Cancel);
            Assert.Equal(first.Request, dialog.CallbackUri);
            Assert.Null(dialog.InitializationException);
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task WebViewFailureClosesDialogAndPreservesFirstFailure(bool processTerminated)
        => WithDialogAsync(async (dialog, result) =>
        {
            if (processTerminated)
                dialog.OnProcessTerminated(null, new WebViewProcessTerminatedEventArgs());
            else
                dialog.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { IsSuccess = false });

            var error = Assert.IsType<InvalidOperationException>(dialog.InitializationException);
            ReportFailure(dialog);
            dialog.OnNavigationStarted(null, Callback("late"));

            Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Same(error, dialog.InitializationException);
            Assert.Null(dialog.CallbackUri);
        });

    [Fact]
    public Task ClosedDialogIgnoresLateFailuresAndCallbacksDuringNextLogin()
        => WithDialogAsync(async (dialog, result) =>
        {
            dialog.Close();
            Assert.False(await result.WaitAsync(TimeSpan.FromSeconds(5)));
            await WithDialogAsync(async (next, nextResult) =>
            {
                ReportFailure(dialog);
                dialog.OnNavigationStarted(null, Callback("late"));
                Assert.Null(dialog.InitializationException);
                Assert.Null(dialog.CallbackUri);
                Assert.True(next.IsVisible);
                Assert.False(nextResult.IsCompleted);

                next.OnNavigationStarted(null, Callback("current"));
                Assert.True(await nextResult.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Null(next.InitializationException);
            });
        });

    [Fact]
    public async Task RetiredProfileRemovesRepeatedLateWritesAndPreservesConcurrentLogins()
    {
        using var root = new TemporaryDirectory();
        var closed = root.CreateDirectory("profiles", "closed");
        var other = root.CreateFile("profiles/parallel/data/session");
        await GogAuthenticationView.RetireSessionDirectoryAsync(closed);
        Assert.False(Directory.Exists(closed));

        var reopened = root.CreateFile("profiles/reopened/cache/session");
        for (var i = 0; i < 2; i++)
        {
            // Publish a complete late write atomically so cleanup cannot race the fixture.
            root.CreateFile("pending/data/file");
            Directory.Move(root.GetPath("pending"), closed);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Directory.Exists(closed))
                await Task.Delay(20, timeout.Token);
        }

        Assert.True(File.Exists(other));
        Assert.True(File.Exists(reopened));
    }

    private static WebViewNavigationStartingEventArgs Callback(string value)
        => new() { Request = new Uri($"{ExpectedCallback}&code={value}") };

    private static void ReportFailure(GogAuthenticationView dialog)
    {
        dialog.OnNavigationCompleted(null, new WebViewNavigationCompletedEventArgs { IsSuccess = false });
        dialog.OnProcessTerminated(null, new WebViewProcessTerminatedEventArgs());
    }

    private static Task WithDialogAsync(Func<GogAuthenticationView, Task<bool>, Task> test)
    {
        AvaloniaTestDispatcher.EnsureStarted();
        return UiThreadHelper.InvokeAsync(async () =>
        {
            using var windows = new ManagedTestWindows(_ => { });
            // Exercise the real modal lifetime without attaching a native browser in unit tests.
            var dialog = new GogAuthenticationView(new Uri("about:blank"), ExpectedCallback, "GOG", "")
            {
                Content = null
            };
            var result = dialog.AuthenticateAsync(windows.Owner, CancellationToken.None);
            await test(dialog, result);
            Assert.False(dialog.IsVisible);
        });
    }
}
