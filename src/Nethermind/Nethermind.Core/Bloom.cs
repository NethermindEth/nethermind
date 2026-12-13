// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.Json;

namespace Nethermind.Core;

[JsonConverter(typeof(BloomConverter))]
public partial class Bloom : IEquatable<Bloom>
{
    public static readonly Bloom Empty = new();
    public const int BitLength = 2048;
    public const int ByteLength = BitLength / 8;
    private BloomData _bloomData;

    public Bloom() { }

    public Bloom(Bloom?[] blooms) : this()
    {
        if (blooms is null) return;

        for (int i = 0; i < blooms.Length; i++)
        {
            Accumulate(blooms[i]);
        }
    }

    public Bloom(LogEntry[]? logEntries)
    {
        if (logEntries is null) return;

        Add(logEntries);
    }

    public Bloom(LogEntry[]? logEntries, Bloom blockBloom)
    {
        if (logEntries is null) return;

        Add(logEntries, blockBloom);
    }

    public Bloom(ReadOnlySpan<byte> bytes) => bytes.CopyTo(_bloomData.AsSpan());

    internal static Bloom FromReceipts(ReadOnlySpan<TxReceipt> receipts)
    {
        Bloom blockBloom = new();
        foreach (TxReceipt receipt in receipts)
            blockBloom.Accumulate(receipt.Bloom);
        return blockBloom;
    }

    private static Bloom CreateZeroLength()
    {
        Bloom bloom = new();
        bloom._bloomData.AsSpan().Fill(byte.MaxValue);
        return bloom;
    }

    [JsonIgnore]
    public Span<byte> Bytes => IsZeroLength ? default : _bloomData.AsSpan();
    [JsonIgnore]
    public ReadOnlySpan<byte> ReadOnlyBytes => IsZeroLength ? default : _bloomData.AsReadOnlySpan();
    /// <summary>Whether this is the zero-length <see cref="ZeroLength"/> bloom.</summary>
    [JsonIgnore]
    public bool IsZeroLength => ReferenceEquals(this, ZeroLength);
    private Span<ulong> ULongs => _bloomData.AsULongs();

    [SkipLocalsInit]
    public void Set(ReadOnlySpan<byte> sequence, Bloom? masterBloom = null)
    {
        if (ReferenceEquals(this, Empty))
        {
            ThrowInvalidUpdate();
        }

        if (TrySetNatively(sequence, masterBloom)) return;

        KeccakCache.ComputeTo(sequence, out ValueHash256 keccak);
        ReadOnlySpan<byte> hash = keccak.Bytes;
        (int b1, byte m1) = ByteMask(hash[0], hash[1]);
        (int b2, byte m2) = ByteMask(hash[2], hash[3]);
        (int b3, byte m3) = ByteMask(hash[4], hash[5]);

        SetByteMasks(b1, m1, b2, m2, b3, m3);
        masterBloom?.SetByteMasks(b1, m1, b2, m2, b3, m3);
    }

    public bool Matches(ReadOnlySpan<byte> sequence) => Matches(GetExtract(sequence));

    public override string ToString() => ReadOnlyBytes.ToHexString();

    public static bool operator !=(Bloom? a, Bloom? b) => !(a == b);

    public static bool operator ==(Bloom? a, Bloom? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        return a?.Equals(b) ?? false;
    }

    public bool Equals(Bloom? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;

        // Raw data keeps the getters' EIP-7668 check off this path; ZeroLength's storage could equal a full bloom's.
        return Nethermind.Core.Extensions.Bytes.AreEqual(_bloomData.AsReadOnlySpan(), other._bloomData.AsReadOnlySpan())
               && !IsZeroLength && !other.IsZeroLength;
    }

    public override bool Equals(object? obj)
    {
        if (obj is null) return false;
        if (ReferenceEquals(this, obj)) return true;
        if (obj.GetType() != GetType()) return false;
        return Equals((Bloom)obj);
    }

    public override int GetHashCode() => ReadOnlyBytes.FastHash();

