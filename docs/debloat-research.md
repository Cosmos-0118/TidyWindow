# Debloat: removing Windows default apps and bloatware

Research and implementation decision, 31 October 2026; coverage and speed upgrade added in December 2026. The Debloat page lists Windows default apps, promoted apps, AI features, manufacturer software, built-in components, Windows capabilities (Features on Demand) and Windows optional features, and it finds apps the catalog has never heard of. It removes the ones you pick and can put them back.

The catalog now has 102 reviewed items (it had 50; every old id is kept, so an old `removed.json` still works). On the PC it was developed on, a scan finds 29 of them in about 20 ms.

## Decision

Ship a reviewed catalog and a removal pipeline that checks its own result, not a "remove everything matching `*Microsoft*`" script. Plain `Remove-AppxPackage` does not do the job on a modern PC. It removes the app for you only, leaves the staged copy that Windows installs for every new user, and refuses outright for some inbox apps. Apps then return after a feature update or for the next account. The pipeline below handles each of those cases, and it only reports success after it rescans and confirms the app is gone.

The page never removes anything itself. It asks the elevated helper, which loads the same catalog and guard and re-checks every request.

## What the page offers

Items are grouped as tabs, plus **Removed**, which is the way back.

| Tab | Contents |
| --- | --- |
| **Microsoft** | Inbox apps such as Clipchamp, News and Weather, Get Help, Feedback Hub, Solitaire, Office hub, To Do, Power Automate, Phone Link, Dev Home, Quick Assist, Xbox app and Game Bar, PC Manager, Widgets (the Windows Web Experience Pack, its runtime and the Start feed), Microsoft 365 Companions, Whiteboard, Sway, Journal and Power BI, Mobile Plans, and the Windows App and Store Remote Desktop clients. Also the everyday tools (Calculator, Notepad, Paint, Snipping Tool, Photos, Camera, Windows Terminal; all **Careful**, never suggested, each with a Store id so Put back installs it again), Clock, Sound Recorder, Network Speed Test, the Windows Store WSL, OneDrive's Store companion and the Windows 8 and 10 leftovers. Apps found on the PC that the catalog does not describe also appear here, as **Pre-installed** (see below). |
| **Promoted** | Games, streaming and social apps, photo and video trial apps, and the antivirus, VPN and shopping trials that new laptops ship with. The patterns follow Win11Debloat, Win-Debloat-Tools, Bloatynosy and ReviOS. |
| **AI** | The Copilot app (with its Office helpers), the Copilot+ AI Hub, Edge Game Assist and Recall, the Local AI Manager for Microsoft 365 (`aimgr`), the on-device AI workload packages (`WindowsWorkload.*`) and the inbox Copilot+ PC packages (`MicrosoftWindows.Voiess`, `Speion`, `Livtop`, `InpApp`, `Filons`). |
| **Manufacturer** | Pre-installed software from HP, Dell, Lenovo (and Motorola), ASUS, Acer, MSI, Samsung and LG, GIGABYTE, Razer, Toshiba and Dynabook, Fujitsu, Huawei and Honor, Xiaomi, Sony and VAIO, Panasonic, MEDION, Portrait Displays and Tobii, SmartByte and Killer network apps, the Surface Hub app, and Dolby, Waves, Nahimic, DTS, THX and Dirac audio apps. Shown only if present. |
| **Components** | OneDrive and Microsoft Edge, with extra checks (see below), 16 Windows capabilities and 10 Windows optional features. |
| **Removed** | What this app removed, with **Put back**. |

Each item says what it is, what removing it changes, and how risky it is. Items marked **Careful** default to the safe button in the confirmation dialog. Items that are not on the PC are not shown. **Select suggested** ticks the apps almost nobody uses, and never anything marked Careful.

## How an app is removed

For each package family the helper does the following, in order:

