using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Retromind.Helpers;
using Retromind.Models;

namespace Retromind.Services;

internal readonly record struct LaunchPlan(
    string FileName,
    IReadOnlyList<string> ArgumentList,
    bool UseShellExecute,
    string InnerFileName)
{
    public string Arguments => string.Join(' ', ArgumentList.Select(LaunchCommandLineHelper.QuoteIfNeeded));
}

/// <summary>
/// Builds the executable and arguments for an already resolved media file.
/// Playlist creation, environment preparation and process execution remain
/// separate launcher concerns.
/// </summary>
internal static class LaunchPlanBuilder
{
    public static LaunchPlan Build(
        MediaItem item,
        EmulatorConfig? inheritedConfig,
        IReadOnlyList<LaunchWrapper>? nativeWrappers,
        string? launchFilePath,
        IReadOnlyList<string>? additionalArguments = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        // An explicit item launcher always has priority over inherited configuration.
        if (!string.IsNullOrWhiteSpace(item.LauncherPath))
        {
            var templateArgs = string.IsNullOrWhiteSpace(item.LauncherArgs) ? "{file}" : item.LauncherArgs;
            var arguments = LaunchCommandLineHelper.BuildTemplateArguments(launchFilePath, templateArgs);
            var fileName = LaunchExecutablePathHelper.ResolveConfiguredPath(item.LauncherPath);

            return ApplyWrappers(fileName, arguments, nativeWrappers, additionalArguments, useShellExecute: false);
        }

        if (inheritedConfig != null)
        {
            var templateArgs = LaunchArgumentHelper.CombineTemplateArguments(
                inheritedConfig.Arguments,
                item.LauncherArgs);
            var arguments = LaunchCommandLineHelper.BuildTemplateArguments(launchFilePath, templateArgs);
            var fileName = LaunchExecutablePathHelper.ResolveConfiguredPath(inheritedConfig.Path);

            return ApplyWrappers(fileName, arguments, nativeWrappers, additionalArguments, useShellExecute: false);
        }

        if (string.IsNullOrWhiteSpace(launchFilePath))
        {
            throw new InvalidOperationException(
                "MediaItem.Files must contain at least one valid file for native execution.");
        }

        var nativeArguments = LaunchCommandLineHelper.BuildNativeArguments(item.LauncherArgs);
        // Linux executables must be started directly instead of being handed to xdg-open.
        var useShellExecute = !RuntimeInformation.IsOSPlatform(OSPlatform.Linux);
        return ApplyWrappers(launchFilePath, nativeArguments, nativeWrappers, additionalArguments, useShellExecute);
    }

    private static LaunchPlan ApplyWrappers(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyList<LaunchWrapper>? wrappers,
        IReadOnlyList<string>? additionalArguments,
        bool useShellExecute)
    {
        if (additionalArguments is { Count: > 0 })
            arguments = [.. arguments, .. additionalArguments];

        if (wrappers is not { Count: > 0 })
            return new LaunchPlan(fileName, arguments, useShellExecute, fileName);

        var executable = fileName;
        for (var index = wrappers.Count - 1; index >= 0; index--)
        {
            var wrapper = wrappers[index];
            if (string.IsNullOrWhiteSpace(wrapper.Path))
                continue;
            var resolvedPath = LaunchExecutablePathHelper.ResolveConfiguredPath(wrapper.Path);
            if (string.IsNullOrWhiteSpace(resolvedPath))
                continue;

            IReadOnlyList<string> child = [executable, .. arguments];
            var template = LaunchCommandLineHelper.SplitArguments(wrapper.Args);
            var shellCommand = FindShellCommandArgument(Path.GetFileName(resolvedPath), template);
            var folded = new List<string>();
            var foundChild = false;
            for (var argumentIndex = 0; argumentIndex < template.Count; argumentIndex++)
            {
                var argument = template[argumentIndex];
                if (!argument.Contains("{file}", StringComparison.Ordinal))
                {
                    folded.Add(argument);
                    continue;
                }

                foundChild = true;
                var script = argumentIndex == shellCommand;
                if (!script && argument == "{file}")
                    folded.AddRange(child);
                else
                    folded.Add(argument.Replace("{file}", string.Join(' ', child.Select(value => script
                        ? LaunchCommandLineHelper.QuoteForShell(value) : LaunchCommandLineHelper.QuoteIfNeeded(value))),
                        StringComparison.Ordinal));
            }
            if (!foundChild)
                folded.AddRange(child);

            executable = resolvedPath;
            arguments = folded;
            useShellExecute = !RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ||
                              !executable.EndsWith(".sh", StringComparison.OrdinalIgnoreCase);
        }

        return new LaunchPlan(executable, arguments, useShellExecute, fileName);
    }

    private static int FindShellCommandArgument(string shell, IReadOnlyList<string> arguments)
    {
        if (shell is not ("sh" or "bash" or "dash" or "zsh" or "ksh"))
            return -1;

        var command = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var option = arguments[index];
            if (option is "--" or "-" or "+")
                return command && index + 1 < arguments.Count ? index + 1 : -1;
            if (option.Length == 0 || option[0] is not ('-' or '+'))
                return command ? index : -1;

            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                if (shell == "zsh")
                {
                    if (option == "--emulate" && ++index >= arguments.Count)
                        return -1;
                    continue;
                }
                if (shell is not ("sh" or "bash"))
                    return -1;
                if (option is "--rcfile" or "--init-file")
                {
                    if (++index >= arguments.Count)
                        return -1;
                }
                else if (option is not ("--login" or "--noprofile" or "--norc" or "--posix" or "--restricted" or
                         "--verbose" or "--debugger" or "--noediting" or "--pretty-print" or "--dump-strings" or "--dump-po-strings"))
                    return -1;
                continue;
            }

