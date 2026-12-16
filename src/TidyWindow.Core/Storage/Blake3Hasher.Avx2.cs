using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TidyWindow.Next.Core;

// Eight chunks at once: one chunk per lane of a 256-bit AVX2 register.
internal sealed partial class Blake3Hasher
{
    /// <summary>Rotating each 32-bit lane right by 16 or by 8 is a shuffle of its bytes, one instruction instead of two shifts and an or.</summary>
    private static readonly Vector256<byte> RotateBy16 = Vector256.Create((byte)2, 3, 0, 1, 6, 7, 4, 5, 10, 11, 8, 9, 14, 15, 12, 13, 2, 3, 0, 1, 6, 7, 4, 5, 10, 11, 8, 9, 14, 15, 12, 13);
    private static readonly Vector256<byte> RotateBy8 = Vector256.Create((byte)1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12, 1, 2, 3, 0, 5, 6, 7, 4, 9, 10, 11, 8, 13, 14, 15, 12);

    /// <summary>
    /// One quarter-round on eight chunks at once. The state words are passed by reference to locals of the caller (this is always inlined), so that the sixteen of them can live in
    /// registers instead of being loaded and stored for every operation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void G(ref Vector256<uint> a, ref Vector256<uint> b, ref Vector256<uint> c, ref Vector256<uint> d, Vector256<uint> mx, Vector256<uint> my, Vector256<byte> by16, Vector256<byte> by8)
    {
        a = Avx2.Add(Avx2.Add(a, b), mx);
        d = Avx2.Shuffle(Avx2.Xor(d, a).AsByte(), by16).AsUInt32();
        c = Avx2.Add(c, d);
        b = Avx2.Xor(b, c);
        b = Avx2.Or(Avx2.ShiftRightLogical(b, 12), Avx2.ShiftLeftLogical(b, 20));
        a = Avx2.Add(Avx2.Add(a, b), my);
        d = Avx2.Shuffle(Avx2.Xor(d, a).AsByte(), by8).AsUInt32();
        c = Avx2.Add(c, d);
        b = Avx2.Xor(b, c);
        b = Avx2.Or(Avx2.ShiftRightLogical(b, 7), Avx2.ShiftLeftLogical(b, 25));
    }

    /// <summary>
    /// Loads 8 words from each of the 8 chunks (the chunks are 256 words apart) and turns the 8×8 square on its side, so that <paramref name="columns"/>[w] holds word w of every chunk,
    /// one chunk per lane.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LoadTransposed(ReadOnlySpan<uint> words, int at, Span<Vector256<uint>> columns)
    {
        var r0 = Vector256.Create(words.Slice(at, 8));
        var r1 = Vector256.Create(words.Slice(256 + at, 8));
        var r2 = Vector256.Create(words.Slice(512 + at, 8));
        var r3 = Vector256.Create(words.Slice(768 + at, 8));
        var r4 = Vector256.Create(words.Slice(1024 + at, 8));
        var r5 = Vector256.Create(words.Slice(1280 + at, 8));
        var r6 = Vector256.Create(words.Slice(1536 + at, 8));
        var r7 = Vector256.Create(words.Slice(1792 + at, 8));

        var t0 = Avx2.UnpackLow(r0, r1); var t1 = Avx2.UnpackHigh(r0, r1);
        var t2 = Avx2.UnpackLow(r2, r3); var t3 = Avx2.UnpackHigh(r2, r3);
        var t4 = Avx2.UnpackLow(r4, r5); var t5 = Avx2.UnpackHigh(r4, r5);
        var t6 = Avx2.UnpackLow(r6, r7); var t7 = Avx2.UnpackHigh(r6, r7);

        var u0 = Avx2.UnpackLow(t0.AsUInt64(), t2.AsUInt64()).AsUInt32(); var u1 = Avx2.UnpackHigh(t0.AsUInt64(), t2.AsUInt64()).AsUInt32();
        var u2 = Avx2.UnpackLow(t1.AsUInt64(), t3.AsUInt64()).AsUInt32(); var u3 = Avx2.UnpackHigh(t1.AsUInt64(), t3.AsUInt64()).AsUInt32();
        var x0 = Avx2.UnpackLow(t4.AsUInt64(), t6.AsUInt64()).AsUInt32(); var x1 = Avx2.UnpackHigh(t4.AsUInt64(), t6.AsUInt64()).AsUInt32();
        var x2 = Avx2.UnpackLow(t5.AsUInt64(), t7.AsUInt64()).AsUInt32(); var x3 = Avx2.UnpackHigh(t5.AsUInt64(), t7.AsUInt64()).AsUInt32();

        columns[0] = Avx2.Permute2x128(u0, x0, 0x20); columns[4] = Avx2.Permute2x128(u0, x0, 0x31);
        columns[1] = Avx2.Permute2x128(u1, x1, 0x20); columns[5] = Avx2.Permute2x128(u1, x1, 0x31);
        columns[2] = Avx2.Permute2x128(u2, x2, 0x20); columns[6] = Avx2.Permute2x128(u2, x2, 0x31);
        columns[3] = Avx2.Permute2x128(u3, x3, 0x20); columns[7] = Avx2.Permute2x128(u3, x3, 0x31);
    }

