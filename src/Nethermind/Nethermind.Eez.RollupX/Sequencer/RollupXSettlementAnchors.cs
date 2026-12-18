// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Follower;

namespace Nethermind.Eez.Sequencer;

/// <summary>The settlement anchor of the follower's safe head.</summary>
internal interface IRollupXSettlementAnchors
{
    /// <exception cref="EezSequencerException">The anchor is not reconciled yet; the opportunity is deferred.</exception>
    Task<SettlementAnchor> Current(FollowerHeads heads, CancellationToken token);
}

/// <summary>
/// The L1 block that settled the safe head, as the follower recorded it; before any settlement, the block that
/// registered the rollup with the genesis as its initial root.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/composer/policy.rs:633, rX:crates/eez-l1/src/l1_reader.rs:184.</remarks>
internal sealed class RollupXSettlementAnchors(ISettledAnchorSource follower, IEezL1Api l1, Address registry, ulong rollupId, ulong deployBlock) : IRollupXSettlementAnchors
{
    public static readonly Hash256 RollupCreatedTopic = Keccak.Compute("RollupCreated(uint64,address,bytes32)");

    private SettlementAnchor? _registration;

    public async Task<SettlementAnchor> Current(FollowerHeads heads, CancellationToken token)
    {
        BlockHeader safe = heads.Safe;
        L2Endpoint endpoint = new(safe.Number, safe.Hash!.ValueHash256);
        if (follower.LastSettled is { } settled && settled.L2End.Hash == safe.Hash) return new SettlementAnchor(settled.L1.Timestamp, endpoint);
        if (safe.Number != 0) throw SchedulingSnapshot.Unavailable("settlement correlation has not been reconciled into canonical evidence");
        if (_registration is { } cached && cached.Endpoint == endpoint) return cached;

        EezL1Block latest = await l1.GetLatestBlock(token) ?? throw SchedulingSnapshot.Unavailable("the latest L1 block is unavailable");
        List<EezL1Log> logs = await l1.GetAllLogs(registry, RollupCreatedTopic, L1BatchScanner.RollupTopic(rollupId), deployBlock, latest.Number, token);
        if (logs.Count != 1) throw SchedulingSnapshot.Unavailable($"{logs.Count} registrations of rollup {rollupId}, not one");

        EezL1Log log = logs[0];
        if (log.Address != registry || log.Data.Length < 32 || !log.Data.AsSpan(log.Data.Length - 32).SequenceEqual(safe.Hash.Bytes))
            throw SchedulingSnapshot.Unavailable("the registration does not match the canonical L2 genesis");

        EezL1Block block = await l1.GetBlockByNumber(log.BlockNumber, token) ?? throw SchedulingSnapshot.Unavailable("the registration block is unavailable");
        if (block.Hash != log.BlockHash) throw SchedulingSnapshot.Unavailable("the registration block changed during bootstrap");

        SettlementAnchor anchor = new(block.Timestamp, endpoint);
        _registration = anchor;
        return anchor;
    }
}
