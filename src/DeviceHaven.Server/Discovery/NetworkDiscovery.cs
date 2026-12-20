using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;
using Microsoft.AspNetCore.DataProtection;

namespace DeviceHaven.Server.Discovery;

/// <summary>A found device as the console shows it: what it is, and whether DeviceHaven manages it.</summary>
public sealed record DiscoveredView(long Id, string? Name, string? CustomName, string? Hostname, string Ip, string? Mac, string? Vendor, string Kind,
    IReadOnlyList<int> Ports, string Status, Guid? DeviceId, string? DeviceName, string? UniFiName, string? Uplink, string? Network,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen, bool New, bool VendorIgnored);

/// <summary>A scan that's running: how far it's got.</summary>
public sealed record ScanProgress(DateTimeOffset StartedAt, string By, IReadOnlyList<string> Networks, int Total, int Done, string Phase);

/// <summary>A PC scanning its own network for DeviceHaven, and how it went.</summary>
public sealed record PcScanView(Guid Id, Guid DeviceId, string Hostname, string Step, string? Message, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt);

/// <summary>What the PC sends back: the networks it scanned and what answered.</summary>
public sealed record PcScanReport(IReadOnlyList<string>? Networks, IReadOnlyList<PcScanHost>? Hosts, string? Error = null);
public sealed record PcScanHost(string? Ip, string? Mac, string? Name, IReadOnlyList<int>? Ports);

