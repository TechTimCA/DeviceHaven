# Updates redesign: update rings, like Intune

Status: design for approval. Nothing is built yet. The screenshots are mockups with made-up data.

## 1. The problem it solves

Today, how a PC gets updates is spread across several places:

- **Groups**: each group has its own update settings ("Windows updates", "App updates", "Installs and restarts" columns), with a delay in days, an optional deadline, a maintenance window, and "wait until it's installed on group X".
- **Updates page**: every waiting Windows and app update, approved one by one or with "Approve all".
- **Policies**: Windows Update settings (deferrals, active hours, restart deadlines) that can contradict the group settings, plus "Only DeviceHaven installs Windows updates".
- **Driver and BIOS updates**: a separate button on a PC, using the maker's tool.
- **Settings**: the restart deadline for every PC.
- **Reports > Patch status**: counts, without saying why a PC is behind.

There is no single answer to "are we patched, and if not, why?", and no one place that says when a PC will get this month's update.

## 2. The model

There is **one** thing: an **update ring**. A ring says when a set of PCs gets updates. Rings run **in order**:
Test PCs get updates first, then Pilot, then Everyone. Each ring waits until the ring before it has the update working,
so a bad update stops early.

Each ring has:

| Part | What it says |
|---|---|
| **Windows updates** | Monthly quality updates: which install by themselves (all, security only, or only ones you approve), how many days to wait after Microsoft releases them, and the deadline. New Windows versions (feature updates): which version PCs stay on until you pick a newer one, and its deadline |
| **Drivers and firmware** | Drivers from Windows Update, and BIOS, firmware and drivers from the PC maker's tool (Dell, HP, Lenovo): automatic, after the ring before has had them for N days, only ones you approve, or off |
| **Apps** | When *Always latest* apps update (N days after a new version), what happens if the app is open, per-app exceptions, and whether programs found on PCs are kept up to date too |
| **Installs and restarts** | The maintenance window, waking PCs for it, the restart planner, reminders, and what happens at the deadline |
| **Assigned to** | Groups (with the groups inside them), smart groups or single PCs, plus Excluded |
| **When it starts** | The gate: the ring before must have the update installed and working on at least N% of its PCs that tried it, and at least N days must have passed since release |

**Defender virus definitions** always install as soon as they're out, in every ring. They never need a restart and can't be delayed.

### Which ring a PC is in

Each PC is in exactly **one** ring.
1. **Excluded** wins.
2. A **PC** beats its group, and a group beats the groups above it (the same rule as Apps).
3. If two rings are equally close, the ring **higher in the list** wins.
4. PCs that no ring covers use **Everyone**, the default ring, which can't be deleted.

A PC's Updates tab shows its ring and why.

### Deadlines and restarts

- Updates install in the **maintenance window** first. PCs that are off in the window install quietly the next time they're on, once the deadline is near.
- At the **deadline** the update installs whenever the PC is on.
- **Restarts are never forced by default.** The DeviceHaven app shows a **restart planner**: restart now, after work, tonight, tomorrow morning, or a time the person picks, up to the deadline.
- Reminders: one notice after installing, then every few hours on the last day, then hourly after the deadline (snooze is 1 hour at most). An overdue PC shows as **Restart overdue** on the Restarts report.
- PCs **restart by themselves only when nobody is signed in**, and only in the maintenance window (kiosks, shared PCs).
- A ring can turn on **Restart anyway after a 15-minute warning** at the deadline. It is off by default and explains that unsaved work can be lost.
- Windows' own automatic restarts are turned off on PCs in rings, so DeviceHaven's prompts are the only ones people get.

### Urgent fixes

