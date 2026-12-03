using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace DeviceHaven.Agent.Interop;

/// <summary>Local accounts through netapi32, without PowerShell or net.exe.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class NetApi
{
    private const uint UF_SCRIPT = 0x0001;
    private const uint UF_ACCOUNTDISABLE = 0x0002;
    private const uint UF_DONT_EXPIRE_PASSWD = 0x10000;
    private const uint USER_PRIV_USER = 1;
    private const int NERR_Success = 0;
    private const int NERR_UserNotFound = 2221;
    private const int ERROR_MEMBER_IN_ALIAS = 1378;
    private const uint MAX_PREFERRED_LENGTH = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_1
    {
        public char* name;
        public char* password;
        public uint password_age;
        public uint priv;
        public char* home_dir;
        public char* comment;
        public uint flags;
        public char* script_path;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct USER_INFO_20
    {
        public char* name;
        public char* full_name;
        public char* comment;
        public uint flags;
        public uint user_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LOCALGROUP_MEMBERS_INFO_3 { public char* domainandname; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LOCALGROUP_MEMBERS_INFO_2 { public void* sid; public int sidusage; public char* domainandname; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LOCALGROUP_MEMBERS_INFO_0 { public void* sid; }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetLocalGroupDelMembers(string? server, string group, uint level, void* buffer, uint count);

    private const int ERROR_NO_SUCH_MEMBER = 1387;
    private const int ERROR_MEMBER_NOT_IN_ALIAS = 1377;

    /// <summary>Everyone in the local Administrators group, by SID and name (the name is blank when Windows can't look it up).</summary>
    public static List<Shared.AdminMember>? AdminMembers()
    {
        if (NetLocalGroupGetMembers(null, AdministratorsGroup(), 2, out var buffer, MAX_PREFERRED_LENGTH, out var read, out _, 0) != NERR_Success) return null;
        var members = new List<Shared.AdminMember>();
        try
        {
            var items = (LOCALGROUP_MEMBERS_INFO_2*)buffer;
            for (var i = 0; i < read; i++)
            {
                var sid = new SecurityIdentifier((nint)items[i].sid).Value;
                members.Add(new Shared.AdminMember(sid, items[i].domainandname is null ? "" : new string(items[i].domainandname)));
            }
        }
        finally { _ = NetApiBufferFree(buffer); }
        return members;
    }

    /// <summary>Takes a member out of Administrators. Null when done (or already gone), or what went wrong.</summary>
    public static string? RemoveAdmin(string sid)
    {
        var id = new SecurityIdentifier(sid);
        var bytes = new byte[id.BinaryLength];
        id.GetBinaryForm(bytes, 0);
        fixed (byte* p = bytes)
        {
            var member = new LOCALGROUP_MEMBERS_INFO_0 { sid = p };
            var status = NetLocalGroupDelMembers(null, AdministratorsGroup(), 0, &member, 1);
            return status is NERR_Success or ERROR_MEMBER_NOT_IN_ALIAS or ERROR_NO_SUCH_MEMBER ? null : $"error {status}";
        }
    }

    /// <summary>Adds an account (DOMAIN\name, AzureAD\name or a local name) to Administrators. Null when done.</summary>
    public static string? AddAdmin(string account)
    {
        fixed (char* name = account)
        {
            var member = new LOCALGROUP_MEMBERS_INFO_3 { domainandname = name };
            var status = NetLocalGroupAddMembers(null, AdministratorsGroup(), 3, &member, 1);
            return status is NERR_Success or ERROR_MEMBER_IN_ALIAS ? null
                : status == 1332 ? $"Windows doesn't know an account called {account} on this PC." : $"error {status}";
        }
    }

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserGetInfo(string? server, string user, uint level, out nint buffer);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserAdd(string? server, uint level, void* buffer, out uint parmErr);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserSetInfo(string? server, string user, uint level, void* buffer, out uint parmErr);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetLocalGroupAddMembers(string? server, string group, uint level, void* buffer, uint count);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetLocalGroupGetMembers(string? server, string group, uint level, out nint buffer, uint max, out uint read, out uint total, nint resume);

    [LibraryImport("netapi32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int NetUserEnum(string? server, uint level, uint filter, out nint buffer, uint max, out uint read, out uint total, ref uint resume);

    [LibraryImport("netapi32.dll")]
    private static partial int NetApiBufferFree(nint buffer);

    /// <summary>The local Administrators group's name in this Windows language.</summary>
    public static string AdministratorsGroup() =>
        ((NTAccount)new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Translate(typeof(NTAccount))).Value.Split('\\')[^1];

    /// <summary>
    /// Makes sure the account exists, is enabled, never expires and is an administrator, then sets its password.
    /// Returns null when done, or what went wrong.
    /// </summary>
    public static string? SetAdminPassword(string account, string password)
    {
        fixed (char* name = account)
        fixed (char* pw = password)
        {
            var status = NetUserGetInfo(null, account, 1, out var buffer);
            if (status == NERR_UserNotFound)
            {
                var info = new USER_INFO_1 { name = name, password = pw, priv = USER_PRIV_USER, flags = UF_SCRIPT | UF_DONT_EXPIRE_PASSWD };
                status = NetUserAdd(null, 1, &info, out _);
                if (status != NERR_Success) return $"Couldn't create the account {account} (error {status}).";
            }
            else if (status != NERR_Success) return $"Couldn't read the account {account} (error {status}).";
            else
            {
                try
                {
                    var flags = ((USER_INFO_1*)buffer)->flags;
                    var wanted = (flags & ~UF_ACCOUNTDISABLE) | UF_DONT_EXPIRE_PASSWD;
                    if (wanted != flags)
                    {
                        var level1008 = wanted;
                        status = NetUserSetInfo(null, account, 1008, &level1008, out _);
                        if (status != NERR_Success) return $"Couldn't enable the account {account} (error {status}).";
                    }
                }
                finally { _ = NetApiBufferFree(buffer); }

                var level1003 = pw;   // USER_INFO_1003 is just the password
                status = NetUserSetInfo(null, account, 1003, &level1003, out _);
                if (status != NERR_Success) return $"Couldn't set the password (error {status}).";
            }

            var member = new LOCALGROUP_MEMBERS_INFO_3 { domainandname = name };
            status = NetLocalGroupAddMembers(null, AdministratorsGroup(), 3, &member, 1);
            if (status is not NERR_Success and not ERROR_MEMBER_IN_ALIAS) return $"Couldn't add {account} to Administrators (error {status}).";
        }
        return null;
    }

    /// <summary>Members of the local Administrators group, leaving out the built-in Administrator when it's switched off.</summary>
    public static List<string>? LocalAdmins()
    {
        if (NetLocalGroupGetMembers(null, AdministratorsGroup(), 3, out var buffer, MAX_PREFERRED_LENGTH, out var read, out _, 0) != NERR_Success) return null;
        var members = new List<string>();
        try
        {
            var items = (LOCALGROUP_MEMBERS_INFO_3*)buffer;
            for (var i = 0; i < read; i++) members.Add(new string(items[i].domainandname));
        }
        finally { _ = NetApiBufferFree(buffer); }

        var users = LocalUsers();
        if (users?.FirstOrDefault(u => u.Rid == 500) is { Enabled: false } builtIn)
            members.RemoveAll(m => m.Split('\\')[^1].Equals(builtIn.Name, StringComparison.OrdinalIgnoreCase));
        return members;
    }

    public sealed record LocalUser(string Name, uint Rid, bool Enabled);

    public static List<LocalUser>? LocalUsers()
    {
        uint resume = 0;
        if (NetUserEnum(null, 20, 2 /* FILTER_NORMAL_ACCOUNT */, out var buffer, MAX_PREFERRED_LENGTH, out var read, out _, ref resume) != NERR_Success) return null;
        var users = new List<LocalUser>();
        try
        {
            var items = (USER_INFO_20*)buffer;
            for (var i = 0; i < read; i++)
                users.Add(new LocalUser(new string(items[i].name), items[i].user_id, (items[i].flags & UF_ACCOUNTDISABLE) == 0));
        }
        finally { _ = NetApiBufferFree(buffer); }
        return users;
    }
}
