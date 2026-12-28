<div align="center">

<img src="src/TidyWindow.Desktop/Assets/Brand/logo-512.png" alt="TidyWindow logo" width="96" />

# TidyWindow

**Install your apps. Find your files. Keep Windows tidy.**

A native Windows app that puts package managers, cleanup and everyday repairs in one place.<br />
See what will change **before** it runs, with saved originals for the changes you can undo.

[![Build](https://img.shields.io/github/actions/workflow/status/Cosmos-0118/TidyWindow/ci.yml?branch=main&style=flat-square&label=build)](https://github.com/Cosmos-0118/TidyWindow/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/Cosmos-0118/TidyWindow?style=flat-square)](https://github.com/Cosmos-0118/TidyWindow/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/Cosmos-0118/TidyWindow/total?style=flat-square)](https://github.com/Cosmos-0118/TidyWindow/releases)
[![Stars](https://img.shields.io/github/stars/Cosmos-0118/TidyWindow?style=flat-square)](https://github.com/Cosmos-0118/TidyWindow/stargazers)
[![MIT license](https://img.shields.io/badge/license-MIT-green?style=flat-square)](LICENSE)
![Windows 10 | 11](https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square&logo=windows11&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![WinUI 3](https://img.shields.io/badge/UI-WinUI%203-0078D4?style=flat-square)

**[Download](https://github.com/Cosmos-0118/TidyWindow/releases/latest)** &nbsp;·&nbsp;
**[Features](#features)** &nbsp;·&nbsp;
**[Themes](#themes-and-interface)** &nbsp;·&nbsp;
**[Security](#built-to-be-trusted)** &nbsp;·&nbsp;
**[Build](#build-from-source)** &nbsp;·&nbsp;
**[Docs](#documentation)** &nbsp;·&nbsp;
**[Report a bug](https://github.com/Cosmos-0118/TidyWindow/issues/new/choose)**

<br />

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/hero-dark.png" />
  <img src="docs/images/hero-light.png" alt="TidyWindow Install Hub showing PowerToys results from WinGet, Chocolatey, Scoop and the Microsoft Store, in front of the Tune page" width="100%" />
</picture>

</div>

> [!NOTE]
> **This is TidyWindow 5, rebuilt from the ground up with WinUI 3.** The previous v4.x app lives on the [`legacy`](https://github.com/Cosmos-0118/TidyWindow/tree/legacy) branch and is no longer developed. The two versions share no code.

## Why TidyWindow?

Finding an app, fixing a broken install and clearing old caches usually means bouncing between package managers, Settings and a terminal. TidyWindow brings those jobs together and explains what each action does in plain words.

|  |  |
| :-- | :-- |
| **Four package sources, one search** | WinGet, Microsoft Store, Chocolatey and Scoop are searched together. Review the install, then follow it in a shared queue. |
| **Reviewed catalogs** | **83** Tune settings, **64** Quiet Windows items, **102** Debloat entries, **88** Cleanup rules and **52** Fixes come from small catalogs built into the app. See the change, its permissions and any restart requirement before you run it. |
| **A way back, and a guard** | Reversible tools save the original state first. Drift guard shows what Windows Update or an app quietly undid, and profiles carry your setup to another PC. |
| **Native Windows** | WinUI 3 controls, 23 built-in themes and desktop integration, written in C# on .NET 10. |

## Download

**Windows 10 (build 19041 / version 2004) or later · x64.** The downloads include .NET and the Windows App SDK, so there is nothing else to install.

| | Download | How to use it |
| :-- | :-- | :-- |
| Installer | `TidyWindow-Setup-<version>.exe` | Run it from [the latest release](https://github.com/Cosmos-0118/TidyWindow/releases/latest). Installs for all users by default, asks for administrator permission once during setup and adds a Start menu entry. The first page offers a per-user install instead. |
| Portable | `TidyWindow-<version>-win-x64.zip` | Extract the whole archive into a folder and run `TidyWindow.Next.exe`. Keep the helper folders alongside it. |

> [!IMPORTANT]
> **Where the app lives matters.** Windows-wide changes run through a helper program that starts from the install folder each time you approve an administrator prompt. In the default location, Program Files, only administrators can change that folder. A per-user install or the portable ZIP puts the app in a folder your account can write to, so any program running as you could swap the helper before your next approved prompt, and the prompt would then approve that program. If you choose one of those, put the folder somewhere only administrators can change, or accept that trade-off.

Each release also carries `SHA256SUMS.txt` and a build attestation (`gh attestation verify`) that records which workflow run produced the files. [Build from source](#build-from-source) shows how to check a download.

**Your first five minutes**

1. Open **Overview** to see which package managers are available. It offers setup help for missing ones, and you only need one to start.
2. Open **Install Hub**, search for an app and review the package and source before installing. **Queue** shows progress and command output.
3. Explore **Cleanup**, **Tune**, **Unstick** and the other tools when you need them. Each page explains the actions it offers.

## Features

### Apps and packages

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/install-hub-dark.png" />
  <img src="docs/images/install-hub-light.png" alt="TidyWindow Install Hub listing PowerToys from Chocolatey, WinGet, Scoop and the Microsoft Store" width="100%" />
</picture>

Results keep their package ID, version and source visible, so you always know what you are installing and from where.

- **Install Hub**: search WinGet, Microsoft Store, Chocolatey and Scoop together and review an install before it starts. An optional **Fast WinGet downloads** toggle in Settings switches WinGet to direct downloads instead of Delivery Optimization, and Microsoft Store updates are detected.
- **Installed**: browse packages, check versions, update, uninstall (including packages installed more than once) or hold. Apps no package manager covers are updated from their own GitHub releases or built-in update feed, portable ones included, after the download is checked. Read what is new, skip a version, turn updates off per app, or tell TidyWindow which repository an app comes from. Known blockers are dealt with before an operation starts.
- **Queue**: installs, updates and uninstalls from every page share one queue and run one at a time.
- **Overview → Terminal**: optionally set up a themed terminal (Catppuccin Mocha, Starship, PowerShell 7 and Windows Terminal), with a backup first and an undo.

### Clean up and find

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/cleanup-dark.png" />
  <img src="docs/images/cleanup-light.png" alt="TidyWindow Cleanup after a scan, with selectable cache categories, safety badges and sizes" width="100%" />
</picture>

Cleanup shows each category and its size before you clean. Old installers and unfinished downloads are held for 14 days so you can restore them.

- **Cleanup**: 88 rules for caches, temporary files and leftovers. Pick what to clear. Add your **Project folders** and Cleanup also finds build output and caches in your code projects (Rust `target`, .NET `bin`/`obj`, `node_modules`, CMake, Gradle, Python caches and more), one row per project, never ticked for you. Only folders the build tool itself marks are matched, and nothing tracked by Git or holding source is touched. See [how projects are checked](docs/cleanup-project-folders.md).
- **Storage Lens**: a map of where a drive's or folder's space went, read straight from the NTFS file table in seconds. It also compacts WSL 2 and Docker virtual disks or deletes one you no longer need, and finds duplicate files. Duplicates it clears are held for 14 days on its **Undo** tab. See [how it works](docs/storage-lens.md).
- **Scout**: find files and folders by name or path, with filters like `kind:pdf size:>10mb date:7d`.
- **Path Doctor**: see which program runs for a command and fix your PATH folders and their order.

### Tune, quiet and debloat

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/tune-dark.png" />
  <img src="docs/images/tune-light.png" alt="TidyWindow Tune listing reviewed registry settings with toggles, restart and permission badges" width="100%" />
</picture>

Every setting explains itself and shows its current state. Popular "registry boosters" with no proof behind them are left out on purpose.

- **Tune**: 83 reviewed registry settings in Speed, Cleaner and Comfort groups. Inspect values and put saved originals back.
- **Quiet Windows**: turn 64 reviewed background items off and back on, including telemetry, Windows AI features and optional services.
- **Startup**: choose what opens with Windows and restore an entry to its original state. **Keep off** stops stubborn apps from switching themselves back on, using a small helper (`TidyWindow.Guard.exe`) that is installed only while a rule exists and uses no processor time when idle.
- **Debloat**: remove default, promoted and manufacturer apps, Recall, OneDrive, Edge, Windows capabilities and optional features for every account, 102 catalog entries plus apps found on your PC, then put them back from the Removed tab.
- **Overview → Drift guard**: see which changes Windows Update or an app undid, and export or import a portable `.tidywindow` [profile](docs/profile-format.md).

### Fix what is broken

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/unstick-dark.png" />
  <img src="docs/images/unstick-light.png" alt="TidyWindow Unstick with one-press restarts for File Explorer, Start, Windows search and more, with live running indicators" width="100%" />
</picture>

Unstick restarts the things that get stuck, in seconds, and shows live whether each process or service is running. Fixes shows the commands before they run and streams live output.

- **Unstick**: restart File Explorer, Start, search, the clipboard or notifications, flush DNS, restart WSL and more. A separate section restarts sound, Bluetooth, the camera or the print queue and asks for administrator permission once.
- **Fixes**: 52 fixes for system files, Windows Update, networking, audio, apps and more, each of which checks first, repairs what is wrong and checks again.
- **Repair**: recover installs and uninstalls blocked by a cancelled or crashed installer, with backups of removed data. The **Leftovers** tab finds what an uninstaller left behind (folders in AppData and ProgramData, registry keys, startup entries and dead shortcuts), and after an uninstall from Installed a notice offers to review them. Folders go to Quarantine for 30 days and registry changes can be undone.
- **Crashes**: see which apps crash or freeze most and what failed, with typo-forgiving search such as `app:chrome since:7d`.
- **Lab**: compare a 15-second performance check with the previous one, switch power plans or change one app's priority for a while.
- **Overview → System info**: a PC overview and seven hardware health cards (Windows and security, processor, memory, graphics and displays, storage and drive health, battery, network), with details one click away and a **Copy specs** button. It needs no administrator permission, WMI or kernel drivers.

<details>
<summary><b>More screenshots</b></summary>
<br />

<table>
  <tr>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/overview-dark.png" />
        <img src="docs/images/overview-light.png" alt="TidyWindow Overview showing WinGet, Chocolatey and Scoop status" width="100%" />
      </picture>
      <br /><sub><b>Overview.</b> Package manager status and setup help.</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/drift-dark.png" />
        <img src="docs/images/drift-light.png" alt="TidyWindow Drift guard reporting that every change is still in place, with Import and Export buttons" width="100%" />
      </picture>
      <br /><sub><b>Drift guard.</b> What Windows or an app undid, plus profiles.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/quiet-dark.png" />
        <img src="docs/images/quiet-light.png" alt="TidyWindow Quiet Windows listing telemetry items that can be switched off and on" width="100%" />
      </picture>
      <br /><sub><b>Quiet Windows.</b> Turn background items off and back on.</sub>
    </td>
    <td width="50%" align="center" valign="top">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/images/fixes-dark.png" />
        <img src="docs/images/fixes-light.png" alt="TidyWindow Fixes showing standard Windows repairs as cards with their duration and steps" width="100%" />
      </picture>
      <br /><sub><b>Fixes.</b> Standard repairs, with the commands one click away.</sub>
    </td>
  </tr>
</table>

<sub>Real app captures; click an image on GitHub for the full-size view. Available items, package versions and results depend on your PC.</sub>

</details>

## Themes and interface

<img src="docs/images/themes-showcase.png" alt="Six TidyWindow themes side by side: Tokyo Night, Catppuccin Mocha, Ember, GitHub Light, Catppuccin Latte and Risograph" width="100%" />

**23 built-in themes**, and every one restyles the whole app:

- **13 Popular Dark** (the default is **Tokyo Night**) and **4 Popular Light** (the default is **GitHub Light**).
- **6 Originals**: Abyssal, Ember, Orchid Dusk, Red-Eyed Vireo, Risograph and Morning Fog.
- **Follow Windows** switches between a dark and a light favorite you choose separately.

The interface stays out of the way:

- A compact **icon rail** that expands on hover, with a gliding indicator for the current page.
- A **Radial Utility Orb** at the bottom left for Settings, Appearance, Logs, Queue and Updates.
- **`Ctrl+K`** jumps straight to Install Hub package search from anywhere in the app.
- Live process and service status where it helps, and expandable rows that show the facts, registry values or commands behind an item.
- An in-app **update dialog** with release notes.

## All tools at a glance

| Tool | What you can do |
| --- | --- |
| **Overview** | Four tabs: **Package managers** (status and setup help), **Terminal** (themed PowerShell 7 and Windows Terminal, undoable), **System info** (PC overview and hardware health) and **Drift guard** (what got undone, plus `.tidywindow` profiles). |
| **Install Hub** | Search WinGet, Microsoft Store, Chocolatey and Scoop together and review an install before it starts. |
| **Installed** | Browse installed packages by update, name, size or date, update them (from package managers, vendors or GitHub releases), skip or stop updates, uninstall or hold. |
| **Scout** | Find files and folders by name or path, filter by type or location, copy a path or open its folder. |
| **Cleanup** | 88 rules for caches and temporary files, with old installers and unfinished downloads held for 14 days. Add project folders to also clear build output and caches in your code projects. |
| **Storage Lens** | A map of where a drive's or folder's space went, one-click compaction or removal of WSL 2 and Docker disks, and a safe finder for duplicate files. Duplicates it clears are held for 14 days. |
| **Path Doctor** | See which program runs for a command and fix PATH folders and their order. |
| **Repair** | Recover installs and uninstalls blocked by an earlier cancelled or crashed installer, and sweep the leftovers of removed programs into Quarantine and Undo. |
| **Startup** | Choose what opens with Windows, restore an entry, or **Keep off** an app that re-enables itself. |
| **Quiet Windows** | 64 reviewed background items (telemetry, Windows AI, optional services) you can turn off and on. |
| **Tune** | 83 reviewed registry settings with inspectable values and saved originals. |
| **Debloat** | 102 catalog entries plus apps found on your PC, removed for every account and restorable. |
| **Fixes** | A read-only check that suggests the right fix, and 52 fixes to search yourself; inspect the commands first and follow live output. |
| **Unstick** | One-press restarts for File Explorer, Start, search, the clipboard, notifications and more. |
| **Lab** | A 15-second performance check, power plans and a temporary change to one app's priority. |
| **Crashes** | Which apps crash or freeze most and which Windows problems happened. Reads Windows' own records only when opened. |
| **Queue** | Follow installs, updates and uninstalls from every page, one operation at a time. |
| **Logs** | Outcomes and problems that need attention, without a stream of routine activity. |

Scout can search a chosen folder on its own. Searching Home or This PC uses [Everything](https://www.voidtools.com/)'s local index, and Scout offers setup when it is missing.

## Built to be trusted

A tool that changes Windows should keep the action and its consequences visible. TidyWindow keeps the administrator part of its work apart from everything else.

| | |
| :-- | :-- |
| **The app stays unelevated** | The UI always runs as your ordinary account and refuses "Run as administrator". Windows-wide changes run in a separate helper, `TidyWindow.CleanHost.exe`, which starts with administrator rights only after you approve the Windows prompt, over a private named pipe that only your account and administrators can open. |
| **Elevate once, if you want** | By default every Windows-wide change asks for permission on demand. **Elevate once at launch** in Settings is off by default and carries a plain warning. When on, one prompt covers the session, with **Elevate now** and **Drop now** controls. The UI itself still never elevates. |
| **Reviewed actions** | Cleanup, Quiet, Tune, Debloat and Fixes come from catalogs built into the app and checked at startup, with a second allowlist that rejects anything outside them. The helper rebuilds each action from its own copy, so the app can only name an entry, never hand it a command. |
| **Saved originals** | Reversible changes save their original state before writing. Records the helper later restores with administrator rights live under `%ProgramData%\TidyWindow.Next`, a folder only administrators can change. Your own copies, held cleanup files, logs and settings live in `%LOCALAPPDATA%\TidyWindow.Next`. |
| **Guarded PATH and package managers** | Path Doctor refuses to add a folder to the Windows-wide PATH when accounts without administrator rights could change it, and the helper starts package managers only from locations ordinary accounts cannot change. |
| **Checked results** | Changes are read back where supported. An unverified outcome is reported as unverified rather than claimed as a success. |

<details>
<summary><b>The details: elevation, undo limits and the package queue</b></summary>
<br />

**Elevation.** Opened with "Run as administrator", the app says so and closes, because every program it starts would inherit those rights and it reads settings files any program can change. Lab has no catalog: it allows a fixed set of power-plan commands and changes the priority of one process you picked, and refuses anything else.

**Undo is specific to the tool.** Cleanup holds old installers and unfinished downloads for 14 days; ordinary caches and project build output are deleted, and emptying the Recycle Bin cannot be undone. Storage Lens holds the duplicates it clears for 14 days; compacting a virtual disk changes nothing inside it, and deleting one cannot be undone. Repair keeps swept leftover folders in Quarantine for 30 days and saves registry keys and values, with their permissions, before removing them. Package installs and Windows repair commands do not have a universal rollback. Fixes shows the commands it will run before you proceed.

**How the package queue behaves.** Installs, updates and uninstalls share one queue. It runs one operation at a time, rejects duplicate or conflicting requests for the same manager, package and scope, and continues after a failure. The app checks the package inventory after the command exits. Installer dialogs and Windows administrator prompts remain native windows. Chocolatey operations use a separate elevated window, so their output is shown there instead of inside TidyWindow. Declining elevation reports a failure and the queue moves on. Scoop keeps its script in your profile, where any program you run could change it, so TidyWindow does not run Scoop operations for all users with administrator rights; the card says to use an administrator PowerShell window for those. The queue belongs to the current session and does not resume after a crash, and closing the app is blocked while work remains.

</details>

## Build from source

You need **Windows 10 build 19041 or later (x64)** and the **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**. The SDK version and roll-forward policy are in [`global.json`](global.json), and CI installs its SDK from that file too. Package managers are optional for building.

```powershell
git clone https://github.com/Cosmos-0118/TidyWindow.git
cd TidyWindow

dotnet restore TidyWindow.slnx --locked-mode
dotnet build src/TidyWindow.Desktop/TidyWindow.Desktop.csproj -c Release --no-restore --output artifacts/preview
./artifacts/preview/TidyWindow.Next.exe
```

Run the tests the way CI does, after that restore:

```powershell
dotnet build TidyWindow.slnx -c Release --no-restore
dotnet test tests/TidyWindow.Tests/TidyWindow.Tests.csproj -c Release --no-build
```

The standard tests do not install packages, change Windows settings or need a network. Tests that look at the real PC are opt-in through environment variables and are reported as skipped until the variable is set; `dotnet test --filter "Category!=Live"` leaves them out altogether.

<details>
<summary><b>Opt-in live tests</b></summary>
<br />

| Variable | What it switches on |
| --- | --- |
| `TIDYWINDOW_LIVE_TESTS=1` | Read-only checks of this PC's packages, services, registry, installed programs and caches. One test cleans *copies* of real cache folders made in a temp folder; nothing of yours is deleted. |
| `TIDYWINDOW_LIVE_DOWNLOAD=1` (with the one above) | Also downloads one vendor installer and unpacks it in a temp folder. |
| `TIDYWINDOW_RECOVERY_TESTS=1` with `TIDYWINDOW_TEST_ARTIFACTS=<folder>` | Copies your Scoop into that folder and runs the recovery scripts on the copy. |
| `TIDYWINDOW_ELEVATED_TESTS=1`, in an administrator window | Runs the privileged repair path against a throwaway key under `HKCU`. |

</details>

<details>
<summary><b>Build a self-contained folder or installer</b></summary>
<br />

To bundle .NET and the Windows App SDK:

```powershell
dotnet restore src/TidyWindow.Desktop/TidyWindow.Desktop.csproj --locked-mode -p:SelfContained=true
dotnet build src/TidyWindow.Desktop/TidyWindow.Desktop.csproj -c Release --no-restore --self-contained true -o artifacts/publish
```

Use **`dotnet build`** for this app. `dotnet publish` leaves out the compiled pages (`*.xbf`) and `TidyWindow.Next.pri`, causing the app to close at startup. Release builds keep their debug information inside the assemblies (`DebugType=embedded` in `Directory.Build.props`), so a stack trace in the logs names source files and line numbers, and there are no separate `.pdb` files to ship or strip.

If a search for "TidyWindow" in Start lists dozens of `TidyWindow.*.exe` entries after a few builds, those are the copies under `bin/`, `obj/` and `artifacts/`: the repo usually sits inside your profile, which Windows Search indexes. Run `pwsh scripts/exclude-build-output-from-search.ps1` once to exclude those folders from the index (`-Check` shows the current state, `-Remove` undoes it). It changes a per-user Windows Search setting, so nothing in the build runs it. People who use the installer are not affected, because the default install folder, `C:\Program Files\TidyWindow`, is not indexed.

To build an installer, install [Inno Setup 7](https://jrsoftware.org/isinfo.php) (CI uses 7.1.1), build the self-contained folder above, then run:

```powershell
pwsh installer/build.ps1 -Version 5.0.0 -PublishDir artifacts/publish
```

The installer defaults to an all-users install (see [Download](#download)) and asks before removing settings and undo data during uninstall. The release workflow tests the app, builds both the installer and the portable ZIP, checks that the installer installs, starts and uninstalls, writes `SHA256SUMS.txt`, and attaches all three to the GitHub release together with a build provenance attestation. To check a download, compare its hash with `SHA256SUMS.txt`, or ask GitHub which run built it:

```powershell
gh attestation verify TidyWindow-Setup-5.0.0.exe --repo Cosmos-0118/TidyWindow
```

`main` is the current app; CI builds and tests pushes and pull requests, CodeQL scans the C# code, and Dependabot proposes dependency and workflow updates weekly. Pushing a version tag such as `v5.0.0` runs the release workflow. An existing release keeps its title and notes when build assets are attached; a re-run for the same tag replaces them, and the attestation records which run made the copy that is live. Releases through v4.7.x belong to the legacy app.

</details>

## Documentation

The research notes explain what each tool changes, the evidence behind it and what was deliberately left out.

| Guide | What is inside |
| --- | --- |
| [Architecture and behavior](docs/architecture.md) | Project map, package search, queue behavior, Scout and logging. |
| [Profile format](docs/profile-format.md) | The `.tidywindow` file that Drift guard exports and imports: what it records, the rules for reading it and how to write one by hand. |
| [Startup "Keep off"](docs/startup-keep-off-research.md) | Why apps turn themselves back on, how `TidyWindow.Guard.exe` stops it and what it costs at idle. |
| [Scout](docs/scout-research.md) | Local filename search, Everything integration and search limits. |
| [Installer repair](docs/repair-research.md) · [Validation](docs/repair-validation.md) | Recovery strategy, backups, leftover detection and the checks behind Repair. |
| [Storage Lens](docs/storage-lens.md) | How drives are sized from the NTFS file table, how virtual disks are compacted and deleted, and how duplicates are found and held. |
| [Cleanup project folders](docs/cleanup-project-folders.md) | Which build folders Cleanup recognizes in your projects and the checks that keep source and committed files safe. |
| [Quiet](docs/quiet-research.md) | Background services, tasks and policies, with exclusions and dependency checks. |
| [Tune](docs/tune-research.md) | Registry settings, their effects and the tweaks left out for lack of evidence. |
| [Debloat](docs/debloat-research.md) | How apps, capabilities and optional features are removed for every account, the protected list, apps found on the PC, OneDrive and Edge checks, and put back. |
| [Fixes](docs/fixes-research.md) | Standard Windows repair commands, scope and limitations. |
| [Unstick](docs/unstick-research.md) | The instant restarts and why each is safe, what was left out, and what was checked on a real PC. |
| [Crashes](docs/crashes-research.md) | Where Windows keeps crash records, what is left out, how a scan stays cheap, and the search syntax. |
| [Lab](docs/lab-research.md) | What the performance check measures and how comparisons work. |
| [System info](docs/health-research.md) | Where each number on the System info page comes from, why WMI and hardware-monitor drivers were not used, how battery and drive health are graded, and what a part that does not report looks like. |

## Translations

TidyWindow follows the Windows display language when it has a translation for it, and you can pick one under **Settings → Language**. See [how much of each language is translated](locales/README.md#status) and how to add your own.

## Contributing

Bug reports, ideas and pull requests are welcome. [Open an issue](https://github.com/Cosmos-0118/TidyWindow/issues/new/choose) with the page you were using, your Windows version and what you expected to happen. Review logs before sharing them: the account name is replaced by `%USERPROFILE%`, but package names, other local paths and, for a crash, the stack trace can still appear.

For code changes, run the tests above and keep catalog entries tied to documented Windows behavior. Research notes are part of the project: explaining why a change should exist matters as much as implementing it. [CONTRIBUTING.md](CONTRIBUTING.md) has the full guide.

Please follow the [Code of Conduct](CODE_OF_CONDUCT.md). Report security problems privately as described in [SECURITY.md](SECURITY.md), not in a public issue. [ACCESSIBILITY.md](ACCESSIBILITY.md) describes what the app supports and how to report a barrier.

If TidyWindow saved you time, a star on the repo helps others find it.

## License

TidyWindow is released under the **[MIT license](LICENSE)**. The bundled Everything SDK has its own [license](src/TidyWindow.SearchHost/Assets/LICENSE-Everything-SDK.txt) and [notice](src/TidyWindow.SearchHost/Assets/NOTICE.md).
