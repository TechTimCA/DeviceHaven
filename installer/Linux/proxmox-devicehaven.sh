#!/usr/bin/env bash
# DeviceHaven Server on Proxmox: makes a Debian LXC container and installs the server in it.
# Run it on the Proxmox host (as root), from the shell in the Proxmox web UI or over SSH:
#
#   bash -c "$(curl -fsSL https://raw.githubusercontent.com/TechTimCA/DeviceHaven/main/installer/Linux/proxmox-devicehaven.sh)"
#
# It asks a few questions (Enter keeps the default shown), or takes them as options:
#   --id 130  --hostname devicehaven  --ip 192.168.6.80/24 --gateway 192.168.6.1  (or --ip dhcp)
#   --bridge vmbr0  --vlan 6  --storage local-lvm  --template-storage local
#   --disk 8  --cores 1  --memory 1024  --swap 512  --timezone America/Edmonton
#   --version 0.10.53 (default: newest)  --yes (no questions)
#
# Run it again and it finds the container (by its name) and upgrades the server to the newest version, without asking.
set -euo pipefail
# pct exec passes this shell's language settings into the container, where only C.UTF-8 exists:
# use it everywhere so Debian's tools don't warn about missing locales.
export LANG=C.UTF-8 LC_ALL=C.UTF-8
unset LANGUAGE

REPO="TechTimCA/DeviceHaven"
CT_ID="" HOSTNAME_CT="devicehaven" IP="dhcp" GATEWAY="" BRIDGE="vmbr0" VLAN=""
STORAGE="local-lvm" TEMPLATE_STORAGE="local" DISK=8 CORES=1 MEMORY=1024 SWAP=512
TIMEZONE="" VERSION="" ASSUME_YES=0

bold=$'\e[1m' green=$'\e[32m' red=$'\e[31m' yellow=$'\e[33m' plain=$'\e[0m'
say()  { echo "${green}==>${plain} $*"; }
warn() { echo "${yellow}!!${plain} $*"; }
die()  { echo "${red}xx${plain} $*" >&2; exit 1; }

usage() {
  cat <<'HELP'
DeviceHaven Server on Proxmox: makes a Debian LXC container and installs the server in it.
Run on the Proxmox host as root. Enter keeps each default; or give options:
  --id 130  --hostname devicehaven  --ip 192.168.6.80/24 --gateway 192.168.6.1  (or --ip dhcp)
  --bridge vmbr0  --vlan 6  --storage local-lvm  --template-storage local
  --disk 8  --cores 1  --memory 1024  --swap 512  --timezone America/Edmonton
  --version 0.10.53 (default: newest)  --yes (no questions)
Run again to upgrade the server in the container it made (no questions).
HELP
  exit 0
}

while [ $# -gt 0 ]; do
  case "$1" in
    --id) CT_ID="$2"; shift 2 ;;
    --hostname) HOSTNAME_CT="$2"; shift 2 ;;
    --ip) IP="$2"; shift 2 ;;
    --gateway|--gw) GATEWAY="$2"; shift 2 ;;
    --bridge) BRIDGE="$2"; shift 2 ;;
    --vlan) VLAN="$2"; shift 2 ;;
    --storage) STORAGE="$2"; shift 2 ;;
    --template-storage) TEMPLATE_STORAGE="$2"; shift 2 ;;
    --disk) DISK="$2"; shift 2 ;;
    --cores) CORES="$2"; shift 2 ;;
    --memory) MEMORY="$2"; shift 2 ;;
    --swap) SWAP="$2"; shift 2 ;;
    --timezone) TIMEZONE="$2"; shift 2 ;;
    --version) VERSION="${2#v}"; shift 2 ;;
    -y|--yes) ASSUME_YES=1; shift ;;
    -h|--help) usage ;;
    *) die "Unknown option: $1 (see --help)" ;;
  esac
done

