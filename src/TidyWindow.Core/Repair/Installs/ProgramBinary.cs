using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text;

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
    public sealed record Facts(bool Damaged, IReadOnlyList<string> Imports);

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
            var facts = Parse(stream);
            // A broken file is always read again: it may be being written right now.
            if (!facts.Damaged) Known[path] = (length, written, facts);
            return facts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return Fine; }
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
        return new(false, imports);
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
