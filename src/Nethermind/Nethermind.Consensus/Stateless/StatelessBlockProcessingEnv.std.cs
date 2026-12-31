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
    /// <summary>Gets what every system call runs, which the block processor's tracer does not. Its owner disposes it.</summary>
    /// <remarks>Set before <see cref="BlockProcessor"/> is first read. The calls of a block with an access list (EIP-7928)
    /// run on the processors of its manager and are not reported.</remarks>
    internal ITxTracer? SystemCallTracer { get; set; }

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

    /// <summary>Reports what it runs to <paramref name="tracer"/> besides the caller's own tracer.</summary>
    private sealed class SystemCallTracingProcessor(ITransactionProcessor processor, ITxTracer tracer) : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options) =>
            processor.Process(transaction, new CompositeTxTracer(txTracer, tracer), options);

        public void SetBlockExecutionContext(BlockHeader blockHeader) => processor.SetBlockExecutionContext(blockHeader);
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => processor.SetBlockExecutionContext(in blockExecutionContext);
    }
}