# ---------- Checks ----------
[ "$(id -u)" -eq 0 ] || die "Run this as root on the Proxmox host."
command -v pct >/dev/null && command -v pveam >/dev/null || die "This isn't a Proxmox host (no pct). Run it in the Proxmox shell."
command -v curl >/dev/null || die "curl is missing on this host: apt install curl"
[ -t 0 ] || ASSUME_YES=1   # no keyboard (piped): use the options and defaults

ask() {   # ask "Question" default -> answer
  local answer
  if [ "$ASSUME_YES" -eq 1 ]; then echo "$2"; return; fi
  read -r -p "$1 [${2:-none}]: " answer </dev/tty
  echo "${answer:-$2}"
}

# ---------- Which release ----------
# Releases are previews (pre-releases), so look through the list rather than "latest".
say "Finding the DeviceHaven release"
RELEASES=$(curl -fsSL "https://api.github.com/repos/$REPO/releases?per_page=30") || die "Couldn't reach GitHub."
if [ -n "$VERSION" ]; then
  DEB_URL=$(grep -o "\"browser_download_url\": *\"[^\"]*devicehaven-server_${VERSION}_amd64\.deb\"" <<<"$RELEASES" | head -1 | cut -d'"' -f4)
else
  DEB_URL=$(grep -o '"browser_download_url": *"[^"]*devicehaven-server_[0-9.]*_amd64\.deb"' <<<"$RELEASES" | head -1 | cut -d'"' -f4)
fi
[ -n "$DEB_URL" ] || die "No server package found${VERSION:+ for version $VERSION} on https://github.com/$REPO/releases"
DEB_NAME=$(basename "$DEB_URL")
VERSION=$(sed -E 's/devicehaven-server_([0-9.]+)_amd64\.deb/\1/' <<<"$DEB_NAME")
SUMS_URL="${DEB_URL%/*}/SHA256SUMS"
echo "   Version $VERSION"

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT
download_package() {
  say "Downloading $DEB_NAME"
  curl -fL --progress-bar -o "$WORK/$DEB_NAME" "$DEB_URL" || die "Download failed."
  if curl -fsSL -o "$WORK/SHA256SUMS" "$SUMS_URL" 2>/dev/null; then
    (cd "$WORK" && grep " $DEB_NAME\$" SHA256SUMS | sha256sum -c --status) || die "The download doesn't match its published SHA-256. Not installing it."
    echo "   SHA-256 checked"
  else
    warn "This release has no SHA256SUMS file to check the download against."
  fi
}

# Installs (or upgrades) the package inside a running container and waits until the server answers.
install_in_container() {
  local id="$1"
  pct push "$id" "$WORK/$DEB_NAME" "/root/$DEB_NAME"
  say "Installing DeviceHaven Server $VERSION in container $id"
  pct exec "$id" -- bash -c "export DEBIAN_FRONTEND=noninteractive APT_LISTCHANGES_FRONTEND=none; dpkg --configure -a >/dev/null 2>&1 || true; apt-get -o DPkg::Lock::Timeout=600 install -y -q /root/$DEB_NAME >/dev/null && rm -f /root/$DEB_NAME" \
    || die "Installing the package failed. See: pct exec $id -- journalctl -u devicehaven-server"
  for _ in $(seq 1 60); do
    if pct exec "$id" -- curl -fsk -o /dev/null https://localhost:8443/api/health 2>/dev/null; then return 0; fi
    sleep 2
  done
  die "The server didn't start. See: pct exec $id -- journalctl -u devicehaven-server -n 50"
}

container_ip() {
  pct exec "$1" -- hostname -I 2>/dev/null | awk '{print $1}'
}

