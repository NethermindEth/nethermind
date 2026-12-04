// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;

namespace Nevm;

/// <summary>Serves <c>BLOCKHASH</c> from <see cref="NevmOptions.BlockhashCallback"/>.</summary>
internal sealed class BlockhashCallbackProvider(Func<ulong, Hash256?>? callback) : IBlockhashProvider
{
    /// <summary>How far back <c>BLOCKHASH</c> reaches.</summary>
    private const ulong MaxDepth = 256;

    /// <remarks>The opcode has already ruled out the current block and later ones.</remarks>
    public Hash256? GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec) =>
        callback is not null && currentBlock.Number - number <= MaxDepth ? callback(number) : null;

    public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;
}
