// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>
/// For each place a frame can enter a stretch of its code, the stack heights from which the whole stretch runs without
/// leaving the stack's bounds; read by the dispatch table that leaves out the stack checks.
/// </summary>
/// <remarks>
/// <para>
/// A stretch runs from an entry forward over every instruction, through each JUMPI as if not taken, to the first JUMP,
/// to an opcode that halts in every fork, or to the end of the code; a PUSH1 or PUSH2 straight before a JUMP or JUMPI
/// to a jump destination makes that jump static, and the stretch takes in the stretch at its destination too. Any
/// other taken JUMPI or JUMP starts a new stretch at its destination, whose fit is read there. From a height of
/// <c>h</c> on entry the stretch never underflows nor grows the stack past <see cref="EvmStack.MaxStackSize"/> - 1 words when
/// <c>R &lt;= h &lt;= 1024 - G</c>, where <c>R</c> is the lowest height every instruction of the stretch finds its
/// inputs from and <c>G</c> the most the stretch grows the stack above <c>h</c>. Both are worked out backwards:
/// <c>R(p) = max(inputs(p), R(next) - delta(p))</c> and <c>G(p) = max(0, delta(p) + G(next))</c>, with a static jump's
/// destination as one more next. A static jump so needs no fit read where the stretch is known to fit.
/// </para>
/// <para>
/// Static jumps can loop, so the fits are solved over the entries: one backward pass reduces each entry's stretch, up to
/// the next jump destination it runs into, to constants and terms <c>R(e) - d</c> and <c>G(e) + d</c> over the entries
/// <c>e</c> it continues into, <c>d</c> being the stack change on the way there. A worklist then raises the entries
/// from their constants until every one holds; an entry raised more than <see cref="MaxRaises"/> times, as by a loop
/// that grows the stack, fits no height, which bounds the work.
/// </para>
/// <para>
/// Only the opcodes whose stack effect is the same in every fork that defines them count; any other opcode, such as
/// EIP-7979 subroutines, EIP-8024 DUPN, SWAPN and EXCHANGE, or a byte no fork defines, makes every stretch through it
/// fit no height, so the checked tables run it. An opcode a fork leaves undefined halts there, which the stretch does
/// not mind. A JUMP or JUMPI after a PUSH1 byte that is PUSH data likewise fits no height, since the unchecked-stack jump
/// handlers take any jump after a PUSH1 byte as static. The decoding steps over PUSH data and over valid EIP-8024
/// immediates as the jump analysis does.
/// </para>
/// <para>
/// Each fit is packed into a <see langword="uint"/>: <c>R</c> in the low half and <c>1024 - G - R</c> in the high
/// half, so <see cref="Fits"/> is one unsigned compare. A fit no height meets is <see cref="Never"/>. The fits are kept
/// one per set bit of the frame's jump-destination bitmap, in bit order, found through the count of set bits in the
/// words before each word, so the map costs a word per bitmap word and per jump destination, not per code byte.
/// </para>
/// </remarks>
internal sealed class StackEntryMap
{
    /// <summary>The fit of a stretch that no stack height runs through: a lowest height past any the stack can hold.</summary>
    internal const uint Never = ushort.MaxValue;

    /// <summary>The map of a frame whose code has no jump destination; it starts nowhere unchecked.</summary>
    internal static readonly StackEntryMap None = new(JumpDestinationAnalyzer.EmptyBitmap, new int[1], [Never], Never);

    /// <summary>The longest code a map is built for, past which a frame runs the headroom table alone.</summary>
    /// <remarks>
    /// Covers deployed code with room to spare. The solving's time and its scratch memory grow with the code; the cap
    /// keeps both small, initcode before EIP-3860 and code an eth_call override supplies having no size limit.
    /// </remarks>
    internal const int MaxCodeLength = 0x10000;

    /// <summary>The longest code <see cref="Cold"/> serves, past which a frame runs the checked table alone.</summary>
    internal const int MaxColdCodeLength = 1 << 20;

