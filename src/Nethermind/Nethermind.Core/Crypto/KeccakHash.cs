// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;

namespace Nethermind.Core.Crypto;

public sealed partial class KeccakHash
{
    internal const int Hash532InputLength = 532;
    internal const int Hash532PaddedLength = (Hash532InputLength / HASH_DATA_AREA + 1) * HASH_DATA_AREA;

    /// <summary>Keccak-256's rate in bytes: the block the batch kernels consume per lane.</summary>
    internal const int RateBlockLength = HASH_DATA_AREA;

    /// <summary>Largest padded length the batch kernels are used with, four rate blocks.</summary>
    internal const int MaxBatchablePaddedLength = 4 * RateBlockLength;

    /// <summary>Number of <see cref="ulong"/> elements per rate lane in <see cref="ComputeShortBatchPrefixes"/> (5 rate lanes of 8 elements each).</summary>
    internal const int ShortBatchLaneStride = 8;
    internal const int ShortBatchRateLanes = 5;

    internal static bool ArmSha3BatchSupported =>
#if ZK_EVM
        false;
#else
        System.Runtime.Intrinsics.Arm.Sha3.IsSupported;
#endif

    internal static int MaxBatchWidth => GetBatchWidth(8);

    /// <summary>Returns the narrowest available kernel for the group, capped at the hardware width. Zero indicates scalar hashing.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int GetBatchWidth(int count)
    {
        if (Avx512F.IsSupported && count > 4) return 8;
        if (Avx2.IsSupported) return 4;
        return ArmSha3BatchSupported ? 2 : 0;
    }

    /// <summary>Hashes consecutive, pre-padded messages of equal length into consecutive 32-byte digests.</summary>
    /// <remarks>The caller supplies a supported kernel width, that many complete inputs, and 32 output bytes per lane.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ComputePaddedBatch(ref byte inputs, int paddedLength, int width, ref byte output)
    {
        Debug.Assert(width is 2 or 4 or 8 && width == GetBatchWidth(width));
        Debug.Assert(paddedLength > 0 && paddedLength % RateBlockLength == 0);
#if !ZK_EVM
        if (ArmSha3BatchSupported)
        {
            ComputePaddedPairArmSha3(ref inputs, paddedLength, ref output);
            return;
        }
#endif
        if (width == 8)
        {
            if (paddedLength == RateBlockLength) ComputePaddedBlocks8Avx512(ref inputs, ref output);
            else ComputePaddedMultiBlocks8Avx512(ref inputs, paddedLength, ref output);
        }
        else
        {
            if (paddedLength == RateBlockLength) ComputePaddedBlocks4Avx2(ref inputs, ref output);
            else ComputePaddedMultiBlocks4Avx2(ref inputs, paddedLength, ref output);
        }
    }

    /// <summary>Hashes up to eight transposed short pre-padded messages (five rate lanes of <see cref="ShortBatchLaneStride"/> <see cref="ulong"/>s) into the first 8 bytes of each digest.</summary>
    /// <remarks>The caller supplies a supported kernel width, five rate lanes with <paramref name="width"/> populated elements at stride <see cref="ShortBatchLaneStride"/>, and <paramref name="width"/> output <see cref="ulong"/> slots.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ComputeShortBatchPrefixes(ref ulong lanes, int width, ref ulong outputPrefixes)
    {
        Debug.Assert(width is 2 or 4 or 8 && width == GetBatchWidth(width));
#if !ZK_EVM
        if (ArmSha3BatchSupported)
        {
            ComputeShortPairArmSha3(ref lanes, ref outputPrefixes);
            return;
        }
#endif
        if (width == 8) ComputeShortBlocks8Avx512(ref lanes, ref outputPrefixes);
        else ComputeShortBlocks4Avx2(ref lanes, ref outputPrefixes);
    }

    /// <summary>The number of states <see cref="PermuteInterleaved"/> keeps side by side.</summary>
    internal const int InterleavedStates = 8;

    /// <summary>Applies Keccak-f[1600] in place to the first <paramref name="count"/> of eight states stored lane by lane.</summary>
    /// <param name="states">Element 0 of 200: element <c>8 * lane + k</c> is lane <c>lane</c> of state <c>k</c>.</param>
    /// <param name="count">The states to permute, 1 to 8; states <paramref name="count"/> to 7 are left unchanged.</param>
    /// <remarks>
    /// The layout puts one lane of every state in one vector. AVX-512F permutes all eight states at once, AVX2 four
    /// and ARM SHA3 two at a time; elsewhere each state is permuted on its own with <see cref="KeccakF"/>.
    /// </remarks>
    internal static void PermuteInterleaved(ref ulong states, int count)
    {
        Debug.Assert(count is > 0 and <= InterleavedStates);
        if (Avx512F.IsSupported)
        {
            PermuteInterleaved8Avx512(ref states, count);
            return;
        }
#if !ZK_EVM
        if (ArmSha3BatchSupported)
        {
            PermuteInterleavedPairsArmSha3(ref states, count);
            return;
        }
#endif
        if (Avx2.IsSupported)
        {
            PermuteInterleavedQuadsAvx2(ref states, count);
            return;
        }
        PermuteInterleavedEach(ref states, count);
    }

