// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.State;

namespace Nethermind.Consensus.Stateless;

public partial class StatelessBlockProcessingEnv
{
    /// <summary>Gets what every system call runs, which the block processor's tracer does not. Its owner disposes it.</summary>
    /// <remarks>Set before <see cref="BlockProcessor"/> is first read.</remarks>
    internal ITxTracer? SystemCallTracer { get; set; }

    partial void TraceSystemCalls(ref ITransactionProcessor processor)
    {
        if (SystemCallTracer is { } tracer) processor = new SystemCallTracingProcessor(processor, tracer);
    }

    partial void TraceSystemCalls(ref ITransactionProcessorFactory? factory)
    {
        if (SystemCallTracer is { } tracer) factory = new SystemCallTracingProcessorFactory(tracer);
    }

    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager) =>
        new StatelessExecutingWorldState(new WorldState(scopeProvider, logManager));

    private static partial ICodeCache CreateCodeCache() => new StaticCodeCache(CodeCacheCapacity);

    private static partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager) =>
        new TrieStoreScopeProvider(
            // Must not share nodes between lookups: the guest's TrieNode.Unseal mutates written nodes in place.
            WitnessNodeStorage.CreateTrieStore(witness.State), witness.CreateCodeDb(), UnavailableStateHeaderProvider.Instance, logManager);

    private sealed class SystemCallTracingProcessorFactory(ITxTracer tracer) : TransactionProcessorFactory<EthereumGasPolicy>
    {
        public override ITransactionProcessor Create(
            ITransactionProcessor.IBlobBaseFeeCalculator blobBaseFeeCalculator, ISpecProvider specProvider, IWorldState worldState,
            IVirtualMachine virtualMachine, ICodeInfoRepository codeInfoRepository, ILogManager logManager, bool parallel) =>
            new SystemCallTracingProcessor(
                base.Create(blobBaseFeeCalculator, specProvider, worldState, virtualMachine, codeInfoRepository, logManager, parallel), tracer);
    }

    /// <summary>Reports what the system calls it runs do to <paramref name="tracer"/> besides the caller's own tracer.</summary>
    /// <remarks>A block with an access list runs its transactions on the same processor, and those have the block's tracer.</remarks>
    private sealed class SystemCallTracingProcessor(ITransactionProcessor processor, ITxTracer tracer) : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options) =>
            processor.Process(transaction, transaction.IsSystem() ? new CompositeTxTracer(txTracer, tracer) : txTracer, options);

        public void SetBlockExecutionContext(BlockHeader blockHeader) => processor.SetBlockExecutionContext(blockHeader);
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => processor.SetBlockExecutionContext(in blockExecutionContext);
    }
}
