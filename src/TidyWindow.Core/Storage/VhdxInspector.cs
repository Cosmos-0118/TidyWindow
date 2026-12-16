using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace TidyWindow.Next.Core;

public enum VhdxKind { Wsl, Docker, Custom }

/// <summary>
/// One virtual hard disk file and what is known about it without starting anything. <see cref="HostOnDiskBytes"/> is what the file takes on the drive now; <see cref="VirtualBytes"/> is
/// the size the guest sees. <see cref="GuestUsedBytes"/> is what the Linux file system inside says it holds, and is null when that cannot be read (the file is in use, is not ext4, or
/// has a parent disk). <see cref="BlocksPresent"/> of <see cref="BlocksTotal"/> blocks of the file have been written at some time and not given back.
/// </summary>
public sealed record VhdxDisk(
    string Path, string Name, VhdxKind Kind, string? Distro, bool IsRunning, long HostApparentBytes, long HostOnDiskBytes, bool IsSparse, long VirtualBytes, long BlockSize,
    bool HasParent, long BlocksPresent, long BlocksTotal, long? GuestUsedBytes, long? GuestTotalBytes, long EstimatedReclaimableBytes, string? Note)
{
    /// <summary>The bytes of the blocks that have been written at some time.</summary>
    public long AllocatedBytes => BlocksPresent * BlockSize;
    public bool HasGuestInfo => GuestUsedBytes is not null;
    public string DisplayFolder => System.IO.Path.GetDirectoryName(Path) ?? Path;
}

/// <summary>Where the virtual disks of WSL and Docker Desktop are, and which of them are running now. Reads the registry and lists processes; it never starts a distribution.</summary>
public static class VhdxDiscovery
{
    public sealed record Candidate(string Path, string Name, VhdxKind Kind, string? Distro);

    /// <summary>A WSL distribution as the registry keeps it. <paramref name="RegistryKey"/> is the name of its subkey (a GUID) under <see cref="LxssKey"/>.</summary>
    public sealed record Distribution(string Name, string BasePath, int Version, string? VhdFileName, string? RegistryKey = null);

    /// <summary>Where WSL keeps its registrations, under the current user.</summary>
    internal const string LxssKey = @"Software\Microsoft\Windows\CurrentVersion\Lxss";

    private static readonly string[] DockerFolders = ["disk", "data", "main", "distro"];
    private static readonly string[] DockerProcesses = ["Docker Desktop", "com.docker.backend"];

    /// <summary>Every virtual disk worth listing: WSL 2 distributions, Docker Desktop's, and any the person added. The same file is listed once, under the most specific name.</summary>
    public static IReadOnlyList<Candidate> Find(IEnumerable<Distribution> distributions, string? localAppData, Func<string, bool> exists, IEnumerable<string> custom)
    {
        var found = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        void Add(Candidate candidate)
        {
            var key = CanonicalPath.Normalize(candidate.Path);
            if (key.Length == 0 || !exists(candidate.Path)) return;
            // A Docker disk is also a registered distribution; the Docker name says more, and the distribution's name is kept so the disk can be unregistered.
            if (!found.TryGetValue(key, out var seen)) found[key] = candidate;
            else if (seen.Kind != VhdxKind.Docker && candidate.Kind == VhdxKind.Docker) found[key] = candidate with { Distro = candidate.Distro ?? seen.Distro };
            else if (seen.Kind == VhdxKind.Docker && seen.Distro is null && candidate.Distro is not null) found[key] = seen with { Distro = candidate.Distro };
        }
        if (!string.IsNullOrEmpty(localAppData))
        {
            foreach (var folder in DockerFolders)
            {
                var file = folder == "disk" ? "docker_data.vhdx" : "ext4.vhdx";
                Add(new Candidate(System.IO.Path.Combine(localAppData, "Docker", "wsl", folder, file), folder == "disk" ? "Docker Desktop" : $"Docker Desktop ({folder})", VhdxKind.Docker, null));
            }
        }
        foreach (var distribution in distributions)
        {
            if (distribution.Version != 2 || string.IsNullOrWhiteSpace(distribution.BasePath)) continue;
            var folder = distribution.BasePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? distribution.BasePath[4..] : distribution.BasePath;
            Add(new Candidate(System.IO.Path.Combine(folder, distribution.VhdFileName ?? "ext4.vhdx"), distribution.Name, VhdxKind.Wsl, distribution.Name));
        }
        foreach (var path in custom) Add(new Candidate(path, System.IO.Path.GetFileNameWithoutExtension(path), VhdxKind.Custom, null));
        return found.Values.ToList();
    }

