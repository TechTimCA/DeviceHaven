# Linux and Mac agents: every computer in one console

Status: the Linux agent (steps 1 and 2) the first Mac agent (step 4), its remote screen, and macOS updates and apps (most of step 5) are built. Macs need Apple silicon and macOS 14 or newer. The screenshots are mockups with made-up data, and some show later steps.

## 1. The problem it solves

DeviceHaven manages Windows PCs. Most networks also have computers that aren't Windows:

- **Linux servers.** These include Proxmox hosts with their VMs and containers, Docker hosts, a NAS, DNS and web servers, and a Raspberry Pi or two.
- **Macs**, usually the laptops of the people who need one.

Today these need a second set of tools, or none at all. Nobody notices a full disk, a failed backup, a service that stopped or a missing security update until it causes trouble. DeviceHaven should show every computer in one list. The same groups, scripts, alerts and update rings should work across all of them, so one console answers "is everything healthy and up to date?".

## 2. The model

**One agent, three operating systems.** The agent already has a cross-platform core: talking to the server, enrolment, certificate pinning, commands, scripts, the live link and self-update. Each operating system then adds its own pieces behind the same interfaces:

| Piece | Windows (today) | Linux | macOS |
|---|---|---|---|
| Runs as | Windows service | systemd service (OpenRC on Alpine) | launchd daemon |
| Inventory | WMI, registry | `/proc`, `/sys`, `lsblk`, `dmidecode`, `os-release` | `system_profiler`, `sysctl`, `ioreg` |
| Updates | Windows Update, winget | apt, dnf, zypper, apk | `softwareupdate`, Homebrew |
| Apps | winget, MSI, your packages | distro packages (listed), Docker images | Homebrew casks, your .pkg/.dmg |
| Services | Windows services | systemd units, timers, journal | launchd jobs, unified log |
| Security facts | BitLocker, Defender, firewall | unattended upgrades, SSH settings, ufw/firewalld, failed logins | FileVault, firewall, Gatekeeper, SIP, XProtect |
| Shell | PowerShell | bash (or sh) | zsh |
| Remote screen | DeviceHaven's own | Not at first (see questions) | DeviceHaven's own |
| App for the person | DeviceHaven window and tray | None (servers) | Menu bar app |

**Builds:**
- The agent stays one native program with no .NET runtime to install, about 20 MB.
- Builds: `linux-x64` and `linux-arm64` (glibc), `linux-musl-x64` (Alpine containers), and `osx-arm64` and `osx-x64`.
- CI builds and tests them alongside the Windows agent, and the release attaches them. The server already serves the Windows agent for self-update, and it serves these the same way.

**What doesn't change:**
- Groups, scripts, alerts, monitoring, the audit log, roles and the API are shared.
- A Linux computer or Mac is a device like any other. Its kind (Server, Proxmox host, Container, Docker host, Mac laptop and so on) sets which tabs its page shows.

## 3. Installing

**Linux:**

- **One command, copied from Add devices** (`02.png`), with the group and an enrolment code already in it:

  ```
  curl -fsSk --pinnedpubkey sha256//<your server's key> https://<server>:8443/install/linux.sh | sudo sh -s -- --code <code>
  ```

- **`--pinnedpubkey` is the important part.**
  - Your server usually has its own certificate, not one from a public authority.
  - So curl checks the server's key against the fingerprint in the command, instead of a certificate authority. That is what `-k` plus the pin means.
  - If the key doesn't match, curl stops before anything runs.
  - The script then downloads the agent over the same pinned connection, checks its SHA-256, installs it to `/opt/devicehaven/agent/` (with a link at `/usr/local/bin/devicehaven-agent`), keeps its settings in `/var/lib/devicehaven-agent/` (root only), and starts the service. `sudo devicehaven-agent uninstall` takes it all off again.
- **Works on:**
  - Debian 12 and 13, Ubuntu 22.04 to 26.04, Proxmox VE 8 and 9
  - Fedora, RHEL, Rocky and AlmaLinux 9 and 10
  - Alpine 3.20+
  - Raspberry Pi OS and other arm64 Linux
- **Many at once:**
  - The same command works in cloud-init, Ansible or a Proxmox container template.
  - DeviceHaven on a Proxmox host can also put the agent into chosen containers ("Add the agent" on the Guests tab), using `pct exec`.
- **Removing:** `sudo devicehaven-agent uninstall` removes everything it added.

**macOS** (`03.png`):

- **The same kind of command, in Terminal:** it asks for the Mac's password once.
- **What it installs:** the agent as a launchd daemon in `/Library/DeviceHaven`, and the DeviceHaven menu bar app.
- **What macOS asks the person to allow:**
  - **Nothing, for the basics.** Inventory, updates, Homebrew apps, scripts, FileVault and firewall status all work straight away.
  - **Full Disk Access (optional)** lets DeviceHaven see apps and settings in every user's folder.
  - **Screen Recording** is asked for only the first time you look at the Mac's screen.
