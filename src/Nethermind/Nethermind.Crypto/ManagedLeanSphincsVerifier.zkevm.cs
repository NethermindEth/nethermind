// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.PQ.Ethereum.LeanSphincs;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Crypto;

/// <summary>Checks leanSPHINCS signatures in the zkEVM guest, each permutation on the zkVM's Keccak-f accelerator.</summary>
/// <remarks>The one-state verifier reaches the node's verdict without the idle states of the node's eight-state one.</remarks>
internal sealed class ManagedLeanSphincsVerifier : ILeanSphincsVerifier
{
    public static readonly ManagedLeanSphincsVerifier Instance = new();

    private ManagedLeanSphincsVerifier() { }

    /// <inheritdoc/>
    public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
        LeanSphincsOneStateVerifier<AcceleratedPermuter>.Verify(publicKey.Bytes, message.Bytes, signature);

    /// <summary>One state on the accelerator; the one-state verifier never permutes eight.</summary>
    private readonly struct AcceleratedPermuter : ILeanSphincsPermuter
    {
        public static void Permute(ref ulong state, int used) => throw new UnreachableException();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void PermuteOne(ref ulong state) => Accelerators.KeccakF(ref state);

        public static void CountUseful(long permutations) { }
    }
}
