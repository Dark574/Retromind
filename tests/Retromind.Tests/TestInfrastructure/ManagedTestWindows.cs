using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using Avalonia.Rendering;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;

namespace Retromind.Tests.TestInfrastructure;

internal sealed class ManagedTestWindows : IDisposable
{
    private readonly IDisposable _scope;
    private readonly IDisposable _opened;
    private readonly List<Window> _windows = [];

    internal ManagedTestWindows(Action<Window> onOpened)
    {
        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        _scope = (IDisposable)typeof(AvaloniaLocator).GetMethod("EnterScope", staticFlags)!.Invoke(null, null)!;
        Register<IWindowingPlatform>(DispatchProxy.Create<IWindowingPlatform, Platform>());
        var renderLoop = typeof(IRenderLoop).Assembly.GetType("Avalonia.Rendering.DefaultRenderLoop")!;
        Register<IRenderLoop>((IRenderLoop)Activator.CreateInstance(renderLoop, DispatchProxy.Create<IRenderTimer, RenderTimer>())!);
        ManagedCursorFactory.EnsureRegistered();
        Register<IAssetLoader>(new StandardAssetLoader());
        var shaper = Assembly.Load("Avalonia.HarfBuzz").GetTypes().Single(type =>
            !type.IsInterface && typeof(ITextShaperImpl).IsAssignableFrom(type));
        Register((ITextShaperImpl)Activator.CreateInstance(shaper, nonPublic: true)!);
        _opened = Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            _windows.Add(window);
            Dispatcher.UIThread.Post(() => onOpened(window));
        });
        Owner = new Window();
        Owner.Show();
    }

    internal Window Owner { get; }

    internal void AttachDesktopLifetime(Application? application = null)
    {
        application ??= new Application();
        application.ApplicationLifetime = new ClassicDesktopStyleApplicationLifetime { MainWindow = Owner };
        Register(application);
    }

    internal App AttachRetromindTheme()
    {
        var application = (App)AvaloniaXamlLoader.Load(new Uri("avares://Retromind/App.axaml"));
        AttachDesktopLifetime(application);
        application.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
        return application;
    }

    private static void Register<T>(T value)
    {
        var locator = typeof(AvaloniaLocator).GetProperty("CurrentMutable",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        var binding = locator.GetType().GetMethod("Bind")!.MakeGenericMethod(typeof(T)).Invoke(locator, null)!;
        var register = binding.GetType().GetMethod("ToConstant")!;
        if (register.IsGenericMethodDefinition)
            register = register.MakeGenericMethod(typeof(T));
        register.Invoke(binding, [value]);
    }

    public void Dispose()
    {
        _opened.Dispose();
        foreach (var window in Enumerable.Reverse(_windows))
            if (window.IsVisible)
                window.Close();
        _scope.Dispose();
    }

    public class Platform : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == "CreateWindow"
                ? DispatchProxy.Create<IWindowImpl, ManagedWindowImpl>()
                : throw new NotSupportedException(method.Name);
    }

    public class RenderTimer : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.ReturnType == typeof(bool) ? false : null;
    }

    public class Screens : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name switch
            {
                "get_AllScreens" => Array.Empty<Screen>(),
                "get_ScreenCount" => 0,
                _ => null
            };
    }

    public class ManagedWindowImpl : DispatchProxy
    {
        private readonly Dictionary<string, object?> _properties = new();
        private readonly Compositor _compositor = (Compositor)typeof(Compositor)
            .GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                [typeof(IPlatformGraphics), typeof(bool)])!.Invoke([null, false]);
        private Size _size = new(800, 600);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var name = targetMethod!.Name;
            if (name.StartsWith("set_", StringComparison.Ordinal))
            {
                _properties[name[4..]] = args![0];
                return null;
            }

            switch (name)
            {
                case "TryGetFeature" when (Type)args![0]! == typeof(IScreenImpl):
                    return DispatchProxy.Create<IScreenImpl, Screens>();
                case "get_Compositor": return _compositor;
                case "get_Surfaces": return Array.Empty<IPlatformRenderSurface>();
                case "get_DesktopScaling":
                case "get_RenderScaling": return 1d;
                case "get_ClientSize":
                case "get_FrameSize":
                case "get_MaxAutoSizeHint": return _size;
                case "Resize":
                    _size = (Size)args![0]!;
                    return null;
                case "Dispose":
                    if (_properties.Remove("Closed", out var closed))
                        ((Action?)closed)?.Invoke();
                    return null;
            }

            if (name.StartsWith("get_", StringComparison.Ordinal) &&
                _properties.TryGetValue(name[4..], out var value))
                return value;
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }
}
