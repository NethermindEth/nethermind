// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>A leanVM backend whose aggregate of a claim list is the list's dependency digest, padded to
/// <see cref="ProofLength"/>, so an aggregate verifies only against the exact claims it was produced for.</summary>
internal sealed class FakeLeanProofVerifier : ILeanProofVerifier, ILeanSphincsVerifier
{
    private int _proofCalls;

    public int ProofLength { get; set; } = ValueHash256.MemorySize;
    public bool Reject { get; set; }
    /// <summary>Fails verification instead of reaching a verdict, as a native fault does.</summary>
    public bool Fault { get; set; }
    public int ProofCalls => Volatile.Read(ref _proofCalls);
    /// <summary>Every input proven, in call order.</summary>
    public List<AggregationInput> ProvingInputs { get; } = [];
    /// <summary>Holds the proving of each statement keyed here until its gate is set.</summary>
    public Dictionary<ValueHash256, ManualResetEventSlim> ProvingGates { get; } = [];

    public void EnsureAvailable() { }

    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) => !Reject;

    public bool VerifyAggregate(ReadOnlySpan<byte> proof, IReadOnlyList<AggregatedDependency> claims) =>
        Fault ? throw new InvalidOperationException("native fault") : !Reject && proof.SequenceEqual(ProofOf(Eip8288Dependencies.ComputeDepsHash(claims)));

    public byte[] ProveAggregate(AggregationInput input)
    {
        if (Fault) throw new InvalidOperationException("native fault");
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(input.Claims);
        if (ProvingGates.TryGetValue(depsHash, out ManualResetEventSlim? gate)) gate.Wait();
        Interlocked.Increment(ref _proofCalls);
        lock (ProvingInputs) ProvingInputs.Add(input);
        return ProofOf(depsHash);
    }

    private byte[] ProofOf(in ValueHash256 depsHash)
    {
        byte[] proof = new byte[ProofLength];
        depsHash.Bytes[..Math.Min(ProofLength, ValueHash256.MemorySize)].CopyTo(proof);
        return proof;
    }
}
