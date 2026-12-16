using System.Buffers.Binary;
using System.Text;
using TidyWindow.Next.Core;
using Xunit;

namespace TidyWindow.Next.Tests;

public sealed class VhdxInspectorTests : IDisposable
{
    private const long Mb = 1024 * 1024;
    private static readonly Guid BatRegion = new("2DC27766-F623-4200-9D64-115E9BFD4A08"), MetadataRegion = new("8B7CA206-4790-4B9A-B8FE-575F050F886E");
    private static readonly Guid FileParameters = new("CAA16737-FA36-4D43-B3B6-33F0AA44E76B"), VirtualDiskSize = new("2FA54224-CD1B-4876-B211-5DBED83BF4B8"), LogicalSector = new("8141BF1D-A96F-4709-BA47-F233A8FAAB5F");
    private readonly string folder = Path.Combine(Path.GetTempPath(), "tidywindow-vhdx-" + Guid.NewGuid().ToString("N"));

    public VhdxInspectorTests() => Directory.CreateDirectory(folder);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    /// <summary>What goes into a disk file made for a test.</summary>
    private sealed record Spec(long Virtual = 8 * Mb, long Block = Mb, bool Parent = false, int Present = 3, int? SuperMagic = 0xEF53, uint TotalBlocks = 2048, uint FreeBlocks = 1500, uint BlockShift = 2,
        uint Incompat = 0, uint TotalHigh = 0, uint FreeHigh = 0, bool FirstBlockPresent = true);

    private const long MetadataAt = 0x200000, BatAt = 0x300000, FirstBlockAt = 4 * Mb, MetadataLength = 0x100000, BatLength = 0x100000;

