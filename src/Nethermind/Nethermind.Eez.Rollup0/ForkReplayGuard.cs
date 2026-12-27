// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Evm.Tracing;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Exceptions;

namespace Nethermind.Eez;

/// <summary>
/// Refuses to execute a block at or below the fork block, except while producing one or loading genesis: the fork profile's processing components
/// are wrong for legacy blocks, so a trace, replay or simulation of one would return wrong results. A fork node starts at or above
/// the fork block, so it never processes a legacy block.
/// </summary>
internal sealed class ForkReplayGuard(IBlockProcessor inner, EezChainRules rules) : IBlockProcessor
{
    private readonly ForkAnchor _fork = rules.Fork!;

    public event Action<Block>? TransactionsExecuted
    {
        add => inner.TransactionsExecuted += value;
        remove => inner.TransactionsExecuted -= value;
    }

    public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer, IReleaseSpec spec,
        CancellationToken token = default) =>
        !options.ContainsFlag(ProcessingOptions.ProducingBlock) && !suggestedBlock.IsGenesis && !_fork.IsEraBlock(suggestedBlock.Number)
            ? throw new RpcErrorException(ErrorCodes.InvalidInput,
                $"Block {suggestedBlock.Number} is at or below the fork block {_fork.Number}; this EEZ node executes only blocks above it.")
            : inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
}
