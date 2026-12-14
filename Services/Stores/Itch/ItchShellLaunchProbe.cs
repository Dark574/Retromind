using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Retromind.Helpers;

namespace Retromind.Services.Stores.Itch;

internal static partial class ItchShellLaunchProbe
{
    private const int MaxScriptBytes = 16 * 1024;

    internal static string? FindWrappedExecutable(StoreDirectoryDeletionHelper.DirectoryIdentity root, ItchLaunchTarget script)
    {
        var path = Path.Combine(root.Path, script.Path);
        var parent = StoreDirectoryDeletionHelper.CaptureDirectory(Path.GetDirectoryName(path)!);
        StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, parent.Path);
        var identity = StoreDirectoryDeletionHelper.ReadRegularChild(parent, path, singleLink: true);
        if (identity == null)
            return null;
        using var file = LinuxFileSystemHelper.OpenRegularFile(path, FileMode.Open, FileAccess.Read, identity);
        if (file.Length is <= 2 or > MaxScriptBytes)
            return null;
        try
        {
            var bytes = new byte[(int)file.Length];
            file.ReadExactly(bytes);
            return Probe(new UTF8Encoding(false, true).GetString(bytes), script.Directory, root);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    // Recognize only a straight-line shell launcher. Unfamiliar statements leave it a manual candidate.
    private static string? Probe(string text, string scriptDirectory, StoreDirectoryDeletionHelper.DirectoryIdentity root)
    {
        var lines = text.Replace("\\\r\n", "", StringComparison.Ordinal).Replace("\\\n", "", StringComparison.Ordinal).Split('\n');
        if (!ShellHeader().IsMatch(lines[0].TrimEnd()))
            return null;
        var directories = new HashSet<string>(StringComparer.Ordinal);
        var current = scriptDirectory;
        var prepared = false;
        string? executable = null;
        foreach (var raw in lines.Skip(1))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            if (executable != null)
                return null;
            var directory = ScriptDirectoryAssignment().Match(line);
            if (directory.Success)
            {
                directories.Add(directory.Groups[1].Value);
                continue;
            }
            if (line.StartsWith("cd ", StringComparison.Ordinal) && line.EndsWith(" || exit", StringComparison.Ordinal))
                line = line[..^8].TrimEnd();
            if (!TryWords(line, out var words) || words.Count == 0)
                return null;
            if (words[0] == "set" && words.Skip(1).All(word => word is "-e" or "-u" or "-eu" or "-ue"))
                continue;
            if (words[0] == "cd")
            {
                var operand = words.Count == 3 && words[1] == "--" ? words[2] : words.Count == 2 ? words[1] : null;
                if (operand == null || Resolve(operand, current, scriptDirectory, directories) is not { } target)
                    return null;
                var full = Path.Combine(root.Path, target);
                StoreDirectoryDeletionHelper.VerifyContainedDirectoryPath(root, full);
                if (!Directory.Exists(full))
                    return null;
                current = target;
                prepared = true;
                continue;
            }
            if (words[0] == "export")
            {
                if (words.Count < 2 || !words.Skip(1).All(word => Assignment().IsMatch(word)))
                    return null;
                prepared |= words.Skip(1).Any(IsRuntimeAssignment);
                continue;
            }
            var start = words[0] == "exec" ? 1 : 0;
            var command = start;
            var inlineRuntime = false;
            while (command < words.Count && Assignment().IsMatch(words[command]))
            {
                if (words[command].Contains("$(", StringComparison.Ordinal) || words[command].Contains('`'))
                    return null;
                inlineRuntime |= IsRuntimeAssignment(words[command++]);
            }
            if (command == words.Count)
                continue;
            prepared |= inlineRuntime;
            var program = words[command];
            if (!program.Contains('/') || words.Skip(command + 1).Any(word => word.Contains("$(", StringComparison.Ordinal) || word.Contains('`')))
                return null;
            executable = Resolve(program, current, scriptDirectory, directories);
            if (executable == null)
                return null;
        }
        return prepared ? executable : null;
    }

    private static string? Resolve(string operand, string current, string scriptDirectory, HashSet<string> directories)
    {
        if (operand.StartsWith('$'))
        {
            var slash = operand.IndexOf('/');
            var variable = operand[1..(slash < 0 ? operand.Length : slash)].Trim('{', '}');
            if (!directories.Contains(variable))
                return null;
            current = scriptDirectory;
            operand = slash < 0 ? "." : operand[(slash + 1)..];
        }
        if (operand is "." or "./")
            return current;
        if (operand.Contains('$') || operand.Contains('`') || Path.IsPathRooted(operand))
            return null;
        return Path.Combine(current, string.Join('/', ItchPackageExtractor.PathParts(operand)));
    }

    private static bool IsRuntimeAssignment(string word)
    {
        var name = word.Split('=', 2)[0];
        return name is "LD_LIBRARY_PATH" or "PATH" or "PYTHONPATH" or "CLASSPATH" or "DOTNET_ROOT" or
            "QT_PLUGIN_PATH" or "XDG_DATA_DIRS" || name.StartsWith("SDL_", StringComparison.Ordinal);
    }

    private static bool TryWords(string line, out List<string> words)
    {
        var parsed = new List<string>();
        words = parsed;
        var word = new StringBuilder();
        var quote = '\0';
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quote == '\0' && character is '\'' or '"')
                quote = character;
            else if (character == quote)
                quote = '\0';
            else if (character == '\\' && quote != '\'' && index + 1 < line.Length)
            {
                var literal = line[++index];
                word.Append(literal == '$' ? '\0' : literal);
            }
            else if (quote == '\0' && char.IsWhiteSpace(character))
                Flush();
            else if (quote == '\0' && character == '#' && word.Length == 0)
                break;
            else if (quote == '\0' && character is ';' or '|' or '&' or '<' or '>' or '(' or ')' or '`')
                return false;
            else
                word.Append(character == '$' && quote == '\'' ? '\0' : character);
        }
        Flush();
        return quote == '\0';

        void Flush()
        {
            if (word.Length == 0)
                return;
            parsed.Add(word.ToString());
            word.Clear();
        }
    }

    [GeneratedRegex(@"^#!\s*(?:\S*/(?:sh|bash|dash|ksh|zsh)|\S*/env\s+(?:sh|bash|dash|ksh|zsh))(?:\s|$)")]
    private static partial Regex ShellHeader();
    [GeneratedRegex("""^([A-Za-z_][A-Za-z_0-9]*)="?\$\(dirname(?: --)? "?\$0"?\)"?$""")]
    private static partial Regex ScriptDirectoryAssignment();
    [GeneratedRegex("^[A-Za-z_][A-Za-z_0-9]*=")]
    private static partial Regex Assignment();
}
