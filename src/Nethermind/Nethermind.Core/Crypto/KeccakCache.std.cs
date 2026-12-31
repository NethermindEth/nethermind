// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.Core.Extensions;

namespace Nethermind.Core.Crypto;

// The native cache holds 512k entries (64 MiB) by default, 32k (4 MiB) in compact hosts,
// or 64k to 64M when configured (8 MiB to 8 GiB). Every bucket is 128 bytes, so sizing the cache
// also reserves and eagerly clears that native memory at startup.
// Everything is aligned both to cache lines and to its own boundaries, so there are no misaligned
// or torn reads. Reads are lock-free through a seqlock: read the sequence, speculatively read the
// entry, then verify the sequence has not moved. A write takes a single CAS to lock plus a
// Volatile.Write to unlock.
// A failed CAS just moves on rather than waiting: a skipped cache write costs one keccak, nothing
// more. Everything sizing or indexing this cache lives here rather than in the shared partial,
// which compiles into the zkEVM guest image too.
public static unsafe partial class KeccakCache
{
    /// <summary>
    /// The number of entries in the host's cache.
    /// </summary>
    internal static nuint Count => BucketMask + 1;

    internal const string CompactCacheSwitch = "Nethermind.Core.KeccakCache.Compact";

    /// <summary>Provides the one-time host cache sizing handoff.</summary>
    public static class Configuration
    {
        /// <summary>The minimum supported bucket index width.</summary>
        public const int MinBucketBits = 16;

        /// <summary>The maximum supported bucket index width.</summary>
        public const int MaxBucketBits = 26;

        private static int _bucketBits;

        /// <summary>Attempts to set the bucket index width before the cache is initialized.</summary>
        /// <returns><see langword="true"/> when the setting was accepted; otherwise, the cache was already initialized or configured.</returns>
        /// <param name="bits">The bucket index width, from <see cref="MinBucketBits"/> to <see cref="MaxBucketBits"/>.</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="bits"/> is outside the supported range.</exception>
        public static bool TrySetBucketBits(int bits)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(bits, MinBucketBits);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(bits, MaxBucketBits);
            return Interlocked.CompareExchange(ref _bucketBits, bits, 0) == 0;
        }

