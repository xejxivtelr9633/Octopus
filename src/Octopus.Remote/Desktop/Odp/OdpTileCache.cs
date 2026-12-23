using System.Numerics;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Fixed-capacity LRU 64x64 RGBA tile cache shared conceptually between ODP encoder and decoder.
/// Encoder mode hashes tiles with <see cref="XxHash64"/> and verifies full byte equality and dimensions on lookup
/// to guarantee zero hash-collision corruption; decoder mode stores and retrieves tiles directly by slot ID.
/// </summary>
public sealed class OdpTileCache
{
    public const int MinCapacity = 64;
    public const int MaxCapacity = 8192;
    public const int DefaultCapacity = 2048;

    private readonly Slot[] _slots;
    private readonly int[] _buckets;
    private readonly ulong _bucketMask;

    private int _lruHead = -1;
    private int _lruTail = -1;
    private int _nextFreeSlot;
    private long _hits;
    private long _misses;

    public OdpTileCache(int capacity = DefaultCapacity)
    {
        Capacity = Math.Clamp(capacity, MinCapacity, MaxCapacity);
        _slots = new Slot[Capacity];
        var bucketCount = (int)BitOperations.RoundUpToPowerOf2((uint)(Capacity * 2));
        _buckets = new int[bucketCount];
        _bucketMask = (ulong)(bucketCount - 1);
        Clear();
    }

    public int Capacity { get; }
    public long Hits => Volatile.Read(ref _hits);
    public long Misses => Volatile.Read(ref _misses);

    /// <summary>
    /// Looks up a tile by pre-computed <paramref name="hash"/>, content, and dimensions without re-hashing.
    /// </summary>
    internal bool TryLookupWithHash(ReadOnlySpan<byte> tileSpan, int tileW, int tileH, ulong hash, out ushort slotId)
    {
        if (TryFindMatch(tileSpan, tileW, tileH, tileSpan.Length, hash, out var foundIndex))
        {
            MoveToHead(foundIndex);
            Interlocked.Increment(ref _hits);
            slotId = (ushort)foundIndex;
            return true;
        }

        slotId = 0;
        return false;
    }

    /// <summary>
    /// Inserts a known-missing tile using its pre-computed <paramref name="hash"/> (avoids hashing twice on cache misses).
    /// </summary>
    internal ushort InsertWithHash(ReadOnlySpan<byte> tileSpan, int tileW, int tileH, ulong hash)
    {
        Interlocked.Increment(ref _misses);

        int targetIndex;
        if (_nextFreeSlot < Capacity)
        {
            targetIndex = _nextFreeSlot++;
        }
        else
        {
            targetIndex = _lruTail;
            RemoveFromBucket(targetIndex, _slots[targetIndex].Hash);
            RemoveFromLru(targetIndex);
        }

        WriteSlotPixels(ref _slots[targetIndex], tileSpan, tileW, tileH, hash);
        InsertIntoBucket(targetIndex, hash);
        InsertAtHead(targetIndex);
        return (ushort)targetIndex;
    }

    /// <summary>
    /// Looks up a tile by content and dimensions without inserting on miss.
    /// Updates LRU recency and increments <see cref="Hits"/> only when an exact match is found.
    /// </summary>
    public bool TryLookup(ReadOnlySpan<byte> rgbaTile, int tileW, int tileH, out ushort slotId)
    {
        ValidateTileArguments(rgbaTile, tileW, tileH, out var expectedBytes);
        var tileSpan = rgbaTile[..expectedBytes];
        var hash = XxHash64.Compute(tileSpan);
        return TryLookupWithHash(tileSpan, tileW, tileH, hash, out slotId);
    }

    /// <summary>
    /// Encoder mode: returns <c>true</c> on an exact content+dimension cache hit (with <paramref name="slotId"/> set),
    /// or inserts the tile into the next free or LRU-evicted slot and returns <c>false</c>.
    /// </summary>
    public bool TryLookupOrInsert(ReadOnlySpan<byte> rgbaTile, int tileW, int tileH, out ushort slotId)
    {
        ValidateTileArguments(rgbaTile, tileW, tileH, out var expectedBytes);
        var tileSpan = rgbaTile[..expectedBytes];
        var hash = XxHash64.Compute(tileSpan);

        if (TryFindMatch(tileSpan, tileW, tileH, expectedBytes, hash, out var foundIndex))
        {
            MoveToHead(foundIndex);
            Interlocked.Increment(ref _hits);
            slotId = (ushort)foundIndex;
            return true;
        }

        Interlocked.Increment(ref _misses);

        int targetIndex;
        if (_nextFreeSlot < Capacity)
        {
            targetIndex = _nextFreeSlot++;
        }
        else
        {
            targetIndex = _lruTail;
            RemoveFromBucket(targetIndex, _slots[targetIndex].Hash);
            RemoveFromLru(targetIndex);
        }

        WriteSlotPixels(ref _slots[targetIndex], tileSpan, tileW, tileH, hash);
        InsertIntoBucket(targetIndex, hash);
        InsertAtHead(targetIndex);

        slotId = (ushort)targetIndex;
        return false;
    }

