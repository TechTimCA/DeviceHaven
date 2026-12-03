namespace DeviceHaven.Shared;

/// <summary>Written into the network boot image: which server the installer talks to, and the certificate it must have.</summary>
public sealed record BootConfig(IReadOnlyList<string> ServerUrls, string Fingerprint);

public sealed record BootDisk(int Number, string? Name, long SizeBytes);

/// <summary>
/// On a DeviceHaven USB drive (DeviceHaven\usb.json): the installer on the drive installs this image
/// itself, choosing the disk at the PC, instead of Windows Setup wiping disk 0.
/// </summary>
public sealed record UsbPlan(string ImageName, string AnswerFile, string? WifiProfile = null, string? ComputerNamePattern = null,
    IReadOnlyList<UsbDriverPack>? Drivers = null,                 // added to Windows when the PC's model matches
    IReadOnlyDictionary<string, string>? Names = null);           // pre-staged PCs: serial number (letters and digits) to name

/// <summary>A driver pack on the USB drive (DeviceHaven\drivers\File), for these PC models.</summary>
public sealed record UsbDriverPack(string Name, string File, IReadOnlyList<string> Models, string Sha256);

/// <summary>A driver pack the network installer downloads and adds, because it's for this PC's model.</summary>
public sealed record BootDriverPack(Guid Id, string Name, long SizeBytes, string Sha256);

public static class InstallFiles
{
    /// <summary>Where the image's Wi-Fi network waits for the agent, which adds it on first start.</summary>
    public const string WifiProfile = @"Windows\Setup\DeviceHaven\wifi.xml";

    /// <summary>Left by an install from a USB drive, so starting from the drive again asks before erasing.</summary>
    public const string UsbMarker = @"Windows\Setup\DeviceHaven-installed.txt";
}

/// <summary>A PC that started from the network says hello: what it is, so you can recognise it in the console.</summary>
public sealed record BootHello(string? Manufacturer, string? Model, string? Serial, IReadOnlyList<string> Macs, IReadOnlyList<BootDisk> Disks);

public sealed record BootHelloResponse(Guid SessionId, string Code, string Token);

/// <summary>What the PC should do: wait, stop, or install this image onto this disk.</summary>
public sealed record BootPlan(string Status, string? ImageName, int DiskNumber, long WimSize, string? WimSha256, string? AnswerFile, string? Message,
    string? WifiProfile = null, IReadOnlyList<BootDriverPack>? Drivers = null);

public sealed record BootProgress(string Step, int Percent, bool Failed = false);

/// <summary>A captured Windows has been sent in full: its size and SHA-256, to check against what arrived.</summary>
public sealed record CaptureDone(long SizeBytes, string Sha256);

public static class BootStatus
{
    public const string Waiting = "waiting";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Capture = "capture";      // a prepared reference PC: capture its Windows and send it to the server
}
