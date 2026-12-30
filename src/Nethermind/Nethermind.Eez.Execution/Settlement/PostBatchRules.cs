// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement;

internal static class PostBatchRules
{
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
        while (leading < batch.Entries.Length && batch.Entries[leading].ProxyEntryHash == default) leading++;

        Require(batch.ImmediateStaticEntryCount.IsZero, "the immediate static entry count must be zero");
        Require(batch.ImmediateEntryCount == (UInt256)leading, "the immediate entry count must be the leading run of entries without a proxy entry hash");
    }

    internal static ValueHash256[] EntryHashes(PostBatch batch)
    {
        ValueHash256[] hashes = new ValueHash256[batch.Entries.Length];
        for (int i = 0; i < hashes.Length; i++) hashes[i] = EezCalldata.EntryHash(batch.Entries[i]);

        return hashes;
    }

    internal static void Require(bool condition, string rule, EezSettlementFailure failure = EezSettlementFailure.Rejected)
    {
        if (!condition) throw new EezSettlementException(failure, $"Unsupported batch: {rule}.");
    }
}
