// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Config;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Eez.Sequencer;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

public partial class RollupXGenesisTests
{
    [Test]
    [NonParallelizable]
    public async Task SequencerPoolSession_OrdinaryBlock_TakesWhatThePayloadBuilderTakesAndBuildsStrictly()
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        DerivedBlock ordinary = (await follower.Derive(parent, OperationsPayload.Encode([Run(1), Run(5)]), 2))[0];
        byte[] first = Wire(PoolTransaction(0, 100_000));
        byte[] replayed = Wire(PoolTransaction(0, 100_000, value: 1));
        byte[] pastTheGasLeft = Wire(PoolTransaction(1, EezChainRules.RollupXBlockGasLimit));
        byte[] second = Wire(PoolTransaction(1, 100_000));
        byte[][] candidates = [first, replayed, pastTheGasLeft, second];

        NativeDerivedBlockExecutor executor = (NativeDerivedBlockExecutor)follower.Resolve<IDerivedBlockExecutor>();
        RollupXPoolSelection selection = new(0, int.MaxValue, RollupXSequencingDa.EmptyBlockBytes);
        using (IDerivedBlockSession session = executor.BeginPoolSession(selection))
        {
            await session.ExecuteAsync(parent, ordinary with { Transactions = candidates });
        }

        byte[][] taken = selection.Taken(candidates);
        Block block;
        using (IDerivedBlockSession session = executor.BeginSession())
        {
            block = await session.ExecuteAsync(parent, ordinary with { Transactions = taken });
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(taken, Is.EqualTo(new[] { first, second }),
                "an invalid transaction and one past the gas left are skipped (rX:crates/eez-node-common/src/payload_builder.rs:171,254)");
            Assert.That(block.Transactions.Length, Is.EqualTo(2), "followers rebuild the block strictly from what the sequencer took");
            Assert.That(block.GasUsed, Is.EqualTo(2 * GasCostOf.Transaction));
            Assert.That(block.Header.TxRoot, Is.EqualTo(TxTrie.CalculateRoot(block.Transactions)));
        }
    }

    [Test]
    [NonParallelizable]
    public async Task SequencerBlocks_PrevRandao_FollowsTheSelectedL1Origin()
    {
        using NativeFollowerFixture follower = new(sequencer: true);
        BlockHeader parent = follower.Parent(importedEndpoint: 1);
        L1Anchor settling = follower.Settling(2);
        EezL1Block l1 = new() { Number = settling.Number, Hash = settling.Hash, ParentHash = settling.ParentHash!, Timestamp = settling.Timestamp, MixHash = settling.MixHash };
        NativeHistoryState state = follower.Resolve<NativeParentHistory>().ReadParent(parent);
        NativeL1HeaderChain chain = await follower.Resolve<NativeCanonicalHistory>().Prepare(state.Endpoint, settling, CancellationToken.None);

        Hash256 prevRandao = await follower.Resolve<IRollupXBlocks>().PrevRandao(parent, l1, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.Endpoint, Is.EqualTo(1UL), "precondition: the parent's origin is L1 block 1");
            Assert.That(prevRandao.ValueHash256, Is.EqualTo(chain.At(1).PrevRandao), "a cross-chain simulation must see the PREVRANDAO of the Sync block it composes for");
            Assert.That(prevRandao, Is.Not.EqualTo(Keccak.Zero));
        }
    }

    [TestCase(0, 1, TestName = "SequencerPoolSession_DaBudgetOfOneTransaction_DefersTheRest")]
    [TestCase(1, 2, TestName = "SequencerPoolSession_DeferredTransaction_CostsNoBudget")]
    public async Task SequencerPoolSession_DaBudget_DefersWhatDoesNotFit(int spare, int expected)
    {
        using NativeFollowerFixture follower = new();
        BlockHeader parent = follower.Parent();
        using IDisposable decoder = HistoryDecoder();
        DerivedBlock ordinary = (await follower.Derive(parent, OperationsPayload.Encode([Run(1), Run(5)]), 2))[0];
        Transaction first = PoolTransaction(0, 100_000);
        Transaction large = Build.A.Transaction.WithChainId(1).WithNonce(1).WithTo(TestItem.AddressB).WithGasLimit(1_000_000).WithData(new byte[10_000])
            .WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction second = PoolTransaction(1, 100_000);
        byte[][] candidates = [Wire(first), Wire(large), Wire(second)];
        int budget = RollupXSequencingDa.EmptyBlockBytes + RollupXSequencingDa.TransactionBytes(first) + spare * RollupXSequencingDa.TransactionBytes(second);

        RollupXPoolSelection selection = new(0, budget, RollupXSequencingDa.EmptyBlockBytes);
        using (IDerivedBlockSession session = ((NativeDerivedBlockExecutor)follower.Resolve<IDerivedBlockExecutor>()).BeginPoolSession(selection))
        {
            await session.ExecuteAsync(parent, ordinary with { Transactions = candidates });
        }

        Assert.That(selection.Taken(candidates).Length, Is.EqualTo(expected), "rX:crates/eez-node-common/src/payload.rs:323");
    }

    [Test]
    [NonParallelizable]
    public void SequencingDa_BlockLimit_ReservesTheIntervalAndChargesItsEarlierBlocks()
    {
        using NativeFollowerFixture follower = new();
        Block seventh = Build.A.Block.WithNumber(7).WithTransactions(PoolTransaction(0, 100_000)).TestObject;
        IBlockTree tree = Substitute.For<IBlockTree>();
        tree.FindBlock(seventh.Hash!, BlockTreeLookupOptions.None).Returns(seventh);
        RollupXSequencingDa da = new(tree, follower.Resolve<NativeL1Rules>(), 6, 2, 6);
        BlockHeader sixth = Build.A.BlockHeader.WithNumber(6).TestObject;
        BlockHeader fifth = Build.A.BlockHeader.WithNumber(5).TestObject;
        int first = da.BlockLimit(sixth, 14, 1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(da.BlockLimit(fifth, 12, 1), Is.EqualTo(RollupXSequencingDa.EmptyBlockBytes + RollupXSequencingDa.HistoryReserveBytes),
                "a Sync block takes no pool data (rX:crates/eez-composer/src/composer/sequencing.rs:183)");
            Assert.That(first, Is.GreaterThan(RollupXSequencingDa.EmptyBlockBytes));
            Assert.That(da.BlockLimit(seventh.Header, 16, 1), Is.EqualTo(first + RollupXSequencingDa.EmptyBlockBytes - RollupXSequencingDa.BlockBytes(seventh)),
                "an earlier block of the interval is charged its own bytes instead of an empty reservation (sequencing.rs:193)");
        }
    }

    [TestCase(true, TestName = "WithCrossChain_PostsOnlyBundles")]
    [TestCase(false, TestName = "WithoutCrossChain_MayFallBackToTheMempool")]
    public void SequencerPosting_BundlesOnlyFollowsCrossChain(bool crossChain)
    {
        EezConfig config = new()
        {
            RegistryAddress = TestItem.AddressA.ToString(),
            PosterAddress = TestItem.AddressB.ToString(),
            CrossChainEnabled = crossChain,
        };

        Assert.That(RollupXModule.SequencerPosting(config).BundlesOnly, Is.EqualTo(crossChain),
            "inbound L1 transactions must land right after their batch: rX:crates/eez-l1/src/submitter.rs never falls back to the mempool");
    }

    [Test]
    [NonParallelizable]
    public void Resolve_RollupXSequencer_FiltersThePoolBySequencingData()
    {
        using NativeFollowerFixture follower = new(sequencer: true);

        Assert.That(follower.Resolve<IEnumerable<IIncomingTxFilter>>(), Has.Some.InstanceOf<RollupXTransactionDaFilter>(),
            "the pool admits only what an ordinary block can carry (rX:crates/eez-node-common/src/pool.rs:171)");
    }

    [Test]
    [NonParallelizable]
    public void Resolve_RollupXSequencer_CommitsItsBlocksWithoutTheLiveBlockProducer()
    {
        using NativeFollowerFixture follower = new(sequencer: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(follower.Container.IsRegistered<IRollupXBlocks>(), Is.True, "the RollupX sequencer is loaded");
            Assert.That(follower.Container.IsRegistered<LiveBlockProducer>(), Is.False,
                "RollupX builds every block itself and never opens a block producer environment (rX:crates/eez-driver/src/sequencer.rs:1093)");
            Assert.That(follower.Container.IsRegistered<SequencedBlockCommitter>(), Is.True);
        }
    }

    [Test]
    [NonParallelizable]
    public void Resolve_RollupXSequencerWithCrossChain_HoldsCrossChainTransactions([Values] bool crossChain)
    {
        using NativeFollowerFixture follower = new(sequencer: true, crossChain: crossChain);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(follower.Resolve<ITxSender>(), crossChain ? Is.InstanceOf<CrossChainTxSender>() : Is.Not.InstanceOf<CrossChainTxSender>(),
                "L2 transactions that call EEZL2 are held, as the upstream L2 front holds them");
            Assert.That(follower.Container.IsRegistered<IEezCrossChainRpcModule>(), Is.EqualTo(crossChain));
            if (crossChain)
            {
                Assert.That(follower.Resolve<IEezCrossChainRpcModule>(), Is.Not.Null);
                Assert.That(follower.Resolve<CrossChainIngress>().IsReady, Is.False, "nothing drains the pool before the sequencer starts");
            }
        }
    }

    private static Transaction PoolTransaction(ulong nonce, ulong gasLimit, ulong value = 0) =>
        Build.A.Transaction.WithChainId(1).WithNonce(nonce).WithTo(TestItem.AddressB).WithGasLimit(gasLimit).WithValue(value)
            .WithGasPrice(2).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
}
