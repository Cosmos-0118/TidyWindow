# Repair: orphaned Windows Installer records

Research and implementation decision, 31 October 2026. The old Repair page said "Repaired 111 leftovers", then Undo failed with
`Access to the registry key 'HKEY_CURRENT_USER\SOFTWARE\Microsoft\Installer\Features\E69F10F05963B914F8D585A3FA8314E7' is denied`,
and installs and uninstalls of the same programs still failed. This page records why, what Windows Installer keeps, and what the repair does now.

## Root cause of the three failures

1. **The repair said it worked and removed nothing in the user's hive.** Windows Installer creates the per-user product and feature keys
   (`HKCU\SOFTWARE\Microsoft\Installer\{Products,Features}\<packed code>`) from its service. Read from a real PC (read-only, `Get-Acl`):

   ```
   O:BA  G:SY  D:P (A;OICI;CCSWRPWPRC;;;WD) (A;OICI;KA;;;SY) (A;OICI;KA;;;BA)
   ```

   The owner is Administrators, the list is protected, Everyone gets read only, and the user's own account is not in it. The old code
   copied the key and called `RegistryKey.DeleteSubKeyTree(name, throwOnMissingSubKey: false)`. For a key this account may not open for
   writing, .NET returns **without an error and without deleting**. The Windows-wide keys went (the helper is elevated) and the user's half stayed, so each program was left
   *half registered*: Windows Installer's source list, features and `HKCU` product record still pointed at the cleared Package Cache. The Python 3.13.16
   installer then found the old 3.13.9 product through its upgrade code and asked for `...\Package Cache\{34E4C3B0-...}v3.13.9150.0\core.msi`.
   This is reproduced in `RegistryFidelityTests.ThePermissionsWindowsInstallerGivesPerUserProductKeysAreRemovedAndRestoredAndAPlainDeleteSilentlyLeavesThem`.
2. **Undo wrote into the key that was never removed.** Restore used `CreateSubKey(sub, writable: true)` and `SetValue`; on the surviving locked key that raises the exact access-denied
   message from the report. It also stopped at the first failure, so the keys already put back stayed, leaving yet another half-registered state. Reproduced in
   `RepairLadderTests.UndoWorksOnAKeyThatAnInstallerRecreatedWithPermissionsThatKeepThisAccountOut`.
3. **Uninstall still failed** because the list entry (the only handle to uninstall) was gone while the program's files and parts of its record were not, and because the old record covered
   only `Products`, `Features` and `UserData\...\Products`. It left `UserData\<sid>\Components`, `UpgradeCodes`, `Patches`, the managed-install keys and any Burn bundle
   registration and dependency records.

Also noted: the screenshots with the Python prompt are time stamped 11:11, before the repair at 11:16, so they show the broken state, not a failure after the repair. The friend's build may also differ from this branch (the rows are shown ticked while their text says the program is still installed).

## What Windows Installer keeps for one product

`P` is the product code packed into 32 characters (`InstallRepair.Pack`). `S` is a user SID, `S-1-5-18` for per-machine installs.

| Location | What is there | Removed with the product |
| --- | --- | --- |
| `HKLM\SOFTWARE\Classes\Installer\Products\P` (with `SourceList`, `Net`, `Media`) | name, package code, source list | whole key |
| `HKLM\SOFTWARE\Classes\Installer\Features\P` | feature to component map | whole key |
| `HKLM\...\CurrentVersion\Installer\UserData\S\Products\P` (`InstallProperties`, `Patches`, `Features`) | `LocalPackage`, install state | whole key |
| `HKLM\...\Installer\UserData\S\Components\C` | one value per client product, named `P` | only the value `P`; the key only when it is empty |
| `HKLM\...\Installer\UserData\S\Patches\X`, `Classes\Installer\Patches\X` | patch registrations | only when no other product wears the patch |
| `HKLM\SOFTWARE\Classes\Installer\UpgradeCodes\U` | one value per product with that upgrade code | only the value `P` |
| `HKLM\...\Installer\Managed\S\Installer\{Products,Features,UpgradeCodes}` | per-user-managed installs | whole key / value |
| `HKCU\SOFTWARE\Microsoft\Installer\{Products,Features,UpgradeCodes,Patches}` and `HKCU\SOFTWARE\Classes\Installer\...` | per-user installs (the key in the error) | whole key / value |
| `...\CurrentVersion\Uninstall\{code}` and `WOW6432Node` of it, in HKLM and HKCU | the entry in Installed apps | whole key, unless the product is registered another way |
| Burn bundle: `...\Uninstall\{bundle}` (`BundleProviderKey`, `BundleCachePath`), `HKLM|HKCU\SOFTWARE\Classes\Installer\Dependencies\{provider}` and `...\Dependencies\*\Dependents\{provider}` | the bundle and what it depends on | entry and records; the provider record stays while another bundle depends on it |

