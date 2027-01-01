using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using DeviceHaven.Agent.Interop;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// Puts the DeviceHaven app's branding on this PC after a check-in: your logo in
/// %ProgramData%\DeviceHaven\Branding (everyone may read it, only admins change it),
/// and the desktop icon for everyone when you turn it on. The Start menu entry is
/// the installer's; this only adds and removes the desktop one. On a Mac it keeps only the logo.
/// </summary>
public sealed class WindowsBranding(AgentStore store, ILogger log)
{
    public const long MaxLogoBytes = 256 * 1024;

    public string BrandingDirectory => Path.Combine(Path.GetDirectoryName(store.DataDirectory.TrimEnd('\\', '/')) ?? store.DataDirectory, "Branding");
    public string LogoPng => Path.Combine(BrandingDirectory, "logo.png");
    public string LogoIco => Path.Combine(BrandingDirectory, "logo.ico");

    /// <summary>The logo file the app may show, if there is one and it's the current one.</summary>
    public string? CurrentLogo(WindowsAppSettings app)
        => app.LogoSha256 is not null && app.LogoSha256 == store.ReadState().BrandingLogoHash && File.Exists(LogoPng) ? LogoPng : null;

    public async Task ApplyAsync(WindowsAppSettings app, Func<ServerClient> client, string token, CancellationToken ct)
    {
        await SyncLogoAsync(app, client, token, ct).ConfigureAwait(false);
        if (OperatingSystem.IsWindows()) SyncDesktopIcon(app);
    }

    private async Task SyncLogoAsync(WindowsAppSettings app, Func<ServerClient> client, string token, CancellationToken ct)
    {
        var have = store.ReadState().BrandingLogoHash;
        if (app.LogoSha256 == have && (have is null || File.Exists(LogoPng))) return;

        if (app.LogoSha256 is null)
        {
            TryDelete(LogoPng);
            TryDelete(LogoIco);
            store.Update(s => s.BrandingLogoHash = null);
            return;
        }

        Directory.CreateDirectory(BrandingDirectory);
        if (OperatingSystem.IsWindows()) LockDown(BrandingDirectory);
        else File.SetUnixFileMode(BrandingDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var temp = Path.Combine(BrandingDirectory, "logo.download");
        try
        {
            using (var c = client()) await c.DownloadAsync("api/agent/app-logo", token, temp, MaxLogoBytes, ct).ConfigureAwait(false);
            var bytes = await File.ReadAllBytesAsync(temp, ct).ConfigureAwait(false);
            if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), app.LogoSha256, StringComparison.Ordinal) || AppBranding.PngSize(bytes) is not { } size)
            {
                log.LogWarning("The app logo from the server didn't match its checksum; keeping the old one");
                return;
            }
            await File.WriteAllBytesAsync(LogoIco, AppBranding.PngIcon(bytes, size.Width, size.Height), ct).ConfigureAwait(false);
            File.Move(temp, LogoPng, overwrite: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(LogoPng, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            store.Update(s => s.BrandingLogoHash = app.LogoSha256);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    [SupportedOSPlatform("windows")]
    private void SyncDesktopIcon(WindowsAppSettings app)
    {
        var made = store.ReadState().DesktopShortcut;
        string? wanted = null;
        if (app.DesktopIcon)
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (desktop.Length > 0) wanted = Path.Combine(desktop, AppBranding.FileName(app.DisplayName) + ".lnk");
        }

        if (made is not null && !string.Equals(made, wanted, StringComparison.OrdinalIgnoreCase)) TryDelete(made);
        if (wanted is null)
        {
            if (made is not null) store.Update(s => s.DesktopShortcut = null);
            return;
        }

        // Write it each time the logo or name changes; a user deleting it gets it back at the next check-in.
        var icon = File.Exists(LogoIco) && store.ReadState().BrandingLogoHash is not null ? LogoIco : null;
        var stamp = $"{app.DisplayName}|{icon}|{store.ReadState().BrandingLogoHash}";
        if (made == wanted && File.Exists(wanted) && _lastStamp == stamp) return;
        try
        {
            var tray = Path.Combine(AppContext.BaseDirectory, "DeviceHaven.Tray.exe");
            Shortcut.Save(wanted, tray, "--open home", $"Apps, help and this PC's details from your IT team", icon ?? tray);
            _lastStamp = stamp;
            if (made != wanted) store.Update(s => s.DesktopShortcut = wanted);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Couldn't put the {Name} icon on the desktop", app.DisplayName);
        }
    }

    private string? _lastStamp;

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>SYSTEM and Administrators may change the folder; signed-in users may only read it (the app shows the logo).</summary>
    [SupportedOSPlatform("windows")]
    private static void LockDown(string path)
    {
        try
        {
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
                security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
            new DirectoryInfo(path).SetAccessControl(security);
        }
        catch (UnauthorizedAccessException) { }
    }
}

/// <summary>File helpers for the branding (plain code, so they're tested on any OS).</summary>
public static class AppBranding
{
    /// <summary>The app's name as a file name: characters Windows doesn't allow in one are left out.</summary>
    public static string FileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var spaced = new string(name.Select(c => invalid.Contains(c) ? ' ' : c).ToArray());
        var clean = string.Join(' ', spaced.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.').Trim();
        return clean.Length == 0 ? WindowsAppSettings.DefaultName : clean;
    }

