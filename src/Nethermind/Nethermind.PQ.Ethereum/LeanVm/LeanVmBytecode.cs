// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// The stacked bytecode multilinear of a program, prepared to be evaluated, and the Fiat-Shamir IV it gives every
/// transcript (<c>bytecode.rs</c>; the encoding is <c>instructionSlots</c> of <c>formal/Spec/LeanIsa.lean</c>).
/// </summary>
/// <remarks>
/// The multilinear is fixed while the points vary, so its values on the hypercube are grouped once: cut into blocks of
/// <c>2^14</c> consecutive ones, and within a block, every distinct nonzero value with the positions where it occurs.
/// An evaluation then sums the low coordinates' eq weights over a value's positions and multiplies once per value.
/// </remarks>
internal sealed class LeanVmBytecode
{
    private const int BlockLog = 14;
    private const int BlockSize = 1 << BlockLog;

    // Block b's groups are _blockGroups[b] .. _blockGroups[b + 1]; group g's value is _values[g] and its positions
    // _positions[_groupStarts[g] .. _groupStarts[g + 1]].
    private readonly int[] _blockGroups;
    private readonly ulong[] _values;
    private readonly int[] _groupStarts;
    private readonly ushort[] _positions;

    /// <summary>The number of values, <c>2^(log instructions + 4)</c>.</summary>
    public int Length { get; }

    /// <summary>The value at index 0: the stacked bytecode at the all-zeros point.</summary>
    public ulong FirstWord { get; }

    /// <summary>Keccak-256 of the tag <c>leanvm-v1</c> and the values, little-endian.</summary>
    public Digest FiatShamirIv { get; }

    private LeanVmBytecode(int length, ulong firstWord, Digest iv, int[] blockGroups, ulong[] values, int[] groupStarts, ushort[] positions)
    {
        Length = length;
        FirstWord = firstWord;
        FiatShamirIv = iv;
        _blockGroups = blockGroups;
        _values = values;
        _groupStarts = groupStarts;
        _positions = positions;
    }

    /// <summary>From the multilinear's values on the hypercube, LSB-first; null unless they are the encoding of a
    /// program (<c>is_valid_encoding_of_a_leanisa_program</c>).</summary>
    /// <param name="length">The number of values.</param>
    /// <param name="word">The value at an index; called once per index, in ascending order, and then in the check.</param>
    public static LeanVmBytecode? Create(int length, Func<int, ulong> word)
    {
        if (!IsValidEncoding(length, word)) return null;

        // The IV's preimage, the tag then every word, absorbed in whole blocks of the rate.
        KeccakSponge sponge = new(Keccak.Rate256, Keccak.KeccakSuffix);
        byte[] buffer = new byte[Keccak.Rate256 * 256];
        Layout.Tag.CopyTo(buffer);
        int filled = Layout.Tag.Length;

        int blocks = Math.Max(1, length / BlockSize);
        int[] blockGroups = new int[blocks + 1];
        List<ulong> values = [];
        List<int> groupStarts = [];
        List<ushort> positions = [];
        ulong[] blockWords = new ulong[Math.Min(length, BlockSize)];
        ushort[] blockPositions = new ushort[blockWords.Length];
        for (int block = 0; block < blocks; block++)
        {
            int count = 0;
            for (int position = 0; position < blockWords.Length; position++)
            {
                ulong value = word(block * BlockSize + position);
                BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(filled), value);
                filled += 8;
                if (filled > buffer.Length - 8)
                {
                    int whole = filled - filled % Keccak.Rate256;
                    sponge.Absorb(buffer.AsSpan(0, whole));
                    buffer.AsSpan(whole, filled - whole).CopyTo(buffer);
                    filled -= whole;
                }
                if (value == 0) continue;
                blockWords[count] = value;
                blockPositions[count] = (ushort)position;
                count++;
            }
            Array.Sort(blockWords, blockPositions, 0, count);
            blockGroups[block] = values.Count;
            for (int i = 0; i < count; i++)
            {
                if (i == 0 || blockWords[i] != blockWords[i - 1])
                {
                    values.Add(blockWords[i]);
                    groupStarts.Add(positions.Count);
                }
                positions.Add(blockPositions[i]);
            }
        }
        blockGroups[blocks] = values.Count;
        groupStarts.Add(positions.Count);
        sponge.Absorb(buffer.AsSpan(0, filled));
        Span<byte> iv = stackalloc byte[32];
        sponge.Squeeze(iv);
        return new LeanVmBytecode(length, word(0), Digest.FromBytes(iv), blockGroups, [.. values], [.. groupStarts], [.. positions]);
    }

    /// <summary>The multilinear at an LSB-first <paramref name="point"/>.</summary>
    public E Evaluate(ReadOnlySpan<E> point)
    {
        LeanVmRejection.Require(point.Length < 64 && (ulong)Length == 1UL << point.Length, LeanVmVerifierError.MultilinearSize);
        int lowCount = Math.Min(point.Length, BlockLog);
        // 2^14 weights, 384 KiB: rented, as every proof evaluates the program at least once.
        E[] lowWeights = ArrayPool<E>.Shared.Rent(1 << lowCount);
        Multilinear.EqKernel(point[..lowCount], lowWeights);
        E[] highWeights = Multilinear.EqKernel(point[lowCount..]);
        E result = E.Zero;
        for (int block = 0; block < highWeights.Length; block++)
        {
            E blockValue = E.Zero;
            for (int group = _blockGroups[block]; group < _blockGroups[block + 1]; group++)
            {
                E sum = E.Zero;
                for (int i = _groupStarts[group]; i < _groupStarts[group + 1]; i++) sum += lowWeights[_positions[i]];
                blockValue += sum * new K(_values[group]);
            }
            result += highWeights[block] * blockValue;
        }
        ArrayPool<E>.Shared.Return(lowWeights);
        return result;
    }

    /// <summary>Whether the values encode a program: every instruction's sixteen slots, slot s of instruction pc at
    /// <c>s n + pc</c>, are zero but for the opcode <c>g^op</c> and the operands its opcode has.</summary>
    private static bool IsValidEncoding(int length, Func<int, ulong> word)
    {
        int n = length >> Layout.BusBits;
        if (n <= 0 || (n & (n - 1)) != 0 || length != n << Layout.BusBits || n > 1 << Layout.MaxLogBytecode) return false;
        for (int pc = 0; pc < n; pc++)
        {
            ulong Slot(int s) => word(s * n + pc);
            bool ZeroFrom(int first)
            {
                for (int s = first; s < 1 << Layout.BusBits; s++)
                    if (Slot(s) != 0) return false;
                return true;
            }
            if (Slot(0) != 0 || Slot(1) != 0 || Slot(2) != 0) return false;
            ulong opcode = Slot(3);
            bool valid = opcode switch
            {
                1UL << Layout.OpDeref => (Slot(7), Slot(8)) is (0, 0) or (1, 0) or (0, 1) && ZeroFrom(9),
                1UL << Layout.OpKeccak => ValidKeccakFlags(Slot(14)) && ZeroFrom(15),
                1UL << Layout.OpSet => ZeroFrom(8),
                1UL << Layout.OpXor or 1UL << Layout.OpMul or 1UL << Layout.OpJump => ZeroFrom(7),
                _ => false,
            };
            if (!valid) return false;
        }
        return true;
    }

    private static bool ValidKeccakFlags(ulong word) =>
        word < 1 << 13 && System.Numerics.BitOperations.IsPow2(word >> 3)
        && ((word & 2) == 0 || (word & 8) != 0) && (word & 5) != 5;
}