    /// <summary>The <see cref="PermuteInterleaved"/> fallback: copies each state out, permutes it with <see cref="KeccakF"/> and copies it back.</summary>
    [SkipLocalsInit]
    internal static void PermuteInterleavedEach(ref ulong states, int count)
    {
        Span<ulong> state = stackalloc ulong[STATE_LANES];
        for (int k = 0; k < count; k++)
        {
            ref ulong first = ref Unsafe.Add(ref states, k);
            for (int lane = 0; lane < STATE_LANES; lane++) state[lane] = Unsafe.Add(ref first, lane * InterleavedStates);
            KeccakF(state);
            for (int lane = 0; lane < STATE_LANES; lane++) Unsafe.Add(ref first, lane * InterleavedStates) = state[lane];
        }
    }

    private const int HASH_SIZE = 32;
    private const int STATE_SIZE = 200;
    private const int STATE_LANES = STATE_SIZE / sizeof(ulong);
    private const int HASH_DATA_AREA = 136;
    // The sponge squeezes once, so the output has to fit the rate: size <= GetRoundSize(size), i.e.
    // size <= STATE_SIZE / 3. Covers every standard Keccak width; 512 bits is the widest at 64 bytes.
    private const int MAX_HASH_SIZE = STATE_SIZE / 3;
    private const int ROUNDS = 24;
    private const ulong FinalRoundConstant = 0x8000000080008008UL;

    private static ReadOnlySpan<ulong> RoundConstantsSpan =>
    [
        0x0000000000000001UL, 0x0000000000008082UL, 0x800000000000808aUL,
        0x8000000080008000UL, 0x000000000000808bUL, 0x0000000080000001UL,
        0x8000000080008081UL, 0x8000000000008009UL, 0x000000000000008aUL,
        0x0000000000000088UL, 0x0000000080008009UL, 0x000000008000000aUL,
        0x000000008000808bUL, 0x800000000000008bUL, 0x8000000000008089UL,
        0x8000000000008003UL, 0x8000000000008002UL, 0x8000000000000080UL,
        0x000000000000800aUL, 0x800000008000000aUL, 0x8000000080008081UL,
        0x8000000000008080UL, 0x0000000080000001UL, FinalRoundConstant
    ];

    private static readonly ulong[] RoundConstants = RoundConstantsSpan.ToArray();

    private byte[] _remainderBuffer = [];
    private ulong[] _state = [];
    private byte[]? _hash;
    private int _remainderLength;
    private int _roundSize;

    private KeccakHash(KeccakHash original)
    {
        if (original._state.Length > 0)
        {
            _state = Pool.RentState();
            original._state.AsSpan().CopyTo(_state);
        }

        if (original._remainderBuffer.Length > 0)
        {
            _remainderBuffer = Pool.RentRemainder();
            original._remainderBuffer.AsSpan().CopyTo(_remainderBuffer);
        }

        _roundSize = original._roundSize;
        _remainderLength = original._remainderLength;
        HashSize = original.HashSize;
    }

    private KeccakHash(int size)
    {
        if ((uint)(size - 1) >= MAX_HASH_SIZE)
        {
            ThrowInvalidHashSize(nameof(size), size);
        }

        _roundSize = GetRoundSize(size);
        _remainderLength = 0;
        HashSize = size;
    }

    /// <summary>Creates an incremental hasher whose digest is <paramref name="size"/> bytes wide.</summary>
    /// <param name="size">The digest size in bytes, from 1 to 66.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="size"/> is outside [1, 66], the widths
    /// whose digest still fits the sponge's rate.</exception>
    public static KeccakHash Create(int size = HASH_SIZE) => new(size);

    /// <summary>
    /// The current hash buffer at this point. Recomputed after hash updates.
    /// </summary>
    public byte[] Hash => _hash ??= GenerateHash(); // If the hash is null, recalculate.

    /// <summary>
    /// Indicates the hash size in bytes.
    /// </summary>
    public int HashSize { get; private set; }

    public KeccakHash Copy() => new(this);

