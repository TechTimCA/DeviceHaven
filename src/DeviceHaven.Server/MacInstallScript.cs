using DeviceHaven.Shared;

namespace DeviceHaven.Server;

/// <summary>
/// The shell script behind the one-line Mac install, pasted into Terminal:
///   curl -fsSk --pinnedpubkey sha256//... https://server:8443/api/agent/install/macos.sh | sudo sh -s -- --code CODE
/// As on Linux, curl refuses any server but this one, and the script checks the agent against the checksum written into
/// it. Files curl downloads aren't quarantined, so macOS runs the agent without Apple's notarization.
/// </summary>
public static class MacInstallScript
{
    /// <summary>The oldest macOS the agent's runtime works on.</summary>
    public const int OldestMacOS = 14;

    public static string Command(string serverUrl, string pin, string code) =>
        $"curl -fsSk --pinnedpubkey {pin} {serverUrl.TrimEnd('/')}/api/agent/install/macos.sh | sudo sh -s -- --code {code}";

    /// <summary>The script, or null when the values aren't safe to write into it.</summary>
    public static string? Build(string serverUrl, string fingerprint, string pin, string version, string sha256)
    {
        if (!LinuxInstallScript.SafeUrl().IsMatch(serverUrl) || !LinuxInstallScript.Hex().IsMatch(fingerprint) || !LinuxInstallScript.SafePin().IsMatch(pin)
            || !System.Version.TryParse(version, out _) || !LinuxInstallScript.Hex().IsMatch(sha256)) return null;
        return Template
            .Replace("@@SERVER@@", serverUrl.TrimEnd('/'))
            .Replace("@@FINGERPRINT@@", fingerprint)
            .Replace("@@PIN@@", pin)
            .Replace("@@VERSION@@", version)
            .Replace("@@SHA@@", sha256.ToLowerInvariant())
            .Replace("@@RID@@", AgentRuntimes.MacArm64)
            .Replace("@@OLDEST@@", OldestMacOS.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Replace("\r\n", "\n");
    }

    private const string Template = """
        #!/bin/sh
        # DeviceHaven agent for Macs with Apple silicon, from your DeviceHaven server.
        #   curl -fsSk --pinnedpubkey <pin> <server>/api/agent/install/macos.sh | sudo sh -s -- --code <enrolment code>
        # Options: --code CODE (needed the first time), --allow-scripts 0|1 (1 lets the console run scripts and remote tools).
        # To remove the agent later: sudo devicehaven-agent uninstall
        set -eu
        PATH=/usr/bin:/bin:/usr/sbin:/sbin
        export PATH

        SERVER='@@SERVER@@'
        FINGERPRINT='@@FINGERPRINT@@'
        PIN='@@PIN@@'
        VERSION='@@VERSION@@'
        SHA='@@SHA@@'
        DIR=/Library/DeviceHaven
        DATA='/Library/Application Support/DeviceHaven/Agent'
        LOGS=/Library/Logs/DeviceHaven
        NAME=devicehaven-agent
        LABEL=com.devicehaven.agent
        PLIST="/Library/LaunchDaemons/$LABEL.plist"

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

        [ "$(uname -s)" = Darwin ] || fail "This installer is for Macs."
        [ "$(sysctl -n hw.optional.arm64 2>/dev/null || echo 0)" = 1 ] || fail "This Mac has an Intel processor. DeviceHaven needs Apple silicon (M1 or newer)."
        MACOS=$(sw_vers -productVersion)
        [ "${MACOS%%.*}" -ge @@OLDEST@@ ] || fail "This Mac has macOS $MACOS. DeviceHaven needs macOS @@OLDEST@@ or newer."
        [ "$(id -u)" -eq 0 ] || fail "This needs an administrator: put sudo in front, or use the whole command from the console."
        if [ -z "$CODE" ] && [ ! -f "$DATA/agent.json" ]; then
          fail "Add --code with an enrolment code from the console (Devices > Add devices)."
        fi

        TMP=$(mktemp -d)
        trap 'rm -rf "$TMP"' EXIT INT TERM
        say "Downloading the agent $VERSION..."
        curl -fsSk --pinnedpubkey "$PIN" -o "$TMP/$NAME" "$SERVER/api/agent/install/@@RID@@" \
          || fail "Couldn't download the agent from $SERVER. Check this Mac can reach the server."
        GOT=$(shasum -a 256 "$TMP/$NAME" | cut -d ' ' -f 1)
        [ "$GOT" = "$SHA" ] || fail "The download didn't match what the server said it would be. Nothing was installed."

        mkdir -p "$DIR" "$LOGS"
        chown root:wheel "$DIR" "$LOGS"
        chmod 755 "$DIR" "$LOGS"
        cp "$TMP/$NAME" "$DIR/$NAME.new"
        chown root:wheel "$DIR/$NAME.new"
        chmod 755 "$DIR/$NAME.new"
        # A new file in its place, never written over: macOS stops a program whose file changes underneath it.
        mv -f "$DIR/$NAME.new" "$DIR/$NAME"
        mkdir -p /usr/local/bin
        ln -sf "$DIR/$NAME" "/usr/local/bin/$NAME"

        set -- configure --server "$SERVER" --fingerprint "$FINGERPRINT"
        [ -n "$CODE" ] && set -- "$@" --code "$CODE"
        [ -n "$ALLOW" ] && set -- "$@" --allow-scripts "$ALLOW"
        "$DIR/$NAME" "$@" >/dev/null || fail "The agent couldn't save its settings."

        cat > "$PLIST.new" <<'DAEMON'
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
          <key>Label</key><string>com.devicehaven.agent</string>
          <key>ProgramArguments</key><array><string>/Library/DeviceHaven/devicehaven-agent</string></array>
          <key>WorkingDirectory</key><string>/Library/DeviceHaven</string>
          <key>RunAtLoad</key><true/>
          <key>KeepAlive</key><true/>
          <key>ThrottleInterval</key><integer>10</integer>
          <key>StandardOutPath</key><string>/Library/Logs/DeviceHaven/agent.log</string>
          <key>StandardErrorPath</key><string>/Library/Logs/DeviceHaven/agent.log</string>
        </dict>
        </plist>
        DAEMON
        chown root:wheel "$PLIST.new"
        chmod 644 "$PLIST.new"
        mv -f "$PLIST.new" "$PLIST"

        # Installing over an older copy: launchd takes a moment to let go of it.
        launchctl bootout "system/$LABEL" >/dev/null 2>&1 || true
        launchctl enable "system/$LABEL" >/dev/null 2>&1 || true
        TRIES=0
        until launchctl bootstrap system "$PLIST" >/dev/null 2>&1; do
          launchctl print "system/$LABEL" >/dev/null 2>&1 && [ $TRIES -ge 5 ] && break
          TRIES=$((TRIES + 1))
          [ $TRIES -lt 15 ] || fail "macOS didn't start the agent. Restart the Mac: it starts by itself then."
          sleep 1
        done
        say "Installed. It starts by itself with the Mac, and shows up in the DeviceHaven console within a few minutes."
        say "macOS may say that DeviceHaven can run in the background: that's the agent."
        """;
}
