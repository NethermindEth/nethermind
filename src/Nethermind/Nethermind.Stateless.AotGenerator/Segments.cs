// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;

namespace Nethermind.Stateless.AotGenerator;

/// <summary>An instruction of a code: its position, opcode, the immediate of a push and its length with it.</summary>
internal readonly record struct Op(int Pc, byte Opcode, BigInteger Immediate, int Length)
{
    public bool IsPush => Opcode is >= Opcodes.Push1 and <= Opcodes.Push32;
    public bool IsPushOrPush0 => Opcode is >= Opcodes.Push0 and <= Opcodes.Push32;
}

/// <summary>How a segment ends: falling into the next instruction, a jump to a constant, a conditional one, or a
/// jump to a computed destination.</summary>
internal enum SegmentEnd { Fall, Jump, JumpI, DynamicJump }

/// <summary>A path of instructions the generator compiles into one handler: a straight run, or a trace that goes on
/// across jumps.</summary>
/// <param name="Start">The position of the first instruction, where the handler is installed.</param>
/// <param name="Ops">The instructions, in the order the path runs them.</param>
/// <param name="Next">Where the path goes after its last instruction, unless that ends it by a jump.</param>
/// <param name="End">How the path ends.</param>
/// <param name="Follow">Per instruction: for a conditional jump inside the path, whether the path follows the jump
/// (<see langword="true"/>) or falls through; the other way leaves the handler.</param>
internal sealed record Segment(int Start, Op[] Ops, int Next, SegmentEnd End, bool[] Follow)
{
    public Segment(int start, Op[] ops, int next, SegmentEnd end) : this(start, ops, next, end, new bool[ops.Length]) { }

    /// <summary>The conditional jumps inside the path, each of which may leave it.</summary>
    public int Branches
    {
        get
        {
            int branches = 0;
            for (int i = 0, end = Ops.Length - (End is SegmentEnd.JumpI ? 1 : 0); i < end; i++)
            {
                if (Ops[i].Opcode == Opcodes.JumpI) branches++;
            }

            return branches;
        }
    }

    /// <summary>The positions a run on the path does not dispatch, though the interpreter alone may: every instruction
    /// after the first, and the JUMPDESTs that ways out of the handler land past.</summary>
    /// <remarks>Only a way out by falling through saves a JUMPDEST: the interpreter's jumps land past theirs too.</remarks>
    public IEnumerable<int> Undispatched(CodeMap map)
    {
        for (int i = 0; i < Ops.Length; i++)
        {
            Op op = Ops[i];
            if (i > 0) yield return op.Pc;
            if (op.Opcode == Opcodes.JumpI && Follow[i] && i < Ops.Length - 1 && map.LandsPast(op.Pc + 1)) yield return op.Pc + 1;
        }

        // A path cut off right after a jump it followed goes on where the interpreter's own jump lands.
        bool jumped = Ops.Length > 0 && (Ops[^1].Opcode == Opcodes.Jump || Follow[^1]);
        if (End == SegmentEnd.Fall && !jumped && map.LandsPast(Next)) yield return Next;
    }
}

/// <summary>A code parsed for tracing: its instructions, where each starts and its jump destinations.</summary>
internal sealed class CodeMap
{
    public CodeMap(byte[] code)
    {
        Code = code;
        Ops = Segments.Parse(code);
        Destinations = Segments.JumpDestinations(Ops);
        for (int i = 0; i < Ops.Length; i++) IndexOf[Ops[i].Pc] = i;
    }

    public byte[] Code { get; }
    public Op[] Ops { get; }
    public HashSet<int> Destinations { get; }
    public Dictionary<int, int> IndexOf { get; } = [];

    /// <summary>Whether a compiled handler that goes on at <paramref name="pc"/> lands on the instruction after it, as it
    /// is a JUMPDEST with one: the handler charges it, which saves dispatching it.</summary>
    public bool LandsPast(int pc) => Destinations.Contains(pc) && IndexOf.ContainsKey(pc + 1);
}

