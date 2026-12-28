using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace TidyWindow.Next.Core;

/// <summary>
/// Every file Windows Installer keeps count of for one account: which products own it and where it is. A development PC has more than a hundred thousand of these keys, and reading them one after another
/// was three quarters of the time a Repair scan took. They are read here by several threads, each with buffers it reuses, and kept packed (codes as numbers, paths as UTF-8) because the list stays in memory.
/// The registry tells when anything under the list changes (<see cref="Changed"/>), so it is read again only after an install, a repair or an uninstall.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ComponentIndex : IDisposable
{
    private sealed class Block
    {
        public readonly List<UInt128> Components = [], Products = [];
        public readonly List<(int Start, int Length)> Paths = [];
        public byte[] Text = new byte[64 * 1024];
        public int Used;

        public void Add(UInt128 component, UInt128 product, ReadOnlySpan<char> path)
        {
            var room = Encoding.UTF8.GetMaxByteCount(path.Length);
            if (Text.Length - Used < room) Array.Resize(ref Text, Math.Max(Text.Length * 2, Used + room));
            var length = Encoding.UTF8.GetBytes(path, Text.AsSpan(Used));
            Components.Add(component); Products.Add(product); Paths.Add((Used, length));
            Used += length;
        }
    }

    private sealed class Buffers
    {
        public readonly char[] Key = new char[256], Name = new char[64];
        public byte[] Data = new byte[2048];
    }

    private readonly Dictionary<UInt128, List<(Block Block, int At)>> products = [];
    private readonly RegistryKey? watched;
    private readonly ManualResetEvent? signal;

    private ComponentIndex(IEnumerable<Block> blocks, RegistryKey? watched, ManualResetEvent? signal)
    {
        (this.watched, this.signal) = (watched, signal);
        foreach (var block in blocks)
        {
            Array.Resize(ref block.Text, block.Used);
            for (var i = 0; i < block.Products.Count; i++)
            {
                if (!products.TryGetValue(block.Products[i], out var links)) products[block.Products[i]] = links = [];
                links.Add((block, i));
            }
        }
    }

    /// <summary>Whether the list may differ from what was read: something under it changed since just before the read, or it could not be watched.</summary>
    public bool Changed
    {
        get { try { return signal is null || signal.WaitOne(0); } catch (ObjectDisposedException) { return true; } }
    }

    /// <summary>The packed code of every product that owns a component.</summary>
    public IEnumerable<string> Products => products.Keys.Select(Name);

    /// <summary>The key path of each of a product's components, as Windows Installer wrote it (see <see cref="FileOf"/>).</summary>
    public IEnumerable<string> PathsOf(string packed) => LinksOf(packed).Select(x => Encoding.UTF8.GetString(x.Block.Text, x.Block.Paths[x.At].Start, x.Block.Paths[x.At].Length));

    /// <summary>The key names of the components that name a product.</summary>
    public IEnumerable<string> ComponentsOf(string packed) => LinksOf(packed).Select(x => Name(x.Block.Components[x.At]));

    /// <summary>Which products own each of these files. The whole list is walked, so it is asked once for everything there is to ask.</summary>
    public IEnumerable<(string File, string Product)> OwnersOf(IReadOnlyCollection<string> files)
    {
        var wanted = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return wanted.Count == 0 ? [] : products.Keys.Select(Name).SelectMany(product => PathsOf(product).Select(FileOf).OfType<string>().Where(wanted.Contains).Select(file => (file, product)));
    }

    private List<(Block Block, int At)> LinksOf(string packed) => TryCode(packed, out var code) && products.TryGetValue(code, out var links) ? links : [];

    /// <summary>
    /// The file or folder a component's key path names, or null when it names something else (a registry value, an assembly in the global cache). A file other programs share is written with a question mark
    /// where nothing else could have one, "C:\?WINDOWS\system32\msvcp140.dll" or "C?\WINDOWS\...": read literally, every Visual C++ runtime looks as if its files were gone.
    /// </summary>
    internal static string? FileOf(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] is ':' or '?' && path[2] == '\\' ? path[0] + @":\" + (path[3] == '?' ? path[4..] : path[3..]) : null;

    public static ComponentIndex Read(RegistryKey hive, string path)
    {
        // The watch starts before the read, so a change made while it runs is never missed: the list is then simply read again next time.
        var (watched, signal) = Watch(hive, path);
        var blocks = new ConcurrentBag<Block>();
        int count;
        using (var list = Open(hive, path)) count = list?.SubKeyCount ?? 0;
        var next = 0;
        void Work()
        {
            using var key = Open(hive, path);
            if (key is null) return;
            var (block, buffers) = (new Block(), new Buffers());
            for (int from; (from = Interlocked.Add(ref next, Share) - Share) < count;) ReadRange(key.Handle, from, Math.Min(from + Share, count), block, buffers);
            blocks.Add(block);
        }
        // Threads of its own: the checks that wait for this list hold the shared ones, and it would be read by whichever single thread asked first.
        var threads = Enumerable.Range(1, Math.Min(InstallRepair.Workers, count / Share)).Select(_ => new Thread(Work) { IsBackground = true, Name = "Repair scan" }).ToList();
        foreach (var thread in threads) thread.Start();
        Work();
        foreach (var thread in threads) thread.Join();
        return new(blocks, watched, signal);
    }

    private const int Share = 1024;

    private static RegistryKey? Open(RegistryKey hive, string path)
    {
        try { return hive.OpenSubKey(path); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return null; }
    }

    private static void ReadRange(SafeRegistryHandle list, int from, int to, Block block, Buffers buffers)
    {
        for (var index = from; index < to; index++)
        {
            var keyLength = (uint)buffers.Key.Length;
            if (RegEnumKeyExW(list, (uint)index, buffers.Key, ref keyLength, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0) return;
            if (!TryCode(buffers.Key.AsSpan(0, (int)keyLength), out var component) || RegOpenKeyExW(list, buffers.Key, 0, QueryValue, out var key) != 0) continue;
            try
            {
                for (uint value = 0; ;)
                {
                    uint nameLength = (uint)buffers.Name.Length, size = (uint)buffers.Data.Length;
                    var result = RegEnumValueW(key, value, buffers.Name, ref nameLength, IntPtr.Zero, out var type, buffers.Data, ref size);
                    // Too small for the data (a very long path): asked for again with room. A name too long for a product code is not one, and is passed over.
                    if (result == MoreData && size > buffers.Data.Length) { buffers.Data = new byte[size + 2]; continue; }
                    if (result == MoreData) { value++; continue; }
                    if (result != 0) break;
                    value++;
                    if (!TryCode(buffers.Name.AsSpan(0, (int)nameLength), out var product)) continue;
                    var text = type is TextValue or ExpandValue ? MemoryMarshal.Cast<byte, char>(buffers.Data.AsSpan(0, (int)size & ~1)) : default;
                    var end = text.IndexOf('\0');
                    block.Add(component, product, end < 0 ? text : text[..end]);
                }
            }
            finally { _ = RegCloseKey(key); }
        }
    }

    private static (RegistryKey?, ManualResetEvent?) Watch(RegistryKey hive, string path)
    {
        if (Open(hive, path) is not { } key) return (null, null);
        var signal = new ManualResetEvent(false);
        if (RegNotifyChangeKeyValue(key.Handle, true, ChangeName | ChangeValue | ThreadAgnostic, signal.SafeWaitHandle, true) == 0) return (key, signal);
        key.Dispose(); signal.Dispose();
        return (null, null);
    }

    /// <summary>A name of 32 hexadecimal characters as a number; anything else is not a code Windows Installer wrote.</summary>
    private static bool TryCode(ReadOnlySpan<char> text, out UInt128 code)
    {
        code = 0;
        if (text.Length != 32) return false;
        ulong high = 0, low = 0;
        for (var i = 0; i < 32; i++)
        {
            var digit = char.IsAsciiHexDigit(text[i]) ? (text[i] & 0xF) + (text[i] > '9' ? 9 : 0) : -1;
            if (digit < 0) return false;
            if (i < 16) high = high << 4 | (uint)digit; else low = low << 4 | (uint)digit;
        }
        code = new(high, low);
        return true;
    }

    private static string Name(UInt128 code) => code.ToString("X32", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Stops watching. What was read stays usable, for a scan that is still running on it.</summary>
    public void Dispose() { watched?.Dispose(); signal?.Dispose(); }

    private const int MoreData = 234;
    private const uint QueryValue = 1, TextValue = 1, ExpandValue = 2;
    // Thread-agnostic: without it the watch ends (and reports a change) as soon as the pool thread that asked for it does.
    private const uint ChangeName = 1, ChangeValue = 4, ThreadAgnostic = 0x10000000;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegEnumKeyExW(SafeRegistryHandle key, uint index, [Out] char[] name, ref uint nameLength, IntPtr reserved, IntPtr keyClass, IntPtr classLength, IntPtr lastWrite);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegOpenKeyExW(SafeRegistryHandle key, [In] char[] name, uint options, uint access, out IntPtr opened);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RegEnumValueW(IntPtr key, uint index, [Out] char[] name, ref uint nameLength, IntPtr reserved, out uint type, [Out] byte[] data, ref uint size);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegCloseKey(IntPtr key);
    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter, SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);
}