    /// <summary>Hashes the first eight chunks (8,192 bytes) of <paramref name="input"/> side by side, chunk counters <paramref name="counter"/> to +7. Writes 8 × 8 words, one chaining value per chunk.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Hash8ChunksAvx2(ReadOnlySpan<byte> input, ulong counter, Span<uint> cvOut)
    {
        if (!Avx2.IsSupported) throw new PlatformNotSupportedException();
        if (input.Length < 8 * ChunkLen || cvOut.Length < 64) throw new ArgumentException("Eight whole chunks are needed.");
        Span<Vector256<uint>> m = stackalloc Vector256<uint>[16];
        Span<uint> low = stackalloc uint[8];
        Span<uint> high = stackalloc uint[8];
        for (var lane = 0; lane < 8; lane++)
        {
            var c = counter + (ulong)lane;
            low[lane] = (uint)c;
            high[lane] = (uint)(c >> 32);
        }
        var counterLow = Vector256.Create<uint>(low);
        var counterHigh = Vector256.Create<uint>(high);
        var blockLength = Vector256.Create((uint)BlockLen);
        var iv0 = Vector256.Create(IV[0]); var iv1 = Vector256.Create(IV[1]); var iv2 = Vector256.Create(IV[2]); var iv3 = Vector256.Create(IV[3]);
        var by16 = RotateBy16;
        var by8 = RotateBy8;
        var h0 = iv0; var h1 = iv1; var h2 = iv2; var h3 = iv3;
        var h4 = Vector256.Create(IV[4]); var h5 = Vector256.Create(IV[5]); var h6 = Vector256.Create(IV[6]); var h7 = Vector256.Create(IV[7]);
        var words = MemoryMarshal.Cast<byte, uint>(input);
        var schedule = Schedule.AsSpan();

        for (var b = 0; b < 16; b++)
        {
            LoadTransposed(words, b * 16, m[..8]);
            LoadTransposed(words, b * 16 + 8, m[8..]);
            var v0 = h0; var v1 = h1; var v2 = h2; var v3 = h3; var v4 = h4; var v5 = h5; var v6 = h6; var v7 = h7;
            var v8 = iv0; var v9 = iv1; var v10 = iv2; var v11 = iv3;
            var v12 = counterLow;
            var v13 = counterHigh;
            var v14 = blockLength;
            var v15 = Vector256.Create((b == 0 ? ChunkStart : 0u) | (b == 15 ? ChunkEnd : 0u));
            for (var round = 0; round < 7; round++)
            {
                var s = schedule.Slice(round * 16, 16);
                G(ref v0, ref v4, ref v8, ref v12, m[s[0]], m[s[1]], by16, by8);
                G(ref v1, ref v5, ref v9, ref v13, m[s[2]], m[s[3]], by16, by8);
                G(ref v2, ref v6, ref v10, ref v14, m[s[4]], m[s[5]], by16, by8);
                G(ref v3, ref v7, ref v11, ref v15, m[s[6]], m[s[7]], by16, by8);
                G(ref v0, ref v5, ref v10, ref v15, m[s[8]], m[s[9]], by16, by8);
                G(ref v1, ref v6, ref v11, ref v12, m[s[10]], m[s[11]], by16, by8);
                G(ref v2, ref v7, ref v8, ref v13, m[s[12]], m[s[13]], by16, by8);
                G(ref v3, ref v4, ref v9, ref v14, m[s[14]], m[s[15]], by16, by8);
            }
            h0 = v0 ^ v8; h1 = v1 ^ v9; h2 = v2 ^ v10; h3 = v3 ^ v11; h4 = v4 ^ v12; h5 = v5 ^ v13; h6 = v6 ^ v14; h7 = v7 ^ v15;
        }

        // Lane i of each of the eight vectors is word w of chunk i.
        for (var lane = 0; lane < 8; lane++)
        {
            var at = lane * 8;
            cvOut[at] = h0.GetElement(lane); cvOut[at + 1] = h1.GetElement(lane); cvOut[at + 2] = h2.GetElement(lane); cvOut[at + 3] = h3.GetElement(lane);
            cvOut[at + 4] = h4.GetElement(lane); cvOut[at + 5] = h5.GetElement(lane); cvOut[at + 6] = h6.GetElement(lane); cvOut[at + 7] = h7.GetElement(lane);
        }
    }
}
