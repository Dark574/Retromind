namespace Retromind.Resources;

public static class ShelfStrings
{
    private static string Text(string name) => Strings.ResourceManager.GetString("Shelf." + name, Strings.Culture) ?? name;
    public static string Toggle => Text(nameof(Toggle));
    public static string Inspect => Text(nameof(Inspect));
    public static string Close => Text(nameof(Close));
    public static string Flip => Text(nameof(Flip));
    public static string Original => Text(nameof(Original));
    public static string Model => Text(nameof(Model));
    public static string ZoomIn => Text(nameof(ZoomIn));
    public static string ZoomOut => Text(nameof(ZoomOut));
    public static string Controls => Text(nameof(Controls));
}
