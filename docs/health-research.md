# System info: what this PC is made of, and how each part is holding up

Research and implementation decision, 16 November 2026, expanded 4 December 2026 and 8 December 2026 (the "golden gems" below). The System info tab in Overview is a System Information and Hardware Health page. It lists the parts of this PC in seven cards, says in a word how each is doing, and opens the details behind it. It reads everything when the person asks, keeps the few numbers that move live while it is on screen, changes nothing, needs no administrator permission and runs nothing in the background.

## What the page is

A summary card comes first: the PC's make and model, its computer name, Windows and how long it has been up, and the four numbers people ask about (processor, memory, graphics, storage). Under it, one card each for:

| Card | Answer on the card | Words used for state |
| --- | --- | --- |
| System & Security | Windows edition, version and build, and the PC's make and model | Secure, Check security, Info |
| Processor | Name, cores and threads, base clock | Info |
| Memory | Installed size, type, speed, slots used, and a bar of how much is in use | Normal, High usage |
| Graphics & Displays | Main graphics card and its memory, and the displays that are on | Info |
| Storage & Drive Health | Drives and room left, a bar for the system drive | Good, Attention, Low space, Info |
| Battery | How much charge it can hold compared with when it was new (see below) | Good, Fair, Worn, Unknown |
| Network | The connection in use and its speed | Connected, Offline |

State is always said in a word as well as a colour. A part that cannot be read says **Unavailable** with the reason, and the other cards still show. Before anything has been read the cards say **Not checked**.

**Refresh** reads everything again (the battery too, on a PC that has one) and is disabled while a read runs. **Copy specs** puts a plain-text report on the clipboard. The first read happens when the System info tab is first opened; after that the tab shows what was read until Refresh. Clicking any card opens its grouped facts, with selectable values and a Copy section button.

Reads run on a worker thread with a cancellation token, and the result is handed back to the window's thread. The only timer is the live one described in the next section, and it exists only while the page is on screen.

## Live numbers

What changes on its own is kept current while System info is in front of the person: processor usage, memory in use and commit, uptime, the battery's charge, power and voltage, the connection's speed and Wi-Fi signal, and a drive's free space and temperature. Everything else (SMBIOS, DXGI, display config, drive listing, BitLocker, activation, registry values, the battery's capacities, chemistry and maker) is read once by the full read and never again on a tick.

**When it runs.** One `DispatcherQueueTimer` in `HealthViewModel`, and it runs only when all of these hold: the page is Overview, the System info tab is the selected tab, the window is shown and not minimized, and the window is not closing. `MainWindow.UpdateHealthLiveState()` works that out and calls `SetLiveUpdatesEnabled`; it is called on every page change, every tab change, every minimize or restore (`AppWindow.Changed`, `Window.VisibilityChanged`) and when closing starts. Any of those turning false stops the timer at once, and `Dispose` stops it for good. While it is off there is no thread, no timer and no read.