- **What needs Apple's MDM** (see questions): forcing macOS upgrades on Apple silicon without the person, and erasing or locking a lost Mac. The page says so up front.

## 4. The screens

1. **All devices** (`linux-mac-agents/01.png`): Windows PCs, Linux servers, containers, VMs and Macs in one list. Each row shows its operating system, its kind and one line of health ("Backup of 104 failed", "Disk sdb: 4 bad sectors", "FileVault off"). Filter chips for Windows, Linux, macOS, Servers, and Containers and VMs.
2. **Add devices, Linux** (`02.png`): the one-line command, where it works, what it puts on the computer, and how to add many at once.
3. **Add devices, macOS** (`03.png`): the Terminal command, what macOS will ask the person to allow, and what needs MDM.
4. **A Linux server's page** (`04.png`): the same layout as a PC's, with Services, Processes and Shell tabs. Health and security come first, each with its fix next to it: restart needed after a library update, automatic security updates, SSH accepting passwords, firewall rules, failed services.
5. **Linux updates** (`05.png`): waiting packages from apt, dnf, zypper or apk with security fixes marked and their advisories, "Install security only", and when to restart. The ring's Linux settings sit next to it.
6. **Services** (`06.png`): systemd units with start, stop, restart and start-at-boot. A failed one is at the top with its last log lines, so you can see why without opening a shell. "Alert me if it stops" turns any service into a monitored one.
7. **Proxmox** (`07.png`): a host's VMs and containers with state, CPU, memory, uptime and last backup, plus ZFS pool health and failed backups as alerts. Start, shut down, snapshot, back up now, open the console. Guests running the agent link to their own page.
   - It reads everything on the host through Proxmox's own tools (`pvesh`, `pct`, `qm`), so no API token is needed.
8. **Docker** (`08.png`): any Linux computer with Docker gets a Containers tab with state, restarts, ports, and whether a newer image is out. A container stuck restarting is flagged with its last log lines. Restart, stop, update to the newer image (Compose projects together), logs, and a shell inside.
9. **A Mac's page** (`09.png`): FileVault (with the recovery key kept in DeviceHaven, like BitLocker), firewall, Gatekeeper and SIP, automatic updates, battery health, and macOS and app updates. Remote screen is DeviceHaven's own (see section 8), through the agent's existing connection, so nothing extra is opened on your network.
10. **Apps on a Mac** (`10.png`): the Apps area gets Mac apps from Homebrew casks, and your own .pkg or .dmg files, next to the Windows ones, with the same Required and Available assignments. Everything else installed is listed too (App Store, Homebrew, downloaded) with updates where known.
11. **Update rings** (`11.png`): rings stay the one place for update timing. Each ring gets a **Linux** and a **macOS** tab next to Windows updates:
    - security fixes automatically at the maintenance window
    - other updates after the Test ring has had them
    - restarts only when you say
    - Homebrew apps weekly
    - optionally, Docker images too
12. **The menu bar app** (`12.png`): the Mac version of the Windows DeviceHaven app. It shows status at a glance, macOS updates with a choice of when to restart, the apps IT offers, and Get help. It uses the same branding settings.

## 5. What works where

| | Windows | Linux | macOS |
|---|---|---|---|
| Inventory, health, alerts, monitoring | Yes | Yes | Yes |
| Shell and scripts | PowerShell | bash/sh | zsh/bash |
| Services and processes | Yes | systemd/OpenRC | launchd |
| OS updates in rings | Yes | apt/dnf/zypper/apk | softwareupdate (limits without MDM) |
| App catalog, Required/Available | winget, MSI | Not at first (servers rarely need it) | Homebrew casks, .pkg/.dmg |
| Disk encryption key escrow | BitLocker | Not at first (LUKS is rare on servers) | FileVault (needs the person once, or MDM) |
| Settings (Group Policy-like) | Yes | SSH, firewall, auto-updates, sysctl | Screen lock, firewall, defaults |
| Remote screen | Yes | Not at first | Yes, once someone has allowed it at the Mac |
| Proxmox VMs/containers, ZFS, backups | — | Yes | — |
| Docker containers | — | Yes | Docker Desktop: list only |
| Imaging | Yes | — | — |
| Lost device lock/erase | Yes | — | Needs MDM |

## 6. Build order

1. **Linux core:**
   - agent builds for Linux, the systemd/OpenRC service, and the install script with pinned download
   - inventory, health, shell, scripts, services, processes, and the Add devices Linux tab
   - CI builds and tests on Linux
2. **Linux updates and monitoring:**
   - apt/dnf/zypper/apk in update rings, security-only installs, restart needed, and the ring's Linux tab
   - SMART, ZFS and mdadm disk health
   - SSH, firewall and automatic update facts