    /// <summary>
    /// The map of a frame that runs the headroom table with no map of its own, the unchecked-stack table standing in
    /// as the headroom table: every fit is <see cref="Never"/>.
    /// </summary>
    /// <remarks>
    /// A headroom jump handler reads the fit of its destination through the frame's bitmap, so the map must index
    /// that bitmap: its ranks are all zero and as many as the bitmap words of <see cref="MaxColdCodeLength"/> bytes of
    /// code, and the set bits before a destination in its word index its 64 entries.
    /// </remarks>
    internal static readonly StackEntryMap Cold = new(JumpDestinationAnalyzer.EmptyBitmap, new int[MaxColdCodeLength / 64], NeverEntries(64), Never);

    private static uint[] NeverEntries(int count)
    {
        uint[] entries = new uint[count];
        entries.AsSpan().Fill(Never);
        return entries;
    }

    private const int MaxHeight = EvmStack.MaxStackSize - 1;
    // Far past any height, and far enough from overflow that the backward pass may add and subtract a small delta per
    // instruction of any code without wrapping.
    private const long Unfit = long.MaxValue / 4;

    private const ushort UnknownEffect = ushort.MaxValue;
    private const ushort HaltEffect = UnknownEffect - 1;
    private const ushort JumpEffect = UnknownEffect - 2;

    /// <summary>Per opcode: inputs in the low byte and outputs in the high byte, or one of the effect markers.</summary>
    private static readonly ushort[] _effects = CreateEffects();

    private StackEntryMap(long[] bitmap, int[] ranks, uint[] entries, uint startEntry)
    {
        Bitmap = bitmap;
        Ranks = ranks;
        Entries = entries;
        StartEntry = startEntry;
    }

    /// <summary>The jump-destination bitmap the map indexes, the frame's own.</summary>
    public long[] Bitmap { get; }

    /// <summary>Per bitmap word, the set bits in the words before it; as long as <see cref="Bitmap"/>.</summary>
    public int[] Ranks { get; }

    /// <summary>One fit per set bit of <see cref="Bitmap"/>, in bit order.</summary>
    public uint[] Entries { get; }

    /// <summary>The fit of the stretch from the start of the code.</summary>
    public uint StartEntry { get; }

    /// <summary>Whether a stretch with <paramref name="entry"/> as its fit runs from a stack of <paramref name="head"/> words.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Fits(uint entry, nint head) => (nuint)(head - (nint)(entry & ushort.MaxValue)) <= (nuint)(entry >> 16);

    /// <summary>The fit of the stretch that resumes at <paramref name="programCounter"/>, or <see cref="Never"/> where the map does not know it.</summary>
    /// <remarks>
    /// Known at the start of the code and right after a JUMPDEST or CALLDEST, which leaves the stack as it is, so the
    /// stretch from the byte after it fits as the stretch from it does.
    /// </remarks>
    internal uint EntryAt(nint programCounter)
    {
        if (programCounter == 0)
            return StartEntry;

        nint destination = programCounter - 1;
        long[] bitmap = Bitmap;
        nint wordIndex = destination >> 6;
        if ((nuint)wordIndex >= (nuint)bitmap.Length)
            return Never;
        long word = bitmap[wordIndex];
        return (word & (1L << (int)destination)) == 0
            ? Never
            : Entries[Ranks[wordIndex] + BitOperations.PopCount((ulong)word & ((1UL << (int)destination) - 1))];
    }

    /// <summary>The inputs and the net stack change of <paramref name="opcode"/> as the map counts it, when it counts it as running on.</summary>
    /// <remarks>For the dispatch table build to hold its handlers against; JUMP and the halting opcodes do not run on.</remarks>
    internal static bool TryGetEffect(int opcode, out int inputs, out int delta)
    {
        ushort effect = _effects[opcode];
        if (effect >= JumpEffect)
        {
            inputs = delta = 0;
            return false;
        }

        inputs = effect & 0xFF;
        delta = (effect >> 8) - inputs;
        return true;
    }

    /// <summary>Whether the map ends a stretch at <paramref name="opcode"/> as at a JUMP.</summary>
    internal static bool EndsAsJump(int opcode) => _effects[opcode] == JumpEffect;

    /// <summary>Whether the map counts <paramref name="opcode"/> as halting.</summary>
    internal static bool EndsAsHalt(int opcode) => _effects[opcode] == HaltEffect;

    /// <summary>How many times the solving raises an entry's fit before it gives the entry up as fitting no height.</summary>
    internal const int MaxRaises = 8;

