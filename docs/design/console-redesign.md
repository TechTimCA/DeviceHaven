# Console redesign, version 2: an admin center built around Group Policy

Status: **draft for review**. Nothing here is built yet. The screenshots are mockups with made-up data.

The first draft was rejected. This version follows the two products you chose:

- **Microsoft Intune** for the look and the layout: admin center, left menu, blades, command bars, tabs, and status on every list.
- **Group Policy in Active Directory** for how settings work: GPOs, linking, link order, Enforced, inheritance, the GPO editor, the setting window and gpresult.

## 1. The problem it solves

Today the same kind of change can be made in three places, and each works differently:

- a group's own settings
- Configurations
- Policies

It isn't clear which one wins, and status is shown three different ways.

In this design there is **one** thing: the **Group Policy Object (GPO)**. Every setting, printer, Wi-Fi network, certificate, local account and registry value you put on PCs lives in a GPO. A GPO does nothing until it is linked to a group.

## 2. How it works (the AD model)

| AD Group Policy | DeviceHaven |
|---|---|
| Domain | **DeviceHaven** (all PCs) at the top of the tree |
| Organisational units (OUs) | **Groups**, which can nest (Head office › Finance). Smart groups (rule-based) can also have GPOs linked |
| GPO | GPO, with **Computer Configuration** and **User Configuration**, each with **Policies** and **Preferences** |
| Linking, link order | Link a GPO to any group; link order decides who wins inside a group |
| Enforced, Block inheritance | Same: an Enforced link wins over everything below it, and a group can block inheritance |
| Security filtering | **Applies to**: only some PCs or groups among those linked |
| (none in AD) | **Excluded**: PCs or groups that never get it; an exclusion always wins |
| WMI filter | **Smart filter**: a rule checked on each PC (for example "laptops only") |
| GPO status (Enabled, User settings disabled...) | Same |
| Administrative Templates (ADMX) | Same tree: DeviceHaven's own catalog, plus Windows, Edge, Chrome, Office and Firefox templates fetched automatically |
| Group Policy Preferences, with Create / Replace / Update / Delete and item-level targeting | Same, for printers, Wi-Fi, certificates, drive maps, local users and groups, registry, files, shortcuts, scheduled tasks and services |
| Starter GPOs | Same: ready-made sets (security baseline, kiosk, shared PC, classroom) |
| gpupdate, gpresult / RSoP | **Refresh policy now**, and a **Group Policy results** tab on every PC |
| Group Policy Modelling | "What if this PC moved to that group?" |
| GPO backup and import | Same, including importing a GPO backup exported from a real domain |

On top of AD, from Intune:
- live status per GPO, per setting and per PC
- a change history with who, when, old → new and a reason
- a review before anything reaches PCs
- an optional "test on a few PCs first" rollout

## 3. Navigation

| Left menu | Inside it |
|---|---|
| Home, Dashboard, All services | |
| **Devices** | Overview, All devices, Monitor · *Manage devices:* **Group Policy**, Compliance, Scripts and remediations, Update rings · *Device onboarding:* Enrolment, Imaging · *Analyse:* Group Policy results, Group Policy modelling |
| Apps | Apps and packages, assignments |
| Endpoint security | Security score, Defender, Vulnerabilities, Baselines |
| Reports | |
| Groups | Groups and nesting, members |
| Administration | Settings, technicians and roles, approvals, API keys, backup, audit log |
| Troubleshooting + support | |

## 4. The screens, step by step

### 4.1 Group Policy Objects
One list of every GPO, with what it's linked to, its GPO status, how many settings and preferences it has, and how it stands on PCs. The command bar has Create, Copy, Import and Back up.

![Group Policy Objects](console-redesign/01.png)

### 4.2 Links by group (like Group Policy Management)
A tree of groups nested like OUs. Each group shows:
- its linked GPOs, with link order (arrows to reorder), Enforced and Link enabled
- the full inheritance order, with a reason for each position

![Links by group](console-redesign/02.png)

### 4.3 The GPO editor (like Group Policy Management Editor)
**Computer Configuration** and **User Configuration** each hold Policies and Preferences, with Administrative Templates in folders. The list shows each setting's **State** (Not configured, Enabled, Disabled), its value and its comment, and the left side describes the selected setting. You can search across the whole tree or show configured settings only. Changes are held until you choose **Review and save**.

![GPO editor](console-redesign/03.png)

### 4.4 The setting window
Double-click a setting to open it:
- **Not configured / Enabled / Disabled**
- a comment and the Windows versions it works on
- **Options** with every possible choice (here: Do nothing, Sleep, Hibernate, Shut down)
- **Help** in plain words
- **Previous setting** and **Next setting**

What it changes in the registry is there but folded away.

![Setting window](console-redesign/04.png)

### 4.5 Preferences: printers, Wi-Fi, certificates, local users...
These live in the same GPO under Preferences, as in AD. Each item has:
- an **action**: Create, Replace, Update or Delete
- an order
- optional **item-level targeting**, to narrow one item to some PCs without making another GPO

![Preferences: printers](console-redesign/05.png)

### 4.6 A GPO's Scope tab
Links, **Applies to** (security filtering), **Excluded**, and a **Smart filter**, plus how many PCs it reaches and why. The other tabs are Overview, Details, Settings (a report of only the configured settings), Device status and History.

![Scope tab](console-redesign/06.png)

### 4.7 Review and save
Before anything reaches PCs, the review shows:
- old → new for each change
- conflicts, here an Enforced GPO that keeps its value
- who it reaches
- **when** it applies: now (like gpupdate /force), at the next refresh, or on a test group first
- a reason, kept in History

![Review and save](console-redesign/07.png)

### 4.8 Group Policy results on each PC (like gpresult)
- the GPOs applied, in precedence order
- the GPOs not applied, and why
- every winning setting, with which GPO it came from, which GPOs lost, and any error in words

![Group Policy results](console-redesign/08.png)

### 4.9 Create a GPO
Give it a name, then choose where to start: empty, a starter GPO, a copy, or an import from Active Directory. Linking it is optional. It then opens in the editor.

![Create a GPO](console-redesign/09.png)

## 5. Moving what you have today

Done automatically, once, on the first start of the new version:

1. Each group's settings become a GPO named after the group, linked to that group. Its printers, Wi-Fi, certificates, admin rights and so on become Preferences in that GPO.
2. Each Configuration becomes a GPO with the same targets (links) and exclusions.
3. Each Policy becomes a GPO with the same settings, custom registry values (as Registry preferences), targets and order.
4. Where two of them set the same thing differently today, the link order is set so the one that wins today still wins. Your PCs end up exactly as they are now.
5. Group update rules become **Update rings**.

## 6. What stays the same

These don't change:
- the agent, and how settings are written and read back on PCs (it already writes real local Group Policy)
- imaging, PXE and the setup builder
- remote screen, installers and sign-in

## 7. Build order

1. New admin-center look and menu (the existing pages move into it).
2. GPOs: model, links, link order, Enforced, inheritance, Applies to, Excluded; the GPO list and the Links by group page.
3. The GPO editor and the setting window, with review and save and History.
4. Group Policy results on each PC, and Refresh policy now.
5. Preferences (printers, Wi-Fi, certificates, local users and groups, registry, drive maps...), with item-level targeting.
6. Moving existing setups.
7. ADMX templates (Windows from a PC, Edge/Chrome/Office/Firefox from the vendors), starter GPOs, backup/import.
8. Update rings, remediations, compliance, modelling.

Each step is published on its own, and old pages stay until their replacement is ready.