        internal static int ConsumeBucketBits() => Interlocked.Exchange(ref _bucketBits, -1);
    }

    private const int DefaultBucketBits = 19;
    private const int CompactBucketBits = 15;
    private const uint DefaultBucketMask = (1u << DefaultBucketBits) - 1;
    // The hash tag is taken from bits outside the default bucket index and shifted above the version field.
    private const uint HashMask = ~DefaultBucketMask;
    private const int HashShift = 32;                              // Moves hash bits 19-31 to bits 51-63
    private const ulong LockMarker = 0x0000_0000_0000_0080;        // Bit 7
    private const ulong VersionMask = 0x0007_FFFF_FFFF_FF00;       // Bits 8-50: 43-bit version counter
    private const ulong VersionIncrement = 0x0000_0000_0000_0100;  // Bit 8: increment step for version
    private const ulong HashLengthMask = ((ulong)HashMask << HashShift) | 0x7F;  // Hash (bits 51-63) + Length (bits 0-6)

    private const int InputLengthOfKeccak = ValueHash256.MemorySize;
    private const int InputLengthOfAddress = Address.Size;
    private const int CacheLineSizeBytes = 64;
    // x86/x64 TSO guarantees load-load ordering without a fence; weaker ISAs (e.g. Arm64) need a read barrier.
    private static bool NeedsReadBarrier
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.X86);
    }

    private static readonly uint BucketMask;
    private static readonly Entry* Memory;

    static KeccakCache()
    {
        int configuredBits = Configuration.ConsumeBucketBits();
        bool hasConfiguredBits = configuredBits is >= Configuration.MinBucketBits and <= Configuration.MaxBucketBits;
        bool compact = AppContext.TryGetSwitch(CompactCacheSwitch, out bool compactValue) && compactValue;
        int selectedBits = compact
            ? CompactBucketBits
            : hasConfiguredBits ? configuredBits : DefaultBucketBits;
        BucketMask = (1u << selectedBits) - 1;
        nuint size = Count * Entry.Size;

        if (hasConfiguredBits)
            WriteConfigurationDiagnostic(compact, selectedBits, size);

        // Aligned, so that no torn reads if fields of Entry are properly aligned.
        Memory = (Entry*)NativeMemory.AlignedAlloc(size, BitOperations.RoundUpToPowerOf2(Entry.Size));
        NativeMemory.Clear(Memory, size);
        GC.AddMemoryPressure((long)size);
    }

    private static void WriteConfigurationDiagnostic(bool compact, int selectedBits, nuint size)
    {
        ulong sizeMiB = (ulong)size / (1024UL * 1024UL);
        string diagnostic = compact
            ? $"Keccak cache: compact mode takes precedence; using {selectedBits}-bit ({sizeMiB} MiB) native cache."
            : $"Keccak cache: using {selectedBits}-bit ({sizeMiB} MiB) native cache.";

        try
        {
            Console.Error.WriteLine(diagnostic);
        }
        catch (Exception exception)
        {
            // A diagnostic stream can be unavailable in an embedded host; cache initialization must still succeed.
            Debug.WriteLine(exception);
        }
    }

    [SkipLocalsInit]
    public static void ComputeTo(ReadOnlySpan<byte> input, out ValueHash256 keccak256)
    {
        // Special cases jump forward as unpredicted
        if (input.Length is 0 or > Entry.MaxPayloadLength)
        {
            goto Uncommon;
        }

        ref Entry e = ref GetEntry(input, out ulong combined);
        if (TryRead(input, ref e, combined, out keccak256)) return;
        // Cached before the output is written, which may alias the input.
        ValueHash256 digest = ValueKeccak.Compute(input);
        Write(input, ref e, combined, in digest);
        keccak256 = digest;

        return;

    Uncommon:
        keccak256 = input.Length == 0 ? ValueKeccak.OfAnEmptyString : ValueKeccak.Compute(input);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool TryGet(ReadOnlySpan<byte> input, out ValueHash256 keccak256)
    {
        if (input.Length is 0 or > Entry.MaxPayloadLength)
        {
            Unsafe.SkipInit(out keccak256);
            return false;
        }
        ref Entry e = ref GetEntry(input, out ulong combined);
        return TryRead(input, ref e, combined, out keccak256);
    }

    /// <summary>Stores a previously computed Keccak-256 hash of <paramref name="input"/>.</summary>
    internal static void Store(ReadOnlySpan<byte> input, in ValueHash256 keccak256)
    {
        if (input.Length is 0 or > Entry.MaxPayloadLength) return;
        ref Entry e = ref GetEntry(input, out ulong combined);
        Write(input, ref e, combined, in keccak256);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref Entry GetEntry(ReadOnlySpan<byte> input, out ulong combined)
    {
        int hashCode = input.FastHash();
        uint index = (uint)hashCode & BucketMask;

        Debug.Assert(index < Count);

        ref Entry e = ref Unsafe.Add(ref Unsafe.AsRef<Entry>(Memory), index);
        if (Sse.IsSupported)
        {
            // This would be a GC hole if was managed memory, but it's native.
            // Regardless, prefetch is non-faulting so it's safe.
            Sse.PrefetchNonTemporal((byte*)Unsafe.AsPointer(ref e) + CacheLineSizeBytes);
        }

        // The bucket index and tag reject most misses before comparing the complete input.
        combined = ((ulong)(HashMask & (uint)hashCode) << HashShift) | (uint)input.Length;

        return ref e;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRead(ReadOnlySpan<byte> input, ref Entry e, ulong combined, out ValueHash256 keccak256)
    {
        // Seqlock pattern: read sequence, speculatively read data, verify sequence unchanged.
        // This is lock-free for reads - no CAS required unless we need to write.
        ulong seq1 = Volatile.Read(ref e.Combined);

        // Early exit: lock held or hash/length mismatch (ignoring version bit).
        if ((seq1 & LockMarker) == 0 && (seq1 & HashLengthMask) == combined)
        {
            if (input.Length == InputLengthOfKeccak)
                return TryRead32(ref MemoryMarshal.GetReference(input), ref e, seq1, out keccak256);
            if (input.Length == InputLengthOfAddress)
                return TryRead20(ref MemoryMarshal.GetReference(input), ref e, seq1, out keccak256);
            if (input.Length == 64)
                return TryRead64(ref MemoryMarshal.GetReference(input), ref e, seq1, out keccak256);

            return TryReadOther(input, ref e, seq1, out keccak256);
        }

        Unsafe.SkipInit(out keccak256);
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRead32(ref byte inputRef, ref Entry e, ulong seq1, out ValueHash256 keccak256)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<byte> copyVec = Unsafe.As<byte, Vector256<byte>>(ref e.Value.Aligned32);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                copyVec == Unsafe.As<byte, Vector256<byte>>(ref inputRef))
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<byte> copy0 = Vector128.LoadUnsafe(ref e.Value.Aligned32);
            Vector128<byte> copy1 = Vector128.LoadUnsafe(ref e.Value.Aligned32, 16);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                ((copy0 ^ Vector128.LoadUnsafe(ref inputRef))
                | (copy1 ^ Vector128.LoadUnsafe(ref inputRef, 16))) == Vector128<byte>.Zero)
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else
        {
            ref ulong entryWords = ref Unsafe.As<byte, ulong>(ref e.Value.Aligned32);
            ref ulong inWords = ref Unsafe.As<byte, ulong>(ref inputRef);
            ulong diff = (entryWords ^ inWords)
                | (Unsafe.Add(ref entryWords, 1) ^ Unsafe.Add(ref inWords, 1))
                | (Unsafe.Add(ref entryWords, 2) ^ Unsafe.Add(ref inWords, 2))
                | (Unsafe.Add(ref entryWords, 3) ^ Unsafe.Add(ref inWords, 3));
            ref ulong cached = ref Unsafe.As<ValueHash256, ulong>(ref e.Keccak256);
            ulong d0 = cached;
            ulong d1 = Unsafe.Add(ref cached, 1);
            ulong d2 = Unsafe.Add(ref cached, 2);
            ulong d3 = Unsafe.Add(ref cached, 3);
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) && diff == 0)
            {
                Unsafe.SkipInit(out keccak256);
                ref ulong dst = ref Unsafe.As<ValueHash256, ulong>(ref keccak256);
                dst = d0;
                Unsafe.Add(ref dst, 1) = d1;
                Unsafe.Add(ref dst, 2) = d2;
                Unsafe.Add(ref dst, 3) = d3;
                return true;
            }
        }

        Unsafe.SkipInit(out keccak256);
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRead20(ref byte inputRef, ref Entry e, ulong seq1, out ValueHash256 keccak256)
    {
        if (Vector128.IsHardwareAccelerated)
        {
            uint copyStart = Unsafe.As<byte, uint>(ref e.Value.Start);
            Vector128<byte> copyAligned = Unsafe.As<byte, Vector128<byte>>(ref e.Value.Aligned32);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                copyStart == Unsafe.As<byte, uint>(ref inputRef) &&
                copyAligned == Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref inputRef, sizeof(uint))))
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else
        {
            uint startDiff = Unsafe.As<byte, uint>(ref e.Value.Start) ^ Unsafe.As<byte, uint>(ref inputRef);
            ref ulong entryWords = ref Unsafe.As<byte, ulong>(ref e.Value.Aligned32);
            ref ulong inWords = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref inputRef, sizeof(uint)));
            ulong diff = startDiff
                | (entryWords ^ inWords)
                | (Unsafe.Add(ref entryWords, 1) ^ Unsafe.Add(ref inWords, 1));
            ref ulong cached = ref Unsafe.As<ValueHash256, ulong>(ref e.Keccak256);
            ulong d0 = cached;
            ulong d1 = Unsafe.Add(ref cached, 1);
            ulong d2 = Unsafe.Add(ref cached, 2);
            ulong d3 = Unsafe.Add(ref cached, 3);
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) && diff == 0)
            {
                Unsafe.SkipInit(out keccak256);
                ref ulong dst = ref Unsafe.As<ValueHash256, ulong>(ref keccak256);
                dst = d0;
                Unsafe.Add(ref dst, 1) = d1;
                Unsafe.Add(ref dst, 2) = d2;
                Unsafe.Add(ref dst, 3) = d3;
                return true;
            }
        }

        Unsafe.SkipInit(out keccak256);
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRead64(ref byte inputRef, ref Entry e, ulong seq1, out ValueHash256 keccak256)
    {
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<byte> copy = Vector512.LoadUnsafe(ref e.Value.Start);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                copy == Vector512.LoadUnsafe(ref inputRef))
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            Vector256<byte> copyLow = Vector256.LoadUnsafe(ref e.Value.Start);
            Vector256<byte> copyHigh = Vector256.LoadUnsafe(ref e.Value.Start, 32);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                ((copyLow ^ Vector256.LoadUnsafe(ref inputRef))
                | (copyHigh ^ Vector256.LoadUnsafe(ref inputRef, 32))) == Vector256<byte>.Zero)
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<byte> copy0 = Vector128.LoadUnsafe(ref e.Value.Start);
            Vector128<byte> copy1 = Vector128.LoadUnsafe(ref e.Value.Start, 16);
            Vector128<byte> copy2 = Vector128.LoadUnsafe(ref e.Value.Start, 32);
            Vector128<byte> copy3 = Vector128.LoadUnsafe(ref e.Value.Start, 48);
            ValueHash256 cachedKeccak = e.Keccak256;
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) &&
                ((copy0 ^ Vector128.LoadUnsafe(ref inputRef))
                | (copy1 ^ Vector128.LoadUnsafe(ref inputRef, 16))
                | (copy2 ^ Vector128.LoadUnsafe(ref inputRef, 32))
                | (copy3 ^ Vector128.LoadUnsafe(ref inputRef, 48))) == Vector128<byte>.Zero)
            {
                keccak256 = cachedKeccak;
                return true;
            }
        }
        else
        {
            ref ulong entryWords = ref Unsafe.As<byte, ulong>(ref e.Value.Start);
            ref ulong inWords = ref Unsafe.As<byte, ulong>(ref inputRef);
            ulong diff = (entryWords ^ inWords)
                | (Unsafe.Add(ref entryWords, 1) ^ Unsafe.Add(ref inWords, 1))
                | (Unsafe.Add(ref entryWords, 2) ^ Unsafe.Add(ref inWords, 2))
                | (Unsafe.Add(ref entryWords, 3) ^ Unsafe.Add(ref inWords, 3))
                | (Unsafe.Add(ref entryWords, 4) ^ Unsafe.Add(ref inWords, 4))
                | (Unsafe.Add(ref entryWords, 5) ^ Unsafe.Add(ref inWords, 5))
                | (Unsafe.Add(ref entryWords, 6) ^ Unsafe.Add(ref inWords, 6))
                | (Unsafe.Add(ref entryWords, 7) ^ Unsafe.Add(ref inWords, 7));
            ref ulong cached = ref Unsafe.As<ValueHash256, ulong>(ref e.Keccak256);
            ulong d0 = cached;
            ulong d1 = Unsafe.Add(ref cached, 1);
            ulong d2 = Unsafe.Add(ref cached, 2);
            ulong d3 = Unsafe.Add(ref cached, 3);
            if (NeedsReadBarrier) Interlocked.MemoryBarrier();

            if (seq1 == Volatile.Read(ref e.Combined) && diff == 0)
            {
                Unsafe.SkipInit(out keccak256);
                ref ulong dst = ref Unsafe.As<ValueHash256, ulong>(ref keccak256);
                dst = d0;
                Unsafe.Add(ref dst, 1) = d1;
                Unsafe.Add(ref dst, 2) = d2;
                Unsafe.Add(ref dst, 3) = d3;
                return true;
            }
        }

        Unsafe.SkipInit(out keccak256);
        return false;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryReadOther(ReadOnlySpan<byte> input, ref Entry e, ulong seq1, out ValueHash256 keccak256)
    {
        // Uncommon path: copy full Payload for other lengths
        Payload copy = e.Value;
        ValueHash256 cachedKeccak = e.Keccak256;

        // Weak-memory barrier (see above)
        if (NeedsReadBarrier)
            Interlocked.MemoryBarrier();

        if (seq1 == Volatile.Read(ref e.Combined) &&
            MemoryMarshal.CreateReadOnlySpan(ref copy.Start, input.Length).SequenceEqual(input))
        {
            keccak256 = cachedKeccak;
            return true;
        }

        Unsafe.SkipInit(out keccak256);
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Write(ReadOnlySpan<byte> input, ref Entry e, ulong combined, in ValueHash256 keccak256)
    {
        ulong existing = Volatile.Read(ref e.Combined);

        // A reader can be descheduled between its speculative reads for any time, and the inputs written
        // meanwhile can share its hash tag and length, so the version must not wrap within any stall:
        // 2^43 writes to one entry take days, while an 8-bit version wraps in microseconds.
        ulong newVersion = ((existing & VersionMask) + VersionIncrement) & VersionMask;
        ulong toStore = combined | newVersion;

        // Try to set to the combined locked state, if not already locked.
        if ((existing & LockMarker) == 0 && Interlocked.CompareExchange(ref e.Combined, toStore | LockMarker, existing) == existing)
        {
            e.Keccak256 = keccak256;

            // Fast copy for 3 common sizes (32B hash/word, 20B address, 64B mapping key)
            if (input.Length == InputLengthOfKeccak)
            {
                // UInt256 or Hash256 which is Vector256
                Unsafe.As<byte, Vector256<byte>>(ref e.Value.Aligned32) =
                    Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(input));
            }
            else if (input.Length == InputLengthOfAddress)
            {
                // Address
                ref byte bytes1 = ref MemoryMarshal.GetReference(input);
                // 20 bytes which is uint+Vector128
                Unsafe.As<byte, uint>(ref e.Value.Start) = Unsafe.As<byte, uint>(ref bytes1);
                Unsafe.As<byte, Vector128<byte>>(ref e.Value.Aligned32) =
                    Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref bytes1, sizeof(uint)));
            }
            else if (input.Length == 64)
            {
                ref byte inputRef = ref MemoryMarshal.GetReference(input);
                if (Vector512.IsHardwareAccelerated)
                {
                    Vector512.LoadUnsafe(ref inputRef).StoreUnsafe(ref e.Value.Start);
                }
                else if (Vector256.IsHardwareAccelerated)
                {
                    Vector256.LoadUnsafe(ref inputRef).StoreUnsafe(ref e.Value.Start);
                    Vector256.LoadUnsafe(ref inputRef, 32).StoreUnsafe(ref e.Value.Start, 32);
                }
                else if (Vector128.IsHardwareAccelerated)
                {
                    Vector128.LoadUnsafe(ref inputRef).StoreUnsafe(ref e.Value.Start);
                    Vector128.LoadUnsafe(ref inputRef, 16).StoreUnsafe(ref e.Value.Start, 16);
                    Vector128.LoadUnsafe(ref inputRef, 32).StoreUnsafe(ref e.Value.Start, 32);
                    Vector128.LoadUnsafe(ref inputRef, 48).StoreUnsafe(ref e.Value.Start, 48);
                }
                else
                {
                    Unsafe.CopyBlockUnaligned(ref e.Value.Start, ref inputRef, 64);
                }
            }
            else
            {
                // Other lengths; call CopyTo
                input.CopyTo(MemoryMarshal.CreateSpan(ref e.Value.Start, input.Length));
            }

            // Release the lock, by setting to combined with new version (without lock).
            Volatile.Write(ref e.Combined, toStore);
        }
    }

    /// <summary>
    /// Gets the bucket for tests.
    /// </summary>
    public static uint GetBucket(ReadOnlySpan<byte> input) => (uint)input.FastHash() & BucketMask;

    /// <summary>
    /// Gets the sequence word of the input's entry for tests.
    /// </summary>
    internal static ulong GetSequence(ReadOnlySpan<byte> input) => Volatile.Read(ref GetEntry(input, out _).Combined);

    /// <summary>
    /// An entry to cache keccak
    /// </summary>
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    private struct Entry
    {
        /// <summary>
        /// The size of one cache bucket in bytes. Every bucket is eagerly cleared and counted as native memory pressure.
        /// </summary>
        public const int Size = 128;

        private const int PayloadStart = sizeof(ulong);
        private const int ValueStart = Size - ValueHash256.MemorySize;
        public const int MaxPayloadLength = ValueStart - PayloadStart;

        /// <summary>
        /// Represents a combined value for: hash, version, length and a potential <see cref="KeccakCache.LockMarker"/>.
        /// </summary>
        [FieldOffset(0)] public ulong Combined;

        /// <summary>
        /// The actual value
        /// </summary>
        [FieldOffset(PayloadStart)] public Payload Value;

        /// <summary>
        /// The Keccak of the Value
        /// </summary>
        [FieldOffset(ValueStart)] public ValueHash256 Keccak256;
    }

    [StructLayout(LayoutKind.Explicit, Size = Entry.MaxPayloadLength)]
    private struct Payload
    {
        private const int AlignedStart = Entry.MaxPayloadLength - 32;

        [FieldOffset(0)] public byte Start;
        [FieldOffset(AlignedStart)] public byte Aligned32;
    }
}