internal static class Opcodes
{
    public const byte Add = 0x01, Sub = 0x03, Lt = 0x10, Gt = 0x11, Slt = 0x12, Sgt = 0x13, Eq = 0x14, IsZero = 0x15,
        And = 0x16, Or = 0x17, Xor = 0x18, Not = 0x19, Shl = 0x1b, Shr = 0x1c, CallDataLoad = 0x35, CallDataSize = 0x36,
        Pop = 0x50, MLoad = 0x51, MStore = 0x52, Jump = 0x56, JumpI = 0x57, Gas = 0x5a, JumpDest = 0x5b, Push0 = 0x5f,
        Push1 = 0x60, Push2 = 0x61, Push32 = 0x7f, Dup1 = 0x80, Dup3 = 0x82, Dup16 = 0x8f, Swap1 = 0x90, Swap16 = 0x9f,
        DupN = 0xe6, SwapN = 0xe7, Exchange = 0xe8;

    /// <summary>The static gas of every opcode a segment can hold. The memory and calldata opcodes run compiled only
    /// where they expand nothing, so their static gas is all they cost.</summary>
    public static int StaticGas(byte opcode) => opcode switch
    {
        Pop => 2,
        JumpDest => 1,
        Push0 or CallDataSize => 2,
        Jump => 8,
        JumpI => 10,
        _ => 3
    };
}

internal static class Segments
{
    /// <summary>The longest run one handler takes: a longer one splits into several.</summary>
    public const int MaxOps = 48;

    /// <summary>The longest path one trace takes.</summary>
    public const int MaxTraceOps = 96;

    /// <summary>Follows the path from <paramref name="start"/>: across jumps to constant destinations, and across a
    /// conditional jump the way <paramref name="decide"/> says, given its position; where it says <see langword="null"/>
    /// the path ends with that jump. It ends before an instruction it cannot compile, one it has taken already, or
    /// after <paramref name="maxOps"/> instructions.</summary>
    public static Segment Trace(CodeMap map, int start, int maxOps, Func<int, bool?> decide)
    {
        byte[] code = map.Code;
        List<Op> ops = [];
        List<bool> follow = [];
        HashSet<int> visited = [];
        int pc = start;

        // The pushed constants on the stack, top last, as far as the path knows them: a jump whose destination one of
        // them is, such as the return from an internal function the path called, goes on like a jump after a push.
        List<BigInteger?> stack = [];
        BigInteger? Top() => stack.Count > 0 ? stack[^1] : null;
        void Pop(int n)
        {
            for (int i = 0; i < n; i++)
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
            }
        }

        Segment Close(int next, SegmentEnd end) => new(start, ops.ToArray(), next, end, follow.ToArray());

