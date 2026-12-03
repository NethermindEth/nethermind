// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

public class AggregatedTxBlockProducerEnvTests
{
    /// <summary>A build marked as holding aggregated transactions without their proof is processed once more, and the rebuild
    /// is returned; an unmarked build, as on every chain without EIP-8288, is returned as the inner processor built it.</summary>
    [Test]
    public void Process_RebuildsOnceOnlyWhenTheProofIsNotReady([Values] bool notReady)
    {
        AggregatedTxProduction production = new();
        Block suggested = Build.A.Block.WithNumber(1).WithTimestamp(100).TestObject;
        Block first = Build.A.Block.WithNumber(1).WithTimestamp(100).TestObject;
        Block rebuilt = Build.A.Block.WithNumber(1).WithTimestamp(100).WithGasUsed(1).TestObject;
        IBlockchainProcessor processor = Substitute.For<IBlockchainProcessor>();
        int builds = 0;
        processor.Process(suggested, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, default).ReturnsForAnyArgs(_ =>
        {
            builds++;
            if (builds == 1 && notReady) production.ExcludeAggregatedFor = (first.ParentHash!, first.Timestamp);
            // The rebuild's processing clears the mark, as AggregatingBlockProcessor does.
            if (builds == 2) production.ExcludeAggregatedFor = null;
            return builds == 1 ? first : rebuilt;
        });
        IBlockProducerEnv inner = Substitute.For<IBlockProducerEnv>();
        inner.ChainProcessor.Returns(processor);
        AggregatedTxBlockProducerEnv env = new(inner, production, LimboLogs.Instance);

        Block? produced = env.ChainProcessor.Process(suggested, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builds, Is.EqualTo(notReady ? 2 : 1));
            Assert.That(produced, Is.SameAs(notReady ? rebuilt : first));
            processor.ReceivedWithAnyArgs(builds).Process(suggested, default, default!, default);
        }
    }
}
