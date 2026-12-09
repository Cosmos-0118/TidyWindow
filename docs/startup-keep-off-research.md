# Startup "Keep off": stopping apps from turning themselves back on

Research and implementation decision, December 2026. Some apps (Daxon is the case that started this) switch themselves back on in startup soon after the person turned them off, in the Run key, in `StartupApproved`, in a scheduled task or in a service's start type. "Keep off" is an explicit, per-item choice: TidyWindow watches that one item and puts it right again. Nothing is kept off unless the person asks.

## Decision

A small hidden program, `TidyWindow.Guard.exe`, with two modes, and no resident process in the SYSTEM account:

- `--watch-user` runs in the person's own session from a scheduled task made only while at least one rule exists. It waits on Windows change notifications (zero processor time when nothing changes) and, once things are quiet for 250 ms, looks at the rules.
- `--enforce-machine` is a short-lived SYSTEM sweep for Windows-wide items. It reads only the rules in `%ProgramData%\TidyWindow.Next\startup-lock`, puts right what came back, records what it did, and exits. The person's watcher starts it on demand the moment it sees a Windows-wide item come back, so the fix lands in about a tenth of a second, long before sign-out.

All decisions live in `TidyWindow.Core` (`StartupLockEngine`), so they are tested without Windows. The Guard project only holds the Win32 plumbing.

## Why not a static trick

| Idea | Why it was rejected |
| --- | --- |
| Deny write permission on the Run key or the value | Breaks the app's own uninstall and update, and any installer that touches the key. Needs administrator rights for the machine key, and a deny rule on an HKCU key the person owns is one `regedit` away. Damage is hard to see and hard to undo. |
| Replace the `.lnk` or the value with a read-only file or a junk value | Apps then write a second entry next to it (the Run key name is theirs to choose), and a stale entry is left behind for later. |
| Set a service to Disabled, or flip a task's file ACL | Disabled stops Windows starting it for anything that asks, so features break. The existing page sets Manual on purpose. |
| Image File Execution Options or an AppLocker rule | Stops the program from running at all, which is not "do not start with Windows". |
| Rely on `StartupApproved` alone | It is a value any app can rewrite. Most apps leave it alone, and that part is kept (below), but the ones this feature is for do not. |

## The logon race

A scheduled task at logon starts after the programs the Run key starts. A guard that only runs then can never stop a Run entry for that sign-in. Two things close the gap, and neither needs the guard to win a race:

1. The `StartupApproved` record stays at `03` for a kept-off item, so Windows itself skips it. When a kept-removed item's value or shortcut is taken out again, the record is written back (the writer normally forgets it), so a copy written back without touching Explorer's record is still skipped at once.
2. The watcher also reacts at sign-in and on unlock, and the SYSTEM sweep runs at boot and on unlock, so what slipped through is put right within moments, not at the next sign-in.

## What is watched

Only what the rules need, never a broad subtree:

- Explorer's `StartupApproved` keys (subtree), the specific Run keys of the rules, and the Startup folders with `FileSystemWatcher` (made again on `Error`).
- For a Store app, only its own `…\SystemAppData\<Family>\<TaskId>` key. Never the `SystemAppData` root with a subtree watch: every installed app keeps a record there.
- For a service, only `HKLM\SYSTEM\CurrentControlSet\Services\<Name>`.
- Scheduled tasks cannot be watched (`TaskCache` and `System32\Tasks` are not readable by the person), so a 60-second waitable timer runs only while at least one scheduled task is kept off. The SYSTEM task adds a 15-minute trigger under the same condition.

`RegNotifyChangeKeyValue` is used with `REG_NOTIFY_THREAD_AGNOSTIC`, and is armed again before anything is read: reset the event, register, then sweep. A change that lands during the sweep makes the next wait return at once, and a key that was deleted and made again (`ERROR_KEY_DELETED`) is opened again.

The open Startup page uses the same wrapper to watch its own list, but only while the page is shown, and re-reads only the items that can change (`StartupScan.Find` per row, off the interface thread, never while a change is being made). After a switch-off, each item is read again about 2.5 seconds later, which catches a running app that turns itself straight back on.

## Lifecycle

- Zero rules: nothing is installed. No task, no process.
- First rule: `\TidyWindow\Startup Guard` is registered (the person's own token, `InteractiveToken`, `LeastPrivilege`, a logon trigger, `IgnoreNew`) and started. It is a `WinExe`, because a console program flashes a console window even for a hidden task.
- Last rule removed: the task is deleted and the watcher is told to stop through a named event, so the process leaves.
- Uninstall removes both tasks whether or not the person keeps their data.
- The watcher has one invisible top-level window (not a message-only one), so it is sent the sign-out messages and the "please close" that Restart Manager sends during an upgrade. `SetProcessShutdownParameters(0x100, 0)` puts its last look after ordinary programs (level `0x280`) have finished the writes they make on the way out.

## Security boundaries

- The desktop app stays unelevated. A person's own rules need no permission prompt.
- Every write re-reads the item from its id and judges it with `StartupGuard`. A rule file, however it was edited, can only point at an item the page could change itself; a Windows-owned, security or otherwise Protected item is refused. The rule's other fields must still match the item the id finds.
- Windows-wide rules live in `ProtectedStore` (administrators write, everyone reads), and are written only by the administrator helper, from its own copy of what was removed, never from the request.
- The SYSTEM task is registered only when `ElevatedProgram.ProtectedPathProblem(guardExe)` is null, which means an all-users install under Program Files. The task runs as SYSTEM, so the program it starts must not be writable by ordinary accounts. A portable or per-user install gets none.
- The SYSTEM task has its own security descriptor, `D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;AU)`, so a signed-in person can start it on demand and nobody can change or delete it.
- Portable and per-user installs: a Windows-wide Run value or Startup folder shortcut can still be kept off for that person, by their own `StartupApproved` record (what Task Manager does), as long as they have no item of the same name. A Windows-wide service or task cannot, and the page says so plainly: an all-users install is needed.

## The circuit breaker

An app that fights back would otherwise be switched off in a loop forever. Per item:

- The state is read before anything is written, so a compliant item is never written to and the guard's own writes can never set it off.
- 3 comebacks in 60 seconds: the item is put right and then left alone for a cool-down (1, then 5, then 15 minutes), after which it is looked at again.
- 6 comebacks in 30 minutes: the rule is paused (`Conflict`). It records how often it was blocked and whether the app was running, the page shows the app's name and the count with advice to turn off its startup in its own settings or close it, and a **Resume** button forgets the count. One last look is still made at sign-out, and it counts nothing.
- A switched-off item that is briefly missing is never dropped from its rule: updaters delete and recreate their Run value within milliseconds.
- Several changes within 250 ms (an upper bound of 2 s from the first) become one sweep.

## What the person sees

- **Keep off** on a turned-off row (in its details) and in the Turned off tab; a badge with the count of times it was stopped; **Stop keeping off**.
- On the "turned itself back on" banner and message: **Turn off again** and **Turn off & keep off**.
- Turning an item back on (or putting a removed one back) ends its rule first, in the same permission prompt for a Windows-wide item.

## Not done

- A new item an app adds to startup while the page is open is found by Refresh, not by the live watcher: only listed items are re-read, to keep the page still.
- The Windows-wide scheduled-task and service rules need the SYSTEM task; there is no fallback for them.
- No attempt is made to detect an app that rewrites the value only at its own exit after the last look at sign-out.
