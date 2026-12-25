# Crashes: finding out what crashed, and how often

Research and implementation decision, 3 November 2026. The Crashes page answers three questions a person cannot easily answer on Windows: did an app crash or freeze, which one does it most, and what happened each time. It reads Windows' own records and adds nothing that runs in the background.

## Where the records are

Windows already keeps the evidence. It is spread over two event logs, in a format only Event Viewer shows, and it rolls over on its own. Reliability Monitor, the closest built-in view, groups the same records by day but offers no search, no ranking of apps and no copyable text. Open-source event viewers such as EventLook are faster than Event Viewer, but they show raw events, not crashes.

| Log | Component and event | What it is |
| --- | --- | --- |
| Application | Application Error 1000 | An app crashed. Names the program, version, failing file, exception code, offset and process. |
| Application | Application Hang 1002 | An app stopped responding. |
| Application | .NET Runtime 1026 | A .NET app crashed. Carries the exception and stack, which Windows' own record does not. Merged into the 1000 record for the same crash, and the exception, not Windows' code, explains it and groups it with others. |
| Application | .NET Runtime 1025, 1023 | A .NET app stopped itself (FailFast), or the .NET runtime failed inside it. Often the only record of that crash. Merged like 1026. |
| Application | .NET Runtime 1023, "A .NET application failed" | A .NET app could not start: the runtime it needs, or one of its own files, is missing. Repeats within ten minutes are one entry. |
| Application | Windows Error Reporting 1001, for crash, hang and kernel reports only | Holds the report folder Windows keeps. Attached to the crash with the same report number. A kernel report with a known code is a problem of its own. |
| System | WER-SystemErrorReporting 1001, Kernel-Power 41, EventLog 6008 | Blue screen, or Windows restarting without shutting down. One incident, written up to three times; kept once. |
| System | WER-SystemErrorReporting 1019 · volmgr 161 | Notes on a blue screen: the driver Windows suspects, and a memory dump it could not save. Added to the nearest blue screen within ten minutes, never shown alone. |
| System | Kernel-Power 86, 142 | Windows shut down because of heat, or the hardware watchdog restarted a frozen PC. Merged with the shutdown records for the same moment. |
| System | Service Control Manager 7000, 7009, 7023, 7024, 7031, 7034 | A service crashed, failed to start, timed out or ended with an error. The same failure is often written twice (7009 and 7000, 7024 and 7031); kept once. Repeats within twelve hours are one entry, because a broken service fails at every start of Windows. |
| System | Display 4101 | The graphics driver stopped responding and recovered. |
| System | WHEA-Logger 1, 16–20, 22, 23, 46–49 | Hardware errors: processor, memory and PCI Express, corrected or fatal. |
| System | MemoryDiagnostics-Results 1102, 1202 | The Windows memory test found faulty memory. Only failures; a clean result is not a problem. |
| System | disk 7, 11, 51, 52, 153, 154 · Ntfs 55, 150 | Disk and file system errors. 52 is the disk's own warning that it is about to fail. Event 55 is written under the short provider name `Ntfs`; `Microsoft-Windows-Ntfs`, which version 2 of the list asked for, does not define it on Windows 11 build 26300. |
| System | stornvme, storahci, Intel, Samsung and UASP storage drivers 129 | A drive did not answer in time and its connection was reset. |
| System | NDIS 10400 | A network adapter was reset. Written by Windows for every vendor's adapter, so vendor events such as `rt640x64` 2, which come in pairs with it, are not read as well. |
| System | Tcpip 4231 | Windows ran out of TCP ports, so programs could not connect. |
| System | DriverFrameworks-UserMode 10111, 10112, 10115, 10116 | A device went offline because its driver crashed. Names the device. |
| System | WindowsUpdateClient 20, cleared by 19 | An update that failed and has not been installed since. |
| System | Resource-Exhaustion-Detector 2004 | Windows ran low on memory. |

Every query names the component and the event number. Matching on the number alone is wrong: on the PC this was built on, a vendor service writes its routine "service is running" messages as events 1000 and 1002.

## Repeats and floods

One PC wrote 17,057 NDIS resets in 19 days, one every five or six seconds for one to three hours at a time. Listed one by one they would bury everything else, and they would push real crashes out of the saved history.

- **Reading.** Components that can flood the log get a query of their own (up to 20,000 records) when a scan looks back further than a day, so they cannot use up the room of the rare ones. Shorter scans read everything in one query.
- **Saving.** Network, disk, hardware and driver-reset records are saved as one record per hour with a count, the first time and the last. Reading the same records again changes nothing. At most 2,000 such records are kept, so crashes always have room. The 17,057 resets take about 40.
- **Showing.** Repeats of one problem are one entry with a count and a time span. A gap of ten minutes starts a new entry; three hours for a network adapter, twelve for a service, and never for an update that is still not installed. The 17,057 resets are twelve entries and one observation.
- **Thresholds.** An adapter that reset once or twice repaired itself in a second and is not shown. An update failure disappears when the same update (by KB number, or by title when it has none) installs later: on that PC all six failures did.

## What it deliberately leaves out

