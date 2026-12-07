// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;

namespace Nethermind.Evm.Benchmark
{
    public class TestBlockhashProvider() : IBlockhashProvider, IStackIndependentBlockhashProvider
    {
        bool IStackIndependentBlockhashProvider.IsStackIndependent => GetType() == typeof(TestBlockhashProvider);

        public Hash256 GetBlockhash(BlockHeader currentBlock, ulong number, IReleaseSpec spec) => Keccak.Compute(number.ToString());

        public Task Prefetch(BlockHeader currentBlock, CancellationToken token) => Task.CompletedTask;
    }
}
