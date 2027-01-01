<p align="center">
  <img src="assets/brand/DeviceHaven-Logo.png" alt="DeviceHaven Endpoint Management" width="480">
</p>

<p align="center"><em>Every Device. One Platform.</em></p>

DeviceHaven is free, self-hosted endpoint management for Windows. Install it like
any other program, and manage your PCs from a clean web dashboard. Everything stays
on your own network: there is no cloud service, no account and no tracking.

> **Status: preview (v0.13).** Working and tested on real Windows installs every build, but still young: try it on a few PCs first.

## What works today

- **Installers**: `DeviceHaven-Server.msi` and `DeviceHaven-Agent.msi`, with silent switches for Group Policy, Intune or any RMM.
- **Web console**: devices with online status, full inventory per device, enrolment codes with ready-to-copy install commands, agent settings and the audit log. Light and dark mode.
- **Server** (Windows service): HTTPS with its own certificate, made on first start and trusted on the server so the console opens without a warning.
- **Enrolment codes**: for one PC or a whole batch (up to 1,000), expiring after 1–168 hours, stored only as hashes.
- **Agent** (Windows service): a 6 MB MSI using about 22 MB of memory when idle. Enrols once, then checks in on the schedule you set. Windows restarts it automatically if it ever stops.
- **Inventory**: hardware, serial number, Windows version and build, disks and BitLocker status, drive health (SMART wear and errors), battery wear, Defender status, network adapters, logged-on user, and installed programs. Only changes are sent.
- **Sign-in** with a password and an authenticator-app code or a passkey (Windows Hello, a phone, a security key), a passkey on its own, or Microsoft (Entra ID). Recovery codes for a lost phone, and each person manages their own sign-in methods. Admin, Technician and Viewer roles, and API keys for other tools.
- **Updates**: app updates through winget and Windows updates, approved by you or automatically by group rules.
- **Groups and rings**: put test PCs in their own group to get updates first, delay everyone else by a few days, skip drivers, and keep installs and restarts inside maintenance windows. People pick their own restart time before the deadline, and PCs restart by themselves only when nobody is signed in (or when a ring says to restart anyway).
- **Tray app** by the clock: notifications for updates, restarts (with snooze), health problems and your messages, plus an **Install software** menu for apps you allow.
- **App catalog**: install or remove apps on any PC with one click, from a list of popular apps or any winget ID.
- **Your own packages**: upload any MSI or EXE with its silent switches, send it to chosen PCs, or have it install on every PC in a group (new versions too).
- **Scripts and remote tools**: run PowerShell on one PC or many and see the output; view and stop processes, start and stop services, and read the event log.
- **Live connection**: jobs reach a PC within seconds instead of at its next check-in.
- **Remote screen**: see and control a PC from the console, or just watch. It also works at the sign-in and lock screen and on admin (UAC) prompts, with a Ctrl+Alt+Del button. Pick which screen to see, chat both ways, copy text between your clipboard and the PC's, and send files to the PC's Downloads folder. The person there is asked to allow it unless the PC's group is set for unattended access.
- **Group policies**: about 135 settings per group, applied through each PC's local Group Policy exactly as gpedit.msc would, so Windows greys them out, says they're managed by your organization and lists them in gpresult. Defender (including attack surface reduction rules), firewall, sign-in and lock screen, UAC, Windows Update (version pinning, deferrals, deadlines, install times), power (plans, sleep, lid and buttons, battery), screen saver, wallpaper and lock screen picture, privacy, Copilot and Recall, Edge, Chrome and Firefox, OneDrive, USB drives, Remote Desktop, time server, restrictions for kids' PCs, your name and support details in Windows Security, and your own registry values.
- **Security score**: every PC scored out of 100 (BitLocker, virus protection, firewall, waiting security updates, Secure Boot, TPM, UAC, SMBv1, local admins and more), with what to fix first.
- **BitLocker recovery keys**: saved on your server (encrypted) automatically, and found by the key ID a locked PC shows.
- **Local admin passwords**: a unique random password on one admin account per PC, changed on a schedule and again after someone views it (like Microsoft LAPS).
- **Backup and restore**: an encrypted backup of the whole server (download it, or daily to a folder), restored from the console or the command line on any machine, with the same certificate so agents keep trusting it.
- **Scheduled jobs**: run scripts, install or remove packages, restart PCs, check for updates or wake PCs up, once, daily, on chosen days or monthly, in the server's time zone. PCs that were off catch up within the time you set, or skip it.
- **Wake-on-LAN**: wake a PC from the console. The server sends the wake-up on its own network; at other places, another PC that's on there passes it on.
- **Agent self-update**: PCs update their agent from your server, automatically or when you click **Update agent**.
- **Alerts** to Discord, Microsoft Teams, email, or any webhook (Home Assistant, ntfy, n8n): low disk, failing drives, virus protection off, worn batteries, failed updates, overdue restarts and offline PCs.
- **Reports**: patch status, health, hardware and installed software, with CSV export and print to PDF.
- **Works over the internet**: an agents-only port to forward on your router (the console stays private), and agents that switch between home and internet addresses on their own.
- **Staged rollouts**: a new agent version, a Required app or a Group Policy change can go to a few test devices first, then more, then everyone. Each stage must work for a while (a day, unless you change it) before the next one starts, and the rollout pauses and alerts you when too many devices fail. Undoing a policy change reaches every device at once.
- **Imaging**: upload a Windows 11 ISO, pick an edition, and build your own image from it: tick the built-in apps to keep, turn Windows features on or off (.NET Framework 3.5 too), add the newest Windows update (fetched from Microsoft's Update Catalog) or your own update files, choose settings (privacy, taskbar, Start menu, Edge, OneDrive and more, or your own registry values), pin apps to Start and the taskbar, set the default browser and PDF app, the wallpaper and your support details, copy in files, and add driver packs (for every PC, or only for the models they're for). The changes are made inside the image offline by any PC with the agent. The editor works in tabs like Intune's, and each setting shows the registry values it changes.
- **Out-of-box setup**: regional format, display language, keyboards, time zone and home location; which setup screens show (privacy, account sign-in, network); the local admin and other accounts, signing in automatically, password expiry, computer names from a pattern, organization name, domain join, Wi-Fi, and your own setup and first sign-in commands. Or bring your own answer file (from Windows System Image Manager or an online generator): it's kept as it is, DeviceHaven adds only its enrolment, the PC's name and a domain join, and a check explains what each part will do.
- **Setup with nobody at the PC**: the local admin account and other accounts, PC names from a pattern (FAM-{serial}), keyboards, a Wi-Fi network so laptops with no cable can enrol, and joining an Active Directory domain.
- **After-install steps**, like an SCCM task sequence: packages, apps, scripts, Windows capabilities and restarts in order on each new PC, with every PC's progress live on the Imaging page.
- **USB installs**: download a ready-to-copy USB drive for any image. It starts DeviceHaven's own installer, which shows the PC's disks (and asks before erasing a PC it already installed), then the PC enrols itself into the group you chose.
- **Network installs**: switch on network boot and PCs start from the network (UEFI, PXE) into the DeviceHaven installer. It shows a code; you approve it, pick the image and disk, and the PC installs and enrols itself. Pre-staged PCs (by serial number or network address) install by themselves with their own name and group.
- **Image versions**: earlier builds kept to go back to, monthly rebuilds after Patch Tuesday, capturing a reference PC set up by hand, and reinstalling Windows on a PC while keeping people's files.
- **Macs with Apple silicon (first version)**: one command in Terminal installs the agent on macOS 14 or newer.
  The console shows the hardware, storage, battery, apps and macOS version, checks FileVault, the firewall, Gatekeeper
  and System Integrity Protection, and gives you a remote shell, files, scripts, messages and restarts. Remote screen shows and controls the
  Mac once someone at it has allowed that in System Settings; the person is asked each time, unless the group says otherwise.
  About 3,900 Mac apps can be installed, updated and removed from the console, without Homebrew on the Mac: each app comes
  from its maker, and is only installed when Apple has checked it (notarized) and, for an update, the same maker signed it.
  macOS updates without a restart install by themselves; for the others Apple requires somebody at the Mac, so DeviceHaven
  downloads them and asks that person. Update rings have a macOS tab.
  The DeviceHaven app is in the Applications folder and the menu bar: people find the apps you offer, updates, their Mac's
  details and help there, and it walks them through allowing remote help.