1. If Windows marks the package non-removable, clear that with `dism /Online /Set-NonRemovableAppPolicy`. If the removal then does not work, the mark is put back the same way, so the PC is left as it was.
2. Delete the `InboxApplications` registry key for the package. This key is not put back if the removal fails: it only says whether Windows treats the package as its own, and an app whose removal failed stays installed and working without it.
3. Create temporary `EndOfLife` keys for every user and for the system account. Windows refuses to remove some inbox apps unless it sees these.
4. Run `Remove-AppxPackage -AllUsers`, then `-User <sid>` for each user only if the package is still registered. Removing it for one account first makes Windows keep the files for itself.
5. For the staged copy, run `Remove-AppxProvisionedPackage -Online`.
6. Delete the temporary keys, even if something above failed.
7. Rescan, matching by package family rather than full name, so an app that Windows registered again under a new version while it was being removed (a Store update racing the removal) still counts as there. If the app is still installed for an account, the item is reported as failed.
8. Create the `Deprovisioned\<family>` registry key unless Windows already did, so Windows does not install the app again for new accounts or after an upgrade. This is done last because Windows makes that key itself while it removes an app, and it fails with `0x80070005` (access denied) if the key is already there.
9. If Windows kept the files of an app that no account has any more, the item still counts as removed and says how much space is left.

PowerShell 7 cannot load the Appx module (it fails with `0x80131539`), so every step runs in Windows PowerShell 5.1 by its full path. A removed package is recorded only after the rescan confirms it.

### Faster removal

A run used to start Windows PowerShell for every step of every app (listing packages twice, removing, removing the staged copy, and a scan for programs to close), about 340 ms each on the development PC. Now:

- **One PowerShell for the whole visit.** `DebloatPowerShellSession` starts Windows PowerShell 5.1 once, the first time a script needs it, with the same hardening as every other program the helper runs (below), and sends each script down its input as one line, `base64(script)|sentinel`. The worker answers `o:base64(output)`, `e:base64(error)` and `sentinel|exit code`. One script at a time runs. A script that passes its time limit, a stop (the app closed), or a worker that died ends the worker and its children, and the next script starts a fresh one, so a bad script never leaves the helper without PowerShell. Measured on the development PC: 339 ms per script in a new PowerShell, 86 ms in the open one. The loop is passed with `-EncodedCommand` and not read as `-Command -`: PowerShell reads ahead on its own input and took the first requests for commands.
- **Ask for what is needed.** Finding an app, and checking after the removal that it is gone, ask Windows for just that item's packages by name (`Appx\Get-AppxPackage -AllUsers -Name '<name>'`) instead of listing all of them twice.
- **Close programs without PowerShell.** The programs of a package are ended from the helper itself before the package is removed: one look at the process list, killing the processes Windows says run for that package or whose file is in its folder. This replaces a `Get-Process` that took about a third of a second per package. A folder only counts when it is deep enough to be a package folder, and the helper never ends itself.
- **Module path.** Windows PowerShell 5.1 puts the account's own `Documents\WindowsPowerShell\Modules` in front of any `PSModulePath` it was started with (checked: the value the helper passed arrived with that folder prepended), so setting it in the start-up information alone did not keep a planted module from being found first. Every script now sets `$env:PSModulePath` again before any module is looked for.

The helper runs with administrator rights but keeps the account's own environment, and Windows PowerShell normally loads modules from `Documents\WindowsPowerShell\Modules` first, so a module planted there by any program the account runs could have supplied its own `Get-AppxPackage`. Every program the helper starts therefore gets a `PSModulePath` of only `Program Files\WindowsPowerShell\Modules` and `System32\WindowsPowerShell\v1.0\Modules`, starts in `System32`, and the scripts name each cmdlet with its module (`Appx\Remove-AppxPackage`, `Dism\Remove-AppxProvisionedPackage`, `ScheduledTasks\Unregister-ScheduledTask`). Warnings are silenced in the scripts, because the console host prints them on the same output as the JSON they return. Error output is read separately from what a program prints, with PowerShell's CLIXML turned back into messages, and a program whose children keep its output open is given five seconds after it exits before whatever arrived is taken as its output.

## Safety rules

