using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal static partial class ItchLaunchManifest
{
    internal static (ItchLaunchTarget[] Actions, HashSet<string> Restricted) Read(
        StoreDirectoryDeletionHelper.DirectoryIdentity root, string platform)
    {
        var actions = new List<ItchLaunchTarget>();
        var restricted = new HashSet<string>(StringComparer.Ordinal);
        var name = Path.Combine(root.Path, ".itch.toml");
        var identity = StoreDirectoryDeletionHelper.ReadRegularChild(root, name, singleLink: true);
        if (identity == null)
            return ([], restricted);
        using var file = LinuxFileSystemHelper.OpenRegularFile(name, FileMode.Open, FileAccess.Read, identity);
        var length = file.Length;
        if (length > 65536)
            return ([], restricted);
        var bytes = new byte[(int)length];
        file.ReadExactly(bytes);
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false));
        var lines = reader.ReadToEnd().Split('\n').Select(WithoutComment).ToArray();
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index] != "[[actions]]")
                continue;
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            while (index + 1 < lines.Length && !lines[index + 1].StartsWith('['))
            {
                var line = lines[++index];
                var equals = line.IndexOf('=');
                if (equals < 1)
                    continue;
                var key = line[..equals].Trim();
                var value = line[(equals + 1)..].Trim();
                if (key == "args" && value.StartsWith('['))
                {
                    var array = new System.Text.StringBuilder(value);
                    var fragment = value;
                    while (!fragment.EndsWith(']') && index + 1 < lines.Length && !lines[index + 1].StartsWith("[[", StringComparison.Ordinal))
                    {
                        fragment = lines[++index];
                        array.Append(' ').Append(fragment);
                    }
                    value = array.ToString();
                }
                if (!fields.TryAdd(key, value))
                    fields[key] = "";
            }

            var target = Parse(fields, platform, restricted);
            if (target != null)
                actions.Add(target);
        }
        return (actions.Where(action => !restricted.Contains(action.Path)).ToArray(), restricted);
    }

    private static ItchLaunchTarget? Parse(Dictionary<string, string> fields, string platform, HashSet<string> restricted)
    {
        try
        {
            if (!fields.TryGetValue("path", out var raw) || fields.TryGetValue("platform", out var system) && StringValue(system) != platform)
                return null;
            var value = StringValue(raw);
            if (string.IsNullOrEmpty(value))
                return null;
            var path = string.Join('/', ItchPackageExtractor.PathParts(value));
            if (fields.ContainsKey("scope") || fields.TryGetValue("sandbox", out var sandbox) && sandbox != "false")
            {
                restricted.Add(path);
                return null;
            }

            var directory = "";
            if (fields.TryGetValue("workingDirectory", out var cwd) || fields.TryGetValue("working_directory", out cwd) || fields.TryGetValue("cwd", out cwd))
            {
                var declared = StringValue(cwd);
                if (declared == null)
                    return null;
                if (declared is not ("" or "." or "./"))
                    directory = string.Join('/', ItchPackageExtractor.PathParts(declared));
            }
            var arguments = fields.TryGetValue("args", out var args) ? ParseArguments(args) : [];
            return arguments == null ? null : new ItchLaunchTarget(path, directory, arguments)
            {
                ActionName = fields.TryGetValue("name", out var action) ? StringValue(action) : null,
                Declared = true
            };
        }
        catch (Exception exception) when (exception is JsonException or ItchException)
        {
            return null;
        }
    }

    private static string? StringValue(string token)
    {
        if (!StringToken().IsMatch(token))
            return null;
        return token.StartsWith('\'') ? token[1..^1] : JsonSerializer.Deserialize<string>(token);
    }

    private static string[]? ParseArguments(string array)
    {
        if (!array.StartsWith('[') || !array.EndsWith(']'))
            return null;
        var list = new List<string>();
        var remaining = array[1..^1].Trim();
        while (remaining.Length != 0)
        {
            var match = ArgumentToken().Match(remaining);
            if (!match.Success || list.Count == 40 || StringValue(match.Groups[1].Value) is not { } argument)
                return null;
            list.Add(argument);
            remaining = remaining[match.Length..].TrimStart();
        }
        return list.ToArray();
    }

    private const string Quoted = "(?:\"(?:[^\"\\\\]|\\\\.)*\"|'[^']*')";
    [GeneratedRegex("^" + Quoted + "$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex StringToken();
    [GeneratedRegex("^(" + Quoted + @")\s*(?:,|$)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ArgumentToken();

    private static string WithoutComment(string line)
    {
        var quote = '\0';
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quote == '\0' && character is '\'' or '"')
                quote = character;
            else if (quote == '"' && character == '\\')
                index++;
            else if (character == quote)
                quote = '\0';
            else if (quote == '\0' && character == '#')
                return line[..index].Trim();
        }
        return line.Trim();
    }
}
