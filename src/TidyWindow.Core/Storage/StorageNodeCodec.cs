using System.Buffers;
using System.Buffers.Binary;
using System.Text;

namespace TidyWindow.Next.Core;

/// <summary>
/// The map's nodes as the helper sends them to the app: a compact binary form in text (base64) instead of JSON, which is several times quicker to write and read and under half the size
/// for the tens of thousands of nodes a drive's map holds. A batch is a count, then for each node its numbers, its name in UTF-8 and a flag byte saying whether it is a file and has a time.
/// </summary>
public static class StorageNodeCodec
{
    // The flag byte also carries a folder's dominant kind (bit 2 says there is one, bits 3 to 6 are its number), so it costs no extra byte on the wire and a batch written
    // before it existed still reads as it did.
    private const byte IsFileFlag = 1, HasTimeFlag = 2, HasCategoryFlag = 4;
    private const int CategoryShift = 3, CategoryMask = 0x0F;
    /// <summary>Per node: two ids, four sizes and counts, and the flags. The name and the time come on top.</summary>
    private const int Fixed = 4 + 4 + 8 + 8 + 4 + 4 + 1;

    /// <summary>Writes the nodes as base64 text.</summary>
    public static string Encode(IReadOnlyList<SpaceNode> nodes)
    {
        var writer = new ArrayBufferWriter<byte>(Math.Max(256, nodes.Count * 48));
        BinaryPrimitives.WriteInt32LittleEndian(writer.GetSpan(4), nodes.Count);
        writer.Advance(4);
        foreach (var node in nodes)
        {
            var span = writer.GetSpan(Fixed + 5 + Encoding.UTF8.GetMaxByteCount(node.Name.Length) + 8);
            BinaryPrimitives.WriteInt32LittleEndian(span, node.Id);
            BinaryPrimitives.WriteInt32LittleEndian(span[4..], node.ParentId);
            BinaryPrimitives.WriteInt64LittleEndian(span[8..], node.AllocatedBytes);
            BinaryPrimitives.WriteInt64LittleEndian(span[16..], node.LogicalBytes);
            BinaryPrimitives.WriteInt32LittleEndian(span[24..], node.FileCount);
            BinaryPrimitives.WriteInt32LittleEndian(span[28..], node.FolderCount);
            span[32] = (byte)((node.IsFile ? IsFileFlag : 0) | (node.Modified is null ? 0 : HasTimeFlag)
                | (node.DominantCategory == FileCategory.Other ? 0 : HasCategoryFlag | (((int)node.DominantCategory & CategoryMask) << CategoryShift)));
            var at = 33;
            var length = Encoding.UTF8.GetByteCount(node.Name);
            at += Write7Bit(span[at..], length);
            at += Encoding.UTF8.GetBytes(node.Name, span[at..]);
            if (node.Modified is { } modified) { BinaryPrimitives.WriteInt64LittleEndian(span[at..], modified.UtcTicks); at += 8; }
            writer.Advance(at);
        }
        return Convert.ToBase64String(writer.WrittenSpan);
    }

    /// <summary>Reads nodes written by <see cref="Encode"/>.</summary>
    /// <exception cref="FormatException">The text is not a batch of nodes.</exception>
    public static List<SpaceNode> Decode(string text)
    {
        var bytes = Convert.FromBase64String(text);
        try
        {
            ReadOnlySpan<byte> data = bytes;
            var count = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (count < 0 || count > data.Length) throw new FormatException("The nodes are damaged.");
            var nodes = new List<SpaceNode>(count);
            var at = 4;
            for (var i = 0; i < count; i++)
            {
                var id = BinaryPrimitives.ReadInt32LittleEndian(data[at..]);
                var parent = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 4)..]);
                var allocated = BinaryPrimitives.ReadInt64LittleEndian(data[(at + 8)..]);
                var logical = BinaryPrimitives.ReadInt64LittleEndian(data[(at + 16)..]);
                var files = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 24)..]);
                var folders = BinaryPrimitives.ReadInt32LittleEndian(data[(at + 28)..]);
                var flags = data[at + 32];
                at += 33;
                var length = Read7Bit(data, ref at);
                var name = Encoding.UTF8.GetString(data.Slice(at, length));
                at += length;
                DateTimeOffset? modified = null;
                if ((flags & HasTimeFlag) != 0) { modified = new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(data[at..]), TimeSpan.Zero); at += 8; }
                var category = (flags & HasCategoryFlag) != 0 ? (FileCategory)((flags >> CategoryShift) & CategoryMask) : FileCategory.Other;
                nodes.Add(new SpaceNode(id, parent, name, allocated, logical, files, folders, (flags & IsFileFlag) != 0, modified, Enum.IsDefined(category) ? category : FileCategory.Other));
            }
            return nodes;
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException) { throw new FormatException("The nodes are damaged.", ex); }
    }

    private static int Write7Bit(Span<byte> destination, int value)
    {
        var at = 0;
        var rest = (uint)value;
        while (rest >= 0x80) { destination[at++] = (byte)(rest | 0x80); rest >>= 7; }
        destination[at++] = (byte)rest;
        return at;
    }

    private static int Read7Bit(ReadOnlySpan<byte> data, ref int at)
    {
        var value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var next = data[at++];
            value |= (next & 0x7F) << shift;
            if ((next & 0x80) == 0) return value < 0 ? throw new FormatException("The nodes are damaged.") : value;
        }
        throw new FormatException("The nodes are damaged.");
    }
}
