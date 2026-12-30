// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.Consensus.Stateless;

public partial class StatelessBlockProcessingEnv
{
    /// <summary>Gets each system call too, as a trace of no transaction; the block processor gives it the transactions only.</summary>
    /// <remarks>Set before <see cref="BlockProcessor"/> is first read. The calls of a block with an access list (EIP-7928)
    /// run on the processors of its manager and are not reported.</remarks>
    internal IBlockTracer? SystemCallTracer { get; set; }

    partial void TraceSystemCalls(ref ITransactionProcessor processor)
    {
        if (SystemCallTracer is { } tracer) processor = new SystemCallTracingProcessor(processor, tracer);
    }

    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager) =>
        new StatelessExecutingWorldState(new WorldState(scopeProvider, logManager));

    private static partial ICodeCache CreateCodeCache() => new StaticCodeCache(CodeCacheCapacity);

    private static partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager) =>
        new TrieStoreScopeProvider(
            // Must not share nodes between lookups: the guest's TrieNode.Unseal mutates written nodes in place.
            WitnessNodeStorage.CreateTrieStore(witness.State), witness.CreateCodeDb(), UnavailableStateHeaderProvider.Instance, logManager);

    /// <summary>Reports what it runs to <paramref name="blockTracer"/> besides the caller's own tracer.</summary>
    private sealed class SystemCallTracingProcessor(ITransactionProcessor processor, IBlockTracer blockTracer) : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
        {
            ITxTracer tracer = blockTracer.StartNewTxTrace(null);
            TransactionResult result = processor.Process(transaction, new CompositeTxTracer(txTracer, tracer), options);
            blockTracer.EndTxTrace();
            return result;
        }

        public void SetBlockExecutionContext(BlockHeader blockHeader) => processor.SetBlockExecutionContext(blockHeader);
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => processor.SetBlockExecutionContext(in blockExecutionContext);
    }
}
