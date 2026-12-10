using System.Security.Principal;
using Microsoft.Win32;

namespace RegTool;

public sealed record ValueRow(string Name, uint Type, string Data);

/// <summary>Path helpers + direct (live) registry access for the tree and value list.</summary>
public static unsafe class LiveRegistry
{
    public static readonly (string Short, string Full, nint Handle)[] Hives =
    [
        ("HKCR", "HKEY_CLASSES_ROOT", Native.HKEY_CLASSES_ROOT),
        ("HKCU", "HKEY_CURRENT_USER", Native.HKEY_CURRENT_USER),
        ("HKLM", "HKEY_LOCAL_MACHINE", Native.HKEY_LOCAL_MACHINE),
        ("HKU", "HKEY_USERS", Native.HKEY_USERS),
        ("HKCC", "HKEY_CURRENT_CONFIG", Native.HKEY_CURRENT_CONFIG),
    ];

    private static readonly Lazy<string> Sid = new(() =>
    {
        try { return WindowsIdentity.GetCurrent().User?.Value ?? ""; } catch { return ""; }
    });

    /// <summary>Normalizes user input: strips "Computer\", expands HKLM/HKCU..., fixes slashes. Returns null if the hive is unknown.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim().Trim('"').Replace('/', '\\');
        var parts = p.Split('\\', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return null;
        if (parts[0].Equals("Computer", StringComparison.OrdinalIgnoreCase) ||
            parts[0].Equals("Bilgisayar", StringComparison.OrdinalIgnoreCase))
            parts.RemoveAt(0);
        if (parts.Count == 0) return null;
        var hive = Hives.FirstOrDefault(h => h.Short.Equals(parts[0], StringComparison.OrdinalIgnoreCase) ||
                                             h.Full.Equals(parts[0], StringComparison.OrdinalIgnoreCase));
        if (hive.Full == null) return null;
        parts[0] = hive.Full;
        return string.Join('\\', parts);
    }

