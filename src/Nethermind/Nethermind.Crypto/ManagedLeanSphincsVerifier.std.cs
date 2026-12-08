// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;
using Nethermind.PQ.Ethereum.LeanSphincs;

namespace Nethermind.Crypto;

/// <summary>Checks leanSPHINCS signatures in managed code, with the implementation vendored from nethermind-pq.</summary>
/// <remarks>It agrees with leanVM's verifier and needs no native backend, so it always reaches a verdict.</remarks>
internal sealed class ManagedLeanSphincsVerifier : ILeanSphincsVerifier
{
    public static readonly ManagedLeanSphincsVerifier Instance = new();

    private ManagedLeanSphincsVerifier() { }

    /// <inheritdoc/>
    public bool Verify(in ValueHash256 publicKey, in ValueHash256 message, ReadOnlySpan<byte> signature) =>
        LeanSphincs.Verify(publicKey.Bytes, message.Bytes, signature);
}