    /// <summary>Builds the map of <paramref name="code"/> over <paramref name="bitmap"/>, the jump destinations of a frame running it.</summary>
    /// <remarks>
    /// A set bit the decoding does not find at an instruction keeps <see cref="Never"/>; the bitmaps are built over the
    /// same decoding, so none does. Dispatch builds maps only for code up to <see cref="MaxCodeLength"/> bytes.
    /// </remarks>
    internal static StackEntryMap Create(ReadOnlySpan<byte> code, long[] bitmap) => Create(code, bitmap, out _);

    /// <inheritdoc cref="Create(ReadOnlySpan{byte}, long[])"/>
    /// <param name="work">The entries the solving took from its worklist and the terms it pushed their fits into.</param>
    internal static StackEntryMap Create(ReadOnlySpan<byte> code, long[] bitmap, out long work)
    {
        int[] ranks = new int[bitmap.Length];
        int count = 0;
        for (int i = 0; i < bitmap.Length; i++)
        {
            ranks[i] = count;
            count += BitOperations.PopCount((ulong)bitmap[i]);
        }

        int[] rentedStarts = ArrayPool<int>.Shared.Rent(code.Length);
        Span<int> starts = rentedStarts.AsSpan(0, code.Length);
        int instructions = 0;
        for (int pc = 0; pc < code.Length; pc++)
        {
            starts[instructions++] = pc;
            int op = code[pc];
            if ((uint)(op - (int)Instruction.PUSH1) <= (int)Instruction.PUSH32 - (int)Instruction.PUSH1)
                pc += op - ((int)Instruction.PUSH1 - 1);
            else if (pc + 1 < code.Length && JumpDestinationAnalyzer.IsEip8024Immediate(op, code[pc + 1]))
                pc++;
        }

        // The entries: the jump destinations in bit order, then the start of the code, which may be one of them too.
        int nodes = count + 1;
        int startNode = bitmap.Length > 0 && (bitmap[0] & 1) != 0 ? 0 : count;
        long[] rentedLongs = ArrayPool<long>.Shared.Rent(4 * nodes);
        Span<long> lowestBase = rentedLongs.AsSpan(0, nodes);
        Span<long> growthBase = rentedLongs.AsSpan(nodes, nodes);
        Span<long> lowest = rentedLongs.AsSpan(2 * nodes, nodes);
        Span<long> growth = rentedLongs.AsSpan(3 * nodes, nodes);
        int[] rentedInts = ArrayPool<int>.Shared.Rent(6 * nodes + 1);
        Span<int> edgeStart = rentedInts.AsSpan(0, nodes);
        Span<int> edgeEnd = rentedInts.AsSpan(nodes, nodes);
        Span<int> raises = rentedInts.AsSpan(2 * nodes, nodes);
        Span<int> queued = rentedInts.AsSpan(3 * nodes, nodes);
        Span<int> queue = rentedInts.AsSpan(4 * nodes, nodes);
        Span<int> predStart = rentedInts.AsSpan(5 * nodes, nodes + 1);
        // Each instruction adds at most two terms: its static jump's and, at an entry, the fall into it.
        int termCapacity = 2 * instructions + 1;
        int[] rentedTermInts = ArrayPool<int>.Shared.Rent(3 * termCapacity);
        Span<int> termNode = rentedTermInts.AsSpan(0, termCapacity);
        Span<int> termOwner = rentedTermInts.AsSpan(termCapacity, termCapacity);
        Span<int> predTerms = rentedTermInts.AsSpan(2 * termCapacity, termCapacity);
        long[] rentedTermDeltas = ArrayPool<long>.Shared.Rent(termCapacity);
        Span<long> termDelta = rentedTermDeltas.AsSpan(0, termCapacity);

        lowestBase.Fill(Unfit);
        growthBase.Clear();
        edgeStart.Clear();
        edgeEnd.Clear();

        // Backwards over the instructions, the values of the instruction after the one at hand as constants and the
        // terms of the current segment, [segmentStart, termEnd); past the end of the code it is the implicit STOP. A
        // term's delta is kept less the total of the deltas seen so far, so that adding the total at an entry gives
        // the stack change from that entry, without touching every term at every instruction.
        long lowestNext = 0;
        long growthNext = 0;
        long total = 0;
        int segmentStart = 0;
        int termEnd = 0;
        for (int i = instructions - 1; i >= 0; i--)
        {
            int pc = starts[i];
            int op = code[pc];
            ushort effect = _effects[op];
            if (effect is HaltEffect or UnknownEffect)
            {
                lowestNext = effect == HaltEffect ? 0 : Unfit;
                growthNext = 0;
                termEnd = segmentStart;
            }
            else if (effect == JumpEffect)
            {
                lowestNext = FollowsPush1Data(code, starts, i) ? Unfit : 1;
                growthNext = 0;
                termEnd = segmentStart;
                // A static JUMP goes on into its destination's stretch with the destination popped.
                int target = StaticTarget(code, starts, i, bitmap, ranks);
                if (target >= 0)
                {
                    termNode[termEnd] = target;
                    termDelta[termEnd++] = -total - 1;
                }
            }
            else
            {
                int inputs = effect & 0xFF;
                int delta = (effect >> 8) - inputs;
                if (op == (int)Instruction.JUMPI)
                {
                    // Taken, a static JUMPI goes on into its destination's stretch with both inputs popped.
                    int target = StaticTarget(code, starts, i, bitmap, ranks);
                    if (target >= 0)
                    {
                        termNode[termEnd] = target;
                        termDelta[termEnd++] = -total;
                    }
                }

                lowestNext = Math.Min(Unfit, Math.Max(inputs, lowestNext - delta));
                growthNext = Math.Max(0, delta + growthNext);
                total += delta;
                if (op == (int)Instruction.JUMPI && FollowsPush1Data(code, starts, i))
                    lowestNext = Unfit;
            }

            int wordIndex = pc >> 6;
            long word = bitmap[wordIndex];
            int node = (word & (1L << pc)) != 0 ? ranks[wordIndex] + BitOperations.PopCount((ulong)word & ((1UL << pc) - 1))
                : pc == 0 ? startNode
                : -1;
            if (node >= 0)
            {
                lowestBase[node] = lowestNext;
                growthBase[node] = growthNext;
                edgeStart[node] = segmentStart;
                edgeEnd[node] = termEnd;
                for (int t = segmentStart; t < termEnd; t++)
                    termDelta[t] += total;

                // The instruction before falls into this entry's stretch.
                segmentStart = termEnd;
                lowestNext = 0;
                growthNext = 0;
                termNode[termEnd] = node;
                termDelta[termEnd++] = -total;
            }
        }

        // Each entry's predecessors: the terms over it, each with the entry that owns it.
        predStart.Clear();
        for (int node = 0; node < nodes; node++)
        {
            for (int t = edgeStart[node]; t < edgeEnd[node]; t++)
                predStart[termNode[t] + 1]++;
        }

        for (int node = 0; node < nodes; node++)
            predStart[node + 1] += predStart[node];
        // Filled through queue as each entry's cursor, before the worklist takes it over.
        predStart[..nodes].CopyTo(queue);
        for (int node = 0; node < nodes; node++)
        {
            for (int t = edgeStart[node]; t < edgeEnd[node]; t++)
            {
                termOwner[t] = node;
                predTerms[queue[termNode[t]]++] = t;
            }
        }

        // The worklist, a ring over the entries, starts with all of them from the last, so most terms are over entries
        // already raised. An entry taken from it pushes its fit into the entries with a term over it, raising each to
        // cover the term, and queues one it raised that is not queued. Fits only rise, so this reaches the same fixed
        // point as solving each entry over all its terms, but costs a term's visit per change of the entry it is over
        // instead of per change of any entry its owner has a term over. An entry is taken once at the start and once
        // per raise after it, the raise past MaxRaises giving it up as fitting no height for good, so the solving
        // takes at most MaxRaises + 2 entries per entry and visits at most MaxRaises + 2 terms per term: linear in the
        // code, whatever its jumps.
        lowestBase.CopyTo(lowest);
        growthBase.CopyTo(growth);
        raises.Fill(-1);
        for (int node = 0; node < nodes; node++)
        {
            queue[node] = nodes - 1 - node;
            queued[node] = 1;
        }

        work = 0;
        int head = 0;
        int pending = nodes;
        while (pending > 0)
        {
            int node = queue[head];
            head = head + 1 == nodes ? 0 : head + 1;
            pending--;
            queued[node] = 0;
            work++;
            if (++raises[node] > MaxRaises)
                lowest[node] = Unfit;

            long nodeLowest = lowest[node];
            long nodeGrowth = growth[node];
            for (int p = predStart[node]; p < predStart[node + 1]; p++)
            {
                work++;
                int t = predTerms[p];
                int pred = termOwner[t];
                long predLowest = lowest[pred];
                if (predLowest >= Unfit)
                    continue;

                long predGrowth = growth[pred];
                long raisedLowest = nodeLowest >= Unfit ? Unfit : Math.Max(predLowest, nodeLowest - termDelta[t]);
                long raisedGrowth = Math.Max(predGrowth, nodeGrowth + termDelta[t]);
                if (raisedLowest > MaxHeight || raisedLowest + raisedGrowth > MaxHeight)
                    raisedLowest = Unfit;
                if (raisedLowest == predLowest && raisedGrowth == predGrowth)
                    continue;

                lowest[pred] = raisedLowest;
                growth[pred] = raisedGrowth;
                if (queued[pred] != 0)
                    continue;

                queued[pred] = 1;
                int tail = head + pending;
                queue[tail >= nodes ? tail - nodes : tail] = pred;
                pending++;
            }
        }

        uint[] entries = new uint[count];
        for (int node = 0; node < count; node++)
            entries[node] = Pack(lowest[node], growth[node]);
        uint startEntry = Pack(lowest[startNode], growth[startNode]);

        ArrayPool<long>.Shared.Return(rentedTermDeltas);
        ArrayPool<int>.Shared.Return(rentedTermInts);
        ArrayPool<int>.Shared.Return(rentedInts);
        ArrayPool<long>.Shared.Return(rentedLongs);
        ArrayPool<int>.Shared.Return(rentedStarts);
        return new StackEntryMap(bitmap, ranks, entries, startEntry);
    }

