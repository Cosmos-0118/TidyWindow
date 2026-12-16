using System.Collections.Concurrent;

namespace TidyWindow.Next.Core;

/// <summary>A file as the folder listing describes it. If any one of these numbers differs from before, the file has been written to since and what was read from it is stale.</summary>
internal readonly record struct DuplicateCacheKey(uint Volume, long FileId, long Length, long Written, long Changed);

/// <summary>What has been read from one file so far: a hash of its first 4 KB, of its middle and end, and of all of it. Each is only good if its flag is set.</summary>
internal readonly struct DuplicateCacheRecord
{
    public const byte HasPrefix = 1, HasMidSuffix = 2, HasFull = 4;

    public readonly Hash256 Prefix, MidSuffix, Full;
    public readonly byte Flags;

    private DuplicateCacheRecord(Hash256 prefix, Hash256 midSuffix, Hash256 full, byte flags) { Prefix = prefix; MidSuffix = midSuffix; Full = full; Flags = flags; }

    public bool Has(byte flag) => (Flags & flag) != 0;

    public DuplicateCacheRecord WithPrefix(Hash256 hash) => new(hash, MidSuffix, Full, (byte)(Flags | HasPrefix));
    public DuplicateCacheRecord WithMidSuffix(Hash256 hash) => new(Prefix, hash, Full, (byte)(Flags | HasMidSuffix));
    public DuplicateCacheRecord WithFull(Hash256 hash) => new(Prefix, MidSuffix, hash, (byte)(Flags | HasFull));
}

/// <summary>
/// Remembers, while the program runs, what earlier searches read from each file, so that the next search of an unchanged folder opens nothing. A file is recognised by its place on its
/// volume plus its size, last-write time and change time; writing to a file moves its change time even when the writer puts the write time back, so an edit cannot hide behind an old
/// stamp. The memory is bounded: two generations of up to <see cref="Capacity"/> files each, and when the newer fills up the older is dropped.
/// </summary>
internal sealed class DuplicateHashCache(int capacity = DuplicateHashCache.Capacity)
{
    public const int Capacity = 100_000;

    private readonly object rotation = new();
    private ConcurrentDictionary<DuplicateCacheKey, DuplicateCacheRecord> current = new(), previous = new();
    private int size;

    public bool TryGet(in DuplicateCacheKey key, out DuplicateCacheRecord record)
    {
        if (Volatile.Read(ref current).TryGetValue(key, out record)) return true;
        return Volatile.Read(ref previous).TryGetValue(key, out record);
    }

    /// <summary>Records one more thing learned about a file (<paramref name="kind"/> is one of the record's flags), keeping what was known.</summary>
    public void Store(in DuplicateCacheKey key, byte kind, Hash256 hash)
    {
        TryGet(key, out var held);
        var target = Volatile.Read(ref current);
        if (Interlocked.Increment(ref size) > capacity)
        {
            lock (rotation)
            {
                if (ReferenceEquals(target, Volatile.Read(ref current)))
                {
                    Volatile.Write(ref previous, target);
                    target = new ConcurrentDictionary<DuplicateCacheKey, DuplicateCacheRecord>();
                    Volatile.Write(ref current, target);
                    Volatile.Write(ref size, 1);
                }
                else target = Volatile.Read(ref current);
            }
        }
        target[key] = kind switch { DuplicateCacheRecord.HasPrefix => held.WithPrefix(hash), DuplicateCacheRecord.HasMidSuffix => held.WithMidSuffix(hash), _ => held.WithFull(hash) };
    }

    public int Count => Volatile.Read(ref current).Count + Volatile.Read(ref previous).Count;

    public void Clear()
    {
        lock (rotation)
        {
            Volatile.Write(ref current, new ConcurrentDictionary<DuplicateCacheKey, DuplicateCacheRecord>());
            Volatile.Write(ref previous, new ConcurrentDictionary<DuplicateCacheKey, DuplicateCacheRecord>());
            Volatile.Write(ref size, 0);
        }
    }
}