    /// <summary>A PNG's width and height from its header, or null if it isn't a PNG.</summary>
    public static (int Width, int Height)? PngSize(byte[] data)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length < 24 || !data.AsSpan(0, 8).SequenceEqual(signature) || data[12] != 'I' || data[13] != 'H' || data[14] != 'D' || data[15] != 'R') return null;
        int w = data[16] << 24 | data[17] << 16 | data[18] << 8 | data[19];
        int h = data[20] << 24 | data[21] << 16 | data[22] << 8 | data[23];
        return w > 0 && h > 0 ? (w, h) : null;
    }

    /// <summary>An .ico holding the PNG as it is (Windows Vista and later read PNG icons).</summary>
    public static byte[] PngIcon(byte[] png, int width, int height)
    {
        var ico = new byte[22 + png.Length];
        ico[2] = 1; ico[4] = 1;                                  // type icon, one image
        ico[6] = (byte)(width >= 256 ? 0 : width);
        ico[7] = (byte)(height >= 256 ? 0 : height);
        ico[10] = 1; ico[12] = 32;                               // planes, bits per pixel
        BitConverter.TryWriteBytes(ico.AsSpan(14), png.Length);
        BitConverter.TryWriteBytes(ico.AsSpan(18), 22);
        png.CopyTo(ico, 22);
        return ico;
    }
}

/// <summary>Writes a Windows shortcut (.lnk) through the shell's ShellLink object.</summary>
[SupportedOSPlatform("windows")]
internal static unsafe class Shortcut
{
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly Guid IidPersistFile = new("0000010b-0000-0000-C000-000000000046");

    public static void Save(string path, string target, string arguments, string description, string icon)
    {
        using var com = Com.Enter();
        var link = Com.Create(ClsidShellLink, IidShellLinkW);
        nint file = 0;
        try
        {
            Call(link, 20, target, "SetPath");
            Call(link, 11, arguments, "SetArguments");
            Call(link, 7, description, "SetDescription");
            Call(link, 9, Path.GetDirectoryName(target) ?? "", "SetWorkingDirectory");
            fixed (char* p = icon)
                Com.Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Com.Slot(link, 17))(link, p, 0), "SetIconLocation");

            var iid = IidPersistFile;
            Com.Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Com.Slot(link, 0))(link, &iid, &file), "QueryInterface(IPersistFile)");
            fixed (char* p = path)
                Com.Check(((delegate* unmanaged[Stdcall]<nint, char*, int, int>)Com.Slot(file, 6))(file, p, 1), "Saving the shortcut");
        }
        finally
        {
            Com.Release(file);
            Com.Release(link);
        }
    }

    private static void Call(nint obj, int slot, string value, string what)
    {
        fixed (char* p = value)
            Com.Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)Com.Slot(obj, slot))(obj, p), what);
    }
}