    /// <summary>Maps a tree path to the path used inside the index (HKCR/HKCC/CurrentControlSet are links/merged views).</summary>
    public static string ToIndexPath(string normalized)
    {
        string p = normalized;
        p = ReplacePrefix(p, "HKEY_CLASSES_ROOT", @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes");
        p = ReplacePrefix(p, "HKEY_CURRENT_CONFIG", @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Hardware Profiles\0001");
        if (Sid.Value.Length > 0)
        {
            p = ReplacePrefix(p, @"HKEY_CURRENT_USER\Software\Classes", @"HKEY_USERS\" + Sid.Value + "_Classes");
            p = ReplacePrefix(p, @"HKEY_USERS\" + Sid.Value, "HKEY_CURRENT_USER");
        }
        if (p.StartsWith(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet", StringComparison.OrdinalIgnoreCase))
        {
            int cur = 1;
            try
            {
                using var sel = Registry.LocalMachine.OpenSubKey(@"SYSTEM\Select");
                if (sel?.GetValue("Current") is int c) cur = c;
            }
            catch { }
            p = ReplacePrefix(p, @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet", @"HKEY_LOCAL_MACHINE\SYSTEM\ControlSet" + cur.ToString("000"));
        }
        return p;
    }

    private static string ReplacePrefix(string p, string prefix, string repl)
    {
        if (p.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return repl;
        if (p.StartsWith(prefix + "\\", StringComparison.OrdinalIgnoreCase)) return repl + p[prefix.Length..];
        return p;
    }

    /// <summary>Opens a key by full normalized path. Caller must Native.Close the handle.</summary>
    public static int Open(string fullPath, out nint handle, int access = Native.KEY_READ)
    {
        handle = 0;
        int slash = fullPath.IndexOf('\\');
        string hiveName = slash < 0 ? fullPath : fullPath[..slash];
        string? sub = slash < 0 ? null : fullPath[(slash + 1)..];
        var hive = Hives.FirstOrDefault(h => h.Full.Equals(hiveName, StringComparison.OrdinalIgnoreCase));
        if (hive.Full == null) return 2; // ERROR_FILE_NOT_FOUND
        if (sub == null) { handle = hive.Handle; return 0; }
        nint h = 0;
        int rc;
        fixed (char* ps = sub) rc = Native.RegOpenKeyExW(hive.Handle, ps, 0, access, &h);
        handle = h;
        return rc;
    }

    public static bool KeyExists(string fullPath)
    {
        if (Open(fullPath, out var h, Native.KEY_QUERY_VALUE) != 0) return false;
        Native.Close(h);
        return true;
    }

    /// <summary>Returns subkey names and whether each has subkeys (for the tree "+" sign).</summary>
    public static List<(string Name, bool HasChildren)> GetChildren(string fullPath)
    {
        var list = new List<(string, bool)>();
        int rc = Open(fullPath, out var h, Native.KEY_ENUMERATE_SUB_KEYS);
        if (rc != 0) return list;
        try
        {
            char* name = stackalloc char[1024];
            char* tmp = stackalloc char[1024];
            for (uint i = 0; ; i++)
            {
                uint nl = 1024;
                int r = Native.RegEnumKeyExW(h, i, name, &nl, 0, null, null, null);
                if (r == Native.ERROR_NO_MORE_ITEMS) break;
                if (r != 0) continue;
                bool has = false;
                nint ch = 0;
                if (Native.RegOpenKeyExW(h, name, 0, Native.KEY_ENUMERATE_SUB_KEYS, &ch) == 0)
                {
                    uint tl = 1024;
                    has = Native.RegEnumKeyExW(ch, 0, tmp, &tl, 0, null, null, null) == 0;
                    Native.Close(ch);
                }
                list.Add((new string(name, 0, (int)nl), has));
            }
        }
        finally { Native.Close(h); }
        return list;
    }

    /// <summary>Reads one value's raw bytes (null if missing).</summary>
    public static byte[]? GetRawValue(string fullPath, string name, out uint type)
    {
        type = 0;
        if (Open(fullPath, out var h, Native.KEY_QUERY_VALUE) != 0) return null;
        try
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                uint t = 0, size = 0;
                int rc;
                fixed (char* pn = name)
                    rc = Native.RegQueryValueExW(h, pn, 0, &t, null, &size);
                if (rc != 0 && rc != Native.ERROR_MORE_DATA) return null;
                var buf = new byte[size];
                fixed (char* pn = name)
                fixed (byte* pb = buf)
                    rc = Native.RegQueryValueExW(h, pn, 0, &t, pb, &size);
                if (rc == Native.ERROR_MORE_DATA) continue;
                if (rc != 0) return null;
                type = t;
                return size == buf.Length ? buf : buf[..(int)size];
            }
            return null;
        }
        finally { Native.Close(h); }
    }

    /// <summary>Reads all values of a key (data formatted; binary truncated to <paramref name="maxBinary"/> bytes).</summary>
    public static List<ValueRow>? GetValues(string fullPath, int maxBinary = RegFormat.DefaultMaxBinaryBytes)
    {
        int rc = Open(fullPath, out var h, Native.KEY_QUERY_VALUE);
        if (rc != 0) return null;
        var list = new List<ValueRow>();
        try
        {
            uint maxName = 0, maxData = 0;
            Native.RegQueryInfoKeyW(h, null, null, 0, null, null, null, null, &maxName, &maxData, null, null);
            // Buffers sized to the key's maxima (RegEnumValueW is much slower with oversized buffers).
            var nameBuf = new char[Math.Max(maxName + 2, 260)];
            var data = new byte[Math.Max(maxData, 256)];
            var fmt = new char[1 << 12];
            for (uint i = 0; ; i++)
            {
                uint type = 0, nl, dl;
                int r;
                while (true)
                {
                    fixed (char* pn = nameBuf)
                    fixed (byte* pd = data)
                    {
                        nl = (uint)nameBuf.Length;
                        dl = (uint)data.Length;
                        r = Native.RegEnumValueW(h, i, pn, &nl, 0, &type, pd, &dl);
                    }
                    if (r == Native.ERROR_MORE_DATA)
                    {
                        if (dl > data.Length) { data = new byte[dl + 1024]; continue; }
                        if (nameBuf.Length < 16386) { nameBuf = new char[16386]; continue; }
                    }
                    break;
                }
                if (r == Native.ERROR_NO_MORE_ITEMS) break;
                if (r != 0) continue;
                int len = RegFormat.Format(type, data.AsSpan(0, (int)dl), ref fmt, maxBinary);
                list.Add(new ValueRow(new string(nameBuf, 0, (int)nl), type, new string(fmt, 0, len)));
            }
        }
        finally { Native.Close(h); }
        return list;
    }
}