    /// <summary>Decoder mode: stores RGBA tile pixels directly into <paramref name="slotId"/>.</summary>
    public void Store(ushort slotId, ReadOnlySpan<byte> rgbaTile, int tileW, int tileH)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slotId, Capacity);

        ValidateTileArguments(rgbaTile, tileW, tileH, out var expectedBytes);
        var tileSpan = rgbaTile[..expectedBytes];
        WriteSlotPixels(ref _slots[slotId], tileSpan, tileW, tileH, hash: 0);
    }

    /// <summary>Decoder mode: retrieves cached RGBA tile pixels and dimensions from <paramref name="slotId"/>.</summary>
    public bool TryGet(ushort slotId, out ReadOnlySpan<byte> rgbaTile, out int tileW, out int tileH)
    {
        if (slotId >= Capacity)
        {
            Interlocked.Increment(ref _misses);
            rgbaTile = default;
            tileW = 0;
            tileH = 0;
            return false;
        }

        ref var slot = ref _slots[slotId];
        if (!slot.Occupied || slot.Pixels is null)
        {
            Interlocked.Increment(ref _misses);
            rgbaTile = default;
            tileW = 0;
            tileH = 0;
            return false;
        }

        Interlocked.Increment(ref _hits);
        rgbaTile = slot.Pixels.AsSpan(0, slot.ByteLength);
        tileW = slot.Width;
        tileH = slot.Height;
        return true;
    }

    public void Clear()
    {
        for (var i = 0; i < _slots.Length; i++)
        {
            _slots[i].Occupied = false;
            _slots[i].ByteLength = 0;
            _slots[i].Width = 0;
            _slots[i].Height = 0;
            _slots[i].Hash = 0;
            _slots[i].LruPrev = -1;
            _slots[i].LruNext = -1;
            _slots[i].HashNext = -1;
        }

        _buckets.AsSpan().Fill(-1);
        _lruHead = -1;
        _lruTail = -1;
        _nextFreeSlot = 0;
        Volatile.Write(ref _hits, 0);
        Volatile.Write(ref _misses, 0);
    }

    private bool TryFindMatch(ReadOnlySpan<byte> tileSpan, int tileW, int tileH, int expectedBytes, ulong hash, out int foundIndex)
    {
        var bucket = (int)(hash & _bucketMask);
        var curr = _buckets[bucket];
        while (curr >= 0)
        {
            ref var slot = ref _slots[curr];
            if (slot.Occupied
                && slot.Hash == hash
                && slot.Width == tileW
                && slot.Height == tileH
                && slot.ByteLength == expectedBytes
                && slot.Pixels is not null
                && tileSpan.SequenceEqual(slot.Pixels.AsSpan(0, expectedBytes)))
            {
                foundIndex = curr;
                return true;
            }

            curr = slot.HashNext;
        }

        foundIndex = -1;
        return false;
    }

    private static void WriteSlotPixels(ref Slot slot, ReadOnlySpan<byte> tileSpan, int tileW, int tileH, ulong hash)
    {
        if (slot.Pixels is null || slot.Pixels.Length < tileSpan.Length)
        {
            slot.Pixels = new byte[tileSpan.Length];
        }

        tileSpan.CopyTo(slot.Pixels);
        slot.ByteLength = tileSpan.Length;
        slot.Width = tileW;
        slot.Height = tileH;
        slot.Hash = hash;
        slot.Occupied = true;
    }

    private static void ValidateTileArguments(ReadOnlySpan<byte> rgbaTile, int tileW, int tileH, out int expectedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tileW, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tileW, OdpProtocol.TileSize);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(tileH, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tileH, OdpProtocol.TileSize);

        expectedBytes = tileW * tileH * 4;
        if (rgbaTile.Length < expectedBytes)
        {
            throw new ArgumentException(
                $"Tile buffer length {rgbaTile.Length} is smaller than required {expectedBytes} bytes ({tileW}x{tileH} RGBA).",
                nameof(rgbaTile));
        }
    }

    private void InsertIntoBucket(int idx, ulong hash)
    {
        var bucket = (int)(hash & _bucketMask);
        _slots[idx].HashNext = _buckets[bucket];
        _buckets[bucket] = idx;
    }

    private void RemoveFromBucket(int idx, ulong hash)
    {
        var bucket = (int)(hash & _bucketMask);
        var prev = -1;
        var curr = _buckets[bucket];
        while (curr >= 0)
        {
            if (curr == idx)
            {
                if (prev >= 0)
                {
                    _slots[prev].HashNext = _slots[curr].HashNext;
                }
                else
                {
                    _buckets[bucket] = _slots[curr].HashNext;
                }

                _slots[curr].HashNext = -1;
                return;
            }

            prev = curr;
            curr = _slots[curr].HashNext;
        }
    }

    private void InsertAtHead(int idx)
    {
        _slots[idx].LruPrev = -1;
        _slots[idx].LruNext = _lruHead;
        if (_lruHead >= 0)
        {
            _slots[_lruHead].LruPrev = idx;
        }
        else
        {
            _lruTail = idx;
        }

        _lruHead = idx;
    }

    private void RemoveFromLru(int idx)
    {
        var prev = _slots[idx].LruPrev;
        var next = _slots[idx].LruNext;

        if (prev >= 0)
        {
            _slots[prev].LruNext = next;
        }
        else
        {
            _lruHead = next;
        }

        if (next >= 0)
        {
            _slots[next].LruPrev = prev;
        }
        else
        {
            _lruTail = prev;
        }

        _slots[idx].LruPrev = -1;
        _slots[idx].LruNext = -1;
    }

    private void MoveToHead(int idx)
    {
        if (_lruHead == idx) return;
        RemoveFromLru(idx);
        InsertAtHead(idx);
    }

    private struct Slot
    {
        public byte[]? Pixels;
        public int ByteLength;
        public int Width;
        public int Height;
        public ulong Hash;
        public bool Occupied;
        public int LruPrev;
        public int LruNext;
        public int HashNext;
    }
}
