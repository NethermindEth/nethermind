// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.ParityStyle;

public class ParityLikeBlockTracer : BlockTracerBase<ParityLikeTxTrace, ParityLikeTxTracer>
{
    private readonly IDictionary<Hash256, ParityTraceTypes>? _typesByTransaction;
    private Block? _block;
    private readonly ParityTraceTypes _types;
    private readonly ISpecProvider? _specProvider;

    /// <summary>Whether to capture zero-value precompile calls and extra execution metadata needed by <c>eth_queryTraces</c>.</summary>
    public bool CapturePrecompiles { get; init; }

    /// <param name="specProvider">Prices an EIP-8141 frame transaction's gas budget for its root; see <see cref="ParityLikeTxTracer"/>.</param>
    public ParityLikeBlockTracer(Hash256 txHash, ParityTraceTypes types, ISpecProvider? specProvider = null)
        : base(txHash)
    {
        _types = types;
        _specProvider = specProvider;
        IsTracingRewards = (types & ParityTraceTypes.Rewards) == ParityTraceTypes.Rewards;
    }

    /// <param name="specProvider">Prices an EIP-8141 frame transaction's gas budget for its root; see <see cref="ParityLikeTxTracer"/>.</param>
    public ParityLikeBlockTracer(ParityTraceTypes types, ISpecProvider? specProvider = null)
    {
        _types = types;
        _specProvider = specProvider;
        IsTracingRewards = (types & ParityTraceTypes.Rewards) == ParityTraceTypes.Rewards;
    }

    /// <param name="specProvider">Prices an EIP-8141 frame transaction's gas budget for its root; see <see cref="ParityLikeTxTracer"/>.</param>
    public ParityLikeBlockTracer(IDictionary<Hash256, ParityTraceTypes> typesByTransaction, ISpecProvider? specProvider = null)
    {
        _typesByTransaction = typesByTransaction;
        _specProvider = specProvider;
        IsTracingRewards = false;
    }

    private TraceDataBudget? _dataBudget;

    /// <summary>
    /// The most bytes of trace data that the transaction tracers of this tracer keep in memory, over every block it
    /// traces. Used only when <see cref="DataBudget"/> is not set.
    /// </summary>
    public long MaxRetainedBytes { get; init; } = ParityLikeTxTracer.DefaultMaxRetainedBytes;

    /// <summary>
    /// The budget that every transaction tracer of this tracer charges. It is never reset, so it bounds one request
    /// over all the blocks it traces. Set it to share one budget between tracers of one request, also when they run
    /// in parallel; by default it is created from <see cref="MaxRetainedBytes"/>.
    /// </summary>
    public TraceDataBudget DataBudget
    {
        get => _dataBudget ??= new TraceDataBudget(MaxRetainedBytes);
        init => _dataBudget = value;
    }

    protected override ParityLikeTxTracer OnStart(Transaction? tx)
    {
        Block block = _block ?? throw new InvalidOperationException("No block trace has been started.");
        return new(block, tx,
            tx is not null && _typesByTransaction?.TryGetValue(tx.Hash!, out ParityTraceTypes types) == true
                ? types
                : _types,
            _specProvider?.GetSpec(block.Header))
        {
            DataBudget = DataBudget,
            CapturePrecompiles = CapturePrecompiles
        };
    }

    protected override ParityLikeTxTrace OnEnd(ParityLikeTxTracer txTracer) => txTracer.BuildResult();

    /// <summary>
    /// Sets the block hash and the transaction hash of every trace this tracer holds to the ones <paramref name="block"/>
    /// has now. For a block whose hashes change while it is processed, such as a simulated one: each trace reads both
    /// when its transaction starts.
    /// </summary>
    /// <param name="block">The block these traces were taken from.</param>
    public void ReapplyHashes(Block block)
    {
        foreach (ParityLikeTxTrace trace in TxTraces)
        {
            trace.BlockHash = block.Hash;
            if (trace.TransactionPosition is { } position) trace.TransactionHash = block.Transactions[position].Hash;
        }
    }

    public override bool IsTracingRewards { get; }

    public override void ReportReward(Address author, string rewardType, UInt256 rewardValue)
    {
        ParityLikeTxTrace? rewardTrace = TxTraces.LastOrDefault();
        if (rewardTrace is not null)
        {
            DataBudget.Add(ParityLikeTxTracer.RetainedActionBytes);
            rewardTrace.Action = new ParityTraceAction
            {
                RewardType = rewardType,
                Value = rewardValue,
                Author = author,
                CallType = "reward",
                TraceAddress = CappedArray<int>.Empty,
                Type = "reward",
                Result = null
            };
        }
    }

    public override void StartNewBlockTrace(Block block)
    {
        _block = block;
        base.StartNewBlockTrace(block);
    }
}
