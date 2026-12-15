# PCs at other homes: running DeviceHaven over the internet

This guide sets up a DeviceHaven server that PCs anywhere can report to:
your own PCs, your family's, a laptop on the road. It takes about 20 minutes.

**How it works.** PCs only ever connect *out* to your server, the same way a
browser reaches a website. Nothing changes on the routers at other homes, and
those PCs never accept incoming connections. At your home, **one port** is
forwarded to the server. That port (8444) answers DeviceHaven agents and
nothing else: the console and sign-in page don't exist on it. The console
stays on port 8443, which only opens from your home network, Tailscale or
your VPN.

Everything is encrypted end to end. Each agent trusts only your server's
own certificate (it's pinned), so nobody in the middle, including a DNS or
CDN provider, can read the traffic or pretend to be your server.

```
 Parents' PC ─┐                          ┌─ your router (UDM Pro) ─┐
 In-laws' PC ─┼── internet ── port 8444 ─┤   forwards 8444 only    ├─► DeviceHaven LXC
 Your laptop ─┘                          └─────────────────────────┘    8443: console (home only)
                                                                         8444: agents only
```

## Quick way: one command on the Proxmox host

Open the **Shell** of your Proxmox node (in the web UI, click the node, then **Shell**) and run:

```
bash -c "$(curl -fsSL https://raw.githubusercontent.com/TechTimCA/DeviceHaven/main/installer/Linux/proxmox-devicehaven.sh)"
```

It asks for the container ID, name, address (give it a fixed one, like `192.168.1.50/24`), bridge,
VLAN, storage and time zone, then makes a Debian 13 unprivileged container (1 core, 1 GB, 8 GB disk,
starts with the host, automatic security updates), downloads the newest DeviceHaven Server, checks
its SHA-256 and installs it. At the end it shows the console address, the one-time setup code and the
certificate fingerprint. Then carry on at step 3 below.

Run the same command again later to upgrade the server in that container. `--help` lists options
for running it without questions (`--yes --ip 192.168.1.50/24 --gateway 192.168.1.1`).

Prefer to do it by hand? Steps 1 and 2:

## 1. Create the container (Proxmox)

In Proxmox, choose **Create CT**:

| Setting | Value |
|---|---|
| Template | Debian 13 (trixie) standard |
| Unprivileged container | Yes (the default), with **Nesting** on (Options → Features) |
| Disk | 8 GB |
| CPU | 1 core |
| Memory | 1024 MB, swap 512 MB |
| Network | A fixed address on your main LAN, for example `192.168.1.50/24`, gateway your router |

Start it, open its **Console**, and sign in as root.

## 2. Install DeviceHaven Server

Download the `.deb` from the [Releases page](https://github.com/TechTimCA/DeviceHaven/releases) and install it
(replace the version with the newest one):

```
apt update && apt install -y curl
curl -LO https://github.com/TechTimCA/DeviceHaven/releases/download/v0.10.X/devicehaven-server_0.10.X_amd64.deb
apt install -y ./devicehaven-server_0.10.X_amd64.deb
```

The installer creates a `devicehaven` service account, locks the data folder
(`/var/lib/devicehaven`) to it, starts the service, and starts it again on every boot.
Upgrades work the same way: install the newer `.deb` over the top. Your data,
certificate and settings are kept.

## 3. Create your admin account

1. On a PC at home, open `https://192.168.1.50:8443` (your container's address).
   Your browser will warn about the certificate the first time, because the
   server made its own. That's expected: continue to the site.
2. In the container, get the one-time setup code:
   ```
   devicehaven-server setup-code
   ```
3. Enter the code with your new username and password, then scan the QR code
   with your authenticator app.

The setup code only works once, and only until the first account exists.

## 4. Give your home a name on the internet

Agents need a name that always points at your home, even when your internet
provider changes your address. If you already keep a name up to date with a
dynamic DNS updater (for example `vpn.example.com`), point a new name at it.

In Cloudflare, add a DNS record:

| Type | Name | Target | Proxy status |
|---|---|---|---|
| CNAME | `devicehaven` | your existing dynamic DNS name, e.g. `vpn.example.com` | **DNS only (grey cloud)** |

It must be **DNS only**. With the orange cloud (proxied) or a Cloudflare
Tunnel, Cloudflare would decrypt the traffic in the middle, and agents would
refuse it because the certificate wouldn't match the pinned one.

## 5. Forward the agent port on your router

On a UniFi gateway (UDM Pro): **Settings > Routing > Port Forwarding**
(or **Firewall & Security > Port Forwarding** on older versions), and add:

| Setting | Value |
|---|---|
| Name | DeviceHaven agents |
| WAN port | 8444 |
| Forward IP | your container, e.g. `192.168.1.50` |
| Forward port | 8444 |
| Protocol | TCP |
| Source | Any |

Only 8444. Don't forward 8443: that's the console.

## 6. Tell DeviceHaven its internet address

In the console, go to **Agent settings > Server addresses** and enter:

```
https://devicehaven.example.com:8444
```

PCs pick it up at their next check-in. From then on, every PC knows both
addresses and uses whichever answers: a laptop uses the home address at home
and the internet address everywhere else, with nothing to reinstall.

## 7. Add PCs at other homes

Go to **Add devices** and create a code. You'll now see two install commands.
Use the **"PCs at other homes"** one at your parents' and in-laws':

```
msiexec /i DeviceHaven-Agent.msi /qn SERVERURL="https://devicehaven.example.com:8444" FINGERPRINT="..." ENROLLCODE="..."
```

Or run the MSI by hand and type in the same three values. Within a minute the
PC appears in the console.

To stop anyone (even you, or someone who gets into your console) running
scripts on a family member's PC, add `ALLOWSCRIPTS=0` to that PC's install.
Updates, apps, alerts and everything else still work.

## Checking it from outside

From a phone with Wi-Fi switched off:

- `https://devicehaven.example.com:8444/api/health` should show `{"status":"ok"}`.
- `https://devicehaven.example.com:8444/` should show **404**. The console isn't there, which is the point.

## Settings

The server's settings live in `/etc/devicehaven/server.json` (restart with
`systemctl restart devicehaven-server` after a change):

| Setting | Default | What it does |
|---|---|---|
| `Port` | `8443` | Console and home agents |
| `AgentPort` | `8444` | Agents only; the port to forward. `0` turns it off. |
| `ConsoleNetworks` | `local` | Where the console opens from. `local` = private networks, Tailscale (100.64.0.0/10) and IPv6 local ranges. Add ranges like `local, 203.0.113.0/24`, or `any` (not recommended). |
| `PublicUrl` | `https://<container name>:8443` | The home address shown in install commands |

## Network installs (PXE)

To install Windows on PCs over the network instead of from a USB stick:

1. In the console, open **Imaging**, build an image, then switch on **Network installs** and pick that image.
2. On the UDM Pro, open **Settings → Networks**, choose the network your PCs are on, and under **DHCP Service Management** turn on **Network Boot**. Set the server to the container's IP address and the file name to `bootmgfw.efi`.
3. Start the PC and choose network boot (often F12). It shows a code; approve it in the console, pick the disk, and it installs.

The container's time zone sets when scheduled jobs run: `timedatectl set-timezone UTC`.
Network installs use TFTP on UDP port 69 on your own network only. Don't forward it on the router.

## Useful commands (in the container)

| Command | What it does |
|---|---|
| `devicehaven-server setup-code` | The one-time code for creating the first admin |
| `devicehaven-server fingerprint` | The certificate fingerprint agents need |
| `devicehaven-server reset-mfa --username alex` | Lost your phone or passkey: clears two-step sign-in so you set it up again. Your password stays |
| `devicehaven-server reset-admin --username alex` | A new temporary password and two-step sign-in, if you're locked out |
| `devicehaven-server create-api-key --name "Home Assistant" --role viewer` | A key for other tools |
| `journalctl -u devicehaven-server -f` | The server's log |
| `apt remove devicehaven-server` | Uninstall, keeping your data |
| `apt purge devicehaven-server` | Uninstall and delete all data |

## Back up

Everything is in `/var/lib/devicehaven`. Back up the whole container
(Proxmox Backup Server, or **Backup** in Proxmox). The certificate is in
there too: restoring it means agents keep trusting the server.
