# System info: what this PC is made of, and how each part is holding up

Research and implementation decision, 16 November 2026, expanded 4 December 2026. The System info tab in Overview is a System Information and Hardware Health page. It lists the parts of this PC in seven cards, says in a word how each is doing, and opens the details behind it. It reads when the person asks, changes nothing, needs no administrator permission and runs nothing in the background.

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

Reads run on a worker thread with a cancellation token, and the result is handed back to the window's thread. Nothing runs on a timer.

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
| Network | `NetworkInterface.GetAllNetworkInterfaces()`. |

### Why not WMI, or a hardware-monitoring library

| Way | Why not |
| --- | --- |
| WMI (`Win32_Processor`, `Win32_PhysicalMemory`, `MSFT_PhysicalDisk` and the rest) | Needs `System.Management`, a package, in a project that has none. It loads the WMI service stack for a few values, is slow on first use, and several classes are empty or wrong on some PCs. The numbers it returns come from the same SMBIOS tables, registry keys and drivers read directly here. |
| LibreHardwareMonitor and similar | Reads sensors and SMART with a kernel driver that needs administrator permission and a signed driver the app would have to ship and load. That is far outside "read-only, no elevation, no background work". |
| `wmic`, `systeminfo`, `Get-ComputerInfo` | Start a program, depend on the language Windows is set to when parsing, and `wmic` is gone from new Windows builds. |

## System & Security

The card is **Secure** when the PC starts with UEFI, Secure Boot is on and the TPM is version 2.0, which is what Windows 11 asks for. It says **Check security** only when something is known to be off: Legacy BIOS, Secure Boot off, or no TPM found. A feature Windows does not report (common in virtual machines) is **Info** and shown as "Not reported", not as a problem.

The model is the SMBIOS system manufacturer and product, falling back to the motherboard, then to the computer name. Firmware that never filled a field in leaves placeholders ("To Be Filled By O.E.M.", "Default string", "System Product Name", "System manufacturer", "None", "Unknown", "N/A", "00000000"); `HealthFormat.Clean` drops all of them wherever text from firmware or a driver is shown, so the page leaves the line out instead of printing nonsense.

## Processor

Core and thread counts come from the processor relationships: one record per physical core, each with a mask of its logical processors. When the cores do not all share one **efficiency class**, the processor is hybrid. On Windows a *higher* class is the faster, hungrier core (the documentation says a higher value has greater performance and less efficiency), so the cores of the highest class are counted as performance (P) cores and the rest as efficient (E) cores: "14 cores (6P + 8E) · 20 threads". With three classes (some mobile Intel processors have low-power E-cores) the highest is P and the other two are E. When all cores share a class, no split is shown.

Cache sizes are totals across all cores, which is how Task Manager counts: every L1 data and instruction cache, every L2, and the L3. Trace caches are skipped. The base clock is the registry's `~MHz`, the rated speed. A clock, cache or size that is not reported (0) is left out; the page never prints "0 MHz" or "0 GB".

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

The speed on the card is the configured speed: what the memory runs at, which can be lower than its rating when a profile such as XMP or EXPO is off. Some firmware that follows an older SMBIOS reports that field in MHz, not MT/s; the number is shown as the firmware gave it.

## Graphics & Displays

DXGI lists the adapters. Its dedicated video memory is a 64-bit number, so a card with more than 4 GB is read correctly, which `Win32_VideoController.AdapterRAM` cannot do. The software adapter ("Microsoft Basic Render Driver") is left out unless nothing else is there. The main card is the one with the most memory of its own. A figure under 512 MB is the small slice built-in graphics reserve, not a card's memory, so those say "Shares system memory" instead.

Displays come from the display configuration the desktop is using: only displays that are on are listed, with the name Windows shows in its display settings, the desktop resolution, the signal's refresh rate (rounded: 59.94 Hz reads as 60 Hz) and how it is connected.

## Storage & Drive Health

Each physical drive is opened with **no access rights** (access 0), which is allowed without administrator permission and is enough to ask the storage driver questions about the drive. Reading the drive's contents is never attempted.

- **What it is**: vendor and product, firmware, bus (NVMe, SATA, USB and so on), whether it is removable, whether it pays a seek penalty (no penalty means an SSD, a penalty means a hard disk), whether TRIM is on, and its temperature when the driver reports one. Virtual disks (a mounted disk image, a Storage Spaces disk) are skipped.
- **Capacity** comes from the drive geometry call, because the exact-length call needs read access, which only an administrator has. Drive capacity is shown in the maker's units (1 TB is 1,000 GB), volumes in Windows' (1 GB is 1,024 MB), so a "1 TB" drive has a volume of about 931 GB.
- **NVMe health** is the SMART / Health Information log page (log id 2, 512 bytes), asked for through `IOCTL_STORAGE_QUERY_PROPERTY` with `StorageAdapterProtocolSpecificProperty` first and `StorageDeviceProtocolSpecificProperty` after. Windows allows this without administrator permission for NVMe drives that use its own driver. Read: the critical warning bits, temperature (Kelvin to Celsius), available spare and its threshold, percentage used, data units read and written (each is 1,000 blocks of 512 bytes), power cycles, power-on hours, unsafe shutdowns and media errors. Counters are 128-bit; one that does not fit in 64 bits is saturated, not wrapped. Life remaining is 100 minus percentage used, never below 0 (percentage used can pass 100).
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

Asking the driver needs no administrator permission, starts no program and writes no file. On the PC this was built on it returned the same full charge capacity as `BatteryFullChargedCapacity` in WMI.

- **The card** has its own button, so the answer appears where the question was asked: the percent, a bar, a line such as "Holds 42,100 of 50,000 mWh · checked 12:31 AM", and a word for the grade beside the title. It is also checked when Refresh is used.
- **View details** opens the headline and what it means, full charge, design capacity, capacity lost to wear, cycle count, chemistry, maker and name, and notes on reading the number.
- **Two batteries** are shown as one summed figure on the card (total full charge over total design capacity, which is not the same as the average of the two) and one block each in the details.
- **No battery** shows "No battery in this PC", with no button. `PowerSource.HasBattery()` decides, the same check Lab uses to warn laptop users about performance plans.

## Network

`NetworkInterface` gives each adapter's status, type, link speed, addresses, gateways and DNS servers. Only adapters that are up and have an address are listed. Loopback and tunnel adapters are left out, and so are virtual adapters (Hyper-V and WSL switches, VPNs, TAP and Wintun, Bluetooth) when a real one is present; a virtual machine whose only adapter is virtual keeps it. The primary connection is the real adapter with a gateway. IPv6 addresses that only work on one link are labelled "(this network only)", and the zone number Windows appends ("%14") is removed. A link speed that is 0 or absurdly large (some adapters say "no limit") is left out.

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
- `HealthPageTests.cs`: the card builders, Copy specs, and the page state without a window (not checked, first read, refresh while busy, cancel, a failing reader, opening and closing details), plus live tests that read this PC with the real readers and must pass on a machine with no administrator permission and no battery.

## Not done yet

- SMART health for SATA drives, which needs administrator permission.
- Per-core clocks, temperatures and fan speeds, which need a kernel driver.
- Keeping readings over time to show a trend.
