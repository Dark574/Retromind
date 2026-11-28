using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Retromind.Extensions;
using Retromind.Helpers;
using Retromind.Models;
using Retromind.Services;
using Retromind.Tests.TestInfrastructure;
using Retromind.Views;
using SkiaSharp;

namespace Retromind.Tests.Services.BigMode;

public sealed class BigModeRootThemeLifetimeTests
{
    [Fact]
    public async Task ReplacingRoot_ReleasesOnlyTheOutgoingInstanceAndAllowsReuse()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var context = new object();
            var host = Host(context);
            var first = ThemeFor(new Border());
            var second = ThemeFor(new Border());

            host.SetThemeContent(first.View, first);
            Presenter(host).UpdateChild();
            Assert.Same(first.View, Presenter(host).Child);

            host.SetThemeContent(second.View, second);
            Assert.Null(first.View.DataContext);
            Assert.Same(context, second.View.DataContext);

            host.SetThemeContent(first.View, first);
            host.SetThemeContent(first.View, first);
            Assert.Null(second.View.DataContext);
            Assert.Same(context, first.View.DataContext);

            Presenter(host).UpdateChild();
            host.RetireThemeContent();
            host.RetireThemeContent();
            Assert.Null(first.View.DataContext);
            Assert.Same(first.View, Presenter(host).Content);
            Assert.Same(first.View, Presenter(host).Child);
        });
    }

    [Fact]
    public async Task ClosingDetachedHost_KeepsTheDecodeScopeForTheRetiredTree()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var host = Host(new object());
            var image = new Image();
            var theme = ThemeFor(new Border { Child = image });
            host.SetThemeContent(theme.View, theme);
            Presenter(host).UpdateChild();
            Assert.True(AsyncImageHelper.GetUseSerialDecode(image));

            host.RetireThemeContent();

            Assert.Null(theme.View.DataContext);
            Assert.Same(theme.View, Presenter(host).Child);
            Assert.True(AsyncImageHelper.GetUseSerialDecode(image));
        });
    }

    [Fact]
    public async Task TemporaryParentChanges_KeepTheInstalledRootAndItsBindings()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var context = new object();
            var host = Host(context);
            var theme = ThemeFor(new Border());
            var firstParent = new Border { Child = host };
            host.SetThemeContent(theme.View, theme);
            Presenter(host).UpdateChild();

            firstParent.Child = null;
            var secondParent = new Border { Child = host };
            Assert.Same(context, theme.View.DataContext);
            Assert.Same(theme.View, Presenter(host).Content);
            Assert.Same(theme.View, Presenter(host).Child);

            secondParent.Child = null;
            host.RetireThemeContent();
            Assert.Null(theme.View.DataContext);
        });
    }

    [Fact]
    public async Task Retirement_ReleasesTheImageOnceAndCancelsAnotherPendingDecode()
    {
        using var temp = new TemporaryDirectory();
        var currentPath = temp.GetPath("ready.png");
        var pendingPath = temp.GetPath("pending.png");
        using (var pixels = new SKBitmap(16, 8))
        using (var png = pixels.Encode(SKEncodedImageFormat.Png, 100))
        {
            File.WriteAllBytes(currentPath, png.ToArray());
            File.WriteAllBytes(pendingPath, png.ToArray());
        }

        await AvaloniaTestDispatcher.InvokeAsync(dispatcher =>
        {
            var host = Host(new ImagePaths(currentPath, pendingPath));
            var ready = new Image();
            var pending = new Image();
            AsyncImageHelper.SetDisableCache(ready, true);
            AsyncImageHelper.SetDisableCache(pending, true);
            AsyncImageHelper.SetUseSerialDecode(pending, true);
            ready.Bind(AsyncImageHelper.UrlProperty, new Binding(nameof(ImagePaths.Ready)));
            var theme = ThemeFor(new Grid { Children = { ready, pending } });
            host.SetThemeContent(theme.View, theme);
            Presenter(host).UpdateChild();
            PumpUntil(dispatcher, () => AsyncImageHelper.GetIsLoaded(ready));

            var leaseProperty = HelperField<AttachedProperty<AsyncImageHelper.BitmapLease?>>("CurrentBitmapLeaseProperty");
            var originalLease = ready.GetValue(leaseProperty)!;
            var releases = 0;
            ready.SetValue(leaseProperty, new AsyncImageHelper.BitmapLease(originalLease.Bitmap, () =>
            {
                ++releases;
                originalLease.Dispose();
            }));

            var gate = HelperField<SemaphoreSlim>("SerialDecodeGate");
            PumpUntil(dispatcher, () => gate.Wait(0));
            try
            {
                pending.Bind(AsyncImageHelper.UrlProperty, new Binding(nameof(ImagePaths.Pending)));
                var ctsProperty = HelperField<AttachedProperty<CancellationTokenSource?>>("CurrentLoadCtsProperty");
                var pendingLoad = pending.GetValue(ctsProperty);
                Assert.NotNull(pendingLoad);

                var replacement = ThemeFor(new Border());
                host.SetThemeContent(replacement.View, replacement);
                Assert.True(pendingLoad.IsCancellationRequested);
                Assert.Null(ready.GetValue(leaseProperty));
                Assert.Equal(1, releases);

                host.RetireThemeContent();
                Assert.Equal(1, releases);
            }
            finally { gate.Release(); }

            dispatcher.RunJobs();
            Assert.Null(ready.GetValue(leaseProperty));
            Assert.Null(pending.GetValue(leaseProperty));
            Assert.Null(AsyncImageHelper.GetUrl(pending));
        }).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ReplacingRoot_MovesBothSharedVideoControlsToTheNewSlots()
    {
        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            using var fixture = new BigModeNavigationFixture([new MediaNode("System") { Items = [new("Game")] }]);
            var host = Host(fixture.Vm);
            var first = VideoTheme();
            var second = VideoTheme();
            host.SetThemeContent(first.View, first);
            var primary = Slot(first, "VideoSlot").Child;
            var background = Slot(first, "BackgroundSlot").Child;
            Assert.NotNull(primary);
            Assert.NotNull(background);

            host.SetThemeContent(second.View, second);
            Assert.Null(Slot(first, "VideoSlot").Child);
            Assert.Null(Slot(first, "BackgroundSlot").Child);
            Assert.Same(primary, Slot(second, "VideoSlot").Child);
            Assert.Same(background, Slot(second, "BackgroundSlot").Child);
            Assert.Null(first.View.DataContext);
            Assert.Same(fixture.Vm, second.View.DataContext);
            host.RetireThemeContent();
            host.DataContext = null;
        });
    }

    [Fact]
    public async Task ReturningToAnEditedPortableTheme_UsesItsNewXaml()
    {
        using var temp = new TemporaryDirectory();
        var path = temp.CreateFile("Themes/Local/theme.axaml",
            """<TextBlock xmlns="https://github.com/avaloniaui" Text="Before" />""");
        using var environment = new EnvironmentVariableScope(("APPIMAGE", temp.GetPath("Retromind.AppImage")), ("APPDIR", null));

        await AvaloniaTestDispatcher.InvokeAsync(_ =>
        {
            var host = Host(new object());
            var old = ThemeLoader.LoadTheme("Local/theme.axaml");
            Assert.Equal("Before", Assert.IsType<TextBlock>(old.View).Text);
            host.SetThemeContent(old.View, old);
            var other = ThemeFor(new Border());
            host.SetThemeContent(other.View, other);

            File.WriteAllText(path, """<TextBlock xmlns="https://github.com/avaloniaui" Text="After" />""");
            File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
            var edited = ThemeLoader.LoadTheme("Local/theme.axaml");
            host.SetThemeContent(edited.View, edited);
            Assert.Equal("After", Assert.IsType<TextBlock>(edited.View).Text);
            Assert.Null(old.View.DataContext);
            Assert.Same(host.DataContext, edited.View.DataContext);
            host.RetireThemeContent();
        });
    }

    private static BigModeHostView Host(object context)
    {
        ManagedCursorFactory.EnsureRegistered();
        return new BigModeHostView { DataContext = context };
    }

    private static Theme ThemeFor(Control root, bool video = false)
    {
        if (NameScope.GetNameScope(root) == null)
            NameScope.SetNameScope(root, new NameScope());
        return new Theme(root, new ThemeSounds(), AppContext.BaseDirectory,
            primaryVideoEnabled: video, secondaryVideoEnabled: video);
    }

    private static Theme VideoTheme()
    {
        var root = AvaloniaRuntimeXamlLoader.Parse<Control>(
            """
            <Grid xmlns="https://github.com/avaloniaui" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
              <Border x:Name="VideoSlot" />
              <Border x:Name="BackgroundSlot" />
            </Grid>
            """);
        ThemeProperties.SetSecondaryVideoSlotName(root, "BackgroundSlot");
        return ThemeFor(root, video: true);
    }

    private static Border Slot(Theme theme, string name) => theme.View.FindControl<Border>(name)!;
    private static ContentPresenter Presenter(BigModeHostView host) =>
        host.FindControl<ContentPresenter>("ThemePresenter")!;

    private static T HelperField<T>(string name) => (T)typeof(AsyncImageHelper)
        .GetField(name, BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

    private static void PumpUntil(Dispatcher dispatcher, Func<bool> ready)
    {
        var timer = Stopwatch.StartNew();
        while (!ready())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("The bound image did not load.");
            dispatcher.RunJobs();
            Thread.Sleep(1);
        }
    }

    private sealed record ImagePaths(string Ready, string Pending);
}