- Kernel-PnP 219, "the driver failed to load". 47 in 19 days on the same PC, for the `WUDFRd` host driver, and nothing in the record tells a device that stayed broken from one that loaded a moment later. A driver that really cannot start is in Service Control Manager 7000. Kernel-PnP 411 is left out too: on the same PC it was a virtual switch and graphics driver installs.
- Kernel-Processor-Power 37, "speed limited by firmware". It is written per processor and does not say whether heat, a battery or a power-saving setting is the reason. Kernel-Power 86 is the clear case of heat.
- Disk 157, "surprise removed". It names only a disk number, so pulling out a USB stick or closing a disk image looks the same as a failing drive.
- DNS 1014, DHCP, Wi-Fi and UDP port (Tcpip 4266) events. A sleeping router or a changed network writes them, and there is nothing to do afterwards.
- HAL 15, a blocked memory access by a device. It gives only a bus number and Windows has already stopped the access. It can still help an investigation.
- Store app updates, which retry on their own; missed fast startups, firewall 2042 and shadow copies removed to save space.
- Antivirus engine failures as a kind of their own: a crash of the engine is already in Application Error and Service Control Manager.
- DistributedCOM 10016 and similar. 249 of them in 30 days on a healthy PC; nothing for a person to do.
- Most kernel reports. A single minute of USB activity produced 1,134 `LiveKernelEvent` reports. Only the four codes with a documented meaning are kept, and repeats of one problem within ten minutes are one entry with a count.
- Anything that needs administrator rights. The Application and System logs are readable by a standard account.
- Reading memory dumps. The page shows where Windows saved one and what its stop code means, but does not open it.

## Why it uses almost no system resources

- Nothing watches the log. There is no service, no subscription and no timer. A scan runs when the page is opened, on Refresh, and once about ten seconds after launch so the sidebar can show whether anything is new.
- Windows does the filtering. The query is an XPath naming the components, the event numbers and the start time, so only matching events are copied out of the log. The reader is the system's `wevtapi` through three P/Invoke calls, so the app takes no new dependency.
- A scan is incremental. The first reads 90 days; every later one reads only what is newer than the previous scan (minus a five-minute overlap, and a record already held is ignored). Measured on a real PC: the first scan read 1,218 events in about 210 ms, and a later scan took about 100 ms and 54 MB at its peak. On a PC with 17,000 adapter resets, the first scan took about 0.9 s and a later one still about 100 ms.
- It runs on a thread of its own at the lowest CPU priority, in Windows' background mode, so disk and memory yield to whatever the person is doing.
- History is a small JSON-lines file (`%LOCALAPPDATA%\TidyWindow.Next\Crashes`), bounded to 6,000 records and 120 days. It opens in the background, and the page shows it at once while a scan catches up.
- Searching works on strings built once per refresh: about 2.5 ms for a search over 1,200 events. Typing waits 140 ms before it filters.
- The lists build a row only for what is open, a list shows at most 500 rows, and an app's events are created when it is expanded.

## What it shows

- **By app.** One row per program: how many crashes and freezes, a 14-day chart, the last time. Open it for what failed (the failing file and error, counted), the versions affected, and every event. Sorted by most trouble, most recent or name.
- **Windows.** Blue screens, unexpected shutdowns, failing services, graphics driver resets, hardware, disk and network adapter errors, crashed device drivers and updates that will not install.
- **Timeline.** Everything, newest first.
- **Observations.** Several apps failing in one file, an app crashing the same way repeatedly or in a burst, repeated blue screens, shutdowns, driver resets or disk errors, a network adapter that keeps resetting, a service that keeps failing. At most four, with places kept for Windows' own problems when apps crash a lot. Generic files such as `ntdll.dll` are never blamed.
- **Plain language.** Exception codes and stop codes are named and explained. A code with no entry stays a code.

## Search

Any words must all match, anywhere in an event; small typos are forgiven. Beyond that:

| Syntax | Meaning |
| --- | --- |
| `"access violation"` | An exact phrase. |
| `-edge` | Leave out anything matching edge. |
| `app:` `module:` `code:` `source:` `version:` `path:` `pid:` | Narrow one field. Several values for one field mean either. |
| `kind:hang` `kind:crash` `kind:bsod` `kind:windows` `kind:service` `kind:driver` `kind:disk` `kind:network` `kind:device` `kind:update` | Narrow by kind. |
| `since:7d` `since:yesterday` `since:2026-10-01` `before:2d` | Narrow by time. |

Plain words also find kinds: `freeze` finds hangs and `bsod` finds blue screens. Codes match with or without `0x`. The page shows how the search was read.

## Privacy

Nothing leaves the PC. Copy, and Copy summary, replace the Windows account name in paths with `%USERPROFILE%`, as the activity log does; this does not remove every identifying detail, so review a report before sending it. "Search the web" opens the default browser with the program, file and error words. Clearing history removes only what TidyWindow saved, never Windows' own log.

## Limits

- Windows keeps its own log for a limited time and size, so history before the first scan is only what Windows still had. After that, TidyWindow's copy outlives Windows'.
- A crash that kills the logging service, or a power cut, leaves no crash record. Those appear only as an unexpected shutdown.
- Programs are grouped by file name. Two different programs both named `setup.exe` are one row.
- The driver in event 1019 is Windows' own guess, worded "possibly related", and many blue screens have none. The page repeats it as a lead. Finding the driver otherwise means reading the memory dump, which needs administrator rights.
- A count is a lower limit when one component wrote more than 20,000 records in the time read.
- Checked against events on a real PC: application crashes, hangs, .NET crashes, reports, blue screens and their suspected driver, Kernel-Power 41, EventLog 6008, service errors and stops, NDIS 10400, Tcpip 4231 and Windows Update 19 and 20. The others (display driver, WHEA, disk, storage controller, Ntfs, memory test, heat, watchdog, device drivers, failed dumps) follow the event templates and message files of Windows 11 build 26300 or documentation, and are tested with sample data.
