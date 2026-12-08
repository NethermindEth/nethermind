// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;

namespace Nethermind.Consensus.Processing;

/// <summary>Checks a validated block against its EIP-8141 <c>dependency_proof</c> and commits a produced block to the proof built for it.</summary>
/// <remarks>Transactions are readied before execution and restored after it, before finalization, when a produced block's
/// proof is also built so its header commits to it.</remarks>
public sealed class DependencyProofBlockProcessor : IBlockProcessor
{
    private readonly IBlockProcessor _inner;
    private readonly IDependencyProofStore? _proofStore;
    private readonly IDependencyProofHandler? _handler;
    private readonly bool _isProducing;
    private IDisposable? _attached;
    private IReleaseSpec? _producingSpec;

    /// <param name="executor">The scope's executor; only a production executor builds a proof.</param>
    public DependencyProofBlockProcessor(IBlockProcessor inner, IDependencyProofStore? proofStore = null,
        IDependencyProofHandler? handler = null, IBlockProcessor.IBlockTransactionsExecutor? executor = null)
    {
        _inner = inner;
        _proofStore = proofStore;
        _handler = handler;
        _isProducing = executor is BlockProcessor.IBlockProductionTransactionsExecutor;
        _inner.TransactionsExecuted += OnTransactionsExecuted;
    }

    public event Action<Block>? TransactionsExecuted
    {
        add => _inner.TransactionsExecuted += value;
        remove => _inner.TransactionsExecuted -= value;
    }

    public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer,
        IReleaseSpec spec, CancellationToken token = default)
    {
        if (!spec.IsDependencyProofEnabled) return _inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);

        Block block = _proofStore?.WithProof(suggestedBlock) ?? suggestedBlock;
        if (_isProducing) _producingSpec = spec;
        else _attached = BlockDependencyProof.Attach(block, _handler, spec, options.ContainsFlag(ProcessingOptions.NoValidation));

        try
        {
            return _inner.ProcessOne(block, options, blockTracer, spec, token);
        }
        finally
        {
            _producingSpec = null;
            Restore();
        }
    }

    private void OnTransactionsExecuted(Block block)
    {
        if (_producingSpec is { } spec) BlockDependencyProof.Build(block, _handler, spec);
        else Restore();
    }

    private void Restore()
    {
        IDisposable? attached = _attached;
        _attached = null;
        attached?.Dispose();
    }
}
