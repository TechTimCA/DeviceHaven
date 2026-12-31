#!/bin/bash
# Installs the Mac agent the way people do, on a real Mac, and uses it through the server. Run by build.yml.
set -euo pipefail
WORK=$(mktemp -d)
SERVER=https://localhost:8443
export no_proxy='*'

fail() {
  echo "FAILED: $*"
  echo "--- agent log"; sudo tail -60 /Library/Logs/DeviceHaven/agent.log 2>/dev/null || true
  echo "--- server log"; tail -40 "$WORK/server.log" 2>/dev/null || true
  exit 1
}

dotnet publish src/DeviceHaven.Server/DeviceHaven.Server.csproj --configuration Release --output "$WORK/server" -v q --nologo
mkdir -p "$WORK/server/agent/osx-arm64"
cp out/mac-agent/devicehaven-agent "$WORK/server/agent/osx-arm64/"
printf %s "$VERSION" > "$WORK/server/agent/version.txt"
start_server() {
  (cd "$WORK/server" && DeviceHaven__DataDirectory="$WORK/data" DeviceHaven__TftpPort=0 DeviceHaven__BootHttpPort=0 DeviceHaven__VulnerabilityFeeds=false DeviceHaven__UpdateChecks=false \
    exec dotnet DeviceHaven.Server.dll >> "$WORK/server.log" 2>&1) &
  SERVER_PID=$!
  for _ in $(seq 60); do curl -sk -o /dev/null "$SERVER/api/health" && break; sleep 1; done
  curl -fsk "$SERVER/api/health" >/dev/null || fail "the server didn't start"
}
trap 'kill $SERVER_PID 2>/dev/null || true' EXIT
start_server

KEY=$(cd "$WORK/server" && DeviceHaven__DataDirectory="$WORK/data" dotnet DeviceHaven.Server.dll create-api-key --name build-test --role admin | tail -1 | tr -d '[:space:]')
case "$KEY" in dhk_*) ;; *) fail "no API key" ;; esac
api() { # method path [body]
  curl -sSk --fail-with-body -X "$1" "$SERVER/api/$2" -H "Authorization: Bearer $KEY" -H 'Content-Type: application/json' ${3:+-d "$3"}
}
api GET admin/devices >/dev/null || fail "the API key doesn't work"

COMMAND=$(api POST admin/enrollment-codes '{"validHours":1,"maxUses":2}' | jq -r .macInstallCommand)
CODE=${COMMAND##*--code }
PIN=$(echo "$COMMAND" | sed -n 's/.*--pinnedpubkey \([^ ]*\) .*/\1/p')
case "$COMMAND" in "curl -fsSk --pinnedpubkey sha256//"*" | sudo sh -s -- --code "*) ;; *) fail "odd install command" ;; esac
if curl -fsSk --pinnedpubkey "sha256//AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" "$SERVER/api/agent/install/macos.sh" >/dev/null 2>&1; then fail "a wrong pin was accepted"; fi

echo "== Install"
# The same command as in the console, through this Mac's own address.
curl -fsSk --pinnedpubkey "$PIN" "$SERVER/api/agent/install/macos.sh" | sudo sh -s -- --code "$CODE" || fail "the install command"
[ "$(devicehaven-agent --version)" = "DeviceHaven agent $VERSION (osx-arm64)" ] || fail "wrong agent"
[ "$(sudo stat -f '%Lp %Su' '/Library/Application Support/DeviceHaven/Agent')" = "700 root" ] || fail "data folder not locked down"
ID=
for _ in $(seq 60); do ID=$(api GET admin/devices | jq -r '.[0].id // empty'); [ -n "$ID" ] && break; sleep 2; done
[ -n "$ID" ] || fail "the Mac didn't show up"
for _ in $(seq 60); do api GET "admin/devices/$ID" > "$WORK/device.json"; jq -e '.inventory.mac' "$WORK/device.json" >/dev/null && break; sleep 2; done