        while (true)
        {
            if (!map.IndexOf.TryGetValue(pc, out int index)) return Close(pc, SegmentEnd.Fall);
            Op op = map.Ops[index];
            if (ops.Count >= maxOps || !visited.Add(pc)) return Close(pc, SegmentEnd.Fall);
            Op? previous = ops.Count > 0 ? ops[^1] : null;

            // The interpreter fuses PUSH2 GAS LT PUSH1 JUMPI, a gas-guarded loop test, already.
            if (op.Opcode == Opcodes.Push2 && op.Pc + 3 < code.Length && code[op.Pc + 3] == Opcodes.Gas) return Close(pc, SegmentEnd.Fall);

            if (IsSimple(op.Opcode) || (op.Opcode is Opcodes.Shl or Opcodes.Shr && previous is { IsPushOrPush0: true }))
            {
                ops.Add(op);
                follow.Add(false);
                pc += op.Length;
                Track(stack, op);
                continue;
            }

            BigInteger? known = Top();
            if (op.Opcode is Opcodes.Jump or Opcodes.JumpI && known is { } target && target <= int.MaxValue && map.Destinations.Contains((int)target))
            {
                int destination = (int)target;
                Pop(op.Opcode == Opcodes.Jump ? 1 : 2);
                ops.Add(op);
                follow.Add(false);
                if (op.Opcode == Opcodes.Jump)
                {
                    pc = destination;
                    continue;
                }

                bool? taken = decide(op.Pc);
                if (taken is null) return Close(op.Pc + 1, SegmentEnd.JumpI);
                follow[^1] = taken.Value;
                pc = taken.Value ? destination : op.Pc + 1;
                continue;
            }

            if (op.Opcode == Opcodes.Jump && known is null)
            {
                ops.Add(op);
                follow.Add(false);
                return Close(op.Pc + 1, SegmentEnd.DynamicJump);
            }

            return Close(pc, SegmentEnd.Fall);
        }
    }

    /// <summary>Applies to <paramref name="stack"/> what a simple instruction does to the constants on it: pushes,
    /// copies and swaps them, and leaves an unknown value where it computes one.</summary>
    private static void Track(List<BigInteger?> stack, Op op)
    {
        void Ensure(int n)
        {
            while (stack.Count < n) stack.Insert(0, null);
        }

        void Replace(int pops, int pushes)
        {
            Ensure(pops);
            stack.RemoveRange(stack.Count - pops, pops);
            for (int i = 0; i < pushes; i++) stack.Add(null);
        }

        byte o = op.Opcode;
        if (o == Opcodes.Push0) stack.Add(BigInteger.Zero);
        else if (op.IsPush) stack.Add(op.Immediate);
        else if (o is >= Opcodes.Dup1 and <= Opcodes.Dup16)
        {
            int n = o - Opcodes.Dup1 + 1;
            Ensure(n);
            stack.Add(stack[^n]);
        }
        else if (o is >= Opcodes.Swap1 and <= Opcodes.Swap16)
        {
            int n = o - Opcodes.Swap1 + 1;
            Ensure(n + 1);
            (stack[^1], stack[^(n + 1)]) = (stack[^(n + 1)], stack[^1]);
        }
        else if (o == Opcodes.Pop) Replace(1, 0);
        else if (o == Opcodes.JumpDest) { }
        else if (o is Opcodes.IsZero or Opcodes.Not or Opcodes.MLoad or Opcodes.CallDataLoad) Replace(1, 1);
        else if (o == Opcodes.MStore) Replace(2, 0);
        else if (o == Opcodes.CallDataSize) stack.Add(null);
        else Replace(2, 1);
    }

    /// <summary>The opcodes a segment holds anywhere; shifts and jumps join it only after a push.</summary>
    private static bool IsSimple(byte opcode) => opcode switch
    {
        Opcodes.Add or Opcodes.Sub or Opcodes.Lt or Opcodes.Gt or Opcodes.Slt or Opcodes.Sgt or Opcodes.Eq or Opcodes.IsZero
            or Opcodes.And or Opcodes.Or or Opcodes.Xor or Opcodes.Not or Opcodes.Pop or Opcodes.JumpDest or Opcodes.Push0
            or Opcodes.MLoad or Opcodes.MStore or Opcodes.CallDataLoad or Opcodes.CallDataSize => true,
        >= Opcodes.Push1 and <= Opcodes.Swap16 => true,
        _ => false
    };

    public static Op[] Parse(byte[] code)
    {
        List<Op> ops = [];
        for (int pc = 0; pc < code.Length;)
        {
            byte opcode = code[pc];
            bool push = opcode is >= Opcodes.Push1 and <= Opcodes.Push32;
            int length = push ? 1 + opcode - Opcodes.Push0 : TakesOperand(code, pc) ? 2 : 1;
            BigInteger immediate = BigInteger.Zero;
            if (push)
            {
                // A push past the end of the code reads zeros.
                byte[] bytes = new byte[length - 1];
                int available = Math.Min(bytes.Length, code.Length - pc - 1);
                Array.Copy(code, pc + 1, bytes, 0, available);
                immediate = new BigInteger(bytes, isUnsigned: true, isBigEndian: true);
            }

            ops.Add(new Op(pc, opcode, immediate, length));
            pc += length;
        }

        return ops.ToArray();
    }

    /// <summary>Whether the instruction at <paramref name="pc"/> is a DUPN, SWAPN or EXCHANGE (EIP-8024) with a valid operand after it.</summary>
    /// <remarks>The operands the EIP disallows, JUMPDEST and the pushes among them, stay instructions of their own, so no
    /// jump destination depends on the fork. Before it these opcodes fault, and nothing goes on at the operand.</remarks>
    private static bool TakesOperand(byte[] code, int pc) => pc + 1 < code.Length && code[pc] switch
    {
        Opcodes.DupN or Opcodes.SwapN => code[pc + 1] is < 0x5b or > 0x7f,
        Opcodes.Exchange => code[pc + 1] is < 0x52 or > 0x7f,
        _ => false
    };

    public static HashSet<int> JumpDestinations(Op[] ops)
    {
        HashSet<int> destinations = [];
        foreach (Op op in ops)
        {
            if (op.Opcode == Opcodes.JumpDest) destinations.Add(op.Pc);
        }

        return destinations;
    }

    /// <summary>Where traces may start: where dispatch enters each run of <see cref="Split"/>.</summary>
    /// <remarks>The interpreter's jumps charge the JUMPDEST they land on and dispatch the instruction after it, so a
    /// trace at a JUMPDEST would run only where execution falls into it: a run that starts with one is entered after it.</remarks>
    public static IEnumerable<int> TraceStarts(byte[] code)
    {
        foreach (Segment segment in Split(code))
        {
            if (segment.Ops[0].Opcode != Opcodes.JumpDest) yield return segment.Start;
            else if (segment.Ops.Length > 1) yield return segment.Ops[1].Pc;
        }
    }

    /// <summary>How many instructions after the one at <paramref name="index"/>, which no segment holds there, the guest's
    /// interpreter runs in its handler: it never dispatches them, so no trace can start at one.</summary>
    /// <remarks>The fused handlers of <c>VirtualMachine.FusedPairs.zkevm.cs</c> that start with such an instruction. The others
    /// start with one a segment holds, and a trace starts there instead.</remarks>
    private static int FusedAfter(Op[] ops, int index)
    {
        byte After(int n) => index + n < ops.Length ? ops[index + n].Opcode : (byte)0;
        return ops[index].Opcode switch
        {
            Opcodes.Push2 when (After(1), After(2), After(3), After(4)) is (Opcodes.Gas, Opcodes.Lt, Opcodes.Push1, Opcodes.JumpI) => 4,
            Opcodes.Shr when After(1) is Opcodes.Swap1 or Opcodes.Dup3 => 1,
            _ => 0
        };
    }

    /// <summary>Splits <paramref name="code"/> into maximal runs of the opcodes a segment holds.</summary>
    public static List<Segment> Split(byte[] code)
    {
        Op[] ops = Parse(code);
        HashSet<int> destinations = JumpDestinations(ops);
        List<Segment> segments = [];
        List<Op> current = [];

        void Close(int next, SegmentEnd end)
        {
            if (current.Count > 0) segments.Add(new Segment(current[0].Pc, current.ToArray(), next, end));
            current.Clear();
        }

        for (int i = 0; i < ops.Length; i++)
        {
            Op op = ops[i];
            Op? previous = current.Count > 0 ? current[^1] : null;
            if (op.Opcode == Opcodes.JumpDest && current.Count > 0) Close(op.Pc, SegmentEnd.Fall);
            if (current.Count >= MaxOps)
            {
                Close(op.Pc, SegmentEnd.Fall);
                previous = null;
            }

            // The interpreter fuses PUSH2 GAS LT PUSH1 JUMPI, a gas-guarded loop test, already.
            if (op.Opcode == Opcodes.Push2 && op.Pc + 3 < code.Length && code[op.Pc + 3] == Opcodes.Gas)
            {
                Close(op.Pc, SegmentEnd.Fall);
                i += FusedAfter(ops, i);
                continue;
            }

            if (IsSimple(op.Opcode))
            {
                current.Add(op);
            }
            else if (op.Opcode is Opcodes.Shl or Opcodes.Shr && previous is { IsPushOrPush0: true })
            {
                current.Add(op);
            }
            else if (op.Opcode is Opcodes.Jump or Opcodes.JumpI && previous is { IsPush: true } push && push.Immediate <= int.MaxValue && destinations.Contains((int)push.Immediate))
            {
                current.Add(op);
                Close(op.Pc + 1, op.Opcode == Opcodes.Jump ? SegmentEnd.Jump : SegmentEnd.JumpI);
            }
            else if (op.Opcode == Opcodes.Jump && previous is not { IsPushOrPush0: true })
            {
                current.Add(op);
                Close(op.Pc + 1, SegmentEnd.DynamicJump);
            }
            else
            {
                Close(op.Pc, SegmentEnd.Fall);
                i += FusedAfter(ops, i);
            }
        }

        Close(code.Length, SegmentEnd.Fall);
        return segments;
    }
}
