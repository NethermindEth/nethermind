// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Logging;
using static Nethermind.Evm.Instruction;

namespace Nethermind.Evm.CodeAnalysis;

using LookupTable = (Vector128<byte>, Vector128<byte>, Vector128<byte>, Vector128<byte>);

/// <summary>One dispatch byte per original code byte. Immediates and observable code stay in <see cref="CodeInfo"/>.</summary>
internal sealed class BasicBlockProgram(int bodySetId, byte[] dispatch)
{
    public const int MaxCodeLength = 32_768;
    public const int SelectorBytes = 11;
    public const int SelectorOps = 5;
    public const ulong SelectorGas = 4 * GasCostOf.VeryLow + GasCostOf.JumpI;

    internal enum Operation : byte
    {
        Ordinary, Decode,
        Selector, ThreeSelectors, SelectorPivot, ReadSelector,
        Jump, JumpIf, DiscardJump, SwapSLoad,
        Return1, Return2, Return3, Return4, ReturnZero, ReturnConstant, ReturnAfterPop,
        Call, CallDup, CallZeroDup, CallConstantDup, AddJump,
        JumpIfZero, DupJumpIf, DupJumpIfZero,
        Lt, NotLt, DupLt, DupNotLt, DupDupLt, DupDupNotLt,
        Gt, NotGt, DupGt, DupNotGt, DupDupGt, DupDupNotGt,
        Eq, NotEq, DupEq, DupNotEq,
        Mask160, And160, DupAnd160, Mask64, And64, DupAnd64, Literal160, LiteralDup160, Literal64,
        PushAdd, PushDupAdd, DupAdd, DupDupAdd, PushPush, PushDup, ImmediateKeccak,
        Push0MLoad, Push1MLoad, Push2MLoad, Push0MStore, Push1MStore, Push2MStore,
        DupDup, SwapDup, DupSwap, DupSwapPop, Reverse,
        Pop2, Pop3, Pop4, Pop5, SwapPop, SwapPop2, SwapPop3, SwapPop4, SwapPop5,
        SwapSwap, SwapSwapPop, SwapSwapPop2, SwapSwapPop3,
        PushShl, PushShr,
        Push2Jump, Push2JumpIf, Push2, CheckedMultiply, CheckedArrayLoad,
        CopyLoop, ReplaceSum, DupMStore, DupLoad, PushSLoad,
        Count
    }

    private static readonly byte[] _slots = new byte[(int)Operation.Count];
    private static readonly byte[] _initial = new byte[256];
    private static readonly bool[] _private = new bool[256];
    private static readonly Vector256<byte> _decodeMask;

    // OpcodeBodySet instances are immutable and interned. A concurrent fork change only repeats validation.
    private static volatile OpcodeBodySet? _validatedBodies;
    private static int _slotErrorLogged;

    public int BodySetId { get; } = bodySetId;
    public byte[] Dispatch { get; } = dispatch;
    internal int OtherForkOpCodes;

    internal static bool IsPrivate(byte opcode) => _private[opcode];

    internal static int AssignSlots(ReadOnlySpan<Instruction> instructions, Span<byte> slots)
    {
        Span<bool> assigned = stackalloc bool[256];
        assigned.Clear();
        foreach (Instruction instruction in instructions) assigned[(byte)instruction] = true;
        int slot = (int)Operation.Decode;
        slots[slot++] = (byte)INVALID;
        // EIP-7979 bypasses the runner. ValidateSlots also requires all three bytes to be undefined.
        for (int i = 1; i < assigned.Length && slot < slots.Length; i++)
            if (!assigned[i] || (Instruction)i is CALLSUB or CALLDEST or RETURNSUB) slots[slot++] = (byte)i;

        // DecodeBlock forwards each raw byte to its fork's terminating handler. Reserve REVERT last.
        if (slot < slots.Length && assigned[(byte)APPROVE]) slots[slot++] = (byte)APPROVE;
        if (slot < slots.Length && assigned[(byte)REVERT]) slots[slot++] = (byte)REVERT;
        return slot;
    }

