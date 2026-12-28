# Architecture and behavior

TidyWindow is a Windows-specific desktop app built with C#, .NET 10 and WinUI 3. Native controls and desktop integration run without a web renderer; the UI and backend share one language.

## Project map

| Path | Contents |
| --- | --- |
| [`src/TidyWindow.Desktop/`](../src/TidyWindow.Desktop/) | WinUI app. `Shell/` is the main window, `Features/` has one folder per page (view and view model together), and `Controls/` (grouped into `Page/`, `Lists/`, `Status/`, `Scenes/`, `Toasts/`), `Common/` and `Styles/` are shared; `Shell/` also holds `Appearance/` and `Toasts/`. |
| [`src/TidyWindow.Core/`](../src/TidyWindow.Core/) | Everything that does the work, one folder per area: `Packages/` (managers, search, and `Operations/` split into `Inventory/`, `Updates/`, `Install/`), `Repair/` (`Installs/` holds the installer repair code, `Leftovers/` the leftover sweep), `Cleanup/` (including project build-output discovery), `Storage/` (Storage Lens: NTFS file-table and USN journal reading, the folder walker, treemap layout, virtual disk inspection, compaction and deletion, and the BLAKE3 duplicate scanner), `Scout/`, `Paths/`, `Startup/`, `Background/`, `Tune/`, `Debloat/`, `Fixes/`, `Unstick/`, `Lab/`, `Crashes/`, `Health/` (system information and hardware health: firmware tables, processor, memory, graphics, storage, battery and network readers, and the card text built from them), plus `Infrastructure/` (process runner, logs, output) and `Icons/`. Each area keeps its catalog next to its code. |
| [`src/TidyWindow.CleanHost/`](../src/TidyWindow.CleanHost/) | The elevated helper for Windows-wide changes. Started in its storage mode (`StorageHost`), it also reads NTFS file tables and compacts or detaches virtual disks for Storage Lens; see [storage-lens.md](storage-lens.md). |
| [`src/TidyWindow.Guard/`](../src/TidyWindow.Guard/) | The Startup guard behind "Keep off": a hidden program with no window, installed in `CleanHost\` beside the helper. Its decisions live in `TidyWindow.Core/Startup/Lock/`; see [startup-keep-off-research.md](startup-keep-off-research.md). |
| [`src/TidyWindow.SearchHost/`](../src/TidyWindow.SearchHost/) | The Scout worker that talks to Everything. |
| [`tests/TidyWindow.Tests/`](../tests/TidyWindow.Tests/) | Unit tests, in folders that mirror `TidyWindow.Core` (and `Desktop/` for the UI code they link). |
| [`tests/TidyWindow.UiSmoke/`](../tests/TidyWindow.UiSmoke/) | A small WinUI program that checks shared UI pieces and the live Scout lookup. Run by hand; it is part of the solution so CI keeps it compiling. |
| [`docs/`](./) | Research, implementation decisions and validation notes. |
| [`installer/`](../installer/) | Inno Setup script, the script that builds it, and an install/uninstall smoke test. |
| [`tools/Brand/`](../tools/Brand/) | Script that renders the app icons. |
| [`scripts/`](../scripts/) | Checks that run against the real PC and are not part of the test suite. |
| [`.github/`](../.github/) | CI (locked restore, build, tests, installer smoke test), the release workflow, CodeQL and Dependabot. Actions are pinned to commit SHAs. |

Build output goes to `artifacts/` at the repository root (set once as `ArtifactsDir` in `Directory.Build.props`). Release builds keep their debug information inside the assemblies (`DebugType=embedded`), so stack traces carry line numbers without separate `.pdb` files. Namespaces stay `TidyWindow.Next.Core` and `TidyWindow.Next.Desktop` whatever folder a file is in.

## Package search

Searches run against every available source at once and results appear as each finishes, after a 250 ms debounce. A bounded in-memory cache keeps successful searches for 60 seconds and shares identical in-flight work.

Ranking is local: exact IDs and names first, then whole-word, prefix, substring and typo matches, scored with BM25 and bounded Damerau–Levenshtein distance. It can only rank what a source returned.

Installed status comes from each manager's local inventory plus the Windows uninstall registry. Exact IDs win; fuzzy name matching is deliberately not used, so forks and preview editions are not marked installed by similarity.

## Updates from an app's own releases

An app no package manager keeps current is updated from where it is published (`Packages/Operations/Updates/Releases`). The place is never searched for or guessed from a name. It is, in this order: the GitHub repository the person named, the feed in the app's own `resources\app-update.yml` (electron-builder), or the GitHub repository its installer wrote into Windows' uninstall list. A repository the person named also goes before WinGet's offer; otherwise WinGet's wins, and an app WinGet covers is only told about a release that is ahead of WinGet *and* can be installed.

`ReleaseFinder` reads GitHub's web pages (the redirect of `/releases/latest`, then `/releases/expanded_assets/<tag>`), which have no hourly limit; the API is the fallback. `ReleaseAssetPicker` chooses the one file of the same installer kind, processor and scope as the installed copy. Two equally likely files are not guessed between: the row then offers the release page.

`ReleaseUpdater` looks everything up again and runs nothing until all of this holds:

- The file matches the published checksum (GitHub's SHA-256 or the feed's SHA-512) whenever there is one. It is held open from that check until its setup has ended.
- A signed app is only replaced by a download signed by the same company. No approval overrides that.
- An unsigned app has nobody but its project to vouch for it, so the person is asked once per app and source, and a checksum is required.
- The file's own bytes say it is the same kind of installer (Inno Setup, NSIS, WiX bundle, Windows Installer), and an MSI has the same upgrade code. Otherwise it could add a second copy.
- An MSI is told which scope to replace, taken from Windows Installer itself. The uninstall entry does not say: a package that supports both can list a per-user copy under the PC-wide key.

A portable app has its files replaced instead. Old files are moved aside first and moved back if anything fails; files the release does not bring, and settings files edited since, are kept. An update whose version does not change afterwards is reported as unverified and not offered again.

What the person decided (skipped versions, updates turned off, sources, approvals) is in `%LOCALAPPDATA%\TidyWindow.Next\update-choices.json`.

Downloads and update checks connect through `RacingConnect`: a host's next address is tried after 300 ms of silence. .NET alone waits about 21 seconds on an address that does not answer, which is longer than the whole update check may take.

### Checked on a real PC (28 Dec 2026)

Older versions were installed, updated by this code and removed again (UniSlot was put back to the version it had).

| App | Kind | Result |
|---|---|---|
| WinMerge 2.16.58.2 | Inno Setup, per user, signed | 2.16.60.2 |
| MarkText 0.22.0 | Electron (NSIS), per user, unsigned | refused without approval; 0.24.0 with it |
| Notepad++ 8.9.7 | NSIS, PC-wide, signed, folder with a space | 8.9.9.1 (run elevated, so the permission prompt itself was not exercised) |
| Nushell 0.116.0 | MSI for either scope, PC-wide, unsigned | the first run added a per-user copy beside it, which is why the scope is now passed; then 0.118.0 (also run elevated) |
| ScreenToGif 2.43 | portable zip, signed | refused while its window was open; then 2.43.2, with a file of the person's own kept |
| UniSlot 1.0.0 | Tauri (NSIS), per user, unsigned, no address registered | source named in the app, approved, 1.0.1 |

## Package operations

Installs, updates and uninstalls share one queue across pages. It runs one operation at a time, rejects duplicate or conflicting requests for the same manager, package and scope, and continues after a failure. Output streams as it arrives, and each card keeps the newest 64 KiB.

Windows administrator prompts and installer dialogs stay native windows that the person responds to. The queue waits for the command to exit (an install, update or uninstall gets two hours before it is ended; reads keep short limits), then checks the inventory; if the expected change cannot be verified, the card says so rather than reporting success.

A command runs with administrator rights only when its program lives where accounts without those rights cannot change it (`ElevatedProgram`): nothing under a profile, the temporary folder or a folder whose permissions let ordinary accounts write, and nothing whose permissions cannot be read. WinGet's command is an alias in the profile, so the packaged program it stands for under Program Files\WindowsApps is what is checked and run. A program that fails the check is not run elevated and the card says why; because Scoop keeps its script in the profile, its all-users operations are refused. The same rule covers an app's own uninstaller when the ladder runs one for a per-machine entry, whose command is expanded with the PC's variables only, never the person's.

Chocolatey operations, WinGet ones that need administrator rights, and the repair or update of Chocolatey itself run in the administrator helper (`PackageHost`, see below): hidden, with their output shown on the card as it arrives, able to be stopped from the Queue page, and asking for permission once for a whole queue. An elevated command that is not one of those (an app's own installer or updater) keeps a separate administrator window, whose output cannot be shown in TidyWindow; its card points to that window, and the same window is the fallback if the helper cannot start. Declining elevation reports a failure and the queue moves on. Scoop keeps its script in your profile, where any program you run could change it, so TidyWindow does not run Scoop operations for all users with administrator rights; the card says to use an administrator PowerShell window for those.

The queue belongs to the current session and does not resume after a crash. Closing while work remains asks first: Keep open is the default, and Stop and close drops what is waiting and stops the running command, then closes once that has happened. A fix step that must not be ended half way (DISM, SFC) is let finish and the steps that put things back still run, so the window waits for them behind a "Finishing before closing" dialog instead of for a fixed time; its Close now button is the one way out early. A running fix can be stopped from the Queue page too. If it is still finishing a step it must not end, a Stop waiting button appears: the queue moves on, the fix is not ended and carries on in the background (its real result reaches Logs when it ends), and another fix waits for its turn until then. Closing while one is still finishing says so, because its clean-up steps will not run. A running package operation can also be stopped from the Queue page, and the queue moves on if a stop is ignored; the next operation then waits for the ignored command to end before it starts, and can itself be stopped. A note kept on disk while an operation runs lets the next launch say that the last session ended partway.

## Scout

Scout uses Everything's local index through a separate worker for Home and This PC searches, and its own index for a chosen folder, without an external dependency. It returns up to 150 ranked results, never reads file contents and never deletes files.

See [Scout research](scout-research.md) for candidate limits, backend requirements and failure handling.

## Windows changes

Cleanup, Quiet, Tune, Debloat and Fixes act on catalogs embedded in `TidyWindow.Core` and checked when the app starts; a second allowlist in each feature refuses anything outside them. Lab has no catalog: `PowerGuard` allows a fixed set of `powercfg` arguments, and the priority change applies to one process the person picked. Windows-wide changes run in `TidyWindow.CleanHost.exe`, started only after the person approves elevation.

### The helper boundary

The app runs as the ordinary account and never elevates itself. When a feature needs administrator rights, the app first creates a named pipe with a random name whose permissions admit only the current account, administrators and SYSTEM (`HelperPipe.CreateServer`), then starts the helper through the Windows permission prompt from the `CleanHost` folder next to the app (`HelperPipe.LaunchElevated`). The helper connects by name, checks that the pipe's owner is the account it was started for, and reads JSON lines with a ceiling on line length. The app sends catalog item IDs and arguments; the helper loads its own copy of the catalog and rebuilds every action from it, so a damaged or hostile app process can choose which entry runs, not what it does.

Anything the helper later writes back with administrator rights comes from `ProtectedStore` ([`src/TidyWindow.Core/Infrastructure/ProtectedStore.cs`](../src/TidyWindow.Core/Infrastructure/ProtectedStore.cs)): a folder under `%ProgramData%\TidyWindow.Next` that administrators own and no other account can change, created with those permissions in one step and checked again on every call. A folder or file there with the wrong owner or permissions is moved aside and never read. The startup items the helper removed, the registry a repair backed up and the originals of tweaks are kept there; the app keeps its own copy under `%LOCALAPPDATA%\TidyWindow.Next` for display, and the helper never trusts that copy.

Package operations use the same arrangement with one more rule: the app never sends a command line or a script. A `package` message carries fields (manager, install, upgrade or uninstall, package id, source, version, product code and a few flags) and a `recover` message names a manager and a job folder under the account's own recovery folder. `PackageHost` checks every field (ids, versions and product codes against the same patterns the app uses, the source against `winget` and `msstore`, Scoop and every other manager refused), finds `choco.exe` under the PC-wide Chocolatey folder or `winget.exe` inside the App Installer package itself, refuses either unless only administrators can change where it lives, and builds the argument list or the recovery script from its own copy of `TidyWindow.Core`. It starts the program hidden with its input closed, sends each output line back as it arrives, and, because it runs with administrator rights, ends the whole process tree when the app asks it to stop or the time limit passes. It leaves five minutes after its last request.

Two refusals follow from the same rule. `MachinePath` will not add a folder to the Windows-wide PATH when an account without administrator rights could change it or any folder above it, because a program planted there would run as whoever next types the command. And the helper starts package managers only from locations ordinary accounts cannot change.

The app itself will not run as administrator. [`AppElevation`](../src/TidyWindow.Core/Infrastructure/AppElevation.cs) checks first thing, before anything is read or started: with a full administrator token, every history file the app reads and every package manager it starts would be working with those rights, and only the helper is written for them. So it says so and closes. With User Account Control off there is no limited token to go back to and no boundary to protect, so the check does not apply.

What this does not cover: the helper is whatever `CleanHost\TidyWindow.CleanHost.exe` is in the install folder when the prompt is approved. Under Program Files only administrators can change it; in a per-user install or a portable copy in a writable folder, a program running as the user can replace it beforehand, and the prompt then approves that program. The installer therefore defaults to an all-users install and offers per-user as a choice, and the README says why.

Debloat is the one page that removes software. The page scans without administrator rights (in process, in tens of milliseconds) and sends the helper only catalog item IDs, or the package name of an app it found that the catalog does not list. The helper loads the catalog again, checks each request against a protected list, removes the app for every account, rescans to confirm, and records the result so **Removed** can put it back. See [Debloat research](debloat-research.md).

Reversible changes save original state before writing and read back the result where supported. Cleanup holds old installers and unfinished downloads for 14 days; ordinary cache rules delete their files. Held files, installer repair backups and startup restore data survive app restarts. Windows repair commands and package operations have their own effects and do not have a universal undo mechanism.

The per-tool research notes linked from the [README](../README.md#documentation) describe the contracts and limitations in more detail.

## Crashes

Crashes reads app crashes, freezes and Windows problems (blue screens, failing services, driver resets, disk, hardware and network adapter errors, updates that will not install) from the Windows event log, using the system's own query engine so Windows does the filtering. Nothing watches the log: a scan runs when the page opens, on Refresh, and once shortly after launch so the sidebar can show whether something is new. A scan reads only what is newer than the last, on a lowest-priority thread.

Records are kept in `%LOCALAPPDATA%\TidyWindow.Next\Crashes` (up to 6,000 records and 120 days) so the page opens at once and outlives Windows' own log rotation. Duplicates are merged (a .NET crash is written twice, a blue screen up to three times), repeats of one system problem become one entry with a count and a time span, problems that can flood the log are saved as hourly counts, and search runs over strings built once per refresh. See [Crashes research](crashes-research.md).

This is separate from Logs, which records what TidyWindow itself did.

## Logs

Logs record events worth acting on: install and setup outcomes, a package manager changing state, a failing search source and unexpected errors. A normal session can leave them empty. An identical event within six hours bumps one entry's count.

Entries are JSON lines in `%LOCALAPPDATA%\TidyWindow.Next\Logs`, with the account name replaced by `%USERPROFILE%`. This replacement does not remove every potentially identifying detail; review logs before sharing them. A crash is recorded with the exception and its stack trace; because release builds carry their debug information inside the assemblies, those traces name the source file and line, with the build machine's paths replaced by the repository-relative `/_/` form on CI.
