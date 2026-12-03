using System;
using System.Collections.Generic;
using System.IO;

namespace Retromind.Services;

internal enum LaunchWrapperTransparency { Transparent, Opaque, Incomplete }

// Inspect argv, never shell text or the contents of a user wrapper.
internal sealed class LaunchWrapperInspection
{
    private LaunchWrapperInspection(string executable, string directory)
    {
        Executable = executable;
        WorkingDirectory = string.IsNullOrEmpty(directory) ? Environment.CurrentDirectory : directory;
    }

    internal string Executable { get; private set; }
    internal string WorkingDirectory { get; private set; }
    internal LaunchWrapperTransparency Transparency { get; private set; }
    internal bool ClearsEnvironment { get; private set; }
    internal bool ChangesDirectory { get; private set; }
    internal Dictionary<string, string?> EnvironmentChanges { get; } = new(StringComparer.Ordinal);

    internal bool ChangesPrefixContext => ChangesDirectory || ClearsEnvironment ||
        EnvironmentChanges.ContainsKey("WINEPREFIX") || EnvironmentChanges.ContainsKey("STEAM_COMPAT_DATA_PATH") ||
        EnvironmentChanges.ContainsKey("HOME");

    internal bool ChangesRunner => ClearsEnvironment || EnvironmentChanges.ContainsKey("PROTONPATH") ||
        EnvironmentChanges.ContainsKey("WINE") || EnvironmentChanges.ContainsKey("WINESERVER") ||
        EnvironmentChanges.ContainsKey("PATH") || EnvironmentChanges.ContainsKey("STEAM_COMPAT_CLIENT_INSTALL_PATH");

    internal static LaunchWrapperInspection Inspect(LaunchPlan plan, bool hasWrappers, string directory)
    {
        var result = new LaunchWrapperInspection(plan.FileName, directory);
        var tokens = plan.ArgumentList;
        var next = 0;
        while (true)
        {
            switch (Path.GetFileName(result.Executable))
            {
                case "env":
                    if (!result.InspectEnv(tokens, ref next))
                        return result.Mark(LaunchWrapperTransparency.Incomplete);
                    break;
                case "gamemoderun":
                    break;
                case "mangohud":
                    if (next < tokens.Count && tokens[next] == "--dlsym")
                        next++;
                    break;
                case "gamescope":
                    while (next < tokens.Count && tokens[next] != "--")
                        next++;
                    if (next == tokens.Count)
                        return result.Mark(LaunchWrapperTransparency.Incomplete);
                    next++;
                    break;
                default:
                    return hasWrappers && result.Executable != plan.InnerFileName &&
                           WinePrefixService.RuntimeForExecutable(result.Executable) == null
                        ? result.Mark(LaunchWrapperTransparency.Opaque) : result;
            }

            if (next == tokens.Count || tokens[next].Length == 0 || tokens[next].StartsWith('-'))
                return result.Mark(LaunchWrapperTransparency.Incomplete);
            result.Executable = tokens[next++];
        }
    }

    private LaunchWrapperInspection Mark(LaunchWrapperTransparency transparency)
    {
        Transparency = transparency;
        return this;
    }

    private bool InspectEnv(IReadOnlyList<string> tokens, ref int next)
    {
        string? changeDirectory = null;
        while (next < tokens.Count && tokens[next] is { Length: > 1 } option && option.StartsWith('-'))
        {
            next++;
            if (option == "--")
                break;

            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                var separator = option.IndexOf('=');
                var name = separator < 0 ? option : option[..separator];
                var value = separator < 0 ? null : option[(separator + 1)..];
                switch (name)
                {
                    case "--ignore-environment" when value == null:
                        ClearEnvironment();
                        break;
                    case "--debug" or "--list-signal-handling" when value == null:
                    case "--block-signal" or "--default-signal" or "--ignore-signal":
                        break;
                    case "--chdir" or "--unset":
                        value ??= next < tokens.Count ? tokens[next++] : null;
                        if (!ApplyEnvOption(name == "--chdir" ? 'C' : 'u', value, ref changeDirectory))
                            return false;
                        break;
                    default:
                        return false;
                }
                continue;
            }

            for (var index = 1; index < option.Length; index++)
            {
                var flag = option[index];
                if (flag == 'i')
                    ClearEnvironment();
                else if (flag is 'C' or 'u')
                {
                    var value = index + 1 < option.Length ? option[(index + 1)..] :
                        next < tokens.Count ? tokens[next++] : null;
                    if (!ApplyEnvOption(flag, value, ref changeDirectory))
                        return false;
                    break;
                }
                else if (flag != 'v')
                    return false;
            }
        }

        if (next < tokens.Count && tokens[next] == "-")
        {
            next++;
            ClearEnvironment();
        }
        while (next < tokens.Count && tokens[next].IndexOf('=') is var equals && equals >= 0)
        {
            if (equals == 0)
                return false;
            var assignment = tokens[next++];
            EnvironmentChanges[assignment[..equals]] = assignment[(equals + 1)..];
        }

        // GNU env applies only its last -C. A nested env starts in the resulting directory.
        if (changeDirectory != null)
        {
            var path = Path.Combine(WorkingDirectory, changeDirectory);
            var resolved = WinePrefixService.ResolvePrefixReferencePath(path);
            if (resolved == null || !Directory.Exists(resolved))
                return false;
            WorkingDirectory = resolved;
            ChangesDirectory = true;
        }
        return true;
    }

    private bool ApplyEnvOption(char option, string? value, ref string? directory)
    {
        if (string.IsNullOrEmpty(value) || option == 'u' && value.Contains('='))
            return false;
        if (option == 'C')
            directory = value;
        else
            EnvironmentChanges[value] = null;
        return true;
    }

    private void ClearEnvironment()
    {
        ClearsEnvironment = true;
        EnvironmentChanges.Clear();
    }
}
