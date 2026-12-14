using System;

namespace Retromind.Helpers;

internal sealed class Crc32Accumulator
{
    private const uint InitialValue = uint.MaxValue;
    private static readonly uint[] Table = CreateTable();
    private uint _value = InitialValue;

    public void Append(ReadOnlySpan<byte> data)
    {
        foreach (var value in data)
            _value = Table[(byte)(_value ^ value)] ^ (_value >> 8);
    }

    public uint GetCurrentHash() => ~_value;

    private static uint[] CreateTable()
    {
        const uint polynomial = 0xedb88320;
        var table = new uint[256];

        for (var index = 0; index < table.Length; index++)
        {
            var value = (uint)index;
            for (var bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? (value >> 1) ^ polynomial : value >> 1;

            table[index] = value;
        }

        return table;
    }
}
