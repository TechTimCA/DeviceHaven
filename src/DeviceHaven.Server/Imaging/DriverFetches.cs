using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeviceHaven.Server.Data;
using DeviceHaven.Server.Security;
using DeviceHaven.Shared;

namespace DeviceHaven.Server.Imaging;

/// <summary>Where a "get this pack" job has got to.</summary>
public sealed record DriverFetchView(Guid Id, string Vendor, string Model, Guid DeviceId, string Hostname, string Step, string? Message, int? Percent,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, Guid? DriverId, string Url);

/// <summary>What the PC fetching a pack reports as it goes.</summary>
public sealed record DriverFetchProgress(string? Step, string? Message, int? Percent);

/// <summary>
/// Gets a PC maker's driver pack onto the server. The server doesn't download 2 GB installers itself or run them:
/// a Windows PC with the agent does, checks the download against the catalog's SHA-256, unpacks it with the maker's
/// own extractor, zips the driver folders and sends the ZIP back, with a token good for that one job.
/// </summary>
public sealed class DriverFetches(Store store, ImagingFiles files, ServerAddresses addresses, CertificateProvider certs, TimeProvider time)
{
    public const long MaxBytes = 4L * 1024 * 1024 * 1024;
    public static readonly string[] Steps = ["sent", "downloading", "checking", "extracting", "zipping", "uploading", "done", "failed"];
    private static readonly TimeSpan Forget = TimeSpan.FromDays(2);

    private sealed class Job
    {
        public required Guid Id { get; init; }
        public required string Token { get; init; }
        public required Guid DeviceId { get; init; }
        public required string Hostname { get; init; }
        public required VendorPack Pack { get; init; }
        public required string Actor { get; init; }
        public required DateTimeOffset StartedAt { get; init; }
        public Guid CommandId { get; set; }
        public string Step { get; set; } = "sent";
        public string? Message { get; set; }
        public int? Percent { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public Guid? DriverId { get; set; }
        public bool Finished => Step is "done" or "failed";
    }

    private readonly ConcurrentDictionary<Guid, Job> _jobs = new();

    /// <summary>Sends the PC a script that fetches the pack. Returns why it can't, or the job.</summary>
    public (DriverFetchView? Job, string? Error) Start(Guid deviceId, VendorPack pack, string actor)
    {
        if (store.GetDevice(deviceId) is not { } detail || detail.Device.Revoked) return (null, "That PC isn't in DeviceHaven.");
        if (!detail.Device.OsName.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return (null, $"{detail.Device.Hostname} isn't a Windows PC; the makers' packs unpack only on Windows.");
        if (store.ScriptsAllowed(deviceId) == false) return (null, $"Scripts are turned off on {detail.Device.Hostname}, so it can't fetch packs.");
        if (_jobs.Values.FirstOrDefault(j => !j.Finished && j.Pack.Url == pack.Url) is { } running) return (View(running), null);
        var job = new Job
        {
            Id = Guid.NewGuid(), Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)), DeviceId = deviceId, Hostname = detail.Device.Hostname,
            Pack = pack, Actor = actor, StartedAt = time.GetUtcNow(),
        };
        _jobs[job.Id] = job;
        var title = $"Get the {pack.Vendor} driver pack for {pack.Model}";
        job.CommandId = store.CreateCommand(deviceId, CommandKinds.RunScript,
            JsonSerializer.Serialize(new ScriptPayload(title.Length > 100 ? title[..100] : title, Script(job), 3600), ProtocolJson.Default.ScriptPayload), actor);
        store.Audit(actor, "imaging.drivers_fetch", $"{pack.Vendor} {pack.Model}", $"{pack.Version} on {job.Hostname}");
        return (View(job), null);
    }

    /// <summary>Recent jobs, newest first; a job whose script has ended without sending anything shows as failed.</summary>
    public IReadOnlyList<DriverFetchView> List()
    {
        var now = time.GetUtcNow();
        foreach (var job in _jobs.Values)
        {
            if (job.Finished && now - job.FinishedAt > Forget) { _jobs.TryRemove(job.Id, out _); continue; }
            if (job.Finished || store.GetCommand(job.CommandId) is not { } command) continue;
            if (command.Status is "failed" or "expired" or "cancelled")
                Finish(job, "failed", job.Message is { Length: > 0 } m && job.Step == "failed" ? m : Tail(command.Result ?? command.Output) ?? $"The script on {job.Hostname} stopped ({command.Status}).");
            else if (command.Status == "done" && now - (command.CompletedAt ?? now) > TimeSpan.FromMinutes(2))
                Finish(job, "failed", $"The script on {job.Hostname} finished but no pack arrived.");
        }
        return _jobs.Values.OrderByDescending(j => j.StartedAt).Select(View).ToList();
    }

