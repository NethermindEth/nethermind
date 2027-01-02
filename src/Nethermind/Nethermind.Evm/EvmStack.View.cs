// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Evm.CodeAnalysis;

namespace Nethermind.Evm;

public ref partial struct EvmStack
{
    internal readonly ref byte Code;
    /// <summary>The index of the next free stack slot.</summary>
    /// <remarks>
    /// Native width for the same reason as <see cref="CodeLength"/>, and more so: this is read and
    /// written by every push and pop, and the zkEVM guest bills a 4-byte read-modify-write at roughly
    /// ten times an aligned one. It occupies padding the struct already had, so nothing grows.
    /// Every accessor keeps the index at this width. A cast to <see cref="uint"/> puts the narrow
    /// access back.
    /// </remarks>
    public nint Head;
    /// <summary>The length of <see cref="Code"/>.</summary>
    /// <remarks>
    /// Native width rather than <see cref="int"/>: the dispatch tests the program counter against it on
    /// every opcode, and the zkEVM guest bills a 4-byte read as an unaligned access, roughly eight times
    /// the cost of an aligned one. Every consumer already widens it to <see cref="nint"/> to combine it
    /// with a program counter.
    /// </remarks>
    internal readonly nint CodeLength;
    /// <summary>The first byte of the frame's input data, set by <see cref="HoistInputData"/>.</summary>
    /// <remarks>Empty until hoisted: a stack built for execution must call <see cref="HoistInputData"/>, or calldata reads return zeros.</remarks>
    internal ref readonly byte InputData;
    /// <summary>The length of <see cref="InputData"/>; native width for the same reason as <see cref="CodeLength"/>.</summary>
    internal nint InputDataLength;
    private readonly CodeInfo? _codeInfo;
    private long[]? _jumpDestinations;
}
