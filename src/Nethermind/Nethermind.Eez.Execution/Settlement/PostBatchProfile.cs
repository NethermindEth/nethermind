// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The batch shape an attester signs: one rollup verified by one proof system, no static entries, blobs
/// or sender binding. Live batches bind the intended L1 parent and timestamp, and immediate entries exactly the leading run of entries without a proxy entry.
/// </summary>
public static class PostBatchProfile
{
    public static void Validate(PostBatch batch, ulong rollupId, Address proofSystem, L1PostingTarget? target = null)
    {
        RequireAssignment(batch, rollupId, proofSystem);
        Require(batch.ExpectedRoots.Length == 0, "expected state roots must be empty");
        RequireEntryDestinations(batch, rollupId);
        Require(batch.StaticEntries.Length == 0, "static entries must be empty");
        RequireImmediateCounts(batch);
        ValidateContext(batch.BlockNumber, target);
        Require(batch.BlobIndices.Length == 0, "blob indices must be empty");
        Require(!batch.BindMsgSenderInPublicInput, "the sender must not be bound into the public input");
    }

    public static ValueHash256 PublicInputsHash(PostBatch batch, ulong rollupId, in ValueHash256 verificationKey, L1PostingTarget? target = null)
    {
        ValidateContext(batch.BlockNumber, target);
        RollupProofAssignment[] assignments = [new(rollupId, [0], [verificationKey], target?.CustomData() ?? [])];
        return PublicInputs.Compute(EntryHashes(batch), [], [], batch.CallData, assignments, 1, Address.Zero)[0];
    }

    private static void ValidateContext(ulong blockNumber, L1PostingTarget? target) =>
        Require(blockNumber switch
        {
            0 => target is null,
            ulong.MaxValue => target is { Timestamp: > 0, ParentHash: { } parent } && parent != Hash256.Zero,
            _ => false,
        }, "the block number must be zero without L1 context, or uint64 max with a nonzero L1 parent and timestamp");

    internal static void RequireAssignment(PostBatch batch, ulong rollupId, Address proofSystem)
    {
        Require(batch.ProofSystems is [{ } only] && only == proofSystem, $"the batch must be verified by exactly proof system {proofSystem}");
        Require(batch.RollupIdsWithProofSystems is [{ } rollup] && rollup.RollupId == rollupId && rollup.ProofSystemIndexes is [0],
            $"the batch must settle exactly rollup {rollupId} with proof system indexes [0]");
    }

    internal static void RequireEntryDestinations(PostBatch batch, ulong rollupId)
    {
        for (int i = 0; i < batch.Entries.Length; i++)
        {
            Require(batch.Entries[i].DestinationRollupId == rollupId, $"entry {i} must target rollup {rollupId}");
        }
    }

    internal static void RequireImmediateCounts(PostBatch batch)
    {
        int leading = 0;
        while (leading < batch.Entries.Length && batch.Entries[leading].ProxyEntryHash == default)
        {
            leading++;
        }

        Require(batch.ImmediateStaticEntryCount.IsZero, "the immediate static entry count must be zero");
        Require(batch.ImmediateEntryCount == (UInt256)leading, "the immediate entry count must be the leading run of entries without a proxy entry hash");
    }

    internal static ValueHash256[] EntryHashes(PostBatch batch)
    {
        ValueHash256[] hashes = new ValueHash256[batch.Entries.Length];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = EezCalldata.EntryHash(batch.Entries[i]);
        }

        return hashes;
    }

    internal static void Require(bool condition, string rule, EezSettlementFailure failure = EezSettlementFailure.Rejected)
    {
        if (!condition) throw new EezSettlementException(failure, $"Unsupported batch: {rule}.");
    }
}
