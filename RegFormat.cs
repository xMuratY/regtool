using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace RegTool;

/// <summary>Formats registry value data into text without intermediate allocations.</summary>
internal static class RegFormat
{
    public const int DefaultMaxBinaryBytes = 1024;

    // String-table usage flags (also used as "data category" flags).
    public const byte FlagKeyName = 1;
    public const byte FlagValueName = 2;
    public const byte FlagString = 4;
    public const byte FlagNumber = 8;
    public const byte FlagBinary = 16;

    public static byte Category(uint type) => type switch
    {
        1 or 2 or 6 or 7 => FlagString,     // SZ, EXPAND_SZ, LINK, MULTI_SZ
        4 or 5 or 11 => FlagNumber,         // DWORD, DWORD_BE, QWORD
        _ => FlagBinary,
    };

    public static string TypeName(uint type) => type switch
    {
        0 => "REG_NONE",
        1 => "REG_SZ",
        2 => "REG_EXPAND_SZ",
        3 => "REG_BINARY",
        4 => "REG_DWORD",
        5 => "REG_DWORD_BIG_ENDIAN",
        6 => "REG_LINK",
        7 => "REG_MULTI_SZ",
        8 => "REG_RESOURCE_LIST",
        9 => "REG_FULL_RESOURCE_DESCRIPTOR",
        10 => "REG_RESOURCE_REQUIREMENTS_LIST",
        11 => "REG_QWORD",
        _ => "0x" + type.ToString("x"),
    };

    private const string Hex = "0123456789abcdef";

    /// <summary>Writes the textual form of the value into <paramref name="buf"/> (grown if needed) and returns its length.</summary>
    public static int Format(uint type, ReadOnlySpan<byte> data, ref char[] buf, int maxBinaryBytes = DefaultMaxBinaryBytes)
    {
        switch (type)
        {
            case 1: // REG_SZ
            case 2: // REG_EXPAND_SZ
            case 6: // REG_LINK
            {
                var s = MemoryMarshal.Cast<byte, char>(data[..(data.Length & ~1)]);
                int z = s.IndexOf('\0');
                if (z >= 0) s = s[..z];
                return Copy(s, ref buf);
            }
            case 7: // REG_MULTI_SZ
            {
                var s = MemoryMarshal.Cast<byte, char>(data[..(data.Length & ~1)]);
                s = s.TrimEnd('\0');
                int len = Copy(s, ref buf);
                buf.AsSpan(0, len).Replace('\0', ' ');
                return len;
            }
            case 4 when data.Length == 4:
                return WriteNumber(BinaryPrimitives.ReadUInt32LittleEndian(data), 8, ref buf);
            case 5 when data.Length == 4:
                return WriteNumber(BinaryPrimitives.ReadUInt32BigEndian(data), 8, ref buf);
            case 11 when data.Length == 8:
                return WriteNumber(BinaryPrimitives.ReadUInt64LittleEndian(data), 16, ref buf);
            default:
                return WriteHex(data, ref buf, maxBinaryBytes);
        }
    }

    public static string FormatToString(uint type, ReadOnlySpan<byte> data, int maxBinaryBytes = DefaultMaxBinaryBytes)
    {
        char[] buf = new char[Math.Min(Math.Max(64, data.Length * 3 + 8), 1 << 20)];
        int len = Format(type, data, ref buf, maxBinaryBytes);
        return new string(buf, 0, len);
    }

    private static int Copy(ReadOnlySpan<char> s, ref char[] buf)
    {
        Ensure(ref buf, s.Length);
        s.CopyTo(buf);
        return s.Length;
    }

    private static int WriteNumber(ulong v, int hexDigits, ref char[] buf)
    {
        Ensure(ref buf, 48);
        var span = buf.AsSpan();
        span[0] = '0'; span[1] = 'x';
        v.TryFormat(span[2..], out int w, hexDigits == 8 ? "x8" : "x16");
        int p = 2 + w;
        span[p++] = ' '; span[p++] = '(';
        v.TryFormat(span[p..], out w);
        p += w;
        span[p++] = ')';
        return p;
    }

    private static int WriteHex(ReadOnlySpan<byte> data, ref char[] buf, int maxBytes)
    {
        int n = Math.Min(data.Length, maxBytes);
        bool truncated = n < data.Length;
        if (n == 0) return 0;
        Ensure(ref buf, n * 3 + 4);
        var span = buf.AsSpan();
        int p = 0;
        for (int i = 0; i < n; i++)
        {
            if (i > 0) span[p++] = ' ';
            byte b = data[i];
            span[p++] = Hex[b >> 4];
            span[p++] = Hex[b & 15];
        }
        if (truncated)
        {
            span[p++] = '.'; span[p++] = '.'; span[p++] = '.';
        }
        return p;
    }

    private static void Ensure(ref char[] buf, int size)
    {
        if (buf.Length < size)
            buf = new char[Math.Max(size, buf.Length * 2)];
    }
}