- **Catalog and guard.** Only catalog entries can be removed. A protected list stays out of reach: .NET and VC runtimes, WebView2, the Store, App Installer (WinGet), Xbox sign-in, shell and start components, the system `MicrosoftWindows.Client.*` packages (CBS, Core, FileExp, OOBE, Photon, AIX), the Office-managed `Microsoft.Office.ActionsServer` and `Microsoft.OfficePushNotificationUtility`, and GUID-named packages. The catalog is refused as a whole if it names one of them.
- **Strict names.** Package patterns must match `^[A-Za-z0-9][A-Za-z0-9._-]*\*?$`. A wildcard needs a prefix of at least six characters. Tokens and SIDs are regex-checked before they reach the registry or a command line.
- **Checked twice.** The page and the elevated helper both validate. A request that names anything outside the catalog is rejected in the helper whatever the page sent.
- **Scan without admin.** The page reads Windows' package store in the registry (`HKLM\...\Appx\AppxAllUserStore`), which anyone may read, plus `Get-AppxPackage` for the current user. `Applications` lists the apps Windows installs for new accounts and has installed for any account (`InboxApplications` holds only parts of Windows itself). So an app that someone "uninstalled" from Start, which only removes it for that one account, still shows up while it is staged for new accounts, and reading the store is also faster than DISM. The helper rescans once you approve the Windows prompt.
- **Everyday tools are offered with care.** Calculator, Notepad, Paint, Snipping Tool, Photos, Windows Terminal and Camera used to be on the protected list, so nobody could remove them. They are now **Careful** catalog items that are never suggested, say plainly what is lost, and can be put back from the Store. The Xbox sign-in pieces and `Microsoft.GamingServices` stay protected.
- **More is protected.** Added after reading the packages staged on a Windows 11 build 26300 PC: the Windows App SDK runtime (`MicrosoftCorporationII.WinAppRuntime`), `Microsoft.DirectXRuntime`, the AI Fabric and AugLoop servicing packages, `Microsoft.XboxGameCallableUI`, the print queue action center, every media codec extension (AV1, AVC, HEIF, HEVC, MPEG-2, VP9, RAW, WebP, web media), `Microsoft.ApplicationCompatibilityEnhancements`, language experience packs, `MicrosoftWindows.Speech.*`, and the control panels of AMD, NVIDIA, Intel, Realtek, Synaptics and ELAN drivers. Because apps found on the PC are judged by the same guard, none of these can ever be offered by discovery either.
- **A maker's hardware controls are kept.** A manufacturer wildcard such as `AD2F1837.*` would also match HP's Fn-key helper, audio control and OMEN hub, Dell Digital Delivery and Power Manager, Armoury Crate and Lenovo Utility. Those are listed under `except` for their items and are never covered. The package names come from the audit, not from a PC with them installed, so an `except` that names a package wrongly simply does not apply.
- **Nothing in the background.** Nothing is removed or re-applied automatically. The helper exits after five minutes of inactivity.

## Apps the catalog does not know about

