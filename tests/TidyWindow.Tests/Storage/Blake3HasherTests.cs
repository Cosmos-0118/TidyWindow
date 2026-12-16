using System.Diagnostics;
using TidyWindow.Next.Core;
using Xunit;
using Xunit.Abstractions;

namespace TidyWindow.Next.Tests;

/// <summary>
/// The hasher is checked three ways: against the published BLAKE3 values, against a plain recursive reading of the specification (so that the streaming tree logic is held to something
/// other than itself), and AVX2 against 128-bit vectors against one chunk at a time, bit for bit, at every length where a chunk, a block or a batch of chunks ends.
/// </summary>
public sealed class Blake3HasherTests(ITestOutputHelper output)
{
    private static readonly Blake3Mode[] Modes = [Blake3Mode.Auto, Blake3Mode.Avx2, Blake3Mode.Vector128, Blake3Mode.Scalar];

    private static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    private static string Hex(ReadOnlySpan<byte> data, Blake3Mode mode) => Blake3Hasher.HashToHex(data, mode);

    [Theory]
    [InlineData(0, "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262")]
    [InlineData(1, "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213")]
    [InlineData(1024, "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7")]
    [InlineData(2048, "e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a")]
    public void ThePublishedTestValuesComeOutExactlyWhicheverWayItIsHashed(int length, string expected)
    {
        var input = Pattern(length);
        foreach (var mode in Modes)
        {
            if (!Blake3Hasher.IsSupported(mode)) continue;
            Assert.Equal(expected, Hex(input, mode));
        }
        Assert.Equal(expected, Blake3Hasher.HashToHex(input));
    }

    // ---- A plain reading of the specification, to check the streaming tree against ----

    private readonly record struct Node(uint[] ChainingValue, uint[] Block, ulong Counter, uint BlockLength, uint Flags);

    private static uint[] Words(ReadOnlySpan<byte> bytes)
    {
        var words = new uint[16];
        Span<byte> padded = stackalloc byte[64];
        padded.Clear();
        bytes.CopyTo(padded);
        for (var i = 0; i < 16; i++) words[i] = BitConverter.ToUInt32(padded[(i * 4)..]);
        return words;
    }

    private static uint[] ChainingValue(Node node)
    {
        var output = new uint[16];
        Blake3Hasher.CompressScalar(node.ChainingValue, node.Block, node.Counter, node.BlockLength, node.Flags, output);
        return output[..8];
    }

    private static readonly uint[] Iv = [0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A, 0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19];

    /// <summary>The node for a run of bytes: a chunk when it fits in 1,024 bytes, otherwise a parent of the left subtree (the largest power-of-two number of chunks that leaves something over) and the right.</summary>
    private static Node Tree(ReadOnlySpan<byte> input, ulong firstChunk)
    {
        if (input.Length <= 1024)
        {
            var cv = (uint[])Iv.Clone();
            var blocks = Math.Max(1, (input.Length + 63) / 64);
            var output = new uint[16];
            for (var b = 0; b < blocks - 1; b++)
            {
                Blake3Hasher.CompressScalar(cv, Words(input.Slice(b * 64, 64)), firstChunk, 64, b == 0 ? 1u : 0u, output);
                cv = output[..8];
            }
            var last = input.Length - (blocks - 1) * 64;
            return new Node(cv, Words(input.Slice((blocks - 1) * 64, last)), firstChunk, (uint)last, (blocks == 1 ? 1u : 0u) | 2u);
        }
        var chunks = (input.Length + 1023) / 1024;
        var leftChunks = 1;
        while (leftChunks * 2 < chunks) leftChunks *= 2;
        var left = ChainingValue(Tree(input[..(leftChunks * 1024)], firstChunk));
        var right = ChainingValue(Tree(input[(leftChunks * 1024)..], firstChunk + (ulong)leftChunks));
        return new Node((uint[])Iv.Clone(), [.. left, .. right], 0, 64, 4u);
    }

