// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core.Extensions;
using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

public ref partial struct EvmStack
{
    /// <summary>A copy of <paramref name="frame"/> with the head and code guest dispatch carries in registers.</summary>
    internal EvmStack(in EvmStack frame, nint head, ref byte code)
    {
        this = frame;
        Head = head;
        Code = ref code;
    }

    /// <summary>Reports whether <paramref name="destination"/> is a valid jump destination in <see cref="Code"/>.</summary>
    /// <remarks>
    /// The code info's incremental bitmap holds only the destinations analyzed so far, so a clear bit is not yet
    /// an answer: it falls through to <see cref="CodeInfo.AnalyzeJump"/>, which analyzes the destination.
    /// Repeat jumps to an already analyzed destination take the bit test alone. See
    /// <c>EvmStack.std.cs</c> for the host form, which analyzes the whole code up front.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsJumpDestination(int destination)
    {
        if ((uint)destination >= (uint)CodeLength) return false;
        return JumpDestinationAnalyzer.IsJumpDestination(_jumpDestinations!, destination) || AnalyzeJumpDestination(destination);
    }

    /// <summary>Analyzes <paramref name="destination"/>, a position inside <see cref="Code"/> whose bit is still clear, and reports whether it is a jump destination.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool AnalyzeJumpDestination(int destination) =>
        _codeInfo is not null && ReferenceEquals(_jumpDestinations, _codeInfo.IncrementalJumpBitmap) &&
        _codeInfo.AnalyzeJump(destination, _jumpDestinations!, MemoryMarshal.CreateReadOnlySpan(ref Code, (int)CodeLength));

    /// <summary>
    /// Analyzes <paramref name="destination"/>, a position inside <see cref="Code"/> whose bit is still clear, as the
    /// destination of the jump running, and reports whether it is a jump destination.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="code">The first byte of <see cref="Code"/>, as dispatch carries it.</param>
    /// <remarks>
    /// <see cref="AnalyzeJumpDestination(int)"/> without the tests that running code makes redundant: the code holds
    /// the jump, so it does not start with STOP, and the destination is inside it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly bool AnalyzeJumpDestination(nint destination, ref byte code)
    {
        CodeInfo? codeInfo = _codeInfo;
        return codeInfo is not null && codeInfo.AnalyzeRunningJump(destination, _jumpDestinations, ref code);
    }

    /// <summary>
    /// Marks <paramref name="destination"/>, a position inside <see cref="Code"/> whose bit is still clear, when a single
    /// look-back proves it the destination of the jump running, and reports whether it did.
    /// </summary>
    /// <param name="destination">The destination.</param>
    /// <param name="code">The first byte of <see cref="Code"/>, as dispatch carries it.</param>
    /// <remarks>
    /// A false answer leaves the destination to <see cref="AnalyzeJumpDestination"/>. The bitmap is reached only once
    /// the destination is proven, so a frameless handler does not hold it through the look-back.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly unsafe bool TryMarkJumpDestination(nint destination, ref byte code)
    {
        CodeInfo? codeInfo = _codeInfo;
        if (codeInfo is null || !codeInfo.IsJumpProvenByLookBack(destination, _jumpDestinations, ref code)) return false;

        if (IntPtr.Size == sizeof(uint))
        {
            // As in IsAnalyzedJumpDestination: one 32-bit word, not a shift across a register pair.
            Unsafe.Add(ref Unsafe.As<long, uint>(ref _jumpDestinationBits), destination >> 5) |= 1u << (int)destination;
            return true;
        }

        ref long segment = ref Unsafe.Add(ref _jumpDestinationBits, destination >> 6);
        // As in IsAnalyzedJumpDestination: rounding the segment's address lets the JIT drop its alignment tests.
        if (StrictAlignmentFlag.IsActive)
            *(long*)((nuint)Unsafe.AsPointer(ref segment) & ~(nuint)(sizeof(long) - 1)) |= 1L << (int)destination;
        else
            segment |= 1L << (int)destination;
        return true;
    }

    /// <summary>Whether jump destinations are analyzed only when the code jumps to them.</summary>
    /// <remarks>A clear bit may only mean "not analyzed yet"; see <see cref="IsKnownJumpDestination"/>.</remarks>
    internal const bool AnalyzesJumpDestinationsLazily = true;

    /// <summary>Reports whether <paramref name="destination"/> is a jump destination already analyzed.</summary>
    /// <remarks>
    /// A bit test and nothing else, so a false answer may only mean "not analyzed yet". The fused PUSH2+JUMP
    /// fuses only on a true answer and otherwise pushes and leaves the scan to the guest's unanalyzed-destination
    /// jump handler: carrying the scan inline made the PUSH2 handler save and restore the callee-saved registers on
    /// every execution, though almost none of them scan.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsKnownJumpDestination(int destination) =>
        (nuint)(uint)destination < (nuint)CodeLength && IsAnalyzedJumpDestination((uint)destination);

    /// <summary>Reports whether <paramref name="destination"/>, a position inside <see cref="Code"/>, is a jump destination already analyzed.</summary>
    /// <remarks>
    /// The bitmap is sized for the code, so a position inside it needs no bounds check of its own. The bit is
    /// tested in the sign, which takes one instruction fewer than masking it: a narrowed mask makes the JIT
    /// sign-extend it first.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly unsafe bool IsAnalyzedJumpDestination(nuint destination)
    {
        Debug.Assert(destination < (nuint)CodeLength, "Only a position inside the code indexes the bitmap unchecked.");
        if (IntPtr.Size == sizeof(uint))
        {
            // A 32-bit guest tests its bit in one 32-bit word of the little-endian bitmap, not across a register pair.
            uint word = Unsafe.Add(ref Unsafe.As<long, uint>(ref _jumpDestinationBits), (nint)(destination >> 5));
            return ((word >> (int)destination) & 1) != 0;
        }

        ref long segment = ref Unsafe.Add(ref _jumpDestinationBits, (nint)(destination >> 6));
        // The bitmap is a long[], so rounding the segment's address changes nothing but lets the JIT drop its alignment test.
        ulong bits = (ulong)(StrictAlignmentFlag.IsActive ? *(long*)((nuint)Unsafe.AsPointer(ref segment) & ~(nuint)(sizeof(long) - 1)) : segment);
        return (long)((bits >> (int)destination) << 63) < 0;
    }

    /// <summary>The handler cache of <see cref="Code"/> for the paired table <paramref name="table"/>.</summary>
    /// <param name="table">The paired table.</param>
    /// <param name="caches">Caches initialized for the running gas policy.</param>
    /// <param name="compiled">Whether the code's compiled segments may go into a new cache: not for a run that traces or
    /// can be cancelled, which the segments do not do per instruction.</param>
    /// <param name="readOnly">Whether the cache is the shared one that dispatch must not write, past the caches' memory bound.</param>
    /// <remarks>Code without its code info gets a cache of its own on every call.</remarks>
    internal readonly nint[] GetHandlerCache(nint[] table, CodeInfo.HandlerCaches caches, bool compiled, out bool readOnly)
    {
        nint[]? cache = _codeInfo is null ? caches.TryCreate((int)CodeLength) : _codeInfo.GetHandlerCache(table, caches, compiled);
        readOnly = cache is null;
        return cache ?? caches.ReadOnly((int)CodeLength);
    }

    /// <summary>The bottom slot of the stack.</summary>
    /// <remarks>
    /// Guest dispatch carries it, and the head, outside the stack (see <c>VirtualMachine.Dispatch.zkevm.cs</c>), so its
    /// handlers address slots off the two they hold rather than through <see cref="PeekBytesByRefUnchecked()"/>.
    /// </remarks>
    internal readonly ref byte Bottom => ref _stack;

    /// <summary>The first word of <see cref="_jumpDestinations"/>, which the bit test indexes without a null check.</summary>
    private ref long _jumpDestinationBits;

    partial void OnJumpDestinationsReplaced() => _jumpDestinationBits = ref MemoryMarshal.GetArrayDataReference(_jumpDestinations!);

    // Resolved when the stack is built, as the host form is: resolving on the first jump put a call and a
    // write barrier into every handler that validates a jump. A stack over code without its code info gets
    // an empty bitmap sized for that code, so the unchecked bit test stays inside it and rejects everything.
    partial void InitializeJumpDestinations()
    {
        long[] bitmap = CodeLength == 0
            ? JumpDestinationAnalyzer.EmptyBitmap
            : _codeInfo?.IncrementalJumpBitmap ?? JumpDestinationAnalyzer.CreateBitmap((int)CodeLength);
        _jumpDestinations = bitmap;
        _jumpDestinationBits = ref MemoryMarshal.GetArrayDataReference(bitmap);
    }
}