- **Server on Windows or Linux**: an MSI for Windows, or a `.deb` for Debian/Ubuntu and Proxmox LXC containers.
- **Audit log** that can only be added to, never edited or deleted.

New in 0.13:

- **Vulnerabilities**: known security flaws in Windows and 26 common apps on every PC, from Microsoft's monthly security updates, the US National Vulnerability Database and CISA's list of actively exploited flaws. Exploited ones come first, with one-click fixes (approve the Windows update or update the app).
- **Patch rings and deadlines**: a group can wait until a share you set (50–100%) of the PCs in the group before it have installed an update without problems, and can install by a deadline even outside its maintenance window. A patch compliance report shows each group's standing.
- **Drivers and BIOS**: update drivers, BIOS and firmware on Dell, HP and Lenovo PCs with each maker's own tool, now or on a schedule.
- **Technicians and group limits**: Admin, Technician (device work only) and Viewer roles, each limited to chosen groups if you like.
- **Second-admin approvals**: erasing a PC or running a script on many PCs can wait for a second admin to approve it.
- **Sign in with Microsoft**: your Entra ID accounts, with roles from app roles or groups.
- **Smart groups**: PCs chosen by rules (model, Windows build, IP range, tag, installed app, BitLocker, exploited vulnerabilities and more) that join and leave as PCs change. Deploy configurations to them.
- **Security baselines**: see how every PC measures up to the Microsoft security baseline and CIS Level 1, and deploy either as a configuration in one click.
- **Drift**: PCs report any DeviceHaven setting something changed back, and put it right. You see what changed, where and when.
- **Smooth remote screen**: what moves comes as H.264 video, made by the PC's graphics card when Windows can use it (otherwise by its processor) and decoded by your browser, at up to 30 pictures a second; exact pixels follow for typing and a moment after things stop, so text stays sharp. Your browser draws the PC's pointer so it moves instantly, and the PC sends only as fast as your connection can show (lowering the video's bit rate when it has to), so delays can't build up. Browsers without H.264 get JPEG while things move instead.

New in 0.12:

- **Policies**: a settings catalog in the style of Intune. Add settings from about 100 Windows, Edge and Chrome settings (screen lock, power, Windows Update, privacy and Windows extras such as Copilot, Widgets and ads, browser home page, SafeSearch and private windows, Defender, firewall, SmartScreen, UAC, Remote Desktop, USB drives, BitLocker, sign-in and restrictions), browsed by area and heading or searched by name, description or registry value. Each setting explains what it does, which Windows editions it works on, and exactly which registry values it writes for each choice, live as you change it. A policy manages only the settings you add, plus any of your own registry values under the policy keys (typed in or pasted from a .reg file). Assign policies to every PC, groups, smart groups or single PCs, with exclusions, and put them in order: the higher one wins setting by setting, and the Policies page lists every conflict. Start from a template (Secure office, Kids' PCs, Always-on PC, Laptops, Quiet Windows) or copy a policy. One PC can have its own value. Each PC reports every setting as applied, put back, skipped or failed, anything changed on the PC is put back within 15 minutes, a PCs view shows every PC's status, and History shows who changed what, from and to.
- **Configurations**: build a set of settings once (Windows settings, Windows Update control, printers, Wi-Fi, certificates, browser, admin rights, programs and USB drives, admin password, remote access) and deploy it to groups and single PCs, with exclusions, priority, pausing and a status for every PC. Settings that groups held before 0.12 move into configurations automatically, with the same values.
- **Device list for big fleets**: choose and order columns (hardware, signed-in user, disk, BitLocker, Defender, updates waiting and more), sort by any of them, save views for yourself or share them with every technician, and export what you see to CSV.
- **Bulk deploy**: select PCs in the device list and deploy a configuration to them, or leave them out of one.
- **Compact lists**: tighter rows on every table, from your account menu.

New in 0.11:

- **Performance history**: CPU, memory, disk and network for each PC, by the minute for three days and by the hour for 90, with alerts for a busy CPU or full memory.
- **Defender centre**: threats, definitions and scans across every PC, with quick and full scans, definition updates and threat removal from the console.
- **Ready-made scripts**: 34 tested fixes and checks (clean-up, Windows Update repair, network, drive and battery health, security), ready to run or copy into your own.
- **Printers, Wi-Fi and certificates** per group: network and shared printers, Wi-Fi networks (passwords encrypted and never shown again) and trusted certificates. DeviceHaven only removes what it added.
- **Programs and USB drives**: block programs by file name, and allow, make read-only or block USB drives per group.
- **Chrome and Edge**: install or block extensions, block sites with exceptions, and turn off the built-in password manager.
- **Local administrators**: only the accounts you allow stay administrators, and temporary admin rights on one PC end on their own.
- **Only DeviceHaven installs Windows updates**: per group, Windows stops installing on its own and the update buttons in Settings go; only approved updates install. Decline updates you never want.
- **Automations**: when a problem starts, a PC enrols or joins a group, run scripts, install apps, message, restart, scan, move or alert, with starters to copy.
- **Lost or stolen PCs**: lost mode (a message on the sign-in screen, everyone locked out, optional BitLocker lock) and erase to factory settings.
- **Scheduled shutdowns**, live PowerShell and a file browser, asset details (who has it, where, warranty) and a remote console address.

## Install

### 1. Server

Run **DeviceHaven-Server.msi** on the PC or server that will run DeviceHaven, then open
**DeviceHaven Console** from the Start menu.

Silent install:

```
msiexec /i DeviceHaven-Server.msi /qn
```

| Property | Default | What it does |
|---|---|---|
| `PORT` | `8443` | HTTPS port for the console and agents. Opened in Windows Firewall for domain and private networks only. |
| `PUBLICURL` | `https://<this PC's name>:8443` | The address agents use, if they reach the server by another name. |

**Proxmox:** run this in the Proxmox host's shell; it makes the container and installs the server (run it again to upgrade):
`bash -c "$(curl -fsSL https://raw.githubusercontent.com/TechTimCA/DeviceHaven/main/installer/Linux/proxmox-devicehaven.sh)"`

**Linux server (Debian/Ubuntu, or a Proxmox LXC):** install `devicehaven-server_<version>_amd64.deb`
from the Releases page with `apt install ./devicehaven-server_<version>_amd64.deb`. Then open
`https://<server>:8443` from a PC on your network and enter the one-time code from
`devicehaven-server setup-code`.

**PCs at other homes:** forward one port and set an internet address, and every PC reports in
from anywhere. See [Running DeviceHaven over the internet](docs/INTERNET.md).

### 2. Agents

In the console, choose **Add devices**, pick how many PCs, and create a code. Then on each PC
either run **DeviceHaven-Agent.msi** and enter the details it asks for, or install silently:

```
msiexec /i DeviceHaven-Agent.msi /qn SERVERURL="https://devicehaven:8443" FINGERPRINT="<from the console>" ENROLLCODE="<code>"
```

| Property | Needed | What it does |
|---|---|---|
| `SERVERURL` | First install | The server's address, shown in the console. |
| `FINGERPRINT` | First install | The server's certificate fingerprint. The agent will only ever trust this server. |
| `ENROLLCODE` | First install | A code from the console. Never written to install logs. |
| `ALLOWSCRIPTS` | Optional | `0` blocks scripts and remote tools on this PC, whatever the server asks. `1` allows them again. Leave it out to keep the current setting. |

Upgrades need no properties: `msiexec /i DeviceHaven-Agent.msi /qn` keeps the existing enrolment.
Uninstall with `msiexec /x DeviceHaven-Agent.msi /qn`.

Download the latest MSIs from the [Releases page](https://github.com/TechTimCA/DeviceHaven/releases). Every build of `main` that passes its install test is published there as a preview.

## Roadmap

DeviceHaven 1.0 is planned for **December 2027**, with one stage per quarter. See the full
[2027 roadmap](ROADMAP.md) for every feature, target month and gate.

| When | Release | What you get |
|---|---|---|
| Now | 0.13 | ✅ Everything above, including vulnerabilities, patch rings, technicians with group limits, smart groups and security baselines |
| Next | 0.14 | Self-service in the tray, multiple sites, email reports |
| Q1 2027 | Public beta | Signed MSIs |
| Q2 2027 | 0.8 | Server backup and restore, BitLocker keys and admin passwords |
| Q3 2027 | 0.9 | Policies and a security score, security hardening |
| Q4 2027 | 1.0 | macOS and Linux agent previews, security review fixes |

The protocol, server and agent core are already cross-platform .NET. Only the parts that
talk to the operating system (inventory, secret storage, service hosting and installers) are
Windows-specific, and they sit behind interfaces so macOS and Linux versions can be added
alongside them.

## How it connects

```
 Tray app  ──(local only)──  Agent service  ──(outbound HTTPS, pinned)──▶  DeviceHaven Server  ◀── your browser
 (no admin rights)           (runs as SYSTEM)                              (Windows service + database)
```

- The agent always connects **out** to the server, so you don't need to open firewall ports on your PCs.
- The agent only trusts the one server certificate it was installed with (its SHA-256 fingerprint), so a fake server on the network can't take over enrolled PCs.
- See [docs/SECURITY.md](docs/SECURITY.md) for the full security design.

## Requirements

| | Needs |
|---|---|
| Server | 64-bit Windows 10/11 or Windows Server 2019+. Nothing else: .NET and the database are bundled. |
| Agent | 64-bit Windows 10/11. Nothing else. |
| Imaging (stage 4) | Microsoft's free Windows ADK and WinPE add-on. |

Until admin sign-in is built, the console only works when opened on the server itself.

## Building from source

Needs the .NET 10 SDK. The installers also need Windows (WiX Toolset 5).

```powershell
dotnet build DeviceHaven.slnx
dotnet test DeviceHaven.slnx
```

## Project layout

```
src/DeviceHaven.Shared   Protocol messages and certificate pinning, shared by server and agent
src/DeviceHaven.Server   ASP.NET Core server, SQLite database, admin and agent APIs
src/DeviceHaven.Agent    Windows service: enrolment, check-in, inventory
tests/                   Security and end-to-end tests (real agent loop against real server)
installer/               WiX MSI projects for the server and agent
assets/                  Brand artwork, Windows icons and installer images
```

## Licence

DeviceHaven is licensed under the [GNU Affero General Public License v3.0](LICENSE). You can use, change and share it; if you run a changed version for others, including as a hosted service, you must share your changes under the same licence.