    static BasicBlockProgram()
    {
        int slot = AssignSlots(Enum.GetValues<Instruction>(), _slots);
        for (int i = 0; i < _initial.Length; i++)
            _initial[i] = (Instruction)i is LT or GT or EQ or ISZERO or POP or PUSH0 or PUSH1 or PUSH2 or PUSH8 or PUSH20
                or >= DUP1 and <= SWAP16 ? Slot(Operation.Decode) : (byte)i;
        for (int i = (int)Operation.Decode; i < slot; i++)
        {
            _private[_slots[i]] = true;
            _initial[_slots[i]] = Slot(Operation.Decode);
        }
        if (Avx2.IsSupported) _decodeMask = CreateDecodeMask();
    }

    // Each 128-byte half has one mask per low nibble. The high nibble selects a bit within that half.
    private static Vector256<byte> CreateDecodeMask()
    {
        Span<byte> masks = stackalloc byte[32];
        masks.Clear();
        for (int op = 0; op < _initial.Length; op++)
        {
            if (_initial[op] == Slot(Operation.Decode))
                masks[(op & 15) + (op >> 7) * 16] |= (byte)(1 << ((op >> 4) & 7));
        }
        return Vector256.LoadUnsafe(ref MemoryMarshal.GetReference(masks));
    }

    internal static byte Slot(Operation operation) => _slots[(int)operation];

    private static bool ValidateSlots(OpcodeBodySet bodies)
    {
        if (ReferenceEquals(_validatedBodies, bodies)) return true;
        if (!VirtualMachine<EthereumGasPolicy>.IsInvalidOpcode(bodies[INVALID])) return RejectSlot(bodies, (int)Operation.Decode);
        for (int i = (int)Operation.Decode + 1; i < _slots.Length; i++)
        {
            Instruction opcode = (Instruction)_slots[i];
            OpcodeBody body = bodies[opcode];
            if (opcode == APPROVE && VirtualMachine<EthereumGasPolicy>.IsApproveOpcode(body)) continue;
            if (opcode == REVERT && VirtualMachine<EthereumGasPolicy>.IsRevertOpcode(body)) continue;
            if (opcode == STOP || body is not { IsDefined: false, Flow: OpcodeFlow.Terminates })
                return RejectSlot(bodies, i);
        }

        _validatedBodies = bodies;
        return true;
    }

    private static bool RejectSlot(OpcodeBodySet bodies, int index)
    {
        if (Volatile.Read(ref _slotErrorLogged) != 0) return false;

        ILogger logger = Static.LogManager.GetClassLogger<BasicBlockProgram>();
        if (logger.IsError && Interlocked.Exchange(ref _slotErrorLogged, 1) == 0)
        {
            byte slot = _slots[index];
            if (slot == 0)
                logger.Error($"No private EVM dispatch byte is available for {(Operation)index}. Falling back to ordinary dispatch.");
            else
                logger.Error($"EVM opcode 0x{slot:x2} conflicts with {(Operation)index} in body set {bodies.Id}. Falling back to ordinary dispatch.");
        }

        return false;
    }

    public static BasicBlockProgram Build(CodeInfo info, OpcodeBodySet bodies, int start)
    {
        if (bodies.UsesCallDestinations || info.CodeLength > MaxCodeLength || (uint)start >= (uint)info.CodeLength || !ValidateSlots(bodies))
            return new(bodies.Id, []);

        ReadOnlySpan<byte> code = info.CodeSpan;
        byte[] dispatch = CodeInfo.CreateExecutionBuffer(code.Length);
        int offset = 0;
        if (Avx512Vbmi.IsSupported && code.Length >= Vector512<byte>.Count)
            offset = SeedVbmi(code, dispatch);
        else if (AdvSimd.Arm64.IsSupported && code.Length >= 64)
            offset = SeedArm64(code, dispatch);
        else if (Avx2.IsSupported && code.Length >= Vector256<byte>.Count)
            offset = SeedAvx2(code, dispatch);

        for (int i = offset; i < code.Length; i++) dispatch[i] = _initial[code[i]];
        return new(bodies.Id, dispatch);
    }

