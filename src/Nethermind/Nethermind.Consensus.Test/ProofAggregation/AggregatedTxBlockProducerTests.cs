// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

public class AggregatedTxBlockProducerTests
{
    /// <summary>A build marked as holding aggregated transactions without their proof is rebuilt once, and the rebuild is
    /// returned; an unmarked build, as on every chain without EIP-8288, is returned as the inner producer built it.</summary>
    [Test]
    public async Task BuildBlock_RebuildsOnceOnlyWhenTheProofIsNotReady([Values] bool notReady)
    {
        AggregatedTxProduction production = new();
        Block first = Build.A.Block.WithNumber(1).WithTimestamp(100).TestObject;
        Block rebuilt = Build.A.Block.WithNumber(1).WithTimestamp(100).WithGasUsed(1).TestObject;
        IBlockProducer inner = Substitute.For<IBlockProducer>();
        int builds = 0;
        inner.BuildBlock(default, default, default, default, default, default).ReturnsForAnyArgs(_ =>
        {
            builds++;
            if (builds == 1 && notReady) production.ExcludeAggregatedFor = (first.ParentHash!, first.Timestamp);
            // The rebuild's processing clears the mark, as AggregatingBlockProcessor does.
            if (builds == 2) production.ExcludeAggregatedFor = null;
            return Task.FromResult<Block?>(builds == 1 ? first : rebuilt);
        });
        AggregatedTxBlockProducer producer = new(inner, production, LimboLogs.Instance);

        Block? produced = await producer.BuildBlock(cancellationToken: CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(builds, Is.EqualTo(notReady ? 2 : 1));
            Assert.That(produced, Is.SameAs(notReady ? rebuilt : first));
        }
    }
}