A scan also lists every package Windows installs for new accounts (the same `AppxAllUserStore\Applications` list it already reads) that is not covered by a catalog item, not something Windows needs, not something a catalog item keeps on purpose (a maker's hardware controls, such as `AD2F1837.HPSystemEventUtility`, `B9ECED6F.ArmouryCrate`, `E0469640.LenovoUtility`, `DellInc.DellPowerManager`), not a framework and a plain package name. Each is offered as its own item with the id `discovered:<package name>`, topic **Pre-installed**, **Careful** and never suggested, in the Microsoft tab when Microsoft made it and in the Manufacturer tab otherwise. Its name is the one the app shows (read in process for just those packages), else a readable version of the package name. It says it was found on this PC and that TidyWindow has no notes on it.

- Only apps Windows stages for new accounts are found this way, so something you installed yourself is never offered.
- The helper does not trust the page. For a `discovered:` request it checks again that the name is a plain package name, is not protected, kept by an item, or covered by an item, that Windows really stages it, and that nothing installed under that name is a framework. Something installed but not staged is refused with a message.
- Put back works after the app was closed: the id and name are in `removed.json`, and the item is rebuilt from them. There is no Store id for an app found this way, so Put back allows it for new accounts again and says it did not install it.
- On the development PC every staged package is already covered or protected, so discovery finds nothing there. That is the empirical check on the new protections: without them, discovery would have offered the codec extensions, the Windows App Runtime and the AMD and Realtek control panels that this PC stages.

## Windows capabilities and optional features

Both are Components items, and both go back from the **Removed** tab without WinGet (DISM restores what it removed).

**Capabilities (Features on Demand)** such as Steps Recorder, Internet Explorer mode, Math Input Panel, Windows Media Player Legacy, PowerShell ISE, WordPad, the old Quick Assist, Fax and Scan, Print Management, VBScript, extended wallpapers, Windows Hello Face, OpenSSH client and server, and the system copies of Notepad and Paint.

- **Found** in about 2 ms from the servicing registry: `Component Based Servicing\CapabilityIndex` lists each capability with its servicing packages, and one of them in state 112 (`0x70`) means installed, unless the capability is listed under `Features on Demand\Removed FOD Markers`. An item's name matches the installed one with or without the build number Windows adds (`Hello.Face` is `Hello.Face.20134`), but not a longer name that only starts the same (`Hello.Face.Migration.20134`).
- **Removed** with the DISM module's own `Dism\Remove-WindowsCapability` for each installed capability of that name, in the open PowerShell. The full names that went (`Hello.Face.20134~~~~0.0.1.0`) are kept in `removed.json`.
- **Put back** adds exactly those names with `Dism\Add-WindowsCapability`, or, for an old record without names, whatever Windows lists as not present under that name. The helper checks that every saved name is a plain name that belongs to this capability before anything runs. Adding needs Windows Update to be reachable.
- A removal that Windows finishes after a restart leaves the capability listed until then; that counts as done and says to restart.

**Optional features** (`dism /Online /Disable-Feature`): Work Folders, Remote Differential Compression, XPS Services, Internet Printing Client, Fax services, Telnet client, TFTP client, Windows Sandbox, Hyper-V and the legacy WSL feature.

- **Found** in under a millisecond by looking for a file only the feature puts in `System32` (`WorkFolders.exe`, `lxss\LxssManager.dll`, ...). Asking DISM for every feature takes seconds. A catalog path must be a plain relative path with no `..`, drive or leading slash, and is looked at only after it is resolved inside `System32`.
- **Removed** and **put back** like Recall, with `/NoRestart`: exit code 3010 means a restart finishes the job, and `0x800F080C` (this Windows has no such feature) is nothing to switch off but an error when switching on. Putting a feature back adds `/All` so the features it needs come back too.

## OneDrive and Edge

These are not packages, so they have their own steps and extra refusals.

**OneDrive**

- Removal is refused while Desktop, Documents or Pictures are redirected to OneDrive, which would break your folders. The page shows a lock and says why. The page can only see accounts that are signed in; the helper, with administrator rights, checks every account on the PC and names the account in the lock.
- The helper runs as whoever approved the permission prompt, which need not be the account that asked. It learns which account asked from the owner of the pipe the app made (not from the request), and looks for OneDrive in that account's profile. The uninstaller is only ever run from `System32`, `SysWOW64` or `Program Files`, never from a profile folder, because anything under a profile could have been put there by any program the account runs. A per-account OneDrive of a different account cannot be uninstalled by the helper; that is reported as such.
- It stops OneDrive, runs `OneDriveSetup.exe /uninstall`, and checks that OneDrive is gone from that profile before anything else is touched. Only then does it clean up for **every** account on the PC, not only the one that approved the permission prompt. An uninstall that did not work leaves every account's startup entries as they were. For each profile it removes OneDrive's startup entry (`Run` and the matching `StartupApproved` mark) and hides OneDrive in File Explorer's side bar (`System.IsPinnedToNameSpaceTree = 0` on `{018D5C66-4533-4307-9B53-224DE2ED1FE6}`). Accounts that are not signed in have their registry loaded for a moment and unloaded again. It removes the `OneDrive Standalone Update Task-*` and `OneDrive Reporting Task-*` scheduled tasks, and the setup entry in the default user profile so new accounts do not get it. It never deletes your files, and it does not delete OneDrive's per-user program folders.
- OneDrive counts as installed only if `OneDrive.exe` exists in a Program Files or LocalAppData install folder, or the uninstall registry entry exists. The stub `System32\OneDriveSetup.exe` is always present and a leftover folder remains after uninstall, so neither counts. Before this was fixed, the check wrongly reported "OneDrive is still on this PC" after a successful uninstall.
- An Explorer shell extension (`FileSyncShell64.dll`) may stay locked until Explorer restarts or the PC reboots.

**Microsoft Edge**

- Removal is refused if no other browser is registered for the whole PC (`HKLM\Software\Clients\StartMenuInternet`) with a program that really exists. A browser registered for one account only does not count for a removal that is for every account, and a registration left behind by a deleted browser does not count at all. WebView2 is never touched, because other apps depend on it.
- Windows blocks Edge's own uninstaller on purpose. The pipeline sets `AllowUninstall` for Edge Update, adds a temporary stub file Windows looks for, runs Edge's installer with `--uninstall --system-level --force-uninstall`, and then removes the stub and the value. Edge is then looked for again: only when it is really gone are the shortcuts and startup entries removed and the updater told not to bring it back. An Edge that stayed keeps all of them, and the result says what its uninstallers reported (exit codes, or a timeout). The shortcuts are the shared ones and those on each account's desktop, in its Start menu and pinned to its taskbar. Edge's startup entries (`MicrosoftEdgeAutoLaunch_*` and `Microsoft Edge Update`, in `Run` and `StartupApproved`) are cleared in every account's registry and in the machine-wide `Run` keys.
- It also sets the Edge Update policy that stops Edge installing itself again. That step is best-effort.
- **Finding Edge again after Put back.** Put back installs Edge with `winget install Microsoft.Edge`, and WinGet's package is Microsoft's enterprise MSI. That install registers a Windows Installer product and no `Uninstall\Microsoft Edge` entry, so a check that only looked for that entry lost Edge from the list as soon as it was put back. Edge is now found from any of: that entry, the uninstall command Edge Update keeps under `EdgeUpdate\ClientState\{56EB18F8-B008-4CBD-B6D2-8C97FE7E9062}` (written for both kinds of install, without quotes), or a `setup.exe` in the newest version folder of Edge's own `Application` folder. A `setup.exe` must exist there and be inside that folder, so an entry left behind by an uninstall does not count. An MSI install is removed with `msiexec /x` on its product code first, then with Edge's own setup if Edge is still there. The MSI removal path was not run on a real PC.

**Recall**

- Removal turns the Windows feature off with DISM and does not use `/Remove`, so it can be turned on again. A PC without Recall is not an error, and the page hides Recall once it has been handled.

## Putting things back

The **Removed** tab remembers what was removed, in `%LOCALAPPDATA%\TidyWindow.Next\Debloat\removed.json`.

| Item | What Put back does |
| --- | --- |
| Apps | Deletes the `Deprovisioned` key for the item's families only, then installs from the Microsoft Store (`winget install --id <id> --source msstore`). A Store product id (12 characters starting with 9, or 14 starting with XP, such as Teams' `XP8BT8DW290MPQ`) means the Store; other IDs use WinGet. The catalog is refused if an id is neither. An item with no Store id, or a PC without WinGet, is reported as "allowed again" rather than "back": the record stays in the list with that note, so nothing claims an app is installed when it is not. |
| Recall | Turns the Windows feature back on. If DISM says a restart is needed, the result says so. |
| Windows capabilities | Adds back the exact capabilities that were removed, with `Dism\Add-WindowsCapability`. No WinGet. |
| Optional features | Switches the feature back on with DISM. No WinGet. |
| Apps found on the PC | Allows them for new accounts again (the Store has no id for them here). |
| Edge | Removes the install-blocking policy, then `winget install Microsoft.Edge`. |
| OneDrive | `winget install Microsoft.OneDrive`. |