echo "== Inventory"
jq '.inventory | {hostname, osName, osBuild, manufacturer, model, cpuName, cpuCores, totalMemoryBytes, kind, disks, drives, batteries, mac, apps: (.apps | length), some: (.apps[:6]), networks: [.networks[]?.name]}' "$WORK/device.json"
jq -e '.device.platform == "macos" and .device.primaryIp != null and (.inventory | (.osName | startswith("macOS ")) and .manufacturer == "Apple" and (.cpuName | startswith("Apple")) and .totalMemoryBytes > 1000000000 and .disks[0].sizeBytes > 0
  and (.apps | length) > 3 and .mac.fileVault != null and .mac.firewallOn != null and .mac.gatekeeper != null and .mac.sip != null and (.mac.admins | length) > 0 and all(.disks[]; .name | contains("Cryptex") | not))' "$WORK/device.json" >/dev/null || fail "inventory incomplete"
api GET "admin/devices/$ID/security" | jq -c '{score, checks: [.checks[] | {title, passed}]}'

job() { # command id: waits and prints the finished command
  for _ in $(seq 90); do api GET "admin/commands/$1" > "$WORK/job.json"; case "$(jq -r .status "$WORK/job.json")" in done|failed) return 0 ;; esac; sleep 1; done
  fail "a job never finished: $(jq -c 'del(.output)' "$WORK/job.json")"
}
tool() { job "$(api POST "admin/devices/$ID/tools" "$1" | jq -r .commandId)"; }

echo "== Processes, services, log"
tool '{"kind":"system.processes"}'
[ "$(jq -r .status "$WORK/job.json")" = done ] || fail "process list"
jq -e '.output | fromjson | length > 50 and any(.name == "launchd") and any(.name == "devicehaven-agent" and .user == "root" and .started != null)' "$WORK/job.json" >/dev/null || fail "process list is missing things"
AGENT=$(jq -r '.output | fromjson | map(select(.name == "devicehaven-agent"))[0].pid' "$WORK/job.json")
tool "{\"kind\":\"system.kill\",\"pid\":$AGENT,\"name\":\"devicehaven-agent\"}"
[ "$(jq -r .status "$WORK/job.json")" = failed ] || fail "the agent let itself be stopped"
sleep 987 & SLEEPER=$!
tool "{\"kind\":\"system.kill\",\"pid\":$SLEEPER,\"name\":\"sleep\"}"
jq -r .result "$WORK/job.json"; [ "$(jq -r .status "$WORK/job.json")" = done ] || fail "stopping a process"

# A service of our own, to stop and start
sudo tee /Library/LaunchDaemons/com.example.dhtest.plist >/dev/null <<'P'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict><key>Label</key><string>com.example.dhtest</string><key>ProgramArguments</key><array><string>/bin/sleep</string><string>5000</string></array><key>RunAtLoad</key><true/><key>KeepAlive</key><true/></dict></plist>
P
sudo launchctl bootstrap system /Library/LaunchDaemons/com.example.dhtest.plist
tool '{"kind":"system.services"}'
jq -e '.output | fromjson | any(.name == "com.devicehaven.agent" and .status == "Running") and any(.name == "com.example.dhtest" and .status == "Running")' "$WORK/job.json" >/dev/null || fail "service list"
for ACTION in stop start restart; do
  tool "{\"kind\":\"system.service\",\"name\":\"com.example.dhtest\",\"action\":\"$ACTION\"}"
  jq -r '"\(.status): \(.result)"' "$WORK/job.json"
  [ "$(jq -r .status "$WORK/job.json")" = done ] || fail "service $ACTION"