    /// <summary>Absorbs whole rate blocks of <paramref name="input"/> into a fresh sponge.</summary>
    /// <returns>What is left of <paramref name="input"/>: fewer than <paramref name="roundSize"/> bytes,
    /// already XORed into the state.</returns>
    /// <remarks>Requires at least <paramref name="roundSize"/> bytes of <paramref name="input"/> and the
    /// capacity lanes of <paramref name="state"/> zero. Its rate lanes must be zero too, except at a
    /// 136-byte rate, where the guest arm writes the first block rather than XORing it and so may be
    /// handed them undefined — which is what lets <see cref="InitializeState"/> skip them there, and what
    /// makes a caller resuming a used sponge get a wrong digest on the guest and a right one on the host.
    /// The write drops seventeen loads and seventeen XORs per message; peeling the first block costs a host
    /// more in register pressure than it saves, so the host does not peel it: at the 136-byte rate it absorbs
    /// all whole blocks in one scalar loop, except on AVX-512VL cores other than AMD Zen 5 and later, which
    /// permute block by block. See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    private static partial ReadOnlySpan<byte> AbsorbMessageIntoZeroState(scoped Span<ulong> state, scoped Span<byte> stateBytes, ReadOnlySpan<byte> input, int roundSize);

    /// <summary>Absorbs the whole rate blocks of <paramref name="input"/>, of which there is at least one,
    /// then XORs the sub-block tail into the state.</summary>
    /// <returns>That tail: fewer than <paramref name="roundSize"/> bytes.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> AbsorbFullBlocks(scoped Span<ulong> state, scoped Span<byte> stateBytes, ReadOnlySpan<byte> input, int roundSize)
    {
        do
        {
            XorVectors(stateBytes, input[..roundSize]);
            KeccakF(state);
            input = input[roundSize..];
        } while (input.Length >= roundSize);

        AbsorbTail(stateBytes, input);
        return input;
    }

    /// <summary>XORs a sub-rate tail, possibly empty, into the state.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AbsorbTail(Span<byte> stateBytes, ReadOnlySpan<byte> input)
    {
        if (input.Length > 0)
        {
            XorVectors(stateBytes, input);
        }
    }

    /// <summary>Hands back a sponge state whose lanes are zero wherever the first absorb will not write.</summary>
    /// <param name="state">The state to initialise.</param>
    /// <param name="inputLength">Length of the message <see cref="ComputeHash"/> is about to absorb.</param>
    /// <param name="roundSize">The rate in bytes, as returned by <see cref="GetRoundSize"/>.</param>
    /// <remarks>Split per target. The host zeroes all 200 bytes, which at a constant size is a handful of
    /// vector stores; the guest has no vectors and a 200-byte <c>= default</c> becomes a
    /// <c>SpanHelpers.ClearWithoutReferences</c> call, so it zeroes lane by lane and skips the rate block
    /// when <see cref="AbsorbMessageIntoZeroState"/> is about to write it outright.
    /// See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    private static partial void InitializeState(out KeccakState state, int inputLength, int roundSize);

    /// <summary>Computes the Keccak-256 digest of <paramref name="input"/> in one shot.</summary>
    /// <remarks>Split per target: the host goes through <see cref="ComputeHash"/>, while the guest, whose
    /// permutation is a precompile, has a 256-bit-only absorb that leaves little but the lane XORs around
    /// it. See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    internal static partial ValueHash256 ComputeHash256(ReadOnlySpan<byte> input);

    /// <summary>Copies <paramref name="source"/> to the front of <paramref name="destination"/>, which it may overlap, and
    /// computes its Keccak-256 digest.</summary>
    /// <remarks>See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    internal static partial ValueHash256 CopyAndComputeHash256(ReadOnlySpan<byte> source, Span<byte> destination);

    /// <summary>Computes the Keccak-256 digest of each of the first <paramref name="count"/> of <paramref name="nodes"/>
    /// into the same index of <paramref name="hashes"/>.</summary>
    /// <remarks>The guest keeps <paramref name="nodes"/>, which must not change afterwards, with the sponge states the
    /// leading rate blocks of its nodes leave, so that a branch re-encoded from one of them is re-hashed from
    /// its first changed block. See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    internal static partial void ComputeHash256OfWitnessNodes(byte[][] nodes, int count, Span<ValueHash256> hashes);

    /// <summary>Notes that a node storage handed out entry <paramref name="tag"/> minus one of the nodes last passed
    /// to <see cref="ComputeHash256OfWitnessNodes"/>.</summary>
    /// <remarks>The trie node the entry resolves reads the tag back. A no-op on the host.
    /// See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    internal static partial void NoteWitnessNodeLoaded(nint tag);

    /// <summary>Hands over <paramref name="consumed"/>, decoded input no longer read, to hold the sponge states that
    /// <see cref="ComputeHash256OfWitnessNodes"/> keeps.</summary>
    /// <remarks>A no-op on the host. See <c>KeccakHash.std.cs</c> and <c>.zkevm.cs</c>.</remarks>
    internal static partial void DonateConsumedInput(ReadOnlySpan<byte> consumed);

