// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Evm;

/// <remarks>
/// <para>
/// Compiled segments: straight runs of a profiled code's hot instructions, each compiled ahead of time into one
/// dispatch handler that keeps the stack words in registers (see <c>Nethermind.Stateless.AotGenerator</c>). When a code
/// gets its handler cache, the handlers of its segments go into the slots where the segments start, so dispatch runs
/// them as it would any other handler. A code is matched by the keccak its cache entry carries, which is the hash of
/// its bytes (see <see cref="CodeAnalysis.CodeInfo.CodeHash"/>), and by its length.
/// </para>
/// <para>
/// A segment runs only with gas for all of it and room on the stack for all of it; otherwise its first instruction
/// goes to <see cref="RawCalliHelper.AotFallback"/>, which runs it as the interpreter would. An instruction inside
/// the segment it cannot run in line writes back the stack, charges what ran before it and goes there too.
/// </para>
/// </remarks>
public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <summary>Records which fork-dependent opcodes the transaction's spec enables, for the segments installed during it.</summary>
    partial void PrepareCompiledSegments(IReleaseSpec spec) => RawCalliHelper.CompiledSegmentForks = CompiledSegmentForksOf(spec);

    private static byte CompiledSegmentForksOf(IReleaseSpec spec) =>
        (byte)((spec.IncludePush0Instruction ? AotSegmentForks.Push0 : 0) | (spec.ShiftOpcodesEnabled ? AotSegmentForks.Shifts : 0));

    /// <summary>Puts the compiled segments of the code with hash <paramref name="codeHash"/> that <paramref name="spec"/>
    /// can run into <paramref name="cache"/>, by position, as a new handler cache gets them.</summary>
    /// <remarks>For tests that run a segment against the interpreter.</remarks>
    internal static void InstallCompiledSegments(IReleaseSpec spec, in ValueHash256 codeHash, int codeLength, nint[] cache)
    {
        RawCalliHelper.CompiledSegmentForks = CompiledSegmentForksOf(spec);
        RawCalliHelper.InstallCompiledSegments(in codeHash, codeLength, cache);
    }

    /// <summary>The opcodes a compiled segment holds that a fork after Frontier introduced.</summary>
    private static class AotSegmentForks
    {
        public const byte Push0 = 1;
        public const byte Shifts = 2;
    }

    private static partial class RawCalliHelper
    {
        /// <summary>The <see cref="AotSegmentForks"/> the current spec enables; a segment that needs another is not installed.</summary>
        /// <remarks>Read when a code's cache is created, not when its segments run: a cache made under one spec serves
        /// later transactions under another. That holds only while a run executes one block, as a guest run does, since
        /// every transaction of a block has its spec.</remarks>
        internal static byte CompiledSegmentForks;

        private static nint[]? s_compiledSegmentHandlers;

        /// <summary>Runs the instruction at <paramref name="ip"/> as the interpreter would, for a compiled segment that leaves it.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType AotFallback(ref EvmStack stack, nuint gas, ref DispatchState state, ref byte ip, nint head, nint* handlers, ref byte code, ref byte sp) =>
            TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, ResolveHandler(state.PairedHandlers, ref ip));

        /// <summary>
        /// For a compiled store outside the initialized memory: the word at <paramref name="offset"/> ready to be
        /// overwritten, with the expansion charged to <paramref name="gas"/>, or a null reference with nothing charged.
        /// </summary>
        /// <remarks>Out of line, so each compiled store holds a call rather than the expansion.</remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static ref byte AotPrepareWord(ref DispatchState state, ulong offset, ref nuint gas) =>
            ref AlignedMemory(ref state).TryPrepareWordOverwrite(offset, ref gas);

        /// <summary>Puts the handlers of the compiled segments of the code with hash <paramref name="codeHash"/>, if
        /// the profile has any, into the code's new handler <paramref name="cache"/>.</summary>
        internal static void InstallCompiledSegments(in ValueHash256 codeHash, int codeLength, nint[] cache)
        {
            int index = FindCompiledCode(in codeHash);
            if (index < 0 || AotSegments.CodeLengths[index] != codeLength) return;

            nint[] handlers = s_compiledSegmentHandlers ??= AotHandlerTable();
            ReadOnlySpan<int> pcs = AotSegments.SegmentPcs;
            ReadOnlySpan<int> ids = AotSegments.SegmentHandlers;
            ReadOnlySpan<byte> forks = AotSegments.SegmentForks;
            byte enabled = CompiledSegmentForks;
            for (int s = AotSegments.FirstSegment[index], end = AotSegments.FirstSegment[index + 1]; s < end; s++)
            {
                if ((forks[s] & ~enabled) == 0) cache[pcs[s]] = handlers[ids[s]];
            }
        }

        /// <summary>The index of the code with hash <paramref name="codeHash"/> among the profiled codes, or -1.</summary>
        private static int FindCompiledCode(in ValueHash256 codeHash)
        {
            ReadOnlySpan<byte> hash = MemoryMarshal.AsBytes(new ReadOnlySpan<ValueHash256>(in codeHash));
            ReadOnlySpan<byte> hashes = AotSegments.CodeHashes;
            int lo = 0, hi = hashes.Length / ValueHash256.MemorySize - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                int order = hashes.Slice(mid * ValueHash256.MemorySize, ValueHash256.MemorySize).SequenceCompareTo(hash);
                if (order == 0) return mid;
                if (order < 0) lo = mid + 1; else hi = mid - 1;
            }

            return -1;
        }

        /// <summary>The compiled segments' handlers, by the ids in <see cref="AotSegments.SegmentHandlers"/>.</summary>
        private static partial nint[] AotHandlerTable();
    }
}
