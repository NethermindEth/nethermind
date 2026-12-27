// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Logging;

namespace Nethermind.Eez.Execution.Settlement;

/// <summary>
/// The check an attester runs before it signs a batch: re-execute the window statelessly, each block over its own
/// witness, then verify every settlement claim of the batch against it. A composer runs the same check before it asks
/// the attesters, so a batch it built wrong is caught locally instead of costing an attempt with each of them.
/// </summary>
public sealed class SettlementCheck
{
    private readonly EezStatelessExecutor _executor;
    private readonly ISpecProvider _specProvider;
    private readonly EezSettlementContext _context;
    private readonly EezChainRules _rules;

    public SettlementCheck(ISpecProvider specProvider, EezSettlementContext context, ILogManager logManager)
        : this(specProvider, context, logManager, EezChainRules.Rollup0) { }

    internal SettlementCheck(ISpecProvider specProvider, EezSettlementContext context, ILogManager logManager, EezChainRules rules)
    {
        _specProvider = specProvider;
        _context = context;
        _rules = rules;
        _executor = new EezStatelessExecutor(specProvider, rules, logManager);
    }

    public EezSettlementContext Context => _context;

    /// <summary>Re-executes the window, checkpointing the settling block at <see cref="SettlingBlock.CheckpointsOf"/>.</summary>
    /// <param name="claims">The hash and parent hash the composer sealed for each block, from <paramref name="fromBlock"/> up.</param>
    public EezStatelessBlockResult[] Execute(byte[] postBatchCalldata, IReadOnlyList<EezStatelessBlock> blocks, IReadOnlyList<(Hash256 Hash, Hash256 ParentHash)> claims,
        ulong fromBlock)
    {
        if (blocks.Count == 0 || claims.Count != blocks.Count)
        {
            throw new EezStatelessException(EezStatelessFailure.Rejected, $"The window has {blocks.Count} blocks for {claims.Count} claims.");
        }

        if (_rules.Fork is { } fork && !fork.IsEraBlock(fromBlock))
        {
            throw new EezStatelessException(EezStatelessFailure.Rejected, $"The window starts at block {fromBlock}, not above the fork block {fork.Number}.");
        }

        Block settling = EezStatelessExecutor.DecodeBlock(blocks[^1].Rlp);
        int[] checkpoints = SettlingBlock.CheckpointsOf(settling, _rules.Eezl2Address);
        EnsureEffectCountCanMatch(postBatchCalldata, checkpoints.Length - 1);
        EezStatelessBlockResult[] executed = _executor.Execute(blocks, checkpoints);
        for (int i = 0; i < executed.Length; i++)
        {
            BlockHeader header = executed[i].Block.Header;
            if (header.Number != fromBlock + (ulong)i || header.Hash != claims[i].Hash || header.ParentHash != claims[i].ParentHash)
            {
                throw new EezStatelessException(EezStatelessFailure.Rejected, $"Block {header.Number} is not the block claimed at height {fromBlock + (ulong)i}.");
            }
        }

        return executed;
    }

    /// <returns>The public inputs hash the attesters sign.</returns>
    /// <exception cref="EezSettlementException">The batch claims something the executed window does not show.</exception>
    public ValueHash256 Verify(byte[] postBatchCalldata, IReadOnlyList<EezStatelessBlockResult> executed, L1PostingTarget? target = null) =>
        EezSettlementVerifier.Verify(postBatchCalldata, executed, _context, _specProvider, _rules, target);

    /// <summary>
    /// Refuses a batch that claims fewer or more effects than the settling block can hold before re-executing it,
    /// because every checkpoint of a padded settling block re-hashes the whole transaction prefix.
    /// </summary>
    private static void EnsureEffectCountCanMatch(byte[] calldata, int effectTransactions)
    {
        PostBatch batch;
        try
        {
            batch = EezCalldata.DecodePostAndVerifyBatch(calldata);
        }
        catch (EezAbiException)
        {
            return;
        }

        if (batch.Entries.Length - 1 != effectTransactions)
        {
            throw new EezSettlementException($"The batch claims {batch.Entries.Length - 1} effects for a settling block with {effectTransactions}.");
        }
    }
}

/// <summary>
/// Decides whether a <c>postAndVerifyBatch</c> may be attested: every claim it makes must follow from the
/// re-executed window, and its DA must publish exactly that window. Only then is the public inputs hash returned.
/// </summary>
public static class EezSettlementVerifier
{
    /// <param name="window">
    /// The re-executed window, oldest first. The settling block, the last, must be checkpointed at
    /// <see cref="SettlingBlock.CheckpointsOf"/>.
    /// </param>
    /// <param name="rules">The chain's rules: its EEZL2 manager and the header rules of its blocks.</param>
    public static ValueHash256 Verify(ReadOnlySpan<byte> postBatchCalldata, IReadOnlyList<EezStatelessBlockResult> window, EezSettlementContext context,
        ISpecProvider specProvider, EezChainRules rules, L1PostingTarget? target = null)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(context.RollupId, EezConstants.L1RollupId);
        if (window.Count == 0)
        {
            throw new EezSettlementException(EezSettlementFailure.InternalInvariant, "The window has no blocks.");
        }

        PostBatch batch = Decode(postBatchCalldata);
        PostBatchProfile.Validate(batch, context.RollupId, context.ProofSystem, target);
        EezStatelessBlockResult settling = window[^1];
        RollupUpdate[] updates = RollupUpdateChain.Verify(batch, context.RollupId, window[0].Block.Header.ParentHash!.ValueHash256, settling.Hash.ValueHash256);

        SettlingBlock observations = SettlingBlock.Inspect(settling.Block, settling.Receipts, context.RollupId, rules.Eezl2Address);
        IDerivedHeaderRules headerRules = EezHeaderRules.For(rules, specProvider, context);
        Block[] blocks = new Block[window.Count];
        for (int i = 0; i < window.Count; i++)
        {
            blocks[i] = window[i].Block;
            if (i < window.Count - 1) SettlingBlock.EnsureNoEffects(window[i].Block, window[i].Receipts, rules.Eezl2Address);

            if (headerRules.Mismatch(window[i].Block, window[i].Parent) is { } field)
            {
                throw new EezSettlementException($"Block {window[i].Block.Number} has {field}, so derivation cannot rebuild it.");
            }
        }

        BoundEffect[] effects = EffectBinding.Bind(batch, updates, context.RollupId, settling.Checkpoints, observations.EffectTransactions,
            observations.SystemTransactions);
        AuthorizedInbound[] inbound = InboundDelivery.AuthorizeAll(effects, observations.InboundCandidates, context.RollupId);
        AuthorizedOutbound[] outbound = OutboundCall.AuthorizeAll(effects, observations.OutboundEvents, observations.SystemTransactions, context.RollupId);
        DaVerification.Verify(batch.CallData, blocks, outbound, inbound, context.ChainId, context.RollupId, target, settling.Receipts, rules.Eezl2Address);
        return PostBatchProfile.PublicInputsHash(batch, context.RollupId, context.VerificationKey, target);
    }

    private static PostBatch Decode(ReadOnlySpan<byte> calldata)
    {
        try
        {
            return EezCalldata.DecodePostAndVerifyBatch(calldata);
        }
        catch (EezAbiException e)
        {
            throw new EezSettlementException(EezSettlementFailure.InvalidPostBatch, $"Invalid postAndVerifyBatch calldata: {e.Message}");
        }
    }
}
