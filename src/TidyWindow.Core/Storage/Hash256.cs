using System.Buffers.Binary;

namespace TidyWindow.Next.Core;

/// <summary>
/// A 32-byte digest held as four numbers, so a million of them can be dictionary keys with no heap allocation each (a 64-character hex string costs about 160 bytes
/// and a hash to match). The first 8 bytes of a good hash are already uniformly spread, which is why <see cref="GetHashCode"/> reads only those.
/// </summary>
internal readonly struct Hash256 : IEquatable<Hash256>
{
    public readonly ulong A, B, C, D;

    public Hash256(ulong a, ulong b, ulong c, ulong d) { A = a; B = b; C = c; D = d; }

    /// <summary>Reads the first 32 bytes of <paramref name="digest"/>.</summary>
    public Hash256(ReadOnlySpan<byte> digest)
    {
        A = BinaryPrimitives.ReadUInt64LittleEndian(digest);
        B = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..]);
        C = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..]);
        D = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..]);
    }

    public void CopyTo(Span<byte> destination)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(destination, A);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], B);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[16..], C);
        BinaryPrimitives.WriteUInt64LittleEndian(destination[24..], D);
    }

    /// <summary>The 64 hex digits of the digest, upper case (the same spelling the old SHA-256 text had).</summary>
    public string ToHexString()
    {
        Span<byte> bytes = stackalloc byte[32];
        CopyTo(bytes);
        return Convert.ToHexString(bytes);
    }

    public bool Equals(Hash256 other) => A == other.A && B == other.B && C == other.C && D == other.D;
    public override bool Equals(object? obj) => obj is Hash256 other && Equals(other);
    public override int GetHashCode() => (int)A ^ (int)(A >> 32) ^ (int)B;
    public override string ToString() => ToHexString();
    public static bool operator ==(Hash256 left, Hash256 right) => left.Equals(right);
    public static bool operator !=(Hash256 left, Hash256 right) => !left.Equals(right);
}
