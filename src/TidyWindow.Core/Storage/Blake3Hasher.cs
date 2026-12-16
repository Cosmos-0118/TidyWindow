using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace TidyWindow.Next.Core;

/// <summary>Which way a <see cref="Blake3Hasher"/> compresses whole chunks. Every way gives the same digest; they differ only in how many chunks they do at once.</summary>
internal enum Blake3Mode { Auto, Avx2, Vector128, Scalar }

/// <summary>
/// BLAKE3 (256-bit by default), written in managed code with no packages. A chunk is 1,024 bytes and chunks do not depend on one another until the tree is folded, so with AVX2 eight
/// chunks are hashed side by side (one chunk per 32-bit lane of a 256-bit register), with 128-bit vectors four, and otherwise one. The tree, flags and output follow the BLAKE3 paper exactly.
/// One instance is reused for many files (<see cref="Reset"/>) and allocates nothing after it is made.
/// </summary>
internal sealed partial class Blake3Hasher
{
    private const int ChunkLen = 1024, BlockLen = 64, MaxStack = 64;
    private const uint ChunkStart = 1, ChunkEnd = 2, Parent = 4, Root = 8;

    private static ReadOnlySpan<uint> IV => [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];

    /// <summary>The order the 16 message words are read in, for each of the 7 rounds (the permutation applied once per round, worked out ahead).</summary>
    private static readonly byte[] Schedule = BuildSchedule();

    private static byte[] BuildSchedule()
    {
        byte[] permutation = [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];
        var table = new byte[7 * 16];
        for (var i = 0; i < 16; i++) table[i] = (byte)i;
        for (var round = 1; round < 7; round++)
            for (var i = 0; i < 16; i++) table[round * 16 + i] = table[(round - 1) * 16 + permutation[i]];
        return table;
    }

    private readonly bool useAvx2, useVector128;
    private readonly uint[] stack = new uint[MaxStack * 8];
    private readonly uint[] chunkCvs = new uint[8 * 8];
    private readonly byte[] chunkBuffer = new byte[ChunkLen];
    private int stackLength, bufferLength;
    private ulong chunkCounter;

    public Blake3Hasher(Blake3Mode mode = Blake3Mode.Auto)
    {
        if (!IsSupported(mode)) throw new PlatformNotSupportedException($"BLAKE3 mode {mode} is not available on this machine.");
        Mode = mode == Blake3Mode.Auto ? (IsSupported(Blake3Mode.Avx2) ? Blake3Mode.Avx2 : IsSupported(Blake3Mode.Vector128) ? Blake3Mode.Vector128 : Blake3Mode.Scalar) : mode;
        useAvx2 = Mode == Blake3Mode.Avx2;
        useVector128 = Mode is Blake3Mode.Avx2 or Blake3Mode.Vector128;
    }

    /// <summary>The way this instance really hashes (never <see cref="Blake3Mode.Auto"/>).</summary>
    public Blake3Mode Mode { get; }

    public static bool IsSupported(Blake3Mode mode) => mode switch
    {
        Blake3Mode.Avx2 => BitConverter.IsLittleEndian && Avx2.IsSupported,
        Blake3Mode.Vector128 => BitConverter.IsLittleEndian && Vector128.IsHardwareAccelerated,
        _ => true,
    };

    public void Reset()
    {
        stackLength = 0;
        bufferLength = 0;
        chunkCounter = 0;
    }