3. **Proxmox and Docker:**
   - Proxmox: the Guests tab, storage and backups, actions, and "Add the agent" into containers
   - Docker: the Containers tab, newer images, logs, update, and a shell inside
4. **macOS core:**
   - agent builds for macOS, the launchd daemon, and the Terminal install
   - inventory and the security facts: FileVault, firewall, Gatekeeper, SIP, battery
   - shell, scripts, and the Add devices macOS tab
5. **macOS updates and apps:**
   - softwareupdate and Homebrew in rings
   - Mac apps from Homebrew casks and your own packages, with Required/Available
   - FileVault key escrow
6. **Mac menu bar app and remote screen:**
   - the menu bar app: status, updates, apps, and Get help
   - remote screen, with a small app of its own (section 8)
7. **Settings and fixes for Linux and Mac:**
   - SSH hardening, firewall, automatic updates, Mac screen lock and defaults, as settings in the Group Policy editor
   - remediations ("Fix with a setting" on the pages above)
8. **Optional: Apple MDM**, if you want it (see questions).

Each step ships on its own. Linux comes first because it needs nothing from Apple and covers the Proxmox, Docker and server side straight away.

## 7. Questions for you

1. **Mac installer signing.** A notarized installer (a .pkg you double-click with no warnings) needs an Apple Developer ID, which costs $99 a year and belongs to whoever publishes DeviceHaven.
   - Without it, the Terminal command above works fine, because files that curl downloads aren't quarantined.
   - The menu bar app would be unsigned, so the person may need to allow it once in System Settings.
   - Is the Terminal install enough for you?
2. **Apple MDM.** Full Mac management needs Apple's MDM protocol and a push certificate. That certificate needs a signing request signed by an MDM vendor, which an open-source project can't easily be. Apple Business Manager also helps.
   - MDM is what adds silent macOS upgrades, remote lock and erase, and configuration profiles.
   - Do you want to plan for it later, or is the agent alone enough?
3. **Linux desktops.** Remote screen on Linux is left out at first because most Linux computers here are servers. Do you have Linux desktops you'd want to see?
4. **Proxmox actions.** Should the first version be read-only (state, backups, storage, alerts), with start, stop, snapshot and back up added once you've seen it? Or all of it at once?
5. **Agent in every container, or host only?** The Proxmox host alone already shows each guest's state, CPU, memory and backups. Putting the agent inside a container adds its own updates, services, shell and Docker.
   - Should DeviceHaven offer "add the agent to every new container" as a setting, or leave it to you per container?

## 8. Remote screen on Macs

The first plan was to pass macOS's own Screen Sharing through the agent. It was dropped: switching Screen Sharing on opens a port on the Mac for the whole network, it needs the Mac's password each time, and it can't ask the person first the way DeviceHaven does on Windows.

- **A separate small app**, `DeviceHaven Remote Screen` (`src/DeviceHaven.MacScreen`, Objective-C, only what macOS includes). It runs only while someone is connecting. The agent starts it through launchd in the session of the person at the screen, and talks to it over a socket that only that person's session and the agent can use. The agent checks that the program on the other end really is its own app.
- **The same rules as Windows:** the person is asked each time, unless the group allows connecting without asking. A bar at the top shows who is connected, with Chat and Stop.
- **Permission.** Someone switches on Screen Recording and Accessibility once, in System Settings. macOS remembers that for the exact program file, because the app isn't signed with a paid Apple certificate. So the agent carries the app but replaces it only when the app's own version goes up, and ordinary agent updates leave the permission alone. A test fails when the app's source changes without a new version (`source.lock`).
- **Limits.**
  - macOS 15 and newer ask about once a month whether the app may keep seeing the screen. Only MDM can switch that off.
  - Somebody has to be signed in: the sign-in screen after a restart can't be shown.
  - One display at a time, with a choice between them.

## 9. The DeviceHaven app on Macs

- **The same pages as on Windows** (`src/DeviceHaven.MacApp`, Objective-C, only what macOS includes): Home, Apps, Updates, My Mac, Get help and Notifications. `build.sh` takes the Windows app's page and says "Mac" where it says "PC".
- **Where it is:** the agent carries it, puts it in the Applications folder, and launchd starts it at every sign-in with an icon in the menu bar. It needs no permissions from macOS, so it's replaced whenever it changes.
- **How it talks to the agent:** one question and one answer at a time over a socket. The agent asks macOS who is connecting, and answers only the person at the screen. The app can ask for an app from the list, a check-in, a restart or the remote help steps. It can't run commands or change settings.
- **Remote help:** macOS lists an app in System Settings only after that app has asked. "Set up remote help" opens the steps and asks at once, and the app shows what's allowed so far.
- **Notices** are the app's own small windows, because macOS's notifications need a paid Apple certificate to be dependable. When the app isn't running, macOS's own message window shows them instead.
- **After sleep:** the app and the agent both check in as soon as the Mac wakes.
