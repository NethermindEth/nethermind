// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.PQ.Ethereum.LeanSphincs;

namespace Nethermind.Crypto;

/// <summary>Checks leanSPHINCS signatures in managed code, with the implementation vendored from nethermind-pq.</summary>
/// <remarks>It needs no native backend, so it always reaches a verdict. In the zkEVM guest its hashes run on the zkVM's
/// Keccak-f accelerator (see PQ/README.md).</remarks>
internal sealed class ManagedLeanSphincsVerifier : ILeanSphincsVerifier
{
    public static readonly ManagedLeanSphincsVerifier Instance = new();

    private ManagedLeanSphincsVerifier() { }

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        LeanSphincsN18.Verify(publicKey, message, signature);
}
