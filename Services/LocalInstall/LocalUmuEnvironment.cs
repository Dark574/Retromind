using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Retromind.Helpers;
using Retromind.Models;
using static Retromind.Services.LocalInstall.LocalInstallText;

namespace Retromind.Services.LocalInstall;

internal static class LocalUmuEnvironment
{
    internal static IReadOnlyDictionary<string, string> Prepare(ProcessStartInfo startInfo, string? protonPath)
    {
        var executable = RunnerVersionPathHelper.ResolveExecutablePath(RunnerVersionKind.Proton, protonPath, out var manifest);
        if (executable == null || manifest == null)
            throw new IOException(Get("MissingProton", "Select an installed Proton version."));

        var required = manifest.Where(entry => entry.Key.Equals("require_tool_appid", StringComparison.OrdinalIgnoreCase)).ToArray();
        var (runtime, platform) = required switch
        {
            [] or [{ Value: "" or "host" }] => ("", ""),
            [{ Value: "1391110" }] => ("steamrt2", "soldier"),
            [{ Value: "1628350" }] => ("steamrt3", "sniper"),
            [{ Value: "4183110" }] => ("steamrt4", "steamrt4"),
            [{ Value: "4185400" }] => ("steamrt4-arm64", "steamrt4"),
            _ => throw new IOException(Get("UnknownUmuRuntime", "Retromind could not identify the Steam runtime required by this Proton version."))
        };
        if (runtime.Length > 0 && !HasPreparedRuntime(startInfo, runtime, platform))
            throw new IOException(string.Format(Get("MissingUmuRuntime",
                "The Steam runtime {0} is not ready in UMU. Prepare it with UMU before starting the local setup."), runtime));

        return new Dictionary<string, string>
        {
            ["PROTONPATH"] = Path.GetDirectoryName(executable)!,
            ["GAMEID"] = "umu-default",
            ["STORE"] = "",
            ["UMU_NO_PROTON"] = "",
            ["UMU_NO_RUNTIME"] = "",
            ["RUNTIMEPATH"] = "",
            ["UMU_RUNTIME_UPDATE"] = "0",
            ["UMU_HTTP_RETRIES"] = "0",
            ["UMU_HTTP_TIMEOUT"] = "1"
        };
    }

    private static bool HasPreparedRuntime(ProcessStartInfo startInfo, string runtime, string platform)
    {
        var environment = startInfo.Environment;
        if (!environment.TryGetValue("UMU_FOLDERS_PATH", out var data))
        {
            var xdgKey = Read("container") == "flatpak" ? "HOST_XDG_DATA_HOME" : "XDG_DATA_HOME";
            data = Read(xdgKey);
            if (string.IsNullOrEmpty(data))
            {
                var home = Read("HOME") ?? EnvironmentPathHelper.TryGetRealUserHomePath();
                if (home == null)
                    return false;
                data = Path.Combine(home, ".local", "share");
            }
        }

        var directory = Path.GetFullPath(Path.Combine(data ?? "", "umu", runtime), startInfo.WorkingDirectory);
        // UMU can still bootstrap the runtime with UMU_RUNTIME_UPDATE=0 if this marker is absent.
        return File.Exists(Path.Combine(directory, ".installed.ok")) &&
               LocalGameInstaller.ResolveTool(Path.Combine(directory, "umu")) != null &&
               File.Exists(Path.Combine(directory, "VERSIONS.txt")) &&
               Directory.Exists(Path.Combine(directory, "pressure-vessel")) &&
               Directory.EnumerateDirectories(directory, platform + "_platform_*")
                   .Any(path => Directory.Exists(Path.Combine(path, "files")));

        string? Read(string key) => environment.TryGetValue(key, out var value) ? value : null;
    }
}
