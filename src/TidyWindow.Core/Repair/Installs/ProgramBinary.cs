using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace TidyWindow.Next.Core;

/// <summary>
/// What a program or library file (.exe, .dll) says about itself: whether it is certainly broken, and which libraries Windows must find before it can start.
/// A power cut or a full disk leaves files that are there, often with their right size, but empty, cut short or filled with zeros. Only the headers and a few bytes of code are read,
/// and what was read is remembered until the file changes. The question is only ever "is this certainly broken": a file that cannot be read right now is reported as fine.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ProgramBinary
{
    /// <param name="Imports">The libraries it is linked to; Windows refuses to start a program without any one of them. Libraries it only loads when it needs them are not listed.</param>
    public sealed record Facts(bool Damaged, IReadOnlyList<string> Imports)
    {
        /// <summary>The kind of processor it is built for, as the file says it.</summary>
        public ushort Machine { get; init; }
        /// <summary>It carries its maker's signature, so a change to it can be told.</summary>
        public bool Signed { get; init; }
        /// <summary>Its signature is not the last thing in it, or runs past its end: something was stuck on after it was signed, the way a virus does it, or its end was cut off. Windows then no longer sees a signature at all.</summary>
        public bool Misplaced { get; init; }
        /// <summary>It was written to after it was put on this PC: installers and updates set the two times together, or the older one to when it was built.</summary>
        public bool Touched { get; init; }
    }

    private static readonly Facts Fine = new(false, []), Broken = new(true, []);
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written, Facts Facts)> Known = new(StringComparer.OrdinalIgnoreCase);

    public static Facts Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            // A link (such as an app execution alias, an empty file by design) is never judged by its bytes.
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) return Fine;
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (Known.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.Facts;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            var facts = Parse(stream) with { Touched = written > file.CreationTimeUtc.AddSeconds(2) };
            // A broken file is always read again: it may be being written right now.
            if (!facts.Damaged) Known[path] = (length, written, facts);
            return facts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return Fine; }
    }

    private static readonly ConcurrentDictionary<string, (long Length, DateTime Written)> Genuine = new(StringComparer.OrdinalIgnoreCase);
    private static volatile bool learned;

    /// <summary>Takes up what an earlier run of the app found to be genuine. A list that is gone or cannot be read only means those files are read again.</summary>
    public static void Recall(string path)
    {
        try
        {
            foreach (var (file, seen) in JsonSerializer.Deserialize<Dictionary<string, long[]>>(File.ReadAllText(path)) ?? [])
                if (seen is [var length, var written]) Genuine.TryAdd(file, (length, new DateTime(written, DateTimeKind.Utc)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
    }

    /// <summary>Keeps the list for the next run, when this one added to it.</summary>
    public static void Remember(string path)
    {
        if (!learned) return;
        learned = false;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Genuine.Where(x => File.Exists(x.Key)).ToDictionary(x => x.Key, x => new[] { x.Value.Length, x.Value.Written.Ticks })));
            File.Move(temporary, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// Whether the file was changed after it was installed and its maker's signature no longer fits its contents. The whole file has to be read for that, so only files that were written to
    /// after they were put on the PC are, which is next to none; one that turned out to be genuine is not read again until it changes.
    /// </summary>
    public static bool Altered(string path)
    {
        if (Read(path) is not { Damaged: false, Touched: true, Signed: true } facts) return false;
        if (facts.Misplaced) return true;
        try
        {
            var file = new FileInfo(path);
            var now = (file.Length, file.LastWriteTimeUtc);
            if (Genuine.TryGetValue(path, out var known) && known == now) return false;
            if (InstallerTrust.ContentsChanged(path)) return true;
            Genuine[path] = now;
            learned = true;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static Facts Parse(Stream stream)
    {
        var length = stream.Length;
        var head = At(stream, 0, 64);
        // The smallest program Windows runs is bigger than this; "MZ" starts every one.
        if (head.Length < 64 || head[0] != 'M' || head[1] != 'Z') return Broken;
        long header = Number(head, 0x3C);
        // An old DOS program has nothing more to read.
        if (header < 64) return Fine;
        if (header + 24 > length) return Broken;
        var coff = At(stream, header, 24);
        // Another signature is a 16-bit program; zeros are a header that was never written.
        if (coff[0] != 'P' || coff[1] != 'E') return Blank(coff) ? Broken : Fine;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(6)), optional = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(20));
        var rest = At(stream, header + 24, optional + count * 40);
        if (rest.Length < optional + count * 40) return Broken;

        var sections = new List<(uint Address, uint Size, uint Start, bool Code)>(count);
        for (var at = optional; at < rest.Length; at += 40)
        {
            uint size = Number(rest, at + 16), start = Number(rest, at + 20);
            if (size == 0) continue;
            // Every section is in the file: one that ends past the end of it was cut off.
            if ((long)start + size > length) return Broken;
            sections.Add((Number(rest, at + 12), size, start, (Number(rest, at + 36) & CodeSection) != 0));
        }
        // Where in the file an address of the loaded program is, or -1 when it is not in it.
        long Find(uint address, bool code = false)
        {
            foreach (var x in sections) if (address >= x.Address && address - x.Address < x.Size) return code && !x.Code ? -1 : (long)x.Start + (address - x.Address);
            return -1;
        }

        // The code a program starts with is never blank: zeros there are parts of the file that were promised and never written.
        if (optional >= 20 && Number(rest, 16) is > 0 and var entry && Find(entry, code: true) is >= 0 and var first && At(stream, first, 32) is { Length: 32 } code && Blank(code)) return Broken;

        var tables = optional >= 2 && BinaryPrimitives.ReadUInt16LittleEndian(rest) == Wide ? 112 : 96;
        var imports = new List<string>();
        if (optional >= tables + 16 && Number(rest, tables + 8) is > 0 and var table && Find(table) is >= 0 and var from)
            for (var at = from; imports.Count < 512; at += 20)
            {
                var descriptor = At(stream, at, 20);
                if (descriptor.Length < 20 || Number(descriptor, 12) is not (> 0 and var name) || Find(name) is not (>= 0 and var written)) break;
                var text = At(stream, written, 260);
                var end = Array.IndexOf(text, (byte)0);
                if (end <= 0) continue;
                var library = Encoding.ASCII.GetString(text, 0, end);
                if (library.IndexOfAny(Path.GetInvalidFileNameChars()) < 0) imports.Add(library);
            }
        // An entry of the header's own list says where the signature is; Windows keeps it after everything else in the file.
        var (place, amount) = optional >= tables + 40 ? (Number(rest, tables + 32), Number(rest, tables + 36)) : (0u, 0u);
        var signed = place > 0 && amount > 0;
        return new(false, imports) { Machine = BinaryPrimitives.ReadUInt16LittleEndian(coff.AsSpan(4)), Signed = signed, Misplaced = signed && Math.Abs(length - ((long)place + amount)) > 8 };
    }

    private const uint CodeSection = 0x20;
    private const ushort Wide = 0x20B;

    private static bool Blank(byte[] bytes) => !bytes.AsSpan().ContainsAnyExcept((byte)0);
    private static uint Number(byte[] bytes, int at) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at));

    private static byte[] At(Stream stream, long from, int count)
    {
        stream.Position = from;
        var bytes = new byte[count];
        var read = stream.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
        return read == count ? bytes : bytes[..read];
    }
}
