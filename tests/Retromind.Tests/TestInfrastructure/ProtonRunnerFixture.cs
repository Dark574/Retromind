namespace Retromind.Tests.TestInfrastructure;

internal static class ProtonRunnerFixture
{
    internal static string Script(string marker) => $"#!/bin/sh\n# {marker}\nexit 0\n";

    internal static string Manifest(string marker) =>
        $"// {marker}\n\"manifest\"\n{{\n\"version\" \"2\"\n\"commandline\" \"/proton %verb%\"\n}}\n";

    internal static (string Path, string Content)[] Files(string root, string marker, string layout = "files") =>
    [
        (Path.Combine(root, "proton"), Script(marker)),
        (Path.Combine(root, "toolmanifest.vdf"), Manifest(marker)),
        (Path.Combine(root, layout, "bin", "wine"), Script("wine")),
        (Path.Combine(root, layout, "bin", "wineserver"), Script("wineserver"))
    ];

    internal static string Create(TemporaryDirectory temp, string relativePath, string marker = "fixture", string layout = "files")
    {
        foreach (var (relative, content) in Files(relativePath, marker, layout))
        {
            var file = temp.CreateFile(relative, content);
            if (OperatingSystem.IsLinux() && Path.GetFileName(file) != "toolmanifest.vdf")
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return temp.GetPath(relativePath);
    }
}