**Put everything back** on the Removed tab does all of them in one go, after a single confirmation and a single permission prompt. One item that fails does not stop the others and stays in the list. Declining the permission prompt, or a helper that keeps failing, stops the run instead of asking again for each item.

Put back reinstalls the app, not its data. Settings and files kept inside an app's own data are gone along with the app.

If a removal fails, it is not added to the list. To bring that app back, install it with WinGet or the Store as usual.

## Will removed apps come back?

Usually not, with some honest limits:

- **New accounts and staged copies.** The `Deprovisioned` key and the removed staged package are what stop Windows installing the app for new users. This is the same mechanism Windows uses for itself.
- **Store updates.** An app that is not installed is not updated or reinstalled by the Store.
- **Windows feature updates.** The key is meant to survive upgrades, but Microsoft can add new inbox apps with a new release, or change how Edge and OneDrive are delivered. Open the page after a big update: anything that returned is listed again and can be removed again. This was not tested across a feature update.
- **Recall and Edge.** Recall stays off unless a Windows update or you turn it on. Edge is blocked from reinstalling by policy, but a Microsoft update can still ship it again.
- **Pre-installed trials and OEM network tools.** Removing the Store app does not uninstall a program the maker installed separately. McAfee's antivirus itself and SmartByte's driver service are examples, and the item's text says so.
- **Manufacturer software.** OEM tools may reinstall themselves from their own updater or a driver package if it is still installed. Removing the OEM app does not remove that.

