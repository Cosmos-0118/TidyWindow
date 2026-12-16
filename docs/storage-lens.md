# Storage Lens

Implementation decision, December 2026. "Why is my C: drive full?" usually ends with three separate tools: a space visualizer, a manual `diskpart` session to shrink WSL or Docker disks, and a duplicate finder. Storage Lens puts the three on one page, after Cleanup in the sidebar, with no new packages (.NET 10 and Win32 only).

| Tab | What it does |
| --- | --- |
| **Space Map** | Sizes a drive or folder and draws it as a nested treemap, with **Top folders** and **Largest files** lists. |
| **Virtual Disks** | Finds WSL 2 and Docker Desktop `.vhdx` files, shows how much of each is really used, and compacts or deletes one. |
| **Duplicates** | Finds files with identical contents in the folders you choose and moves the extra copies to a held folder. |
| **Undo** | Lists held copies by date, to put back where they were or delete for good. |

## Elevation

TidyWindow itself never runs as administrator. Reading a drive's file table and compacting a disk Windows holds both need those rights, so they run in a separate helper (`TidyWindow.CleanHost.exe` in its storage mode, `StorageHost`) started through the Windows permission prompt, over a private pipe. The helper accepts a drive letter or a `.vhdx` path and nothing else, never a command or script, and checks each again on its own side. It leaves by itself when idle, and stopping a scan closes it.

## Space Map

**NTFS drives are sized from the file table.** The helper reads the volume's `$MFT` directly (volume geometry, record fixups, extension records, fragmented tables) instead of opening every folder. Hard links are counted once, so WinSxS does not inflate the total, and the size is what each file really takes on disk, which matters for compressed and sparse files.

**A second look takes milliseconds.** The helper remembers the last two drives it read, with the position of each drive's USN change journal. Next time it asks the journal which files changed, re-reads only those and rebuilds the map. If the journal was reset or wrapped, too much changed, or anything is unreadable, it says so and reads the whole table again: a wrong map is worse than a slow one.

**Everything else is walked.** A folder you picked, a drive that is not NTFS, or an NTFS drive when the permission prompt was declined is sized folder by folder with `FindFirstFileExW`, a few folders in parallel. Junctions and symbolic links are not entered, so a link cannot loop or be counted twice. Folders that cannot be opened are counted and skipped. A bare drive letter is treated as the whole drive.

**The map.** Tiles are laid out with the squarified treemap algorithm and coloured **By file type** or **By folder**. The colours are derived in OKLab/OKLCH from the active theme's own accent and status colours, so they match all 23 themes, keep text contrast at WCAG AA or better, and avoid the muddy olive band. Click a tile to go in; the address bar can also be edited directly. **Add folder** in the page header keeps a folder of your own beside the drives (saved in `%LOCALAPPDATA%\TidyWindow.Next\storage-folders.json`).

## Virtual Disks

WSL 2 distributions are found under `HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss`, Docker Desktop's disks at their usual paths, and **Add disk…** takes any other `.vhdx`. Each disk is inspected read-only, without starting WSL or Docker: the VHDX header and block table give the file's real size and capacity, and the ext4 superblock inside gives how much Linux says it uses. That difference is what compacting can give back.

**Compact** follows Microsoft's documented order: optionally `fstrim` inside Linux (**Trim before compact**) so freed blocks are handed back, `wsl --shutdown` and a wait until nothing holds the file, then Windows' own `diskpart compact vdisk` in the helper. It works the same on Windows Home and Pro and needs no Hyper-V. Nothing inside the disk changes; only the file on the host drive gets smaller. The path is validated on both sides because it ends up in a `diskpart` script.

**Delete…** removes a disk completely: the WSL registration first (so WSL keeps no dead entry), then the file, then the empty folder WSL or Docker made. It runs as you, not in the helper, because `wsl.exe` and the registration belong to the signed-in account. A Docker disk is only removed while Docker Desktop is closed. Only when Windows itself holds the file, attached as a drive for example, is the helper asked to detach and delete it. Every step is checked afterwards. Deleting a disk cannot be undone, and the confirmation says so (for a Docker disk, that its images, containers and volumes go with it).

## Duplicates

The scan runs on below-normal-priority worker threads, so the page and the PC stay responsive, and works in stages so most files are never opened:

1. List the chosen folders with `NtQueryDirectoryFile`, which returns sizes and NTFS file IDs without opening anything. Unique sizes drop out, and hard links to the same file are merged here.
2. Hash the first 4 KB of each remaining file (small files are hashed whole).
3. Hash 4 KB from the middle and 4 KB from the end.
4. Hash the whole file with BLAKE3, in 1 MB reads, checking the file did not change length while it was read.

BLAKE3 is a built-in managed implementation with AVX2 and 128-bit vector paths, checked against the official test vectors. Hashes are cached per session by volume, file ID, length and timestamps, so a second scan is near-instant. On a spinning disk, files are read in file-ID order with less parallelism. The default minimum size is 1 MB (64 KB, 10 MB and 100 MB are offered), and `.git` and `node_modules` folders are skipped unless you ask for them. System folders, Program Files, ProgramData, the Recycle Bin, System Volume Information and `Windows.old` are never scanned.

**Nothing is deleted outright.** Chosen copies move to TidyWindow's held folder (`%LOCALAPPDATA%\TidyWindow.Next\Undo`, shared with Cleanup) for 14 days. When moving them, three things are checked again: a group always keeps at least one copy (unless you confirm otherwise for that request), nothing in a protected place is touched, and a file that changed since the scan is left alone because it may no longer be a copy. **Empty now** on the Undo tab deletes everything held, for good, to release the space early.

## Undo

The **Undo** tab lists what Storage Lens holds, grouped by date, with each file's original path. A held move can be put back exactly where it came from, or deleted for good. Held files are removed automatically after 14 days, as in Cleanup.