done
tool '{"kind":"system.service","name":"com.apple.logd","action":"stop"}'
[ "$(jq -r .status "$WORK/job.json")" = failed ] || fail "stopped a part of macOS"
sudo launchctl bootout system/com.example.dhtest || true
sudo rm /Library/LaunchDaemons/com.example.dhtest.plist
for ERRORS in true false; do
  START=$(date +%s)
  tool "{\"kind\":\"system.events\",\"log\":\"System\",\"hours\":72,\"errorsOnly\":$ERRORS}"
  [ "$(jq -r .status "$WORK/job.json")" = done ] || fail "system log"
  jq -r '"errorsOnly '$ERRORS': \(.output | fromjson | length) entries in '$(($(date +%s) - START))' s"' "$WORK/job.json"
  jq -c '.output | fromjson | .[:2][]' "$WORK/job.json"
done
jq -e '.output | fromjson | length > 5' "$WORK/job.json" >/dev/null || fail "the system log is empty"

echo "== Script and message"
api POST admin/scripts/run "$(jq -n --arg id "$ID" '{name:"CI check", body:"echo \"Hello from $(hostname), $(whoami), $HOME\"\nit=\u0027a b\u0027; echo \"[$it]\"", timeoutSeconds:60, deviceIds:[$id]}')" > "$WORK/run.json"
job "$(jq -r '.jobs[0].commandId' "$WORK/run.json")"
jq -r .output "$WORK/job.json"
jq -e '.status == "done" and (.output | contains(", root, /var/root") and contains("[a b]"))' "$WORK/job.json" >/dev/null || fail "script"
api POST "admin/devices/$ID/commands" '{"kind":"notify","title":"Test","message":"Hello from the build"}' >/dev/null
SHOWN=
for _ in $(seq 40); do pgrep -f 'osascript.*Hello from the build' >/dev/null && { SHOWN=1; break; }; sleep 1; done
echo "Somebody at the screen: $(stat -f %Su /dev/console); message window: ${SHOWN:-no}"
[ -n "$SHOWN" ] || [ "$(stat -f %u /dev/console)" -lt 500 ] || fail "the message wasn't shown"
sudo pkill -f 'osascript.*Hello from the build' || true

echo "== Remote screen"
SHOTS=$PWD/out/mac-screen-test; mkdir -p "$SHOTS"
SCREEN_APP='/Library/DeviceHaven/DeviceHaven Remote Screen.app'
SCREEN="$SCREEN_APP/Contents/MacOS/DeviceHaven Remote Screen"
codesign --verify --strict "$SCREEN_APP" || fail "the remote screen app isn't in place"
[ "$(stat -f '%Lp %Su' "$SCREEN")" = "755 root" ] || fail "the remote screen app can be changed by others"
remote() { # refused|session
  local SESSION
  SESSION=$(api POST "admin/devices/$ID/remote" '{"viewOnly":false}' | jq -r .sessionId)
  KEY="$KEY" NODE_TLS_REJECT_UNAUTHORIZED=0 node .github/workflows/mac-screen-test.mjs "wss://localhost:8443/api/admin/remote/$SESSION" "$SHOTS" "$1"
}
screen_fail() { log show --last 5m --style compact --predicate 'process == "DeviceHaven Remote Screen" OR (process == "tccd" AND composedMessage CONTAINS "devicehaven")' 2>/dev/null | grep -v SCContentFilter | tail -60; fail "$1"; }
node --version
remote refused || screen_fail "remote screen before it's allowed"
# What the person does in System Settings. Only possible like this on GitHub's Macs, where this protection is off.
TCC='/Library/Application Support/com.apple.TCC/TCC.db'
REQ=$(codesign -d -r- "$SCREEN_APP" 2>/dev/null | sed -n 's/.*designated => //p' | tee /dev/stderr | csreq -r- -b "$WORK/req" && xxd -p "$WORK/req" | tr -d '\n')
sudo sqlite3 "$TCC" ".schema access" | head -30
for SERVICE in kTCCServiceScreenCapture kTCCServiceAccessibility; do
  sudo sqlite3 "$TCC" "INSERT OR REPLACE INTO access (service, client, client_type, auth_value, auth_reason, auth_version, csreq, indirect_object_identifier, flags) VALUES ('$SERVICE', 'com.devicehaven.screen', 0, 2, 4, 1, X'$REQ', 'UNUSED', 0);"
