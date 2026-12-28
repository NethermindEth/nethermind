// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core.Collections;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>Fixed runs of one code and fork, indexed by original program counter.</summary>
internal sealed class BasicBlockProgram
{
    public const int MaxCodeLength = 32_768;
    private const int MaxRuns = 512;
    private const int MaxHandlers = 4096;
    private const int MinRunLength = 3;

    public readonly struct Entry(FixedRun run, int offset)
    {
        public readonly ulong Cost = run.Cost;
        public readonly ushort Need = run.Need;
        public readonly ushort Limit = checked((ushort)(EvmStack.MaxStackSize - 1 - run.Peak - run.Need));
        public readonly ushort Count = run.Count;
        public readonly ushort Offset = checked((ushort)offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanEnter(nint head, ulong gas) => (nuint)(head - Need) <= Limit && gas >= Cost;
    }

    public int BodySetId { get; }
    public ushort[] Index { get; }
    public Entry[] Entries { get; }
    public nint[] Handlers { get; }

    private BasicBlockProgram(int bodySetId, ushort[] index, Entry[] entries, nint[] handlers) =>
        (BodySetId, Index, Entries, Handlers) = (bodySetId, index, entries, handlers);

    /// <summary>Follows reachable successors from an offered PC, sharing headers across joins and back edges.</summary>
    public static BasicBlockProgram Build(CodeInfo codeInfo, OpcodeBodySet bodies, int start, nint finishHandler, nint finishPlainHandler)
    {
        if (bodies.UsesCallDestinations || codeInfo.CodeLength > MaxCodeLength || (uint)start >= (uint)codeInfo.CodeLength
            || finishHandler == 0 || finishPlainHandler == 0)
            return new(bodies.Id, [], [default], []);

        ReadOnlySpan<byte> code = codeInfo.CodeSpan;
        Span<nint> buffer = stackalloc nint[FixedRun.MaxCount];
        Span<ulong> visited = stackalloc ulong[(code.Length + 63) / 64];
        visited.Clear();
        using ArrayPoolListRef<int> pending = new(8);
        using ArrayPoolListRef<FixedRun> runs = new(16, startingCount: 1);
        using ArrayPoolListRef<nint> handlers = new(64);
        ushort[]? index = null;
        // A frame can become hot just before a child call. Visit its resume PC first, then cover future entries too.
        if (start != 0) pending.Add(0);
        pending.Add(start);
        bool dynamicJump = false;
        int marker = 0;

        while (runs.Count <= MaxRuns && handlers.Count + MinRunLength < MaxHandlers)
        {
            if (pending.Count == 0)
            {
                // Spend only the remaining budget on possible destinations of computed jumps.
                if (!dynamicJump) break;
                while (marker < code.Length && (code[marker] != (byte)Instruction.JUMPDEST || !codeInfo.ValidateJump(marker)))
                    marker++;
                if (marker == code.Length) break;
                pending.Add(++marker);
            }

            int pc = pending.RemoveLast();
            if ((uint)pc >= (uint)code.Length) continue;
            ref ulong word = ref visited[pc >> 6];
            ulong bit = 1UL << pc;
            if ((word & bit) != 0) continue;
            word |= bit;

            if (FixedRun.TryBuild(code, pc, bodies, buffer, out int last, out FixedRun run))
            {
                if (run.Count >= MinRunLength && handlers.Count + run.Count < MaxHandlers)
                {
                    index ??= new ushort[code.Length + CodeInfo.ExecutionPadding];
                    index[run.Start] = (ushort)runs.Count;
                    runs.Add(run);
                    handlers.AddRange(buffer[..run.Count]);
                    handlers.Add(0); // Bind the successor once every run has an ordinal.
                }

                pc = run.End;
                if (pc >= code.Length) continue;
                if ((Instruction)code[pc] is not (Instruction.JUMP or Instruction.JUMPI))
                {
                    pending.Add(pc);
                    continue;
                }
            }
            else if (code[pc] == (byte)Instruction.PUSH2 && pc + 3 < code.Length
                && (Instruction)code[pc + 3] is Instruction.JUMP or Instruction.JUMPI)
            {
                pc += 3;
            }

            Instruction op = (Instruction)code[pc];
            OpcodeBody body = bodies[op];
            if (!body.IsDefined || body.Flow is OpcodeFlow.Terminates or OpcodeFlow.Unrecorded) continue;
            if (op is Instruction.JUMP or Instruction.JUMPI)
            {
                if ((Instruction)code[last] is >= Instruction.PUSH0 and <= Instruction.PUSH32)
                {
                    int target = 0;
                    for (int i = last + 1; i < pc && target < code.Length; i++)
                        target = (target << 8) | code[i];
                    if (codeInfo.ValidateJump(target))
                    {
                        pending.Add(target + 1);
                        // The nonpayable memory setup consumes the POP after the landed marker too.
                        if (op == Instruction.JUMPI && target + 1 < code.Length && code[target + 1] == (byte)Instruction.POP)
                            pending.Add(target + 2);
                    }
                }
                else dynamicJump = true;
                if (op == Instruction.JUMPI) pending.Add(pc + 1);
                continue;
            }

            if (body.MayJump || pc + 1 >= code.Length) continue;
            byte next = code[pc + 1];
            if (op == Instruction.EXTCODESIZE && (Instruction)next is Instruction.GT or Instruction.EQ)
                pending.Add(pc + 2); // The stack decides whether the comparison is consumed.
            if (op is Instruction.DUPN or Instruction.SWAPN or Instruction.EXCHANGE)
            {
                if (!(op == Instruction.EXCHANGE ? EvmInstructions.IsValidEip8024PairImmediate(next) : EvmInstructions.IsValidEip8024SingleImmediate(next)))
                    continue;
                pc++;
            }
            else if (op == Instruction.MUL && next == (byte)Instruction.ADD
                || op == Instruction.EXTCODESIZE && next == (byte)Instruction.ISZERO)
                pc++;
            pending.Add(pc + 1);
        }

        if (index is null) return new(bodies.Id, [], [default], []);
        Entry[] entries = new Entry[runs.Count];
        nint[] stream = handlers.ToArray();
        int cursor = 0;
        for (int i = 1; i < runs.Count; i++)
        {
            FixedRun run = runs[i];
            entries[i] = new Entry(run, cursor);
            cursor += run.Count;
            stream[cursor++] = index[run.End] == 0 ? finishPlainHandler : finishHandler;
        }
        return new(bodies.Id, index, entries, stream);
    }
}