    [SkipLocalsInit]
    public void Add(LogEntry[] logEntries)
    {
        if (logEntries.Length == 0) return;
        if (ReferenceEquals(this, Empty)) ThrowInvalidUpdate();

        if (KeccakHash.MaxBatchWidth != 0)
        {
            Span<byte> bloomBytes = _bloomData.AsSpan();
            Batcher.Init(out Batcher batcher);
            for (int entryIndex = 0; entryIndex < logEntries.Length; entryIndex++)
            {
                LogEntry logEntry = logEntries[entryIndex];
                batcher.AddAddress(logEntry.Address.Bytes, bloomBytes);
                Hash256[] topics = logEntry.Topics;
                for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
                {
                    batcher.AddTopic(topics[topicIndex].Bytes, bloomBytes);
                }
            }

            batcher.Flush(bloomBytes);
            return;
        }

        for (int entryIndex = 0; entryIndex < logEntries.Length; entryIndex++)
        {
            LogEntry logEntry = logEntries[entryIndex];
            ReadOnlySpan<byte> addressBytes = logEntry.Address.Bytes;
            Set(addressBytes);
            Hash256[] topics = logEntry.Topics;
            for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
            {
                Hash256 topic = topics[topicIndex];
                Set(topic.Bytes);
            }
        }
    }

    [SkipLocalsInit]
    public void Add(LogEntry[] logEntries, Bloom blockBloom)
    {
        if (logEntries.Length == 0) return;
        if (ReferenceEquals(this, Empty) || ReferenceEquals(blockBloom, Empty)) ThrowInvalidUpdate();

        if (KeccakHash.MaxBatchWidth != 0)
        {
            Span<byte> bloomBytes = _bloomData.AsSpan();
            Span<byte> masterBytes = blockBloom is null ? default : blockBloom._bloomData.AsSpan();
            Batcher.Init(out Batcher batcher);
            for (int entryIndex = 0; entryIndex < logEntries.Length; entryIndex++)
            {
                LogEntry logEntry = logEntries[entryIndex];
                batcher.AddAddress(logEntry.Address.Bytes, bloomBytes, masterBytes);
                Hash256[] topics = logEntry.Topics;
                for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
                {
                    batcher.AddTopic(topics[topicIndex].Bytes, bloomBytes, masterBytes);
                }
            }

            batcher.Flush(bloomBytes, masterBytes);
            return;
        }

        for (int entryIndex = 0; entryIndex < logEntries.Length; entryIndex++)
        {
            LogEntry logEntry = logEntries[entryIndex];
            ReadOnlySpan<byte> addressBytes = logEntry.Address.Bytes;
            Set(addressBytes, blockBloom);
            Hash256[] topics = logEntry.Topics;
            for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
            {
                Hash256 topic = topics[topicIndex];
                Set(topic.Bytes, blockBloom);
            }
        }
    }

    public void Accumulate(Bloom? bloom)
    {
        if (bloom is null || ReferenceEquals(bloom, Empty))
        {
            return;
        }

        Debug.Assert(!bloom.IsZeroLength || IsZeroLength, "EIP-7668: Bloom.ZeroLength must not be accumulated into a real bloom.");
        _bloomData.AsSpan().Or(bloom._bloomData.AsReadOnlySpan());
    }