    public static IReadOnlyList<Distribution> ReadRegistry()
    {
        var distributions = new List<Distribution>();
        if (!OperatingSystem.IsWindows()) return distributions;
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(LxssKey);
            if (root is null) return distributions;
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key?.GetValue("DistributionName") is string distro && key.GetValue("BasePath") is string basePath)
                    distributions.Add(new Distribution(distro, basePath, key.GetValue("Version") is int version ? version : 1, key.GetValue("VhdFileName") as string, name));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return distributions;
    }

    /// <summary>The names of the distributions that are running now. Listing them does not start any; when WSL is not installed or does not answer, none are running.</summary>
    public static async Task<IReadOnlySet<string>> RunningDistrosAsync(CancellationToken cancellationToken)
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = await StorageProcess.RunAsync("wsl.exe", ["--list", "--running", "--quiet"], TimeSpan.FromSeconds(8), cancellationToken, utf8Wsl: true).ConfigureAwait(false);
        if (result is not { ExitCode: 0 }) return running;
        foreach (var line in result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) running.Add(line.Trim('\0', '\r', ' '));
        return running;
    }

    public static bool DockerRunning()
    {
        try { return DockerProcesses.Any(name => Process.GetProcessesByName(name).Length > 0); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

/// <summary>
/// Reads a virtual hard disk (.vhdx) file as it lies on the drive, without attaching it, starting what uses it or writing a byte. It follows the layout in [MS-VHDX]: the
/// region table finds the metadata (block size, virtual size) and the block allocation table (which blocks have been written); the first block holds the start of the Linux
/// file system, whose superblock says how much of the disk it really uses. That is what makes "this file could shrink by about N GB" possible. Checksums are not verified: a
/// damaged file only produces numbers that look wrong, and nothing here writes.
/// </summary>
public static class VhdxInspector
{
    private const int HeaderRegionOffset = 0x30000, BackupRegionOffset = 0x40000, RegionTableBytes = 0x10000;
    private const long MebiByte = 1024 * 1024;
    private const ulong PresentState = 6, PartiallyPresentState = 7;
    private static readonly Guid BatRegion = new("2DC27766-F623-4200-9D64-115E9BFD4A08"), MetadataRegion = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    private static readonly Guid FileParameters = new("CAA16737-FA36-4D43-B3B6-33F0AA44E76B"), VirtualDiskSize = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8"), LogicalSectorSize = new("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");

    /// <summary>What the file table of a disk says, read from a file. Null parts mean they could not be read.</summary>
    internal sealed record Layout(long VirtualBytes, long BlockSize, bool HasParent, long BlocksPresent, long BlocksTotal, long OverheadBytes, long? GuestUsedBytes, long? GuestTotalBytes);

    /// <summary>All the virtual disks found on this PC, with what each holds. Cheap: a few small reads each, and nothing is started.</summary>
    public static async Task<IReadOnlyList<VhdxDisk>> DiscoverAsync(IEnumerable<string> custom, CancellationToken cancellationToken)
    {
        var candidates = VhdxDiscovery.Find(VhdxDiscovery.ReadRegistry(), Environment.GetEnvironmentVariable("LOCALAPPDATA"), File.Exists, custom);
        var running = await VhdxDiscovery.RunningDistrosAsync(cancellationToken).ConfigureAwait(false);
        var docker = VhdxDiscovery.DockerRunning();
        return await Task.Run(() => candidates
            .Select(x => Inspect(x.Path, x.Name, x.Kind, x.Distro, x.Kind == VhdxKind.Docker ? docker || running.Any(name => name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase)) : x.Distro is not null && running.Contains(x.Distro)))
            .OrderByDescending(x => x.HostOnDiskBytes).ToList(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Reads one disk. Never throws for a file that cannot be read: it is listed with what is known, and a note.</summary>
    public static VhdxDisk Inspect(string path, string name, VhdxKind kind = VhdxKind.Custom, string? distro = null, bool running = false)
    {
        long apparent = 0, onDisk = 0;
        var sparse = false;
        try
        {
            var info = new FileInfo(path);
            apparent = info.Length;
            onDisk = StorageWin32.SizeOnDisk(path) ?? apparent;
            sparse = info.Attributes.HasFlag(FileAttributes.SparseFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Unreadable(path, name, kind, distro, running, "This file could not be read."); }

        Layout? layout = null;
        string? note = null;
        try { layout = ReadLayout(path); }
        catch (IOException) { note = running ? "In use while it runs. Its numbers are read when it stops." : "Another program has this file open."; }
        catch (UnauthorizedAccessException) { note = "This file could not be opened."; }
        catch (InvalidDataException ex) { note = ex.Message; }

        if (layout is null) return new VhdxDisk(path, name, kind, distro, running, apparent, onDisk, sparse, 0, 0, false, 0, 0, null, null, 0, note);
        // What the guest does not use is only worth freeing when the file has more than the guest needs, and a little of the file is always its own bookkeeping.
        var reclaim = layout.GuestUsedBytes is { } used ? Math.Max(0, onDisk - used - layout.OverheadBytes) : 0;
        if (layout.HasParent) note = "A differencing disk: it keeps only changes from its parent.";
        else if (layout.GuestUsedBytes is null) note ??= "Its file system could not be read, so the saving cannot be estimated.";
        return new VhdxDisk(path, name, kind, distro, running, apparent, onDisk, sparse, layout.VirtualBytes, layout.BlockSize, layout.HasParent, layout.BlocksPresent, layout.BlocksTotal, layout.GuestUsedBytes, layout.GuestTotalBytes, reclaim, note);
    }

    private static VhdxDisk Unreadable(string path, string name, VhdxKind kind, string? distro, bool running, string note) =>
        new(path, name, kind, distro, running, 0, 0, false, 0, 0, false, 0, 0, null, null, 0, note);

    internal static Layout ReadLayout(string path)
    {
        // Another program may have the file open for writing (a stopped but not yet released VM), so it is opened the way Explorer opens it to show its size.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);
        var signature = new byte[8];
        if (ReadAt(stream, 0, signature) < 8 || !signature.AsSpan().SequenceEqual("vhdxfile"u8)) throw new InvalidDataException("This is not a virtual hard disk file.");

        var regions = ReadRegions(stream);
        if (!regions.TryGetValue(MetadataRegion, out var metadata) || !regions.TryGetValue(BatRegion, out var bat)) throw new InvalidDataException("This virtual disk's layout could not be read.");
        var (blockSize, hasParent, virtualBytes, sector) = ReadMetadata(stream, metadata.Offset, metadata.Length);
        if (blockSize <= 0 || virtualBytes <= 0) throw new InvalidDataException("This virtual disk's layout could not be read.");

        // Payload blocks and sector-bitmap entries alternate in the table: one bitmap entry after every "chunk ratio" payload blocks.
        var chunkRatio = (1L << 23) * sector / blockSize;
        var payload = (virtualBytes + blockSize - 1) / blockSize;
        var first = ReadFirstEntry(stream, bat.Offset, bat.Length);
        var present = CountPresent(stream, bat.Offset, Math.Min(bat.Length / 8, payload + (payload - 1) / Math.Max(chunkRatio, 1)), chunkRatio);
        var (guestUsed, guestTotal) = hasParent ? (null, null) : ReadGuest(stream, first);
        return new Layout(virtualBytes, blockSize, hasParent, present, payload, 4 * MebiByte + bat.Length + metadata.Length, guestUsed, guestTotal);
    }

    private static Dictionary<Guid, (long Offset, long Length)> ReadRegions(FileStream stream)
    {
        var table = new byte[RegionTableBytes];
        foreach (var at in new[] { HeaderRegionOffset, BackupRegionOffset })
        {
            if (ReadAt(stream, at, table) < 16 || !table.AsSpan(0, 4).SequenceEqual("regi"u8)) continue;
            var count = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(table.AsSpan(8)), 2047);
            var regions = new Dictionary<Guid, (long, long)>();
            for (var i = 0; i < count && 16 + (i + 1) * 32 <= table.Length; i++)
            {
                var entry = table.AsSpan(16 + i * 32, 32);
                regions[new Guid(entry[..16])] = ((long)BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]), BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]));
            }
            return regions;
        }
        throw new InvalidDataException("This virtual disk's layout could not be read.");
    }

    private static (long BlockSize, bool HasParent, long VirtualBytes, long SectorBytes) ReadMetadata(FileStream stream, long offset, long length)
    {
        var region = new byte[Math.Clamp(length, 64, 1 << 20)];
        if (ReadAt(stream, offset, region) < 64 || !region.AsSpan(0, 8).SequenceEqual("metadata"u8)) throw new InvalidDataException("This virtual disk's layout could not be read.");
        var count = Math.Min((int)BinaryPrimitives.ReadUInt16LittleEndian(region.AsSpan(10)), 2047);
        long block = 0, size = 0, sector = 512;
        var parent = false;
        for (var i = 0; i < count && 32 + (i + 1) * 32 <= region.Length; i++)
        {
            var entry = region.AsSpan(32 + i * 32, 32);
            var id = new Guid(entry[..16]);
            long at = BinaryPrimitives.ReadUInt32LittleEndian(entry[16..]), size32 = BinaryPrimitives.ReadUInt32LittleEndian(entry[20..]);
            if (at + size32 > region.Length) continue;
            var item = region.AsSpan((int)at, (int)size32);
            if (id == FileParameters && item.Length >= 8) { block = BinaryPrimitives.ReadUInt32LittleEndian(item); parent = (BinaryPrimitives.ReadUInt32LittleEndian(item[4..]) & 2) != 0; }
            else if (id == VirtualDiskSize && item.Length >= 8) size = (long)BinaryPrimitives.ReadUInt64LittleEndian(item);
            else if (id == LogicalSectorSize && item.Length >= 4) sector = BinaryPrimitives.ReadUInt32LittleEndian(item);
        }
        return (block, parent, size, sector is 512 or 4096 ? sector : 512);
    }

    private static ulong ReadFirstEntry(FileStream stream, long offset, long length)
    {
        var entry = new byte[8];
        return length >= 8 && ReadAt(stream, offset, entry) == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(entry) : 0;
    }

    /// <summary>Counts the payload blocks that hold data, reading the table in big sequential pieces. A block that is zero, unmapped or never written takes no room in the file.</summary>
    private static long CountPresent(FileStream stream, long offset, long entries, long chunkRatio)
    {
        const int Piece = 1 << 20;
        var buffer = new byte[Piece];
        long present = 0;
        for (long index = 0; index < entries;)
        {
            var take = (int)Math.Min(Piece / 8, entries - index);
            var got = ReadAt(stream, offset + index * 8, buffer.AsSpan(0, take * 8)) / 8;
            if (got <= 0) break;
            for (var i = 0; i < got; i++, index++)
            {
                if (chunkRatio > 0 && index % (chunkRatio + 1) == chunkRatio) continue;
                var state = BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(i * 8)) & 7;
                if (state is PresentState or PartiallyPresentState) present++;
            }
        }
        return present;
    }

    /// <summary>The first block holds the start of the guest's disk, so for a disk that is one ext4 file system (as WSL and Docker make them) the superblock is 1 KB into it.</summary>
    private static (long? Used, long? Total) ReadGuest(FileStream stream, ulong firstEntry)
    {
        if ((firstEntry & 7) != PresentState) return (null, null);
        var block = new byte[1024];
        if (ReadAt(stream, (long)(firstEntry >> 20) * MebiByte + 1024, block) < block.Length) return (null, null);
        var superblock = block.AsSpan();
        if (BinaryPrimitives.ReadUInt16LittleEndian(superblock[0x38..]) != 0xEF53) return (null, null);
        var shift = BinaryPrimitives.ReadUInt32LittleEndian(superblock[0x18..]);
        if (shift > 6) return (null, null);
        long total = BinaryPrimitives.ReadUInt32LittleEndian(superblock[4..]), free = BinaryPrimitives.ReadUInt32LittleEndian(superblock[0x0C..]);
        // With the 64-bit feature the counts have a high half as well.
        if ((BinaryPrimitives.ReadUInt32LittleEndian(superblock[0x60..]) & 0x80) != 0)
        {
            total |= (long)BinaryPrimitives.ReadUInt32LittleEndian(superblock[0x150..]) << 32;
            free |= (long)BinaryPrimitives.ReadUInt32LittleEndian(superblock[0x158..]) << 32;
        }
        var unit = 1024L << (int)shift;
        return free > total ? (null, null) : ((total - free) * unit, total * unit);
    }

    private static int ReadAt(FileStream stream, long offset, Span<byte> destination)
    {
        var done = 0;
        while (done < destination.Length)
        {
            var got = RandomAccess.Read(stream.SafeFileHandle, destination[done..], offset + done);
            if (got <= 0) break;
            done += got;
        }
        return done;
    }
}

/// <summary>Runs a program to the end, or stops it after a limit, and says what it printed. For the few small commands the Storage page needs.</summary>
internal static class StorageProcess
{
    public sealed record Outcome(int ExitCode, string Output);

    /// <param name="utf8Wsl">Asks wsl.exe for UTF-8 text instead of its default UTF-16, which cannot be read as lines.</param>
    /// <returns>Null when the program is not there, could not start, or ran past <paramref name="timeout"/> (it is then stopped).</returns>
    public static async Task<Outcome?> RunAsync(string file, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken, bool utf8Wsl = false)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (utf8Wsl) start.Environment["WSL_UTF8"] = "1";
        Process? process;
        try { process = Process.Start(start); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
        if (process is null) return null;
        using (process)
        {
            process.StandardInput.Close();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
                return new Outcome(process.ExitCode, await output.ConfigureAwait(false) + await error.ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }
    }
}
