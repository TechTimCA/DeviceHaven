# Windows app redesign: the DeviceHaven app on every PC

Status: step 1 (the window, Home, My PC, tray panel, desktop icon, branding) and step 2 (the Apps page: Browse, Installed and Required by IT tabs, categories, search, each app's page, install progress) are built; steps 3–5 to come.

## 1. The problem

On a PC, DeviceHaven is only a tray icon. Clicking it shows a plain menu (status, an "Install software" submenu, Restart now, About), and everything else is a Windows message box. People can't see whether their PC is OK, what they need to do, which apps they can have, or how to reach IT. There is no desktop icon, so many people never find it.

## 2. What it becomes

A real app window, named and branded as your IT team (for example "Contoso IT · Apps and help"), with six pages:

| Page | What people can do |
|---|---|
| **Home** | See at a glance that the PC is OK (connected, protected, encrypted, up to date), the one or two things to do (restart, an app update, a message from IT) and popular apps |
| **Apps** | The self-service portal: browse by category, search, Featured, Install with progress, Update, Open, uninstall where IT allows it, see **Required by IT** apps, and **Ask IT for an app** |
| **Updates** | What installed and what is waiting; a **restart planner** (restart now, or pick a time before IT's deadline); how updates work here (quiet hours, deadlines) |
| **My PC** | PC name, model, serial, Windows version, user, last restart, IP, storage, memory, battery health, and security (Defender, BitLocker, firewall, Windows Hello, password expiry), with **Copy details for IT** |
| **Get help** | **Message IT** (optional screenshot and health report), your requests and their answers, IT's phone, email, website and hours, and **Quick fixes** people can run themselves |
| **Notifications** | Everything IT and DeviceHaven told this person, so a missed pop-up isn't lost |

Plus:

- **Desktop icon**, **Start menu** entry and **tray icon**, each a switch in the console. The desktop icon goes on the Public Desktop, so every user on the PC has it, and is removed again if you turn it off.
- A **tray panel** instead of the plain menu: status, the one thing to do, four quick buttons (Install apps, Get help, My PC, Check in now), and recent notifications. Right-click still gives a short menu.
- **Windows notifications** with buttons ("Zoom is installed: Open", "Restart needed: Restart now / Later").
- Restarts are never forced by the app; it only offers. (A deadline that IT sets in update settings still applies, with a 15-minute warning, as today.)

Screens: `windows-app/01.png` to `09.png`.

1. Desktop icon, Start menu and tray icon.
2. Home.
3. Apps (self-service), with an install in progress and a notification.
4. An app's page, and Ask IT for an app.
5. Updates, with the restart planner.
6. My PC.
7. Get help: Message IT, contact details, Quick fixes.
8. The tray panel.
9. Console: Administration → Windows app (branding, desktop icon, Start menu, tray icon, pages, quick fixes, support contact, per-group settings).

## 3. Quick fixes

Built into the agent, run as SYSTEM, each one safe to repeat. IT chooses which are offered:

| Fix | What it does |
|---|---|
| Fix my internet connection | Renew IP, flush DNS, reset Winsock and the network adapter |
| Fix printing | Clear the print queue, restart the print spooler |
| Free up space | Temp files, recycle bin, Windows Update cleanup, Delivery Optimization cache |
| Check in with IT now | Sync now: settings, apps and policies |
| Fix Microsoft Teams | Close Teams and clear its cache (chats are kept) |
| Fix OneDrive | Reset the OneDrive client |
| Reset Windows Search | Rebuild the search index |

Each run is recorded on the PC's page in the console, so IT knows what was tried before the call.

## 4. How it's built

- The window is part of the existing tray program (`DeviceHaven.Tray`, Native AOT, no .NET to install). It shows the pages with **Microsoft Edge WebView2**, which is part of Windows 11 and of every updated Windows 10. So the pages are HTML, look like the admin console, and stay small.
- The pages are built into the program, not downloaded from the server. Everything they show and do goes through the agent service on the same PC (the named pipe the tray already uses), so the server is never opened to the PC's user.
- Branding (name, logo, accent colour, welcome line, contact details) and the shortcut switches come down from the server at check-in, like other settings.
- If WebView2 is missing, the tray falls back to today's menu, so nothing breaks.

## 5. Console

- **Administration → Windows app**: Branding and shortcuts, Pages, Quick fixes, Support contact, Assignments (different settings for a group, for example no desktop icon in Warehouse).
- **Requests** inbox: messages to IT and app requests, with the PC, the user, the screenshot and health report, and an Answer box. The answer shows in the person's app and as a Windows notification.
- Each PC's page shows the quick fixes that were run.

## 6. Build order

1. **The window**: WebView2 host in the tray, Home and My PC pages, the tray panel, desktop icon and Start menu shortcut, branding and the console switches.
2. **Apps**: the self-service portal (categories, search, app pages, progress, Installed, Required by IT), Windows notifications.
3. **Updates**: history, waiting updates and the restart planner.
4. **Get help**: Message IT and app requests, with the console Requests inbox; contact details; Quick fixes.
5. **Notifications** page, and per-group settings (Assignments).

## 7. Questions for you

1. **Default name** on the icon and window, when no branding is set: "Apps and help", "IT Help" or "DeviceHaven"?
2. When someone sends **Message IT** or asks for an app, should DeviceHaven also **email** the technicians? (That needs mail server settings in the console.)
3. Should people be allowed to **uninstall** self-service apps they installed themselves? (Same open question as in the software redesign.)
