using System.Buffers.Binary;
using System.Security.Cryptography;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Data;

/// <summary>The logo shown in the DeviceHaven app on PCs, kept in the database so backups include it.</summary>
public sealed partial class Store
{
    private const string AppLogoKey = "app.logo";
    public const int MaxLogoBytes = 256 * 1024;

    public byte[]? GetAppLogo() => GetSettingJson(AppLogoKey) is { } b64 ? Convert.FromBase64String(b64) : null;

    /// <summary>Keeps a PNG logo and puts its fingerprint in the agent settings, so PCs fetch it once. Null takes it away.</summary>
    public AgentSettings SetAppLogo(byte[]? png)
    {
        if (png is null) Execute("DELETE FROM settings WHERE key = $k", ("$k", AppLogoKey));
        else SetSettingJson(AppLogoKey, Convert.ToBase64String(png));
        var settings = GetAgentSettings();
        var app = (settings.App ?? WindowsAppSettings.Default) with { LogoSha256 = png is null ? null : Convert.ToHexStringLower(SHA256.HashData(png)) };
        return SaveAgentSettings(settings with { App = app });
    }

    /// <summary>Why a file can't be the logo, or null when it can: a PNG, square-ish, 64 to 1024 pixels.</summary>
    public static string? CheckLogo(byte[] data)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (data.Length > MaxLogoBytes) return "The logo can be up to 256 KB.";
        if (data.Length < 33 || !data.AsSpan(0, 8).SequenceEqual(signature) || !data.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return "The logo must be a PNG file.";
        var w = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16, 4));
        var h = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20, 4));
        if (w < 64 || h < 64 || w > 1024 || h > 1024) return $"The logo is {w}×{h} pixels; use 64 to 1024 pixels on each side (256×256 is ideal).";
        if (Math.Max(w, h) > Math.Min(w, h) * 2) return "The logo should be about square; it's shown as an app icon.";
        return null;
    }
}
