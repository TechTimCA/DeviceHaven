# Imaging redesign: its own area, like Autopilot with a network install

Status: design for approval. Nothing is built yet. The screenshots are mockups with made-up data.

## 1. The problem it solves

Imaging works, but today it is one long page under Devices, with eleven cards stacked one under another:

- **Images**, with a nine-tab editor (Basics, Windows image, Out-of-box experience, Accounts, Enrolment and join, Personalization, Device settings, Apps and scripts, Answer file). Builds, the monthly rebuild and the builder PC are tucked inside Basics.
- **PCs setting up** (setup runs, with retry, skip and stop) and **Network installs** (Windows PE, router settings, PCs waiting with a code, recent network starts). They describe the same install in two places, with two different progress displays.
- **Pre-staged PCs**, **Windows ISOs**, **Driver packs**, **Windows updates**, **Files for images** and **Captures**, all on the same page.
- **USB boot stick** and **New image** buttons at the top.

There is no answer to "can I image a PC right now?" or "how far along is that laptop?" without scrolling through all of it. It isn't clear which image changes need a rebuild and which apply straight away, or what happens when an unknown PC starts from the network.

## 2. The model

Nothing about how an install works changes. It is still:

**PC starts** (from the network, or a USB drive) **→ Windows PE → disk → image → drivers → Windows setup → enrol → apps and steps.**

What changes is that each part gets its own clear place:

| Part | What it is |
|---|---|
| **Image** | Windows set up your way. Has **builds** (made on your image builder PC, kept so you can go back) and **settings that apply at install** (accounts, join, enrolment, the steps after install). Each tab says whether it needs a build |
| **Network boot** | Turning it on, your router's two values, and **rules** for what happens to pre-staged PCs, PCs DeviceHaven already knows, and new ones |
| **USB drives** | A **full installer** (works anywhere, made per build) or a **boot stick** (small, connects to the server, never goes out of date) |
| **Pre-staged PCs** | PCs you know are coming, by serial or network address, with a name, group and (optionally) an image. Like Windows Autopilot, without a Microsoft account |
| **Install** | One record per PC from its first network start to its last step, with one progress bar, a timeline and Try again / Skip / Stop |
| **Library** | What images are made from: Windows ISOs, drivers by model, Windows updates, files, and reference PCs to capture |

## 3. Navigation

Imaging moves out of Devices into **its own area in the left menu**, after Updates.