    /// <summary>The job, if the token is its own and it's still going.</summary>
    private Job? Running(Guid id, string? token) =>
        _jobs.TryGetValue(id, out var job) && !job.Finished && token is { Length: 64 }
        && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token.ToUpperInvariant()), Encoding.ASCII.GetBytes(job.Token)) ? job : null;

    public bool Progress(Guid id, string? token, DriverFetchProgress p)
    {
        if (Running(id, token) is not { } job) return false;
        var step = Steps.Contains(p.Step) && p.Step != "done" ? p.Step! : job.Step;
        var message = p.Message is { Length: > 0 } m ? (m.Length > 500 ? m[..500] : m) : null;
        if (step == "failed") { Finish(job, "failed", message ?? "The PC couldn't get the pack."); return true; }
        job.Step = step;
        job.Message = message;
        job.Percent = p.Percent is { } pc ? Math.Clamp(pc, 0, 100) : null;
        return true;
    }

    /// <summary>The ZIP the PC made. Kept only if it has drivers in it; older packs from the maker for the same model then go.</summary>
    public async Task<(DriverPack? Pack, int Status, string? Error)> ReceiveAsync(Guid id, string? token, Stream body, CancellationToken ct)
    {
        if (Running(id, token) is not { } job) return (null, 404, "No such job.");
        job.Step = "uploading";
        var driverId = Guid.NewGuid();
        var path = files.DriverPath(driverId);
        var (sha, size, problem) = await ImagingFiles.ReceiveAsync(body, path, MaxBytes, ct);
        if (problem is not null) { Finish(job, "failed", problem); return (null, 400, problem); }
        int infs;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            infs = zip.Entries.Count(e => e.Name.EndsWith(".inf", StringComparison.OrdinalIgnoreCase));
        }
        catch (InvalidDataException) { infs = 0; }
        if (infs == 0)
        {
            ImagingFiles.Delete(path);
            Finish(job, "failed", "The ZIP from the PC has no drivers in it.");
            return (null, 400, "No .inf files in the ZIP.");
        }

        var p = job.Pack;
        var name = $"{p.Vendor} {p.Model}";
        var pack = new DriverPack(driverId, name.Length > 100 ? name[..100] : name, $"{p.Vendor}-{p.Version}.zip".Replace(' ', '-'), size, sha!, time.GetUtcNow(), job.Actor,
            p.MatchModels.Take(50).ToList(), new DriverSource(p.Vendor, p.Model, p.Version, p.Released, p.Url, p.Os));
        store.AddDriverPack(pack);
        // The older pack for the same model from the same maker goes, unless an image was built with it.
        var inImages = store.ListImages().SelectMany(i => i.Settings.DriverIds).ToHashSet();
        foreach (var old in store.ListDriverPacks().Where(d => d.Id != driverId && d.Source?.Vendor == p.Vendor && !inImages.Contains(d.Id)
            && (d.Models ?? []).Intersect(p.MatchModels, StringComparer.OrdinalIgnoreCase).Any()))
        {
            store.DeleteDriverPack(old.Id);
            ImagingFiles.Delete(files.DriverPath(old.Id));
        }
        job.DriverId = driverId;
        Finish(job, "done", $"{infs} drivers, {size / (1024 * 1024)} MB");
        store.Audit(job.Actor, "imaging.drivers_added", name, $"{p.Vendor} {p.Version} ({p.Os}), fetched by {job.Hostname}, SHA-256 {sha}");
        return (store.ListDriverPacks().First(d => d.Id == driverId), 200, null);
    }

    private void Finish(Job job, string step, string? message)
    {
        job.Step = step;
        job.Message = message;
        job.Percent = null;
        job.FinishedAt = time.GetUtcNow();
    }

    private static string? Tail(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim().Split('\n').Last().Trim() is { Length: > 0 } last ? (last.Length > 300 ? last[..300] : last) : null;

    private static DriverFetchView View(Job j) =>
        new(j.Id, j.Pack.Vendor, j.Pack.Model, j.DeviceId, j.Hostname, j.Step, j.Message, j.Percent, j.StartedAt, j.FinishedAt, j.DriverId, j.Pack.Url);

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>
    /// The script the PC runs. Talks to DeviceHaven only over its own certificate (pinned by fingerprint), and to the
    /// maker only over HTTPS; the download must match the catalog's SHA-256 before anything in it runs.
    /// </summary>
    private string Script(Job job)
    {
        var p = job.Pack;
        var servers = string.Join(", ", addresses.ForAgents().Select(a => Q(a.TrimEnd('/'))));
        return $$"""
            $ErrorActionPreference = 'Stop'
            $ProgressPreference = 'SilentlyContinue'
            $servers = @({{servers}})
            $job = {{Q(job.Id.ToString())}}
            $token = {{Q(job.Token)}}
            $url = {{Q(p.Url)}}
            $sha = {{Q(p.Sha256.ToUpperInvariant())}}
            $vendor = {{Q(p.Vendor)}}
            $format = {{Q(p.Format)}}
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
            $script:server = $null

            function Send-ToServer($method, $path, $contentType, $bodyFile, $bodyText) {
              $targets = if ($script:server) { @($script:server) } else { $servers }
              $last = $null
              foreach ($s in $targets) {
                try {
                  $req = [Net.HttpWebRequest]::Create("$s/api/agent/imaging/driver-jobs/$job/$path")
                  $req.Method = $method
                  $req.ServerCertificateValidationCallback = $pin
                  $req.Headers.Add('X-Job-Token', $token)
                  $req.ContentType = $contentType
                  $req.Timeout = 900000
                  $req.ReadWriteTimeout = 900000
                  if ($bodyFile) {
                    $req.AllowWriteStreamBuffering = $false
                    $req.ContentLength = (Get-Item $bodyFile).Length
                    $in = [IO.File]::OpenRead($bodyFile)
                    try { $up = $req.GetRequestStream(); try { $in.CopyTo($up, 1MB) } finally { $up.Dispose() } } finally { $in.Dispose() }
                  } else {
                    $bytes = [Text.Encoding]::UTF8.GetBytes($bodyText)
                    $req.ContentLength = $bytes.Length
                    $up = $req.GetRequestStream(); try { $up.Write($bytes, 0, $bytes.Length) } finally { $up.Dispose() }
                  }
                  $res = $req.GetResponse(); $res.Dispose()
                  $script:server = $s
                  return
                } catch { $last = $_.Exception.Message }
              }
              throw "Couldn't reach DeviceHaven: $last"
            }

            function Report($step, $text, $percent) {
              $body = @{ step = $step; message = $text; percent = $percent } | ConvertTo-Json -Compress
              try { Send-ToServer 'POST' 'progress' 'application/json' $null $body } catch { Write-Output $_.Exception.Message }
            }

            $work = Join-Path $env:ProgramData "DeviceHaven\DriverPacks\$job"
            try {
              if (Test-Path $work) { Remove-Item $work -Recurse -Force }
              New-Item -ItemType Directory -Path $work -Force | Out-Null
              $free = (Get-PSDrive -Name $env:ProgramData.Substring(0, 1)).Free
              if ($free -lt 12GB) { throw "Only $([int]($free / 1GB)) GB free on $($env:ProgramData.Substring(0, 2)); a driver pack needs about 12 GB while it's unpacked." }

              $file = Join-Path $work "pack.$format"
              Report 'downloading' "Downloading from $vendor" 0
              $req = [Net.HttpWebRequest]::Create($url)
              $req.UserAgent = 'DeviceHaven'
              $req.Timeout = 60000
              $req.ReadWriteTimeout = 300000
              $res = $req.GetResponse()
              $total = $res.ContentLength
              $in = $res.GetResponseStream()
              $out = [IO.File]::Create($file)
              try {
                $buffer = New-Object byte[] 1048576
                $done = 0; $next = 0
                while (($n = $in.Read($buffer, 0, $buffer.Length)) -gt 0) {
                  $out.Write($buffer, 0, $n)
                  $done += $n
                  if ($total -gt 0 -and $done -ge $next) {
                    Report 'downloading' "Downloading from $vendor" ([int](100 * $done / $total))
                    $next = $done + [Math]::Max([long]($total / 20), 1MB)
                  }
                }
              } finally { $out.Dispose(); $in.Dispose(); $res.Dispose() }

              Report 'checking' 'Checking the download against the catalog' $null
              if ((Get-FileHash -Path $file -Algorithm SHA256).Hash -ne $sha) { throw "The download from $vendor doesn't match the SHA-256 in $vendor's catalog, so it was thrown away." }

              Report 'extracting' 'Unpacking the drivers' $null
              $dir = Join-Path $work 'drivers'
              New-Item -ItemType Directory -Path $dir | Out-Null
              if ($format -eq 'cab') {
                & expand.exe -F:* $file $dir | Out-Null
                $code = $LASTEXITCODE
              } else {
                $arguments = switch ($vendor) {
                  'Dell' { "/s /e=`"$dir`"" }
                  'HP' { "/s /e /f `"$dir`"" }
                  'Lenovo' { "/VERYSILENT /SUPPRESSMSGBOXES /DIR=`"$dir`" /EXTRACT=YES" }
                }
                $process = Start-Process -FilePath $file -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
                $code = $process.ExitCode
              }
              $infs = @(Get-ChildItem -Path $dir -Recurse -Filter *.inf -File -ErrorAction SilentlyContinue).Count
              if ($infs -eq 0) { throw "Unpacking the $vendor pack gave no drivers (exit code $code)." }
              Remove-Item $file -Force

              Report 'zipping' "Zipping $infs drivers" $null
              Add-Type -AssemblyName System.IO.Compression.FileSystem
              $zip = Join-Path $work 'drivers.zip'
              [IO.Compression.ZipFile]::CreateFromDirectory($dir, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
              Remove-Item $dir -Recurse -Force

              Report 'uploading' 'Sending the pack to DeviceHaven' $null
              Send-ToServer 'PUT' 'pack' 'application/zip' $zip $null
              "Sent the $vendor pack ($infs drivers) to DeviceHaven."
            } catch {
              Report 'failed' $_.Exception.Message $null
              throw
            } finally {
              Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
            }
            """;
    }
}