**Push to all now** on an update skips the waits, the gates and the maintenance windows (for example, a security fix that's being attacked). It does **not** skip the "no forced restarts" rule; the deadline becomes the next day.

## 3. Navigation

Updates becomes its own area in the left menu, after Apps.

| Left menu: Updates | |
|---|---|
| Overview | Are we patched: this month's update ring by ring, why PCs are behind, what's coming up |
| **Update rings** | The rings, in order, and each ring's settings |
| *Windows:* Quality updates | Each monthly update and where it is in every ring: Pause, Push to all now, Approve, Decline, Roll back |
| *Windows:* Feature updates | Windows versions on your PCs, the version each ring keeps PCs on, and readiness |
| *Windows:* Drivers and firmware | Driver, BIOS and firmware updates from Windows Update and the PC makers' tools |
| *Apps:* App updates | The same page as in Apps (new versions waiting, holds) |
| *Monitor:* PCs behind and why | Every PC missing an update it should have by now, the reason in words, and the fix |
| *Monitor:* Restarts | PCs waiting for a restart, their planned time, overdue ones |
| *Monitor:* Update history | Every install, with its result |

## 4. The screens

1. **Overview** (`updates-redesign/01.png`): PCs up to date, waiting for a restart, failed, offline and on an unsupported Windows version. Then this month's update ring by ring, why PCs are behind, and what happens next.
2. **Update rings** (`02.png`): the rings in order, with what each does for Windows, drivers and apps, who's in it, and this month's progress.
3. **A ring's Windows updates** (`03.png`): what installs by itself, how long to wait, the deadline, with a timeline of real dates. New Windows versions are held until you pick one.
4. **A ring's Apps** (`04.png`): when app updates go in, what happens if the app is open, per-app exceptions, and other programs found on PCs.
5. **Installs and restarts** (`05.png`): the maintenance window, the restart planner, reminders, and the off-by-default "restart anyway", with a preview of what people see.
6. **Assigned to, and when the ring starts** (`06.png`): groups, smart groups, PCs and Excluded, the one-ring-per-PC rule, and the gate to the ring before.
7. **Quality updates** (`07.png`): each update's progress in every ring, with Pause, Push to all now, Decline and Roll back. Approvals live here for rings set to "Only the ones I approve".
8. **Feature updates** (`08.png`): Windows versions, the version per ring, and why each PC can or can't move up (disk space, a Microsoft safeguard hold, hardware).
9. **Drivers and firmware** (`09.png`): driver and BIOS updates in one list with approvals. BIOS updates install only on mains power, suspend BitLocker for one restart, and wait for the person to restart.
10. **PCs behind and why** (`10.png`): each PC that's behind, the reason in plain words, how long, and a one-click fix: clean up disk, repair Windows Update, wake, remind, or approve a driver.
11. **On the PC: the restart planner** (`11.png`): the Updates page of the DeviceHaven app (Windows app step 3). What's waiting, and when to restart.

## 5. Moving what you have today

| Today | Becomes |
|---|---|
| A group's update settings | A **ring** assigned to that group. Groups with the same settings share one ring. The default group's settings become **Everyone** |
| "Install Windows updates by itself": off / security / all | **Install automatically**: only ones I approve / only security and critical / all quality updates |
| Windows delay in days | **Wait after release** |
| Deadline days (none) | **Deadline** (none stays none: "No deadline") |
| "Wait until it's installed on group X, on N% of its PCs" | **When this ring starts**: wait for the ring that group is in |
| Skip drivers | **Drivers and firmware**: off |
| App updates: off / listed apps / all, and the app delay | **Apps** tab: the delay, the listed apps as exceptions, "all" as "Update other programs too" |
| Maintenance window | **Maintenance window** |
| Restart deadline (Settings) | **Reminders** and the deadline in each ring |
| Updates page approvals and declines | **Quality updates** and **App updates**; existing approvals, declines and history stay |
| Driver and BIOS updates button on a PC | **Drivers and firmware**; the button stays on the PC for a one-off check |
| Windows Update settings in Policies | Still there, marked "Overruled by the update ring" on PCs in rings, as "Only DeviceHaven installs Windows updates" does today |
| Reports > Patch status | **Overview** and **PCs behind and why** |

Nothing is lost. The update history stays, and the Groups page links to each group's ring.

## 6. Build order

1. **Rings**: the ring model, moving today's group settings into rings, the Update rings list, and a ring's Windows updates, Assigned to and gate. The server approves updates by ring instead of by group.
2. **Quality updates and Overview**: per-ring progress, Pause, Push to all now, Decline, Roll back.
3. **Installs and restarts**: the maintenance window, reminders, no forced restarts, and the restart planner in the DeviceHaven app (Windows app step 3).
4. **Feature updates**: the version per ring, readiness checks, and upgrades.
5. **Drivers and firmware**: Windows Update drivers and the makers' tools in one list, with ring rules and approvals.
6. **Apps in rings**: app update timing and exceptions per ring (with Apps step 6, App updates).
7. **Reports**: PCs behind and why, Restarts, Update history, and the fixes (clean up disk, repair Windows Update, wake, remind).

## 7. Questions for you

- When you upgrade, should DeviceHaven also create **Test PCs** and **Pilot** rings for you (empty, ready to fill), or only turn your existing group settings into rings?
- Is **"never force a restart; hourly reminders after the deadline"** the right default for every ring, with automatic restarts only when nobody is signed in?
- Should new **Windows versions** (feature updates) always wait for you to pick them, even on Test PCs?
- Should **BIOS and firmware** updates default to "only ones you approve" in every ring except Test PCs?
- Should **Push to all now** also be able to force a restart, or keep the "never forced" rule even for urgent fixes?