    private static uint Pack(long lowest, long growth) => lowest > MaxHeight || lowest + growth > MaxHeight
        ? Never
        : (uint)lowest | (uint)(MaxHeight - growth - lowest) << 16;

    /// <summary>The entry the JUMP or JUMPI at <paramref name="index"/> goes to as a static jump, or -1 where it is not one.</summary>
    /// <remarks>
    /// As the PUSH2 handler fuses it and the jump handlers take one after a PUSH1: the push right before the jump holds a
    /// destination of the frame's bitmap.
    /// </remarks>
    private static int StaticTarget(ReadOnlySpan<byte> code, ReadOnlySpan<int> starts, int index, long[] bitmap, int[] ranks)
    {
        int pc = starts[index];
        if (index == 0)
            return -1;

        // Only a two-byte instruction starts two bytes back and ends right before, of those only PUSH1 holds a
        // destination, and likewise of the three-byte instructions only PUSH2.
        int previous = starts[index - 1];
        int destination;
        if (previous == pc - 2 && code[previous] == (byte)Instruction.PUSH1)
            destination = code[pc - 1];
        else if (previous == pc - 3 && code[previous] == (byte)Instruction.PUSH2)
            destination = code[pc - 2] << 8 | code[pc - 1];
        else
            return -1;

        int wordIndex = destination >> 6;
        if (wordIndex >= bitmap.Length)
            return -1;

        long word = bitmap[wordIndex];
        return (word & (1L << destination)) == 0 ? -1 : ranks[wordIndex] + BitOperations.PopCount((ulong)word & ((1UL << destination) - 1));
    }