    // Each permutation covers seven bits of the opcode. The sign bit selects the half of the map.
    private static int SeedVbmi(ReadOnlySpan<byte> code, byte[] dispatch)
    {
        ref byte source = ref MemoryMarshal.GetReference(code);
        ref byte target = ref MemoryMarshal.GetArrayDataReference(dispatch);
        ref byte table = ref MemoryMarshal.GetArrayDataReference(_initial);
        Vector512<byte> a = Vector512.LoadUnsafe(ref table);
        Vector512<byte> b = Vector512.LoadUnsafe(ref table, 64);
        Vector512<byte> c = Vector512.LoadUnsafe(ref table, 128);
        Vector512<byte> d = Vector512.LoadUnsafe(ref table, 192);

        int offset = 0;
        for (; offset <= code.Length - Vector512<byte>.Count; offset += Vector512<byte>.Count)
        {
            Vector512<byte> raw = Vector512.LoadUnsafe(ref source, (nuint)offset);
            Vector512<byte> lower = Avx512Vbmi.PermuteVar64x8x2(a, raw, b);
            Vector512<byte> upper = Avx512Vbmi.PermuteVar64x8x2(c, raw, d);
            Avx512BW.BlendVariable(lower, upper, raw).StoreUnsafe(ref target, (nuint)offset);
        }
        return offset;
    }