    private static string Reference(ReadOnlySpan<byte> input)
    {
        var root = Tree(input, 0);
        var output = new uint[16];
        Blake3Hasher.CompressScalar(root.ChainingValue, root.Block, 0, root.BlockLength, root.Flags | 8u, output);
        var bytes = new byte[32];
        for (var i = 0; i < 8; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), output[i]);
        return Convert.ToHexStringLower(bytes);
    }

    private static readonly int[] Sizes =
        [0, 1, 2, 63, 64, 65, 127, 128, 1023, 1024, 1025, 2047, 2048, 2049, 4095, 4096, 4097, 8191, 8192, 8193, 16384, 32768, 65536, 131072, 1_048_576];

    [Fact]
    public void TheReferenceTreeAgreesWithThePublishedValues()
    {
        Assert.Equal("af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262", Reference(Pattern(0)));
        Assert.Equal("2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213", Reference(Pattern(1)));
        Assert.Equal("42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7", Reference(Pattern(1024)));
        Assert.Equal("e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a", Reference(Pattern(2048)));
    }

    [Fact]
    public void EveryWayOfHashingGivesTheSameDigestAsTheSpecificationAtEveryBoundary()
    {
        output.WriteLine("Modes available: " + string.Join(", ", Modes.Where(Blake3Hasher.IsSupported)));
        foreach (var size in Sizes.Concat([3, 5, 1000, 3071, 3072, 3073, 5120, 7168, 12345, 31744, 100_001, 102_400, 262_145]))
        {
            var input = Pattern(size);
            var expected = Reference(input);
            foreach (var mode in Modes)
            {
                if (!Blake3Hasher.IsSupported(mode)) continue;
                Assert.True(expected == Hex(input, mode), $"{mode} differs at {size} bytes");
            }
        }
    }

    [Fact]
    public void RandomContentGivesTheSameDigestEveryWay()
    {
        var random = new Random(20260101);
        foreach (var size in new[] { 1, 100, 1024, 4097, 8192 * 3 + 17, 250_000, 1_048_576 + 1 })
        {
            var input = new byte[size];
            random.NextBytes(input);
            var expected = Reference(input);
            foreach (var mode in Modes)
            {
                if (!Blake3Hasher.IsSupported(mode)) continue;
                Assert.True(expected == Hex(input, mode), $"{mode} differs at {size} random bytes");
            }
        }
    }

    [Fact]
    public void FeedingTheInputInAnyPiecesGivesTheSameDigestAsOneCall()
    {
        var random = new Random(7);
        var input = new byte[300_000];
        random.NextBytes(input);
        foreach (var mode in Modes)
        {
            if (!Blake3Hasher.IsSupported(mode)) continue;
            foreach (var length in new[] { 0, 1, 1023, 1024, 1025, 8192, 8193, 77_777, 300_000 })
            {
                var expected = Hex(input.AsSpan(0, length), mode);
                foreach (var piece in new[] { 1, 7, 63, 1000, 13_337 })
                {
                    var hasher = new Blake3Hasher(mode);
                    for (var at = 0; at < length; at += piece) hasher.Update(input.AsSpan(at, Math.Min(piece, length - at)));
                    var digest = new byte[32];
                    hasher.Finalize(digest);
                    Assert.True(expected == Convert.ToHexStringLower(digest), $"{mode}, {length} bytes in pieces of {piece}");
                }

                // Pieces that change size as it goes, crossing chunk and batch edges.
                var mixed = new Blake3Hasher(mode);
                var position = 0;
                var step = 1;
                while (position < length)
                {
                    var take = Math.Min(step, length - position);
                    mixed.Update(input.AsSpan(position, take));
                    position += take;
                    step = step * 3 % 20_011 + random.Next(1, 40);
                }
                var mixedDigest = new byte[32];
                mixed.Finalize(mixedDigest);
                Assert.True(expected == Convert.ToHexStringLower(mixedDigest), $"{mode}, {length} bytes in mixed pieces");
            }
        }
    }

    [Fact]
    public void AReusedHasherStartsCleanAndCanBeFinishedMoreThanOnce()
    {
        var hasher = new Blake3Hasher();
        hasher.Update(Pattern(5000));
        var first = hasher.FinalizeHash256();
        Assert.Equal(first, hasher.FinalizeHash256());

        hasher.Reset();
        hasher.Update(Pattern(1));
        Assert.Equal("2D3ADEDFF11B61F14C886E35AFA036736DCD87A74D27B5C1510225D0F592E213", hasher.FinalizeHash256().ToHexString());
        hasher.Reset();
        Assert.Equal("AF1349B9F5F9A1A6A0404DEA36DCC9499BCB25C9ADC112B7CC9A93CAE41F3262", hasher.FinalizeHash256().ToHexString());

        // More input after a look at the digest carries on from where it was.
        hasher.Reset();
        hasher.Update(Pattern(3000));
        _ = hasher.FinalizeHash256();
        hasher.Update(Pattern(3000));
        var both = new byte[6000];
        Pattern(3000).CopyTo(both, 0); Pattern(3000).CopyTo(both, 3000);
        Assert.Equal(Blake3Hasher.HashToHex(both).ToUpperInvariant(), hasher.FinalizeHash256().ToHexString());
    }

    [Fact]
    public void TheDigestCanBeAsLongAsAskedAndItsStartIsTheUsualOne()
    {
        var input = Pattern(5000);
        var longer = new byte[131];
        Blake3Hasher.HashData(input, longer);
        var usual = new byte[32];
        Blake3Hasher.HashData(input, usual);
        Assert.Equal(usual, longer[..32]);
        var shorter = new byte[10];
        Blake3Hasher.HashData(input, shorter);
        Assert.Equal(usual[..10], shorter);
        Assert.NotEqual(new byte[131], longer);
    }

    [Fact]
    public void TheValueKeyIsTheSameDigestAndWorksAsADictionaryKey()
    {
        var a = Blake3Hasher.HashToHex(Pattern(777));
        var hasher = new Blake3Hasher();
        hasher.Update(Pattern(777));
        var key = hasher.FinalizeHash256();
        Assert.Equal(a.ToUpperInvariant(), key.ToHexString());
        Assert.Equal(key.ToHexString(), key.ToString());

        hasher.Reset();
        hasher.Update(Pattern(777));
        var same = hasher.FinalizeHash256();
        hasher.Reset();
        hasher.Update(Pattern(778));
        var other = hasher.FinalizeHash256();
        Assert.True(key == same);
        Assert.True(key != other);
        Assert.Equal(key.GetHashCode(), same.GetHashCode());
        var map = new Dictionary<Hash256, int> { [key] = 1 };
        Assert.True(map.ContainsKey(same));
        Assert.False(map.ContainsKey(other));

        Span<byte> bytes = stackalloc byte[32];
        key.CopyTo(bytes);
        Assert.Equal(key, new Hash256(bytes));
    }

    [Fact]
    public void ABatchOfChunksIsHashedLikeEightSingleChunks()
    {
        if (!Blake3Hasher.IsSupported(Blake3Mode.Avx2)) return;
        var random = new Random(99);
        var input = new byte[8 * 1024];
        random.NextBytes(input);
        foreach (var counter in new ulong[] { 0, 5, 0xFFFF_FFFC, 0x1_0000_0000UL - 3, 0x1234_5678_9ABCUL })
        {
            var batch = new uint[64];
            Blake3Hasher.Hash8ChunksAvx2(input, counter, batch);
            var four = new uint[32];
            Blake3Hasher.Hash4ChunksVector128(input, counter, four);
            for (var lane = 0; lane < 8; lane++)
            {
                var single = new uint[8];
                Blake3Hasher.HashChunkScalar(input.AsSpan(lane * 1024, 1024), counter + (ulong)lane, single);
                Assert.Equal(single, batch[(lane * 8)..(lane * 8 + 8)]);
                if (lane < 4) Assert.Equal(single, four[(lane * 8)..(lane * 8 + 8)]);
            }
        }
    }

    [Fact]
    public void ChunkBatchThroughputOnThisMachine()
    {
        var data = new byte[8 * 1024];
        new Random(3).NextBytes(data);
        var cvs = new uint[64];
        const int Rounds = 20_000;   // 160 MB through each way
        if (Blake3Hasher.IsSupported(Blake3Mode.Avx2))
        {
            Blake3Hasher.Hash8ChunksAvx2(data, 0, cvs);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Rounds; i++) Blake3Hasher.Hash8ChunksAvx2(data, (ulong)i * 8, cvs);
            output.WriteLine($"chunks only, 8-way AVX2 : {Rounds * 8.0 / 1024 / watch.Elapsed.TotalSeconds,8:N0} MB/s");
        }
        if (Blake3Hasher.IsSupported(Blake3Mode.Vector128))
        {
            Blake3Hasher.Hash4ChunksVector128(data, 0, cvs);
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < Rounds; i++) Blake3Hasher.Hash4ChunksVector128(data, (ulong)i * 4, cvs);
            output.WriteLine($"chunks only, 4-way 128  : {Rounds * 4.0 / 1024 / watch.Elapsed.TotalSeconds,8:N0} MB/s");
        }
    }

    [Fact]
    public void ThroughputOnThisMachine()
    {
        const int Megabytes = 64;
        var data = new byte[Megabytes * 1024 * 1024];
        new Random(1).NextBytes(data);
        double best = 0;
        foreach (var mode in Modes)
        {
            if (!Blake3Hasher.IsSupported(mode)) continue;
            var hasher = new Blake3Hasher(mode);
            hasher.Update(data.AsSpan(0, 1 << 20));
            hasher.Reset();
            var rounds = mode == Blake3Mode.Scalar ? 1 : 4;
            var watch = Stopwatch.StartNew();
            for (var i = 0; i < rounds; i++)
            {
                hasher.Reset();
                hasher.Update(data);
            }
            watch.Stop();
            var rate = Megabytes * rounds / watch.Elapsed.TotalSeconds;
            output.WriteLine($"BLAKE3 {mode,-9}: {rate,8:N0} MB/s  ({Megabytes * rounds} MB in {watch.ElapsedMilliseconds} ms)");
            if (mode == Blake3Mode.Auto) best = rate;
        }
        // Not a benchmark gate, only a check that the fast path is not accidentally slower than a slow disk.
        Assert.True(best > 10, $"Auto mode managed only {best:N0} MB/s");
    }
}