    /// <summary>Writes the Keccak-256 digest of <paramref name="input"/> to <paramref name="output"/>
    /// when the target supplies a specialized one-shot implementation.</summary>
    /// <returns>Whether the digest was written.</returns>
    private static partial bool TryComputeHash256Into(ReadOnlySpan<byte> input, Span<byte> output);

    /// <summary>Computes the Keccak digest of <paramref name="input"/> in one shot.</summary>
    /// <param name="output">Receives the digest; its length picks the Keccak width and must be from 1 to 66.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is empty or wider than 66 bytes,
    /// the widths whose digest still fits the sponge's rate.</exception>
    [SkipLocalsInit]
    public static void ComputeHash(ReadOnlySpan<byte> input, Span<byte> output)
    {
        if ((uint)(output.Length - 1) >= MAX_HASH_SIZE)
            ThrowInvalidHashSize($"{nameof(output)}.{nameof(output.Length)}", output.Length);

        if (output.Length == HASH_SIZE && TryComputeHash256Into(input, output))
            return;

        int inputLength = input.Length;
        // One-block fast path for the dominant EVM input sizes: address (20), word or hash (32), two words (64).
        if (Avx512F.VL.IsSupported && output.Length == HASH_SIZE &&
            inputLength is Address.Size or 32 or 64)
        {
            ComputeHash256Avx512VL(
                ref MemoryMarshal.GetReference(input), inputLength, ref MemoryMarshal.GetReference(output));
            return;
        }

        int roundSize = GetRoundSize(output.Length);

        // A struct local rather than stackalloc: localloc would pin this method at Tier0-FullOpts
        // (no tiering or dynamic PGO) and add GS-cookie and stack-probe overhead per call.
        InitializeState(out KeccakState stateBuffer, inputLength, roundSize);
        Span<ulong> state = stateBuffer;
        Span<byte> stateBytes = MemoryMarshal.AsBytes(state);

        // The guest's InitializeState leaves the rate lanes undefined for exactly the one branch below
        // that reaches AbsorbMessageIntoZeroState at a 136-byte rate; adding or reordering a branch here
        // has to keep that predicate true.
        if (input.Length == Address.Size)
        {
            // Hashing Address, 20 bytes which is uint+Vector128
            Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(stateBytes)) =
                Unsafe.As<byte, uint>(ref MemoryMarshal.GetReference(input));
            Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref MemoryMarshal.GetReference(stateBytes), sizeof(uint))) =
                    Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref MemoryMarshal.GetReference(input), sizeof(uint)));
        }
        else if (input.Length == Vector256<byte>.Count)
        {
            // Hashing Hash256 or UInt256, 32 bytes
            Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(stateBytes)) =
                Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(input));
        }
        else if (input.Length >= roundSize)
        {
            input = AbsorbMessageIntoZeroState(state, stateBytes, input, roundSize);
        }
        else
        {
            input.CopyTo(stateBytes);
        }

        // Apply terminator markers within the current block
        stateBytes[input.Length] ^= 0x01;  // Append bit '1' after remaining input
        stateBytes[roundSize - 1] ^= 0x80; // Set the last bit of the round to '1'

        // Process the final block
        KeccakF(state);

        if (output.Length == Vector256<byte>.Count)
        {
            // Fast Vector sized copy for Hash256
            Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(output)) =
                Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(stateBytes));
        }
        else if (output.Length == Vector512<byte>.Count)
        {
            // Fast Vector sized copy for Hash512
            Unsafe.As<byte, Vector512<byte>>(ref MemoryMarshal.GetReference(output)) =
                Unsafe.As<byte, Vector512<byte>>(ref MemoryMarshal.GetReference(stateBytes));
        }
        else
        {
            stateBytes[..output.Length].CopyTo(output);
        }
    }

    /// <summary>Computes SHAKE256 (FIPS 202) of <paramref name="input"/> in one shot.</summary>
    /// <param name="output">Receives the first <c>output.Length</c> bytes of the output stream, from 1 to 136.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is empty or wider than one rate block.</exception>
    [SkipLocalsInit]
    public static void ComputeShake256(ReadOnlySpan<byte> input, Span<byte> output)
    {
        ArgumentOutOfRangeException.ThrowIfZero(output.Length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(output.Length, HASH_DATA_AREA);

        InitializeState(out KeccakState stateBuffer, input.Length, HASH_DATA_AREA);
        Span<ulong> state = stateBuffer;
        Span<byte> stateBytes = MemoryMarshal.AsBytes(state);

        if (input.Length >= HASH_DATA_AREA)
        {
            input = AbsorbMessageIntoZeroState(state, stateBytes, input, HASH_DATA_AREA);
        }
        else
        {
            input.CopyTo(stateBytes);
        }

        stateBytes[input.Length] ^= 0x1F;
        stateBytes[HASH_DATA_AREA - 1] ^= 0x80;

        KeccakF(state);
        stateBytes[..output.Length].CopyTo(output);
    }

    public static byte[] ComputeHashBytes(ReadOnlySpan<byte> input, int size = HASH_SIZE)
    {
        byte[] output = new byte[size];
        ComputeHash(input, output);
        return output;
    }

    public static void ComputeHashBytesToSpan(ReadOnlySpan<byte> input, Span<byte> output) =>
        ComputeHash(input, output);

    public static void ComputeUIntsToUint(Span<uint> input, Span<uint> output) =>
        ComputeHash(MemoryMarshal.Cast<uint, byte>(input), MemoryMarshal.Cast<uint, byte>(output));

    public static uint[] ComputeUIntsToUint(Span<uint> input, int size)
    {
        uint[] output = new uint[size / sizeof(uint)];
        ComputeUIntsToUint(input, output);
        return output;
    }

    public static uint[] ComputeBytesToUint(ReadOnlySpan<byte> input, int size)
    {
        uint[] output = new uint[size / sizeof(uint)];
        ComputeHash(input, MemoryMarshal.Cast<uint, byte>(output.AsSpan()));
        return output;
    }

    [SkipLocalsInit]
    public ValueHash256 GenerateValueHash()
    {
        Unsafe.SkipInit(out ValueHash256 output);
        UpdateFinalTo(output.BytesAsSpan);
        return output;
    }

    [SkipLocalsInit]
    public void Update(ReadOnlySpan<byte> input)
    {
        if (_hash is not null)
            ThrowHashingComplete();

        // If the size is zero, quit
        if (input.Length == 0)
            return;

        ulong[] state = _state;
        int offset = 0;
        Span<byte> stateBytes = default;

        // Handle any existing remainder
        if (_remainderLength != 0)
        {
            int bytesToFill = _roundSize - _remainderLength;
            int bytesToCopy = Math.Min(input.Length, bytesToFill);

            input[..bytesToCopy].CopyTo(_remainderBuffer.AsSpan(_remainderLength));
            _remainderLength += bytesToCopy;
            offset += bytesToCopy;

            if (_remainderLength == _roundSize)
            {
                if (state.Length == 0)
                {
                    // Delay state allocation until we actually need a permutation.
                    _state = state = Pool.RentState();
                }

                stateBytes = MemoryMarshal.AsBytes(state.AsSpan());
                // XOR the remainder buffer into the state using XorVectors
                XorVectors(stateBytes, _remainderBuffer);
                KeccakF(state);

                // Reset remainder
                _remainderLength = 0;
                Pool.ReturnRemainder(ref _remainderBuffer);
            }
        }

        // Process full rounds
        if (input.Length - offset >= _roundSize)
        {
            if (state.Length == 0)
            {
                // Delay state allocation until we actually need a permutation.
                _state = state = Pool.RentState();
            }

            if (stateBytes.IsEmpty)
            {
                stateBytes = MemoryMarshal.AsBytes(state.AsSpan());
            }

            do
            {
                XorVectors(stateBytes, input.Slice(offset, _roundSize));
                KeccakF(state);

                offset += _roundSize;
            } while (input.Length - offset >= _roundSize);
        }

        // Handle remaining input (less than a full block)
        int remainingInputLength = input.Length - offset;
        if (remainingInputLength > 0)
        {
            if (_remainderBuffer.Length == 0)
            {
                _remainderBuffer = Pool.RentRemainder();
            }

            input[offset..].CopyTo(_remainderBuffer);
            _remainderLength = remainingInputLength;
        }
    }

    /// <summary>Squeezes the sponge into <paramref name="output"/>, completing the hash.</summary>
    /// <param name="output">Receives the digest. It may be narrower than <see cref="HashSize"/>, but not wider
    /// than the sponge's rate, <c>200 - 2 * HashSize</c>.</param>
    /// <remarks>The sponge squeezes a single block, so the rate rather than <see cref="HashSize"/> bounds the
    /// output here.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="output"/> is wider than the rate.</exception>
    /// <exception cref="CryptographicException">The hash is already complete.</exception>
    [SkipLocalsInit]
    public void UpdateFinalTo(Span<byte> output)
    {
        if (_hash is not null)
            ThrowHashingComplete();

        if (output.Length > _roundSize)
            ThrowOutputWiderThanRate($"{nameof(output)}.{nameof(output.Length)}", output.Length, _roundSize);

        ulong[] state = _state;

        if (state.Length == 0)
            _state = state = Pool.RentState();

        Span<byte> stateBytes = MemoryMarshal.AsBytes(state.AsSpan());

        if (_remainderLength > 0)
        {
            // XOR the remainder buffer into the state
            XorVectors(stateBytes, _remainderBuffer.AsSpan(0, _remainderLength));
        }

        // Apply terminator markers within the current block
        stateBytes[_remainderLength] ^= 0x01; // Append bit '1' after the input
        stateBytes[_roundSize - 1] ^= 0x80;   // Set the last bit of the block to '1'

        KeccakF(state);

        // Copy the hash output
        if (output.Length == Vector256<byte>.Count)
        {
            // Fast Vector sized copy for Hash256
            Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(output)) =
                Unsafe.As<byte, Vector256<byte>>(ref MemoryMarshal.GetReference(stateBytes));
        }
        else if (output.Length == Vector512<byte>.Count)
        {
            // Fast Vector sized copy for Hash512
            Unsafe.As<byte, Vector512<byte>>(ref MemoryMarshal.GetReference(output)) =
                Unsafe.As<byte, Vector512<byte>>(ref MemoryMarshal.GetReference(stateBytes));
        }
        else
        {
            stateBytes[..output.Length].CopyTo(output);
        }

        Pool.ReturnState(ref _state);
        Pool.ReturnRemainder(ref _remainderBuffer);
        _remainderLength = 0;
    }

    public void Reset()
    {
        // Clear our hash state information.
        Pool.ReturnState(ref _state);
        Pool.ReturnRemainder(ref _remainderBuffer);
        _remainderLength = 0;
        _hash = null;
    }

    public void ResetTo(KeccakHash original)
    {
        if (original._remainderBuffer.Length == 0)
        {
            Pool.ReturnRemainder(ref _remainderBuffer);
        }
        else
        {
            if (_remainderBuffer.Length == 0)
            {
                _remainderBuffer = Pool.RentRemainder();
            }
            original._remainderBuffer.AsSpan().CopyTo(_remainderBuffer);
        }

        _roundSize = original._roundSize;
        _remainderLength = original._remainderLength;

        if (original._state.Length == 0)
        {
            Pool.ReturnState(ref _state);
        }
        else
        {
            if (_state.Length == 0)
            {
                // Original allocated, but not here, so allocated
                _state = Pool.RentState();
            }
            // Copy from original
            original._state.AsSpan().CopyTo(_state);
        }

        HashSize = original.HashSize;
        _hash = null;
    }

    /// <summary>Applies Keccak-f[1600] in place to one state of 25 consecutive lanes.</summary>
    internal static partial void KeccakF(Span<ulong> st);

    // Callers bound hashSize to [1, MAX_HASH_SIZE], so the rate is always at least hashSize bytes, and
    // never below 68 — which is what lets ComputeHash write its 20- and 32-byte inputs, and their
    // terminator, without comparing against it.
    private static int GetRoundSize(int hashSize) => STATE_SIZE - 2 * hashSize;

    private byte[] GenerateHash()
    {
        byte[] output = new byte[HashSize];
        UpdateFinalTo(output);
        // Obtain the state data in the desired (hash) size we want.
        _hash = output;

        return output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void XorVectors(Span<byte> state, ReadOnlySpan<byte> input)
    {
        ref byte stateRef = ref MemoryMarshal.GetReference(state);

        // A full rate block is the overwhelmingly common absorb and is exactly seventeen lanes.
        // Spelling them out drops the loop bound and residue handling entirely and lets every offset
        // fold into a load/store displacement. Only reachable with no vector width, i.e. the guest.
        // The state is ulong-aligned so it stays a ulong ref; the input is a caller-supplied span with
        // no such guarantee, hence ReadUnaligned, which costs nothing (riscv64 emits a plain ld for
        // both spellings, and every rate block starts on a multiple of eight anyway). The lanes are
        // spelled out as read-xor-write rather than `^=` for the reason given at the unrolled loop
        if (!Vector128.IsHardwareAccelerated && input.Length == HASH_DATA_AREA)
        {
            ref ulong st = ref Unsafe.As<byte, ulong>(ref stateRef);
            ref byte inRef = ref MemoryMarshal.GetReference(input);
            Unsafe.Add(ref st, 0) = Unsafe.Add(ref st, 0) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 0 * sizeof(ulong)));
            Unsafe.Add(ref st, 1) = Unsafe.Add(ref st, 1) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 1 * sizeof(ulong)));
            Unsafe.Add(ref st, 2) = Unsafe.Add(ref st, 2) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 2 * sizeof(ulong)));
            Unsafe.Add(ref st, 3) = Unsafe.Add(ref st, 3) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 3 * sizeof(ulong)));
            Unsafe.Add(ref st, 4) = Unsafe.Add(ref st, 4) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 4 * sizeof(ulong)));
            Unsafe.Add(ref st, 5) = Unsafe.Add(ref st, 5) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 5 * sizeof(ulong)));
            Unsafe.Add(ref st, 6) = Unsafe.Add(ref st, 6) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 6 * sizeof(ulong)));
            Unsafe.Add(ref st, 7) = Unsafe.Add(ref st, 7) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 7 * sizeof(ulong)));
            Unsafe.Add(ref st, 8) = Unsafe.Add(ref st, 8) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 8 * sizeof(ulong)));
            Unsafe.Add(ref st, 9) = Unsafe.Add(ref st, 9) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 9 * sizeof(ulong)));
            Unsafe.Add(ref st, 10) = Unsafe.Add(ref st, 10) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 10 * sizeof(ulong)));
            Unsafe.Add(ref st, 11) = Unsafe.Add(ref st, 11) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 11 * sizeof(ulong)));
            Unsafe.Add(ref st, 12) = Unsafe.Add(ref st, 12) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 12 * sizeof(ulong)));
            Unsafe.Add(ref st, 13) = Unsafe.Add(ref st, 13) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 13 * sizeof(ulong)));
            Unsafe.Add(ref st, 14) = Unsafe.Add(ref st, 14) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 14 * sizeof(ulong)));
            Unsafe.Add(ref st, 15) = Unsafe.Add(ref st, 15) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 15 * sizeof(ulong)));
            Unsafe.Add(ref st, 16) = Unsafe.Add(ref st, 16) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inRef, 16 * sizeof(ulong)));
            return;
        }
        if (Vector512.IsHardwareAccelerated && input.Length >= Vector512<byte>.Count)
        {
            // Convert to uint for the mod else the Jit does a more complicated signed mod
            // whereas as uint it just does an And
            int vectorLength = input.Length - (int)((uint)input.Length % (uint)Vector512<byte>.Count);
            ref byte inputRef = ref MemoryMarshal.GetReference(input);
            for (int i = 0; i < vectorLength; i += Vector512<byte>.Count)
            {
                ref Vector512<byte> state256 = ref Unsafe.As<byte, Vector512<byte>>(ref Unsafe.Add(ref stateRef, i));
                Vector512<byte> input256 = Unsafe.As<byte, Vector512<byte>>(ref Unsafe.Add(ref inputRef, i));
                state256 = Vector512.Xor(state256, input256);
            }

            if (input.Length == vectorLength) return;

            input = input[vectorLength..];
            stateRef = ref Unsafe.Add(ref stateRef, vectorLength);
        }

        if (Vector256.IsHardwareAccelerated && input.Length >= Vector256<byte>.Count)
        {
            // Convert to uint for the mod else the Jit does a more complicated signed mod
            // whereas as uint it just does an And
            int vectorLength = input.Length - (int)((uint)input.Length % (uint)Vector256<byte>.Count);
            ref byte inputRef = ref MemoryMarshal.GetReference(input);
            for (int i = 0; i < vectorLength; i += Vector256<byte>.Count)
            {
                ref Vector256<byte> state256 = ref Unsafe.As<byte, Vector256<byte>>(ref Unsafe.Add(ref stateRef, i));
                Vector256<byte> input256 = Unsafe.As<byte, Vector256<byte>>(ref Unsafe.Add(ref inputRef, i));
                state256 = Vector256.Xor(state256, input256);
            }

            if (input.Length == vectorLength) return;

            input = input[vectorLength..];
            stateRef = ref Unsafe.Add(ref stateRef, vectorLength);
        }

        if (Vector128.IsHardwareAccelerated && input.Length >= Vector128<byte>.Count)
        {
            int vectorLength = input.Length - (int)((uint)input.Length % (uint)Vector128<byte>.Count);
            ref byte inputRef = ref MemoryMarshal.GetReference(input);
            for (int i = 0; i < vectorLength; i += Vector128<byte>.Count)
            {
                ref Vector128<byte> state128 = ref Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref stateRef, i));
                Vector128<byte> input128 = Unsafe.As<byte, Vector128<byte>>(ref Unsafe.Add(ref inputRef, i));
                state128 = Vector128.Xor(state128, input128);
            }

            if (input.Length == vectorLength) return;

            input = input[vectorLength..];
            stateRef = ref Unsafe.Add(ref stateRef, vectorLength);
        }

        // As 25 longs in state, 1 more to process after the vector sizes
        if (input.Length >= sizeof(ulong))
        {
            int ulongLength = input.Length - (int)((uint)input.Length % sizeof(ulong));
            ref byte inputRef = ref MemoryMarshal.GetReference(input);
            int i = 0;
            // Unrolled by four: this is the whole absorb on targets without vector acceleration, and
            // at one lane per iteration the loop bookkeeping costs as much again as the XOR itself.
            for (; i <= ulongLength - 4 * sizeof(ulong); i += 4 * sizeof(ulong))
            {
                ref ulong s0 = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stateRef, i));
                ref byte in0 = ref Unsafe.Add(ref inputRef, i);
                // Explicit read-xor-write: a compound assignment captures the element address in a
                // temp (lvalue-once), which blocks base+offset folding into the loads and stores.
                s0 = s0 ^ Unsafe.ReadUnaligned<ulong>(ref in0);
                Unsafe.Add(ref s0, 1) = Unsafe.Add(ref s0, 1) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref in0, sizeof(ulong)));
                Unsafe.Add(ref s0, 2) = Unsafe.Add(ref s0, 2) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref in0, 2 * sizeof(ulong)));
                Unsafe.Add(ref s0, 3) = Unsafe.Add(ref s0, 3) ^ Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref in0, 3 * sizeof(ulong)));
            }

            for (; i < ulongLength; i += sizeof(ulong))
            {
                ref ulong state64 = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stateRef, i));
                ulong input64 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref inputRef, i));
                state64 ^= input64;
            }

            // Should exit here for 25 longs
            if (input.Length == ulongLength) return;

            input = input[ulongLength..];
            stateRef = ref Unsafe.Add(ref stateRef, ulongLength);
        }

        ref byte tail = ref MemoryMarshal.GetReference(input);
        nuint remaining = (nuint)input.Length;
        // Fewer than eight bytes remain; use 4/2/1-byte chunks without reading beyond the input.
        if (remaining >= sizeof(uint))
        {
            Unsafe.WriteUnaligned(ref stateRef, Unsafe.ReadUnaligned<uint>(ref stateRef) ^ Unsafe.ReadUnaligned<uint>(ref tail));
            stateRef = ref Unsafe.Add(ref stateRef, sizeof(uint));
            tail = ref Unsafe.Add(ref tail, sizeof(uint));
            remaining -= sizeof(uint);
        }
        if (remaining >= sizeof(ushort))
        {
            Unsafe.WriteUnaligned(ref stateRef, (ushort)(Unsafe.ReadUnaligned<ushort>(ref stateRef) ^ Unsafe.ReadUnaligned<ushort>(ref tail)));
            stateRef = ref Unsafe.Add(ref stateRef, sizeof(ushort));
            tail = ref Unsafe.Add(ref tail, sizeof(ushort));
            remaining -= sizeof(ushort);
        }
        if (remaining != 0)
        {
            stateRef ^= tail;
        }
    }

    [DoesNotReturn]
    private static void ThrowHashingComplete() => throw new CryptographicException("Keccak hash is complete.");

    [DoesNotReturn]
    private static void ThrowInvalidHashSize(string paramName, int size) => throw new ArgumentOutOfRangeException(
        paramName, size, $"Keccak hash size must be between 1 and {MAX_HASH_SIZE}.");

    [DoesNotReturn]
    private static void ThrowOutputWiderThanRate(string paramName, int length, int roundSize) => throw new ArgumentOutOfRangeException(
        paramName, length, $"A single squeeze cannot serve more than the {roundSize}-byte rate.");

    [InlineArray(STATE_LANES)]
    private struct KeccakState
    {
        private ulong _lane0;
    }

    private static class Pool
    {
        private const int MaxPooledPerThread = 4;
        [ThreadStatic]
        private static Queue<byte[]>? s_remainderCache;

        public static byte[] RentRemainder() => s_remainderCache?.TryDequeue(out byte[]? remainder)
            ?? false ? remainder : new byte[STATE_SIZE];

        public static void ReturnRemainder(ref byte[] remainder)
        {
            if (remainder.Length == 0)
                return;

            Queue<byte[]> cache = (s_remainderCache ??= new());

            if (cache.Count <= MaxPooledPerThread)
            {
                remainder.AsSpan().Clear();
                cache.Enqueue(remainder);
            }

            remainder = [];
        }

        [ThreadStatic]
        private static Queue<ulong[]>? s_stateCache;

        public static ulong[] RentState() => s_stateCache?.TryDequeue(out ulong[]? state)
            ?? false ? state : new ulong[STATE_SIZE / sizeof(ulong)];

        public static void ReturnState(ref ulong[] state)
        {
            if (state.Length == 0)
                return;

            Queue<ulong[]> cache = (s_stateCache ??= new());

            if (cache.Count <= MaxPooledPerThread)
            {
                state.AsSpan().Clear();
                cache.Enqueue(state);
            }

            state = [];
        }
    }
}