| Left menu: Imaging | |
|---|---|
| Overview | Live installs, anything waiting for you, and a readiness checklist |
| **Images** | Every image, its current build and where it's used; open one for its tabs |
| *Install:* Network boot | Set up, PCs waiting, Rules |
| *Install:* USB drives | Full installer or boot stick |
| *Install:* Pre-staged PCs | PCs you know are coming |
| *Monitor:* Installs | Every install with its progress; open one for its timeline |
| *Monitor:* Network starts | Every PC that tried to start from the network and how far it got (today's "Recent network starts") |
| *Library:* Windows ISOs, Drivers, Windows updates, Files, Reference PCs | What images are made from |
| *Settings:* Image builder | The builder PC, the monthly build, builds to keep, storage |

## 4. The screens

1. **Overview** (`imaging-redesign/01.png`): installing now, installed this week, stopped on a step, waiting at network start, and images missing this month's update. Live installs with a progress bar each, recent installs, and a checklist: network boot on, router seen, builder online, image age, storage.
2. **Images** (`02.png`): each image with its Windows version and build number, current build, status (Ready, Building, Missing this month's update, Last build failed), where it's used and how it installs.
3. **An image's page** (`03.png`): opens on an **Overview** of what's in it in plain words, its builds (go back to an earlier one), where it's used and when it builds next. The editor's tabs stay; tabs that change what's inside Windows are marked **build**.
4. **After install** (`04.png`): today's "Apps and scripts" becomes three phases: while Windows sets up (enrol, join, Wi-Fi), once the PC is enrolled (ordered steps, each with a **condition** and what to do if it fails), and at first sign-in. It also shows the apps the PC's group adds.
5. **Network boot: set up** (`05.png`): three numbered steps with live checks: turn it on, your router's two values with copy buttons and UniFi steps, and "is it working?" from the last PC that tried.
6. **Network boot: PCs waiting** (`06.png`): each PC shows the code on its screen, its model, serial and disk, and whether DeviceHaven already knows it. You pick the image, name and group in place. A PC that was enrolled before keeps its name and group.
7. **Network boot: rules** (`07.png`): what happens to pre-staged PCs, known PCs and new PCs, the default image, start-from-disk after an install, and how long a waiting PC waits.
8. **USB drives** (`08.png`): the full installer and the boot stick side by side, what each needs, and each image's full installer with its build.
9. **Pre-staged PCs** (`09.png`): live status (waiting, installing, installed as), import a list from an order, and "replaces" for a PC taking over from an old one.
10. **Installs** (`10.png`): today's network sessions and setup runs joined into one list, one bar per PC across the eight stages, and what it's doing now in words.
11. **One PC's install** (`11.png`): a timeline with times and sources, a failed step's output with Try again, Skip, Edit the script or Stop, and downloadable Windows setup logs.
12. **Drivers** (`12.png`): driver packs listed by the models you actually have. DeviceHaven fetches the official pack from Dell, HP or Lenovo, says when a newer one is out, and flags models with no pack.
13. **Reinstall a PC** (`13.png`): from a PC, an image or the Overview. Pick the image, keep the name and group, now or at the next network start, with a warning and an optional message to the person.

## 5. Moving what you have today

| Today | Becomes |
|---|---|
| Imaging page under Devices | **Imaging** area in the left menu; Devices keeps a link |
| Images card and the image editor | **Images** and the image's page, with the same tabs plus **Overview** and **Builds** |
| Basics tab: builds to keep, monthly rebuild, builder PC | Builds on the image's **Builds** tab; the builder PC and schedule under **Image builder** |
| Windows image tab, Out-of-box experience, Accounts | **Windows** and **Setup and accounts** tabs |
| Enrolment and join | **Join and enrol** tab |
| Apps and scripts | **After install** tab, in phases. Existing steps keep their order and "continue on error" |
| Network installs card: Windows PE, router settings | **Network boot › Set up** |
| PCs waiting (code, approve, reject) | **Network boot › PCs waiting** |
| Recent network starts | **Network starts** |
| "Pre-staged PCs with an image install right away" | **Network boot › Rules**, same default |
| Start from disk after an install | **Network boot › Rules**, same default (on) |
| PCs setting up (retry, skip, stop) | **Installs** and one PC's timeline |
| Pre-staged PCs card | **Pre-staged PCs** |
| USB boot stick button, image downloads | **USB drives** |
| Windows ISOs, Driver packs, Windows updates, Files for images, Captures | **Library**; Captures becomes **Reference PCs** |
| Reinstall on a PC's page | **Reinstall a PC**, also from an image and the Overview |

Nothing is lost. Images, builds, pre-staged PCs, driver packs, files and install history all stay.

## 6. Build order

1. **The area and the Overview**: Imaging in the left menu with its area menu, the Overview with its readiness checklist, and today's cards moved to their own pages (Network boot, USB drives, Pre-staged PCs, Library) without changing how they work.
2. **Images and their page**: the Images list with status and "where it's used", the image Overview, Builds (go back to a build), and the **build** marks on tabs.
3. **Installs**: network sessions and setup runs joined into one install record, the Installs list with one bar per PC, and one PC's timeline with Try again, Skip, Stop and setup logs.
4. **Network boot**: Set up with live checks, PCs waiting with model, disk and "already known", and Rules (known PCs keep their name and group; optional auto-install on trusted networks).
5. **After install in phases**: conditions on steps (laptop, desktop, TPM, model, name) and first sign-in commands.
6. **USB drives and Pre-staged PCs**: the two kinds side by side, live pre-staged status, list import and "replaces".
7. **Drivers by model**: packs listed by your models, fetched from Dell, HP and Lenovo's catalogs, with "newer available".
8. **Reinstall a PC**: the panel, with the message to the person, from a PC, an image or the Overview.

## 7. Questions for you

- **Unknown PCs at network start**: keep "wait for me to approve" as the only choice, or offer "install the default image without asking" for networks where you trust every PC?
- **PCs DeviceHaven already knows**: offer a reinstall that keeps the name and group (as in the mockup), or always start them from the disk unless you've asked for a reinstall?
- **Driver packs from Dell, HP and Lenovo**: fetch them automatically for every model you have, or only when you press "Get packs for my models"?
- **Full USB installers**: keep making them per build, or push the boot stick as the main USB option and keep the full installer for places with no network?
- Anything on today's page you use a lot that should be on the **Overview**?