    public void Update(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            // A full chunk is only folded into the tree once more input shows it is not the last one: the last chunk carries the ROOT flag.
            if (bufferLength == ChunkLen)
            {
                HashChunkScalar(chunkBuffer, chunkCounter, chunkCvs);
                PushChunkCv(chunkCvs);
                bufferLength = 0;
            }

            if (bufferLength == 0 && data.Length > ChunkLen)
            {
                var available = (data.Length - 1) / ChunkLen;
                int took;
                if (useAvx2 && available >= 8) { Hash8ChunksAvx2(data, chunkCounter, chunkCvs); PushChunkCvs(8); took = 8; }
                else if (useVector128 && available >= 4) { Hash4ChunksVector128(data, chunkCounter, chunkCvs); PushChunkCvs(4); took = 4; }
                else { HashChunkScalar(data, chunkCounter, chunkCvs); PushChunkCv(chunkCvs); took = 1; }
                data = data[(took * ChunkLen)..];
                continue;
            }

            var count = Math.Min(ChunkLen - bufferLength, data.Length);
            data[..count].CopyTo(chunkBuffer.AsSpan(bufferLength));
            bufferLength += count;
            data = data[count..];
        }
    }

    private void PushChunkCvs(int count)
    {
        for (var i = 0; i < count; i++) PushChunkCv(chunkCvs.AsSpan(i * 8, 8));
    }

    /// <summary>Adds a finished chunk to the tree, folding every pair of equal-sized subtrees it completes.</summary>
    private void PushChunkCv(ReadOnlySpan<uint> chunkCv)
    {
        Span<uint> cv = stackalloc uint[8];
        Span<uint> block = stackalloc uint[16];
        Span<uint> output = stackalloc uint[16];
        chunkCv[..8].CopyTo(cv);
        var total = ++chunkCounter;
        while ((total & 1) == 0)
        {
            stackLength--;
            stack.AsSpan(stackLength * 8, 8).CopyTo(block);
            cv.CopyTo(block[8..]);
            CompressScalar(IV, block, 0, BlockLen, Parent, output);
            output[..8].CopyTo(cv);
            total >>= 1;
        }
        cv.CopyTo(stack.AsSpan(stackLength * 8, 8));
        stackLength++;
    }

    /// <summary>Writes the digest of everything given so far (any length; the first 32 bytes are the usual BLAKE3-256). The hasher can go on being updated afterwards.</summary>
    public void Finalize(Span<byte> output)
    {
        Span<uint> cv = stackalloc uint[8];
        Span<uint> block = stackalloc uint[16];
        Span<uint> scratch = stackalloc uint[16];

        // The last (or only) chunk: every block but its last is chained, and the last block is held back as the node's input.
        IV[..8].CopyTo(cv);
        var length = bufferLength;
        var blocks = Math.Max(1, (length + BlockLen - 1) / BlockLen);
        for (var b = 0; b < blocks - 1; b++)
        {
            LoadBlock(chunkBuffer.AsSpan(b * BlockLen, BlockLen), block);
            CompressScalar(cv, block, chunkCounter, BlockLen, b == 0 ? ChunkStart : 0, scratch);
            scratch[..8].CopyTo(cv);
        }
        var last = length - (blocks - 1) * BlockLen;
        LoadBlock(chunkBuffer.AsSpan((blocks - 1) * BlockLen, last), block);
        var nodeLength = (uint)last;
        var nodeFlags = (blocks == 1 ? ChunkStart : 0) | ChunkEnd;
        var nodeCounter = chunkCounter;

        if (stackLength > 0)
        {
            // Fold what is on the stack into the last chunk, smallest subtree first. The very last fold is the root.
            Span<uint> child = stackalloc uint[8];
            CompressScalar(cv, block, nodeCounter, nodeLength, nodeFlags, scratch);
            scratch[..8].CopyTo(child);
            for (var s = stackLength - 1; s >= 0; s--)
            {
                stack.AsSpan(s * 8, 8).CopyTo(block);
                child.CopyTo(block[8..]);
                IV[..8].CopyTo(cv);
                nodeLength = BlockLen;
                nodeFlags = Parent;
                nodeCounter = 0;
                if (s == 0) break;
                CompressScalar(cv, block, 0, BlockLen, Parent, scratch);
                scratch[..8].CopyTo(child);
            }
        }

        // Output: one 64-byte block per counter value, each from its own compression of the root node.
        Span<byte> word = stackalloc byte[4];
        for (ulong outputBlock = 0, written = 0; written < (ulong)output.Length; outputBlock++)
        {
            CompressScalar(cv, block, outputBlock, nodeLength, nodeFlags | Root, scratch);
            for (var i = 0; i < 16 && written < (ulong)output.Length; i++)
            {
                var take = (int)Math.Min(4UL, (ulong)output.Length - written);
                BinaryPrimitives.WriteUInt32LittleEndian(word, scratch[i]);
                word[..take].CopyTo(output[(int)written..]);
                written += (ulong)take;
            }
        }
    }

    /// <summary>The 32-byte digest as a value key.</summary>
    public Hash256 FinalizeHash256()
    {
        Span<byte> digest = stackalloc byte[32];
        Finalize(digest);
        return new Hash256(digest);
    }

    /// <summary>BLAKE3-256 of <paramref name="data"/> in one call (writes the first <paramref name="output"/>.Length bytes of the digest).</summary>
    public static void HashData(ReadOnlySpan<byte> data, Span<byte> output, Blake3Mode mode = Blake3Mode.Auto)
    {
        var hasher = new Blake3Hasher(mode);
        hasher.Update(data);
        hasher.Finalize(output);
    }

    /// <summary>The lower-case hex of BLAKE3-256, the way the reference tool prints it.</summary>
    public static string HashToHex(ReadOnlySpan<byte> data, Blake3Mode mode = Blake3Mode.Auto)
    {
        Span<byte> digest = stackalloc byte[32];
        HashData(data, digest, mode);
        return Convert.ToHexStringLower(digest);
    }

    // ---- The compression function and whole chunks, one at a time ----

    private static void LoadBlock(ReadOnlySpan<byte> bytes, Span<uint> words)
    {
        words.Clear();
        var whole = bytes.Length / 4;
        for (var i = 0; i < whole; i++) words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes[(i * 4)..]);
        var rest = bytes.Length - whole * 4;
        if (rest > 0)
        {
            Span<byte> tail = stackalloc byte[4];
            bytes[(whole * 4)..].CopyTo(tail);
            words[whole] = BinaryPrimitives.ReadUInt32LittleEndian(tail);
        }
    }

    /// <summary>One quarter-round. The state words are passed by reference to locals of the caller (this is always inlined) so that they stay in registers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void G(ref uint a, ref uint b, ref uint c, ref uint d, uint mx, uint my)
    {
        a = a + b + mx;
        d = BitOperations.RotateRight(d ^ a, 16);
        c += d;
        b = BitOperations.RotateRight(b ^ c, 12);
        a = a + b + my;
        d = BitOperations.RotateRight(d ^ a, 8);
        c += d;
        b = BitOperations.RotateRight(b ^ c, 7);
    }

    /// <summary>
    /// The BLAKE3 compression function, one block. <paramref name="output"/> gets all 16 words: the first 8 are the new chaining value, and for the root all 16 are output bytes.
    /// </summary>
    internal static void CompressScalar(ReadOnlySpan<uint> chainingValue, ReadOnlySpan<uint> block, ulong counter, uint blockLength, uint flags, Span<uint> output)
    {
        if (block.Length < 16 || chainingValue.Length < 8 || output.Length < 16) throw new ArgumentException("A block is 16 words, a chaining value 8.");
        uint v0 = chainingValue[0], v1 = chainingValue[1], v2 = chainingValue[2], v3 = chainingValue[3], v4 = chainingValue[4], v5 = chainingValue[5], v6 = chainingValue[6], v7 = chainingValue[7];
        uint v8 = IV[0], v9 = IV[1], v10 = IV[2], v11 = IV[3];
        var v12 = (uint)counter;
        var v13 = (uint)(counter >> 32);
        var v14 = blockLength;
        var v15 = flags;
        var schedule = Schedule.AsSpan();
        for (var round = 0; round < 7; round++)
        {
            var s = schedule.Slice(round * 16, 16);
            G(ref v0, ref v4, ref v8, ref v12, block[s[0]], block[s[1]]);
            G(ref v1, ref v5, ref v9, ref v13, block[s[2]], block[s[3]]);
            G(ref v2, ref v6, ref v10, ref v14, block[s[4]], block[s[5]]);
            G(ref v3, ref v7, ref v11, ref v15, block[s[6]], block[s[7]]);
            G(ref v0, ref v5, ref v10, ref v15, block[s[8]], block[s[9]]);
            G(ref v1, ref v6, ref v11, ref v12, block[s[10]], block[s[11]]);
            G(ref v2, ref v7, ref v8, ref v13, block[s[12]], block[s[13]]);
            G(ref v3, ref v4, ref v9, ref v14, block[s[14]], block[s[15]]);
        }
        output[0] = v0 ^ v8; output[1] = v1 ^ v9; output[2] = v2 ^ v10; output[3] = v3 ^ v11;
        output[4] = v4 ^ v12; output[5] = v5 ^ v13; output[6] = v6 ^ v14; output[7] = v7 ^ v15;
        output[8] = v8 ^ chainingValue[0]; output[9] = v9 ^ chainingValue[1]; output[10] = v10 ^ chainingValue[2]; output[11] = v11 ^ chainingValue[3];
        output[12] = v12 ^ chainingValue[4]; output[13] = v13 ^ chainingValue[5]; output[14] = v14 ^ chainingValue[6]; output[15] = v15 ^ chainingValue[7];
    }

    /// <summary>The chaining value of one whole 1,024-byte chunk, from its first 1,024 bytes of <paramref name="input"/>.</summary>
    internal static void HashChunkScalar(ReadOnlySpan<byte> input, ulong counter, Span<uint> cvOut)
    {
        Span<uint> cv = stackalloc uint[8];
        Span<uint> block = stackalloc uint[16];
        Span<uint> output = stackalloc uint[16];
        IV[..8].CopyTo(cv);
        for (var b = 0; b < 16; b++)
        {
            for (var i = 0; i < 16; i++) block[i] = BinaryPrimitives.ReadUInt32LittleEndian(input[(b * BlockLen + i * 4)..]);
            CompressScalar(cv, block, counter, BlockLen, (b == 0 ? ChunkStart : 0) | (b == 15 ? ChunkEnd : 0), output);
            output[..8].CopyTo(cv);
        }
        cv.CopyTo(cvOut);
    }

    // ---- Four chunks at once: one chunk per lane of a 128-bit vector ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<uint> Ror(Vector128<uint> x, int n) => Vector128.ShiftRightLogical(x, n) | Vector128.ShiftLeft(x, 32 - n);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void G(ref Vector128<uint> a, ref Vector128<uint> b, ref Vector128<uint> c, ref Vector128<uint> d, Vector128<uint> mx, Vector128<uint> my)
    {
        a = a + b + mx;
        d = Ror(d ^ a, 16);
        c += d;
        b = Ror(b ^ c, 12);
        a = a + b + my;
        d = Ror(d ^ a, 8);
        c += d;
        b = Ror(b ^ c, 7);
    }

    /// <summary>Hashes the first four chunks (4,096 bytes) of <paramref name="input"/> side by side, chunk counters <paramref name="counter"/> to +3. Writes 4 × 8 words, one chaining value per chunk.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static void Hash4ChunksVector128(ReadOnlySpan<byte> input, ulong counter, Span<uint> cvOut)
    {
        if (input.Length < 4 * ChunkLen || cvOut.Length < 32) throw new ArgumentException("Four whole chunks are needed.");
        Span<Vector128<uint>> m = stackalloc Vector128<uint>[16];
        Span<uint> low = stackalloc uint[4];
        Span<uint> high = stackalloc uint[4];
        for (var lane = 0; lane < 4; lane++)
        {
            var c = counter + (ulong)lane;
            low[lane] = (uint)c;
            high[lane] = (uint)(c >> 32);
        }
        var counterLow = Vector128.Create<uint>(low);
        var counterHigh = Vector128.Create<uint>(high);
        var blockLength = Vector128.Create((uint)BlockLen);
        var iv0 = Vector128.Create(IV[0]); var iv1 = Vector128.Create(IV[1]); var iv2 = Vector128.Create(IV[2]); var iv3 = Vector128.Create(IV[3]);
        var h0 = iv0; var h1 = iv1; var h2 = iv2; var h3 = iv3;
        var h4 = Vector128.Create(IV[4]); var h5 = Vector128.Create(IV[5]); var h6 = Vector128.Create(IV[6]); var h7 = Vector128.Create(IV[7]);
        var words = MemoryMarshal.Cast<byte, uint>(input);
        var schedule = Schedule.AsSpan();

        for (var b = 0; b < 16; b++)
        {
            var at = b * 16;
            for (var w = 0; w < 16; w++) m[w] = Vector128.Create(words[at + w], words[256 + at + w], words[512 + at + w], words[768 + at + w]);
            var v0 = h0; var v1 = h1; var v2 = h2; var v3 = h3; var v4 = h4; var v5 = h5; var v6 = h6; var v7 = h7;
            var v8 = iv0; var v9 = iv1; var v10 = iv2; var v11 = iv3;
            var v12 = counterLow;
            var v13 = counterHigh;
            var v14 = blockLength;
            var v15 = Vector128.Create((b == 0 ? ChunkStart : 0u) | (b == 15 ? ChunkEnd : 0u));
            for (var round = 0; round < 7; round++)
            {
                var s = schedule.Slice(round * 16, 16);
                G(ref v0, ref v4, ref v8, ref v12, m[s[0]], m[s[1]]);
                G(ref v1, ref v5, ref v9, ref v13, m[s[2]], m[s[3]]);
                G(ref v2, ref v6, ref v10, ref v14, m[s[4]], m[s[5]]);
                G(ref v3, ref v7, ref v11, ref v15, m[s[6]], m[s[7]]);
                G(ref v0, ref v5, ref v10, ref v15, m[s[8]], m[s[9]]);
                G(ref v1, ref v6, ref v11, ref v12, m[s[10]], m[s[11]]);
                G(ref v2, ref v7, ref v8, ref v13, m[s[12]], m[s[13]]);
                G(ref v3, ref v4, ref v9, ref v14, m[s[14]], m[s[15]]);
            }
            h0 = v0 ^ v8; h1 = v1 ^ v9; h2 = v2 ^ v10; h3 = v3 ^ v11; h4 = v4 ^ v12; h5 = v5 ^ v13; h6 = v6 ^ v14; h7 = v7 ^ v15;
        }

        for (var lane = 0; lane < 4; lane++)
        {
            var at = lane * 8;
            cvOut[at] = h0.GetElement(lane); cvOut[at + 1] = h1.GetElement(lane); cvOut[at + 2] = h2.GetElement(lane); cvOut[at + 3] = h3.GetElement(lane);
            cvOut[at + 4] = h4.GetElement(lane); cvOut[at + 5] = h5.GetElement(lane); cvOut[at + 6] = h6.GetElement(lane); cvOut[at + 7] = h7.GetElement(lane);
        }
    }
}
