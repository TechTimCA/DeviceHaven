namespace DeviceHaven.Shared;

/// <summary>Written into the network boot image: which server the installer talks to, and the certificate it must have.</summary>
public sealed record BootConfig(IReadOnlyList<string> ServerUrls, string Fingerprint);

public sealed record BootDisk(int Number, string? Name, long SizeBytes);

/// <summary>A PC that started from the network says hello: what it is, so you can recognise it in the console.</summary>
public sealed record BootHello(string? Manufacturer, string? Model, string? Serial, IReadOnlyList<string> Macs, IReadOnlyList<BootDisk> Disks);

public sealed record BootHelloResponse(Guid SessionId, string Code, string Token);

/// <summary>What the PC should do: wait, stop, or install this image onto this disk.</summary>
public sealed record BootPlan(string Status, string? ImageName, int DiskNumber, long WimSize, string? WimSha256, string? AnswerFile, string? Message);

public sealed record BootProgress(string Step, int Percent, bool Failed = false);

public static class BootStatus
{
    public const string Waiting = "waiting";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}
