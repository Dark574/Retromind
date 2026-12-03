using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Retromind.Services;

// Steam uses the textual KeyValues format for both libraryfolders.vdf and app manifests.
internal sealed record SteamKeyValue(string Key, string? Value, IReadOnlyList<SteamKeyValue>? Children);

internal sealed class SteamKeyValues(string source)
{
    private int _offset;

    internal IReadOnlyList<SteamKeyValue> Read() => ReadEntries(depth: 0);

    private List<SteamKeyValue> ReadEntries(int depth)
    {
        if (depth > 32)
            throw new InvalidDataException("Too many nested Steam metadata blocks.");

        var entries = new List<SteamKeyValue>();
        while (true)
        {
            SkipSpaceAndComments();
            if (_offset == source.Length)
            {
                if (depth != 0)
                    throw new InvalidDataException("Steam metadata block is incomplete.");
                return entries;
            }
            if (source[_offset] == '}' && depth > 0)
            {
                _offset++;
                return entries;
            }

            var name = ReadText();
            SkipSpaceAndComments();
            if (_offset < source.Length && source[_offset] == '{')
            {
                _offset++;
                entries.Add(new(name, null, ReadEntries(depth + 1)));
            }
            else
            {
                entries.Add(new(name, ReadText(), null));
            }
        }
    }

    private string ReadText()
    {
        if (_offset == source.Length || source[_offset] is '{' or '}')
            throw new InvalidDataException("Missing Steam metadata key or value.");

        if (source[_offset] != '"')
        {
            var start = _offset;
            while (_offset < source.Length && !char.IsWhiteSpace(source[_offset]) &&
                   source[_offset] is not ('{' or '}' or '"'))
                _offset++;
            return source[start.._offset];
        }

        _offset++;
        var value = new StringBuilder();
        while (_offset < source.Length)
        {
            var character = source[_offset++];
            if (character == '"')
                return value.ToString();
            if (character == '\\' && _offset < source.Length && source[_offset] is ('"' or '\\'))
                character = source[_offset++];
            value.Append(character);
        }
        throw new InvalidDataException("Unterminated Steam metadata string.");
    }

    private void SkipSpaceAndComments()
    {
        while (_offset < source.Length)
        {
            if (char.IsWhiteSpace(source[_offset]))
                _offset++;
            else if (source[_offset] == '/' && _offset + 1 < source.Length && source[_offset + 1] == '/')
                while (_offset < source.Length && source[_offset] is not ('\r' or '\n'))
                    _offset++;
            else
                return;
        }
    }
}