`HKLM\SOFTWARE\Classes\Installer` is a shared key under WOW64 (no redirection), so one path covers 32-bit and 64-bit installers. The `Uninstall` key has the usual `WOW6432Node` copy.
Not touched: `C:\Windows\Installer`, the Package Cache, and any files of the program. Only an empty Package Cache folder may be removed.

## What the established tools do

| Tool | What it does | What was taken from it |
| --- | --- | --- |
| `msizap` ([Msizap Remarks](https://learn.microsoft.com/en-us/previous-versions/windows/it-pro/windows-server-2003/cc736395(v=ws.10))) | deletes `Features`, `Products`, `UpgradeCodes` under `HKCU`/`HKLM`, `Managed\...`, `UserData\...\Components` and `...\Products` and the `Uninstall` key "if there are no longer any installations with the specified product code"; also `InProgress` and rollback data. Microsoft calls it "a last resort" and "a blunt instrument", and says to try `msiexec /fvomus package.msi` first. | the location list, the order of preference (repair first, remove last), the "no longer any installations" guard |
| `msiexec /fvomus` ([REINSTALLMODE](https://learn.microsoft.com/en-us/windows/win32/msi/reinstallmode)) | `v` runs from the source package and re-caches the local package; `o` older/missing files, `m` machine registry, `u` user registry, `s` shortcuts | recovery rung: put the saved copy back from the program's own installer file |
| `MsiSourceListAddSourceEx` ([docs](https://learn.microsoft.com/en-us/windows/win32/api/msi/nf-msi-msisourcelistaddsourceexw)) | adds a source folder; an administrator can only change per-machine products and their own per-user ones | not called directly: `/fvomus <file>` records the file's folder as the source itself |
| Burn ([registration.cpp](https://github.com/wixtoolset/wix/blob/main/src/burn/engine/registration.cpp), [deputil.cpp](https://github.com/wixtoolset/wix/blob/main/src/libs/dutil/WixToolset.DUtil/deputil.cpp)) | bundle entry under `Uninstall\{bundle}` in HKLM or HKCU; `Software\Classes\Installer\Dependencies\<id>` with a `Dependents` subkey | the bundle rule above |
| `winget uninstall --product-code` ([docs](https://learn.microsoft.com/windows/package-manager/winget/uninstall)) | winget can find an installed program by product code; `winget download` has no such option | no automatic download rung (see below) |
| Microsoft Program Install and Uninstall troubleshooter | repairs corrupted registry keys, removes broken entries; closed source, cannot be inspected | none beyond the same goals |

The error codes the recovery rung reads are from [Microsoft's list](https://learn.microsoft.com/en-us/windows/win32/msi/error-codes): 0 success, 3010 and 1641 restart needed, 1618 another install running, 1612 source not available, 1603 install failed.

## The ladder

Per finding, in `src/TidyWindow.Core/Repair/RepairService.cs`:

1. **Recover** (only when the program is still on the PC): look for the program's own installer file in its source list, the Package Cache (`{code}v*`) and `$PatchCache$`. A candidate is used only if the `ProductCode` in the file
   is the program's and, when Windows Installer registered one, the `PackageCode` is the same build. Then `msiexec /fvemus <file> /qn /norestart` (per-machine products through the helper; `/femus` from the saved copy itself). `e`, not `o`: on Windows 11 build 26300 a file that was bit-flipped without its version header changing is answered by `/fomus` with exit 0 and never put back, while `/femus` restores it byte for byte. If `msiexec` still cannot finish, the verified `.msi` is put back directly as the saved copy (the way FixMissingMSI does) before the record is considered for removal. Success means exit 0, 3010 or 1641 **and** Windows Installer has a `LocalPackage` that exists afterwards. 3010/1641 are reported as *Fixed after restart*.
2. **Remove the whole record**, in every place above, as one step:
   plan first (read only, in the elevated helper, which can read `UserData`); a plan that could not read any key is never carried out ("removed nothing rather than leave a half-removed record");
   every key is copied in full (values as raw type and bytes, plus its permissions as SDDL) before it is removed; a key that cannot be copied is not removed; if any key fails the ones already removed are put back.
3. **Verify**: every planned key must be gone, every link must be gone, and `MsiQueryProductState` must say the product is unknown (skipped only when the product is also registered another way). If not, the removal is undone and the item is *Could not fix* with the reason.
4. **Report** each item as *Fixed*, *Fixed after restart* or *Could not fix*, with the list of steps tried.

**Finding the program's own installer when its saved copy is gone** (only for a program that is still installed, and only used when the file proves to be that exact build):

1. files already on the PC: the program's source list, `Package Cache\{code}v*`, `$PatchCache$`;
2. folders the person chose with *Locate installer folder* (an `.msi` is checked directly; a setup `.exe` is unpacked with its own `/layout`, but only when Windows reports a valid Authenticode signature and its version information names the program);
3. when allowed on the page (a tick box, on by default), WinGet's copy of the same version: `winget list --name <exact name> --exact` gives the package id and the version WinGet worked out for the installed program (Python's entry says `3.13.16150.0`, WinGet says `3.13.16`; checked on this PC),
   then `winget download --id <id> --version <v>` (WinGet verifies the file against the hash in its manifest) and the same signature check and `/layout`. Whatever comes back is still checked: its `ProductCode` must be the program's and its `PackageCode` the registered one, otherwise it is discarded and the record is removed as before.

**Programs with no Windows Installer record (Inno Setup, NSIS, Burn bundles whose setup program is gone)** have only a list entry whose uninstall command points at nothing:

1. if the program's folder (or the folder the command named) holds an uninstaller (`unins000.exe`, `uninst.exe`, `Uninstall.exe`), the entry's `UninstallString` and `QuietUninstallString` are pointed at it, keeping the switches (`/SILENT`); the previous command is saved in the undo copy;
2. when downloading is allowed and WinGet names the program: for a Burn bundle, the downloaded setup program is run with its own `/repair` (it puts back its Package Cache copy and registration and asks for administrator rights itself); for anything else, `winget install --force` of the same version, which makes Inno and NSIS installers write their uninstaller again;
3. otherwise the entry is removed as before, and the result says that the program's files stay where they are, and where.

After each of these the entry is read again and counts as fixed only when its uninstall command now names a file that exists.

Still not possible: an installer that is not on the PC, not in a folder the person points at and not in WinGet's list (for example a vendor download that WinGet does not carry). The record is then removed so the program can be installed again.

## Permissions, backup and undo

- A backup is a `KeyBackup`: every value as raw type and bytes (REG_NONE, unexpanded REG_EXPAND_SZ and the default value included), every subkey, and the permissions of every key (`GetSecurityDescriptorSddlForm`: owner, group, DACL). Old backups (typed values, no permissions) still restore.
- Removing a key whose permissions refuse: the helper (elevated, with the backup, restore and take-ownership privileges switched on) opens it with `REG_OPTION_BACKUP_RESTORE`, replaces the list for the removal and removes it. Without privileges the owner can still do this; a user hive key owned by Administrators is handed to the helper, which reaches the same hive as `HKU\<sid>`.
- Restoring: values first, children, then the permissions (the original list may forbid the writes), owner first on a best-effort basis (giving the owner back needs the restore privilege).
  A key that exists with permissions that keep this account out is taken over, written, and its saved permissions put back.
- Undo is all or nothing: every key is restored, and if any fails, the keys restored in that attempt are removed again (or their earlier state put back), the repair stays in the Undo tab, and the exact keys and reasons are shown.
- The helper only accepts paths on its allow-list (key and single-value rules), also for reading, and only: remove, restore, plan, repair a program from a file that matches its registered product and package, stop the `msiserver` service. It does not run anything else. The user hive it reaches is the one of the account that made the pipe (read from the pipe, never from the request); another account's hive loaded under `HKU` is not on the list.
- The helper puts back only its own copies. Everything it removes (a registry key, a shortcut file, a folder it sets aside) is first copied into `%ProgramData%\TidyWindow.Next\repair`, a folder only administrators can write to (`ProtectedStore`), under a random token; the app gets the copy and the token for the Undo tab. An undo through the helper sends the token and the path, and the helper writes back the copy the token names, after checking it is for that path. Values, permissions, shortcut bytes and folder paths that arrive over the pipe, or that sit in the app's own `RepairBackups` files (which any program running as the account could edit), are never written with administrator rights. A repair saved by an earlier version has no tokens, so its Windows-wide keys cannot be put back through the helper; the undo says so. The signed-in user's own keys, shortcuts and folders are still put back from the app's copy, with the account's own rights.
- Folders the helper sets aside go into `%ProgramData%\TidyWindow.Next\repair\SetAside\<token>`, not into the app's quarantine under the profile, so what goes back into Program Files is exactly what came out of it. Nothing is moved or deleted through a link (a junction, a symbolic link) at either end or anywhere inside, and the rollback folder `C:\Config.Msi` (which anyone can create) is never unlocked or deleted while it holds one.
- A setup program or installer file is run or kept with administrator rights only when Windows finds its signature valid with the signing certificate checked for revocation (`InstallerTrust`; the check may go online for the revocation list, so an offline PC cannot vouch for a downloaded file), the signer is the program's publisher whenever the program's record names one, and the file's own details name the program; or, for an installer file, when it lies where only administrators can write (`C:\Windows\Installer`, Program Files, the Windows-wide Package Cache, with every folder on the way owned by administrators). A file from anywhere else is copied into the helper's own folder and checked there before `msiexec` sees it, and one whose cabinet files sit beside it is refused. The helper takes a setup program out of the package cache only when it put it there itself, and only under the two real Package Cache folders (the Windows-wide one and the one in the account's profile, found through Windows' profile list), never through a link.
- A repair that is cut short (the permission prompt declined part way, the window closed) writes what it had already changed to the Undo history after every item, reports how far it got, and never goes on to remove a record after a repair of it was cancelled; the install marker a stopped repair leaves is removed (and kept for Undo) once Windows Installer is quiet.

## Stuck installs

`InProgress` is removed only when no `_MSIExecute` mutex is held and no `msiexec` runs in the user's session (unchanged). A stuck **service** (`START_PENDING`/`STOP_PENDING` twice in a row, nothing installing) is a new finding; the fix is `sc stop msiserver`, then `taskkill /F /FI "SERVICES eq msiserver"` if it does not stop, nothing else.
A pending restart is reported (Info, nothing to fix); an item whose repair needs a restart is shown as *Fixed after restart* with a restart note on the page.

## Verified and not verified

Verified here: all of the above against a throwaway registry tree with real permissions (the Python 3.13 case, a machine-wide product with S-1-5-18 and both Uninstall views, shared components and upgrade code that must survive, Burn bundle, ghost, leftover links, locked keys, partial failures) and read-only checks of this PC with `TIDYWINDOW_LIVE_TESTS=1`.
Also verified on this PC, elevated, on throwaway keys: the privileged path (backup, restore and take-ownership privileges) for keys owned by Administrators and by SYSTEM, removed and restored with their owner and permissions; and, read-only, that WinGet matches the installed Python by name and version (`Python.Python.3.13 3.13.16`).
On 4 November 2026 the developer used the Repair page by hand on Windows 11 Pro (build 26300) and reports that it works very well; that report did not itemize the cases below. Not itemized, so still not recorded as verified (needs the friend's laptop or a VM, see `docs/repair-validation.md`): `msiexec /fvomus` on a real Python 3.13.9 whose Package Cache was cleared, the download and `/layout` of a real setup program through the repair (the live test for it exists and is opt-in with `TIDYWINDOW_LIVE_DOWNLOAD=1`, but was not run here), `/repair` of a downloaded Burn setup program, `winget install --force` of an Inno or NSIS program, and that the Python 3.13.16 installer then runs without the `core.msi` prompt.

## Cache and update-file repair (November 2026)

A research report listed where the ladder above still left a program broken. Each gap, what was built for it, and how far it was proven on a real PC (details in `docs/repair-validation.md`, section 4c):

| Gap | What Repair does now | Proven |
|---|---|---|
| An update (patch) whose saved `.msp` in `C:\Windows\Installer` is gone | Looks for the update's own file first (a folder the person chose, Undo, then the Package Cache and WinGet/scoop temp folders), checks its patch code, and puts it back. A file needs its publisher's valid signature unless it already lies where only administrators can write, even in a folder the person chose, because a patch code can be written into any file and Windows Installer applies the update with full rights. The helper decides this itself, and takes the place the file goes from Windows Installer's own record, not from the request. Removing the update's registration stays as the fallback. | Yes, with a real file-carrying, non-removable update (see "What Windows does instead of failing") |
| A saved copy that exists but is garbage (empty, cut short, another product's) | `PackageHealth` reads the file; a certainly-damaged copy is treated like a missing one. Unreadable is never called damaged. | Yes |
| Saved copy of a program with no source (stripped cache) | Nothing is added to the scan, because nothing is wrong until a repair needs the source. The repair says to locate the installer and fixes from a chosen folder. | Yes (real Error 1706) |
| Inno Setup `unins000.exe` without its `unins000.dat` | The scan reports it; Repair asks WinGet to reinstall the same version, which writes a new `unins001.exe/.dat` pair and repoints the entry. The check is that the entry's uninstaller works, not that the old file name came back. | Yes, on CPU-Z MSI 2.20.2 |
| Burn cache moved by `HKLM\Software\Policies\WiX\Burn\PackageCache` | That folder (and `\Package Cache` under it) is searched as well as the two standard ones. | Yes |
| `1603` from a custom action that needs a window | One more run with `/qb` (progress bar), only when the log shows a failed custom action. | Yes |
| WinGet downloads that are `.zip` | Unpacked (entry and size limits) and matched by product and package code. | Yes (download stood in; WinGet itself not asked) |
| A false failure when the client says 1603 but the install server finished | The log decides: a clean reconfiguration is a success (3010 is "fixed after restart"). | Yes, on the real Epic Games Launcher |
| Programs Visual Studio installed, whose installer refuses to run | See below. | Yes, against this PC's real packages |

### What Windows does instead of failing

The expectation was that a missing update file makes a repair fail with 1612 or 1714. On this Windows build (11, 10.0.26300) it does not. With the saved copy of a non-removable, file-carrying update deleted and its original hidden, `/fomus`, `/fvomus`, `REINSTALL=ALL` and `/x` all returned 0, and the log says "Could not find source for missing patch ... orphaning this patch": the update is dropped from the program's records without a word, and nothing is reported. The scan cannot see that afterwards. This is why the restore runs *before* anything else touches the program (`RepairProgramAsync` and the scan's missing-update finding), and why the restore is worth having even where no error ever shows. Whether Office or SQL Server updates fail with 1612/1714 on older Windows is not proven.

### Programs Visual Studio installed

Some packages Visual Studio installs refuse to run outside it. The real example on this PC is "Microsoft .NET SDK 10.0.403 (x64) from Visual Studio", whose launch condition is `NOT Installed OR ALLOWMSIUNINSTALL` with the message "was installed with Visual Studio ... use the Visual Studio Installer and select 'Modify'". A repair is refused with 1603 after an administrator prompt.

- The name alone was the old test (`" from Visual Studio"`), applied only to the Programs list.
- The *source* alone is not enough: 203 entries on this PC (197 hidden) were installed from `C:\ProgramData\Microsoft\VisualStudio\Packages`, and only the .NET SDK refuses. IIS Express, Web Deploy, LocalDB and the SQL CLR types repair like any program.
- The package itself is therefore the authority: `PackageHealth.RefusesWithoutVisualStudio` reads the saved installer's `LaunchCondition` table and looks for "Visual Studio Installer" in a message. `UninstallEntry.FromVisualStudioCache` (the `InstallSource` registry value) only decides which few installers are worth opening for the Programs list, and `NamedFromVisualStudio` stays as the fallback when the saved installer cannot be read.
- `RepairProgramAsync` now stops before the administrator prompt for such a program and says to use the Visual Studio Installer, so the check no longer lives only in one view.
- A live test (`TIDYWINDOW_LIVE_TESTS=1`) asserts, for every visible program from that cache on this PC, that the name marker and the installer's own launch condition agree.

### Left out on purpose

- **Cumulative-update `.exe` extraction.** It means running vendor setup programs with vendor-specific switches. Cannot be tested here; would need a signature check before anything runs and a real failing case. Only `.msp` files are used.
- **Squirrel `Update.exe`.** Discord and similar keep a single `Update.exe` at the root, so there is no spare copy to retarget; the WinGet reinstall already covers a missing one.
- **Registering a restored source (`MsiSourceListAddSourceEx`).** Low value: the folders involved are temporary.
- **A log-driven "find the missing file and retry" loop.** Updates are restored up front and the missing-source case is handled live, so no failure was found that a second pass fixes.
- **Real 1612/1714.** Not reproducible on this Windows build (above); would need an older Windows or a real Office or SQL Server product, ideally in a VM.

### Other findings from doing it

- Windows saves `.msp` files read-only; replacing or deleting one needs the attributes cleared first (a bug in the first version, fixed, and covered by Undo).
- A product whose components use registry values as key paths looked "gone" to the scan (only file paths counted) and its record was about to be purged; registry key paths now count as proof the program is there.
- A refused, unsigned candidate left a half-placed `.tidywindow-new` file in `C:\Windows\Installer`; a refused copy is now always removed.
- `ClearStaleRollbackFolders` stands down while Windows Installer still lists saved rollback information, as the scan and the Cleanup rule already did.

## Leftovers: what a removed program leaves behind (December 2026)

The Leftovers tab sweeps for what an uninstaller does not remove, and puts everything it sweeps into the two places Repair already has: folders and shortcuts go to Quarantine (30 days, put back or remove for good), registry keys and startup values are copied, with permissions, into Undo.

**Two ways in.** After an uninstall from Installed finishes (`Completed` or `RestartRequired`), TidyWindow looks for that one app about 1.5 seconds later, on a background thread, from what it read *before* the uninstaller ran (name, publisher, install folder, product code, uninstall key, program names in the folder). A toast offers *Review leftovers*. On the tab itself, *Scan leftovers* sweeps recently removed apps that are still gone plus orphans proved by their own paths, and a name box sweeps for an app removed some other way. The last 50 removals are kept for 30 days in `recent-uninstalls.json`.

**Nothing in use is ever offered.** One index is built per scan from every list entry (hidden ones too), Windows Installer product, Store app, running program, service image path, shortcut that still works and PATH folder. A folder that is, holds, or sits inside any of those is vetoed, as is a link or anything behind one, a folder on a drive that is not connected, TidyWindow's own folders, and a fixed list of Windows, runtime and vendor-shared names. Registry keys directly under `SOFTWARE` that Windows or a driver owns are never offered either, and `HKLM\SOFTWARE\Microsoft` is still decided only by the narrow Windows Installer rules.

**Scoring is additive and shown to the person** (exact product code +10, the folder the app was installed in +8, a shortcut into it +8, same name as that folder +6, exact name +5, one letter off +4, inside the publisher's folder +4, whole word +2; minus for a name equal to the publisher, a similar installed app, program files inside, a change in the last day, a very general name). 6 and up is ticked, 2 and up is shown unticked with an eye, above −2 is hidden unless the **Uncertain (N)** button at the top right is on; those rows carry an amber *Uncertain* tag and are never ticked for you. Turning the button on or off adds or removes only those rows, so the list does not rebuild. A folder and a key inside it are merged only when nothing else is in the outer one, so a vendor folder shared with another program is never taken along.

**Orphans in general mode** are never judged by name alone: a `SOFTWARE` key whose `InstallDir`-style value names a path that is gone on a drive that is present; a Run/RunOnce value whose program is gone; an empty Program Files folder (a folder with nothing but plain files is only offered to look at, and one holding a program or library never); a shortcut into a Program Files folder that is gone. The AppData and ProgramData folders found by following a dead key are never more than "review" unless the match is exact and nothing disagrees.

**Windows' own records of removed programs.** Windows keeps traces of programs after they are gone, and these name apps the uninstall list no longer does: the Program Compatibility Assistant's store (`AppCompatFlags\Compatibility Assistant\Store`), `StartupApproved` entries for startup items whose program is gone, `App Paths` entries, browser `NativeMessagingHosts` registrations pointing at a missing program, and game folders in a Steam library that Steam no longer has a manifest for and that hold no program. Each record is used only when the path it names is gone on a drive that is present, and it then leads the search for that app's AppData and ProgramData folders and `SOFTWARE` keys, which are scored like any other. `SOFTWARE` keys are now checked a level deeper and for more value names than the original seven, a version glued to a name (`AndroidStudio2026.2.1`) is matched to the app, and suffixes such as "Launcher" or "Stable" no longer block a match.

**More is protected, too.** The in-use index also strips a publisher prefix from installed names (so "Visual Studio Code" is known to be installed when the list says "Microsoft Visual Studio Code"), includes Steam, Scoop and Chocolatey installs, and running Windows services whose program exists. Setup and uninstall helpers bundled with a game (for example `EasyAntiCheat_Setup`) no longer count as the app's own program names. A key or folder inside one already offered at the same or a stronger confidence is not listed twice.

**Repair's Problems tab gained two cases from the same audit.** Stale per-user Visual Studio `_Instances` records no longer hide dead Visual Studio uninstall entries, and shortcuts directly under the Start Menu (not only under `Programs`) are checked. Both tabs now scan on first visit.

**Verified on a real PC (read only)**: with the drive-root bug fixed, a sweep of a Windows 11 development PC with 687 list entries and 565 Windows Installer products takes about 0.6 s and offers four empty folders and one folder of installer preferences left by a removed browser; every folder of Program Files and Local\Programs that belongs to something installed or running is ruled out, with the reason.

A later audit of the same PC compared the sweep with a manual forensic search and found more than 1.1 GB of real leftovers from over 15 removed apps that it missed. With the changes above, a general sweep there finds 59 items (about 770 MB) in about 0.6 s: 21 ticked, 37 for review and one uncertain, with nothing in use or protected among them. Leftovers of Norton, Android Studio, Epic Games and others are now found; the Problems tab now lists three dead Visual Studio entries and one broken Start Menu shortcut group it previously missed. `IsInstalled("Visual Studio Code")`, previously false, is now true.

## Scan speed and programs with missing files (December 2026)

**Where the time went.** On a PC with 564 products a Problems scan took 3.6 to 4.0 s, one check after another. Three quarters of it was one step: reading the 118,000 keys under `Installer\UserData\<sid>\Components` one by one.

| | Before | Now |
|---|---|---|
| Problems scan, first | 3.6 to 4.0 s | about 1.2 s (0.95 s before damaged files were looked for) |
| Problems scan, again | 3.6 s | about 0.55 s (0.38 s) |
| Leftovers scan | 0.6 to 0.85 s | about 0.4 s |

- `ComponentIndex` reads the keys with up to six threads of its own and native calls that reuse one buffer each. Threads of its own matter: on the shared pool the checks that wait for the list hold every thread, and one is left to read it. A live test compares every link with a plain read.
- The registry is asked to say when anything under the list changes (`RegNotifyChangeKeyValue`, set before the read), so the list is read again only after an install, repair or uninstall.
- The checks only read, so they run at the same time; what they find is listed in the same order as before.
- When something is found the scan looks again 250 ms later and keeps what is there both times. A scan of the healthy PC once reported a problem that was gone a second later.

**Programs with missing files.** Windows Installer knows the key file of every component, so a program whose files were deleted by hand, by a cleaner or by an antivirus can be told from a healthy one. Rules that keep healthy programs out:

- Only a file Windows says is not there counts; no permission or an unplugged drive does not. Files under a `Temp` folder are ignored, and nothing is judged while an install runs.
- A missing `.dll` counts. A lone missing `.exe` counts only when a shortcut or the list entry points at it, or when half the program is gone.
- A package with no program files (headers, fonts) is judged only as a whole.
- A key path of a shared file has a question mark in it (`C:\?WINDOWS\system32\msvcp140.dll`). It is decoded; read literally, 30 more healthy products here, every Visual C++ runtime among them, would seem to have lost files.
- A program with its own installer is judged by the program file its list entry shows, unless a file of that name is elsewhere in its folder (a program that updates itself moves it).

The fix is Windows Installer's own repair from the saved copy, or WinGet installing the same version over the program. Nothing is removed, and each file is looked for afterwards: an installer that answers 0 without the files being back has not fixed it. After every repair on the Problems tab the PC is scanned again, and what the scan still finds is shown as not fixed.

**Programs whose files are there but broken, or that miss something beside them.** A file that exists says little: after a power cut or a full disk it can be empty, cut short, or have its full size and hold only zeros. `ProgramBinary` reads the headers of a program file and calls it broken when a section ends past the end of the file, the header is blank, or the code it starts with is zeros. Tried on every program file Windows Installer put on this PC (45,897), it named the one that had been zeroed on purpose and no other.

- Opening all of them takes 42 s on a cold PC, so a scan opens only what matters: each program's main file and the libraries that one is linked to, and files written in the last 30 days (what a crash breaks is what was being written). Empty files cost nothing to find, because listing a folder gives sizes.
- **Before it can start.** The main program's list of linked libraries is followed through the libraries in its own folder. One that is in neither that folder, Windows, the PATH nor the program's `App Paths` folders is the "code execution cannot proceed" message. Libraries loaded later may be optional and are not judged.
- **What the `.exe` only starts:** the `.dll` beside a .NET program, `data\app.so` of a Flutter one, `app.asar`, `ffmpeg.dll`, `icudtl.dat` and `resources.pak` of an Electron one.
- **Squirrel** (Postman, Discord): the list entry has no icon, so the program is known by its shortcut and looked for in every `app-<version>` folder. One version that works is enough.
- **WinGet portable packages** have no installer; WinGet's own record (`<package>.db` in the folder) lists the files, and the entry names the package id, so nothing is matched by name. With the folder gone only the entry is left, and it is removed. The PATH entry stays: WinGet itself keeps it, saying it cannot tell whose it is.
- A lost script (`.py`, `.js`, `.jar`) counts like a library, except in test folders, which people remove to save space. Other files count when whole folders of them are gone.
- A shortcut file that is empty or zeroed is called that, not a shortcut to a removed program.

**Files that were changed.** A flipped byte or a virus leaves a file with the right shape. Most makers sign their programs, and Windows can say whether a file still is what was signed, but only by reading all of it. So only files written to after they were put on the PC are asked about: installers set the two times together, or the older one to when the file was built. On this PC that was 321 of the program files under Program Files and the per-user Programs folder (2.9 GB); Windows found every one genuine but the two broken for the test. What was found genuine is remembered in `genuine-files.json` until the file changes. Something stuck on after the signature (what a virus does) makes Windows see no signature at all, so that is checked first, from the header alone.

**What programs need that is not theirs.**

- **Runtimes.** A library from Visual C++ 2010 to today or from the old DirectX that is not on the PC is not the program's loss: no reinstall brings it. All programs waiting for one runtime are one problem. The 64-bit and 32-bit copies are looked for separately. For .NET the program's `runtimeconfig.json` is held against the shared runtimes that are installed, by .NET's own roll-forward rules, giving the program the benefit of the doubt.
- WinGet's `Microsoft.DirectX` is a Store package that ordinary programs cannot use: installing it answers 0 and changes nothing. The helper runs Microsoft's own `dxwebsetup.exe` instead, after checking its signature.
- **pip** is made by Python's setup with `ensurepip`; Windows Installer has no record of its files. It is held against its own `RECORD` and made again from the `.whl` that every Python carries, and only when Python was installed with it (the "pip Bootstrap" product).
- **Services** whose program is gone are the loss of the program that owns their folder, or else a leftover. The helper removes a service only after seeing for itself that its program is gone, it is not a driver and it is not in the Windows folder; a copy brings it back only where there is none of that name. Removing the key is not enough: Windows keeps the name in memory until a restart, and the program's next setup fails with "the service already exists", so the service manager is told as well.

**Store-style apps (MSIX).** Each brings a list of its files with sizes and checksums (`AppxBlockMap.xml`). Windows does not look: with its program deleted an app is still "Ok", registering it again succeeds, and `winget install --force` answers "Successfully installed" and changes nothing. Only after an administrator marks the package as modified (`PackageManager.SetPackageStatus`) does installing it again bring the files back. The app's data is kept. The package is looked up first and unmarked when the installation fails, because a marked app does not open.

**Programs installed for everyone** need the helper for more than Windows Installer:

- WinGet without administrator rights refuses an unpacked program for everyone, or silently picks the package's other installer and puts a second copy beside the broken one. The helper runs WinGet, and it is told which kind of copy is there (`--scope`, `--installer-type portable`).
- An installer the app downloaded is refused with administrator rights unless its publisher signed it. 7-Zip's is not signed, and KeePassXC's is signed in its developer's company name. The helper then downloads it itself into its own folder, where WinGet has checked it and nobody else can change it.
- When the right installer was found but never really tried (refused, or Windows Installer was busy), the program keeps its record.
- A custom action that failed but was "translated to success" is no reason to run a repair again with a window. KeePassXC's repair did, and Windows waited behind "browse for the installer" for as long as it was let.

**Known limits.** A changed file that its maker never signed is not noticed, nor is one in a WinGet portable package (its record has a checksum, but programs such as yt-dlp and Deno update themselves in place). A file older than 30 days that is not a program's main file or one of its libraries can be cut short without being noticed. A program WinGet does not know, and that Windows Installer did not install, can only be reported.
