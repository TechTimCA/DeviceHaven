using System.Runtime.InteropServices;

namespace DeviceHaven.Agent;

/// <summary>
/// Writes a value into a loaded offline hive with the Restore privilege, which Windows lets past a key's
/// permissions (the way backup and restore tools write). Only for an image's own hives, loaded under
/// HKLM\DH_*, when reg.exe was refused: some Windows builds ship keys that even SYSTEM can't write to.
/// </summary>
internal static partial class OfflineRegistry
{
    public static void Write(string subKey, string name, bool dword, string value)
    {
        if (!subKey.StartsWith("DH_", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Only image hives (DH_*) are written this way.", nameof(subKey));
        EnablePrivilege("SeRestorePrivilege");
        EnablePrivilege("SeBackupPrivilege");
        var hr = RegCreateKeyExW(HKEY_LOCAL_MACHINE, subKey, 0, null, REG_OPTION_BACKUP_RESTORE, KEY_ALL_ACCESS, 0, out var key, out _);
        if (hr != 0) throw new IOException($"Couldn't open {subKey} even with the Restore privilege (error {hr}).");
        try
        {
            byte[] data;
            uint type;
            if (dword)
            {
                data = BitConverter.GetBytes(uint.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
                type = REG_DWORD;
            }
            else
            {
                data = System.Text.Encoding.Unicode.GetBytes(value + "\0");
                type = REG_SZ;
            }
            hr = RegSetValueExW(key, name.Length == 0 ? null : name, 0, type, data, (uint)data.Length);
            if (hr != 0) throw new IOException($"Couldn't write {subKey}\\{name} even with the Restore privilege (error {hr}).");
        }
        finally { _ = RegCloseKey(key); }
    }

    private static void EnablePrivilege(string privilege)
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return;
        try
        {
            if (!LookupPrivilegeValueW(null, privilege, out var luid)) return;
            var state = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
            _ = AdjustTokenPrivileges(token, false, ref state, 0, 0, 0);
        }
        finally { CloseHandle(token); }
    }

    private static readonly nint HKEY_LOCAL_MACHINE = unchecked((nint)0x80000002);
    private const uint REG_OPTION_BACKUP_RESTORE = 0x4, KEY_ALL_ACCESS = 0xF003F, REG_SZ = 1, REG_DWORD = 4;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES { public uint PrivilegeCount; public LUID Luid; public uint Attributes; }

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyExW(nint hKey, string subKey, uint reserved, string? cls, uint options, uint desired, nint security, out nint result, out uint disposition);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegSetValueExW(nint hKey, string? name, uint reserved, uint type, byte[] data, uint size);

    [LibraryImport("advapi32.dll")]
    private static partial int RegCloseKey(nint hKey);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out nint token);

    [LibraryImport("advapi32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool LookupPrivilegeValueW(string? system, string name, out LUID luid);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AdjustTokenPrivileges(nint token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TOKEN_PRIVILEGES state, uint length, nint previous, nint returned);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
