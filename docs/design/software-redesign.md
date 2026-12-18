# Software redesign: Apps, like Intune

Status: steps 1–3 are built (the All apps list, App library browsing, and Assignments), and the self-service portal is the Apps page of the DeviceHaven app on the PC. Still to come in Assignments: each Required row's *when* (as soon as possible, maintenance window, deadline) and *what users see*; today Required installs at the next check-in. The screenshots are mockups with made-up data.

## 1. The problem it solves

Today, software is spread across separate places that work differently:

- **Apps** (the catalog): winget IDs that PCs install themselves, newest version, optional tray self-service.
- **Packages**: installers kept on the server, assigned to groups.
- **App library**: the search box that feeds both of the above.
- **Updates**: app updates sit next to Windows updates, with their own approvals.
- Imaging's after-install steps can also install apps.

There is no single list of "what software do we manage, who gets it, and did it work". Adding an app means
knowing which page to use and what winget or a package is.

## 2. The model

There is **one** thing: an **app**. Each app has:

| Part | What it is |
|---|---|
| **Source** | Where it comes from: the **App library** (~16,000 apps from winget's public list, refreshed daily), **your own installer** (MSI/EXE upload), or a **script** (install, uninstall and "is it installed?" scripts, for anything else) |
| **Keeps current** | **Always latest**: PCs install the newest version from the publisher, checked against the library's fingerprint. **A version you approve**: the server keeps the installer and PCs get exactly that version; new versions wait for your approval |
| **How it installs** | Silent switches, install for the PC or the user, how to tell it's installed, restart handling. Filled in from the library; changeable under Advanced |
| **Assignments** | Who gets it and how (below) |
| **Status** | Per PC and per user, in words, with Retry |

### Assignments (from Intune)

| Intent | What happens |
|---|---|
| **Required** | Installs by itself, and again if someone removes it. Each assignment picks *when* (as soon as possible, in the maintenance window, or by a deadline) and *what users see* |
| **Available** | Shows in the **self-service portal** on the PC; users install it when they want, without an admin password |
| **Uninstall** | Removed, and kept off |
| **Excluded** | Never gets any of the above |

Targets: a **group** (with the groups nested inside it), a **smart group**, a **single PC**, or **Every PC**.

When two assignments meet on one PC:
1. **Excluded** wins.
2. A **PC** beats its group, and a group beats the groups above it.
3. **Required** beats **Available**.
4. If **Required** and **Uninstall** meet at the same level, you must fix it before saving.

**Restarts are never forced.** If an installer needs one, the PC shows "Restart needed" and the user picks when.

### Why apps are not inside GPOs

Active Directory has GPO Software Installation (assigned/published MSIs), but it has no versions, no status and no
self-service, which is why Intune moved apps out of policy. Apps get their own area, and use the **same group
tree** as Group Policy. A group's **Apps** view (screen 9) shows everything its PCs get, like a GPO's
inheritance view.

## 3. Navigation

| Left menu: Apps | |
|---|---|
| Overview | Counts, failures, apps waiting for approval |
| **All apps** | The list, plus **Assignments by group** |
| **App library** | Browse and search, by category and publisher |
| *Deliver:* Self-service portal | What users see, categories, featured apps, "Ask IT for an app" requests |
| *Deliver:* App updates | Waiting for approval, rollout rule, holds |
| *Deliver:* Categories | Portal categories |
| *Monitor:* Install status | Every failure across all apps |
| *Monitor:* Discovered apps | Programs found on PCs that you don't manage yet |

Each PC also gets an **Apps** tab.

## 4. The screens

1. **All apps** (`software-redesign/01.png`): one list. Each app shows how it keeps current, who it's assigned to, and an install-status bar.
2. **App library** (`02.png`): ~16,000 apps by category and publisher, with search. Nothing to look up on the internet. **Add** starts the steps below; apps you already manage are marked.
3. **Add app, step 2** (`03.png`): one choice, *Always the latest* or *A version you approve*, plus what DeviceHaven found out: installer, switches, detection, restart.
4. **Add app, step 3: Assignments** (`04.png`): Required / Available / Uninstall / Excluded, with when and what users see.
5. **An app's Device install status** (`05.png`): counts, then each PC with the reason in words and **Retry now**.
6. **App updates** (`06.png`): new versions waiting for **Approve**, the rollout rule (test PCs first, then everyone), and holds.
7. **Self-service portal on the PC** (`07.png`): opens from the tray icon or Start menu, with Install, progress and Update.
8. **A PC's Apps tab** (`08.png`): every managed app and the assignment it came from, plus other programs found, with **Manage it** and **Uninstall**.
9. **Assignments by group** (`09.png`): the group tree. Pick a group to see every app its PCs get and where each assignment comes from.

## 5. Moving what you have today

| Today | Becomes |
|---|---|
| Catalog apps (winget) | Apps that keep current as **Always latest**. Self-service ones become **Available** on Every PC |
| Packages | Apps that keep current as **A version you approve** (source: your installer). Group assignments become **Required** for that group |
| App updates approvals | **App updates** |
| Imaging after-install "app" and "package" steps | Unchanged; they point at the same apps |
| Tray menu self-service | The **self-service portal** window (the tray menu opens it) |

Nothing is lost; existing install results stay in each app's History.

## 6. Build order

1. **App model and All apps list**: merge catalog and packages into apps, move existing data, and show status.
2. **App library browsing**: categories and publishers (from winget tags) and the Add-app steps.
3. **Assignments**: Required / Available / Uninstall / Excluded, the who-wins rules, and the agent enforcing Required and Uninstall on every check-in.
4. **Install status**: per PC and per user, reasons in words, retry, "Restart needed", and each PC's Apps tab.
5. **Self-service portal**: a window on the PC, opened from the tray.
6. **App updates**: rollout rule (test ring, then everyone), approvals, and holds.
7. **Script apps and Discovered apps**: script apps (for example the UniFi Endpoint scripts) and adopting programs already found on PCs.

## 7. Questions for you

- Should "Ask IT for an app" requests in the portal send you an email or notification, or just show a list?
- For **Always latest** apps, is "test PCs first, then everyone 2 days later" a good default?
- Should users be able to uninstall **Available** apps they installed themselves from the portal?
