// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;

namespace Nethermind.Core.Crypto;

/// <summary>An aggregate to fold in: the claims it proves and its proof.</summary>
public readonly struct RecursiveProofInput
{
    public RecursiveProofInput(IReadOnlyList<AggregatedDependency> innerDeps, byte[] proof)
    {
        ArgumentNullException.ThrowIfNull(innerDeps);
        ArgumentNullException.ThrowIfNull(proof);
        InnerDeps = Array.AsReadOnly<AggregatedDependency>([.. innerDeps]);
        byte[] snapshot = (byte[])proof.Clone();
        Proof = snapshot;
        ProofHash = ValueKeccak.Compute(snapshot);
    }

    internal RecursiveProofInput(IReadOnlyList<AggregatedDependency> innerDeps, byte[] proof, ValueHash256 proofHash)
    {
        InnerDeps = innerDeps;
        Proof = proof;
        ProofHash = proofHash;
    }

    public IReadOnlyList<AggregatedDependency> InnerDeps { get; }
    public ReadOnlyMemory<byte> Proof { get; }
    public ValueHash256 ProofHash { get; }
}

/// <summary>The inputs of one leanVM proving step: leanSPHINCS signatures and aggregates, and the exact claims to prove.</summary>
/// <remarks>Each claim must be one a signature or child covers; covered claims that are not listed are discarded.</remarks>
public sealed class AggregationInput
{
    /// <summary>The claims of <see cref="Witnesses"/>, index for index.</summary>
    public IReadOnlyList<AggregatedDependency> Deps { get; init; } = [];

    /// <summary>The leanSPHINCS signatures of <see cref="Deps"/>.</summary>
    public IReadOnlyList<ReadOnlyMemory<byte>> Witnesses { get; init; } = [];

    /// <summary>The aggregates folded in, at most <see cref="Eip8288Constants.MaxChildrenPerStep"/>.</summary>
    public IReadOnlyList<RecursiveProofInput> RecursiveProofs { get; init; } = [];

    /// <summary>The claims the step proves, exactly.</summary>
    public IReadOnlyList<AggregatedDependency> Claims { get; init; } = [];
}
