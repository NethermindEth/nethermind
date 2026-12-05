// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove.V2;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Proving;

/// <summary>
/// A window to prove over <c>ProveStream</c>: the anchor it executes on, each block's evidence, and the batch that settles
/// them, without proofs. The spec that composes the window builds the stream; every attester sends it as it is.
/// </summary>
/// <param name="Anchor">The block the window executes on.</param>
/// <param name="Evidence">One entry per block, oldest first.</param>
/// <param name="Blobs">The blobs the batch carries and the L1 block it is posted in; <see langword="null"/> for a calldata batch.</param>
public sealed record ProveRequest(ulong RollupId, ulong FromBlock, ulong ToBlock, PostBatch Batch, Begin Anchor, IReadOnlyList<BlockWitness> Evidence,
    BlobSettlement? Blobs = null)
{
    /// <summary>The hash an attester signs for the proof system registered with <paramref name="verificationKey"/>.</summary>
    /// <remarks>A blob batch binds its blob hashes and the L1 block it is posted in; a calldata batch binds neither.</remarks>
    public ValueHash256 PublicInputsHash(in ValueHash256 verificationKey) => Blobs is { } blobs
        ? RollupXPostBatchProfile.PublicInputsHash(Batch, RollupId, in verificationKey, blobs.BlobHashes, blobs.Target)
        : PostBatchProfile.PublicInputsHash(Batch, RollupId, in verificationKey);

    /// <summary>The request one attester is sent: the batch names only its own proof system, the shape it signs.</summary>
    public ProveRequest For(Address proofSystem) => this with
    {
        Batch = Batch with
        {
            ProofSystems = [proofSystem],
            RollupIdsWithProofSystems = [new RollupProofSystems(RollupId, [0])],
            Proofs = [],
        },
    };
}

/// <param name="Sidecar">The blobs the batch carries, with the proofs its L1 block expects.</param>
/// <param name="Posting">The L1 block the batch is posted in, which its public inputs bind.</param>
public sealed record BlobSettlement(ShardBlobNetworkWrapper Sidecar, Hash256[] BlobHashes, L1PostingContext Posting)
{
    public L1PostingTarget Target => new(Posting.TargetTimestamp, new Hash256(Posting.ParentHash.Span));
}

/// <summary>One attester the composer asks to sign a window.</summary>
public interface IAttester
{
    Address ProofSystem { get; }

    Address Signer { get; }

    /// <returns>The attester's signature over the window's public inputs hash, as it came back: 65 bytes are not guaranteed.</returns>
    /// <exception cref="ProveException">The attester did not sign the window.</exception>
    Task<byte[]> Prove(ProveRequest request, CancellationToken token);
}

public sealed record ProvedBlock(ulong Number, Hash256 Hash, Hash256 ParentHash, byte[] Rlp, Witness Witness);

/// <summary>A proof of one attester, for the proof system it signs for.</summary>
public readonly record struct Attestation(Address ProofSystem, byte[] Proof);

public enum ProveFailureKind
{
    /// <summary>The attester is unavailable, busy or late; the same request may succeed later.</summary>
    Retryable,

    /// <summary>The attester refuses one effect of the batch; composing without it may succeed.</summary>
    Actionable,

    /// <summary>The attester refuses the batch as it is.</summary>
    Backend,
}

/// <summary>The effect an attester refuses: an outbound user transaction of the settling block, or an inbound entry of the batch.</summary>
public readonly record struct RefusedEffect(bool Outbound, uint Index, ValueHash256 Hash);

/// <summary>An attester did not return a valid proof.</summary>
public sealed class ProveException(ProveFailureKind kind, string message, RefusedEffect? refused = null) : Exception(message)
{
    public ProveFailureKind Kind { get; } = kind;

    public RefusedEffect? Refused { get; } = refused;
}
