// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The batch shape an attester signs: one rollup verified by one proof system, no static entries, blobs
/// or sender binding. Live batches bind the intended L1 parent and timestamp, and immediate entries exactly the leading run of entries without a proxy entry.
/// </summary>
public static class PostBatchProfile
{
    /// <exception cref="EezSettlementException">The batch is outside the supported profile.</exception>
    public static void Validate(PostBatch batch, ulong rollupId, Address proofSystem, L1PostingTarget? target = null)
    {
        PostBatchRules.RequireAssignment(batch, rollupId, proofSystem);
        Require(batch.ExpectedRoots.Length == 0, "expected state roots must be empty");
        PostBatchRules.RequireEntryDestinations(batch, rollupId);
        Require(batch.StaticEntries.Length == 0, "static entries must be empty");
        PostBatchRules.RequireImmediateCounts(batch);
        ValidateContext(batch.BlockNumber, target);
        Require(batch.BlobIndices.Length == 0, "blob indices must be empty");
        Require(!batch.BindMsgSenderInPublicInput, "the sender must not be bound into the public input");
    }

    /// <summary>The public inputs hash of a batch in the supported profile, for the proof system's verification key.</summary>
    public static ValueHash256 PublicInputsHash(PostBatch batch, ulong rollupId, in ValueHash256 verificationKey, L1PostingTarget? target = null)
    {
        ValidateContext(batch.BlockNumber, target);
        RollupProofAssignment[] assignments = [new(rollupId, [0], [verificationKey], target?.CustomData() ?? [])];
        return PublicInputs.Compute(PostBatchRules.EntryHashes(batch), [], [], batch.CallData, assignments, 1, Address.Zero)[0];
    }

    private static void ValidateContext(ulong blockNumber, L1PostingTarget? target) =>
        Require(blockNumber switch
        {
            0 => target is null,
            ulong.MaxValue => target is { Timestamp: > 0, ParentHash: { } parent } && parent != Hash256.Zero,
            _ => false,
        }, "the block number must be zero without L1 context, or uint64 max with a nonzero L1 parent and timestamp");

    private static void Require(bool condition, string rule) => PostBatchRules.Require(condition, rule);
}
