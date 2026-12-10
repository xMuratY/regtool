using System.Runtime.InteropServices;

namespace RegTool;

/// <summary>Raw advapi32 registry calls. All parameters are blittable so no marshalling cost.</summary>
internal static unsafe class Native
{
    public const int ERROR_SUCCESS = 0;
    public const int ERROR_MORE_DATA = 234;
    public const int ERROR_NO_MORE_ITEMS = 259;

    public const int KEY_READ = 0x20019;
    public const int KEY_QUERY_VALUE = 0x0001;
    public const int KEY_ENUMERATE_SUB_KEYS = 0x0008;
    public const uint REG_OPTION_OPEN_LINK = 0x0008;

    public static readonly nint HKEY_CLASSES_ROOT = unchecked((nint)(int)0x80000000);
    public static readonly nint HKEY_CURRENT_USER = unchecked((nint)(int)0x80000001);
    public static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)(int)0x80000002);
    public static readonly nint HKEY_USERS = unchecked((nint)(int)0x80000003);
    public static readonly nint HKEY_CURRENT_CONFIG = unchecked((nint)(int)0x80000005);

    public static bool IsPredefined(nint h) => (ulong)(long)h >= 0xFFFFFFFF80000000UL && (ulong)(long)h <= 0xFFFFFFFF80000060UL;

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegOpenKeyExW(nint hKey, char* lpSubKey, uint ulOptions, int samDesired, nint* phkResult);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegCloseKey(nint hKey);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegQueryInfoKeyW(nint hKey, char* lpClass, uint* lpcchClass, nint lpReserved,
        uint* lpcSubKeys, uint* lpcbMaxSubKeyLen, uint* lpcbMaxClassLen,
        uint* lpcValues, uint* lpcbMaxValueNameLen, uint* lpcbMaxValueLen,
        uint* lpcbSecurityDescriptor, long* lpftLastWriteTime);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegEnumKeyExW(nint hKey, uint dwIndex, char* lpName, uint* lpcchName,
        nint lpReserved, char* lpClass, uint* lpcchClass, long* lpftLastWriteTime);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegEnumValueW(nint hKey, uint dwIndex, char* lpValueName, uint* lpcchValueName,
        nint lpReserved, uint* lpType, byte* lpData, uint* lpcbData);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    public static extern int RegQueryValueExW(nint hKey, char* lpValueName, nint lpReserved, uint* lpType, byte* lpData, uint* lpcbData);

    public static int OpenKey(nint parent, string? sub, uint options, out nint result)
    {
        nint h = 0;
        int rc;
        fixed (char* p = sub)
            rc = RegOpenKeyExW(parent, p, options, KEY_READ, &h);
        result = h;
        return rc;
    }

    public static void Close(nint h)
    {
        if (h != 0 && !IsPredefined(h)) RegCloseKey(h);
    }
}
