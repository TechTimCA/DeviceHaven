# Console redesign: one place for everything you set on PCs

Status: **draft for review**. Nothing here is built yet. The screenshots are mockups made with the console's real styles and made-up data.

## 1. The problem

Today the same kind of change can be made in three places, and each works a little differently:

| Where | What it holds | How it reaches PCs |
|---|---|---|
| **Group settings** (a group's own settings) | About 140 settings (branding, Defender, firewall, lock screen, Windows Update, browsers, USB, power...), plus printers, Wi-Fi, certificates, admin rights, local admin password, blocked apps, remote access | Every PC in the group |
| **Configurations** | The same "Windows settings" list, plus Windows Update, printers, Wi-Fi, certificates, browser, admin rights, programs/USB, admin password, remote access | Groups and PCs, with exclusions |
| **Policies** | A separate catalog of about 120 settings, written as local Group Policy and read back | Groups, smart groups and PCs, with exclusions and a priority |

So "turn off the camera" or "what happens when the lid closes" can be set in more than one place, it isn't obvious which one wins, and the status is shown differently in each.

## 2. Principles

1. **One home per kind of thing.** Everything you set on a PC is a *configuration profile*. Groups only hold PCs.
2. **Every change goes through the same steps:** Basics → Settings → Assignments → Review. Editing later uses the same steps.
3. **Nothing is saved without seeing what it does.** Review shows each setting, its value and the exact registry write, who it reaches, and any conflict.
4. **Every setting offers all of its options** (for example every lid action, every sleep time), and starts as *Not configured*.
5. **Status is shown the same way everywhere:** for the profile, for each setting, and for each PC, with the reason in words.
6. **Conflicts are never silent.** Each profile has a priority; the lower number wins and the console says so.
7. **Existing setups keep working.** Current group settings, Configurations and Policies are moved into profiles automatically, with no change on the PCs.

## 3. New navigation

| Section | Pages |
|---|---|
| (top) | Overview, Devices, Alerts |
| Manage | Groups, **Configuration**, Compliance, Scripts and remediations |
| Software | Apps, Updates |
| Security | Security score, Vulnerabilities, Defender, Baselines |
| Deployment | Enrolment, Imaging |
| Automation | Schedules, Automations |
| Administration | Reports, Settings, Audit log |

Where today's pages go:

| Today | New home |
|---|---|
| Policies, Configurations, group settings | **Configuration** (profiles) |
| A group's update rules and maintenance windows | **Updates › Update rings** |
| Packages | **Apps** |
| Add devices | **Enrolment** |
| Agent settings, Technicians, Approvals, Backup | **Settings** (Administration) |
| Baselines | Baselines, checked against profiles |

## 4. Concepts

- **Group:** a list of PCs (static, or smart by a rule). A group page shows what's assigned to it, read-only, with links.
- **Configuration profile:** one of two types:
  - **Settings catalog:** pick any settings from the catalog (DeviceHaven's own settings, Windows' own templates read from a PC, and Edge/Chrome/Office/Firefox templates downloaded by a PC from the vendors).
  - **Template:** a guided form for things that aren't single settings: Wi-Fi, printers, certificates, local admin password, admin rights, blocked apps and USB, remote access, browser home page and extensions, custom registry values.
- **Assignments:** included groups/PCs and excluded groups/PCs. Exclusion always wins. The page shows how many PCs it reaches before you save.
- **Priority and conflicts:** settings catalog profiles have a priority. When two set the same setting differently on a PC, the lower number wins and the other shows *Conflict* with the reason.
- **Status:** Succeeded, Error, Conflict, Pending (offline) and Not applicable, for the profile, each setting and each PC.
- **History:** every change with who, when, what changed (old → new) and an optional reason.
- **Compliance:** rules a PC must meet (BitLocker on, Defender up to date, OS version...), with what happens when it doesn't (alert, mark non-compliant).
- **Scripts and remediations:** a detect script and a fix script that run on a schedule, with results per PC.
- **Update rings:** how fast Windows updates are approved and installed for a set of PCs, replacing group update rules.

## 5. The steps, screen by screen

### 5.1 The Configuration page
One list of every profile, its type, who it's assigned to, how it stands on the PCs, and its priority. Tabs for Conflicts, Status by PC, Template sources (where the Windows/Edge/Chrome/Office/Firefox templates come from) and History.

![Configuration profile list](console-redesign/01.png)

### 5.2 Create profile: pick a type
Settings catalog first, then the templates, each with one line saying what it does.

![Choose a profile type](console-redesign/02.png)

### 5.3 Step 1, Basics
Name, description and priority.

![Basics](console-redesign/03.png)

### 5.4 Step 2, Add settings
Search or browse by area and heading. Tick a whole heading (like *Lid and buttons*) or single settings. The right side explains the selected setting, which Windows versions it works on, and what each choice writes on the PC.

![Add settings](console-redesign/04.png)

### 5.5 Step 2, Choose values
Settings are grouped in cards by heading. Each setting starts as *Not configured*; picking a value shows exactly what it writes. A card can be removed whole.

![Settings step](console-redesign/05.png)

### 5.6 Step 3, Assignments
Included and excluded groups or PCs side by side, and how many PCs that reaches.

![Assignments](console-redesign/06.png)

### 5.7 Step 4, Review and create
Every setting, its value and registry write, who it reaches, and any conflict, with an Edit link per section. Nothing is saved until **Create**.

![Review and create](console-redesign/07.png)

### 5.8 After creating: the profile's own page
Status for the whole profile, for each setting, and the PCs with a problem first, with the reason in words.

![Profile overview](console-redesign/08.png)

### 5.9 Changing a profile: Properties
The same sections as Review, each with its own **Edit** link that opens that step only.

![Properties](console-redesign/09.png)

### 5.10 Saving a change
Before saving, a panel shows what changes (old → new), the registry changes on the PCs, what takes over when a setting is removed, and a reason box kept in History.

![Save changes](console-redesign/10.png)

### 5.11 On each PC: a Configuration tab
Every profile and setting the PC gets, its status, and the reason for an error or conflict. **Exclude this PC from a profile** works from here.

![Device configuration tab](console-redesign/11.png)

### 5.12 Groups only hold PCs
A group page lists its members and, read-only, what's assigned to it: profiles, update ring, apps and remediations.

![Group page](console-redesign/12.png)

### 5.13 Updates › Update rings
Update rules move out of groups into rings: which Windows and app updates are approved and when, the maintenance window, and who each ring is assigned to. Rings are made and assigned the same way as profiles; the approval queue stays on the same page.

![Update rings](console-redesign/13.png)

## 6. Moving existing setups

Done automatically on the first start of the new version, once:

1. Each group's settings become a settings catalog profile named after the group ("Finance settings"), assigned to that group.
2. Each group's printers, Wi-Fi, certificates, admin rights, admin password, blocked apps and remote access become template profiles assigned to that group.
3. Each Configuration becomes a profile with the same targets and exclusions.
4. Each Policy becomes a settings catalog profile with the same settings, custom registry values, targets and priority.
5. Group update rules and maintenance windows become update rings.
6. Where two moved profiles set the same setting differently, the one that won before gets the lower priority number, so the PCs end up exactly as they are now. Those show on the Conflicts tab so you can tidy them up.

A summary page lists what was moved. The old data is kept (read-only) for one version in case something needs to be checked.

## 7. What stays the same

The agent, how settings are written and read back on PCs, imaging and PXE, the setup builder, remote screen, installers, sign-in (passkeys, MFA, Entra), API keys and approvals. The redesign is the console and the server's data model around them.

## 8. Build order

1. **Profiles core:** profile model, assignments, priority, conflicts, status, history; the Configuration list and the four-step wizard for settings catalog profiles (screens 1–10).
2. **Templates:** Wi-Fi, printers, certificates, admin password, admin rights, blocked apps/USB, remote access, browser, custom registry.
3. **Migration** of group settings, Configurations and Policies; groups become membership only (screen 12); device Configuration tab (screen 11).
4. **Update rings** (screen 13).
5. **Template sources:** Windows templates read from a PC, Edge/Chrome/Office/Firefox downloaded by a PC (already started).
6. **Scripts and remediations.**
7. **Compliance.**

Each step is published separately and nothing breaks between steps: old pages stay until their replacement is ready.

## 9. Questions for review

1. Are these the steps you want for making a change (Basics → Settings → Assignments → Review, and the save confirmation when editing)?
2. Should the reason for a change be optional (as shown) or required?
3. Should a change to a profile apply straight away, or should there be an option to require a second admin's approval (approvals already exist)?
4. Is the navigation right, or should anything move?
