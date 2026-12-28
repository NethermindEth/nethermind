// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using Nethermind.Core.Collections;
using Host = Nethermind.Evm.VirtualMachine<Nethermind.Evm.GasPolicy.EthereumGasPolicy>;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>Fixed runs of one code and fork, indexed by original program counter.</summary>
internal sealed class BasicBlockProgram
{
    public const int MaxCodeLength = 32_768;
    private const int MaxRuns = 512;
    private const int MaxHandlers = 4096;
    private const int MinRunLength = 3;

    public readonly struct Entry(FixedRun run, int offset, int handlerCount)
    {
        public readonly ulong Cost = run.Cost;
        public readonly ushort Need = run.Need;
        public readonly ushort Limit = checked((ushort)(EvmStack.MaxStackSize - 1 - run.Peak - run.Need));
        public readonly byte Count = checked((byte)run.Count);
        public readonly byte HandlerCount = checked((byte)handlerCount);
        public readonly ushort Offset = checked((ushort)offset);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool CanEnter(nint head, ulong gas) => (nuint)(head - Need) <= Limit && gas >= Cost;
    }

    public int BodySetId { get; }
    public ushort[] Index { get; }
    public Entry[] Entries { get; }
    public nint[] Handlers { get; }
    internal PrecodeStubResolver.ResolvedSlot? Resolved;

    private BasicBlockProgram(int bodySetId, ushort[] index, Entry[] entries, nint[] handlers) =>
        (BodySetId, Index, Entries, Handlers) = (bodySetId, index, entries, handlers);

