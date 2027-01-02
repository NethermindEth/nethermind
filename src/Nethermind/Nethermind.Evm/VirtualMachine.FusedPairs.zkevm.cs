// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm.GasPolicy;
using static Nethermind.Evm.GuestWord;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <summary>The number of entries in a paired table that dispatch indexes, one per opcode and the byte after it.</summary>
    internal const int PairedHandlersLength = 1 << 16;

    /// <summary>
    /// The number of entries ahead of the ones dispatch indexes in a paired table, one for each opcode a PUSH1 can be
    /// followed by.
    /// </summary>
    /// <remarks>They lie within a load's reach of the table's start, so reaching them takes no extra instruction.</remarks>
    internal const int FollowerHandlersLength = byte.MaxValue + 1;

    /// <summary>The table <see cref="GetPairedHandlers"/> paired last, with the one it paired.</summary>
    private static PairedHandlers? _pairedHandlers;

    private sealed class PairedHandlers(object source, nint[]? sourceEntries, nint[] entries)
    {
        public readonly object Source = source;
        public readonly nint[]? SourceEntries = sourceEntries;
        public readonly nint[] Entries = entries;
    }

    /// <summary>The table <see cref="PairHandlers"/> builds from <paramref name="handlers"/>, built again only for another table.</summary>
    /// <remarks>
    /// A traced run's filtered table is refilled in place when the tracer's instruction mask changes, so traced runs
    /// compare its entries as well as its identity.
    /// </remarks>
    private static nint[] GetPairedHandlers<TTracingInst>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers)
        where TTracingInst : struct, IFlag =>
        PairHandlersOnce<TTracingInst>(handlers, ref _pairedHandlers);

    /// <summary>The table <see cref="PairHandlers"/> builds from <paramref name="handlers"/>, kept in <paramref name="last"/> until another table replaces it.</summary>
    private static nint[] PairHandlersOnce<TTracingInst>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers,
        ref PairedHandlers? last)
        where TTracingInst : struct, IFlag
    {
        PairedHandlers? paired = Volatile.Read(ref last);
        if (paired is null || paired.Source != handlers || (TTracingInst.IsActive && IsRefilled(paired, handlers)))
        {
            fixed (void* entries = handlers)
            {
                ReadOnlySpan<nint> source = new(entries, byte.MaxValue + 1);
                paired = new PairedHandlers(handlers, TTracingInst.IsActive ? source.ToArray() : null, PairHandlers(source));
            }
            Volatile.Write(ref last, paired);
        }

        return paired.Entries;
    }

    private static bool IsRefilled(PairedHandlers paired, delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] handlers)
    {
        fixed (void* entries = handlers)
            return paired.SourceEntries is null || !new ReadOnlySpan<nint>(entries, byte.MaxValue + 1).SequenceEqual(paired.SourceEntries);
    }

    /// <summary>
    /// Expands a 256-entry table into the one the guest dispatches through, which from
    /// <see cref="FollowerHandlersLength"/> on is indexed by an opcode and the byte after it, read together as one
    /// little-endian <see cref="ushort"/>.
    /// </summary>
    /// <remarks>
    /// Each entry holds the opcode's handler from <paramref name="handlers"/>, unless the two bytes are a pair of opcodes
    /// that a fused handler runs as one step and both opcodes have the guest handlers the fused one stands in for. The
    /// table picks the fused handler at no cost, where testing the next opcode in the first one's handler would cost
    /// every occurrence of it. A fused handler is entered only at the first opcode, so a jump onto the second still runs
    /// it alone. The byte after a PUSH1 is its immediate, so a PUSH1 looks the opcode after that up in the entries ahead
    /// of the pairs instead.
    /// </remarks>
    internal static nint[] PairHandlers(ReadOnlySpan<nint> handlers)
    {
        const int length = FollowerHandlersLength + PairedHandlersLength;
        // Pinned, so a frame entering dispatch addresses it without pinning it again.
        nint[] paired;
        if (CompactsHandlers)
        {
            paired = GC.AllocateUninitializedArray<nint>(length * sizeof(uint) / sizeof(ulong), pinned: true);
            Span<uint> entries = MemoryMarshal.Cast<nint, uint>(paired.AsSpan());
            entries[..FollowerHandlersLength].Fill(CompactEntry(handlers[(int)Instruction.PUSH1]));
            Span<uint> pairs = entries[FollowerHandlersLength..];
            for (int opcode = 0; opcode <= byte.MaxValue; opcode++)
                pairs[opcode] = CompactEntry(handlers[opcode]);
            for (int filled = byte.MaxValue + 1; filled < pairs.Length; filled *= 2)
                pairs[..filled].CopyTo(pairs[filled..]);
        }
        else
        {
            paired = GC.AllocateUninitializedArray<nint>(length, pinned: true);
            paired.AsSpan(0, FollowerHandlersLength).Fill(handlers[(int)Instruction.PUSH1]);
            ReadOnlySpan<nint> byOpcode = RawCalliHelper.CachesHandlers ? RawCalliHelper.CachedBaseRow(handlers) : handlers;
            byOpcode.CopyTo(paired.AsSpan(FollowerHandlersLength));
            // Each copy doubles the blocks filled: few long copies, which a zkVM's memcpy moves a block at a time.
            for (int filled = byte.MaxValue + 1; filled < PairedHandlersLength; filled *= 2)
                paired.AsSpan(FollowerHandlersLength, filled).CopyTo(paired.AsSpan(FollowerHandlersLength + filled));
        }

        if (ZiskFlag.IsActive) ZiskArithmetic.SetUpDivision();
        RawCalliHelper.ConfigurePairs(handlers, paired);
        return paired;
    }

    /// <summary>Whether the paired table holds each handler's address in 32 bits rather than 64.</summary>
    /// <remarks>
    /// Where <see cref="FirstTouchMemoryFlag"/> is on, the zkVM charges for each word of the table that the fill touches. The
    /// guest's code lies below 4 GiB, so on a 64-bit guest half the words hold every address, and a 32-bit load costs the
    /// same as a 64-bit one.
    /// It also needs <see cref="StrictAlignmentFlag"/>: there <see cref="RawCalliHelper.DispatchTable"/> gives the table's
    /// address in entries, so the dispatch scales an index by the entry size and not by <see langword="sizeof"/>(<see langword="nint"/>).
    /// </remarks>
    internal static bool CompactsHandlers
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => sizeof(nint) == sizeof(ulong) && FirstTouchMemoryFlag.IsActive && StrictAlignmentFlag.IsActive;
    }

    /// <summary>Writes <paramref name="handler"/> to entry <paramref name="index"/> of <paramref name="paired"/>, in the form
    /// <see cref="CompactsHandlers"/> sets.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetEntry(nint[] paired, int index, nint handler)
    {
        if (CompactsHandlers) Unsafe.Add(ref Unsafe.As<nint, uint>(ref MemoryMarshal.GetArrayDataReference(paired)), index) = CompactEntry(handler);
        else paired[index] = handler;
    }

    private static uint CompactEntry(nint handler) => (nuint)handler <= uint.MaxValue ? (uint)handler : ThrowHandlerAboveCompactRange();

    [DoesNotReturn, StackTraceHidden]
    private static uint ThrowHandlerAboveCompactRange() => throw new InvalidOperationException("A handler lies above 4 GiB, out of a compact table's reach.");

    private static partial class RawCalliHelper
    {
        /// <summary>The index of the handler for the opcode at <paramref name="ip"/> in a table <see cref="PairHandlers"/> built.</summary>
        /// <remarks>
        /// A handler that has read the next opcode alone, to test it for a fusion of its own, indexes by that byte instead
        /// of reading two: that is the entry for the opcode followed by STOP, which no pair ends in, so it holds the
        /// opcode's own handler.
        /// <para>
        /// Where <see cref="StrictAlignmentFlag"/> is on, the two bytes are read one at a time: an opcode is at an odd
        /// address half the time, and there the alignment-tested 16-bit load would assemble them from bytes anyway.
        /// </para>
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint PairAt(ref byte ip) =>
            StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive ? ip | (Unsafe.Add(ref ip, 1) << 8) : Unsafe.ReadUnaligned<ushort>(ref ip);

        /// <summary>Installs the fused handlers of the pairs that run often enough in mainnet blocks to pay for one.</summary>
        /// <param name="handlers">The 256-entry table the paired one expands.</param>
        /// <param name="paired">The paired table, holding the handlers of <paramref name="handlers"/> on entry.</param>
        internal static void ConfigurePairs(ReadOnlySpan<nint> handlers, nint[] paired)
        {
            if (CachesHandlers)
            {
                Debug.Assert(!CompactsHandlers, "Resolution tags and the base-row reads below need full-width entries.");
                if (handlers[(int)Instruction.POP] == Entry(&ExecutePop<TestedShape>))
                    SetEntry(paired, FollowerHandlersLength + ((int)Instruction.POP | (int)Instruction.POP << 8), Entry(&ExecutePop<PopShape>));
                if (handlers[(int)Instruction.DUP1] == Entry(&ExecuteDup1<TestedShape>))
                    SetEntry(paired, FollowerHandlersLength + ((int)Instruction.DUP1 | (int)Instruction.PUSH4 << 8), ResolverTag<Dup1Resolver>());
                // Only a specialized comparison changed its base row. These followers can start a longer branch.
                for (int opcode = (int)Instruction.LT; opcode <= (int)Instruction.ISZERO; opcode++)
                {
                    int row = FollowerHandlersLength + opcode;
                    if (paired[row] == handlers[opcode]) continue;
                    nint tag = ConditionResolverTag((Instruction)opcode);
                    SetEntry(paired, row + ((int)Instruction.PUSH1 << 8), tag);
                    SetEntry(paired, row + ((int)Instruction.PUSH2 << 8), tag);
                    SetEntry(paired, row + ((int)Instruction.ISZERO << 8), tag);
                }
            }
            if (handlers[(int)Instruction.PUSH1] == Push1Step.Handler)
            {
                nint byFollower = CachesHandlers ? ResolverTag<Push1FollowerResolver>() : Entry(&ExecutePush1ByFollower);
                for (int immediate = 0; immediate <= byte.MaxValue; immediate++)
                    SetEntry(paired, FollowerHandlersLength + ((int)Instruction.PUSH1 | immediate << 8), byFollower);

                FuseAfterPush1<Push1Step>(handlers, paired, Instruction.PUSH1);
                FuseAfterPush1<BinaryStep<AddOperation>>(handlers, paired, Instruction.ADD);
                FuseAfterPush1<DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP2);
                FuseAfterPush1<ShiftLeftStep>(handlers, paired, Instruction.SHL);
                FuseAfterPush1<DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP3);
                FuseAfterPush1<SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP1);
                FuseAfterPush1<DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP1);
                FuseAfterPush1<BinaryStep<ArithmeticShiftRightOperation>>(handlers, paired, Instruction.SAR);
                FuseAfterPush1<DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP4);
                FuseAfterPush1<ShiftRightStep>(handlers, paired, Instruction.SHR);
                FuseAfterPush1<BinaryStep<SubtractOperation>>(handlers, paired, Instruction.SUB);
                FuseAfterPush1<BinaryStep<AndOperation>>(handlers, paired, Instruction.AND);
                FuseAfterPush1<DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP5);
                FuseAfterPush1<SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP2);
                FuseAfterPush1<BinaryStep<OrOperation>>(handlers, paired, Instruction.OR);
                FuseAfterPush1<BinaryStep<XorOperation>>(handlers, paired, Instruction.XOR);
                FuseAfterPush1<NotStep>(handlers, paired, Instruction.NOT);
                FuseAfterPush1<BinaryStep<SignExtendOperation>>(handlers, paired, Instruction.SIGNEXTEND);
                FuseAfterPush1<BinaryStep<ByteOperation>>(handlers, paired, Instruction.BYTE);
                FuseAfterPush1<DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP6);
                FuseAfterPush1<DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP7);
                FuseAfterPush1<DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.DUP8);
                FuseAfterPush1<DupStep<EvmInstructions.Op9>>(handlers, paired, Instruction.DUP9);
                FuseAfterPush1<DupStep<EvmInstructions.Op10>>(handlers, paired, Instruction.DUP10);
                FuseAfterPush1<DupStep<EvmInstructions.Op12>>(handlers, paired, Instruction.DUP12);
                FuseAfterPush1<SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP3);
                FuseAfterPush1<SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP4);
                FuseAfterPush1<SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP5);
                FuseAfterPush1<SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP6);
                if (handlers[(int)Instruction.MLOAD] == Entry(&ExecuteMLoadFromActiveMemory))
                    SetEntry(paired, (int)Instruction.MLOAD, Entry(&ExecutePush1MLoad));
                if (handlers[(int)Instruction.MSTORE] == Entry(&ExecuteMStoreInsideBacking))
                    SetEntry(paired, (int)Instruction.MSTORE, Entry(&ExecutePush1MStore));
                if (handlers[(int)Instruction.JUMP] == Entry(&ExecuteJumpToAnalyzedDestination))
                    SetEntry(paired, (int)Instruction.JUMP, Entry(&ExecutePush1Jump<OffFlag, OffFlag>));
                if (handlers[(int)Instruction.JUMPI] == Entry(&ExecuteJumpIfToAnalyzedDestination))
                    SetEntry(paired, (int)Instruction.JUMPI, Entry(&ExecutePush1Jump<OnFlag, OffFlag>));
                if (handlers[(int)Instruction.SHL] == ShiftLeftStep.Handler &&
                    handlers[(int)Instruction.SUB] == BinaryStep<SubtractOperation>.Handler &&
                    handlers[(int)Instruction.AND] == BinaryStep<AndOperation>.Handler)
                    SetEntry(paired, FollowerHandlersLength + ((int)Instruction.PUSH1 | 1 << 8),
                        CachesHandlers ? ResolverTag<Push1OneResolver>() : Entry(&ExecutePush1OneByFollower));
            }

            FuseOnesMask<EvmInstructions.Op4>(handlers, paired, Instruction.PUSH4);
            FuseOnesMask<EvmInstructions.Op20>(handlers, paired, Instruction.PUSH20);

            if (handlers[(int)Instruction.JUMP] == Entry(&ExecuteJumpToAnalyzedDestination))
            {
                FuseBeforeJump<SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP1);
                FuseBeforeJump<PopStep>(handlers, paired, Instruction.POP);
            }

            FuseDupIsZeroJumpI<EvmInstructions.Op1>(handlers, paired, Instruction.DUP1);
            FuseDupIsZeroJumpI<EvmInstructions.Op2>(handlers, paired, Instruction.DUP2);
            FuseDupIsZeroJumpI<EvmInstructions.Op3>(handlers, paired, Instruction.DUP3);

            if (handlers[(int)Instruction.MSTORE] == Entry(&ExecuteMStoreInsideBacking))
            {
                FuseBeforeMemory<BinaryStep<AddOperation>>(handlers, paired, Instruction.ADD, Instruction.MSTORE, Entry(&ExecuteMStoreAfter<BinaryStep<AddOperation>>));
                FuseBeforeMemory<DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP2, Instruction.MSTORE, Entry(&ExecuteMStoreAfter<DupStep<EvmInstructions.Op2>>));
            }

            if (handlers[(int)Instruction.MLOAD] == Entry(&ExecuteMLoadFromActiveMemory))
            {
                FuseBeforeMemory<BinaryStep<AddOperation>>(handlers, paired, Instruction.ADD, Instruction.MLOAD, Entry(&ExecuteMLoadAfter<BinaryStep<AddOperation>>));
                FuseBeforeMemory<DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP2, Instruction.MLOAD, Entry(&ExecuteMLoadAfter<DupStep<EvmInstructions.Op2>>));
                FuseBeforeMemory<DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP1, Instruction.MLOAD, Entry(&ExecuteMLoadAfter<DupStep<EvmInstructions.Op1>>));
            }

            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.ADD, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP1, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op3>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP3, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op1>, PopStep>(handlers, paired, Instruction.SWAP1, Instruction.POP);
            Fuse<SwapStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP2, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op2>, PopStep>(handlers, paired, Instruction.SWAP2, Instruction.POP);
            Fuse<DupStep<EvmInstructions.Op2>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP2, Instruction.ADD);
            if (ZiskFlag.IsActive)
            {
                Fuse<DupStep<EvmInstructions.Op1>, MulStep>(handlers, paired, Instruction.DUP1, Instruction.MUL);
                Fuse<DupStep<EvmInstructions.Op2>, MulStep>(handlers, paired, Instruction.DUP2, Instruction.MUL);
                Fuse<DupStep<EvmInstructions.Op3>, MulStep>(handlers, paired, Instruction.DUP3, Instruction.MUL);
                Fuse<DupStep<EvmInstructions.Op4>, MulStep>(handlers, paired, Instruction.DUP4, Instruction.MUL);
            }
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP2, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP3, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP2, Instruction.SWAP1);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.ADD, Instruction.SWAP3);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP1, Instruction.DUP1);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP4);
            Fuse<SwapStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP4, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op4>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP4, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op4>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP4, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP3, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op3>, PopStep>(handlers, paired, Instruction.SWAP3, Instruction.POP);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.AND, Instruction.DUP2);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.AND, Instruction.SWAP1);
            Fuse<DupStep<EvmInstructions.Op2>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP2, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP4, Instruction.DUP2);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.ADD, Instruction.SWAP2);
            Fuse<DupStep<EvmInstructions.Op5>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP5, Instruction.ADD);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SUB, Instruction.DUP2);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.ADD, Instruction.DUP1);
            Fuse<SwapStep<EvmInstructions.Op2>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP2, Instruction.ADD);
            Fuse<BinaryStep<AddOperation>, BinaryStep<AddOperation>>(handlers, paired, Instruction.ADD, Instruction.ADD);
            Fuse<BinaryStep<SubtractOperation>, BinaryStep<AndOperation>>(handlers, paired, Instruction.SUB, Instruction.AND);
            Fuse<SwapStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP2, Instruction.DUP3);
            Fuse<BinaryStep<SubtractOperation>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SUB, Instruction.SWAP1);
            Fuse<PopStep, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.POP, Instruction.SWAP1);
            Fuse<DupStep<EvmInstructions.Op3>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP3, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op6>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP6, Instruction.ADD);
            Fuse<PopStep, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.POP, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP3, Instruction.DUP3);
            Fuse<SwapStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP4, Instruction.SWAP3);
            Fuse<DupStep<EvmInstructions.Op7>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP7, Instruction.ADD);
            Fuse<PopStep, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.POP, Instruction.SWAP3);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP3, Instruction.DUP5);
            Fuse<SwapStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP3, Instruction.SWAP1);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op9>>(handlers, paired, Instruction.DUP3, Instruction.DUP9);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP4, Instruction.DUP3);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP1, Instruction.DUP3);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.ADD, Instruction.DUP2);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SUB, Instruction.DUP3);
            Fuse<PopStep, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.POP, Instruction.DUP1);
            Fuse<BinaryStep<AddOperation>, BinaryStep<AndOperation>>(handlers, paired, Instruction.ADD, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP2, Instruction.DUP4);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP3);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.AND, Instruction.DUP3);
            Fuse<SwapStep<EvmInstructions.Op5>, PopStep>(handlers, paired, Instruction.SWAP5, Instruction.POP);
            Fuse<SwapStep<EvmInstructions.Op2>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.SWAP2, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op7>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP7, Instruction.SWAP2);
            Fuse<DupStep<EvmInstructions.Op4>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP4, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op8>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP8, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op4>, PopStep>(handlers, paired, Instruction.SWAP4, Instruction.POP);
            Fuse<DupStep<EvmInstructions.Op5>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP5, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op2>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP2, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP6, Instruction.SWAP2);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.ADD, Instruction.DUP3);
            Fuse<SwapStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP3, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op3>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP3, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP4, Instruction.DUP4);
            Fuse<PopStep, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.POP, Instruction.DUP2);
            Fuse<SwapStep<EvmInstructions.Op3>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP3, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP3, Instruction.DUP1);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.AND, Instruction.SWAP2);
            Fuse<DupStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP3, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op1>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.SWAP1, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op4>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP4, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP2, Instruction.DUP1);
            Fuse<PopStep, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.POP, Instruction.SWAP2);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.ADD, Instruction.DUP5);
            Fuse<SwapStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP2, Instruction.DUP2);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.AND, Instruction.DUP1);
            Fuse<DupStep<EvmInstructions.Op8>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP8, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op2>, BinaryStep<AndOperation>>(handlers, paired, Instruction.SWAP2, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP2, Instruction.DUP6);
            Fuse<SwapStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP5, Instruction.SWAP4);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP2, Instruction.DUP7);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.ADD, Instruction.SWAP4);
            Fuse<SwapStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP4, Instruction.DUP5);
            Fuse<BinaryStep<SubtractOperation>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SUB, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP7, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP7, Instruction.DUP7);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP2, Instruction.DUP5);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP4, Instruction.DUP6);
            Fuse<DupStep<EvmInstructions.Op9>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP9, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP5, Instruction.DUP2);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SUB, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP4, Instruction.SWAP1);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.ADD, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP5, Instruction.DUP5);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.AND, Instruction.SWAP3);
            Fuse<SwapStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP2, Instruction.SWAP3);
            Fuse<DupStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP5, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op6>, PopStep>(handlers, paired, Instruction.SWAP6, Instruction.POP);
            Fuse<DupStep<EvmInstructions.Op6>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP6, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP3, Instruction.DUP7);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP1, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op10>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP10, Instruction.ADD);
            Fuse<BinaryStep<OrOperation>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.OR, Instruction.SWAP1);
            Fuse<DupStep<EvmInstructions.Op6>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP6, Instruction.SUB);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.AND, Instruction.DUP4);
            Fuse<BinaryStep<AndOperation>, BinaryStep<OrOperation>>(handlers, paired, Instruction.AND, Instruction.OR);
            Fuse<BinaryStep<AndOperation>, BinaryStep<AddOperation>>(handlers, paired, Instruction.AND, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP6, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP6, Instruction.SWAP1);
            Fuse<BinaryStep<SubtractOperation>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SUB, Instruction.SWAP2);
            Fuse<PopStep, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.POP, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op12>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP12, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP1, Instruction.DUP5);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP6, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP6, Instruction.DUP6);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP6, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op5>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP5, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP7, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op2>, BinaryStep<XorOperation>>(handlers, paired, Instruction.DUP2, Instruction.XOR);
            Fuse<SwapStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP5, Instruction.DUP6);
            Fuse<DupStep<EvmInstructions.Op8>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.DUP8, Instruction.DUP8);
            Fuse<SwapStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP6, Instruction.SWAP5);
            Fuse<SwapStep<EvmInstructions.Op3>, BinaryStep<AndOperation>>(handlers, paired, Instruction.SWAP3, Instruction.AND);
            Fuse<SwapStep<EvmInstructions.Op7>, PopStep>(handlers, paired, Instruction.SWAP7, Instruction.POP);
            Fuse<PopStep, BinaryStep<AddOperation>>(handlers, paired, Instruction.POP, Instruction.ADD);
            Fuse<BinaryStep<AndOperation>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.AND, Instruction.SUB);
            Fuse<SwapStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP2, Instruction.DUP4);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.ADD, Instruction.SWAP6);
            Fuse<BinaryStep<OrOperation>, BinaryStep<OrOperation>>(handlers, paired, Instruction.OR, Instruction.OR);
            Fuse<DupStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP5, Instruction.DUP3);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.ADD, Instruction.DUP6);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP4, Instruction.DUP1);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP3, Instruction.DUP6);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.AND, Instruction.DUP5);
            Fuse<DupStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP5, Instruction.DUP4);
            Fuse<SwapStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.SWAP6, Instruction.DUP7);
            Fuse<SwapStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP4, Instruction.DUP2);
            Fuse<SwapStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP2, Instruction.DUP5);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP5);
            Fuse<DupStep<EvmInstructions.Op11>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP11, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op7>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP7, Instruction.AND);
            Fuse<SwapStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP3, Instruction.DUP2);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.AND, Instruction.DUP7);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP6);
            Fuse<BinaryStep<AndOperation>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.AND, Instruction.DUP6);
            Fuse<PopStep, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.POP, Instruction.DUP5);
            Fuse<DupStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP3, Instruction.SWAP2);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.ADD, Instruction.SWAP5);
            Fuse<SwapStep<EvmInstructions.Op5>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP5, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op8>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP8, Instruction.AND);
            Fuse<SwapStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP3, Instruction.SWAP4);
            Fuse<BinaryStep<SubtractOperation>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.SUB, Instruction.SUB);
            Fuse<PopStep, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.POP, Instruction.SWAP4);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP6, Instruction.DUP5);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SUB, Instruction.DUP1);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.AND, Instruction.SWAP4);
            Fuse<DupStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP5, Instruction.DUP7);
            Fuse<PopStep, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.POP, Instruction.SWAP5);
            Fuse<SwapStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP3, Instruction.SWAP6);
            Fuse<SwapStep<EvmInstructions.Op7>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP7, Instruction.SWAP6);
            Fuse<DupStep<EvmInstructions.Op11>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP11, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.DUP6, Instruction.DUP8);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP1, Instruction.DUP6);
            Fuse<SwapStep<EvmInstructions.Op8>, SwapStep<EvmInstructions.Op7>>(handlers, paired, Instruction.SWAP8, Instruction.SWAP7);
            Fuse<BinaryStep<SubtractOperation>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SUB, Instruction.SWAP3);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.DUP4, Instruction.DUP7);
            Fuse<SwapStep<EvmInstructions.Op8>, PopStep>(handlers, paired, Instruction.SWAP8, Instruction.POP);
            Fuse<DupStep<EvmInstructions.Op13>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP13, Instruction.ADD);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SUB, Instruction.DUP5);
            Fuse<SwapStep<EvmInstructions.Op6>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP6, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP4, Instruction.DUP4);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.SWAP1, Instruction.DUP7);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.DUP7, Instruction.DUP6);
            Fuse<SwapStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP4, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.SWAP7, Instruction.DUP8);
            Fuse<DupStep<EvmInstructions.Op14>, BinaryStep<AddOperation>>(handlers, paired, Instruction.DUP14, Instruction.ADD);
            Fuse<SwapStep<EvmInstructions.Op4>, BinaryStep<AndOperation>>(handlers, paired, Instruction.SWAP4, Instruction.AND);
            Fuse<SwapStep<EvmInstructions.Op7>, BinaryStep<AddOperation>>(handlers, paired, Instruction.SWAP7, Instruction.ADD);
            Fuse<DupStep<EvmInstructions.Op7>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.DUP7, Instruction.SUB);
            Fuse<SwapStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP5, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP4, Instruction.SWAP3);
            Fuse<SwapStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP2, Instruction.SWAP4);
            Fuse<BinaryStep<AddOperation>, BinaryStep<SubtractOperation>>(handlers, paired, Instruction.ADD, Instruction.SUB);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP7, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op9>, DupStep<EvmInstructions.Op9>>(handlers, paired, Instruction.DUP9, Instruction.DUP9);
            Fuse<DupStep<EvmInstructions.Op7>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP7, Instruction.DUP5);
            Fuse<SwapStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP2, Instruction.SWAP5);
            Fuse<DupStep<EvmInstructions.Op9>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP9, Instruction.AND);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.AND, Instruction.SWAP5);
            Fuse<DupStep<EvmInstructions.Op7>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP7, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP4, Instruction.SWAP5);
            Fuse<SwapStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP6, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP5, Instruction.SWAP3);
            Fuse<DupStep<EvmInstructions.Op12>, DupStep<EvmInstructions.Op12>>(handlers, paired, Instruction.DUP12, Instruction.DUP12);
            Fuse<PopStep, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.POP, Instruction.SWAP6);
            Fuse<BinaryStep<AndOperation>, BinaryStep<XorOperation>>(handlers, paired, Instruction.AND, Instruction.XOR);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SUB, Instruction.DUP6);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op7>>(handlers, paired, Instruction.ADD, Instruction.DUP7);
            Fuse<SwapStep<EvmInstructions.Op5>, BinaryStep<AndOperation>>(handlers, paired, Instruction.SWAP5, Instruction.AND);
            Fuse<BinaryStep<AddOperation>, SwapStep<EvmInstructions.Op7>>(handlers, paired, Instruction.ADD, Instruction.SWAP7);
            Fuse<SwapStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op7>>(handlers, paired, Instruction.SWAP1, Instruction.SWAP7);
            Fuse<SwapStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP5, Instruction.SWAP1);
            Fuse<PopStep, DupStep<EvmInstructions.Op6>>(handlers, paired, Instruction.POP, Instruction.DUP6);
            Fuse<DupStep<EvmInstructions.Op10>, BinaryStep<AndOperation>>(handlers, paired, Instruction.DUP10, Instruction.AND);
            Fuse<DupStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.DUP3, Instruction.DUP8);
            Fuse<SwapStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SWAP2, Instruction.DUP1);
            Fuse<SwapStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op12>>(handlers, paired, Instruction.SWAP1, Instruction.DUP12);
            Fuse<BinaryStep<SubtractOperation>, DupStep<EvmInstructions.Op11>>(handlers, paired, Instruction.SUB, Instruction.DUP11);
            Fuse<DupStep<EvmInstructions.Op9>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP9, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op3>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP3, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.DUP3, Instruction.SWAP5);
            Fuse<DupStep<EvmInstructions.Op10>, DupStep<EvmInstructions.Op10>>(handlers, paired, Instruction.DUP10, Instruction.DUP10);
            Fuse<DupStep<EvmInstructions.Op10>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP10, Instruction.SWAP2);
            Fuse<BinaryStep<OrOperation>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.OR, Instruction.DUP4);
            Fuse<DupStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP5, Instruction.SWAP4);
            Fuse<SwapStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP4, Instruction.SWAP6);
            Fuse<SwapStep<EvmInstructions.Op2>, BinaryStep<OrOperation>>(handlers, paired, Instruction.SWAP2, Instruction.OR);
            Fuse<DupStep<EvmInstructions.Op9>, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.DUP9, Instruction.DUP4);
            Fuse<SwapStep<EvmInstructions.Op5>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.SWAP5, Instruction.SWAP2);
            Fuse<SwapStep<EvmInstructions.Op2>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.SWAP2, Instruction.SWAP6);
            Fuse<SwapStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SWAP4, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op9>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP9, Instruction.SWAP1);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.DUP4, Instruction.DUP8);
            Fuse<SwapStep<EvmInstructions.Op3>, SwapStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP3, Instruction.SWAP5);
            Fuse<DupStep<EvmInstructions.Op4>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP4, Instruction.SWAP2);
            Fuse<BinaryStep<AndOperation>, SwapStep<EvmInstructions.Op6>>(handlers, paired, Instruction.AND, Instruction.SWAP6);
            Fuse<DupStep<EvmInstructions.Op2>, DupStep<EvmInstructions.Op10>>(handlers, paired, Instruction.DUP2, Instruction.DUP10);
            Fuse<BinaryStep<OrOperation>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.OR, Instruction.DUP2);
            Fuse<BinaryStep<XorOperation>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.XOR, Instruction.SWAP2);
            Fuse<DupStep<EvmInstructions.Op8>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP8, Instruction.DUP1);
            Fuse<BinaryStep<AddOperation>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.ADD, Instruction.DUP8);
            Fuse<SwapStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SWAP6, Instruction.SWAP4);
            Fuse<SwapStep<EvmInstructions.Op6>, SwapStep<EvmInstructions.Op9>>(handlers, paired, Instruction.SWAP6, Instruction.SWAP9);
            Fuse<SwapStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op8>>(handlers, paired, Instruction.SWAP5, Instruction.DUP8);
            Fuse<DupStep<EvmInstructions.Op12>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP12, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op4>, DupStep<EvmInstructions.Op10>>(handlers, paired, Instruction.DUP4, Instruction.DUP10);
            Fuse<DupStep<EvmInstructions.Op13>, DupStep<EvmInstructions.Op13>>(handlers, paired, Instruction.DUP13, Instruction.DUP13);
            Fuse<DupStep<EvmInstructions.Op8>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP8, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op6>, DupStep<EvmInstructions.Op9>>(handlers, paired, Instruction.DUP6, Instruction.DUP9);
            Fuse<DupStep<EvmInstructions.Op8>, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP8, Instruction.SWAP1);
            Fuse<SwapStep<EvmInstructions.Op3>, BinaryStep<OrOperation>>(handlers, paired, Instruction.SWAP3, Instruction.OR);
            Fuse<SwapStep<EvmInstructions.Op9>, PopStep>(handlers, paired, Instruction.SWAP9, Instruction.POP);
            Fuse<DupStep<EvmInstructions.Op11>, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP11, Instruction.DUP2);
            Fuse<BinaryStep<SubtractOperation>, SwapStep<EvmInstructions.Op4>>(handlers, paired, Instruction.SUB, Instruction.SWAP4);
            Fuse<SwapStep<EvmInstructions.Op5>, DupStep<EvmInstructions.Op5>>(handlers, paired, Instruction.SWAP5, Instruction.DUP5);
            Fuse<ShiftRightStep, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.SHR, Instruction.SWAP1);
            Fuse<Push0Step, BinaryStep<ByteOperation>>(handlers, paired, Instruction.PUSH0, Instruction.BYTE);
            Fuse<Push0Step, SwapStep<EvmInstructions.Op1>>(handlers, paired, Instruction.PUSH0, Instruction.SWAP1);
            Fuse<Push0Step, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.PUSH0, Instruction.DUP2);
            Fuse<Push0Step, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.PUSH0, Instruction.DUP1);
            Fuse<Push0Step, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.PUSH0, Instruction.DUP3);
            Fuse<Push0Step, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.PUSH0, Instruction.SWAP2);
            Fuse<Push0Step, Push0Step>(handlers, paired, Instruction.PUSH0, Instruction.PUSH0);
            Fuse<Push0Step, SwapStep<EvmInstructions.Op3>>(handlers, paired, Instruction.PUSH0, Instruction.SWAP3);
            Fuse<Push0Step, DupStep<EvmInstructions.Op4>>(handlers, paired, Instruction.PUSH0, Instruction.DUP4);
            Fuse<SwapStep<EvmInstructions.Op1>, ShiftRightStep>(handlers, paired, Instruction.SWAP1, Instruction.SHR);
            Fuse<ShiftRightStep, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.SHR, Instruction.DUP3);
            Fuse<BinaryStep<SubtractOperation>, NotStep>(handlers, paired, Instruction.SUB, Instruction.NOT);
            Fuse<NotStep, BinaryStep<AndOperation>>(handlers, paired, Instruction.NOT, Instruction.AND);
            Fuse<NotStep, DupStep<EvmInstructions.Op2>>(handlers, paired, Instruction.NOT, Instruction.DUP2);
            Fuse<DupStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op1>>(handlers, paired, Instruction.DUP1, Instruction.DUP1);
            Fuse<DupStep<EvmInstructions.Op1>, DupStep<EvmInstructions.Op3>>(handlers, paired, Instruction.DUP1, Instruction.DUP3);
            Fuse<DupStep<EvmInstructions.Op1>, SwapStep<EvmInstructions.Op2>>(handlers, paired, Instruction.DUP1, Instruction.SWAP2);
        }

        /// <summary>Installs <see cref="ExecutePair{TFirst, TSecond}"/> for <paramref name="first"/> followed by <paramref name="second"/>.</summary>
        /// <remarks>Only where both opcodes run the handlers the steps stand in for, which a fork or a test can replace.</remarks>
        private static void Fuse<TFirst, TSecond>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction first, Instruction second)
            where TFirst : struct, IStackStep
            where TSecond : struct, IStackStep
        {
            if (handlers[(int)first] == TFirst.Handler && handlers[(int)second] == TSecond.Handler)
                SetEntry(paired, FollowerHandlersLength + ((int)first | (int)second << 8), Entry(&ExecutePair<TFirst, TSecond>));
        }

        /// <summary>Installs <see cref="ExecutePair{TFirst, TSecond}"/> for a PUSH1 followed by <paramref name="second"/>.</summary>
        private static void FuseAfterPush1<TSecond>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction second)
            where TSecond : struct, IStackStep
        {
            if (handlers[(int)second] == TSecond.Handler)
                SetEntry(paired, (int)second, Entry(&ExecutePair<Push1Step, TSecond>));
        }

        /// <summary>Installs <see cref="ExecuteJumpAfter{TFirst}"/> for <paramref name="first"/> followed by JUMP.</summary>
        private static void FuseBeforeJump<TFirst>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction first)
            where TFirst : struct, IStackStep
        {
            if (handlers[(int)first] == TFirst.Handler)
                SetEntry(paired, FollowerHandlersLength + ((int)first | (int)Instruction.JUMP << 8), Entry(&ExecuteJumpAfter<TFirst>));
        }

        /// <summary>
        /// SWAP1 or POP, fused with a JUMP after it onto a destination the incremental bitmap already holds, with the
        /// JUMPDEST it lands on.
        /// </summary>
        /// <remarks>
        /// Compilers return from an internal function with either: both leave the word the call pushed below the top,
        /// its return address, on top for the JUMP. A destination inside the code that the bitmap does not hold yet runs
        /// the first opcode here and goes to <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/> for the JUMP;
        /// every other case, a short stack or gas included, runs the first opcode alone through its own handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpAfter<TFirst>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TFirst : struct, IStackStep
        {
            Debug.Assert(typeof(TFirst) == typeof(SwapStep<EvmInstructions.Op1>) || typeof(TFirst) == typeof(PopStep));
            ulong fusedGas = TFirst.GasCost + JumpGasCost.GasCost + JumpDestGasCost.GasCost;
            if (head > 1 && TryCharge(ref gas, fusedGas))
            {
                // The second word becomes the top for the JUMP either way.
                ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
                nuint target = (nuint)destination;
                if (FitsNativeWord(ref destination) &&
                    target < (nuint)AlignedStack(ref stack).CodeLength)
                {
                    if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(target))
                    {
                        // Straight to the analysis, which the JUMP handler would only reach after repeating these tests.
                        TFirst.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);
                        head += TFirst.Growth;
                        sp = ref Moved(ref sp, TFirst.Growth);
                        gas += (nuint)(JumpGasCost.GasCost + JumpDestGasCost.GasCost);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OffFlag>);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                    }

                    // SWAP1 leaves the old top where the JUMP pops the destination from under it.
                    if (TFirst.Growth == 0)
                        CopyWord(ref Unsafe.Add(ref destination, LimbsPerWord), ref destination);

                    head += TFirst.Growth - 1;
                    sp = ref Moved(ref sp, TFirst.Growth - 1);
                    ip = ref Unsafe.Add(ref code, (nint)target + 1);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)fusedGas;
            }

            nint alone = TFirst.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>Installs <see cref="ExecuteDupIsZeroJumpI{TOpCount}"/> for <paramref name="dup"/> followed by ISZERO.</summary>
        private static void FuseDupIsZeroJumpI<TOpCount>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction dup)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            if (handlers[(int)dup] == DupStep<TOpCount>.Handler &&
                handlers[(int)Instruction.ISZERO] == Entry(&ExecuteCondition<IsZeroCondition, TestedShape>) &&
                handlers[(int)Instruction.JUMPI] == Entry(&ExecuteJumpIfToAnalyzedDestination))
                SetEntry(paired, FollowerHandlersLength + ((int)dup | (int)Instruction.ISZERO << 8), Entry(&ExecuteDupIsZeroJumpI<TOpCount>));
        }

        /// <summary>DUPn, fused with <c>ISZERO</c> <c>PUSH2</c> <c>JUMPI</c> after it: the word n deep is tested in place.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDupIsZeroJumpI<TOpCount>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            // DUPn and PUSH2 push two words before JUMPI pops them.
            if ((nuint)(head - TOpCount.Count) < (nuint)(EvmStack.MaxStackSize - 2 - TOpCount.Count))
            {
                ref byte opcode = ref ip;
                uint branch = CodeWord(ref opcode, 2);
                if (CodeByte(ref opcode, branch, 2, 2) == (byte)Instruction.PUSH2 && CodeByte(ref opcode, branch, 2, 5) == (byte)Instruction.JUMPI)
                {
                    ref ulong word = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, TOpCount.Count));
                    ulong fallThroughGas = 3 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost;
                    if ((word | Unsafe.Add(ref word, 1) | Unsafe.Add(ref word, 2) | Unsafe.Add(ref word, 3)) != 0)
                    {
                        if (TryCharge(ref gas, fallThroughGas))
                        {
                            ip = ref Unsafe.Add(ref ip, 6);
                            nint next = NextHandler(handlers, ref ip);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                        }
                    }
                    else
                    {
                        ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                        nuint destination = CodeUInt16(ref opcode, branch, 2, 3);
                        if (destination < (nuint)AlignedStack(ref stack).CodeLength && TryCharge(ref gas, 3 * VeryLowGasCost.GasCost + jumpGas))
                        {
                            if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                            {
                                // Straight to the analysis: the opcodes before the JUMPI leave it a condition of 1 and its destination.
                                ref ulong taken = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                                SetWord(ref taken, 1);
                                SetWord(ref Unsafe.Add(ref taken, LimbsPerWord), destination);
                                head += 2;
                                sp = ref Moved(ref sp, 2);
                                gas += (nuint)jumpGas;
                                ip = ref Unsafe.Add(ref ip, 5);
                                nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OnFlag>);
                                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                            }

                            ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                            nint next = NextHandler(handlers, ref ip);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                        }
                    }
                }
            }

            nint alone = DupStep<TOpCount>.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>Installs <paramref name="fused"/> for <paramref name="first"/> followed by <paramref name="memory"/>.</summary>
        private static void FuseBeforeMemory<TFirst>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction first, Instruction memory, nint fused)
            where TFirst : struct, IStackStep
        {
            if (handlers[(int)first] == TFirst.Handler)
                SetEntry(paired, FollowerHandlersLength + ((int)first | (int)memory << 8), fused);
        }

        /// <summary>A stack step fused with an MSTORE after it, which stores the word below the step's result at it.</summary>
        /// <remarks>
        /// With too little stack or gas for both the step and the MSTORE, the step runs alone through its own handler. Once
        /// it has run, an MSTORE that needs new backing or more gas than is left runs through the MSTORE handler, as it would
        /// unfused.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMStoreAfter<TFirst>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TFirst : struct, IStackStep
        {
            // The step and the MSTORE are charged in one test; an MSTORE that does not run here pays its share back.
            if (Fits<TFirst>(head, secondInputs: 2, secondGrowth: -2) && TryCharge(ref gas, TFirst.GasCost + VeryLowGasCost.GasCost))
            {
                ref ulong end = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                TFirst.Apply(ref end, ref ip);
                head += TFirst.Growth;
                sp = ref Moved(ref sp, TFirst.Growth);
                ip = ref Unsafe.Add(ref ip, TFirst.Length);
                ref ulong offset = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if ((Unsafe.Add(ref offset, 1) | Unsafe.Add(ref offset, 2) | Unsafe.Add(ref offset, 3) | (offset >> 32)) == 0)
                {
                    // Charged in the carried gas: a separate copy would take a callee-saved register.
                    ref byte destination = ref AlignedMemory(ref state).TryPrepareWordOverwrite(offset, ref gas);
                    if (!Unsafe.IsNullRef(ref destination))
                    {
                        // The value is the word below the offset; memory holds it big-endian.
                        StoreMemoryWord(ref destination, ref offset);
                        head -= 2;
                        sp = ref Moved(ref sp, -2);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }
                }

                gas += (nuint)VeryLowGasCost.GasCost;
                nint store = Entry(&ExecuteMStoreInsideBacking);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, store);
            }

            nint alone = TFirst.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>A stack step fused with an MLOAD after it, which replaces the step's result with the word at it.</summary>
        /// <remarks>
        /// With too little stack or gas for both the step and the MLOAD, the step runs alone through its own handler. Once it
        /// has run, an MLOAD outside the active, initialized memory runs through the MLOAD handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMLoadAfter<TFirst>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TFirst : struct, IStackStep
        {
            // The step and the MLOAD are charged in one test; an MLOAD that does not run here pays its share back.
            if (Fits<TFirst>(head, secondInputs: 1, secondGrowth: 0) && ChargeUntested(ref gas, TFirst.GasCost + VeryLowGasCost.GasCost))
            {
                ref ulong end = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                TFirst.Apply(ref end, ref ip);
                head += TFirst.Growth;
                sp = ref Moved(ref sp, TFirst.Growth);
                ip = ref Unsafe.Add(ref ip, TFirst.Length);
                ref ulong slot = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if ((Unsafe.Add(ref slot, 1) | Unsafe.Add(ref slot, 2) | Unsafe.Add(ref slot, 3) | (slot >> 32)) == 0)
                {
                    ref byte source = ref AlignedMemory(ref state).GetActiveInitializedRange(slot, EvmPooledMemory.WordSize);
                    if (!Unsafe.IsNullRef(ref source))
                    {
                        LoadMemoryWord(ref slot, ref source);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }
                }

                gas += (nuint)VeryLowGasCost.GasCost;
                nint load = Entry(&ExecuteMLoadFromActiveMemory);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, load);
            }

            nint alone = TFirst.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>PUSH1 fused with an MLOAD after it of a word inside the active, initialized memory.</summary>
        /// <remarks>Every other case runs the PUSH1 alone, and the MLOAD handler after it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1MLoad(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head < EvmStack.MaxStackSize - 1 && ChargeUntested(ref gas, 2 * VeryLowGasCost.GasCost))
            {
                ref byte source = ref AlignedMemory(ref state).GetActiveInitializedRange(Unsafe.Add(ref ip, 1), EvmPooledMemory.WordSize);
                if (!Unsafe.IsNullRef(ref source))
                {
                    LoadMemoryWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref source);
                    head++;
                    sp = ref Moved(ref sp, 1);
                    ip = ref Unsafe.Add(ref ip, 3);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)(2 * VeryLowGasCost.GasCost);
            }

            nint alone = Push1Step.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>PUSH1 fused with an MSTORE after it of the top word, to a word that needs no new backing.</summary>
        /// <remarks>Every other case runs the PUSH1 alone, and the MSTORE handler after it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1MStore(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            // One unsigned test bounds the depth on both sides: the MSTORE needs a word below the pushed one.
            if ((nuint)(head - 1) < (nuint)(EvmStack.MaxStackSize - 2) && TryCharge(ref gas, 2 * VeryLowGasCost.GasCost))
            {
                // Charged in the carried gas: a separate copy would take a callee-saved register.
                ref byte destination = ref AlignedMemory(ref state).TryPrepareWordOverwrite(Unsafe.Add(ref ip, 1), ref gas);
                if (!Unsafe.IsNullRef(ref destination))
                {
                    // The value is the top word, which ends at the head; memory holds it big-endian.
                    StoreMemoryWord(ref destination, ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)));
                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 3);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)(2 * VeryLowGasCost.GasCost);
            }

            nint alone = Push1Step.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>
        /// PUSH1 fused with the JUMP or, with <typeparamref name="TConditional"/>, the JUMPI after it, as
        /// <see cref="ExecutePush2{TShape}"/> fuses a PUSH2 with them.
        /// </summary>
        /// <remarks>
        /// Code shorter than 256 bytes pushes its destinations with PUSH1. A taken jump into the code that the bitmap does
        /// not hold yet pushes and goes to <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>. Every case that
        /// could fault - short gas, a full stack or a JUMPI's condition missing - runs the PUSH1 alone, and the jump after it.
        /// <para>
        /// Where the chain carries the handler cache, the first jump that passes the bound and the bitmap tests caches the
        /// <typeparamref name="TVerified"/> variant at its PUSH1, which skips both: the destination is a constant of the
        /// code, and a destination the bitmap holds stays in it for as long as the cache lives.
        /// </para>
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1Jump<TConditional, TVerified>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TConditional : struct, IFlag
            where TVerified : struct, IFlag
        {
            if (head < EvmStack.MaxStackSize - 1 && (!TConditional.IsActive || head > 0))
            {
                if (TConditional.IsActive)
                {
                    ref ulong condition = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                    if (IsZeroWord(ref condition))
                    {
                        if (TryCharge(ref gas, VeryLowGasCost.GasCost + JumpIGasCost.GasCost))
                        {
                            head--;
                            sp = ref Moved(ref sp, -1);
                            ip = ref Unsafe.Add(ref ip, 3);
                            nint notTaken = NextHandler(handlers, ref ip);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, notTaken);
                        }

                        goto Alone;
                    }
                }

                nuint destination = Unsafe.Add(ref ip, 1);
                ulong jumpGas = JumpAndJumpDestGas<TConditional>();
                if ((TVerified.IsActive || destination < (nuint)stack.CodeLength) && TryCharge(ref gas, VeryLowGasCost.GasCost + jumpGas))
                {
                    if (!TVerified.IsActive && !stack.IsAnalyzedJumpDestination(destination))
                    {
                        // The analysis charges the jump itself.
                        gas += (nuint)jumpGas;
                        SetWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), destination);
                        ip = ref Unsafe.Add(ref ip, 2);
                        head++;
                        sp = ref Moved(ref sp, 1);
                        nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<TConditional>);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                    }

                    if (CachesHandlers && !TVerified.IsActive)
                        CacheVerified(handlers, ref ip, ref state, Entry(&ExecutePush1Jump<TConditional, OnFlag>));

                    if (TConditional.IsActive)
                    {
                        head--;
                        sp = ref Moved(ref sp, -1);
                    }

                    ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                    nint taken = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, taken);
                }
            }

        Alone:
            nint alone = Push1Step.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>Resolves the handler for the instruction at <paramref name="ip"/>, caches it, and goes on to it.</summary>
        /// <remarks>
        /// Entered where the chain carries a handler cache (see <see cref="CachesHandlers"/>) that holds nothing for the instruction
        /// yet. A tagged entry of the paired table is the handler that resolves it (see <see cref="ResolverTag{TResolver}"/>), which
        /// this goes on to instead. So this handler, entered once for every instruction a code reaches, makes no call and needs no
        /// stack frame: the return address it would keep costs a store, a load and two stack adjustments a miss.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteUncached(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            nint next = HandlerAt(state.PairedHandlers, PairAt(ref ip));
            if ((next & 1) != 0)
            {
                next -= 1;
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            *HandlerSlot(handlers, ref ip) = next;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary><see cref="ExecuteUncached"/> for the shared cache that dispatch does not write: it serves checked frames and frames past the caches' memory bound.</summary>
        /// <remarks>A tagged entry goes on to its resolver, which writes no slot of this cache.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteUncachedReadOnly(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            nint next = ResolveHandler(state.PairedHandlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>
        /// Picks the handler for the instruction at <paramref name="ip"/> from the bytes after it, which are the same each time
        /// the code reaches the instruction.
        /// </summary>
        private interface IHandlerResolver
        {
            /// <summary>The handler for the instruction at <paramref name="ip"/>, which the paired table <paramref name="table"/> tags.</summary>
            static abstract nint Resolve(nint* table, ref byte ip);
        }

        /// <summary>
        /// Resolves the instruction at <paramref name="ip"/> with <typeparamref name="TResolver"/>, caches the handler where the
        /// slot is still empty in a cache that dispatch writes, and goes on to it.
        /// </summary>
        /// <remarks>
        /// The tagged entries of the paired table lead here (see <see cref="ResolverTag{TResolver}"/>), from a miss of the handler
        /// cache or from any handler that resolves through the table. Only an empty slot of a cache that dispatch writes takes
        /// the handler, so the shared cache stays as it is, and so does a slot that already holds a handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteResolved<TResolver>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TResolver : struct, IHandlerResolver
        {
            nint next = TResolver.Resolve(state.PairedHandlers, ref ip);
            nint* slot = HandlerSlot(handlers, ref ip);
            // ZisK's shared cache holds ExecuteUncachedReadOnly; Airbender's empty slots are zero in both caches.
            if (ZiskFlag.IsActive ? *slot == Entry(&ExecuteUncached) : state.HandlerCacheWritable && *slot == 0)
                *slot = next;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>
        /// The tagged entry of the paired table for an instruction whose handler <typeparamref name="TResolver"/> picks: its
        /// resolving handler, odd. All real handlers are aligned, so the low bit tells the two apart.
        /// </summary>
        private static nint ResolverTag<TResolver>() where TResolver : struct, IHandlerResolver =>
            Entry(&ExecuteResolved<TResolver>) | 1;

        /// <summary>A PUSH1 with no mask to recognize: the entry ahead of the pairs for the opcode after it.</summary>
        private struct Push1FollowerResolver : IHandlerResolver
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static nint Resolve(nint* table, ref byte ip) => FollowerHandlerAt(table, Unsafe.Add(ref ip, 2));
        }

        /// <summary><c>PUSH1 1</c>, which may start the mask <c>PUSH1 1 PUSH1 n SHL SUB</c>.</summary>
        private struct Push1OneResolver : IHandlerResolver
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static nint Resolve(nint* table, ref byte ip)
            {
                byte following = Unsafe.Add(ref ip, 2);
                if (following == (byte)Instruction.PUSH1 && Unsafe.Add(ref ip, 3) == 1 &&
                    Unsafe.Add(ref ip, 4) == (byte)Instruction.PUSH1 && Unsafe.Add(ref ip, 6) == (byte)Instruction.SHL &&
                    Unsafe.Add(ref ip, 7) == (byte)Instruction.SUB)
                {
                    return Unsafe.Add(ref ip, 8) == (byte)Instruction.AND
                        ? Entry(&ExecutePush1OneMask<AndShape>)
                        : Entry(&ExecutePush1OneMask<NoFusionShape>);
                }

                return FollowerHandlerAt(table, following);
            }
        }

        /// <summary><c>DUP1 PUSH4</c>, which may start a selector test.</summary>
        private struct Dup1Resolver : IHandlerResolver
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static nint Resolve(nint* table, ref byte ip) =>
                // Without the branch the selector's handler runs DUP1 alone.
                Unsafe.Add(ref ip, 6) == (byte)Instruction.EQ && Unsafe.Add(ref ip, 7) == (byte)Instruction.PUSH2 &&
                Unsafe.Add(ref ip, 10) == (byte)Instruction.JUMPI
                    ? Entry(&ExecuteDup1Selector<Push2JumpIShape>)
                    : Entry(&ExecuteDup1<NoFusionShape>);
        }

        /// <summary>PUSH2, with the jump, POP or gas test that follows it.</summary>
        private struct Push2Resolver : IHandlerResolver
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static nint Resolve(nint* table, ref byte ip)
            {
                byte branch = Unsafe.Add(ref ip, 3);
                return branch == (byte)Instruction.JUMP ? Entry(&ExecutePush2<JumpShape>)
                    : branch == (byte)Instruction.JUMPI ? Entry(&ExecutePush2<JumpIShape>)
                    : branch == (byte)Instruction.POP ? Entry(&ExecutePush2<PopShape>)
                    : branch == (byte)Instruction.GAS && Unsafe.Add(ref ip, 4) == (byte)Instruction.LT && Unsafe.Add(ref ip, 5) == (byte)Instruction.PUSH1 &&
                        Unsafe.Add(ref ip, 7) == (byte)Instruction.JUMPI ? Entry(&ExecutePush2<GasTestShape>)
                    : Entry(&ExecutePush2<NoFusionShape>);
            }
        }

        /// <summary>A comparison, with the branch that follows it.</summary>
        private struct ConditionResolver<TCondition> : IHandlerResolver where TCondition : struct, IStackCondition
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static nint Resolve(nint* table, ref byte ip) => ConditionHandler<TCondition>(ref ip);
        }

        /// <summary>The tagged entry for the comparison <paramref name="opcode"/>.</summary>
        private static nint ConditionResolverTag(Instruction opcode) => opcode switch
        {
            Instruction.ISZERO => ResolverTag<ConditionResolver<IsZeroCondition>>(),
            Instruction.EQ => ResolverTag<ConditionResolver<EqualCondition>>(),
            Instruction.LT => ResolverTag<ConditionResolver<LessThanCondition>>(),
            Instruction.GT => ResolverTag<ConditionResolver<GreaterThanCondition>>(),
            Instruction.SLT => ResolverTag<ConditionResolver<SignedLessThanCondition>>(),
            Instruction.SGT => ResolverTag<ConditionResolver<SignedGreaterThanCondition>>(),
            _ => throw new ArgumentOutOfRangeException(nameof(opcode)),
        };

        /// <summary>The base opcode row for the cache, with ordinary shapes resolved and multi-byte lookups tagged.</summary>
        internal static nint[] CachedBaseRow(ReadOnlySpan<nint> handlers)
        {
            nint[] tagged = handlers.ToArray();
            ReplaceTested<IsZeroCondition>(tagged, Instruction.ISZERO);
            ReplaceTested<EqualCondition>(tagged, Instruction.EQ);
            ReplaceTested<LessThanCondition>(tagged, Instruction.LT);
            ReplaceTested<GreaterThanCondition>(tagged, Instruction.GT);
            ReplaceTested<SignedLessThanCondition>(tagged, Instruction.SLT);
            ReplaceTested<SignedGreaterThanCondition>(tagged, Instruction.SGT);
            ReplaceTested(tagged, Instruction.PUSH2, Entry(&ExecutePush2<TestedShape>), ResolverTag<Push2Resolver>());
            ReplaceTested(tagged, Instruction.DUP1, Entry(&ExecuteDup1<TestedShape>), Entry(&ExecuteDup1<NoFusionShape>));
            ReplaceTested(tagged, Instruction.POP, Entry(&ExecutePop<TestedShape>), Entry(&ExecutePop<NoFusionShape>));
            return tagged;
        }

        private static void ReplaceTested(nint[] tagged, Instruction opcode, nint tested, nint replacement)
        {
            if (tagged[(int)opcode] == tested)
                tagged[(int)opcode] = replacement;
        }

        private static void ReplaceTested<TCondition>(nint[] tagged, Instruction comparison) where TCondition : struct, IStackCondition =>
            ReplaceTested(tagged, comparison, Entry(&ExecuteCondition<TCondition, TestedShape>), Entry(&ExecuteCondition<TCondition, NoFusionShape>));

        /// <summary>The handler that <paramref name="table"/> leads to for the instruction at <paramref name="ip"/>.</summary>
        /// <remarks>
        /// A tagged entry leads to its resolving handler, which picks the variant of a handler for the bytes that follow its
        /// opcode, caches it where it may, and goes on to it.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint ResolveHandler(nint* table, ref byte ip) => HandlerAt(table, PairAt(ref ip)) & ~(nint)1;

        /// <summary>PUSH1, which goes on to the entry ahead of the pairs for the opcode after it: a fused pair, or <see cref="ExecutePush1"/>.</summary>
        /// <remarks>
        /// Most PUSH1s run in a fused pair with the opcode after them, so the extra dispatch the others take costs less
        /// than the dispatches the pairs save.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1ByFollower(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            nint next = FollowerHandlerAt(FollowerTable(handlers, ref state), Unsafe.Add(ref ip, 2));
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>
        /// <see cref="ExecutePush1ByFollower"/> for a PUSH1 of 1, which also runs <c>PUSH1 1 PUSH1 1 PUSH1 n SHL SUB</c>, the
        /// mask of the low n bits, as one step, with the AND after it that usually applies it.
        /// </summary>
        /// <remarks>
        /// Compilers build the 160-bit address mask this way. With too little gas or stack for the whole sequence, it
        /// runs opcode by opcode, so each opcode faults where it would unfused.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1OneByFollower(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            // The mask runs in a handler of its own, which needs a frame: a PUSH1 1 before anything else keeps none.
            byte following = Unsafe.Add(ref ip, 2);
            nint next = following == (byte)Instruction.PUSH1 && Unsafe.Add(ref ip, 3) == 1
                ? Entry(&ExecutePush1OneMask<TestedShape>)
                : FollowerHandlerAt(FollowerTable(handlers, ref state), following);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary><see cref="ExecutePush1OneByFollower"/> where another PUSH1 1 follows: the low-bits mask when the rest of its sequence does.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecutePush1OneMask<TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TShape : struct, ICodeShape
        {
            ref byte opcode = ref ip;
            // The variants for the whole sequence know its bytes: with the AND after it, or without.
            byte following = TShape.Kind == TestedShape.Kind ? Unsafe.Add(ref opcode, 2) : (byte)Instruction.PUSH1;
            if (TShape.Kind != TestedShape.Kind ||
                (following == (byte)Instruction.PUSH1 && Unsafe.Add(ref opcode, 3) == 1 && Unsafe.Add(ref opcode, 4) == (byte)Instruction.PUSH1 &&
                 Unsafe.Add(ref opcode, 6) == (byte)Instruction.SHL && Unsafe.Add(ref opcode, 7) == (byte)Instruction.SUB))
            {
                int bits = Unsafe.Add(ref opcode, 5);
                if (TShape.Kind == TestedShape.Kind ? Unsafe.Add(ref opcode, 8) == (byte)Instruction.AND : TShape.Kind == AndShape.Kind)
                {
                    // The three pushes go above the word the AND reads.
                    if ((nuint)(head - 1) < (nuint)(EvmStack.MaxStackSize - 4) && ChargeUntested(ref gas, 6 * VeryLowGasCost.GasCost))
                    {
                        ref ulong word = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                        word &= LowBitsOfLimb(bits, 0);
                        Unsafe.Add(ref word, 1) &= LowBitsOfLimb(bits, 1);
                        Unsafe.Add(ref word, 2) &= LowBitsOfLimb(bits, 2);
                        Unsafe.Add(ref word, 3) &= LowBitsOfLimb(bits, 3);
                        ip = ref Unsafe.Add(ref ip, 9);
                        nint masked = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, masked);
                    }
                }
                else if (head < EvmStack.MaxStackSize - 3 && ChargeUntested(ref gas, 5 * VeryLowGasCost.GasCost))
                {
                    ref ulong mask = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                    mask = LowBitsOfLimb(bits, 0);
                    Unsafe.Add(ref mask, 1) = LowBitsOfLimb(bits, 1);
                    Unsafe.Add(ref mask, 2) = LowBitsOfLimb(bits, 2);
                    Unsafe.Add(ref mask, 3) = LowBitsOfLimb(bits, 3);
                    head++;
                    sp = ref Moved(ref sp, 1);
                    ip = ref Unsafe.Add(ref ip, 8);
                    nint pushed = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, pushed);
                }
            }

            nint next = FollowerHandlerAt(FollowerTable(handlers, ref state), following);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>The limb <paramref name="limb"/> of the mask of the low <paramref name="bits"/> bits of a word.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong LowBitsOfLimb(int bits, int limb)
        {
            int inLimb = bits - limb * 64;
            return inLimb >= 64 ? ulong.MaxValue : inLimb <= 0 ? 0 : (1UL << inLimb) - 1;
        }

        /// <summary>Whether the <c>TOpCount.Count</c> bytes at <paramref name="immediates"/> are all 0xff.</summary>
        /// <remarks>
        /// Where <see cref="StrictAlignmentFlag"/> is on, the bytes are ANDed one at a time: a misaligned wide read would
        /// assemble them from bytes behind an alignment test anyway.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsOnesMask<TOpCount>(ref byte immediates) where TOpCount : struct, EvmInstructions.IOpCount
        {
            if (StrictAlignmentFlag.IsActive)
                return ZkEvmBitOperations.AreAllOnes(ref immediates, TOpCount.Count);

            return TOpCount.Count == 4
                ? Unsafe.ReadUnaligned<uint>(ref immediates) == uint.MaxValue
                : (Unsafe.ReadUnaligned<ulong>(ref immediates) & Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref immediates, 8))) == ulong.MaxValue &&
                    Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref immediates, 16)) == uint.MaxValue;
        }

        /// <summary>Installs <see cref="ExecuteOnesMask{TOpCount}"/> for <paramref name="push"/> where its first immediate is 0xff.</summary>
        private static void FuseOnesMask<TOpCount>(ReadOnlySpan<nint> handlers, nint[] paired, Instruction push)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            if (handlers[(int)push] == Entry(&ExecutePush<TOpCount>) && handlers[(int)Instruction.AND] == BinaryStep<AndOperation>.Handler)
                SetEntry(paired, FollowerHandlersLength + ((int)push | byte.MaxValue << 8), Entry(&ExecuteOnesMask<TOpCount>));
        }

        /// <summary>
        /// PUSH4 or PUSH20 of all 0xff bytes, the uint32 or address mask, fused with the AND after it, which keeps the low
        /// 32 or 160 bits of the word below.
        /// </summary>
        /// <remarks>
        /// The entry is keyed on the mask's first byte, so the rest of it and the AND are tested here. Every other case
        /// runs the push alone.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteOnesMask<TOpCount>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            Debug.Assert(TOpCount.Count is 4 or 20);
            // One unsigned test bounds the depth on both sides: the AND needs a word below the pushed one.
            if ((nuint)(head - 1) < (nuint)(EvmStack.MaxStackSize - 2) && ChargeUntested(ref gas, 2 * VeryLowGasCost.GasCost))
            {
                ref byte immediates = ref Unsafe.Add(ref ip, 1);
                // The AND first: the mask is often pushed for another use, and it is the cheaper test.
                if (Unsafe.Add(ref immediates, TOpCount.Count) == (byte)Instruction.AND && IsOnesMask<TOpCount>(ref immediates))
                {
                    ref ulong word = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                    if (TOpCount.Count == 4)
                    {
                        SetWord(ref word, word & uint.MaxValue);
                    }
                    else
                    {
                        Unsafe.Add(ref word, 2) &= uint.MaxValue;
                        Unsafe.Add(ref word, 3) = 0;
                    }

                    ip = ref Unsafe.Add(ref ip, TOpCount.Count + 2);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)(2 * VeryLowGasCost.GasCost);
            }

            nint alone = Entry(&ExecutePush<TOpCount>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>Two opcodes of fixed cost that only rearrange or combine the words on top of the stack, run as one step.</summary>
        /// <remarks>
        /// Saves the second opcode its dispatch and its own stack and gas tests. With too little gas or stack for both,
        /// the first runs alone through its own handler, so each opcode faults where it would unfused.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePair<TFirst, TSecond>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TFirst : struct, IStackStep
            where TSecond : struct, IStackStep
        {
            if (Fits<TFirst, TSecond>(head) && ChargeUntested(ref gas, TFirst.GasCost + TSecond.GasCost))
            {
                ref ulong end = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                if (typeof(TFirst) == typeof(Push1Step) && TSecond.TakesPushedByte)
                {
                    TSecond.ApplyToPushedByte(ref end, Unsafe.Add(ref ip, 1));
                }
                else if (typeof(TFirst) == typeof(Push0Step) && TSecond.TakesPushedByte)
                {
                    TSecond.ApplyToPushedByte(ref end, 0);
                }
                else if (TFirst.DupDepth > 0 && TSecond.TakesDuplicate)
                {
                    TSecond.ApplyToDuplicate(ref end, TFirst.DupDepth);
                }
                else if (typeof(TSecond) == typeof(PopStep) && TFirst.SwapDepth > 0)
                {
                    // The swapped-down word is the one the POP drops, so only the top moves.
                    ref ulong top = ref Unsafe.Subtract(ref end, LimbsPerWord);
                    CopyWord(ref top, ref Unsafe.Subtract(ref top, TFirst.SwapDepth * LimbsPerWord));
                }
                else
                {
                    TFirst.Apply(ref end, ref ip);
                    TSecond.Apply(ref Unsafe.Add(ref end, TFirst.Growth * LimbsPerWord), ref Unsafe.Add(ref ip, TFirst.Length));
                }
                head += TFirst.Growth + TSecond.Growth;
                sp = ref Moved(ref sp, TFirst.Growth + TSecond.Growth);
                ip = ref Unsafe.Add(ref ip, TFirst.Length + TSecond.Length);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint alone = TFirst.Handler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, alone);
        }

        /// <summary>Whether a stack of <paramref name="head"/> words holds what both steps read, and has room for what they add.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Fits<TFirst, TSecond>(nint head)
            where TFirst : struct, IStackStep
            where TSecond : struct, IStackStep =>
            Fits<TFirst>(head, TSecond.Inputs, TSecond.Growth);

        /// <summary>
        /// Whether a stack of <paramref name="head"/> words holds what a step and the opcode after it read, and has room
        /// for what they add.
        /// </summary>
        /// <param name="head">The stack's depth.</param>
        /// <param name="secondInputs">How many words the second opcode needs.</param>
        /// <param name="secondGrowth">How many words the second opcode adds, or removes when negative.</param>
        /// <remarks>Both bounds are constants, so a bounded range takes one unsigned test.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Fits<TFirst>(nint head, int secondInputs, int secondGrowth)
            where TFirst : struct, IStackStep
        {
            // Not Math.Max, which leaves the bound in a register where the depth test can take it as an immediate.
            int lowest = TFirst.Inputs > secondInputs - TFirst.Growth ? TFirst.Inputs : secondInputs - TFirst.Growth;
            if (TFirst.Growth <= 0 && secondGrowth <= 0)
                return head >= lowest;

            // A step that grows the stack needs a free slot above the words it starts from.
            int limit = Math.Min(
                TFirst.Growth > 0 ? EvmStack.MaxStackSize - 1 : int.MaxValue,
                secondGrowth > 0 ? EvmStack.MaxStackSize - 1 - TFirst.Growth : int.MaxValue);
            return (nuint)(head - lowest) < (nuint)(limit - lowest);
        }

        /// <summary>An opcode that <see cref="ExecutePair{TFirst, TSecond}"/> can run as either step.</summary>
        internal interface IStackStep
        {
            /// <summary>How many words the opcode needs on the stack.</summary>
            static abstract int Inputs { get; }

            /// <summary>How many words the opcode adds to the stack, or removes from it when negative.</summary>
            static abstract int Growth { get; }

            /// <summary>The opcode's fixed gas cost.</summary>
            static abstract ulong GasCost { get; }

            /// <summary>The opcode's guest handler, which runs it alone.</summary>
            static abstract nint Handler { get; }

            /// <summary>How many bytes the opcode takes in the code, its immediates included.</summary>
            static virtual int Length => 1;

            /// <summary>How deep below the top the word a SWAP exchanges it with lies, or 0 for any other opcode.</summary>
            static virtual int SwapDepth => 0;

            /// <summary>How deep the word a DUP copies lies, counting the top as 1, or 0 for any other opcode.</summary>
            static virtual int DupDepth => 0;

            /// <summary>Whether <see cref="ApplyToDuplicate"/> runs the opcode after a DUP without the copied word.</summary>
            static virtual bool TakesDuplicate => false;

            /// <summary>Runs the opcode as if a DUP had just copied the word <paramref name="depth"/> deep onto the stack, without copying it.</summary>
            /// <param name="end">The limb above the top word before the DUP.</param>
            /// <param name="depth">The DUP's depth, counting the top as 1.</param>
            static virtual void ApplyToDuplicate(ref ulong end, int depth) { }

            /// <summary>Runs the opcode on the words below <paramref name="end"/>, the limb above the top word.</summary>
            /// <param name="end">The limb above the top word.</param>
            /// <param name="opcode">The opcode in the code, which its immediates follow.</param>
            static abstract void Apply(ref ulong end, ref byte opcode);

            /// <summary>Whether <see cref="ApplyToPushedByte"/> runs the opcode after a PUSH1 without the pushed word.</summary>
            static virtual bool TakesPushedByte => false;

            /// <summary>Runs the opcode as if a PUSH1 of <paramref name="pushed"/> had just pushed it, without writing it.</summary>
            /// <param name="end">The limb above the top word before the push.</param>
            /// <param name="pushed">The PUSH1's immediate.</param>
            static virtual void ApplyToPushedByte(ref ulong end, ulong pushed) { }
        }

        /// <summary>DUPn as a step of a fused pair.</summary>
        internal readonly struct DupStep<TOpCount> : IStackStep
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            public static int Inputs => TOpCount.Count;
            public static int Growth => 1;
            public static ulong GasCost => VeryLowGasCost.GasCost;
            public static int DupDepth => TOpCount.Count;

            public static nint Handler
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TOpCount) == typeof(EvmInstructions.Op1)
                    ? Entry(&ExecuteDup1<TestedShape>)
                    : Entry(&ExecuteDup<TOpCount>);
            }

            /// <remarks>The source is addressed off the copy itself, so each access folds its constant into its own offset.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode)
            {
                nint source = -TOpCount.Count * LimbsPerWord;
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.Copy(Unsafe.AsPointer(ref end), Unsafe.AsPointer(ref Unsafe.Add(ref end, source)));
                    return;
                }

                if (ZiskFlag.IsActive)
                {
                    CopyWord(ref Unsafe.Add(ref end, source), ref end);
                    return;
                }

                end = Unsafe.Add(ref end, source);
                Unsafe.Add(ref end, 1) = Unsafe.Add(ref end, source + 1);
                Unsafe.Add(ref end, 2) = Unsafe.Add(ref end, source + 2);
                Unsafe.Add(ref end, 3) = Unsafe.Add(ref end, source + 3);
            }
        }

        /// <summary>SWAPn as a step of a fused pair.</summary>
        internal readonly struct SwapStep<TOpCount> : IStackStep
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            public static int Inputs => TOpCount.Count + 1;
            public static int Growth => 0;
            public static ulong GasCost => VeryLowGasCost.GasCost;
            public static int SwapDepth => TOpCount.Count;

            public static nint Handler => Entry(&ExecuteSwap<TOpCount>);

            public static bool TakesPushedByte => true;

            /// <remarks>The word n deep comes up above the old top, and the pushed byte takes its place.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToPushedByte(ref ulong end, ulong pushed)
            {
                nint source = -TOpCount.Count * LimbsPerWord;
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.Copy(Unsafe.AsPointer(ref end), Unsafe.AsPointer(ref Unsafe.Add(ref end, source)));
                }
                else if (ZiskFlag.IsActive)
                {
                    CopyWord(ref Unsafe.Add(ref end, source), ref end);
                }
                else
                {
                    end = Unsafe.Add(ref end, source);
                    Unsafe.Add(ref end, 1) = Unsafe.Add(ref end, source + 1);
                    Unsafe.Add(ref end, 2) = Unsafe.Add(ref end, source + 2);
                    Unsafe.Add(ref end, 3) = Unsafe.Add(ref end, source + 3);
                }

                SetWord(ref Unsafe.Add(ref end, source), pushed);
            }

            /// <remarks>
            /// On Airbender and ZisK the slot above the top, which every stack has, is the exchange's scratch word: there a
            /// word copy is a single instruction, against the eight loads and stores of a swap one limb pair at a time.
            /// </remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode)
            {
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.Swap(
                        Unsafe.AsPointer(ref Unsafe.Add(ref end, -LimbsPerWord)),
                        Unsafe.AsPointer(ref Unsafe.Add(ref end, -(TOpCount.Count + 1) * LimbsPerWord)),
                        Unsafe.AsPointer(ref end));
                    return;
                }

                if (ZiskFlag.IsActive)
                {
                    CopyWord(ref Unsafe.Add(ref end, -LimbsPerWord), ref end);
                    CopyWord(ref Unsafe.Add(ref end, -(TOpCount.Count + 1) * LimbsPerWord), ref Unsafe.Add(ref end, -LimbsPerWord));
                    CopyWord(ref end, ref Unsafe.Add(ref end, -(TOpCount.Count + 1) * LimbsPerWord));
                    return;
                }

                SwapLimbs(ref end, -LimbsPerWord, -(TOpCount.Count + 1) * LimbsPerWord);
                SwapLimbs(ref end, 1 - LimbsPerWord, 1 - (TOpCount.Count + 1) * LimbsPerWord);
                SwapLimbs(ref end, 2 - LimbsPerWord, 2 - (TOpCount.Count + 1) * LimbsPerWord);
                SwapLimbs(ref end, 3 - LimbsPerWord, 3 - (TOpCount.Count + 1) * LimbsPerWord);
            }
        }

        /// <summary>POP as a step of a fused pair.</summary>
        internal readonly struct PopStep : IStackStep
        {
            public static int Inputs => 1;
            public static int Growth => -1;
            public static ulong GasCost => BaseGasCost.GasCost;

            public static nint Handler => Entry(&ExecutePop<TestedShape>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode) { }
        }

        /// <summary>PUSH1 as a step of a fused pair.</summary>
        internal readonly struct Push1Step : IStackStep
        {
            public static int Inputs => 0;
            public static int Growth => 1;
            public static ulong GasCost => VeryLowGasCost.GasCost;
            public static int Length => 2;

            public static nint Handler => Entry(&ExecutePush1);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode) => SetWord(ref end, Unsafe.Add(ref opcode, 1));
        }

        /// <summary>NOT as a step of a fused pair.</summary>
        internal readonly struct NotStep : IStackStep
        {
            public static int Inputs => 1;
            public static int Growth => 0;
            public static ulong GasCost => VeryLowGasCost.GasCost;

            public static nint Handler => Entry(&ExecuteNot);

            public static bool TakesPushedByte => true;

            /// <remarks>The inverted byte lands in the slot the push would have taken.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToPushedByte(ref ulong end, ulong pushed)
            {
                end = ~pushed;
                Unsafe.Add(ref end, 1) = ulong.MaxValue;
                Unsafe.Add(ref end, 2) = ulong.MaxValue;
                Unsafe.Add(ref end, 3) = ulong.MaxValue;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode)
            {
                Unsafe.Add(ref end, -4) = ~Unsafe.Add(ref end, -4);
                Unsafe.Add(ref end, -3) = ~Unsafe.Add(ref end, -3);
                Unsafe.Add(ref end, -2) = ~Unsafe.Add(ref end, -2);
                Unsafe.Add(ref end, -1) = ~Unsafe.Add(ref end, -1);
            }
        }

        /// <summary>PUSH0 as a step of a fused pair.</summary>
        /// <remarks>Its zero is a pushed byte to the steps that take one.</remarks>
        internal readonly struct Push0Step : IStackStep
        {
            public static int Inputs => 0;
            public static int Growth => 1;
            public static ulong GasCost => BaseGasCost.GasCost;

            public static nint Handler => Entry(&ExecutePushValue<ZeroValue>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode) => SetWord(ref end, 0);
        }

        /// <summary>SHL as a step of a fused pair; a shift of 256 or more clears the word.</summary>
        internal readonly struct ShiftLeftStep : IStackStep
        {
            public static int Inputs => 2;
            public static int Growth => -1;
            public static ulong GasCost => VeryLowGasCost.GasCost;
            public static bool TakesPushedByte => true;

            /// <remarks>A pushed byte is a shift below 256.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToPushedByte(ref ulong end, ulong pushed)
            {
                // The slot the PUSH1 would have taken is free.
                if (AirbenderArithmetic.IsAvailable)
                    AirbenderArithmetic.ShiftLeft(Unsafe.AsPointer(ref Unsafe.Subtract(ref end, LimbsPerWord)), (int)pushed);
                else
                    ShiftLeft(ref Unsafe.Subtract(ref end, LimbsPerWord), (int)pushed);
            }

            public static nint Handler => Entry(&ExecuteShl);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode)
            {
                ref ulong shift = ref Unsafe.Subtract(ref end, LimbsPerWord);
                ref ulong value = ref Unsafe.Subtract(ref shift, LimbsPerWord);
                ulong bits = shift;
                if ((Unsafe.Add(ref shift, 1) | Unsafe.Add(ref shift, 2) | Unsafe.Add(ref shift, 3) | (bits >> 8)) == 0)
                {
                    if (AirbenderArithmetic.IsAvailable)
                        AirbenderArithmetic.ShiftLeft(Unsafe.AsPointer(ref value), (int)bits);
                    else
                        ShiftLeft(ref value, (int)bits);
                }
                else
                    SetWord(ref value, 0);
            }
        }

        /// <summary>SHR as a step of a fused pair; a shift of 256 or more clears the word.</summary>
        internal readonly struct ShiftRightStep : IStackStep
        {
            public static int Inputs => 2;
            public static int Growth => -1;
            public static ulong GasCost => VeryLowGasCost.GasCost;
            public static bool TakesPushedByte => true;

            /// <remarks>A pushed byte is a shift below 256.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToPushedByte(ref ulong end, ulong pushed)
            {
                // The slot the PUSH1 would have taken is free.
                if (AirbenderArithmetic.IsAvailable)
                    AirbenderArithmetic.ShiftRight(Unsafe.AsPointer(ref Unsafe.Subtract(ref end, LimbsPerWord)), (int)pushed);
                else
                    ShiftRight(ref Unsafe.Subtract(ref end, LimbsPerWord), (int)pushed);
            }

            public static nint Handler => Entry(&ExecuteShr);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode)
            {
                ref ulong shift = ref Unsafe.Subtract(ref end, LimbsPerWord);
                ref ulong value = ref Unsafe.Subtract(ref shift, LimbsPerWord);
                ulong bits = shift;
                if ((Unsafe.Add(ref shift, 1) | Unsafe.Add(ref shift, 2) | Unsafe.Add(ref shift, 3) | (bits >> 8)) == 0)
                {
                    if (AirbenderArithmetic.IsAvailable)
                        AirbenderArithmetic.ShiftRight(Unsafe.AsPointer(ref value), (int)bits);
                    else
                        ShiftRight(ref value, (int)bits);
                }
                else
                    SetWord(ref value, 0);
            }
        }

        /// <summary>MUL as a step of a fused pair, in the ZisK guest only.</summary>
        /// <remarks>Every width takes the <c>mul</c> zkvmcall, written over the second word.</remarks>
        internal readonly struct MulStep : IStackStep
        {
            public static int Inputs => 2;
            public static int Growth => -1;
            public static ulong GasCost => LowGasCost.GasCost;
            public static nint Handler => Entry(&ExecuteMul);
            public static bool TakesDuplicate => true;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode) =>
                Multiply(ref Unsafe.Subtract(ref end, LimbsPerWord), ref Unsafe.Subtract(ref end, 2 * LimbsPerWord));

            /// <remarks>The copy is the top factor and the old top word the second, which the product replaces.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToDuplicate(ref ulong end, int depth) =>
                Multiply(ref Unsafe.Subtract(ref end, depth * LimbsPerWord), ref Unsafe.Subtract(ref end, LimbsPerWord));

            /// <summary>Replaces <paramref name="product"/> with the low 256 bits of <paramref name="factor"/> times it.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void Multiply(ref ulong factor, ref ulong product)
            {
                Debug.Assert(ZiskFlag.IsActive);
                ulong* low = (ulong*)Unsafe.AsPointer(ref product);
                ZiskArithmetic.MultiplyLow((ulong*)Unsafe.AsPointer(ref factor), low, low);
            }
        }

        /// <summary>An operation <see cref="ExecuteBinary{TOperation}"/> runs, as a step of a fused pair.</summary>
        internal readonly struct BinaryStep<TOperation> : IStackStep
            where TOperation : struct, IStackBinaryOperation
        {
            public static int Inputs => 2;
            public static int Growth => -1;
            public static ulong GasCost => TOperation.GasCost;

            public static nint Handler => Entry(&ExecuteBinary<TOperation>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end, ref byte opcode) => TOperation.Apply(ref end);

            public static bool TakesDuplicate
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TOperation) == typeof(AddOperation) || typeof(TOperation) == typeof(SubtractOperation) ||
                    typeof(TOperation) == typeof(AndOperation) || typeof(TOperation) == typeof(OrOperation) ||
                    typeof(TOperation) == typeof(XorOperation);
            }

            /// <remarks>The copy is the top operand and the old top word the second, which the result replaces.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToDuplicate(ref ulong end, int depth)
            {
                ref ulong word = ref Unsafe.Subtract(ref end, LimbsPerWord);
                ref ulong copied = ref Unsafe.Subtract(ref end, depth * LimbsPerWord);
                // The delegation takes two distinct words, which a DUP1's copy is not.
                if (AirbenderArithmetic.IsAvailable && depth > 1 &&
                    (typeof(TOperation) == typeof(AddOperation) || typeof(TOperation) == typeof(SubtractOperation)))
                {
                    if (typeof(TOperation) == typeof(AddOperation))
                        AirbenderArithmetic.Add(Unsafe.AsPointer(ref word), Unsafe.AsPointer(ref copied));
                    else
                        AirbenderArithmetic.SubtractFrom(Unsafe.AsPointer(ref word), Unsafe.AsPointer(ref copied));
                    return;
                }

                if (ZiskFlag.IsActive && typeof(TOperation) == typeof(SubtractOperation))
                {
                    ulong* result = (ulong*)Unsafe.AsPointer(ref word);
                    ZiskArithmetic.Subtract((ulong*)Unsafe.AsPointer(ref copied), result, result);
                    return;
                }

                if (typeof(TOperation) == typeof(AddOperation))
                {
                    if (ZiskFlag.IsActive)
                    {
                        ulong* result = (ulong*)Unsafe.AsPointer(ref word);
                        ZiskArithmetic.Add(result, (ulong*)Unsafe.AsPointer(ref copied), result);
                        return;
                    }

                    ulong left = word;
                    ulong sum = left + copied;
                    ulong carry = sum < left ? 1UL : 0UL;
                    // Most additions add an offset or a length below 2^64, so only a carry reaches the limbs above.
                    if ((Unsafe.Add(ref copied, 1) | Unsafe.Add(ref copied, 2) | Unsafe.Add(ref copied, 3)) == 0)
                    {
                        word = sum;
                        if (carry != 0 && ++Unsafe.Add(ref word, 1) == 0 && ++Unsafe.Add(ref word, 2) == 0)
                            Unsafe.Add(ref word, 3)++;
                        return;
                    }

                    word = sum;

                    carry = AddLimbs(ref Unsafe.Add(ref word, 1), Unsafe.Add(ref copied, 1), carry);
                    carry = AddLimbs(ref Unsafe.Add(ref word, 2), Unsafe.Add(ref copied, 2), carry);
                    Unsafe.Add(ref word, 3) = Unsafe.Add(ref word, 3) + Unsafe.Add(ref copied, 3) + carry;
                }
                else if (typeof(TOperation) == typeof(SubtractOperation))
                {
                    ulong borrow = 0;
                    borrow = SubtractLimbs(ref word, Unsafe.Add(ref copied, 0), borrow);
                    borrow = SubtractLimbs(ref Unsafe.Add(ref word, 1), Unsafe.Add(ref copied, 1), borrow);
                    borrow = SubtractLimbs(ref Unsafe.Add(ref word, 2), Unsafe.Add(ref copied, 2), borrow);
                    Unsafe.Add(ref word, 3) = Unsafe.Add(ref copied, 3) - Unsafe.Add(ref word, 3) - borrow;
                }
                else if (typeof(TOperation) == typeof(AndOperation))
                {
                    word &= copied;
                    Unsafe.Add(ref word, 1) &= Unsafe.Add(ref copied, 1);
                    Unsafe.Add(ref word, 2) &= Unsafe.Add(ref copied, 2);
                    Unsafe.Add(ref word, 3) &= Unsafe.Add(ref copied, 3);
                }
                else if (typeof(TOperation) == typeof(OrOperation))
                {
                    word |= copied;
                    Unsafe.Add(ref word, 1) |= Unsafe.Add(ref copied, 1);
                    Unsafe.Add(ref word, 2) |= Unsafe.Add(ref copied, 2);
                    Unsafe.Add(ref word, 3) |= Unsafe.Add(ref copied, 3);
                }
                else if (typeof(TOperation) == typeof(XorOperation))
                {
                    word ^= copied;
                    Unsafe.Add(ref word, 1) ^= Unsafe.Add(ref copied, 1);
                    Unsafe.Add(ref word, 2) ^= Unsafe.Add(ref copied, 2);
                    Unsafe.Add(ref word, 3) ^= Unsafe.Add(ref copied, 3);
                }
            }

            /// <summary>Adds <paramref name="addend"/> and <paramref name="carry"/> into <paramref name="limb"/>, and returns the carry out.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong AddLimbs(ref ulong limb, ulong addend, ulong carry)
            {
                ulong left = limb;
                ulong sum = left + addend;
                ulong carryOut = sum < left ? 1UL : 0UL;
                sum += carry;
                carryOut += sum < carry ? 1UL : 0UL;
                limb = sum;
                return carryOut;
            }

            /// <summary>Replaces <paramref name="limb"/> with <paramref name="minuend"/> less it and <paramref name="borrow"/>, and returns the borrow out.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong SubtractLimbs(ref ulong limb, ulong minuend, ulong borrow)
            {
                ulong subtrahend = limb;
                ulong difference = minuend - subtrahend;
                ulong borrowOut = minuend < subtrahend ? 1UL : 0UL;
                borrowOut += difference < borrow ? 1UL : 0UL;
                limb = difference - borrow;
                return borrowOut;
            }

            public static bool TakesPushedByte
            {
                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                get => typeof(TOperation) == typeof(AddOperation) || typeof(TOperation) == typeof(SubtractOperation) ||
                    typeof(TOperation) == typeof(AndOperation) || typeof(TOperation) == typeof(OrOperation) ||
                    typeof(TOperation) == typeof(XorOperation) || typeof(TOperation) == typeof(ArithmeticShiftRightOperation);
            }

            /// <remarks>The pushed byte is the top operand and the old top word the second, which the result replaces.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void ApplyToPushedByte(ref ulong end, ulong pushed)
            {
                ref ulong word = ref Unsafe.Subtract(ref end, LimbsPerWord);
                if (typeof(TOperation) == typeof(AddOperation) && IntPtr.Size == sizeof(uint))
                {
                    // A 32-bit guest adds to the low word alone: the 64-bit limb sum and compare cost three times as much.
                    ref uint low = ref Unsafe.As<ulong, uint>(ref word);
                    uint sum = low + (uint)pushed;
                    low = sum;
                    for (int i = 1; sum < (uint)pushed && i < 2 * LimbsPerWord; i++)
                        sum = ++Unsafe.Add(ref low, i) == 0 ? 0 : uint.MaxValue;
                }
                else if (typeof(TOperation) == typeof(AddOperation))
                {
                    ulong sum = word + pushed;
                    word = sum;
                    // A carry out of the low limb runs on until it meets a limb it does not wrap.
                    if (sum < pushed && ++Unsafe.Add(ref word, 1) == 0 && ++Unsafe.Add(ref word, 2) == 0)
                        Unsafe.Add(ref word, 3)++;
                }
                else if (typeof(TOperation) == typeof(SubtractOperation))
                {
                    // The pushed byte less the old top word, whose upper limbs only take from zero.
                    ulong low = word;
                    ulong borrow = pushed < low ? 1UL : 0UL;
                    word = pushed - low;
                    ulong limb = Unsafe.Add(ref word, 1);
                    Unsafe.Add(ref word, 1) = 0 - limb - borrow;
                    borrow = (limb | borrow) != 0 ? 1UL : 0UL;
                    limb = Unsafe.Add(ref word, 2);
                    Unsafe.Add(ref word, 2) = 0 - limb - borrow;
                    borrow = (limb | borrow) != 0 ? 1UL : 0UL;
                    Unsafe.Add(ref word, 3) = 0 - Unsafe.Add(ref word, 3) - borrow;
                }
                else if (typeof(TOperation) == typeof(AndOperation))
                {
                    SetWord(ref word, word & pushed);
                }
                else if (typeof(TOperation) == typeof(OrOperation))
                {
                    word |= pushed;
                }
                else if (typeof(TOperation) == typeof(XorOperation))
                {
                    word ^= pushed;
                }
                else if (typeof(TOperation) == typeof(ArithmeticShiftRightOperation))
                {
                    // The slot the PUSH1 would have taken is free.
                    if (AirbenderArithmetic.IsAvailable)
                        AirbenderArithmetic.ShiftRightArithmetic(Unsafe.AsPointer(ref word), (int)pushed);
                    else
                        ShiftRight(ref word, (int)pushed, arithmetic: true);
                }
            }
        }
    }
}