    private static int SeedAvx2(ReadOnlySpan<byte> code, byte[] dispatch)
    {
        ref byte source = ref MemoryMarshal.GetReference(code);
        ref byte target = ref MemoryMarshal.GetArrayDataReference(dispatch);
        Vector256<byte> decodeLow = Vector256.Create(_decodeMask.GetLower());
        Vector256<byte> decodeHigh = Vector256.Create(_decodeMask.GetUpper());
        Vector256<byte> weights = Vector256.Create(0x8040201008040201UL).AsByte();
        Vector256<byte> decode = Vector256.Create(Slot(Operation.Decode));
        int i = 0;
        for (; i <= code.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
        {
            Vector256<byte> raw = Vector256.LoadUnsafe(ref source, (nuint)i);
            Vector256<byte> bit = Avx2.Shuffle(weights, (raw.AsUInt16() >> 4).AsByte() & Vector256.Create((byte)7));
            // VPSHUFB zeroes lanes with the top bit set, selecting exactly one half per byte.
            Vector256<byte> high = raw ^ Vector256.Create((byte)128);
            Vector256<byte> candidates = Avx2.Shuffle(decodeLow, raw) | Avx2.Shuffle(decodeHigh, high);
            Avx2.BlendVariable(decode, raw, Vector256.Equals(candidates & bit, Vector256<byte>.Zero))
                .StoreUnsafe(ref target, (nuint)i);
        }
        return i;
    }

    // Each lookup covers a quarter of the initial map. Subtracting its base wraps other indices out of range.
    private static int SeedArm64(ReadOnlySpan<byte> code, byte[] dispatch)
    {
        ref byte source = ref MemoryMarshal.GetReference(code);
        ref byte target = ref MemoryMarshal.GetArrayDataReference(dispatch);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static LookupTable LoadTable(nuint offset)
        {
            ref byte table = ref MemoryMarshal.GetArrayDataReference(_initial);
            return (Vector128.LoadUnsafe(ref table, offset), Vector128.LoadUnsafe(ref table, offset + 16),
                Vector128.LoadUnsafe(ref table, offset + 32), Vector128.LoadUnsafe(ref table, offset + 48));
        }

        LookupTable a = LoadTable(0);
        LookupTable b = LoadTable(64);
        LookupTable c = LoadTable(128);
        LookupTable d = LoadTable(192);

        int offset = 0;
        for (; offset <= code.Length - Vector128<byte>.Count; offset += Vector128<byte>.Count)
        {
            Vector128<byte> raw = Vector128.LoadUnsafe(ref source, (nuint)offset);
            Vector128<byte> mapped = AdvSimd.Arm64.VectorTableLookup(a, raw);
            mapped = AdvSimd.Arm64.VectorTableLookupExtension(mapped, b, raw - Vector128.Create((byte)64));
            mapped = AdvSimd.Arm64.VectorTableLookupExtension(mapped, c, raw - Vector128.Create((byte)128));
            mapped = AdvSimd.Arm64.VectorTableLookupExtension(mapped, d, raw - Vector128.Create((byte)192));
            mapped.StoreUnsafe(ref target, (nuint)offset);
        }
        return offset;
    }

    /// <summary>Decodes only the instruction at the current PC. Independent entrances into a sequence retain their own slots.</summary>
    internal static Operation Decode(ReadOnlySpan<byte> source, int pc, OpcodeBodySet bodies, long[] destinations)
    {
        ReadOnlySpan<byte> bytes = source[pc..];
        if (bytes.Length < 2) return Operation.Ordinary;
        ReadOnlySpan<Instruction> instructions = MemoryMarshal.Cast<byte, Instruction>(source);
        ReadOnlySpan<Instruction> code = instructions[pc..];
        return code[0] switch
        {
            >= DUP1 and <= DUP16 when code is [_, >= DUP2 and <= DUP16, DUP2, MLOAD, DUP2, LT, PUSH2, _, _, JUMPI, ..]
                && IsArrayTarget(instructions, code[7..], destinations) => Operation.CheckedArrayLoad,
            DUP4 when IsCopyLoop(code, pc, destinations) => Operation.CopyLoop,
            >= DUP1 and <= DUP16 when code[1] == MSTORE => Operation.DupMStore,
            >= DUP1 and <= DUP16 when code[1] is MLOAD or CALLDATALOAD => Operation.DupLoad,
            >= DUP1 and <= DUP16 => Duplicate(code, destinations),
            SWAP1 when code is [SWAP1, SLOAD, SWAP1, ..] && VirtualMachine<EthereumGasPolicy>.IsStandardSLoad(bodies[SLOAD]) => Operation.SwapSLoad,
            POP or >= SWAP1 and <= SWAP16 => Shuffle(code),
            PUSH0 when bodies[PUSH0].IsDefined => PushConstant(code, bodies, destinations),
            PUSH1 => PushConstant(code, bodies, destinations),
            PUSH2 when code.Length >= 3 => code[3..] switch
            {
                [MLOAD, ..] => Operation.Push2MLoad,
                [MSTORE, ..] => Operation.Push2MStore,
                // Invalid jumps must retain the fused PUSH2 handler's fault PC and stack.
                [JUMP, ..] => IsTarget(code[1..], destinations) ? Operation.Push2Jump : Operation.Ordinary,
                [JUMPI, ..] => IsTarget(code[1..], destinations) ? Operation.Push2JumpIf : Operation.Ordinary,
                [POP, ..] => DiscardJump(code[4..], destinations, Operation.Push2),
                [PUSH2, _, _, JUMP, ..] when IsTarget(code[4..], destinations) => Operation.Call,
                [>= DUP1 and <= DUP16, PUSH2, _, _, JUMP, ..] when IsTarget(code[5..], destinations) => Operation.CallDup,
                _ => Operation.Push2
            },
            LT or GT or EQ or ISZERO => Conditional(code, 0, destinations),
            PUSH20 when code.Length >= 22 && !bytes.Slice(1, 20).ContainsAnyExcept((byte)0xff) => code[21..] switch
            {
                [AND, ..] => Operation.Literal160,
                [>= DUP2 and <= DUP16, AND, ..] => Operation.LiteralDup160,
                _ => Operation.Ordinary
            },
            PUSH8 when code.Length >= 10 && code[9] == AND && !bytes.Slice(1, 8).ContainsAnyExcept((byte)0xff) => Operation.Literal64,
            _ => Operation.Ordinary
        };
    }

    private static bool IsCopyLoop(ReadOnlySpan<Instruction> code, int pc, long[] destinations)
    {
        if (code is not [DUP4, DUP2, LT, ISZERO, PUSH2, _, _, JUMPI, ..]) return false;

        int back = code[8..] switch
        {
            [DUP2, DUP2, ADD, MLOAD, DUP4, DUP3, ADD, MSTORE,
                PUSH1, (Instruction)EvmStack.WordSize, ADD, PUSH2, _, _, JUMP, ..] => 20,
            [DUP1, DUP3, ADD, MLOAD, DUP2, DUP5, ADD, MSTORE,
                PUSH1, (Instruction)EvmStack.WordSize, DUP2, ADD, SWAP1, POP, PUSH2, _, _, JUMP, ..] => 23,
            _ => 0
        };
        return back != 0 && BinaryPrimitives.ReadUInt16BigEndian(MemoryMarshal.AsBytes(code[back..])) + 1 == pc
            && JumpDestinationAnalyzer.IsJumpDestination(destinations, pc - 1) && IsTarget(code[5..], destinations);
    }

    private static bool IsArrayTarget(ReadOnlySpan<Instruction> source, ReadOnlySpan<Instruction> operand, long[] destinations)
    {
        int target = BinaryPrimitives.ReadUInt16BigEndian(MemoryMarshal.AsBytes(operand));
        return target < source.Length && JumpDestinationAnalyzer.IsJumpDestination(destinations, target)
            && source[target..] is [JUMPDEST, PUSH1, (Instruction)EvmStack.WordSize, MUL, PUSH1, (Instruction)EvmStack.WordSize, ADD, ADD, MLOAD, ..];
    }

    private static bool IsTarget(ReadOnlySpan<Instruction> operand, long[] destinations) =>
        JumpDestinationAnalyzer.IsJumpDestination(destinations, BinaryPrimitives.ReadUInt16BigEndian(MemoryMarshal.AsBytes(operand)));

    private static bool IsSelector(ReadOnlySpan<Instruction> code, long[] destinations) =>
        code is [DUP1, PUSH4, _, _, _, _, EQ, PUSH2, _, _, JUMPI, ..] && IsTarget(code[8..], destinations);

    private static Operation Duplicate(ReadOnlySpan<Instruction> code, long[] destinations)
    {
        switch (code[1])
        {
            case ADD: return Operation.DupAdd;
            case >= SWAP1 and <= SWAP16:
                return code.Length >= 3 && code[2] == POP ? Operation.DupSwapPop : Operation.DupSwap;
            case >= DUP1 and <= DUP16:
                if (code[1] == DUP1 || code.Length < 3) return Operation.DupDup;
                if (code[2] == ADD) return Operation.DupDupAdd;
                if (code[2] == MUL && code[0] == DUP1 && code[1] == DUP3 &&
                    code[3..] is [DUP3, ISZERO, DUP3, DUP5, DUP4, DIV, EQ, OR, ..]
                        or [DUP2, ISZERO, DUP4, DUP4, DUP4, DIV, EQ, OR, ..]
                        or [DUP2, ISZERO, DUP3, DUP3, DIV, DUP5, EQ, OR, ..])
                    return Operation.CheckedMultiply;
                if (code[2] is LT or GT)
                {
                    Operation branch = Conditional(code[2..], 2, destinations);
                    if (branch != Operation.Ordinary) return branch;
                }
                return Operation.DupDup;
            case PUSH4:
                if (code is not [DUP1, PUSH4, _, _, _, _, EQ or GT, PUSH2, _, _, JUMPI, ..] || !IsTarget(code[8..], destinations))
                    return Operation.Ordinary;
                if (code[6] == GT) return Operation.SelectorPivot;
                return code.Length >= 3 * SelectorBytes && IsSelector(code[SelectorBytes..], destinations)
                    && IsSelector(code[(2 * SelectorBytes)..], destinations) ? Operation.ThreeSelectors : Operation.Selector;
            case LT or GT or EQ or ISZERO or PUSH2: return Conditional(code[1..], 1, destinations);
            default: return Operation.Ordinary;
        }
    }

    private static Operation Conditional(ReadOnlySpan<Instruction> code, int dups, long[] destinations)
    {
        if (code.Length < 4) return Operation.Ordinary;
        Instruction test = code[0];
        bool isCompare = test is LT or GT or EQ;
        int next = isCompare ? 1 : 0;
        bool invert = code[next] == ISZERO;
        if (invert) next++;
        bool validTarget = code[next..] switch
        {
            [PUSH2, _, _, JUMPI, ..] => IsTarget(code[(next + 1)..], destinations),
            [PUSH1, _, JUMPI, ..] when dups == 0 && isCompare =>
                JumpDestinationAnalyzer.IsJumpDestination(destinations, (byte)code[next + 1]),
            _ => false
        };
        if (!validTarget) return Operation.Ordinary;

        // The comparison tags are paired by inversion, with a pair for each DUP count.
        byte offset = (byte)(2 * dups + (invert ? 1 : 0));
        return test switch
        {
            LT => Operation.Lt + offset,
            GT => Operation.Gt + offset,
            EQ => Operation.Eq + offset,
            ISZERO => dups == 0 ? Operation.JumpIfZero : Operation.DupJumpIfZero,
            _ => Operation.DupJumpIf
        };
    }

    private static Operation PushConstant(ReadOnlySpan<Instruction> code, OpcodeBodySet bodies, long[] destinations)
    {
        bool pushZero = code[0] == PUSH0;
        ReadOnlySpan<Instruction> next = code[(pushZero ? 1 : 2)..];
        switch (next)
        {
            case [SLOAD, ..] when !pushZero && VirtualMachine<EthereumGasPolicy>.IsStandardSLoad(bodies[SLOAD]):
                return Operation.PushSLoad;
            case [MLOAD, ..]: return pushZero ? Operation.Push0MLoad : Operation.Push1MLoad;
            case [MSTORE, ..]: return pushZero ? Operation.Push0MStore : Operation.Push1MStore;
            case [CALLDATALOAD, PUSH1, _, SHR, ..] when (pushZero || (byte)code[1] == 0) && (byte)next[2] == 224 && bodies[SHR].IsDefined:
                return Operation.ReadSelector;
            case [DUP2, SWAP1, POP, SWAP2, SWAP1, POP, JUMP, ..]:
                return pushZero ? Operation.ReturnZero : Operation.ReturnConstant;
            case [PUSH2, _, _, >= DUP1 and <= DUP16, PUSH2, _, _, JUMP, ..] when IsTarget(next[5..], destinations):
                return pushZero ? Operation.CallZeroDup : Operation.CallConstantDup;
        }

        if (pushZero || code.Length < 3) return Operation.Ordinary;
        switch (code[2])
        {
            case SHL when bodies[SHL].IsDefined: return Operation.PushShl;
            case SHR when bodies[SHR].IsDefined: return Operation.PushShr;
            case ADD:
                return code[3..] is [PUSH2, _, _, JUMP, ..] && IsTarget(code[4..], destinations) ? Operation.AddJump : Operation.PushAdd;
            case PUSH0 when (byte)code[1] is EvmStack.WordSize or (2 * EvmStack.WordSize)
                && bodies[PUSH0].IsDefined && code.Length >= 4 && code[3] == KECCAK256:
                return Operation.ImmediateKeccak;
            case SWAP1 when (byte)code[1] is EvmStack.WordSize or (2 * EvmStack.WordSize)
                && code.Length >= 4 && code[3] == KECCAK256:
                return Operation.ImmediateKeccak;
            case PUSH1:
                if (code.Length >= 5 && (byte)code[1] is EvmStack.WordSize or (2 * EvmStack.WordSize)
                    && code[4] == KECCAK256)
                    return Operation.ImmediateKeccak;
                if (code.Length >= 6 && (byte)code[3] is EvmStack.WordSize or (2 * EvmStack.WordSize)
                    && code[4] == SWAP1 && code[5] == KECCAK256)
                    return Operation.Ordinary;
                if (MemoryMarshal.AsBytes(code) is [_, 1, _, 1, (byte)PUSH1, 160 or 64, (byte)SHL, (byte)SUB, ..]
                    && bodies[SHL].IsDefined)
                {
                    Operation mask = (byte)code[5] == 160 ? Operation.Mask160 : Operation.Mask64;
                    return code[8..] switch { [AND, ..] => mask + 1, [>= DUP2 and <= DUP16, AND, ..] => mask + 2, _ => mask };
                }
                return Operation.PushPush;
            case JUMP:
                return JumpDestinationAnalyzer.IsJumpDestination(destinations, (byte)code[1]) ? Operation.Jump : Operation.Ordinary;
            case JUMPI:
                return JumpDestinationAnalyzer.IsJumpDestination(destinations, (byte)code[1]) ? Operation.JumpIf : Operation.Ordinary;
            case POP: return DiscardJump(code[3..], destinations, Operation.Ordinary);
            case DUP1 when code.Length == 3 || Duplicate(code[2..], destinations) == Operation.Ordinary:
                return Operation.PushDup;
            case >= DUP2 and <= DUP16:
                if (code is [_, _, _, ADD, >= SWAP1 and <= SWAP16, POP, ..]) return Operation.ReplaceSum;
                return code.Length > 3 && code[3] == ADD ? Operation.PushDupAdd : Operation.PushDup;
            default: return Operation.Ordinary;
        }
    }

    private static Operation DiscardJump(ReadOnlySpan<Instruction> code, long[] destinations, Operation fallback) => code switch
    {
        [PUSH1, _, JUMP, ..] when JumpDestinationAnalyzer.IsJumpDestination(destinations, (byte)code[1]) => Operation.DiscardJump,
        [PUSH2, _, _, JUMP, ..] when IsTarget(code[1..], destinations) => Operation.DiscardJump,
        _ => fallback
    };

    private static Operation Shuffle(ReadOnlySpan<Instruction> code)
    {
        Instruction first = code[0], second = code[1];
        if (first == POP)
            return second == POP ? Operation.Pop2 + ExtraPops(code, 5) : Operation.Ordinary;

        if (first <= SWAP4)
        {
            switch (code)
            {
                case [SWAP1, JUMP, ..]: return Operation.Return1;
                case [SWAP2, SWAP1, POP, JUMP, ..] or [SWAP1, POP, SWAP1, JUMP, ..]: return Operation.Return2;
                case [SWAP3, SWAP2, POP, POP, JUMP, ..]: return Operation.Return3;
                case [SWAP4, SWAP3, POP, POP, POP, JUMP, ..]: return Operation.Return4;
                case [SWAP1, POP, SWAP2, SWAP1, POP, JUMP, ..]: return Operation.ReturnAfterPop;
            }
        }
        if (second == POP) return Operation.SwapPop + ExtraPops(code, 6);
        if (second is >= SWAP1 and <= SWAP16)
        {
            if (first is SWAP1 or SWAP2 && first != second && second is SWAP1 or SWAP2 && code.Length > 2 && code[2] == first)
                return Operation.Reverse;
            return Operation.SwapSwap + ExtraPops(code, 5);
        }
        return second is >= DUP1 and <= DUP16 ? Operation.SwapDup : Operation.Ordinary;
    }

    private static byte ExtraPops(ReadOnlySpan<Instruction> code, int limit)
    {
        int count = 2;
        while (count < limit && count < code.Length && code[count] == POP) count++;
        return (byte)(count - 2);
    }
}
