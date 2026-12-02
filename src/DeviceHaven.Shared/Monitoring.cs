using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeviceHaven.Shared;

/// <summary>
/// One minute of a PC's performance: average and peak CPU, memory in use, free space on the
/// system drive, and network traffic. Sampled every few seconds by the agent, sent with check-ins.
/// </summary>
public sealed record PerfSample(
    DateTimeOffset At,
    double Cpu,
    double CpuMax,
    double Memory,
    double DiskFree,
    long NetIn,
    long NetOut);

/// <summary>Microsoft Defender on one PC: protection, definitions, scans and what it found.</summary>
public sealed record DefenderReport(
    bool? Antivirus,
    bool? RealTime,
    bool? TamperProtected,
    string? Mode,
    string? SignatureVersion,
    DateTimeOffset? SignatureUpdated,
    int? SignatureAgeDays,
    DateTimeOffset? QuickScanAt,
    DateTimeOffset? FullScanAt,
    string? EngineVersion,
    IReadOnlyList<DefenderDetection> Detections,
    string? Error = null);

/// <summary>Something Defender found. <see cref="Active"/> means it still needs dealing with.</summary>
public sealed record DefenderDetection(
    string Id,
    string Threat,
    string Severity,
    string Category,
    string Status,
    bool Active,
    DateTimeOffset DetectedAt,
    string? Resource,
    string? Process,
    string? User);

/// <summary>Defender actions the console can ask for.</summary>
public sealed record DefenderPayload(string Action)
{
    public const string QuickScan = "quick";
    public const string FullScan = "full";
    public const string UpdateDefinitions = "update";
    public const string RemoveThreats = "remove";
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { QuickScan, FullScan, UpdateDefinitions, RemoveThreats };
}

public static class DefenderHash
{
    /// <summary>Changes when anything worth sending changes (the definitions' age alone doesn't count).</summary>
    public static string Compute(DefenderReport report)
    {
        var stable = report with { SignatureAgeDays = null };
        var json = JsonSerializer.Serialize(stable, ProtocolJson.Default.DefenderReport);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..32];
    }
}
