// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Facade.Test.Simulate;

public class SimulateBlockValidationTransactionsExecutorTests
{
    [TestCase(null)]
    [TestCase(0ul)]
    [TestCase(7ul)]
    public void Keeps_the_incoming_prev_randao(ulong? blobBaseFeeOverride)
    {
        BlockHeader header = Build.A.BlockHeader.WithDifficulty(5).TestObject;
        IReleaseSpec spec = Substitute.For<IReleaseSpec>();
        ValueHash256 prevRandao = TestItem.KeccakA.ValueHash256;
        BlockExecutionContext incoming = BlockExecutionContext.WithPrevRandaoAndBlobBaseFee(header, spec, prevRandao, 3);

        IBlockProcessor.IBlockTransactionsExecutor inner = Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>();
        BlockExecutionContext passed = default;
        inner.When(static x => x.SetBlockExecutionContext(Arg.Any<BlockExecutionContext>()))
            .Do(call => passed = call.Arg<BlockExecutionContext>());
        SimulateRequestState state = new() { BlobBaseFeeOverride = blobBaseFeeOverride };

        new SimulateBlockValidationTransactionsExecutor(inner, state).SetBlockExecutionContext(in incoming);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(passed.PrevRandao, Is.EqualTo(prevRandao));
            Assert.That(passed.BlobBaseFee, Is.EqualTo(((UInt256)(blobBaseFeeOverride ?? 3)).ToValueHash()));
        }
    }
}