    /// <summary>Writes a disk file with the layout of [MS-VHDX]: file id, region table, metadata and block allocation table, and an ext4 superblock in the first block.</summary>
    private string Disk(Spec spec, string name = "ext4.vhdx")
    {
        var path = Path.Combine(folder, name);
        var bytes = new byte[FirstBlockAt + Mb + (spec.Present + 1) * Mb];
        "vhdxfile"u8.CopyTo(bytes);

        var table = bytes.AsSpan(0x30000);
        "regi"u8.CopyTo(table);
        BinaryPrimitives.WriteUInt32LittleEndian(table[8..], 2);
        Region(table[16..], MetadataRegion, MetadataAt, (uint)MetadataLength);
        Region(table[48..], BatRegion, BatAt, (uint)BatLength);

        var metadata = bytes.AsSpan((int)MetadataAt);
        "metadata"u8.CopyTo(metadata);
        BinaryPrimitives.WriteUInt16LittleEndian(metadata[10..], 3);
        MetadataItem(metadata, 0, FileParameters, 0x10000, 8, entry =>
        {
            BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)spec.Block);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], spec.Parent ? 2u : 0u);
        });
        MetadataItem(metadata, 1, VirtualDiskSize, 0x10008, 8, entry => BinaryPrimitives.WriteUInt64LittleEndian(entry, (ulong)spec.Virtual));
        MetadataItem(metadata, 2, LogicalSector, 0x10010, 4, entry => BinaryPrimitives.WriteUInt32LittleEndian(entry, 512));

        // Payload blocks 0.. hold data at 4 MB on; the rest are zero blocks.
        var bat = bytes.AsSpan((int)BatAt);
        var payload = (int)((spec.Virtual + spec.Block - 1) / spec.Block);
        for (var i = 0; i < payload; i++)
        {
            ulong entry = i < spec.Present ? (ulong)(4 + i) << 20 | (i == 0 && !spec.FirstBlockPresent ? 2UL : 6UL) : 2UL;
            BinaryPrimitives.WriteUInt64LittleEndian(bat[(i * 8)..], entry);
        }

        if (spec.SuperMagic is { } magic)
        {
            var super = bytes.AsSpan((int)(FirstBlockAt + 1024));
            BinaryPrimitives.WriteUInt32LittleEndian(super[4..], spec.TotalBlocks);
            BinaryPrimitives.WriteUInt32LittleEndian(super[0x0C..], spec.FreeBlocks);
            BinaryPrimitives.WriteUInt32LittleEndian(super[0x18..], spec.BlockShift);
            BinaryPrimitives.WriteUInt16LittleEndian(super[0x38..], (ushort)magic);
            BinaryPrimitives.WriteUInt32LittleEndian(super[0x60..], spec.Incompat);
            BinaryPrimitives.WriteUInt32LittleEndian(super[0x150..], spec.TotalHigh);
            BinaryPrimitives.WriteUInt32LittleEndian(super[0x158..], spec.FreeHigh);
        }
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static void Region(Span<byte> entry, Guid id, long offset, uint length)
    {
        id.TryWriteBytes(entry);
        BinaryPrimitives.WriteUInt64LittleEndian(entry[16..], (ulong)offset);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[24..], length);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[28..], 1);
    }

    private static void MetadataItem(Span<byte> metadata, int index, Guid id, uint at, uint length, Action<Span<byte>> fill)
    {
        var entry = metadata[(32 + index * 32)..];
        id.TryWriteBytes(entry);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[16..], at);
        BinaryPrimitives.WriteUInt32LittleEndian(entry[20..], length);
        fill(metadata[(int)at..]);
    }

    [Fact]
    public void TheLayoutOfADiskIsRead()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec()), "Ubuntu", VhdxKind.Wsl, "Ubuntu");
        Assert.Equal(8 * Mb, disk.VirtualBytes);
        Assert.Equal(Mb, disk.BlockSize);
        Assert.Equal(3, disk.BlocksPresent);
        Assert.Equal(8, disk.BlocksTotal);
        Assert.Equal(3 * Mb, disk.AllocatedBytes);
        Assert.False(disk.HasParent);
        Assert.Equal(new FileInfo(disk.Path).Length, disk.HostApparentBytes);
        Assert.True(disk.HostOnDiskBytes > 0);
    }

    [Fact]
    public void TheLinuxFileSystemSaysHowMuchItReallyUses()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(TotalBlocks: 2048, FreeBlocks: 1500, BlockShift: 2)), "Ubuntu");
        Assert.Equal((2048 - 1500) * 4096L, disk.GuestUsedBytes);
        Assert.Equal(2048 * 4096L, disk.GuestTotalBytes);
        Assert.True(disk.HasGuestInfo);
        // What the file holds beyond that, less its own bookkeeping, is what compacting could give back.
        var overhead = 4 * Mb + BatLength + MetadataLength;
        Assert.Equal(Math.Max(0, disk.HostOnDiskBytes - (2048 - 1500) * 4096L - overhead), disk.EstimatedReclaimableBytes);
    }

    [Fact]
    public void ABigFileSystemUsesTheHighHalvesOfItsCounts()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(TotalBlocks: 100, FreeBlocks: 40, BlockShift: 2, Incompat: 0x80, TotalHigh: 2, FreeHigh: 1)), "Big");
        var total = 100L | 2L << 32; var free = 40L | 1L << 32;
        Assert.Equal((total - free) * 4096, disk.GuestUsedBytes);
        Assert.Equal(total * 4096, disk.GuestTotalBytes);
    }

    [Fact]
    public void TheHighHalvesAreIgnoredWithoutTheFeature()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(TotalBlocks: 100, FreeBlocks: 40, Incompat: 0, TotalHigh: 2, FreeHigh: 1)), "Small");
        Assert.Equal(60 * 4096L, disk.GuestUsedBytes);
    }

    [Fact]
    public void ADiskThatIsNotExt4StillShowsItsSizes()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(SuperMagic: null)), "Other");
        Assert.Null(disk.GuestUsedBytes);
        Assert.Equal(0, disk.EstimatedReclaimableBytes);
        Assert.Equal(8 * Mb, disk.VirtualBytes);
        Assert.Equal(3, disk.BlocksPresent);
        Assert.Contains("could not be read", disk.Note);
    }

    [Fact]
    public void ADisksFirstBlockThatWasNeverWrittenHasNothingToRead()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(FirstBlockPresent: false)), "Empty");
        Assert.Null(disk.GuestUsedBytes);
        Assert.Equal(2, disk.BlocksPresent);
    }

    [Fact]
    public void ADifferencingDiskKeepsOnlyChangesSoItsFileSystemIsNotRead()
    {
        var disk = VhdxInspector.Inspect(Disk(new Spec(Parent: true)), "Child");
        Assert.True(disk.HasParent);
        Assert.Null(disk.GuestUsedBytes);
        Assert.Contains("differencing", disk.Note);
        Assert.False(new TidyWindow.Next.Desktop.DiskRow(disk).CanCompact);
    }

    [Fact]
    public void AFileThatIsNotADiskIsListedWithAnExplanation()
    {
        var path = Path.Combine(folder, "fake.vhdx");
        File.WriteAllBytes(path, new byte[100_000]);
        var disk = VhdxInspector.Inspect(path, "fake");
        Assert.Equal(100_000, disk.HostApparentBytes);
        Assert.Equal(0, disk.VirtualBytes);
        Assert.Contains("not a virtual hard disk", disk.Note);
    }

    [Fact]
    public void AGoneFileDoesNotThrow()
    {
        var disk = VhdxInspector.Inspect(Path.Combine(folder, "gone.vhdx"), "gone");
        Assert.NotNull(disk.Note);
        Assert.Equal(0, disk.HostOnDiskBytes);
    }

    [Fact]
    public void ADiskThatAVirtualMachineHoldsIsStillListed()
    {
        var path = Disk(new Spec());
        using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var running = VhdxInspector.Inspect(path, "Ubuntu", VhdxKind.Wsl, "Ubuntu", running: true);
        Assert.True(running.IsRunning);
        Assert.True(running.HostOnDiskBytes > 0);
        Assert.Contains("while it runs", running.Note);
        Assert.Null(running.GuestUsedBytes);
        Assert.Contains("open", VhdxInspector.Inspect(path, "Ubuntu").Note);
    }

    [Fact]
    public void ADiskIsReadEvenWhileAnotherProgramHasItOpenForSharing()
    {
        var path = Disk(new Spec());
        using var holder = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        Assert.NotNull(VhdxInspector.Inspect(path, "shared").GuestUsedBytes);
    }

    // ---- Finding the disks ----

    private static VhdxDiscovery.Distribution Wsl(string name, string basePath, int version = 2, string? file = null) => new(name, basePath, version, file);

    [Fact]
    public void WslTwoDistributionsAreFoundByTheirRegistryKeys()
    {
        var found = VhdxDiscovery.Find([Wsl("Ubuntu", @"\\?\C:\Users\x\AppData\Local\Packages\u\LocalState"), Wsl("Old", @"C:\old", version: 1), Wsl("Custom", @"D:\wsl\custom", file: "disk.vhdx")], null, _ => true, []);
        Assert.Equal(2, found.Count);
        var ubuntu = found.Single(x => x.Name == "Ubuntu");
        Assert.Equal(@"C:\Users\x\AppData\Local\Packages\u\LocalState\ext4.vhdx", ubuntu.Path);
        Assert.Equal(VhdxKind.Wsl, ubuntu.Kind);
        Assert.Equal("Ubuntu", ubuntu.Distro);
        Assert.Equal(@"D:\wsl\custom\disk.vhdx", found.Single(x => x.Name == "Custom").Path);
    }

    [Fact]
    public void DockerDesktopsKnownDisksAreFoundWhenTheyExist()
    {
        var local = @"C:\Users\x\AppData\Local";
        var there = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { local + @"\Docker\wsl\disk\docker_data.vhdx", local + @"\Docker\wsl\data\ext4.vhdx" };
        var found = VhdxDiscovery.Find([], local, there.Contains, []);
        Assert.Equal(2, found.Count);
        Assert.All(found, x => Assert.Equal(VhdxKind.Docker, x.Kind));
        Assert.Contains(found, x => x.Name == "Docker Desktop");
        Assert.Contains(found, x => x.Name == "Docker Desktop (data)");
    }

    [Fact]
    public void ADiskThatIsBothRegisteredAndDockersIsListedOnceAsDockers()
    {
        var local = @"C:\Users\x\AppData\Local";
        var found = VhdxDiscovery.Find([Wsl("docker-desktop-data", local + @"\Docker\wsl\data")], local, _ => true, []);
        var data = Assert.Single(found, x => x.Path.EndsWith(@"wsl\data\ext4.vhdx", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(VhdxKind.Docker, data.Kind);
        Assert.Equal(4, found.Count);
    }

    [Fact]
    public void ADockerDiskThatIsAlsoARegisteredDistributionKeepsTheDistributionToUnregisterItByAndItsDockerName()
    {
        var local = @"C:\Users\x\AppData\Local";
        var found = VhdxDiscovery.Find([Wsl("docker-desktop-data", local + @"\Docker\wsl\data")], local, _ => true, []);
        var data = Assert.Single(found, x => x.Path.EndsWith(@"wsl\data\ext4.vhdx", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((VhdxKind.Docker, "Docker Desktop (data)", "docker-desktop-data"), (data.Kind, data.Name, data.Distro));
        // The one that is not a registered distribution has nothing to unregister.
        Assert.Null(Assert.Single(found, x => x.Path.EndsWith("docker_data.vhdx", StringComparison.OrdinalIgnoreCase)).Distro);
    }

    [Fact]
    public void ARegistrationRemembersTheNameOfItsRegistryKeyAndPlainOnesDoNot()
    {
        var registration = new VhdxDiscovery.Distribution("Ubuntu", @"C:\x", 2, null, "{abc}");
        Assert.Equal("{abc}", registration.RegistryKey);
        Assert.Null(new VhdxDiscovery.Distribution("Ubuntu", @"C:\x", 2, null).RegistryKey);
    }

    [Fact]
    public void ACustomDiskIsListedAndThePathsAreComparedWithoutCase()
    {
        var found = VhdxDiscovery.Find([Wsl("Ubuntu", @"C:\wsl\u")], null, _ => true, [@"D:\vms\mine.vhdx", @"c:\WSL\U\ext4.vhdx", @"D:\VMS\MINE.vhdx"]);
        Assert.Equal(2, found.Count);
        Assert.Equal(VhdxKind.Custom, found.Single(x => x.Path.Contains("mine", StringComparison.OrdinalIgnoreCase)).Kind);
        Assert.Equal(VhdxKind.Wsl, found.Single(x => x.Path.Contains("ext4", StringComparison.OrdinalIgnoreCase)).Kind);
    }

    [Fact]
    public void ADiskThatIsNotThereAnyMoreIsNotListed()
    {
        Assert.Empty(VhdxDiscovery.Find([Wsl("Gone", @"C:\gone")], @"C:\L", _ => false, [@"D:\x.vhdx"]));
    }

    [Fact]
    public async Task LookingForDisksNeverFailsEvenWithoutWsl()
    {
        // On a PC without WSL or Docker this finds nothing; on one with them it finds their disks. Either way it comes back, and quickly.
        var found = await VhdxInspector.DiscoverAsync([], CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.NotNull(found);
        Assert.All(found, x => Assert.EndsWith(".vhdx", x.Path, StringComparison.OrdinalIgnoreCase));
    }
}
