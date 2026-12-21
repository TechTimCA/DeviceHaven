# DeviceHaven security design

DeviceHaven's agent has full control of every PC it's installed on, so the
whole design starts from one rule: **only your server can tell your PCs what
to do, and your data never leaves your network.**

## Built in (v0.10)

| Area | How it works |
|---|---|
| **No cloud** | The server and its database run on your own machine. Nothing is sent to any outside service. |
| **Encrypted connections** | HTTPS only, with TLS 1.2 or 1.3. The server makes its own ECDSA P-256 certificate on first start, valid for five years. |
| **Certificate pinning** | Each agent is installed with the server's SHA-256 fingerprint and refuses any other certificate. That stops a fake server or a man-in-the-middle, even on a compromised network. Tested in `AgentEndToEndTests`. |
| **Outbound only** | Agents connect out to the server. PCs never listen for incoming connections. |
| **Enrolment codes** | 80-bit random codes, single use, expiring after 1–168 hours (24 by default). Using a code is a single atomic database update, so two PCs can't both use the same code. Every bad code gets the same answer, so codes can't be probed. Rate-limited per IP address. |
| **Device tokens** | 256-bit random, issued once at enrolment. The server stores only a SHA-256 hash and compares in constant time. A revoked device is refused at once. |
| **Secrets at rest (server)** | Codes and tokens are stored only as hashes. The certificate's password is encrypted with ASP.NET Data Protection, whose keys are protected by Windows DPAPI (machine scope). |
| **Secrets at rest (agent)** | The device token is encrypted with Windows DPAPI (machine scope), so the file is useless if copied to another PC. The enrolment code is deleted after use. |
| **Installers** | Both MSIs lock their data folders to SYSTEM and Administrators. The agent MSI passes its settings through a registry key only SYSTEM and Administrators can read, and the agent deletes it after use. `ENROLLCODE` is marked hidden so it never appears in install logs. The firewall rule is limited to the server program and port, on domain and private networks only. |
| **Local trust** | The server adds its own certificate (public part only) to the server PC's trusted list, so the console opens without a warning. It isn't a certificate authority, so it can't vouch for anything else. |
| **Sign-in** | Every person signs in with a password (at least 12 characters, PBKDF2-SHA256 with 600,000 rounds) and a code from an authenticator app (TOTP, with replayed codes refused). Accounts lock for 15 minutes after 8 wrong passwords, and sign-in is rate-limited per address. The first admin can only be created from the server itself. |
| **Sessions** | A random token in an `HttpOnly`, `Secure`, `SameSite=Strict` cookie, stored only as a hash; 12 hours idle, 7 days at most. Every change from the browser also needs the `X-DeviceHaven` header, which other sites can't send (CSRF protection). |
| **Roles and API keys** | Admins can change things; Read-only people can only look. API keys (for scripts and Home Assistant) carry a role too, are shown once, and are stored as hashes. The last admin can't be removed or demoted. |
| **Scripts and remote tools** | Admin only, and every run is in the audit log with a SHA-256 fingerprint of the exact script. Scripts run as SYSTEM from the agent's locked folder and are deleted afterwards, with a time limit. Core Windows processes and services (and the agent itself) can't be stopped. Only a fixed list of event logs can be read. |
| **Scripts lock on the PC** | Install the agent with `ALLOWSCRIPTS=0` and that PC refuses scripts and remote tools whatever the server says, so even a stolen admin account or server can't run code there. App installs and updates still work. |
| **Internet-facing port** | PCs away from home use a separate port (8444) that only answers agent check-ins, enrolment and the live link. The console, sign-in and admin API don't exist on it, so forwarding it exposes no login page. Addresses that send 30 bad device tokens in 10 minutes are blocked for an hour. |
| **Console networks** | The console port (8443) only serves people from private networks, Tailscale and VPN ranges by default (`ConsoleNetworks`). Agents may use it from anywhere. |
| **First admin from another PC** | Needs a one-time setup code that only someone signed in to the server can read (`devicehaven-server setup-code`). It stops working once the first account exists. |
| **Linux server** | Runs as its own `devicehaven` account that can't gain privileges, with its data folder readable only by that account (mode 700). |
| **Live connection** | An optional WebSocket from the agent, using the same pinned certificate and device token as check-ins. The server only ever sends the word "wake" over it, meaning "check in now"; the agent accepts nothing else, so it adds no new way to control a PC. |
| **Agent self-update** | The new agent MSI comes only from your own server over the pinned connection. The agent checks its exact size and SHA-256 hash before running it, gives up after 3 failed tries a day, and you choose automatic or one PC at a time. |
| **Your own packages** | Admin only. Uploads must really be an MSI or EXE (checked by their first bytes), and the server records each file's SHA-256. Only PCs a package was sent to can download it, over the pinned connection, and the agent runs it only if the size and SHA-256 match. Installers are stopped after their time limit. PCs installed with `ALLOWSCRIPTS=0` refuse them, because an uploaded installer can run anything. Uploads, new versions, sends and deletions are in the audit log. |
| **Native agent** | The agent is compiled ahead of time to native code, with no .NET runtime bundled and no reflection-based COM; it talks to WMI and Windows Update directly. |
| **Remote screen** | Admin only, and only the admin who asked can join. The person at the PC is asked to allow it each time (No is the default button) unless the PC's group allows unattended access; a PC installed with `ALLOWSCRIPTS=0` always asks. A bar with an **End** button stays on top for the whole session. The server only relays: it keeps no pictures or keystrokes, checks a one-time session token from both sides, drops sessions nobody joins within 2 minutes, ends any session after 4 hours, and lets only chat and screen choice through in view-only mode, so clicks, keys, clipboard and files are dropped there. Files sent to the PC go to its Downloads\DeviceHaven folder (200 MB at most, names cleaned of folders and odd characters), and every file sent and clipboard use is in the audit log (names and sizes, never contents). The browser connection must come from the console's own page (Origin check), so another website can't use your sign-in. Every request, start, refusal and end is in the audit log. |
| **Scheduled jobs** | Admin only, and every change and run is in the audit log, with the job's name as who did it. A job that waits too long for an offline PC expires on the server rather than running late. |
| **Wake-on-LAN** | Wake-up packets only ever go to the global broadcast address or a private network's broadcast address, so neither the server nor a PC passing one on can be used to send traffic to the internet. |
| **BitLocker recovery keys** | Read by the agent with Windows' own manage-bde and sent only over the pinned connection, only when they change. Encrypted with Data Protection before they reach the database; shown only to an admin who asks for one, and every view is in the audit log. Keys a PC no longer has are kept, marked replaced, in case an old backup of the PC needs one. |
| **Local admin passwords** | Off until you turn them on for a group. Each PC gets a random password (14–64 characters, from the system's secure random source). The PC sends it to the server first, over the pinned connection, and the server accepts it only for a change it asked that PC for; only then does the PC set it, so a password is never lost. Stored encrypted; viewing one is admin only, audited, and makes the PC get a new one a few hours later. A restored server renews every PC's password. |
| **Group policies** | Admin only and audited. The agent writes the settings into the PC's own local Group Policy (Registry.pol and gpt.ini, the files gpedit.msc edits), keeping any entries that aren't its own, and runs gpupdate; it also writes the same values straight into the registry so they apply at once. Only registry values from a fixed catalog of about 135 settings, or your own list, are written; nothing else is run. It remembers each machine value it changed and puts it back if you take the setting out. |
| **Remote screen at the sign-in screen** | Off until you turn it on for a group. Only then does the PC connect when nobody is signed in or the PC is locked; a PC installed with `ALLOWSCRIPTS=0` never does. The screen part runs as SYSTEM in the PC's console session, started by the agent for that session only, and its pipe is for SYSTEM only. Ctrl+Alt+Del is sent by the agent service (it allows services to send it, the Windows setting `SoftwareSASGeneration`), never in view-only sessions, and is audited. |
| **Backups** | Encrypted with AES-256-GCM, with a key made from your password with PBKDF2-SHA256 (600,000 rounds); every 1 MB piece is authenticated, so a changed or cut-short file is refused. They hold the database, the certificate and the Data Protection keys (unwrapped from Windows DPAPI so another machine can use them), so treat the file and its password like the server itself. Scheduled backups keep their password encrypted with Data Protection. Restoring keeps the replaced files in a before-restore folder. |
| **Imaging** | Admin only, and every upload, build, download and network install is in the audit log. ISOs and driver packs stay on your server and only the PC building that image can download them, with a one-time build token, over the pinned connection; built files are only accepted under fixed names. Image changes are made offline with Windows' own DISM and registry tools, and only to a fixed list of registry places (machine, system and the new-user profile). Core apps like the Store and App Installer can't be removed. |
| **Answer files** | The USB answer file holds the local admin password (in Windows' own encoded form, which is not encryption) and a one-use enrolment code, so treat a USB stick like a key: the code expires on its own, and DeviceHaven deletes Windows' leftover copies of the answer file after setup finishes. |
| **Network installs** | Off until you switch it on. TFTP and the `/api/boot` calls only answer local networks, and are rate-limited. TFTP serves read-only files from a fixed list (Microsoft's signed boot manager and the image's own boot files), never anything else on the server. Nothing is installed until an admin approves the code shown on that PC's screen and picks the image and disk; each approval works once, for one PC, and expires. The installer downloads the image over HTTPS pinned to your server's fingerprint and checks its SHA-256 before writing anything. On Linux the server gets only the one extra permission it needs for port 69. |
| **Self-service apps** | The tray can only ask for apps on the self-service list. The server checks the catalog again before queuing anything, and the audit log records which Windows user asked. |
| **Alerts** | Webhook addresses and email passwords are encrypted with Data Protection and never sent back to the browser. Discord alerts can't mention `@everyone`, and alert requests don't follow redirects. |
| **Audit log** | Every admin and enrolment action is recorded. Database triggers block any change to or deletion of the log. |
| **Input limits** | Request size limits, length limits on stored text, and parameterised SQL throughout. |
| **Response headers** | `nosniff`, `X-Frame-Options: DENY`, a strict Content-Security-Policy, HSTS and `no-referrer`. |

## Planned

- Running the server under its own low-privilege service account instead of LocalSystem.
- Mutual TLS: each agent gets its own client certificate at enrolment, on top of the token.
- Signed commands: every job the server sends is signed, and agents verify it before running it.
- Encrypting the database file itself (SQLCipher), not just the secrets inside it.
- Code-signed installers and binaries.
- Signed self-updates for both the server and the agents.
- An outside security review before the first public release.

## Checking a download

Every release is built by GitHub from this repository, and you can prove it.

- `SHA256SUMS` on the release lists every file's hash. The server and the Proxmox script check it before installing.
- From v0.13.159, each file also has a build attestation: a statement signed by GitHub that this exact file was built
  by this repository's workflow, and from which commit. With the [GitHub CLI](https://cli.github.com):
  `gh attestation verify DeviceHaven-Server.msi --repo TechTimCA/DeviceHaven`

Windows still says "unknown publisher", because the installers aren't code-signed yet.

## Supported versions

DeviceHaven is a preview: security fixes go into the newest release only. Keep the server up to date; it updates the agents.

## Reporting a problem

Please don't open a public issue for security problems. Contact the maintainer
privately through GitHub instead.