    public bool Matches(LogEntry logEntry)
    {
        if (Matches(logEntry.Address))
        {
            Hash256[] topics = logEntry.Topics;
            for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
            {
                if (!Matches(topics[topicIndex]))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Get(int index)
    {
        (int w, ulong m) = WordMask(index);
        return (ULongs[w] & m) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Set(int index)
    {
        (int w, ulong m) = WordMask(index);
        ULongs[w] |= m;
    }

    /// <summary>Sets the bits of <paramref name="sequence"/> where the platform has its own bloom.</summary>
    private partial bool TrySetNatively(ReadOnlySpan<byte> sequence, Bloom? masterBloom);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetByteMasks(int b1, byte m1, int b2, byte m2, int b3, byte m3)
    {
        Span<byte> bytes = _bloomData.AsSpan();
        bytes[b1] |= m1;
        bytes[b2] |= m2;
        bytes[b3] |= m3;
    }

    /// <remarks>
    /// The low 11 bits of the big-endian pair select a bit counted from the end of the bloom; byte-wise access
    /// avoids 64-bit shifts, which 32-bit targets emulate.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int byteIndex, byte mask) ByteMask(byte high, byte low)
    {
        int bit = (high & 7) << 8 | low;
        return (ByteLength - 1 - (bit >> 3), (byte)(1 << (bit & 7)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int wordIndex, ulong mask) WordMask(int bitIndex)
    {
        const int LittleEndianReverseMask = 7; // Reverse lower 3 bits

        int wordIndex = bitIndex >> 6;
        bitIndex &= 63;
        int shift = bitIndex ^ LittleEndianReverseMask;
        ulong mask = 1UL << shift;
        return (wordIndex, mask);
    }

    public bool Matches(Address address) => Matches(address.Bytes);

    public bool Matches(Hash256 topic) => Matches(topic.Bytes);

    public bool Matches(BloomExtract extract) => Get(extract.Index1) && Get(extract.Index2) && Get(extract.Index3);

    public static BloomExtract GetExtract(Address address) => GetExtract(address.Bytes);

    public static BloomExtract GetExtract(Hash256 topic) => GetExtract(topic.Bytes);

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BloomExtract GetExtract(ReadOnlySpan<byte> sequence)
    {
        KeccakCache.ComputeTo(sequence, out ValueHash256 keccak);
        return new BloomExtract(ReadIndexBits(ref Unsafe.As<ValueHash256, byte>(ref keccak)));
    }

    public readonly struct BloomExtract(ulong indexes)
    {
        public int Index1 => 2047 - (int)((indexes >> 48) & 0x07FF);
        public int Index2 => 2047 - (int)((indexes >> 32) & 0x07FF);
        public int Index3 => 2047 - (int)((indexes >> 16) & 0x07FF);

        public bool IsZero() => indexes == 0;
    }

    public BloomStructRef ToStructRef() => new(Bytes);

    public Bloom Clone()
    {
        if (IsZeroLength) return this;

        Bloom clone = new();
        ReadOnlyBytes.CopyTo(clone.Bytes);
        return clone;
    }

    [InlineArray(ByteLength)]
    public struct BloomData
    {
        private byte _element0;
        public ReadOnlySpan<byte> AsReadOnlySpan() => MemoryMarshal.CreateReadOnlySpan(ref _element0, ByteLength);
        public Span<byte> AsSpan() => MemoryMarshal.CreateSpan(ref _element0, ByteLength);
        public Span<ulong> AsULongs() => MemoryMarshal.CreateSpan(ref Unsafe.As<byte, ulong>(ref _element0), ByteLength / sizeof(ulong));
    }

    /// <summary>Batches 20-byte addresses and 32-byte topics through SIMD short-input Keccak-256 without touching <see cref="KeccakCache"/>.</summary>
    [SkipLocalsInit]
    internal ref struct Batcher
    {
        private const int MaxBatchLanes = KeccakHash.ShortBatchLaneStride;

        [InlineArray(KeccakHash.ShortBatchRateLanes * MaxBatchLanes)]
        private struct TransposedLanes
        {
            private ulong _element0;
        }

        [InlineArray(MaxBatchLanes)]
        private struct PrefixOutputs
        {
            private ulong _element0;
        }

        [InlineArray(MaxBatchLanes)]
        private struct TargetOffsets
        {
            private int _element0;
        }

        private TransposedLanes _lanes;
        private PrefixOutputs _prefixes;
        private TargetOffsets _offsets;
        private int _pending;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Init(out Batcher batcher)
        {
            Unsafe.SkipInit(out batcher);
            batcher._pending = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddAddress(scoped ReadOnlySpan<byte> address, scoped Span<byte> bloom, scoped Span<byte> masterBloom = default)
        {
            if (KeccakHash.MaxBatchWidth == 0 || address.Length != Address.Size)
            {
                AddScalar(address, bloom, masterBloom);
                return;
            }

            int pending = _pending;
            StageAddress(address, (uint)pending);
            if (++pending == KeccakHash.MaxBatchWidth)
            {
                FlushFull(bloom, masterBloom);
            }
            else
            {
                _pending = pending;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTopic(scoped ReadOnlySpan<byte> topic, scoped Span<byte> bloom, scoped Span<byte> masterBloom = default)
        {
            if (KeccakHash.MaxBatchWidth == 0 || topic.Length != Hash256.Size)
            {
                AddScalar(topic, bloom, masterBloom);
                return;
            }

            int pending = _pending;
            StageTopic(topic, (uint)pending);
            if (++pending == KeccakHash.MaxBatchWidth)
            {
                FlushFull(bloom, masterBloom);
            }
            else
            {
                _pending = pending;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddAddressAtOffset(scoped ReadOnlySpan<byte> address, int bloomOffset, scoped Span<byte> targetBuffer)
        {
            if (KeccakHash.MaxBatchWidth == 0 || address.Length != Address.Size)
            {
                AddScalar(address, targetBuffer.Slice(bloomOffset, ByteLength), default);
                return;
            }

            int pending = _pending;
            StageAddress(address, (uint)pending);
            Unsafe.Add(ref _offsets[0], (uint)pending) = bloomOffset;
            if (++pending == KeccakHash.MaxBatchWidth)
            {
                FlushFullAtOffsets(targetBuffer);
            }
            else
            {
                _pending = pending;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTopicAtOffset(scoped ReadOnlySpan<byte> topic, int bloomOffset, scoped Span<byte> targetBuffer)
        {
            if (KeccakHash.MaxBatchWidth == 0 || topic.Length != Hash256.Size)
            {
                AddScalar(topic, targetBuffer.Slice(bloomOffset, ByteLength), default);
                return;
            }

            int pending = _pending;
            StageTopic(topic, (uint)pending);
            Unsafe.Add(ref _offsets[0], (uint)pending) = bloomOffset;
            if (++pending == KeccakHash.MaxBatchWidth)
            {
                FlushFullAtOffsets(targetBuffer);
            }
            else
            {
                _pending = pending;
            }
        }

        internal void AddWithForcedWidth(scoped ReadOnlySpan<byte> item, int forcedWidth, scoped Span<byte> bloom, scoped Span<byte> masterBloom = default)
        {
            if (forcedWidth == 0 || (item.Length != Address.Size && item.Length != Hash256.Size))
            {
                AddScalar(item, bloom, masterBloom);
                return;
            }

            int pending = _pending;
            if (item.Length == Address.Size) StageAddress(item, (uint)pending);
            else StageTopic(item, (uint)pending);

            if (++pending == forcedWidth)
            {
                _pending = 0;
                KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], forcedWidth, ref _prefixes[0]);
                ApplyBatch(forcedWidth, bloom, masterBloom);
            }
            else
            {
                _pending = pending;
            }
        }

        internal void FlushWithForcedWidth(int forcedWidth, scoped Span<byte> bloom, scoped Span<byte> masterBloom = default)
        {
            int count = _pending;
            if (count == 0) return;
            _pending = 0;

            KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], forcedWidth, ref _prefixes[0]);
            ApplyBatch(count, bloom, masterBloom);
        }

        public void Flush(scoped Span<byte> bloom, scoped Span<byte> masterBloom = default)
        {
            int count = _pending;
            if (count == 0) return;
            _pending = 0;

            KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], KeccakHash.GetBatchWidth(count), ref _prefixes[0]);
            ApplyBatch(count, bloom, masterBloom);
        }

        public void FlushAtOffsets(scoped Span<byte> targetBuffer)
        {
            int count = _pending;
            if (count == 0) return;
            _pending = 0;

            KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], KeccakHash.GetBatchWidth(count), ref _prefixes[0]);
            for (int i = 0; i < count; i++)
            {
                ApplyDigestToSingleBloom(_prefixes[i], ref MemoryMarshal.GetReference(targetBuffer.Slice(_offsets[i], ByteLength)));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StageAddress(scoped ReadOnlySpan<byte> address, nuint index)
        {
            Debug.Assert(address.Length == Address.Size && index < MaxBatchLanes);
            ref ulong slot = ref Unsafe.Add(ref _lanes[0], index);
            ref byte source = ref MemoryMarshal.GetReference(address);
            slot = Unsafe.ReadUnaligned<ulong>(ref source);
            Unsafe.Add(ref slot, MaxBatchLanes) = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, sizeof(ulong)));
            Unsafe.Add(ref slot, 2 * MaxBatchLanes) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref source, 2 * sizeof(ulong))) | (1UL << 32);
            Unsafe.Add(ref slot, 3 * MaxBatchLanes) = 0;
            Unsafe.Add(ref slot, 4 * MaxBatchLanes) = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void StageTopic(scoped ReadOnlySpan<byte> topic, nuint index)
        {
            Debug.Assert(topic.Length == Hash256.Size && index < MaxBatchLanes);
            ref ulong slot = ref Unsafe.Add(ref _lanes[0], index);
            ref byte source = ref MemoryMarshal.GetReference(topic);
            slot = Unsafe.ReadUnaligned<ulong>(ref source);
            Unsafe.Add(ref slot, MaxBatchLanes) = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, sizeof(ulong)));
            Unsafe.Add(ref slot, 2 * MaxBatchLanes) = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 2 * sizeof(ulong)));
            Unsafe.Add(ref slot, 3 * MaxBatchLanes) = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref source, 3 * sizeof(ulong)));
            Unsafe.Add(ref slot, 4 * MaxBatchLanes) = 1UL;
        }

        private void FlushFull(scoped Span<byte> bloom, scoped Span<byte> masterBloom)
        {
            int width = KeccakHash.MaxBatchWidth;
            _pending = 0;
            KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], width, ref _prefixes[0]);
            ApplyBatch(width, bloom, masterBloom);
        }

        private void FlushFullAtOffsets(scoped Span<byte> targetBuffer)
        {
            int width = KeccakHash.MaxBatchWidth;
            _pending = 0;
            KeccakHash.ComputeShortBatchPrefixes(ref _lanes[0], width, ref _prefixes[0]);
            for (int i = 0; i < width; i++)
            {
                ApplyDigestToSingleBloom(_prefixes[i], ref MemoryMarshal.GetReference(targetBuffer.Slice(_offsets[i], ByteLength)));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ApplyBatch(int count, scoped Span<byte> bloom, scoped Span<byte> masterBloom)
        {
            ref byte bloomBase = ref MemoryMarshal.GetReference(bloom[..ByteLength]);
            if (masterBloom.IsEmpty)
            {
                for (int i = 0; i < count; i++)
                {
                    ApplyDigestToSingleBloom(_prefixes[i], ref bloomBase);
                }
            }
            else
            {
                ref byte masterBase = ref MemoryMarshal.GetReference(masterBloom[..ByteLength]);
                for (int i = 0; i < count; i++)
                {
                    ApplyDigestToBloomPair(_prefixes[i], ref bloomBase, ref masterBase);
                }
            }
        }

        private static void AddScalar(ReadOnlySpan<byte> sequence, Span<byte> bloom, Span<byte> masterBloom)
        {
            KeccakCache.ComputeTo(sequence, out ValueHash256 keccak);
            ulong word = Unsafe.ReadUnaligned<ulong>(ref MemoryMarshal.GetReference(keccak.Bytes));
            ref byte bloomBase = ref MemoryMarshal.GetReference(bloom[..ByteLength]);
            if (masterBloom.IsEmpty)
            {
                ApplyDigestToSingleBloom(word, ref bloomBase);
            }
            else
            {
                ApplyDigestToBloomPair(word, ref bloomBase, ref MemoryMarshal.GetReference(masterBloom[..ByteLength]));
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyDigestToSingleBloom(ulong digestWord, ref byte bloomBase)
        {
            ulong invertedBigEndian = ~BinaryPrimitives.ReverseEndianness(digestWord);
            nuint b1 = (byte)(invertedBigEndian >> 51);
            nuint b2 = (byte)(invertedBigEndian >> 35);
            nuint b3 = (byte)(invertedBigEndian >> 19);
            byte m1 = (byte)(1 << ((int)(digestWord >> 8) & 7));
            byte m2 = (byte)(1 << ((int)(digestWord >> 24) & 7));
            byte m3 = (byte)(1 << ((int)(digestWord >> 40) & 7));

            Unsafe.Add(ref bloomBase, b1) |= m1;
            Unsafe.Add(ref bloomBase, b2) |= m2;
            Unsafe.Add(ref bloomBase, b3) |= m3;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ApplyDigestToBloomPair(ulong digestWord, ref byte bloomBase, ref byte masterBase)
        {
            ulong invertedBigEndian = ~BinaryPrimitives.ReverseEndianness(digestWord);
            nuint b1 = (byte)(invertedBigEndian >> 51);
            nuint b2 = (byte)(invertedBigEndian >> 35);
            nuint b3 = (byte)(invertedBigEndian >> 19);
            byte m1 = (byte)(1 << ((int)(digestWord >> 8) & 7));
            byte m2 = (byte)(1 << ((int)(digestWord >> 24) & 7));
            byte m3 = (byte)(1 << ((int)(digestWord >> 40) & 7));

            Unsafe.Add(ref bloomBase, b1) |= m1;
            Unsafe.Add(ref bloomBase, b2) |= m2;
            Unsafe.Add(ref bloomBase, b3) |= m3;
            Unsafe.Add(ref masterBase, b1) |= m1;
            Unsafe.Add(ref masterBase, b2) |= m2;
            Unsafe.Add(ref masterBase, b3) |= m3;
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowInvalidUpdate()
        => throw new InvalidOperationException("An attempt was made to update Bloom.Empty constant");
}

public ref struct BloomStructRef
{
    public const int BitLength = 2048;
    public const int ByteLength = BitLength / 8;

    public BloomStructRef(ReadOnlySpan<byte> bytes) => Bytes = bytes;

    public ReadOnlySpan<byte> Bytes { get; }

    public readonly bool Matches(ReadOnlySpan<byte> sequence)
        => Matches(Bloom.GetExtract(sequence));

    public readonly override string ToString() => Bytes.ToHexString();

    public static bool operator !=(BloomStructRef a, Bloom b) => !(a == b);
    public static bool operator ==(BloomStructRef a, Bloom b) => a.Equals(b);

    public static bool operator !=(Bloom a, BloomStructRef b) => !(a == b);
    public static bool operator ==(Bloom a, BloomStructRef b) => b.Equals(a);

    public static bool operator !=(BloomStructRef a, BloomStructRef b) => !(a == b);
    public static bool operator ==(BloomStructRef a, BloomStructRef b) => a.Equals(b);


    public readonly bool Equals(Bloom? other)
    {
        if (other is null) return false;
        return Nethermind.Core.Extensions.Bytes.AreEqual(Bytes, other.Bytes);
    }

    public readonly bool Equals(BloomStructRef other) => Nethermind.Core.Extensions.Bytes.AreEqual(Bytes, other.Bytes);

    public readonly override bool Equals(object? obj) => obj is Bloom bloom && Equals(bloom);

    public readonly override int GetHashCode() => Bytes.FastHash();

    public readonly bool Matches(LogEntry logEntry)
    {
        if (Matches(logEntry.Address))
        {
            Hash256[] topics = logEntry.Topics;
            for (int topicIndex = 0; topicIndex < topics.Length; topicIndex++)
            {
                if (!Matches(topics[topicIndex]))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private readonly bool Get(int index)
    {
        int bytePosition = index / 8;
        int shift = index % 8;
        return Bytes[bytePosition].GetBit(shift);
    }

    public readonly bool Matches(Address address) => Matches(address.Bytes);

    public readonly bool Matches(Hash256 topic) => Matches(topic.Bytes);

    public readonly bool Matches(Bloom.BloomExtract extract) => Get(extract.Index1) && Get(extract.Index2) && Get(extract.Index3);

    public static Bloom.BloomExtract GetExtract(Address address) => Bloom.GetExtract(address.Bytes);

    public static Bloom.BloomExtract GetExtract(Hash256 topic) => Bloom.GetExtract(topic.Bytes);
}