## Sources

Windows has no single documented "remove this inbox app everywhere" command, so the pipeline is assembled from several documented pieces and then checked on a real PC.

| Source | Used for |
| --- | --- |
| Microsoft Learn: DISM app package servicing, `Remove-AppxPackage`, `Remove-AppxProvisionedPackage` | What each command removes and its scope |
| Microsoft Learn: Edge and WebView2 documentation | Edge Update policy, and why WebView2 must stay |
| [Win11Debloat](https://github.com/Raphire/Win11Debloat) (MIT) | Which default apps people remove, and which to leave alone (cross-check) |
| [WinUtil](https://github.com/ChrisTitusTech/winutil) (MIT) | App lists and the OneDrive removal approach (cross-check) |

The catalog entries, descriptions and code are written for this app. Each item's `sources` field in `debloat-catalog.json` names where its package names were checked.

## Icons

Rows show the app's own logo, read from the `AppxManifest.xml` in its package folder (the same icon service that Startup and Quiet use), and fall back to a symbol while it loads or when the app has no folder, such as an app that is only staged for new accounts. OneDrive and Edge show their program's icon. Once an app has been removed its folder is gone, so the Removed tab keeps showing the logo only for the rest of the session in which it was removed.

## Deliberately left out

- Runtimes, WebView2, the Store, WinGet, shell components, drivers and security components.
- Component-store (CBS) servicing packages, such as the hidden AI packages that some tools delete from `C:\Windows\servicing\Packages`. Removing them can corrupt the component store and make cumulative updates fail with `0x800f0988` or `0x800f081f`. Recall is switched off as a feature instead.
- `Microsoft.XboxIdentityProvider`, `Microsoft.Xbox.TCUI` and `Microsoft.GamingServices`. Games from the Store and Game Pass fail to sign in or start without them, so only the Xbox app and Game Bar are offered.
- Codecs, runtimes and driver control panels (see the protected list above), even though they are staged apps.
- Windows capabilities that are language packs, drivers or the .NET Framework 3.5 (`Language.*`, Wi-Fi and Ethernet client drivers, `NetFX3`).
- Windows features unrelated to apps (Defender, Windows Update, search, widgets and similar). Quiet and Tune handle those.
- Wildcard sweeps such as "remove every Microsoft app".
- Third-party apps you installed yourself. Use Installed for those.

## Tests and limits

- The unit tests (`tests/TidyWindow.Tests/Debloat/`) use a fake PC and cover the guard, the scan and its locks, each step of the removal pipeline and its rollback, OneDrive detection, Edge, Recall, put back, putting everything back at once, reading the package store, the OneDrive and Edge cleanup rules, and the helper's validation.
- Tests also cover the expanded catalog (every old id, the everyday tools, the new AI items, PC makers, capabilities and optional features, the larger protected list), discovery and the helper's refusal of forged requests, capability and feature scanning, removal and put back, the PowerShell session (framing, errors, time limits, a stop, a worker that dies, several threads), the in-process package reader's fallback, and ending a package's programs.
- Opt-in live tests (`TIDYWINDOW_LIVE_TESTS=1`) do a read-only scan of the real PC and time the open PowerShell against a new one each time. On the development PC (Windows 11 build 26300) the scan finds 29 of the 102 catalog items (15 apps and components including Recall, 11 capabilities and 3 optional features) in about 21 ms with the in-process package list (89 ms the first time), against about 700 ms with PowerShell. Reading the package list itself takes about 2 ms; the rest is the registry reads.
- The page lists the current user's packages in process with Windows' package manager (`FindPackagesForUser`), reading only each package's name, full name, family, framework flag and folder, and reading display names (about 5 ms each) only for the few apps the catalog does not cover. If the package manager fails or returns nothing, the page falls back to PowerShell.
- The elevated steps of the new items (`Remove-WindowsCapability`, `Add-WindowsCapability`, `dism /Disable-Feature` for the new features, removing a discovered app, and the open PowerShell inside the helper) were **not** run on a real PC: they need administrator rights. Their scripts, parsing and decisions are covered with fakes, and the open PowerShell was run for real without elevation.
- Writing to the registry, DISM, the Appx commands and the OneDrive and Edge uninstallers needs administrator rights and was run by hand on one Windows 11 PC with the apps listed above. On 4 November 2026 the developer used the page again by hand on Windows 11 Pro (build 26300) and reports that it works very well. Other Windows builds, other editions and PCs with manufacturer software were not tested.
- Windows Home, Pro and Enterprise were not compared, and policy-managed PCs can block any of these steps. A blocked step is reported as a failure and rolled back.

## Widgets keep coming back

Removing only `Microsoft.WidgetsPlatformRuntime` does not last. `MicrosoftWindows.Client.WebExperience` is a Store package that holds only Widgets (`WidgetBoard.exe`, the Widgets dashboard and picker), and it declares the restricted `packageManagement` capability. When `WidgetBoard.exe` starts (sign-in, the taskbar button) and finds the runtime missing, it installs it again from `C:\Windows\InboxApps\Microsoft.WidgetsPlatformRuntime_8wekyb3d8bbwe.msixbundle`. The `Deprovisioned` mark does not stop that, because it only stops provisioning for new accounts. So the item now covers all three packages and removes them in the catalog's order: web experience pack first, then the Start feed, then the runtime. Before each package is removed, any program running from its folder is closed.

- The emoji panel, clipboard history and Search live in `MicrosoftWindows.Client.CBS`, and screen clipping in `MicrosoftWindows.Client.Core`. Both are system packages and stay protected.
- `Microsoft.StartExperiencesApp` (`9PC1H9VN18CM`, `MicrosoftStartFeedProvider.exe`) registers the Weather, Finance, Sports, Photos and other MSN widgets and the Discover feed. Without it the board shows only Tips, which comes from the protected `MicrosoftWindows.Client.CBS`, and the taskbar weather icon stays blank.
- Put back installs all three Store packages, in the reverse of the removal order: the Widgets Platform Runtime (`9N3RK8ZV2ZR8`), the Start Experiences App (`9PC1H9VN18CM`) and the Web Experience Pack (`9MSSGKG348SP`). A package that is already installed counts as done, so a put back that stopped half way can be run again. It then stops `WidgetBoard`, `Widgets`, `WidgetService` and `MicrosoftStartFeedProvider` so Windows starts them again with the full widget catalog instead of the empty one they cached.
- Put back also deletes every `Deprovisioned` mark that the item covers, not only the ones saved with the removal.
- The Quiet "Widgets" switch writes `Policies\Microsoft\Dsh\AllowNewsAndInterests`. On PCs where the User Choice Protection Driver (`UCPD`) is active, Windows refuses that write even for an administrator, so Quiet now shows the row as locked and points here instead.
- `Microsoft.Office.ActionsServer` was removed from the Copilot app item: Office's Click-to-Run service stages it again whenever it runs maintenance, so the item kept reappearing on PCs with Office.

These findings come from one Windows 11 PC (build 26300); the package contents, the `UCPD` behaviour and the reinstall trigger should be re-checked on other builds.