**How often, and what each tick reads.** Every 2 seconds (the first tick after switching on, or after opening or closing a card's details, comes after 0.7 seconds so nothing is stale for long). A tick reads only what the open view shows:

| View | Read on a tick |
| --- | --- |
| The list | Processor usage, memory, uptime, and the battery's status once it has been checked |
| Processor | Processor usage |
| Memory | Memory |
| Battery | Battery status |
| System | Uptime |
| Network | The main connection's speed, and the signal when it is Wi-Fi |
| Storage | Volume free space and drive temperatures, on every third tick (about 6 seconds) |
| Graphics | Nothing |

A tick is skipped, not queued, while a full read or a battery check is running, and while the last tick is still sampling (an interlocked guard), so ticks never pile up or overlap. Sampling is done on a worker thread; the numbers are applied on the window's thread, and are dropped if the page was switched off or refreshed meanwhile.

| Number | Call | Cost on this PC |
| --- | --- | --- |
| Processor usage | `GetSystemTimes`. Kernel time includes idle time, so busy = (kernel + user) - idle over the change since the last sample. The first sample only sets the baseline and says nothing, so there is never a made-up 0% or 100%. | about 10 microseconds |
| Memory | One `GlobalMemoryStatusEx`. The fitted size, slots and sticks are carried over from the full read. | under 1 microsecond |
| Uptime | `Environment.TickCount64`, applied only when the words ("2 days, 4 hours") would change, so about once a minute. | nanoseconds |
| Battery | The device paths found by the full read are asked again: one battery tag question and one `IOCTL_BATTERY_QUERY_STATUS` each. Capacities, chemistry, maker and date are not asked again. | about 100 microseconds (this PC has no battery) |
| Connection speed | `ConvertInterfaceGuidToLuid` once, then one `GetIfEntry2` on that adapter: bytes in and out, compared with the sample before. No enumeration of adapters. Shown as Download and Upload, "Idle" under 1 Kbps. | about 20 microseconds |
| Wi-Fi signal | `WlanQueryInterface(wlan_intf_opcode_current_connection)` on that one interface. No scan and no list of access points. | about 9 milliseconds, only while Network details are open on a Wi-Fi PC |
| Free space | `DriveInfo` on the volumes already listed. | microseconds |
| Drive temperature | `IOCTL_STORAGE_QUERY_PROPERTY` for the temperature, only on drives that gave one in the full read, by the path they were read through. | about 4 milliseconds, every 6 seconds, only while Storage details are open |

The connection's speeds are measured only while its details are open and are taken off when they close (a speed from minutes ago is not a speed). A speed needs two samples, so a counter that went backwards or no time passing gives no value instead of a spike.

**What the screen does with it.** `HealthPageState.ApplyLive` takes a patch of the snapshot (`HealthLive.WithCpuUsage`, `WithMemory`, `WithUptime`, `WithNetwork`, `WithStorage`), rebuilds only the cards whose part changed, compares each with the card it replaces, and raises `LiveChanged` only if something that shows is different. It ignores a patch before the first read and while a read is running. `TakenAt`, and so "Checked 10:30", stay the time of the last full read. In the window, `HealthFactRow`, `HealthGroupRow`, `HealthSectionRow`, `BatteryDetailRow` and `BatteryDeviceRow` are updated in place and raise `PropertyChanged` only for values that changed, so nothing flickers, a selection in a value survives, and the lists are replaced only when a card's structure (its groups or fact labels) changed. The Refresh icon turns only for a full read, not for a tick.

On the list, Memory reads "32 GB DDR5 · 14.4 GB in use (45%)", Processor "13th Gen Intel Core i7-13700H · 12% in use", and a checked battery "92% of its original capacity · Charging 42.5 W" (or "Discharging 11.4 W", or "Plugged in (88%)"). On a laptop the first open of System info also runs the battery check, so its health and what it is doing show without another click.

## How it is read, and why

`TidyWindow.Core` targets plain `net10.0` and has no package references, so everything below is a Windows API called directly, the registry or the .NET base library.

| Part | Source |
| --- | --- |
| Windows | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion`: `ProductName`, `EditionID`, `DisplayVersion` (or `ReleaseId`), `CurrentBuildNumber`, `UBR`. Windows 11 still reports "Windows 10" in `ProductName`, so a build of 22000 or more is called Windows 11. Uptime is `Environment.TickCount64`. |
| Make, model, BIOS, chassis | SMBIOS tables from `GetSystemFirmwareTable('RSMB')`, parsed by `SmbiosParser` (types 0 BIOS, 1 system, 2 baseboard, 3 chassis, 4 processor, 16 memory array, 17 memory device). |
| Boot mode, Secure Boot, TPM | `GetFirmwareType` (UEFI or Legacy BIOS), `HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State\UEFISecureBootEnabled`, and `Tbsi_GetDeviceInfo` from `tbs.dll` for the TPM version (`TBS_E_TPM_NOT_FOUND` means none). |
| Processor | `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0` for the name, vendor and base clock; `GetLogicalProcessorInformationEx(RelationAll)` for cores, threads and caches; `IsProcessorFeaturePresent(PF_VIRT_FIRMWARE_ENABLED)` for virtualization; SMBIOS type 4 for the socket and maximum clock. |
| Memory | `GlobalMemoryStatusEx` (usable, available, load), `GetPhysicallyInstalledSystemMemory` (fitted), SMBIOS types 16 and 17 for slots and sticks. |
| Graphics | DXGI (`CreateDXGIFactory1`, `EnumAdapters1`, `GetDesc1`) for the cards and their 64-bit video memory; the display class in the registry (`{4d36e968-e325-11ce-bfc1-08002be10318}`) for driver version, date and maker, matched by the PCI vendor and device ids; `QueryDisplayConfig` and `DisplayConfigGetDeviceInfo` for each active display's name, resolution, refresh rate and connection. |
| Storage | SetupAPI for the disk device interfaces and `DeviceIoControl(IOCTL_STORAGE_QUERY_PROPERTY)` on a handle opened with no access rights, for model, firmware, bus type, seek penalty (SSD or hard disk), TRIM and temperature; `IOCTL_DISK_GET_DRIVE_GEOMETRY_EX` for the size; for NVMe, the SMART / Health log page. Volumes come from `DriveInfo`. |
| Battery | See the next section. |
| Network | `NetworkInterface.GetAllNetworkInterfaces()`, plus `wlanapi.dll` for Wi-Fi (see Network). |

The extra facts added on 8 December 2026 follow the same rules (read-only, no administrator permission, no timer other than the live one, no WMI, no shelling out, no packages) and are listed in each card's section below. A fact that cannot be read is left out, never shown as 0 or as a guess, and none of them can turn a tone to a warning: **Warn** is still kept for what is known to be wrong.

### Why not WMI, or a hardware-monitoring library

| Way | Why not |
| --- | --- |
| WMI (`Win32_Processor`, `Win32_PhysicalMemory`, `MSFT_PhysicalDisk` and the rest) | Needs `System.Management`, a package, in a project that has none. It loads the WMI service stack for a few values, is slow on first use, and several classes are empty or wrong on some PCs. The numbers it returns come from the same SMBIOS tables, registry keys and drivers read directly here. |
| LibreHardwareMonitor and similar | Reads sensors and SMART with a kernel driver that needs administrator permission and a signed driver the app would have to ship and load. That is far outside "read-only, no elevation, no background work". |
| `wmic`, `systeminfo`, `Get-ComputerInfo` | Start a program, depend on the language Windows is set to when parsing, and `wmic` is gone from new Windows builds. |

## System & Security

The card is **Secure** when the PC starts with UEFI, Secure Boot is on and the TPM is version 2.0, which is what Windows 11 asks for. It says **Check security** only when something is known to be off: Legacy BIOS, Secure Boot off, or no TPM found. A feature Windows does not report (common in virtual machines) is **Info** and shown as "Not reported", not as a problem.

The model is the SMBIOS system manufacturer and product, falling back to the motherboard, then to the computer name. Firmware that never filled a field in leaves placeholders ("To Be Filled By O.E.M.", "Default string", "System Product Name", "System manufacturer", "None", "Unknown", "N/A", "00000000"); `HealthFormat.Clean` drops all of them wherever text from firmware or a driver is shown, so the page leaves the line out instead of printing nonsense.

### More facts on this card

| Fact | Where it comes from | Shown as |
| --- | --- | --- |
| Serial number | SMBIOS type 1, offset 0x07 (a string number), cleaned by `HealthFormat.Clean`, so makers' placeholders ("System Serial Number", "To Be Filled By O.E.M.", all zeros) become nothing | *This PC* → "Serial number" (monospace) |
| Activation | `SLIsGenuineLocal` in `slwga.dll` with the Windows application id `55c92734-d682-4d71-983e-d6ec3f16059f`; the state 0 to 3 is Activated, Not activated, Tampered, Offline. The call is local (no network) and needs no administrator permission. A missing DLL or entry point, or a failed call, leaves it out | *Windows* → "Activation" ("Offline (could not verify)" is the word for state 3) |
| Installed | `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\InstallDate`, a DWORD of seconds since 1970, shown in local time as "4 Mar 2025". A date before 2000 or in the future is not shown | *Windows* → "Installed" |
| Restart pending | The existence of `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending` or `...\WindowsUpdate\Auto Update\RebootRequired`, both readable by a standard user | *Windows* → "Restart pending: Yes (Windows Update)", only when true |
| Fast Startup | `HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power\HiberbootEnabled` (1 on, 0 off, missing is not shown) | *Windows* → "Fast Startup"; when on, the card's note says uptime keeps counting across Shut down and only Restart resets it |
| Power plan | `PowerGetActiveScheme` and `PowerReadFriendlyName` in `powrprof.dll` (read only; the scheme GUID is freed with `LocalFree`) | *Windows* → "Power plan" ("Balanced", "Ultimate Performance") |
| Memory integrity, Test signing | `NtQuerySystemInformation(SystemCodeIntegrityInformation = 0x67)` fills `SYSTEM_CODEINTEGRITY_INFORMATION`, which works for a standard user. Bit `0x400` (HVCI_KMCI_ENABLED) is Memory integrity; bit `0x2` (TESTSIGN) is test signing. A refused call leaves Memory integrity out | *Security* → "Memory integrity" (On or Off), and "Test signing: On" only when true |

The security verdict is unchanged: **Secure** still means UEFI, Secure Boot and a TPM 2.0, and the header chips are the same three. Memory integrity, activation, a pending restart and test signing are shown as facts, not as a change of tone.

## Processor

Core and thread counts come from the processor relationships: one record per physical core, each with a mask of its logical processors. When the cores do not all share one **efficiency class**, the processor is hybrid. On Windows a *higher* class is the faster, hungrier core (the documentation says a higher value has greater performance and less efficiency), so the cores of the highest class are counted as performance (P) cores and the rest as efficient (E) cores: "14 cores (6P + 8E) · 20 threads". With three classes (some mobile Intel processors have low-power E-cores) the highest is P and the other two are E. When all cores share a class, no split is shown.

Cache sizes are totals across all cores, which is how Task Manager counts: every L1 data and instruction cache, every L2, and the L3. Trace caches are skipped. The base clock is the registry's `~MHz`, the rated speed. A clock, cache or size that is not reported (0) is left out; the page never prints "0 MHz" or "0 GB".

- **Instruction sets** come from the .NET runtime's own `System.Runtime.Intrinsics` checks (no P/Invoke). On x86 and x64: AVX-512 (`Avx512F`), AVX2, FMA, SSE4.2 and AES-NI, strongest first; plain AVX is shown only when AVX2 is missing, because every processor with AVX2 has AVX. On ARM64: NEON, AES, SHA-256, CRC32 and DotProd. They show what this build of .NET can use on this processor.
- **Microcode** is the revision in `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0\Update Revision`, a REG_BINARY. Four bytes are one little-endian number (AMD `3B 40 40 0B` is `0xB40403B`). Eight bytes hold Intel's revision in the second half; when the second half is 0 the first is used. 0, or any other length, shows nothing. It is shown in monospace.
- **Sockets** is shown only when the processor relationships list more than one package.

## Memory

Installed memory is what Windows counts as physically fitted. Windows can use a little less, because some is reserved for hardware, so both are shown. In use is Windows' own load figure. 85% or more says **High usage**; below that is **Normal**.

Each stick comes from SMBIOS type 17 (offsets from the DMTF specification, version 3.x):

| Offset | Field | Notes |
| --- | --- | --- |
| 0x0C | Size | 0 is an empty slot and 0xFFFF is unknown; 0x7FFF means the real size is the extended size at 0x1C, in MB; otherwise bit 15 set means KB and clear means MB |
| 0x0E | Form factor | 0x09 DIMM, 0x0D SODIMM; 0x05, 0x0B and 0x10 are memory soldered to the board |
| 0x10, 0x11 | Slot and bank name | string numbers |
| 0x12 | Memory type | 0x18 DDR3, 0x1A DDR4, 0x1D LPDDR3, 0x1E LPDDR4, 0x22 DDR5, 0x23 LPDDR5 |
| 0x15 | Speed (MT/s) | 0xFFFF means the extended speed at 0x54 |
| 0x17, 0x1A | Manufacturer, part number | string numbers |
| 0x20 | Configured speed (MT/s) | 0xFFFF means the extended speed at 0x58 |

The slot count is the sum of the "number of memory devices" of the system memory arrays (type 16, leaving out video, flash, non-volatile and cache arrays), or the count of type 17 records if that is larger. A structure shorter than a field reads that field as "not reported" instead of reading past its end, and a table cut short returns what was read before the cut.

More from SMBIOS and Windows:

| Fact | Where it comes from |
| --- | --- |
| Max supported, Error correction | Type 16 (leaving out video, flash, non-volatile and cache arrays). Offset 0x06 is the error correction (3 None, 4 Parity, 5 Single-bit ECC, 6 Multi-bit ECC, 7 CRC; anything else is not shown). Offset 0x07 is the maximum capacity in KB; the value 0x80000000 says the real figure is the 8-byte extended maximum at 0x0F (read only when the structure is at least 0x17 bytes). Arrays are added up. "Max supported" is shown only when it is at least what is installed |
| Voltage | Type 17, offset **0x26** (Configured Voltage, in mV, SMBIOS 2.8 and later), shown per module as "1.2 V" or "1.35 V" when it is between 1 and 4,999 mV. (Offset 0x28 is Memory Technology, not a voltage.) |
| Hardware reserved | Installed minus what Windows can use, shown from 64 MB so rounding between the firmware's and Windows' counts does not show up as lost memory |
| Committed, Page file | `GlobalMemoryStatusEx` already returns the commit limit (`TotalPageFile`, memory plus page file) and what is left of it. Committed is limit minus left; the page file is the limit minus the usable memory, and is not shown when it is 0 |
| Rated speed hint | The slowest non-zero rated speed (type 17, offset 0x15 or 0x54) against the configured one. When the memory runs below its rating, "Configured speed" says "4800 MT/s (rated 6400 MT/s — XMP/EXPO may be off)". It is a hint in the facts, not a warning |

The speed on the card is the configured speed: what the memory runs at, which can be lower than its rating when a profile such as XMP or EXPO is off. Some firmware that follows an older SMBIOS reports that field in MHz, not MT/s; the number is shown as the firmware gave it.

## Graphics & Displays

DXGI lists the adapters. Its dedicated video memory is a 64-bit number, so a card with more than 4 GB is read correctly, which `Win32_VideoController.AdapterRAM` cannot do. The software adapter ("Microsoft Basic Render Driver") is left out unless nothing else is there. The main card is the one with the most memory of its own. A figure under 512 MB is the small slice built-in graphics reserve, not a card's memory, so those say "Shares system memory" instead.

Displays come from the display configuration the desktop is using: only displays that are on are listed, with the name Windows shows in its display settings, the desktop resolution, the signal's refresh rate (rounded: 59.94 Hz reads as 60 Hz) and how it is connected.

More, all non-administrator Win32 calls, each skipped quietly when it fails:

- **Driver model** is parsed from the first number of the driver version, with no further API call: 32 is WDDM 3.2, 31 is 3.1, 30 is 3.0, 20 to 29 is 2.0 to 2.9, 10 is 1.3, 9 is 1.2, 8 is 1.1, 7 is 1.0. Any other number shows nothing.
- **GPU scheduling** (hardware-accelerated GPU scheduling) is `HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode`: 2 is On, 1 is Off. A missing value (the default on many PCs) shows nothing. It is shown with the main card.
- **Refresh rate hint**: for each display the GDI name comes from `DisplayConfigGetDeviceInfo` (type 1, source name), and `EnumDisplaySettingsExW` lists its modes at the current resolution. When the screen can do 10 Hz or more above what it runs at, the line says "60 Hz (supports up to 144 Hz)". A frequency of 0 or 1 in a mode means "default" and is ignored.
- **HDR and colour depth** come from `DisplayConfigGetDeviceInfo` type 9 (advanced colour): bit 0 is supported, bit 1 is on; the bits for each channel are shown as "10-bit".
- **Scale and primary display**: the source mode's position gives the display's place on the desktop (the one at 0,0 is primary, and is labelled only when there are several displays). `MonitorFromPoint` on the display's middle and `GetDpiForMonitor` (`shcore.dll`, effective DPI) give the scale: 96 is 100%, 144 is 150%.

## Storage & Drive Health

Each physical drive is opened with **no access rights** (access 0), which is allowed without administrator permission and is enough to ask the storage driver questions about the drive. Reading the drive's contents is never attempted.

- **What it is**: vendor and product, firmware, bus (NVMe, SATA, USB and so on), whether it is removable, whether it pays a seek penalty (no penalty means an SSD, a penalty means a hard disk), whether TRIM is on, and its temperature when the driver reports one. Virtual disks (a mounted disk image, a Storage Spaces disk) are skipped.
- **Capacity** comes from the drive geometry call, because the exact-length call needs read access, which only an administrator has. Drive capacity is shown in the maker's units (1 TB is 1,000 GB), volumes in Windows' (1 GB is 1,024 MB), so a "1 TB" drive has a volume of about 931 GB.
- **NVMe health** is the SMART / Health Information log page (log id 2, 512 bytes), asked for through `IOCTL_STORAGE_QUERY_PROPERTY` with `StorageAdapterProtocolSpecificProperty` first and `StorageDeviceProtocolSpecificProperty` after. Windows allows this without administrator permission for NVMe drives that use its own driver. Read: the critical warning bits, temperature (Kelvin to Celsius), available spare and its threshold, percentage used, data units read and written (each is 1,000 blocks of 512 bytes), power cycles, power-on hours, unsafe shutdowns and media errors. Counters are 128-bit; one that does not fit in 64 bits is saturated, not wrapped. Life remaining is 100 minus percentage used, never below 0 (percentage used can pass 100).
- **Serial number** is the storage device descriptor's serial (the string at the offset in field 24), tidied: NVMe drives give it as "6479_A7A4_4AC0_1531." and the trailing full stop is dropped. It is shown in monospace.
- **Warning temperature**: the temperature descriptor also holds the drive's own warning threshold (a SHORT at byte 10 of the answer; the critical threshold is at byte 8). It counts when it is between 1 and 149 °C. A drive at or above it says "72 °C (at warning threshold 70 °C)". This is a line of information; it does not change the card's tone, which is still decided by the drive's health report.
- **Encryption** is each volume's "System.Volume.BitLockerProtection" shell property, the same one Explorer uses for the padlock on a drive's icon. It is read through `SHCreateItemFromParsingName` (an `IShellItem2`) and `IShellItem2::GetInt32`, with the key from `PSGetPropertyKeyFromName`, which needs no administrator permission and no `PROPVARIANT`. 1 is "BitLocker on", 2 "Off", 3 "Encrypting", 4 "Decrypting", 5 "BitLocker suspended", 6 "Locked"; any other answer, or a failure, shows nothing. `IShellItem2` lists every method before `GetInt32` in the order of `ShObjIdl_core.h` (IUnknown, IShellItem's five, then `GetPropertyStore`, `GetPropertyStoreWithCreateObject`, `GetPropertyStoreForKeys`, `GetPropertyDescriptionList`, `Update`, `GetProperty`, `GetCLSID`, `GetFileTime`, `GetInt32`) and the COM object is always released.
- **SATA and other drives** do not share SMART without administrator permission (the ATA pass-through call needs it). They show their model, type, size and TRIM, and the drive's details say "Detailed SMART health isn't exposed without administrator permission". That is calm information, not a warning, and the card says **Info**.

**Attention** is shown when any NVMe drive has a critical warning, has used 90% or more of its rated life, or has media errors. **Low space** is shown when a volume has under 10% free and under 20 GB free (a large volume with 10% free still has room). **Good** is shown when at least one drive's own report is clean and neither of those applies. Otherwise the card says **Info** and shows the facts it has.

## Battery

Health is how much charge the battery holds now compared with when it was new:

**health % = full charge capacity ÷ design capacity × 100**

Both numbers are energy, in milliwatt-hours (mWh). Design capacity is what the cells were built to hold. Full charge capacity is what the battery's own gauge says a full charge holds today. The percentage in the taskbar is something else: it is the charge left divided by today's full capacity, so a worn battery can still read 100% when it is full.

| Grade | Health |
| --- | --- |
| Good | 80% or more |
| Fair | 60% to 79% |
| Worn | below 60% |

About 80% is the point where makers usually call a battery worn. Windows has no threshold of its own; the percentage is the measurement and the words are a reading aid. A battery that reports slightly more than it was built for (a new one often does) is capped at 100%.

A battery driver answers questions about its own battery. TidyWindow asks the same ones `powercfg /batteryreport` does:

1. `SetupDiGetClassDevs` for the battery device class lists every battery Windows has now. A desktop has none.
2. Each is opened for reading, and `IOCTL_BATTERY_QUERY_TAG` gives the tag that says which battery is in the slot. No tag means an empty slot, which is skipped without an error.
3. `IOCTL_BATTERY_QUERY_INFORMATION` with `BatteryInformation` returns design capacity, full charge capacity, cycle count, chemistry and a flag for batteries that count in their own units. The same call with `BatteryDeviceName` and `BatteryManufactureName` returns the name and the maker.

Other ways were considered:

| Way | Why not |
| --- | --- |
| `powercfg /batteryreport` | Writes an HTML file the app would have to find and parse, and its layout is localised. |
| WMI `root\wmi` (`BatteryStaticData`, `BatteryFullChargedCapacity`) | Gives the same numbers and works, but loads the WMI stack for a few values, and the classes are missing on some PCs that still have a battery. |
| `Windows.Devices.Power.Battery` (WinRT) | Right numbers, but `TidyWindow.Core` targets plain `net10.0`, so it is not available there, and the project avoids packages to add it. Its aggregate report also adds batteries together, which hides which one is worn. |
| `Win32_Battery` | Its charge is the taskbar level, and design and full capacity are often missing. |

On the same open handle two more questions are asked, and a refusal to either only leaves their facts out:

4. `IOCTL_BATTERY_QUERY_STATUS` (`0x29404C`) with a `BATTERY_WAIT_STATUS` (the tag, a timeout of 0) returns `BATTERY_STATUS`: the power state (bit 0 on mains, 1 discharging, 2 charging, 3 critical), the charge left (`0xFFFFFFFF` is unknown), the voltage in mV (0 or `0xFFFFFFFF` is unknown) and the rate in mW (`0x80000000` is unknown). Windows counts power going in as positive and out as negative, but some drivers report the size only, so the state decides the sign. The card shows "Status", "Charge" (charge left over full charge, at most 100%), "Power" ("+42.5 W (charging)" or "-11.4 W (discharging)"; not shown for a battery counting in its own units, or at 0) and "Voltage" ("11.8 V").
5. `IOCTL_BATTERY_QUERY_INFORMATION` with `BatteryManufactureDate` (level 5) returns a day, a month and a year. It is shown as "4 Mar 2023" only when the year is 2000 to 2100 and the day and month make a real date; many batteries answer with zeros.

Asking the driver needs no administrator permission, starts no program and writes no file. On the PC this was built on it returned the same full charge capacity as `BatteryFullChargedCapacity` in WMI.

- **The card** has its own button, so the answer appears where the question was asked: the percent, a bar, a line such as "Holds 42,100 of 50,000 mWh · checked 12:31 AM", and a word for the grade beside the title. It is also checked when Refresh is used.
- **View details** opens the headline and what it means, full charge, design capacity, capacity lost to wear, cycle count, chemistry, maker and name, and notes on reading the number.
- **Two batteries** are shown as one summed figure on the card (total full charge over total design capacity, which is not the same as the average of the two) and one block each in the details.
- **No battery** shows "No battery in this PC", with no button. `PowerSource.HasBattery()` decides, the same check Lab uses to warn laptop users about performance plans.

## Network

`NetworkInterface` gives each adapter's status, type, link speed, addresses, gateways and DNS servers. Only adapters that are up and have an address are listed. Loopback and tunnel adapters are left out, and so are virtual adapters (Hyper-V and WSL switches, VPNs, TAP and Wintun, Bluetooth) when a real one is present; a virtual machine whose only adapter is virtual keeps it. The primary connection is the real adapter with a gateway. IPv6 addresses that only work on one link are labelled "(this network only)", and the zone number Windows appends ("%14") is removed. A link speed that is 0 or absurdly large (some adapters say "no limit") is left out.

- **IP assignment** is `GetIPv4Properties().IsDhcpEnabled`: "Automatic (DHCP)" or "Static". An IPv6-only adapter has no IPv4 settings (Windows throws), and shows nothing.
- **Wi-Fi** comes from the WLAN service in `wlanapi.dll` (`WlanOpenHandle`, `WlanQueryInterface` for the current connection, `WlanGetNetworkBssList`, `WlanFreeMemory`, `WlanCloseHandle`), for the Wi-Fi adapter whose interface GUID is the network adapter's id. It needs no administrator permission and gives nothing on a PC without Wi-Fi. The connection gives the network name, the signal quality (0 to 100), the PHY type and the authentication algorithm; the access point's address in it is looked up in the list of access points to get its exact centre frequency, which says the band (2.4, 5 or 6 GHz) and the channel unambiguously. PHY types: 802.11n is Wi-Fi 4, ac Wi-Fi 5, ax Wi-Fi 6 (Wi-Fi 6E on the 6 GHz band), be Wi-Fi 7; older ones are named 802.11a, b and g. Signal is said as "88% (Excellent)": 80 and over Excellent, 60 Good, 40 Fair, under 40 Weak. Security names follow `DOT11_AUTH_ALGORITHM` in the Windows SDK: Open, Shared, WPA, WPA2 and WPA3 in Personal and Enterprise, OWE, and WPA3-Enterprise 192-bit (value 8; plain WPA3-Enterprise is 11). Shown: "Wi-Fi network", "Signal", "Wi-Fi standard", "Band" ("5 GHz (Channel 149)") and "Security".
- **Active VPN** lists connected adapters whose name or description looks like a VPN (vpn, wireguard, tailscale, zerotier, openvpn, wintun, tap-, tap windows, nordlynx, proton, mullvad, anyconnect, globalprotect). It looks at every adapter that is up and has an address of its own, including tunnels, so a VPN is found even though its adapter is not in the list above; Hyper-V, WSL, Docker, VMware, VirtualBox and Bluetooth adapters are never VPNs. The list of adapters is filtered exactly as before.

## Copy specs

The report is plain text: the device, Windows and uptime, then one block per card with its status in brackets and the same facts the details show, labels in a fixed column. It is built from the same card data the page shows, so the two never disagree. The battery is included when this PC has one and it has been checked. Placeholders and zero values are removed before the report is made, not after.

## What can go wrong

- **A part will not read.** Each part is read on its own. One that throws or is refused shows as **Unavailable** with the reason, and the others are unaffected. If the read as a whole fails, the page keeps what it showed before, says why, and writes it to Logs.
- **Firmware that lies or leaves fields empty.** Placeholders are removed. A field that is not there, or is 0, is left out. An SMBIOS table that is cut short, or that has a wrong length, gives what was read before the damage.
- **A virtual machine** usually has no TPM or Secure Boot value, one adapter, a software graphics adapter and no drive health. Each of those says "Not reported" or shows only what is known.
- **Hybrid processors** are split into P and E cores only when Windows reports more than one efficiency class.
- **Memory speed** is the configured speed. The rated speed is shown too when it is higher.
- **Storage health without administrator permission.** NVMe drives on Windows' own driver answer; drives on a vendor's NVMe driver, USB bridges and most SATA drives may not. Their health is not guessed at.
- **Battery** has no design capacity on some batteries, so the health cannot be worked out and the page says so instead of showing 0% or 100%; a battery in its own units is not labelled mWh and is not added to another's; an unreadable battery is skipped while the others are shown; the full-charge figure is the gauge's estimate and moves a point or two with temperature and charge history; cycle count is reported by only some batteries.
- **Uptime** counts from the last full start. A PC that uses Fast Startup restarts the count only on a restart, not on shut down and start.

## Tests

In `tests/TidyWindow.Tests/Health/`:

- `BatteryHealthTests.cs`: the battery percentage and its cap, missing capacities, the grade boundaries at 60 and 80, wear, summed against averaged batteries, batteries in their own units and the chemistry names. A read-only live test reads this PC.
- `SmbiosParserTests.cs`: synthetic firmware tables built byte by byte: BIOS, system, board, chassis, processor, DDR4 and DDR5 sticks, the extended size (0x7FFF) and extended speeds (0xFFFF), sizes in KB, empty and unknown slots, slot counting, short structures, tables cut at every possible length, strings with no terminator, and placeholder removal.
- `SystemInfoTests.cs`: formatting (sizes, uptime, link speed, refresh rate, clocks), the Windows 10 to 11 name, placeholder removal, processor topology from synthetic records (hybrid, three classes, one class, caches, bad sizes), memory totals and the High usage line, graphics driver matching and ids, network filtering, and the card text.
- `StorageHealthTests.cs`: a synthetic 512-byte NVMe log (Kelvin to Celsius, percentage used above 100, 128-bit counters, warning bits, grading) and the storage card (Good, Attention, Low space, Info, no health report).
- `GoldenGemTests.cs`: every fact added on 8 December 2026. SMBIOS type 1 serial (and placeholders), type 16 maximum capacity (KB, the extended field, sums, excluded uses) and error correction, type 17 voltage; install date, activation, code-integrity flags; microcode for 4 and 8 bytes and odd lengths, instruction-set names; hardware reserved, commit and page file, the rated-speed hint; WDDM versions, GPU scheduling, the refresh rate hint, HDR, colour depth and scale; drive serials, the temperature descriptor and warning threshold, BitLocker states; battery power state, rate sign, voltage, charge and manufacture date; Wi-Fi connection and access-point buffers, band, channel, standard, security and signal words, VPN names, and the facts on the cards. Live tests read this PC with the real readers and write what they saw to the test output.
- `LiveTelemetryTests.cs`: the live numbers. The processor percentage from counter pairs (idle, busy, rounding, a counter that went backwards, no time passing) and its first-sample baseline; memory carried over from the full read with only the moving numbers replaced; a battery status patch that keeps capacities, chemistry, maker and date; bytes to bits per second and the speed words; the Wi-Fi signal read from the connection attributes alone; the interface table checked against .NET's own counters; storage free space and temperatures; the processor card with and without a usage; and the page state (a patch before the first read, while busy, a changed card only, no event for the same value, speeds taken off when details close). Live tests run the samplers on this PC without administrator permission.
- `HealthPageTests.cs`: the card builders, Copy specs, and the page state without a window (not checked, first read, refresh while busy, cancel, a failing reader, opening and closing details), plus live tests that read this PC with the real readers and must pass on a machine with no administrator permission and no battery.

## Not done yet

- SMART health for SATA drives, which needs administrator permission.
- Per-core clocks, temperatures and fan speeds, which need a kernel driver.
- Keeping readings over time to show a trend.
