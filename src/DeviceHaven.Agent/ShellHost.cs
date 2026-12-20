using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using DeviceHaven.Shared;

namespace DeviceHaven.Agent;

/// <summary>
/// A live PowerShell and file browser for the console, run by the agent's own service (as SYSTEM,
/// like scripts). It joins the server's relay with the PC's device token and the session's
/// one-time token, so the PC never opens a port. See <see cref="ShellProtocol"/> for the messages.
/// </summary>
public sealed class ShellHost(Func<ShellPayload, CancellationToken, Task<WebSocket>> connect, Func<IShellProcess> newShell, ILogger log)
{
    public const int MaxSessions = 3;
    private static int _running;

    /// <summary>The real thing: connects to this agent's server, and runs Windows PowerShell (bash on Linux).</summary>
    public static ShellHost ForAgent(AgentStore store, ILogger log) => new(async (payload, ct) =>
    {
        var config = store.LoadConfig();
        var url = store.ReadState().ActiveServerUrl ?? config.ServerUrl!;
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {store.LoadToken()}");
        socket.Options.SetRequestHeader("X-Remote-Token", payload.Token);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        var fingerprint = config.Fingerprint!;
        socket.Options.RemoteCertificateValidationCallback = (_, cert, _, _) => Fingerprint.Matches(cert, fingerprint);
        var uri = new UriBuilder(url) { Scheme = "wss", Path = $"/api/agent/remote/{payload.SessionId}" }.Uri;
        await socket.ConnectAsync(uri, ct).ConfigureAwait(false);
        return socket;
    }, () => OperatingSystem.IsWindows() ? new PowerShellProcess(log) : new Linux.BashShell(log), log);

    private static string ShellWord => OperatingSystem.IsWindows() ? "PowerShell" : "shell";