# ---------- Upgrade if it's already there ----------
EXISTING=$(pct list | awk -v n="$HOSTNAME_CT" 'NR > 1 && $NF == n { print $1; exit }')
if [ -n "$EXISTING" ] && [ -z "$CT_ID" ]; then
  # Running it again means "upgrade": no questions.
  [ "$(pct status "$EXISTING" | awk '{print $2}')" = running ] || { pct start "$EXISTING"; sleep 5; }
  INSTALLED=$(pct exec "$EXISTING" -- dpkg-query -W -f='${Version}' devicehaven-server 2>/dev/null || true)
  if [ "$INSTALLED" = "$VERSION" ]; then
    echo "${bold}DeviceHaven Server $VERSION is already installed in container $EXISTING ($HOSTNAME_CT).${plain} Nothing to do."
    echo "Console: https://$(container_ip "$EXISTING"):8443"
    exit 0
  fi
  say "Upgrading DeviceHaven Server in container $EXISTING ($HOSTNAME_CT) from ${INSTALLED:-unknown} to $VERSION"
  download_package
  pct exec "$EXISTING" -- bash -c 'command -v curl' >/dev/null 2>&1 || pct exec "$EXISTING" -- bash -c "apt-get update -q >/dev/null && apt-get install -y -q curl >/dev/null"
  install_in_container "$EXISTING"
  echo
  echo "${bold}DeviceHaven Server upgraded to $VERSION.${plain} Console: https://$(container_ip "$EXISTING"):8443"
  echo "Your data, certificate and settings are kept, and PCs keep trusting the server. PCs update their agent from it on their own."
  exit 0
fi

# ---------- Settings ----------
NEXT_ID=$(pvesh get /cluster/nextid)
CT_ID=${CT_ID:-$(ask "Container ID" "$NEXT_ID")}
pct status "$CT_ID" >/dev/null 2>&1 && die "Container $CT_ID already exists. Pick another ID."
HOSTNAME_CT=$(ask "Container name" "$HOSTNAME_CT")
IP=$(ask "IP address with /prefix (or dhcp). A fixed address is best: PCs and the router's port forward point at it" "$IP")
if [ "$IP" != dhcp ]; then
  [[ "$IP" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}/[0-9]{1,2}$ ]] || die "Write the address like 192.168.6.80/24"
  GATEWAY=$(ask "Gateway (your router)" "${GATEWAY:-$(ip route | awk '/^default/ {print $3; exit}')}")
fi
BRIDGE=$(ask "Network bridge" "$BRIDGE")
VLAN=$(ask "VLAN tag (empty for none)" "$VLAN")
STORAGE=$(ask "Storage for the container" "$STORAGE")
TIMEZONE=$(ask "Time zone (scheduled jobs and backups run in it)" "${TIMEZONE:-$(timedatectl show -p Timezone --value 2>/dev/null || echo America/Edmonton)}")

pvesm status | awk 'NR > 1 {print $1}' | grep -qx "$STORAGE" || die "No storage called '$STORAGE'. Have: $(pvesm status | awk 'NR > 1 {printf "%s ", $1}')"
ip link show "$BRIDGE" >/dev/null 2>&1 || die "No network bridge called '$BRIDGE'."

NET="name=eth0,bridge=$BRIDGE"
[ -n "$VLAN" ] && NET="$NET,tag=$VLAN"
if [ "$IP" = dhcp ]; then NET="$NET,ip=dhcp"; else NET="$NET,ip=$IP,gw=$GATEWAY"; fi

echo
echo "${bold}About to create:${plain} container $CT_ID '$HOSTNAME_CT', Debian, unprivileged, $CORES core(s), ${MEMORY} MB memory, ${DISK} GB on $STORAGE,"
echo "  network $BRIDGE${VLAN:+ (VLAN $VLAN)}, ${IP}${GATEWAY:+ via $GATEWAY}, time zone $TIMEZONE, starts with the host,"
echo "  then DeviceHaven Server $VERSION."
[ "$(ask "Go ahead? (y/n)" y)" = y ] || { echo "Nothing changed."; exit 0; }

download_package

# ---------- Template ----------
say "Getting the Debian template"
pveam update >/dev/null 2>&1 || warn "Couldn't refresh the template list; using what's known."
TEMPLATE=$(pveam available --section system | awk '{print $2}' | grep -E '^debian-13-standard_.*_amd64\.tar\.(zst|gz|xz)$' | sort -V | tail -1)
[ -n "$TEMPLATE" ] || TEMPLATE=$(pveam available --section system | awk '{print $2}' | grep -E '^debian-12-standard_.*_amd64\.tar\.(zst|gz|xz)$' | sort -V | tail -1)
[ -n "$TEMPLATE" ] || die "No Debian template found. Check the host can reach download.proxmox.com."
if ! pveam list "$TEMPLATE_STORAGE" | grep -q "$TEMPLATE"; then
  pveam download "$TEMPLATE_STORAGE" "$TEMPLATE" >/dev/null || die "Couldn't download $TEMPLATE to '$TEMPLATE_STORAGE'."
