using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DeviceHaven.Shared;
using Microsoft.Win32;

namespace DeviceHaven.Agent;

/// <summary>
/// Printers, Wi-Fi networks and trusted certificates from the PC's group. Runs with the group's
/// other settings (every 15 minutes), so it checks cheaply (registry, certificate store) and only
/// starts PowerShell or netsh when something needs adding or removing. It never touches printers,
/// networks or certificates it didn't add itself.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DeviceItems(AgentStore store, ILogger log)
{
    public (int Applied, int Failed) Apply(PolicyPayload policy, List<string> errors)
    {
        var state = store.ReadState();
        var (p1, f1) = Printers(policy.Printers ?? [], state, errors);
        var (p2, f2) = Wifi(policy.Wifi ?? [], state, errors);
        var (p3, f3) = Certificates(policy.Certificates ?? [], state, errors);
        var (p4, f4) = Administrators(policy.AdminRights, state, errors);
        return (p1 + p2 + p3 + p4, f1 + f2 + f3 + f4);
    }

    // ---------- Who may be an administrator ----------

    private (int, int) Administrators(AdminRightsSetting? setting, AgentStateData state, List<string> errors)
    {
        if (setting is null) return (0, 0);
        var members = Interop.NetApi.AdminMembers();
        if (members is null) { errors.Add("Couldn't read the Administrators group."); return (0, 1); }
        var (remove, problem) = AdminRules.Decide(members, setting, state.TempAdmins, DateTimeOffset.UtcNow);
        if (problem is not null) { if (errors.Count < 10) errors.Add(problem); return (0, 1); }
        var failed = 0;
        foreach (var m in remove)
        {
            if (Interop.NetApi.RemoveAdmin(m.Sid) is { } error)
            {
                failed++;
                if (errors.Count < 10) errors.Add($"Couldn't take {(m.Name.Length > 0 ? m.Name : m.Sid)} out of Administrators ({error}).");
            }
            else log.LogWarning("Took {Member} out of Administrators: not allowed by the group", m.Name.Length > 0 ? m.Name : m.Sid);
        }
        return (1, failed);
    }

    // ---------- Printers ----------

    private (int, int) Printers(IReadOnlyList<PrinterSetting> wanted, AgentStateData state, List<string> errors)
    {
        var managed = new Dictionary<string, string>(state.ManagedPrinters, StringComparer.OrdinalIgnoreCase);
        var wantedNames = wanted.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ops = new List<PrinterOp>();
        var applied = 0;

        foreach (var p in wanted)
        {
            var fingerprint = $"{DeployRules.Fingerprint(p)}|{p.Address}";   // the address is kept so it can be removed later
            var exists = PrinterExists(p);
            var ours = managed.TryGetValue(p.Name, out var had);
            if (exists && (!ours || had == fingerprint)) { applied++; continue; }   // in place (or someone else's: left alone)
            if (ours && exists) ops.Add(RemoveOp(p.Name, had!));          // changed: take the old one off first
            ops.Add(new PrinterOp(DeployRules.IsShared(p.Address) ? "add-shared" : "add-local", p.Name, p.Address, p.Driver ?? DeployRules.DefaultDriver, fingerprint));
        }
        foreach (var (name, had) in managed.Where(m => !wantedNames.Contains(m.Key)).ToList())
            ops.Add(RemoveOp(name, had));
        if (ops.Count == 0) return (applied, 0);

        var failed = 0;
        var results = RunPrinterScript(ops);
        foreach (var op in ops)
        {
            results.TryGetValue(op.Key, out var error);
            if (op.Action.StartsWith("add", StringComparison.Ordinal))
            {
                if (error is null && op.Action == "add-shared" && !SharedConnectionExists(op.Address))
                    error = "Windows didn't add the connection. Check the print server's name, that this PC can reach it, and that its driver is packaged for Point and Print.";
                if (error is null) { managed[op.Name] = op.Fingerprint!; applied++; }
                else { failed++; managed.Remove(op.Name); if (errors.Count < 10) errors.Add($"Printer {op.Name}: {error}"); }
            }
            else if (error is null || !PrinterExists(op.Name, op.Address)) managed.Remove(op.Name);
            else log.LogWarning("Couldn't remove printer {Name}: {Error}", op.Name, error);
        }
        store.Update(s => s.ManagedPrinters = managed.ToDictionary(StringComparer.Ordinal));
        return (applied, failed);
    }

    private sealed record PrinterOp(string Action, string Name, string Address, string? Driver, string? Fingerprint)
    {
        public string Key => $"{Action}|{Name}";
    }

    /// <summary>A removal for one of DeviceHaven's own printers. Its address is kept after the fingerprint.</summary>
    private static PrinterOp RemoveOp(string name, string had)
    {
        var address = had.Contains('|', StringComparison.Ordinal) ? had[(had.IndexOf('|', StringComparison.Ordinal) + 1)..] : "";
        return new PrinterOp(DeployRules.IsShared(address) ? "remove-shared" : "remove-local", name, address, null, null);
    }

    private static bool PrinterExists(PrinterSetting p) => PrinterExists(p.Name, p.Address);

    private static bool PrinterExists(string name, string address) => DeployRules.IsShared(address)
        ? SharedConnectionExists(address)
        : KeyExists(@"SYSTEM\CurrentControlSet\Control\Print\Printers\" + name);

    private static bool SharedConnectionExists(string address) =>
        KeyExists(@"SYSTEM\CurrentControlSet\Control\Print\Connections\" + DeployRules.ConnectionKey(address));

    private static bool KeyExists(string path)
    {
        using var key = Registry.LocalMachine.OpenSubKey(path);
        return key is not null;
    }

    /// <summary>One PowerShell run for every change; each line it prints is {key, error}.</summary>
    private static Dictionary<string, string?> RunPrinterScript(List<PrinterOp> ops)
    {
        var json = JsonSerializer.Serialize(ops.Select(o => new PrinterOpJson(o.Key, o.Action, o.Name, o.Address, o.Driver ?? "")).ToList(), DeployJson.Default.ListPrinterOpJson);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $ops = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{{Convert.ToBase64String(Encoding.UTF8.GetBytes(json))}}')) | ConvertFrom-Json
            $spooler = $false
            foreach ($op in $ops) {
                $key = $op.key; $action = $op.action; $name = $op.name; $address = $op.address; $driver = $op.driver
                $port = '{{DeployRules.PortName("")}}' + $address
                try {
                    switch ($action) {
                        'add-local' {
                            if (-not (Get-PrinterPort -Name $port -ErrorAction SilentlyContinue)) { Add-PrinterPort -Name $port -PrinterHostAddress $address }
                            if (-not (Get-PrinterDriver -Name $driver -ErrorAction SilentlyContinue)) {
                                try { Add-PrinterDriver -Name $driver } catch { throw "The driver '$driver' isn't on this PC. Install it with a package first, or choose a driver that comes with Windows." }
                            }
                            Add-Printer -Name $name -DriverName $driver -PortName $port
                        }
                        'remove-local' {
                            if (Get-Printer -Name $name -ErrorAction SilentlyContinue) { Remove-Printer -Name $name }
                            if ($address -and -not (Get-Printer | Where-Object PortName -eq $port)) { Remove-PrinterPort -Name $port -ErrorAction SilentlyContinue }
                        }
                        'add-shared' { Start-Process rundll32.exe -ArgumentList "printui.dll,PrintUIEntry /ga /n`"$address`" /q" -Wait -WindowStyle Hidden; $spooler = $true }
                        'remove-shared' { Start-Process rundll32.exe -ArgumentList "printui.dll,PrintUIEntry /gd /n`"$address`" /q" -Wait -WindowStyle Hidden; $spooler = $true }
                    }
                    [pscustomobject]@{ key = $key; error = $null } | ConvertTo-Json -Compress
                } catch {
                    [pscustomobject]@{ key = $key; error = $_.Exception.Message } | ConvertTo-Json -Compress
                }
            }
            if ($spooler) { Restart-Service Spooler -Force -ErrorAction SilentlyContinue }
            """;
        var results = new Dictionary<string, string?>(StringComparer.Ordinal);
        var (exit, output) = WindowsMonitor.RunPowerShell(script, TimeSpan.FromMinutes(5));
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                var result = JsonSerializer.Deserialize(line, DeployJson.Default.PrinterResult);
                if (result?.Key is { } k) results[k] = result.Error;
            }
            catch (JsonException) { }
        }
        foreach (var op in ops.Where(o => !results.ContainsKey(o.Key)))
            results[op.Key] = exit == 0 ? "PowerShell didn't say how it went." : $"PowerShell stopped (exit {exit}).";
        return results;
    }

    // ---------- Wi-Fi ----------

    private (int, int) Wifi(IReadOnlyList<WifiSetting> wanted, AgentStateData state, List<string> errors)
    {
        var managed = new Dictionary<string, string>(state.ManagedWifi, StringComparer.Ordinal);
        if (wanted.Count == 0 && managed.Count == 0) return (0, 0);
        // Desktops without Wi-Fi: nothing to do, and nothing wrong.
        if (!NetworkInterface.GetAllNetworkInterfaces().Any(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)) return (0, 0);

        int applied = 0, failed = 0;
        foreach (var w in wanted)
        {
            var network = w with { Password = AgentStore.OpenSecret(w.Password) };
            if (network.Security != DeployRules.Security.Open && network.Password is null)
            {
                failed++;
                if (errors.Count < 10) errors.Add($"Wi-Fi {w.Ssid}: the password couldn't be read on this PC. Save the group again to resend it.");
                continue;
            }
            var fingerprint = DeployRules.Fingerprint(network);
            if (managed.TryGetValue(network.Ssid, out var had) && had == fingerprint && Netsh($"wlan show profile name=\"{network.Ssid}\"").Exit == 0) { applied++; continue; }

            var file = Path.Combine(store.DataDirectory, $"wifi-{Guid.NewGuid():N}.xml");
            try
            {
                File.WriteAllText(file, DeployRules.WifiProfileXml(network), new UTF8Encoding(false));
                if (had is not null) Netsh($"wlan delete profile name=\"{network.Ssid}\"");
                var (exit, output) = Netsh($"wlan add profile filename=\"{file}\" user=all");
                if (exit == 0) { managed[network.Ssid] = fingerprint; applied++; }
                else { failed++; if (errors.Count < 10) errors.Add($"Wi-Fi {w.Ssid}: {output.Trim()}"); }
            }
            finally { try { File.Delete(file); } catch (IOException) { } }
        }
        foreach (var ssid in managed.Keys.Where(k => wanted.All(w => w.Ssid != k)).ToList())
        {
            Netsh($"wlan delete profile name=\"{ssid}\"");
            managed.Remove(ssid);
        }
        store.Update(s => s.ManagedWifi = managed);
        return (applied, failed);
    }

    private (int Exit, string Output) Netsh(string arguments)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "netsh.exe"), arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        using var process = Process.Start(psi);
        if (process is null) return (-1, "netsh didn't start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(30_000)) { try { process.Kill(); } catch (InvalidOperationException) { } return (-1, "netsh took too long."); }
        var text = output.Result + error.Result;
        if (process.ExitCode != 0) log.LogDebug("netsh {Args}: {Output}", arguments.Contains("filename", StringComparison.Ordinal) ? "wlan add profile" : arguments, text);
        return (process.ExitCode, text);
    }

    // ---------- Certificates ----------

    private (int, int) Certificates(IReadOnlyList<CertificateSetting> wanted, AgentStateData state, List<string> errors)
    {
        var managed = state.ManagedCertificates.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (wanted.Count == 0 && managed.Count == 0) return (0, 0);
        int applied = 0, failed = 0;
        var wantedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in wanted)
        {
            var key = $"{c.Store}|{c.Thumbprint}";
            wantedKeys.Add(key);
            try
            {
                using var certStore = Open(c.Store);
                if (certStore.Certificates.Find(X509FindType.FindByThumbprint, c.Thumbprint, false).Count > 0) { applied++; continue; }
                using var cert = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(c.Data));
                if (!string.Equals(cert.Thumbprint, c.Thumbprint, StringComparison.OrdinalIgnoreCase) || cert.HasPrivateKey)
                    throw new CryptographicException("The certificate doesn't match what the server described.");
                certStore.Add(cert);
                managed.Add(key);
                applied++;
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or UnauthorizedAccessException)
            {
                failed++;
                if (errors.Count < 10) errors.Add($"Certificate {c.Subject}: {ex.Message}");
            }
        }
        foreach (var key in managed.Where(k => !wantedKeys.Contains(k)).ToList())
        {
            var (storeName, thumbprint) = (key[..key.IndexOf('|', StringComparison.Ordinal)], key[(key.IndexOf('|', StringComparison.Ordinal) + 1)..]);
            try
            {
                using var certStore = Open(storeName);
                foreach (var cert in certStore.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, false)) certStore.Remove(cert);
                managed.Remove(key);
            }
            catch (CryptographicException ex) { log.LogWarning(ex, "Couldn't remove certificate {Key}", key); }
        }
        store.Update(s => s.ManagedCertificates = managed.ToList());
        return (applied, failed);
    }

    private static X509Store Open(string store)
    {
        var name = store switch
        {
            "Root" => StoreName.Root,
            "CA" => StoreName.CertificateAuthority,
            "TrustedPublisher" => StoreName.TrustedPublisher,
            "TrustedPeople" => StoreName.TrustedPeople,
            _ => throw new CryptographicException($"Unknown certificate store {store}."),
        };
        var certStore = new X509Store(name, StoreLocation.LocalMachine);
        certStore.Open(OpenFlags.ReadWrite);
        return certStore;
    }
}

public sealed record PrinterResult(string? Key, string? Error);
public sealed record PrinterOpJson(string Key, string Action, string Name, string Address, string Driver);

[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
[System.Text.Json.Serialization.JsonSerializable(typeof(List<PrinterOpJson>))]
[System.Text.Json.Serialization.JsonSerializable(typeof(PrinterResult))]
internal sealed partial class DeployJson : System.Text.Json.Serialization.JsonSerializerContext;