    public async Task<CommandResult> RunAsync(AgentCommand command, ShellPayload payload, CancellationToken ct)
    {
        var started = DateTimeOffset.UtcNow;
        if (Interlocked.Increment(ref _running) > MaxSessions)
        {
            Interlocked.Decrement(ref _running);
            return new CommandResult(command.Id, false, $"This computer already has {MaxSessions} {ShellWord} sessions open.", DateTimeOffset.UtcNow);
        }
        try
        {
            WebSocket socket;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                socket = await connect(payload, limit.Token).ConfigureAwait(false);
            }
            using (socket)
            await using (var session = new Session(socket, newShell, log))
            {
                log.LogInformation("PowerShell session {Session} for {Admin} started", payload.SessionId, payload.Admin);
                await session.RunAsync(ct).ConfigureAwait(false);
            }
            var minutes = Math.Max(1, (int)Math.Round((DateTimeOffset.UtcNow - started).TotalMinutes));
            log.LogInformation("PowerShell session {Session} ended", payload.SessionId);
            return new CommandResult(command.Id, true, $"{(OperatingSystem.IsWindows() ? "PowerShell" : "Shell")} session ended after {minutes} min", DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or HttpRequestException)
        {
            return new CommandResult(command.Id, false, $"Couldn't join the session: {ex.Message}", DateTimeOffset.UtcNow);
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    /// <summary>One console connected to one PowerShell, plus the files it's sending and receiving.</summary>
    private sealed class Session(WebSocket socket, Func<IShellProcess> newShell, ILogger log) : IAsyncDisposable
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly CancellationTokenSource _end = new();
        // Output, errors, notes and "ready" all go through one queue, so the console sees them in order.
        private const int Out = 0, Err = 1, ReadyKind = 2, Note = 3;
        private readonly Channel<(int Kind, string Text)> _output = Channel.CreateUnbounded<(int, string)>(new UnboundedChannelOptions { SingleReader = true });
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _downloads = new();
        private readonly Dictionary<int, Upload> _uploads = [];
        private IShellProcess? _shell;

        private sealed record Upload(FileStream Stream, string TempPath, string FinalPath, long Size, bool Overwrite)
        {
            public long Received { get; set; }
        }

        public async Task RunAsync(CancellationToken ct)
        {
            using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, _end.Token);
            var token = link.Token;
            var pump = Task.Run(() => PumpOutputAsync(token), CancellationToken.None);
            StartShell();
            try { await ReceiveLoopAsync(token).ConfigureAwait(false); }
            // A dropped connection can surface as any of these, depending on how it dropped; all of them end the session.
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
            await _end.CancelAsync().ConfigureAwait(false);
            _output.Writer.TryComplete();
            try { await pump.ConfigureAwait(false); } catch (OperationCanceledException) { }
            if (socket.State == WebSocketState.Open)
            {
                try
                {
                    using var t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "ended", t.Token).ConfigureAwait(false);
                }
                // The console may hang up between the state check and the close; that's the same ending, not an error.
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException) { }
            }
        }

        private void StartShell()
        {
            var shell = newShell();
            shell.Output += (text, error) => _output.Writer.TryWrite((error ? Err : Out, text));
            shell.Ready += cwd => _output.Writer.TryWrite((ReadyKind, cwd));
            shell.Exited += () =>
            {
                if (_end.IsCancellationRequested || !ReferenceEquals(_shell, shell)) return;
                _output.Writer.TryWrite((Note, $"{shell.Name} closed. Started a new one."));
                StartShell();
            };
            _shell = shell;
            try { shell.Start(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
            {
                _output.Writer.TryWrite((Note, $"{shell.Name} couldn't start: {ex.Message}"));
            }
        }

        /// <summary>Sends output in batches, so a command that prints thousands of lines doesn't send thousands of messages.</summary>
        private async Task PumpOutputAsync(CancellationToken ct)
        {
            var text = new StringBuilder();
            while (await _output.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                if (!_output.Reader.TryPeek(out var first)) continue;
                if (first.Kind is ReadyKind or Note)
                {
                    _output.Reader.TryRead(out first);
                    var t = first.Kind == ReadyKind ? "ready" : "note";
                    var value = first.Text;
                    await SendJsonAsync(w => { w.WriteString("t", t); w.WriteString(t == "ready" ? "cwd" : "s", value); }).ConfigureAwait(false);
                    continue;
                }
                text.Clear();
                while (text.Length < 48_000 && _output.Reader.TryPeek(out var next) && next.Kind == first.Kind)
                {
                    _output.Reader.TryRead(out next);
                    if (text.Length > 0) text.Append('\n');
                    text.Append(next.Text);
                }
                var s = text.ToString();
                var e = first.Kind == Err;
                await SendJsonAsync(w => { w.WriteString("t", "out"); w.WriteString("s", s); w.WriteBoolean("err", e); }).ConfigureAwait(false);
                if (!_output.Reader.TryPeek(out _)) await Task.Delay(15, ct).ConfigureAwait(false);   // lets a few more lines gather
            }
        }

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                message.SetLength(0);
                WebSocketReceiveResult r;
                do
                {
                    r = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, r.Count);
                }
                while (!r.EndOfMessage && message.Length < 65_536);
                if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage) continue;
                try
                {
                    using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                    await HandleAsync(doc.RootElement, ct).ConfigureAwait(false);
                }
                catch (JsonException) { }
            }
        }

        private async Task HandleAsync(JsonElement m, CancellationToken ct)
        {
            if (m.ValueKind != JsonValueKind.Object) return;
            var kind = Str(m, "t");
            var id = m.TryGetProperty("id", out var i) && i.TryGetInt32(out var n) ? n : 0;
            try
            {
                switch (kind)
                {
                    case "cmd":
                        if (Str(m, "s") is { Length: > 0 and <= 60_000 } text) _shell?.Run(text);
                        break;
                    case "stop":
                        var old = _shell;
                        _shell = null;
                        if (old is not null) await old.DisposeAsync().ConfigureAwait(false);
                        _output.Writer.TryWrite((Note, OperatingSystem.IsWindows() ? "Stopped. This is a new PowerShell: variables and the current folder were reset." : "Stopped. This is a new shell: variables and the current folder were reset."));
                        StartShell();
                        break;
                    case "ls":
                        await ListAsync(id, Str(m, "path") ?? "").ConfigureAwait(false);
                        break;
                    case "get":
                        var path = FullPath(Str(m, "path"));
                        var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        _downloads[id] = cancel;
                        _ = Task.Run(async () =>
                        {
                            try { await DownloadAsync(id, path, cancel.Token).ConfigureAwait(false); }
                            catch (OperationCanceledException) { }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { await ErrorAsync(id, ex.Message).ConfigureAwait(false); }
                            finally { _downloads.TryRemove(id, out _); cancel.Dispose(); }
                        }, CancellationToken.None);
                        break;
                    case "cancel":
                        if (_downloads.TryGetValue(id, out var c)) await c.CancelAsync().ConfigureAwait(false);
                        if (_uploads.Remove(id, out var u)) DropUpload(u);
                        break;
                    case "put":
                        StartUpload(id, FullPath(Str(m, "path")), Str(m, "name"), m.TryGetProperty("size", out var z) && z.TryGetInt64(out var size) ? size : -1,
                            m.TryGetProperty("overwrite", out var o) && o.ValueKind == JsonValueKind.True);
                        break;
                    case "chunk":
                        if (!_uploads.TryGetValue(id, out var up) || Str(m, "d") is not { } data) break;
                        var bytes = Convert.FromBase64String(data);
                        up.Received += bytes.Length;
                        if (up.Received > up.Size) { _uploads.Remove(id); DropUpload(up); throw new IOException("The file was bigger than announced."); }
                        await up.Stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                        break;
                    case "putend":
                        if (!_uploads.Remove(id, out var done)) break;
                        await FinishUploadAsync(id, done).ConfigureAwait(false);
                        break;
                    case "mkdir":
                        var folder = FullPath(Str(m, "path"));
                        if (Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Something with that name is already there.");
                        Directory.CreateDirectory(folder);
                        await DoneAsync(id).ConfigureAwait(false);
                        break;
                    case "del":
                        var target = FullPath(Str(m, "path"));
                        if (Path.GetPathRoot(target) == target) throw new IOException("A whole drive can't be deleted.");
                        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                        else if (File.Exists(target)) File.Delete(target);
                        else throw new FileNotFoundException("It isn't there any more.");
                        await DoneAsync(id).ConfigureAwait(false);
                        break;
                    case "ren":
                        var from = FullPath(Str(m, "path"));
                        var to = Path.Combine(Path.GetDirectoryName(from) ?? throw new IOException("That can't be renamed."), SafeName(Str(m, "name")));
                        if (File.Exists(to) || Directory.Exists(to)) throw new IOException("Something with that name is already there.");
                        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
                        await DoneAsync(id).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or FormatException or NotSupportedException or System.Security.SecurityException)
            {
                await ErrorAsync(id, ex.Message).ConfigureAwait(false);
            }
        }

        private static string? Str(JsonElement m, string name) =>
            m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static string FullPath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new ArgumentException("That isn't a full path.");
            return Path.GetFullPath(path);
        }

        private static string SafeName(string? name)
        {
            name = name?.Trim();
            if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.IndexOfAny(['\\', '/', ':', '*', '?', '"', '<', '>', '|']) >= 0)
                throw new ArgumentException("That name can't be used for a file.");
            return name;
        }

        // ---------- Files ----------

        private async Task ListAsync(int id, string path)
        {
            if (string.IsNullOrWhiteSpace(path) && !OperatingSystem.IsWindows()) path = "/";   // one tree, no drive letters
            if (string.IsNullOrWhiteSpace(path))
            {
                var drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Network).ToList();
                await SendJsonAsync(w =>
                {
                    w.WriteString("t", "ls"); w.WriteNumber("id", id); w.WriteString("path", "");
                    w.WriteStartArray("entries");
                    foreach (var d in drives)
                    {
                        w.WriteStartObject();
                        w.WriteString("n", d.Name);
                        w.WriteBoolean("d", true);
                        w.WriteBoolean("drive", true);
                        try
                        {
                            w.WriteString("label", d.VolumeLabel);
                            w.WriteNumber("s", d.TotalSize);
                            w.WriteNumber("free", d.AvailableFreeSpace);
                        }
                        catch (IOException) { }
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                }).ConfigureAwait(false);
                return;
            }

            var full = FullPath(path);
            var dir = new DirectoryInfo(full);
            if (!dir.Exists) throw new DirectoryNotFoundException($"{full} isn't there.");
            var entries = new List<FileSystemInfo>();
            var truncated = false;
            foreach (var e in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                if (entries.Count >= ShellProtocol.MaxEntries) { truncated = true; break; }
                entries.Add(e);
            }
            entries.Sort((a, b) => a is DirectoryInfo == b is DirectoryInfo ? string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase) : a is DirectoryInfo ? -1 : 1);
            await SendJsonAsync(w =>
            {
                w.WriteString("t", "ls"); w.WriteNumber("id", id); w.WriteString("path", dir.FullName);
                if (dir.Parent is { } parent) w.WriteString("parent", parent.FullName);
                if (truncated) w.WriteBoolean("truncated", true);
                w.WriteStartArray("entries");
                foreach (var e in entries)
                {
                    w.WriteStartObject();
                    w.WriteString("n", e.Name);
                    w.WriteBoolean("d", e is DirectoryInfo);
                    try
                    {
                        if (e is FileInfo f) w.WriteNumber("s", f.Length);
                        w.WriteString("m", e.LastWriteTimeUtc.ToString("o", CultureInfo.InvariantCulture));
                        if (e.Attributes.HasFlag(FileAttributes.Hidden)) w.WriteBoolean("h", true);
                    }
                    catch (IOException) { }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }).ConfigureAwait(false);
        }

        private async Task DownloadAsync(int id, string path, CancellationToken ct)
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new FileNotFoundException($"{path} isn't there.");
            if (info.Length > ShellProtocol.MaxFileBytes) throw new IOException($"Files up to {ShellProtocol.MaxFileBytes / 1_073_741_824} GB can be downloaded.");
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true);
            await SendJsonAsync(w => { w.WriteString("t", "file"); w.WriteNumber("id", id); w.WriteString("name", info.Name); w.WriteNumber("size", stream.Length); }).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(ShellProtocol.FileChunkHeader + ShellProtocol.ChunkBytes);
            try
            {
                buffer[0] = ShellProtocol.FileChunk;
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(1), (uint)id);
                int read;
                while ((read = await stream.ReadAsync(buffer.AsMemory(ShellProtocol.FileChunkHeader, ShellProtocol.ChunkBytes), ct).ConfigureAwait(false)) > 0)
                {
                    await _send.WaitAsync(ct).ConfigureAwait(false);
                    try { await socket.SendAsync(buffer.AsMemory(0, ShellProtocol.FileChunkHeader + read), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false); }
                    finally { _send.Release(); }
                }
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            await SendJsonAsync(w => { w.WriteString("t", "fileend"); w.WriteNumber("id", id); }).ConfigureAwait(false);
        }

        private void StartUpload(int id, string folder, string? name, long size, bool overwrite)
        {
            if (size < 0 || size > ShellProtocol.MaxFileBytes) throw new IOException($"Files up to {ShellProtocol.MaxFileBytes / 1_073_741_824} GB can be sent.");
            if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"{folder} isn't there.");
            var final = Path.Combine(folder, SafeName(name));
            if (!overwrite && (File.Exists(final) || Directory.Exists(final))) throw new IOException($"{Path.GetFileName(final)} is already there.");
            var temp = final + $".{id}.dhpart";
            var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
            _uploads[id] = new Upload(stream, temp, final, size, overwrite);
        }

        private async Task FinishUploadAsync(int id, Upload u)
        {
            await u.Stream.DisposeAsync().ConfigureAwait(false);
            if (u.Received != u.Size)
            {
                TryDelete(u.TempPath);
                throw new IOException("The file didn't arrive in full. Try again.");
            }
            File.Move(u.TempPath, u.FinalPath, u.Overwrite);
            await DoneAsync(id).ConfigureAwait(false);
        }

        private static void DropUpload(Upload u)
        {
            u.Stream.Dispose();
            TryDelete(u.TempPath);
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private Task DoneAsync(int id) => SendJsonAsync(w => { w.WriteString("t", "done"); w.WriteNumber("id", id); });

        private Task ErrorAsync(int id, string message) => SendJsonAsync(w => { w.WriteString("t", "err"); w.WriteNumber("id", id); w.WriteString("s", message); });

        private async Task SendJsonAsync(Action<Utf8JsonWriter> write)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var w = new Utf8JsonWriter(buffer))
            {
                w.WriteStartObject();
                write(w);
                w.WriteEndObject();
            }
            if (socket.State != WebSocketState.Open) return;
            try
            {
                await _send.WaitAsync(_end.Token).ConfigureAwait(false);
                try { await socket.SendAsync(buffer.WrittenMemory, WebSocketMessageType.Text, true, _end.Token).ConfigureAwait(false); }
                finally { _send.Release(); }
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
                log.LogDebug("PowerShell session message not sent: {Message}", ex.Message);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _end.CancelAsync().ConfigureAwait(false);
            if (_shell is { } shell) { _shell = null; await shell.DisposeAsync().ConfigureAwait(false); }
            foreach (var c in _downloads.Values) { try { await c.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { } }
            foreach (var u in _uploads.Values) DropUpload(u);
            _uploads.Clear();
            _end.Dispose();
            _send.Dispose();
        }
    }
}

