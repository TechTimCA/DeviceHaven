using System.Text;
using System.Text.RegularExpressions;
using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// The shell script behind the one-line Linux install:
///   curl -fsSk --pinnedpubkey sha256//... https://server:8443/api/agent/install/linux.sh | $(command -v sudo) sh -s -- --code CODE
/// "$(command -v sudo)" is sudo where there is one and nothing where there isn't (Proxmox, containers: already root).
/// The pin makes curl refuse any server but this one, and the script checks the agent it downloads against
/// the checksum written into it, so nothing can be swapped on the way. Plain POSIX sh: works with bash, dash and busybox.
/// </summary>
public static partial class LinuxInstallScript
{
    public const string ServiceName = "devicehaven-agent";

    /// <summary>The curl line people paste on a Linux computer.</summary>
    public static string Command(string serverUrl, string pin, string code) =>
        $"curl -fsSk --pinnedpubkey {pin} {serverUrl.TrimEnd('/')}/api/agent/install/linux.sh | $(command -v sudo) sh -s -- --code {code}";

    /// <summary>The script, or null when the values aren't safe to write into it.</summary>
    public static string? Build(string serverUrl, string fingerprint, string pin, string version, IReadOnlyDictionary<string, string> sha256ByRuntime)
    {
        if (!SafeUrl().IsMatch(serverUrl) || !Hex().IsMatch(fingerprint) || !SafePin().IsMatch(pin) || !System.Version.TryParse(version, out _)) return null;
        var cases = new StringBuilder();
        foreach (var (runtime, sha) in sha256ByRuntime.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!AgentRuntimes.IsLinux(runtime) || !Hex().IsMatch(sha)) return null;
            cases.Append($"  {runtime}) SHA='{sha.ToLowerInvariant()}' ;;\n");
        }
        return Template
            .Replace("@@SERVER@@", serverUrl.TrimEnd('/'))
            .Replace("@@FINGERPRINT@@", fingerprint)
            .Replace("@@PIN@@", pin)
            .Replace("@@VERSION@@", version)
            .Replace("@@CASES@@", cases.ToString())
            .Replace("\r\n", "\n");
    }

    /// <summary>scheme://host[:port] from the address the script was fetched from, or null if it looks odd.</summary>
    public static string? ServerFrom(HttpRequest request)
    {
        var url = $"https://{request.Host.Value}";
        return SafeUrl().IsMatch(url) ? url : null;
    }

    [GeneratedRegex(@"^https://[A-Za-z0-9.\-\[\]:]{1,253}$")] internal static partial Regex SafeUrl();
    [GeneratedRegex(@"^[A-Fa-f0-9]{64}$")] internal static partial Regex Hex();
    [GeneratedRegex(@"^sha256//[A-Za-z0-9+/]{43}=$")] internal static partial Regex SafePin();

    private const string Template = """
        #!/bin/sh
        # DeviceHaven agent for Linux, from your DeviceHaven server.
        #   curl -fsSk --pinnedpubkey <pin> <server>/api/agent/install/linux.sh | sudo sh -s -- --code <enrolment code>
        # Options: --code CODE (needed the first time), --allow-scripts 0|1 (1 lets the console run scripts and remote tools).
        # To remove the agent later: sudo devicehaven-agent uninstall
        set -eu

        SERVER='@@SERVER@@'
        FINGERPRINT='@@FINGERPRINT@@'
        PIN='@@PIN@@'
        VERSION='@@VERSION@@'
        DIR=/opt/devicehaven/agent
        DATA=/var/lib/devicehaven-agent
        NAME=devicehaven-agent

        say() { printf 'DeviceHaven: %s\n' "$*"; }
        fail() { printf 'DeviceHaven: %s\n' "$*" >&2; exit 1; }

        CODE=''
        ALLOW=''
        while [ $# -gt 0 ]; do
          case "$1" in
            --code) [ $# -ge 2 ] || fail "--code needs the enrolment code after it."; CODE="$2"; shift 2 ;;
            --allow-scripts) [ $# -ge 2 ] || fail "--allow-scripts needs 0 or 1 after it."; ALLOW="$2"; shift 2 ;;
            *) fail "Unknown option: $1" ;;
          esac
        done
        case "$CODE" in *[!A-Za-z0-9-]*) fail "That enrolment code doesn't look right: copy it again from the console." ;; esac
        case "$ALLOW" in ''|0|1) ;; *) fail "--allow-scripts takes 0 or 1." ;; esac

        [ "$(uname -s)" = Linux ] || fail "This installer is for Linux."
        [ "$(id -u)" -eq 0 ] || fail "This needs root. Sign in as root, or install sudo, and run it again."
        if [ -z "$CODE" ] && [ ! -f "$DATA/agent.json" ]; then
          fail "Add --code with an enrolment code from the console (Devices > Add devices)."
        fi

        case "$(uname -m)" in
          x86_64|amd64) ARCH=x64 ;;
          aarch64|arm64) ARCH=arm64 ;;
          *) fail "This computer's processor ($(uname -m)) isn't supported yet: DeviceHaven needs 64-bit Intel, AMD or ARM." ;;
        esac
        if [ -f /etc/alpine-release ] || { command -v ldd >/dev/null 2>&1 && ldd --version 2>&1 | grep -qi musl; }; then
          RID="linux-musl-$ARCH"
        else
          RID="linux-$ARCH"
        fi
        case "$RID" in
        @@CASES@@  *) fail "This server has no DeviceHaven agent for $RID yet." ;;
        esac

        command -v curl >/dev/null 2>&1 || fail "curl is needed (apt install curl, dnf install curl or apk add curl)."
        TMP=$(mktemp -d)
        trap 'rm -rf "$TMP"' EXIT INT TERM
        say "Downloading the agent $VERSION for $RID..."
        curl -fsSk --pinnedpubkey "$PIN" -o "$TMP/$NAME" "$SERVER/api/agent/install/$RID" \
          || fail "Couldn't download the agent from $SERVER. Check this computer can reach the server."
        if command -v sha256sum >/dev/null 2>&1; then
          GOT=$(sha256sum "$TMP/$NAME" | cut -d ' ' -f 1)
        elif command -v openssl >/dev/null 2>&1; then
          GOT=$(openssl dgst -sha256 -r "$TMP/$NAME" | cut -d ' ' -f 1)
        else
          fail "sha256sum or openssl is needed to check the download."
        fi
        [ "$GOT" = "$SHA" ] || fail "The download didn't match what the server said it would be. Nothing was installed."

        mkdir -p "$DIR"
        cp "$TMP/$NAME" "$DIR/$NAME.new"
        chmod 755 "$DIR/$NAME.new"
        mv -f "$DIR/$NAME.new" "$DIR/$NAME"
        mkdir -p /usr/local/bin
        ln -sf "$DIR/$NAME" "/usr/local/bin/$NAME"

        set -- configure --server "$SERVER" --fingerprint "$FINGERPRINT"
        [ -n "$CODE" ] && set -- "$@" --code "$CODE"
        [ -n "$ALLOW" ] && set -- "$@" --allow-scripts "$ALLOW"
        "$DIR/$NAME" "$@" >/dev/null || fail "The agent couldn't save its settings."

        if [ -d /run/systemd/system ] && command -v systemctl >/dev/null 2>&1; then
          cat > "/etc/systemd/system/$NAME.service" <<'UNIT'
        [Unit]
        Description=DeviceHaven agent
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=simple
        ExecStart=/opt/devicehaven/agent/devicehaven-agent
        WorkingDirectory=/opt/devicehaven/agent
        Restart=always
        RestartSec=10

        [Install]
        WantedBy=multi-user.target
        UNIT
          systemctl daemon-reload
          systemctl enable "$NAME" >/dev/null 2>&1
          systemctl restart "$NAME"
          say "Installed. The agent runs as the $NAME service (systemctl status $NAME)."
        elif command -v rc-service >/dev/null 2>&1 && [ -x /sbin/openrc-run ]; then
          cat > "/etc/init.d/$NAME" <<'RC'
        #!/sbin/openrc-run
        name="DeviceHaven agent"
        command="/opt/devicehaven/agent/devicehaven-agent"
        directory="/opt/devicehaven/agent"
        supervisor="supervise-daemon"
        respawn_delay=10
        respawn_max=0
        output_log="/var/log/devicehaven-agent.log"
        error_log="/var/log/devicehaven-agent.log"

        depend() {
          need net
          after firewall
        }
        RC
          chmod 755 "/etc/init.d/$NAME"
          rc-update add "$NAME" default >/dev/null 2>&1 || true
          rc-service "$NAME" restart >/dev/null 2>&1 || rc-service "$NAME" start
          say "Installed. The agent runs as the $NAME service (rc-service $NAME status)."
        else
          say "Installed, but this computer has no systemd or OpenRC to keep it running."
          say "Start it yourself with: $DIR/$NAME &"
          exit 0
        fi
        say "It shows up in the DeviceHaven console within a minute."
        """;
}