/// <summary>
/// Finds devices on your networks: pings every address, tries a few well-known ports, reads the network cards from
/// the server's neighbour table, names from reverse DNS, makers from the IEEE list and (if set up) names and switch
/// ports from UniFi. Matches them with the PCs DeviceHaven manages. Scans on a schedule when one is set.
/// </summary>
public sealed class NetworkDiscovery(
    Store store, INetworkProbe probe, OuiVendors vendors, UniFiSource unifi, IDataProtectionProvider protection, AlertMonitor alerts,
    ServerAddresses addresses, CertificateProvider certs, TimeProvider time, ILogger<NetworkDiscovery> log) : BackgroundService
{
    private const int MaxParallel = 48;
    private static readonly TimeSpan NewFor = TimeSpan.FromDays(7);
    private readonly IDataProtector _keys = protection.CreateProtector("DeviceHaven.Discovery.UniFi.v1");
    private readonly object _gate = new();
    private ScanProgress? _progress;
    private int _done;
    private CancellationToken _stopping;

    public ScanProgress? Progress => _progress is { } p ? p with { Done = Volatile.Read(ref _done) } : null;
    public Task? Running { get; private set; }

    // ---------- Scheduled scans ----------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try { await Task.Delay(TimeSpan.FromMinutes(3), time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var s = store.GetDiscoverySettings();
                if (s.Interval is { } every && (store.GetLastDiscoveryScan() is not { } last || time.GetUtcNow() - last.At >= every))
                    Start(null, "schedule");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Scheduled network scan failed to start"); }
            try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    // ---------- Networks ----------

    /// <summary>The server's own networks: what's scanned when none are set.</summary>
    public IReadOnlyList<string> DefaultNetworks() =>
        probe.LocalAddresses().Select(a => Ipv4Range.Around(a.Address, a.Prefix)).OfType<Ipv4Range>().Distinct().Select(r => r.ToString()).ToList();

    public IReadOnlyList<string> NetworksToScan(DiscoverySettings s) => s.Networks is { Count: > 0 } n ? n : DefaultNetworks();

    /// <summary>Starts a scan in the background. Returns why it can't.</summary>
    public string? Start(IReadOnlyList<string>? networks, string actor)
    {
        var (ranges, error) = Ipv4Range.ParseList(networks is { Count: > 0 } ? networks : NetworksToScan(store.GetDiscoverySettings()));
        if (error is not null) return error;
        if (ranges.Count == 0) return "DeviceHaven couldn't tell which network the server is on. Enter the networks to scan in the settings.";
        lock (_gate)
        {
            if (Running is { IsCompleted: false }) return "A scan is already running.";
            Running = Task.Run(() => ScanAsync(ranges, actor, _stopping));
        }
        return null;
    }

    /// <summary>One whole scan. Never throws for network trouble: how it went is saved as the last scan.</summary>
    public async Task<DiscoveryScan> ScanAsync(IReadOnlyList<Ipv4Range> ranges, string actor, CancellationToken ct)
    {
        var started = time.GetUtcNow();
        var labels = ranges.Select(r => r.ToString()).ToList();
        var hosts = ranges.SelectMany(r => r.Hosts()).Distinct().ToList();
        Volatile.Write(ref _done, 0);
        _progress = new ScanProgress(started, actor, labels, hosts.Count, 0, "Pinging every address");
        try
        {
            var settings = store.GetDiscoverySettings();
            var vendorList = vendors.RefreshAsync(ct);
            var fromUniFi = settings.UniFi is { } u ? ReadUniFiAsync(u, ct) : Task.FromResult<UniFiResult?>(null);

            var hits = new ConcurrentDictionary<string, ProbeHit>();
            await System.Threading.Tasks.Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = MaxParallel, CancellationToken = ct }, async (ip, c) =>
            {
                var hit = await probe.ProbeAsync(ip, DeviceKinds.Ports, c);
                if (hit.Alive) hits[ip.ToString()] = hit;
                Interlocked.Increment(ref _done);
            });

            bool InRange(string ip) => IPAddress.TryParse(ip, out var a) && ranges.Any(r => r.Contains(a));
            var macs = probe.Neighbours().Where(n => InRange(n.Key)).ToDictionary(n => n.Key, n => n.Value);
            var note = DropAnsweredForAll(ranges, hits, macs.Keys.ToHashSet());
            foreach (var ip in macs.Keys) hits.TryAdd(ip, new ProbeHit(false, []));   // answered ARP, ignored ping

            _progress = _progress with { Phase = "Reading UniFi" };
            var uni = await fromUniFi;
            var unifiByMac = new Dictionary<string, UniFiClient>();
            foreach (var cl in uni?.Clients ?? [])
            {
                unifiByMac.TryAdd(cl.Mac, cl);
                // The controller knows it's there even when it answers nothing (phones often don't).
                if (cl.Ip is { } uip && IPAddress.TryParse(uip, out var ua) && InRange(ua.ToString()))
                {
                    hits.TryAdd(ua.ToString(), new ProbeHit(false, []));
                    macs.TryAdd(ua.ToString(), cl.Mac);
                }
            }

            foreach (var own in probe.LocalAddresses()) hits.TryRemove(own.Address.ToString(), out _);   // the server itself

            _progress = _progress with { Phase = "Looking up names" };
            var names = new ConcurrentDictionary<string, string>();
            await System.Threading.Tasks.Parallel.ForEachAsync(hits.Keys, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct }, async (ip, c) =>
            {
                if (await probe.NameOfAsync(IPAddress.Parse(ip), c) is { } n) names[ip] = n;
            });
            await vendorList;

            var found = hits.Select(h =>
            {
                var mac = macs.GetValueOrDefault(h.Key);
                var uc = mac is not null ? unifiByMac.GetValueOrDefault(mac) : null;
                return new DiscoveryFound(h.Key, mac, names.GetValueOrDefault(h.Key), h.Value.OpenPorts, vendors.Lookup(mac), uc?.Name, uc?.Uplink);
            }).ToList();
            var fresh = Record(found, ip => ranges.First(r => r.Contains(IPAddress.Parse(ip))).ToString());

            var unifiNote = settings.UniFi is null ? null : uni?.Error ?? $"{uni?.Clients?.Count ?? 0} clients from UniFi";
            if (settings.UniFi is { } saved && uni is not null)
                SaveUniFiResult(saved, uni.Error ?? $"Read {uni.Clients?.Count ?? 0} clients", uni.Clients?.Count);
            var scan = new DiscoveryScan(started, actor, labels, hosts.Count, found.Count, fresh, (int)(time.GetUtcNow() - started).TotalSeconds, unifiNote, null, note);
            store.SaveLastDiscoveryScan(scan);
            store.Audit(actor, "discovery.scanned", string.Join(", ", labels), $"{found.Count} found, {fresh} new");
            return scan;
        }
        catch (OperationCanceledException)
        {
            var scan = new DiscoveryScan(started, actor, labels, hosts.Count, 0, 0, (int)(time.GetUtcNow() - started).TotalSeconds, null, "Stopped: the server was shutting down.");
            store.SaveLastDiscoveryScan(scan);
            return scan;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Network scan failed");
            var scan = new DiscoveryScan(started, actor, labels, hosts.Count, 0, 0, (int)(time.GetUtcNow() - started).TotalSeconds, null, $"The scan failed: {ex.Message}");
            store.SaveLastDiscoveryScan(scan);
            return scan;
        }
        finally { _progress = null; }
    }

    /// <summary>
    /// A proxy or firewall between the server and a network can answer web connections for every address, so each one
    /// looks like a device. When nearly every address in a network answers, most of them only on 80 and 443 without
    /// replying to ping, those web-only answers are dropped (real devices still show through ping, other ports or the ARP table).
    /// </summary>
    internal static string? DropAnsweredForAll(IReadOnlyList<Ipv4Range> ranges, ConcurrentDictionary<string, ProbeHit> hits, IReadOnlySet<string> inArp)
    {
        var dropped = new List<string>();
        foreach (var range in ranges.Where(r => r.HostCount >= 8))
        {
            var inRange = hits.Where(h => range.Contains(IPAddress.Parse(h.Key))).ToList();
            bool WebOnly(ProbeHit h) => !h.Replied && h.OpenPorts.Count > 0 && h.OpenPorts.All(p => p is 80 or 443);
            var webOnly = inRange.Where(h => WebOnly(h.Value)).ToList();
            if (inRange.Count < range.HostCount * 0.9 || webOnly.Count < range.HostCount * 0.75) continue;   // real networks are never that full
            webOnly.RemoveAll(h => inArp.Contains(h.Key));
            foreach (var h in webOnly) hits.TryRemove(h.Key, out _);
            dropped.Add(range.ToString());
        }
        return dropped.Count == 0 ? null
            : $"Every address in {string.Join(", ", dropped)} answered on the web ports alone, so something between the server and that network (a proxy or firewall) is answering for them. Those answers were left out; devices that reply to ping, on other ports, or in the server's ARP table are still shown.";
    }

    /// <summary>Saves what was found and alerts about new devices nobody manages. Returns how many are new.</summary>
    private int Record(IReadOnlyList<DiscoveryFound> found, Func<string, string> networkOf)
    {
        var firstScan = store.GetLastDiscoveryScan() is null && store.ListDiscovered().Count == 0;
        var newIds = new List<long>();
        foreach (var f in found)
        {
            var (id, isNew) = store.UpsertDiscovered(f, networkOf(f.Ip));
            if (isNew) newIds.Add(id);
        }
        var settings = store.GetDiscoverySettings();
        if (!settings.AlertNew || firstScan || newIds.Count == 0) return newIds.Count;   // the first scan finds everything: no alert for that

        var unknown = List(settings).Where(d => newIds.Contains(d.Id) && d.Status == "unmanaged").ToList();
        if (unknown.Count > 0) _ = AlertAsync(unknown);
        return newIds.Count;
    }

    private async Task AlertAsync(IReadOnlyList<DiscoveredView> unknown)
    {
        try
        {
            var list = string.Join(", ", unknown.Take(10).Select(d => (d.Name ?? d.Vendor) is { } n ? $"{d.Ip} ({n})" : d.Ip));
            var more = unknown.Count > 10 ? $" and {unknown.Count - 10} more" : "";
            var title = unknown.Count == 1 ? "New device on your network" : $"{unknown.Count} new devices on your network";
            var message = $"{list}{more}. DeviceHaven doesn't manage {(unknown.Count == 1 ? "it" : "them")}. See Devices, Network discovery.";
            var now = time.GetUtcNow();
            var delivery = await alerts.DeliverAsync(new AlertMessage("problem", null, "Your network", "network_new_device", title, message, now, alerts.PublicUrl), CancellationToken.None);
            store.AddAlertHistory(Guid.Empty, "Your network", "network_new_device", title, message, resolved: false, delivery);
        }
        catch (Exception ex) { log.LogWarning(ex, "Couldn't send the new device alert"); }
    }

    // ---------- What the console shows ----------

    public IReadOnlyList<DiscoveredView> List(DiscoverySettings? settings = null)
    {
        settings ??= store.GetDiscoverySettings();
        var ignoredVendors = new HashSet<string>(settings.IgnoredVendors ?? [], StringComparer.OrdinalIgnoreCase);
        var managed = store.ManagedNetworkAddresses();
        var now = time.GetUtcNow();
        return store.ListDiscovered().Select(r =>
        {
            var pc = DiscoveryMatch.Find(managed, r.Mac, r.Ip);
            var vendorIgnored = r.Vendor is { } v && ignoredVendors.Contains(v);
            var status = pc is not null ? "managed" : r.Ignored || vendorIgnored ? "ignored" : "unmanaged";
            var name = r.Name ?? pc?.Name ?? r.UniFiName ?? r.Hostname;
            return new DiscoveredView(r.Id, name, r.Name, r.Hostname, r.Ip, r.Mac, r.Vendor, DeviceKinds.Guess(r.Ports, r.Vendor, r.Hostname ?? r.UniFiName), r.Ports,
                status, pc?.DeviceId, pc?.Name, r.UniFiName, r.Uplink, r.Network, r.FirstSeen, r.LastSeen, now - r.FirstSeen < NewFor, vendorIgnored);
        }).ToList();
    }

    // ---------- UniFi ----------

    /// <summary>Checks the controller with these details and saves them if it works. A blank key keeps the saved one.</summary>
    public async Task<(bool Ok, string Message)> SaveUniFiAsync(string? url, string? site, string? apiKey, CancellationToken ct)
    {
        var (uri, problem) = UniFiSource.CheckUrl(url);
        if (uri is null) return (false, problem!);
        var settings = store.GetDiscoverySettings();
        var key = apiKey?.Trim() is { Length: > 0 } k ? k : settings.UniFi is { } old ? Unprotect(old.ProtectedKey) : null;
        if (key is null) return (false, "Paste the API key from UniFi Network (Settings, Control Plane, Integrations).");
        if (key.Length > 200 || key.Any(char.IsWhiteSpace)) return (false, "That doesn't look like a UniFi API key.");
        var url2 = uri.ToString().TrimEnd('/');
        // The certificate is remembered afresh when the address changes or a new key is entered.
        var keep = settings.UniFi is { } same && same.Url == url2 && apiKey is not { Length: > 0 } ? same.Fingerprint : null;
        var result = await unifi.FetchAsync(url2, site?.Trim(), key, keep, ct);
        if (result.Error is not null) return (false, result.Error);
        var cleanSite = site?.Trim() is { Length: > 0 } s ? (s.Length > 64 ? s[..64] : s) : null;
        store.SaveDiscoverySettings(settings with
        {
            UniFi = new UniFiSettings(url2, cleanSite, _keys.Protect(key), result.Fingerprint, time.GetUtcNow(), $"Read {result.Clients!.Count} clients", result.Clients.Count),
        });
        return (true, $"Connected. The controller has {result.Clients.Count} clients; they're added to the next scan.");
    }

    public void RemoveUniFi() => store.SaveDiscoverySettings(store.GetDiscoverySettings() with { UniFi = null });

    private async Task<UniFiResult?> ReadUniFiAsync(UniFiSettings u, CancellationToken ct)
    {
        if (Unprotect(u.ProtectedKey) is not { } key) return new UniFiResult(null, null, "The UniFi API key can't be read any more (the server's keys changed). Enter it again.");
        try { return await unifi.FetchAsync(u.Url, u.Site, key, u.Fingerprint, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new UniFiResult(null, null, $"UniFi: {ex.Message}"); }
    }

    private void SaveUniFiResult(UniFiSettings u, string result, int? clients)
    {
        var s = store.GetDiscoverySettings();
        if (s.UniFi?.Url != u.Url) return;
        store.SaveDiscoverySettings(s with { UniFi = s.UniFi with { CheckedAt = time.GetUtcNow(), Result = result.Length > 300 ? result[..300] : result, Clients = clients ?? s.UniFi.Clients } });
    }

    private string? Unprotect(string data)
    {
        try { return _keys.Unprotect(data); }
        catch (CryptographicException) { return null; }
    }

    // ---------- A PC scans its own network ----------

    private sealed class PcJob
    {
        public required Guid Id { get; init; }
        public required string Token { get; init; }
        public required Guid DeviceId { get; init; }
        public required string Hostname { get; init; }
        public required string Actor { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public Guid CommandId { get; set; }
        public string Step { get; set; } = "sent";
        public string? Message { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public bool Finished => Step is "done" or "failed";
    }

    private readonly ConcurrentDictionary<Guid, PcJob> _pcJobs = new();

    /// <summary>Sends a Windows PC a script that scans its own network and sends back what it finds.</summary>
    public (PcScanView? Job, string? Error) StartPcScan(Guid deviceId, string actor)
    {
        if (store.GetDevice(deviceId) is not { } detail || detail.Device.Revoked) return (null, "That PC isn't in DeviceHaven.");
        var pc = detail.Device;
        if (!pc.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return (null, $"{pc.DisplayName ?? pc.Hostname} isn't a Windows PC.");
        if (store.ScriptsAllowed(deviceId) == false) return (null, $"Scripts are turned off on {pc.DisplayName ?? pc.Hostname}, so it can't scan.");
        if (_pcJobs.Values.FirstOrDefault(j => !j.Finished && j.DeviceId == deviceId) is { } running) return (View(running), null);
        var job = new PcJob
        {
            Id = Guid.NewGuid(), Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), DeviceId = deviceId,
            Hostname = pc.DisplayName ?? pc.Hostname, Actor = actor, StartedAt = time.GetUtcNow(),
        };
        _pcJobs[job.Id] = job;
        job.CommandId = store.CreateCommand(deviceId, CommandKinds.RunScript,
            JsonSerializer.Serialize(new ScriptPayload("Scan this PC's network for DeviceHaven", PcScript(job), 900), ProtocolJson.Default.ScriptPayload), actor);
        store.Audit(actor, "discovery.pc_scan", job.Hostname, "scan its own network");
        return (View(job), null);
    }

    public IReadOnlyList<PcScanView> ListPcScans()
    {
        var now = time.GetUtcNow();
        foreach (var job in _pcJobs.Values)
        {
            if (job.Finished && now - job.FinishedAt > TimeSpan.FromDays(1)) { _pcJobs.TryRemove(job.Id, out _); continue; }
            if (job.Finished || store.GetCommand(job.CommandId) is not { } command) continue;
            if (command.Status is "failed" or "expired" or "cancelled")
                Finish(job, "failed", Tail(command.Result ?? command.Output) ?? $"The scan on {job.Hostname} stopped ({command.Status}).");
            else if (command.Status == "done" && now - (command.CompletedAt ?? now) > TimeSpan.FromMinutes(2))
                Finish(job, "failed", $"The script on {job.Hostname} finished but sent nothing back.");
        }
        return _pcJobs.Values.OrderByDescending(j => j.StartedAt).Select(View).ToList();
    }

    /// <summary>What the PC found. Only its own (private, at most /22) networks are accepted, and only addresses in them.</summary>
    public (int Status, string? Error) ReceivePcScan(Guid id, string? token, PcScanReport report)
    {
        if (!_pcJobs.TryGetValue(id, out var job) || job.Finished || token is not { Length: 64 }
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token.ToUpperInvariant()), Encoding.ASCII.GetBytes(job.Token)))
            return (404, "No such scan.");
        if (report.Error is { Length: > 0 } failed) { Finish(job, "failed", failed.Length > 300 ? failed[..300] : failed); return (204, null); }
        var (ranges, error) = Ipv4Range.ParseList(report.Networks);
        if (error is not null || ranges.Count == 0) { Finish(job, "failed", error ?? "The PC found no network it could scan."); return (400, error ?? "No networks."); }
        var hosts = (report.Hosts ?? []).Take(Ipv4Range.MaxAddresses)
            .Where(h => IPAddress.TryParse(h.Ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && ranges.Any(r => r.Contains(a)))
            .GroupBy(h => IPAddress.Parse(h.Ip!).ToString()).Select(g => g.First()).ToList();
        var found = hosts.Select(h =>
        {
            var ip = IPAddress.Parse(h.Ip!).ToString();
            var mac = DeviceKinds.Mac(h.Mac);
            var ports = (h.Ports ?? []).Where(DeviceKinds.Ports.Contains).Distinct().ToList();
            var name = h.Name?.Trim() is { Length: > 0 and <= 200 } n && !IPAddress.TryParse(n, out _) ? n : null;
            return new DiscoveryFound(ip, mac, name, ports, vendors.Lookup(mac));
        }).ToList();
        var fresh = Record(found, ip => $"{ranges.First(r => r.Contains(IPAddress.Parse(ip)))} via {job.Hostname}");
        Finish(job, "done", $"Found {found.Count} on {string.Join(", ", ranges)} ({fresh} new)");
        store.Audit(job.Actor, "discovery.scanned", $"{string.Join(", ", ranges)} via {job.Hostname}", $"{found.Count} found, {fresh} new");
        return (204, null);
    }

    private void Finish(PcJob job, string step, string? message)
    {
        job.Step = step;
        job.Message = message;
        job.FinishedAt = time.GetUtcNow();
    }

    private static PcScanView View(PcJob j) => new(j.Id, j.DeviceId, j.Hostname, j.Step, j.Message, j.StartedAt, j.FinishedAt);

    private static string? Tail(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim().Split('\n').Last().Trim() is { Length: > 0 } last ? (last.Length > 300 ? last[..300] : last) : null;

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// The script the PC runs (Windows PowerShell 5.1). It scans only its own networks (a /24 around it when its
    /// network is bigger than a /22) and talks to DeviceHaven only over DeviceHaven's own certificate.
    /// </summary>
    private string PcScript(PcJob job)
    {
        var servers = string.Join(", ", addresses.ForAgents().Select(a => Q(a.TrimEnd('/'))));
        var ports = string.Join(", ", DeviceKinds.Ports);
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $servers = @({{servers}})
            $job = {{Q(job.Id.ToString())}}
            $token = {{Q(job.Token)}}
            $ports = @({{ports}})
            [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
            if (-not ('DeviceHavenPin' -as [type])) {
            Add-Type -TypeDefinition @'
            using System;
            using System.Net.Security;
            using System.Security.Cryptography;
            using System.Security.Cryptography.X509Certificates;
            public static class DeviceHavenPin {
              public static string Fingerprint;
              public static bool Check(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors) {
                if (certificate == null) return false;
                using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(certificate.GetRawCertData())).Replace("-", "") == Fingerprint;
              }
            }
            '@
            }
            [DeviceHavenPin]::Fingerprint = {{Q(certs.Fingerprint)}}
            $pin = [Delegate]::CreateDelegate([Net.Security.RemoteCertificateValidationCallback], [DeviceHavenPin].GetMethod('Check'))

            function Send-Report($body) {
              $bytes = [Text.Encoding]::UTF8.GetBytes($body)
              $last = $null
              foreach ($s in $servers) {
                try {
                  $req = [Net.HttpWebRequest]::Create("$s/api/agent/discovery/jobs/$job/results")
                  $req.Method = 'POST'
                  $req.ServerCertificateValidationCallback = $pin
                  $req.Headers.Add('X-Job-Token', $token)
                  $req.ContentType = 'application/json'
                  $req.Timeout = 60000
                  $req.ContentLength = $bytes.Length
                  $up = $req.GetRequestStream(); try { $up.Write($bytes, 0, $bytes.Length) } finally { $up.Dispose() }
                  $res = $req.GetResponse(); $res.Dispose()
                  return
                } catch { $last = $_.Exception.Message }
              }
              throw "Couldn't reach DeviceHaven: $last"
            }

            function To-Long($ip) { $b = ([Net.IPAddress]$ip).GetAddressBytes(); return [long]$b[0] * 16777216 + [long]$b[1] * 65536 + [long]$b[2] * 256 + [long]$b[3] }
            function To-Ip($n) { return '{0}.{1}.{2}.{3}' -f [math]::Floor($n / 16777216), ([math]::Floor($n / 65536) % 256), ([math]::Floor($n / 256) % 256), ($n % 256) }
            function Is-Private($ip) { $b = ([Net.IPAddress]$ip).GetAddressBytes(); return ($b[0] -eq 10) -or ($b[0] -eq 172 -and $b[1] -ge 16 -and $b[1] -le 31) -or ($b[0] -eq 192 -and $b[1] -eq 168) }

            try {
              # This PC's own networks, at most two, each kept to a /22 or smaller.
              $nets = @()
              $targets = New-Object System.Collections.Generic.List[string]
              $mine = @()
              foreach ($a in @(Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.PrefixOrigin -in 'Dhcp', 'Manual' -and (Is-Private $_.IPAddress) })) {
                if ($nets.Count -ge 2) { break }
                $mine += $a.IPAddress
                $prefix = [int]$a.PrefixLength
                if ($prefix -lt 22) { $prefix = 24 }
                $size = [long][math]::Pow(2, 32 - $prefix)
                $start = (To-Long $a.IPAddress) - ((To-Long $a.IPAddress) % $size)
                $net = "$(To-Ip $start)/$prefix"
                if ($nets -contains $net) { continue }
                $nets += $net
                $first = if ($prefix -le 30) { 1 } else { 0 }
                $last = if ($prefix -le 30) { $size - 2 } else { $size - 1 }
                for ($i = $first; $i -le $last; $i++) { $targets.Add((To-Ip ($start + $i))) }
              }
              if ($nets.Count -eq 0) { throw 'This PC has no private network address to scan from.' }

              $found = @{}
              # Ping everything, 64 at a time.
              for ($i = 0; $i -lt $targets.Count; $i += 64) {
                $batch = @($targets[$i..([math]::Min($i + 63, $targets.Count - 1))])
                $pings = foreach ($t in $batch) { $p = New-Object Net.NetworkInformation.Ping; [pscustomobject]@{ Ip = $t; Task = $p.SendPingAsync($t, 800) } }
                foreach ($p in $pings) { try { if ($p.Task.GetAwaiter().GetResult().Status -eq 'Success') { $found[$p.Ip] = New-Object System.Collections.Generic.List[int] } } catch { } }
              }
              # Try each port on every address (firewalls often drop pings), 256 connections at a time.
              $pairs = New-Object System.Collections.Generic.List[object]
              foreach ($t in $targets) { foreach ($port in $ports) { $pairs.Add(@($t, $port)) } }
              for ($i = 0; $i -lt $pairs.Count; $i += 256) {
                $batch = @($pairs[$i..([math]::Min($i + 255, $pairs.Count - 1))])
                $tries = foreach ($pp in $batch) { $c = New-Object Net.Sockets.TcpClient; [pscustomobject]@{ Ip = $pp[0]; Port = $pp[1]; Client = $c; Task = $c.ConnectAsync($pp[0], $pp[1]) } }
                try { [void][Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($tries | ForEach-Object { $_.Task }), 800) } catch { }
                foreach ($t in $tries) {
                  if ($t.Task.Status -eq 'RanToCompletion' -and $t.Client.Connected) {
                    if (-not $found.ContainsKey($t.Ip)) { $found[$t.Ip] = New-Object System.Collections.Generic.List[int] }
                    $found[$t.Ip].Add($t.Port)
                  }
                  $t.Client.Dispose()
                }
              }
              # Network cards from this PC's neighbour table; anything in it answered.
              $macs = @{}
              foreach ($n in @(Get-NetNeighbor -AddressFamily IPv4 -ErrorAction SilentlyContinue | Where-Object { $_.State -in 'Reachable', 'Stale', 'Delay', 'Probe', 'Permanent' })) {
                if ($targets.Contains($n.IPAddress) -and $n.LinkLayerAddress -and $n.LinkLayerAddress -notmatch '^(00-?){5}00$|^(FF-?){5}FF$') {
                  $macs[$n.IPAddress] = $n.LinkLayerAddress
                  if (-not $found.ContainsKey($n.IPAddress)) { $found[$n.IPAddress] = New-Object System.Collections.Generic.List[int] }
                }
              }
              foreach ($m in $mine) { $found.Remove($m) }
              # Names, 32 at a time.
              $names = @{}
              $ips = @($found.Keys)
              for ($i = 0; $i -lt $ips.Count; $i += 32) {
                $batch = @($ips[$i..([math]::Min($i + 31, $ips.Count - 1))])
                $looks = foreach ($ip in $batch) { [pscustomobject]@{ Ip = $ip; Task = [Net.Dns]::GetHostEntryAsync($ip) } }
                try { [void][Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($looks | ForEach-Object { $_.Task }), 2000) } catch { }
                foreach ($l in $looks) { if ($l.Task.Status -eq 'RanToCompletion' -and $l.Task.Result.HostName -ne $l.Ip) { $names[$l.Ip] = $l.Task.Result.HostName } }
              }
              $hosts = @(foreach ($ip in $found.Keys) { @{ ip = $ip; mac = $macs[$ip]; name = $names[$ip]; ports = @($found[$ip]) } })
              Send-Report (ConvertTo-Json -InputObject @{ networks = @($nets); hosts = $hosts } -Depth 4 -Compress)
              "Scanned $($nets -join ', '): found $($found.Count)."
            } catch {
              $message = $_.Exception.Message
              try { Send-Report (ConvertTo-Json -InputObject @{ networks = @(); hosts = @(); error = $message } -Compress) } catch { }
              throw
            }
            """;
    }
}
