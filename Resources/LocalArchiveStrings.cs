using Retromind.Services.LocalArchive;

namespace Retromind.Resources;

public static class LocalArchiveStrings
{
    internal static string Get(string key) =>
        Strings.ResourceManager.GetString("LocalArchive." + key, Strings.Culture) ?? key;

    internal static string Message(LocalArchiveException exception) => exception.Subject == null
        ? Get(exception.Failure.ToString())
        : Get(exception.Failure.ToString()) + System.Environment.NewLine + exception.Subject;

    public static string Add => Get(nameof(Add));
    public static string Edit => Get(nameof(Edit));
    public static string Install => Get(nameof(Install));
    public static string Verify => Get(nameof(Verify));
    public static string CancelVerification => Get(nameof(CancelVerification));
    public static string OpenFolder => Get(nameof(OpenFolder));
    public static string Packages => Get(nameof(Packages));
    public static string ArchiveSize => Get(nameof(ArchiveSize));
    public static string Files => Get(nameof(Files));
    public static string LinkedPackages => Get(nameof(LinkedPackages));
    public static string LinkLabel => Get(nameof(LinkLabel));
    public static string OriginHint => Get(nameof(OriginHint));
    public static string QueueEnd => Get(nameof(QueueEnd));

}