done
sudo pkill tccd || true
sleep 2
remote session || screen_fail "remote screen"
SCREEN_HASH=$(codesign -dvvv "$SCREEN_APP" 2>&1 | grep '^CDHash=')

echo "== Install again over it, and restart by launchd"
OLD=$(pgrep -x devicehaven-agent)
curl -fsSk --pinnedpubkey "$PIN" "$SERVER/api/agent/install/macos.sh" | sudo sh -s || fail "installing over it"
sleep 5
NEW=$(pgrep -x devicehaven-agent) || fail "not running after installing over it"
[ "$OLD" != "$NEW" ] || fail "still the old program"
sudo kill "$NEW"; sleep 15
pgrep -x devicehaven-agent >/dev/null || fail "macOS didn't start the agent again"
[ "$(api GET admin/devices | jq length)" = 1 ] || fail "enrolled twice"

echo "== Updating itself"
cp out/mac-agent/devicehaven-agent "$WORK/newer"
codesign --force --sign - --identifier devicehaven-newer "$WORK/newer"   # the same program, but a different file
cp "$WORK/newer" "$WORK/server/agent/osx-arm64/devicehaven-agent"
BEFORE=$(stat -f %i /Library/DeviceHaven/devicehaven-agent)
printf %s "99.0.0" > "$WORK/server/agent/version.txt"
api PUT admin/agent-updates '{"mode":"auto"}' >/dev/null
kill "$SERVER_PID"; wait "$SERVER_PID" || true
start_server   # it reads the agents it carries once, when it starts
CHANGED=
for _ in $(seq 60); do [ "$(stat -f %i /Library/DeviceHaven/devicehaven-agent)" != "$BEFORE" ] && { CHANGED=1; break; }; sleep 3; done
[ -n "$CHANGED" ] || fail "the agent didn't update itself"
sleep 15
pgrep -x devicehaven-agent >/dev/null || fail "not running after updating itself"
echo "Replaced itself and started again"
[ "$(codesign -dvvv "$SCREEN_APP" 2>&1 | grep '^CDHash=')" = "$SCREEN_HASH" ] || fail "the update replaced the remote screen app, so macOS would forget what it was allowed"
ALLOWED=
for _ in $(seq 40); do api POST "admin/devices/$ID/commands" '{"kind":"inventory.scan"}' >/dev/null 2>&1 || true; sleep 3
  [ "$(api GET "admin/devices/$ID" | jq -c '.inventory.mac | [.remoteScreen, .screenAllowed, .controlAllowed]')" = '[1,true,true]' ] && { ALLOWED=1; break; }; done
[ -n "$ALLOWED" ] || { api GET "admin/devices/$ID" | jq -c .inventory.mac
  sudo sqlite3 "$TCC" "SELECT service, client, auth_value, auth_reason FROM access WHERE client LIKE '%devicehaven%'"
  screen_fail "the console doesn't know the screen is still allowed after the update"; }
echo "Remote screen is still allowed after the update"

echo "== Uninstall"
sudo devicehaven-agent uninstall
sleep 2
! pgrep -x devicehaven-agent >/dev/null || fail "still running"
for F in /Library/DeviceHaven /Library/LaunchDaemons/com.devicehaven.agent.plist /Library/Logs/DeviceHaven '/Library/Application Support/DeviceHaven/Agent' /usr/local/bin/devicehaven-agent /Library/LaunchAgents/com.devicehaven.screen.plist; do
  sudo test ! -e "$F" -a ! -L "$F" || fail "left $F behind"
done
echo "Mac agent: installed, used, updated and removed"
