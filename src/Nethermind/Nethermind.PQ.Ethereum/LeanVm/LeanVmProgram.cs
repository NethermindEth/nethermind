using System.IO.Compression;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>
/// A leanISA program in the compact form this library ships it in, and its stacked bytecode (<c>isa/src/program.rs</c>'s
/// <c>encode</c>; <c>instructionSlots</c> of <c>formal/Statement/LeanIsa.lean</c>).
/// </summary>
/// <remarks>
/// The compact form, written by <c>benchmarks/native/leanvm_bench.rs</c>: the instruction count as an LEB128 varint,
/// then each instruction as a tag byte (the opcode in bits 0 to 2, its flags from bit 3) and its offsets and
/// immediates as LEB128 varints, in the order of its bytecode tuple. An instruction's sixteen slots are three zeros
/// (the bus tuple's tag, pc and count), the opcode <c>g^op</c>, its offsets as powers of g, a SET's immediate as its
/// two limbs, and its flags as 0 or 1; unused slots are zero.
/// </remarks>
internal sealed class LeanVmProgram
{
    private const int OpcodeSlot = 3;
    private const int Operands = 12;

    // Instruction pc's slots 3 to 15 are _slots[13 pc .. 13 pc + 13].
    private readonly ulong[] _slots;

    public int Count { get; }

    private LeanVmProgram(int count, ulong[] slots)
    {
        Count = count;
        _slots = slots;
    }

    /// <summary>Decodes the compact form; null unless the bytes are exactly a power-of-two count of instructions.</summary>
    public static LeanVmProgram? Decode(ReadOnlySpan<byte> bytes)
    {
        int offset = 0;
        if (!Varint(bytes, ref offset, out ulong count) || count == 0 || (count & (count - 1)) != 0 || count > 1UL << 24) return null;
        ulong[] slots = new ulong[(int)count * (1 + Operands)];
        for (int pc = 0; pc < (int)count; pc++)
        {
            if (offset >= bytes.Length) return null;
            byte tag = bytes[offset++];
            int opcode = tag & 7, flags = tag >> 3;
            Span<ulong> tuple = slots.AsSpan(pc * (1 + Operands), 1 + Operands);
            tuple[0] = GPow((uint)opcode);
            int offsets = opcode switch
            {
                Layout.OpXor or Layout.OpMul or Layout.OpJump or Layout.OpDeref => 3,
                Layout.OpSet => 1,
                Layout.OpKeccak => 8,
                _ => -1,
            };
            if (offsets < 0) return null;
            for (int i = 0; i < offsets; i++)
            {
                if (!Varint(bytes, ref offset, out ulong value) || value > uint.MaxValue) return null;
                tuple[1 + i] = GPow((uint)value);
            }
            switch (opcode)
            {
                case Layout.OpSet:
                    if (flags != 0 || !Varint(bytes, ref offset, out tuple[2]) || !Varint(bytes, ref offset, out tuple[3])) return null;
                    break;
                case Layout.OpDeref:
                    // Cell, Pc or Fp: the flags (f_pc, f_fp) are (0, 0), (1, 0) or (0, 1).
                    if (flags > 2) return null;
                    tuple[4] = flags == 1 ? 1UL : 0;
                    tuple[5] = flags == 2 ? 1UL : 0;
                    break;
                case Layout.OpKeccak:
                    // in_odd, out_odd, then out_cells: one, two or all thirteen, as the flags (out_two, out_all).
                    int cells = flags >> 2;
                    if (cells > 2 || flags >> 4 != 0) return null;
                    tuple[9] = (ulong)(flags & 1);
                    tuple[10] = (ulong)((flags >> 1) & 1);
                    tuple[11] = cells != 0 ? 1UL : 0;
                    tuple[12] = cells == 2 ? 1UL : 0;
                    break;
                default:
                    if (flags != 0) return null;
                    break;
            }
        }
        return offset == bytes.Length ? new LeanVmProgram((int)count, slots) : null;
    }

    /// <summary>The stacked bytecode's value at <paramref name="index"/>: slot <c>index / n</c> of instruction
    /// <c>index mod n</c>.</summary>
    public ulong StackedWord(int index)
    {
        int slot = index / Count, pc = index % Count;
        return slot < OpcodeSlot ? 0 : _slots[pc * (1 + Operands) + slot - OpcodeSlot];
    }

    /// <summary>The program's stacked bytecode, prepared; null if it is not the encoding of a program.</summary>
    public LeanVmBytecode? ToBytecode() => LeanVmBytecode.Create(Count << Layout.BusBits, StackedWord);

    public static byte[] Decompress(Stream compressed)
    {
        using BrotliStream brotli = new(compressed, CompressionMode.Decompress);
        using MemoryStream output = new();
        brotli.CopyTo(output);
        return output.ToArray();
    }

    private static bool Varint(ReadOnlySpan<byte> bytes, ref int offset, out ulong value)
    {
        value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (offset >= bytes.Length) return false;
            byte b = bytes[offset++];
            if (shift == 63 && b > 1) return false;
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return true;
        }
        return false;
    }

    private static readonly K[] GPowLow = BuildPowers(new K(2));
    private static readonly K[] GPowHigh = BuildPowers(GPowLow[^1] * new K(2));

    private static K[] BuildPowers(K step)
    {
        K[] powers = new K[1 << 16];
        powers[0] = new K(1);
        for (int i = 1; i < powers.Length; i++) powers[i] = powers[i - 1] * step;
        return powers;
    }

    /// <summary><c>g^e</c> as a word of K, from two tables of 2^16 powers, <c>e = hi 2^16 + lo</c>.</summary>
    public static ulong GPow(uint e) => e >> 16 == 0 ? GPowLow[e].Value : (GPowLow[e & 0xFFFF] * GPowHigh[e >> 16]).Value;
}