            for (var offset = 1; offset < option.Length; offset++)
            {
                var flag = option[offset];
                if (flag == 'c')
                    command = true;
                else if (flag == 'o' || flag == 'O' && (shell is "sh" or "bash"))
                {
                    if (shell == "zsh" && offset + 1 < option.Length)
                        break;
                    if (++index >= arguments.Count || arguments[index].StartsWith('-'))
                        return -1;
                }
                else if (!"abBCeEfFhHiIklmnpPrsStTuvxX".Contains(flag))
                    return -1;
            }
        }
        return -1;
    }
}

internal static partial class LaunchCommandLineHelper
{
    public static string QuoteIfNeeded(string value)
    {
        if (value.Length > 0 && !value.Any(character => char.IsWhiteSpace(character) || character == '"'))
            return value;
        var quoted = new StringBuilder().Append('"');
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character);
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    internal static string QuoteForShell(string argument) =>
        "'" + argument.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static (string FileName, string Arguments) SplitCommandLinePreservingArgs(string commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
            return (string.Empty, string.Empty);

        var index = 0;
        while (index < commandLine.Length && char.IsWhiteSpace(commandLine[index]))
            index++;

        if (index >= commandLine.Length)
            return (string.Empty, string.Empty);

        var inQuotes = false;
        var quoteCharacter = '"';
        var fileName = new StringBuilder();

        for (; index < commandLine.Length; index++)
        {
            var character = commandLine[index];
            if (inQuotes)
            {
                if (character == quoteCharacter)
                {
                    inQuotes = false;
                    continue;
                }

                fileName.Append(character);
                continue;
            }

            if (character is '"' or '\'')
            {
                inQuotes = true;
                quoteCharacter = character;
                continue;
            }

            if (char.IsWhiteSpace(character))
                break;

            fileName.Append(character);
        }

        var arguments = index < commandLine.Length
            ? commandLine[index..].TrimStart()
            : string.Empty;

        return (fileName.ToString(), arguments);
    }

    public static IReadOnlyList<string> BuildNativeArguments(string? templateArguments)
    {
        if (string.IsNullOrWhiteSpace(templateArguments))
            return [];

        return SplitArguments(NativeFilePlaceholder().Replace(templateArguments,
            match => match.Value == "{{file}}" ? "{file}" : string.Empty));
    }

    [GeneratedRegex(@"\{\{file\}\}|""\{file\}""|\{file\}")]
    private static partial Regex NativeFilePlaceholder();

    public static IReadOnlyList<string> BuildTemplateArguments(string? filePath, string? templateArguments)
    {
        var fullPath = string.IsNullOrWhiteSpace(filePath) ? string.Empty : Path.GetFullPath(filePath);
        var fileDirectory = string.Empty;
        var fileName = string.Empty;
        var fileBase = string.Empty;

        if (!string.IsNullOrWhiteSpace(fullPath))
        {
            fileDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty;
            fileName = Path.GetFileName(fullPath);
            fileBase = string.IsNullOrEmpty(fileName)
                ? string.Empty
                : Path.GetFileNameWithoutExtension(fileName);
        }

        if (string.IsNullOrWhiteSpace(templateArguments))
            return fullPath.Length == 0 ? [] : [fullPath];

        return SplitArguments(templateArguments).Select(argument => Placeholder().Replace(argument, match => match.Value switch
        {
            "{fileDir}" => fileDirectory,
            "{fileName}" => fileName,
            "{fileBase}" => fileBase,
            _ => fullPath
        })).ToArray();
    }

    [GeneratedRegex(@"\{(?:fileDir|fileName|fileBase|file)\}")]
    private static partial Regex Placeholder();

    // Match ProcessStartInfo.Arguments quoting, including runs of backslashes before quotes.
    // Argument data is inserted only after this step.
    internal static IReadOnlyList<string> SplitArguments(string? input)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
            return result;
        var index = 0;
        while (index < input.Length)
        {
            if (input[index] is ' ' or '\t')
            {
                index++;
                continue;
            }
            var token = new StringBuilder();
            var quoted = false;
            while (index < input.Length && (quoted || input[index] is not (' ' or '\t')))
            {
                var start = index;
                while (index < input.Length && input[index] == '\\')
                    index++;
                var slashes = index - start;
                if (index >= input.Length || input[index] != '"')
                {
                    token.Append('\\', slashes);
                    if (index < input.Length && (quoted || input[index] is not (' ' or '\t')))
                        token.Append(input[index++]);
                    continue;
                }
                token.Append('\\', slashes / 2);
                index++;
                if (slashes % 2 == 1 || quoted && index < input.Length && input[index] == '"')
                {
                    token.Append('"');
                    if (slashes % 2 == 0)
                        index++;
                }
                else
                    quoted = !quoted;
            }
            result.Add(token.ToString());
        }
        return result;
    }
}