    /// <summary>Follows reachable successors from an offered PC, sharing headers across joins and back edges.</summary>
    public static BasicBlockProgram Build(CodeInfo codeInfo, OpcodeBodySet bodies, int start)
    {
        if (bodies.UsesCallDestinations || codeInfo.CodeLength > MaxCodeLength || (uint)start >= (uint)codeInfo.CodeLength)
            return new(bodies.Id, [], [default], []);

        ReadOnlySpan<byte> code = codeInfo.CodeSpan;
        Span<nint> buffer = stackalloc nint[FixedRun.MaxCount];
        Span<ulong> visited = stackalloc ulong[(code.Length + 63) / 64];
        visited.Clear();
        using ArrayPoolListRef<int> pending = new(8);
        using ArrayPoolListRef<Entry> entries = new(16, startingCount: 1);
        using ArrayPoolListRef<(int Offset, int Pc)> exits = new(16);
        using ArrayPoolListRef<nint> handlers = new(64);
        ushort[]? index = null;
        // A frame can become hot just before a child call. Visit its resume PC first, then cover future entries too.
        if (start != 0) pending.Add(0);
        pending.Add(start);
        long[]? dynamicTargets = null;
        int wordIndex = 0;
        ulong destinations = 0;

        while (entries.Count <= MaxRuns && handlers.Count + MinRunLength < MaxHandlers)
        {
            int pc;
            if (pending.Count != 0)
                pc = pending.RemoveLast();
            else
            {
                // Spend only the remaining budget on possible destinations of computed jumps.
                if (dynamicTargets is null) break;
                while (destinations == 0 && wordIndex < dynamicTargets.Length)
                    destinations = (ulong)dynamicTargets[wordIndex++];
                if (destinations == 0) break;
                pc = ((wordIndex - 1) << 6) + BitOperations.TrailingZeroCount(destinations) + 1;
                destinations &= destinations - 1;
            }

            if ((uint)pc >= (uint)code.Length) continue;
            ref ulong word = ref visited[pc >> 6];
            ulong bit = 1UL << pc;
            if ((word & bit) != 0) continue;
            word |= bit;

            bool hasRun = FixedRun.TryBuild(code, pc, bodies, buffer, out int last, out FixedRun run);
            if (hasRun) pc = run.End;
            bool push2Jump = pc + 3 < code.Length && code[pc] == (byte)Instruction.PUSH2
                && (Instruction)code[pc + 3] is Instruction.JUMP or Instruction.JUMPI;
            int beforeJump = push2Jump ? pc : last;
            if (push2Jump) pc += 3;

            Instruction op = pc < code.Length ? (Instruction)code[pc] : Instruction.STOP;
            bool jump = op is Instruction.JUMP or Instruction.JUMPI;
            bool conditional = op == Instruction.JUMPI;
            int taken = 0;
            if (jump)
            {
                if ((Instruction)code[beforeJump] is >= Instruction.PUSH0 and <= Instruction.PUSH32)
                {
                    int target = 0;
                    for (int i = beforeJump + 1; i < pc && target < code.Length; i++)
                        target = (target << 8) | code[i];
                    if (codeInfo.ValidateJump(target))
                    {
                        taken = target + 1;
                        pending.Add(taken);
                        // The nonpayable memory setup consumes the POP after the landed marker too.
                        if (conditional && taken < code.Length && code[taken] == (byte)Instruction.POP)
                            pending.Add(taken + 1);
                    }
                }
                else dynamicTargets ??= codeInfo.JumpDestinationBitmap;
            }

            if (hasRun)
            {
                bool link = push2Jump && taken != 0 && run.Count <= FixedRun.MaxCount - 3
                    && (Instruction)code[last] is not (Instruction.GAS or Instruction.JUMPDEST);
                bool selector = link && conditional && run.EndsInSelector;
                bool invertedLt = link && conditional && run.EndsInInvertedLt;
                int emitted = run.Emitted - (selector ? 3 : invertedLt ? 2 : 0);
                int slots = emitted + (link ? 2 : 1);
                if ((link || run.Count >= MinRunLength) && handlers.Count + slots <= MaxHandlers)
                {
                    index ??= new ushort[code.Length + CodeInfo.ExecutionPadding];
                    index[run.Start] = (ushort)entries.Count;
                    int startOffset = handlers.Count;
                    handlers.AddRange(buffer[..emitted]);
                    if (link)
                    {
                        int extra = 0;
                        if (selector)
                        {
                            bool greater = (Instruction)code[last] == Instruction.GT;
                            int limit = (FixedRun.MaxCount - run.Count - 3) / FixedRun.SelectorOps;
                            while (!greater && extra < limit && TryReadSelector(codeInfo, code, pc + 1, out int successor))
                            {
                                pending.Add(successor);
                                pc += FixedRun.SelectorBytes;
                                extra++;
                            }
                            handlers.Add(greater ? Host.GreaterSelectorHandler : Host.SelectorHandler(extra != 0));
                            handlers.Add(extra == 0 ? taken : extra + 1);
                        }
                        else
                        {
                            handlers.Add(invertedLt ? Host.InvertedLtHandler : Host.PrepaidJumpHandler(conditional));
                            handlers.Add(taken);
                        }
                        run = run.WithJump(conditional, extra);
                    }
                    else
                    {
                        exits.Add((handlers.Count, run.End));
                        handlers.Add(0); // Bind the successor once every run has an ordinal.
                    }
                    entries.Add(new Entry(run, startOffset, emitted + 1));
                }
            }

            if (conditional) pending.Add(pc + 1);
            if (jump) continue;
            if (hasRun)
            {
                if (pc < code.Length) pending.Add(pc);
                continue;
            }

            OpcodeBody body = bodies[op];
            if (!body.IsDefined || body.Flow is OpcodeFlow.Terminates or OpcodeFlow.Unrecorded) continue;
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
        nint[] stream = handlers.ToArray();
        foreach ((int offset, int nextPc) in exits.AsSpan())
            stream[offset] = index[nextPc] == 0 ? Host.FinishPlainHandler : Host.FinishRunHandler;
        return new(bodies.Id, index, entries.ToArray(), stream);
    }

    private static bool TryReadSelector(CodeInfo info, ReadOnlySpan<byte> code, int pc, out int successor)
    {
        successor = 0;
        if (code.Length - pc < FixedRun.SelectorBytes || code[pc] != (byte)Instruction.DUP1
            || code[pc + 1] != (byte)Instruction.PUSH4 || code[pc + 6] != (byte)Instruction.EQ
            || code[pc + 7] != (byte)Instruction.PUSH2 || code[pc + 10] != (byte)Instruction.JUMPI)
            return false;

        int target = BinaryPrimitives.ReadUInt16BigEndian(code[(pc + 8)..]);
        if (!info.ValidateJump(target)) return false;
        successor = target + 1;
        return true;
    }
}