fi
echo "   $TEMPLATE"

# ---------- Container ----------
say "Creating container $CT_ID"
pct create "$CT_ID" "$TEMPLATE_STORAGE:vztmpl/$TEMPLATE" \
  --hostname "$HOSTNAME_CT" \
  --unprivileged 1 --features nesting=1 \
  --cores "$CORES" --memory "$MEMORY" --swap "$SWAP" \
  --rootfs "$STORAGE:$DISK" \
  --net0 "$NET" \
  --onboot 1 --startup order=90 \
  --tags devicehaven \
  --description "DeviceHaven Server. Console https://<this address>:8443 (home network only); agents on 8444. Made by proxmox-devicehaven.sh" \
  --timezone "$TIMEZONE" >/dev/null
pct start "$CT_ID"

say "Waiting for the network"
for _ in $(seq 1 60); do
  if pct exec "$CT_ID" -- getent hosts deb.debian.org >/dev/null 2>&1; then break; fi
  sleep 2
done
pct exec "$CT_ID" -- getent hosts deb.debian.org >/dev/null 2>&1 || die "Container $CT_ID has no internet. Check the address, gateway and VLAN, then run: pct destroy $CT_ID"

say "Updating Debian"
pct exec "$CT_ID" -- bash -c "export DEBIAN_FRONTEND=noninteractive APT_LISTCHANGES_FRONTEND=none
  # A fresh container may be running its own first update: wait for it rather than interrupt it.
  apt() { apt-get -o DPkg::Lock::Timeout=600 \"\$@\"; }
  dpkg --configure -a >/dev/null 2>&1 || true
  apt update -q >/dev/null
  apt -y -q -o Dpkg::Options::=--force-confold dist-upgrade >/dev/null
  apt install -y -q curl ca-certificates unattended-upgrades >/dev/null
  echo unattended-upgrades unattended-upgrades/enable_auto_updates boolean true | debconf-set-selections
  dpkg-reconfigure -f noninteractive unattended-upgrades >/dev/null 2>&1 || true
  timedatectl set-timezone '$TIMEZONE' 2>/dev/null || ln -sf '/usr/share/zoneinfo/$TIMEZONE' /etc/localtime"

install_in_container "$CT_ID"

# ---------- Done ----------
ADDRESS=$(container_ip "$CT_ID")
SETUP_CODE=$(pct exec "$CT_ID" -- devicehaven-server setup-code 2>/dev/null | tail -1)
FINGERPRINT=$(pct exec "$CT_ID" -- devicehaven-server fingerprint 2>/dev/null | tail -1)
echo
echo "${bold}${green}DeviceHaven Server $VERSION is running in container $CT_ID.${plain}"
echo
echo "  1. Open      ${bold}https://$ADDRESS:8443${plain}  from a PC on your home network"
echo "               (your browser warns about the certificate once: the server made its own; continue)"
echo "  2. Setup code ${bold}$SETUP_CODE${plain}  (works once, for the first admin account)"
echo "  3. Create your admin account and set up two-step sign-in."
echo
echo "  Certificate fingerprint (agents are installed with it): $FINGERPRINT"
echo "  PCs at other homes: forward TCP 8444 on your router to $ADDRESS:8444 (only that port), then set"
echo "  the internet address in the console. Guide: https://github.com/$REPO/blob/main/docs/INTERNET.md"
[ "$IP" = dhcp ] && warn "The container got its address by DHCP. Give it a fixed one (a DHCP reservation in UniFi) so PCs can always find it."
echo
echo "  Upgrade later by running this script again. Back up from the console (Backup & restore) or with Proxmox backups."