    /// <summary>Whether the JUMP or JUMPI at <paramref name="index"/> follows a PUSH1 byte that is PUSH data, not an instruction.</summary>
    /// <remarks>
    /// An unchecked-stack chain takes a jump after a PUSH1 byte as static without decoding the code back, so no stretch
    /// through such a jump may fit: none of its chains then runs it.
    /// </remarks>
    private static bool FollowsPush1Data(ReadOnlySpan<byte> code, ReadOnlySpan<int> starts, int index)
    {
        int pc = starts[index];
        return pc >= 2 && code[pc - 2] == (byte)Instruction.PUSH1 && starts[index - 1] != pc - 2;
    }

    private static ushort[] CreateEffects()
    {
        ushort[] effects = new ushort[256];
        effects.AsSpan().Fill(UnknownEffect);

        void Set(Instruction opcode, int inputs, int outputs) => effects[(int)opcode] = (ushort)(inputs | outputs << 8);

        foreach (Instruction halt in (ReadOnlySpan<Instruction>)[Instruction.STOP, Instruction.RETURN, Instruction.REVERT, Instruction.INVALID, Instruction.SELFDESTRUCT])
            effects[(int)halt] = HaltEffect;
        effects[(int)Instruction.JUMP] = JumpEffect;

        foreach (Instruction binary in (ReadOnlySpan<Instruction>)[
            Instruction.ADD, Instruction.MUL, Instruction.SUB, Instruction.DIV, Instruction.SDIV, Instruction.MOD, Instruction.SMOD,
            Instruction.EXP, Instruction.SIGNEXTEND, Instruction.LT, Instruction.GT, Instruction.SLT, Instruction.SGT, Instruction.EQ,
            Instruction.AND, Instruction.OR, Instruction.XOR, Instruction.BYTE, Instruction.SHL, Instruction.SHR, Instruction.SAR,
            Instruction.KECCAK256])
            Set(binary, 2, 1);
        Set(Instruction.ADDMOD, 3, 1);
        Set(Instruction.MULMOD, 3, 1);

        foreach (Instruction unary in (ReadOnlySpan<Instruction>)[
            Instruction.ISZERO, Instruction.NOT, Instruction.CLZ, Instruction.BALANCE, Instruction.CALLDATALOAD, Instruction.EXTCODESIZE,
            Instruction.EXTCODEHASH, Instruction.BLOCKHASH, Instruction.BLOBHASH, Instruction.MLOAD, Instruction.SLOAD, Instruction.TLOAD])
            Set(unary, 1, 1);

        foreach (Instruction push in (ReadOnlySpan<Instruction>)[
            Instruction.ADDRESS, Instruction.ORIGIN, Instruction.CALLER, Instruction.CALLVALUE, Instruction.CALLDATASIZE, Instruction.CODESIZE,
            Instruction.GASPRICE, Instruction.RETURNDATASIZE, Instruction.COINBASE, Instruction.TIMESTAMP, Instruction.NUMBER,
            Instruction.PREVRANDAO, Instruction.GASLIMIT, Instruction.CHAINID, Instruction.SELFBALANCE, Instruction.BASEFEE,
            Instruction.BLOBBASEFEE, Instruction.PC, Instruction.MSIZE, Instruction.GAS, Instruction.PUSH0])
            Set(push, 0, 1);
        for (int push = (int)Instruction.PUSH1; push <= (int)Instruction.PUSH32; push++)
            Set((Instruction)push, 0, 1);

        foreach (Instruction copy in (ReadOnlySpan<Instruction>)[Instruction.CALLDATACOPY, Instruction.CODECOPY, Instruction.RETURNDATACOPY, Instruction.MCOPY])
            Set(copy, 3, 0);
        Set(Instruction.EXTCODECOPY, 4, 0);

        Set(Instruction.POP, 1, 0);
        foreach (Instruction store in (ReadOnlySpan<Instruction>)[Instruction.MSTORE, Instruction.MSTORE8, Instruction.SSTORE, Instruction.TSTORE])
            Set(store, 2, 0);
        Set(Instruction.JUMPI, 2, 0);
        Set(Instruction.JUMPDEST, 0, 0);

        for (int n = 1; n <= 16; n++)
        {
            Set(Instruction.DUP1 + (byte)(n - 1), n, n + 1);
            Set(Instruction.SWAP1 + (byte)(n - 1), n + 1, n + 1);
        }

        for (int topics = 0; topics <= 4; topics++)
            Set(Instruction.LOG0 + (byte)topics, topics + 2, 0);

        Set(Instruction.CREATE, 3, 1);
        Set(Instruction.CREATE2, 4, 1);
        Set(Instruction.CALL, 7, 1);
        Set(Instruction.CALLCODE, 7, 1);
        Set(Instruction.DELEGATECALL, 6, 1);
        Set(Instruction.STATICCALL, 6, 1);
        return effects;
    }
}
