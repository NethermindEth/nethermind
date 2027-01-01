// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Evm.Tracing;

namespace Nethermind.Consensus.Tracing;

/// <summary>Brings the world state of a read-only environment to the point just before a transaction of a block.</summary>
/// <remarks>The environment must load <see cref="TransactionTraceModule"/> and be opened at the replayed block.</remarks>
public sealed class BlockPrefixReplay(BlockchainProcessorFacade processor, TransactionTraceExecutor? executor = null)
{
    /// <summary>Whether the block processor of this chain can stop before a transaction.</summary>
    public bool IsSupported => executor is not null;

    /// <summary>Applies the pre-execution changes of <paramref name="block"/> and its first <paramref name="transactionIndex"/> transactions.</summary>
    public void ReplayBefore(Block block, int transactionIndex, CancellationToken cancellationToken)
    {
        TransactionTraceBoundary boundary = TransactionTraceBoundary.BeforeTransaction(NullBlockTracer.Instance.WithCancellation(cancellationToken), block, transactionIndex);
        processor.Process(block, TraceProcessingOptions.ReadOnlyReplay, boundary, cancellationToken);
        if (!boundary.HasExecuted)
            throw new InvalidOperationException($"Block {block.Hash} was replayed past transaction {transactionIndex}, so the state before it is not available.");
    }
}