/// <summary>A shell that keeps its variables and current folder between commands.</summary>
public interface IShellProcess : IAsyncDisposable
{
    /// <summary>What to call it in notes: "PowerShell", "The shell".</summary>
    string Name => "PowerShell";

    /// <summary>A line of output (true for errors).</summary>
    event Action<string, bool>? Output;

    /// <summary>Ready for the next command, in this folder.</summary>
    event Action<string>? Ready;

    /// <summary>The shell ended by itself (someone typed exit).</summary>
    event Action? Exited;

    void Start();

    void Run(string text);
}

/// <summary>
/// Windows PowerShell 5.1, kept running between commands. Each command is sent as one line
/// (base64, so any text works and nothing is half-typed), dot-sourced so variables and the
/// folder carry over, with its output formatted as PowerShell would show it. Error lines are
/// marked, and a marker line after each command says it's finished and where it is.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PowerShellProcess(ILogger log) : IShellProcess
{
    private readonly string _marker = "\u0002DH" + Guid.NewGuid().ToString("N");
    private Process? _process;
    private bool _disposed;

    public event Action<string, bool>? Output;
    public event Action<string>? Ready;
    public event Action? Exited;

    public void Start()
    {
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo(powershell)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = Encoding.ASCII,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\",
        };
        foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "-" }) psi.ArgumentList.Add(a);
        var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            if (line.StartsWith(_marker, StringComparison.Ordinal)) Ready?.Invoke(line[(_marker.Length + 1)..]);
            else if (line.Length > 0 && line[0] == '\u0001') Output?.Invoke(line[1..], true);
            else Output?.Invoke(line, false);
        };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) Output?.Invoke(line, true); };
        process.Exited += (_, _) => { if (!_disposed) Exited?.Invoke(); };
        if (!process.Start()) throw new InvalidOperationException("PowerShell didn't start.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        Write("$ProgressPreference = 'SilentlyContinue'; [Console]::OutputEncoding = [Text.Encoding]::UTF8; " + Marker());
        log.LogDebug("PowerShell {Pid} started", process.Id);
    }

    private string Marker() => $"\"$([char]2)DH{_marker[3..]}|$((Get-Location).Path)\"";

    public void Run(string text)
    {
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        // Errors, warnings and everything else in the order they happen; error lines start with char 1.
        const string Mark = "ForEach-Object { if ($_ -is [System.Management.Automation.ErrorRecord]) { ($_ | Out-String -Width 160).TrimEnd() -split '\\r?\\n' | ForEach-Object { [string][char]1 + $_ } } " +
                            "elseif ($_ -is [System.Management.Automation.WarningRecord]) { [string][char]1 + 'WARNING: ' + $_.Message } else { $_ } }";
        Write($"try {{ . ([ScriptBlock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{b64}')))) *>&1 | {Mark} | Out-String -Stream -Width 160 }} " +
              $"catch {{ ($_ | Out-String -Width 160).TrimEnd() -split '\\r?\\n' | ForEach-Object {{ [string][char]1 + $_ }} }}; {Marker()}");
    }

    private void Write(string line)
    {
        if (_process is not { HasExited: false } p) return;
        p.StandardInput.WriteLine(line);
        p.StandardInput.Flush();
    }

    public ValueTask DisposeAsync()
    {
        _disposed = true;
        if (_process is { } p)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            p.Dispose();
            _process = null;
        }
        return ValueTask.CompletedTask;
    }
}
