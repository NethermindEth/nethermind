// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Evm.Tracing;
using Nethermind.State;
using Nethermind.Trie;

namespace Nethermind.Consensus.Tracing
{
    public class Tracer(
        IStateReader stateReader,
        BlockchainProcessorFacade traceProcessor,
        BlockchainProcessorFacade executeProcessor,
        ProcessingOptions executeOptions = TraceProcessingOptions.ReadOnlyReplay,
        ProcessingOptions traceOptions = TraceProcessingOptions.ReadOnlyReplay,
        ProcessingOptions executeSignedOptions = TraceProcessingOptions.ReadOnlySigned)
        : ITracer
    {
        private void Process(Block block, IBlockTracer blockTracer, BlockchainProcessorFacade processor, ProcessingOptions options)
        {
            /* We force process since we want to process a block that has already been processed in the past and normally it would be ignored.
               We also want to make it read only so the state is not modified persistently in any way. */

            blockTracer.StartNewBlockTrace(block);
            processor.Process(block, options, blockTracer);
            blockTracer.EndBlockTrace();
        }

        public void Trace(Block block, IBlockTracer tracer) => Process(block, tracer, traceProcessor, traceOptions);

        public TxReceipt[] TraceReceipts(Block block) =>
            traceProcessor.ProcessWithReceipts(block, (traceOptions & ~ProcessingOptions.UseBlockAsBase) | ProcessingOptions.ForceSequentialBlockAccessList, NullBlockTracer.Instance).Receipts;

        public void Execute(Block block, IBlockTracer tracer) => Process(block, tracer, executeProcessor, executeOptions);

        public void ExecuteSigned(Block block, IBlockTracer tracer) => Process(block, tracer, executeProcessor, executeSignedOptions);

        public void Accept<TCtx>(ITreeVisitor<TCtx> visitor, BlockHeader? baseBlock) where TCtx : struct, INodeContext<TCtx>
        {
            ArgumentNullException.ThrowIfNull(visitor);
            ArgumentNullException.ThrowIfNull(baseBlock);

            stateReader.RunTreeVisitor(visitor, baseBlock);
        }
    }
}
