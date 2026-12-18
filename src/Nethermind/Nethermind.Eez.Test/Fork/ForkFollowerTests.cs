// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Follower;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Eez.Test.Fork;

public class ForkFollowerTests
{
    private static readonly L1Anchor Settling = new(1, TestItem.KeccakA, 0, Keccak.Zero);
    private static readonly Address Beneficiary = SyncSettlementFixture.Beneficiary;

    /// <summary>
    /// The sequencer built the first era block with the fork block's prevRandao, while derivation's seed is zero:
    /// 1. the batch settles the first era block and the block after it;
    /// 2. the local first era block is kept and only the missing block is derived.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task Reconcile_SequencerBuiltN_NoRetreatNoReplay()
    {
        IBlockTree chain = Build.A.BlockTree(Build.A.Block.Genesis.WithMixHash(ForkChainFixture.PrevRandao).TestObject).OfChainLength(1).TestObject;
        BlockHeader f = chain.Head!.Header;
        EezChainRules rules = ForkChainFixture.Rules(f, f.Timestamp + 1_000);
        IDerivedHeaderRules headers = EezHeaderRules.For(rules, new EezSpecProvider(DerivedChain.SpecProvider, rules), DerivedChain.Context);
        ChainEngine engine = new(chain);
        FollowerHeads heads = new(engine, chain, f);
        BatchReconciler reconciler = new(chain, new HeaderRulesExecutor(headers), engine,
            new Rollup0BatchDerivation(DerivedChain.Context, rules), headers, DerivedChain.Context, LimboLogs.Instance);
        DaBlock[] published = [Published(TestItem.PrivateKeyA), Published(TestItem.PrivateKeyB)];
        Block n = HeaderRulesExecutor.Child(headers, f, published[0], Keccak.Zero);
        Block second = HeaderRulesExecutor.Child(headers, n.Header, published[1], Keccak.Zero);
        await engine.Insert(n);
        await heads.SetHead(n.Header);
        engine.Inserted.Clear();
        L1Batch batch = new(76, Keccak.Compute("L1 block"), Keccak.Compute("batch"), 1, true, f.Hash!, [second.Hash!],
            DaPayloadCodec.Encode(SyncSettlementFixture.RollupId, published, []));

        SettledHead end = await reconciler.Reconcile(new ScannedBatch(batch, new L1Settlement(0, 1, second.Hash!, f.Hash!)), Settling,
            new SettledHead(f, Keccak.Zero), heads);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(n.Header.MixHash, Is.EqualTo(ForkChainFixture.PrevRandao), "precondition: the sequencer's first era block carries the fork block's prevRandao");
            Assert.That(end.Endpoint.Hash, Is.EqualTo(second.Hash), "the settled block is derived");
            Assert.That(engine.Inserted.Select(static b => b.Number), Is.EqualTo(new[] { second.Number }), "the first era block is kept, not replayed");
            Assert.That(engine.Forkchoices.Select(static c => c.Head), Has.None.EqualTo(f.Hash), "the head never retreats to the fork block");
        }
    }

    private static DaBlock Published(PrivateKey sender) =>
        new(Beneficiary, [], [SyncSettlementFixture.Encode(Build.A.Transaction.WithNonce(0).SignedAndResolved(sender).TestObject)]);

    /// <summary>Builds each derived block with the header rules, without executing it.</summary>
    private sealed class HeaderRulesExecutor(IDerivedHeaderRules headers) : IDerivedBlockExecutor, IDerivedBlockSession
    {
        public IDerivedBlockSession BeginSession() => this;

        public ValueTask<Block> ExecuteAsync(BlockHeader parent, DerivedBlock derived, CancellationToken token = default) =>
            ValueTask.FromResult(Child(headers, parent, new DaBlock(derived.Beneficiary, derived.ExtraData, derived.Transactions), derived.PrevRandao));

        public static Block Child(IDerivedHeaderRules headers, BlockHeader parent, DaBlock published, Hash256 prevRandao)
        {
            BlockHeader header = headers.Build(parent, published.Beneficiary, published.ExtraData, prevRandao).Header;
            header.StateRoot = parent.StateRoot ?? Keccak.EmptyTreeHash;
            header.ReceiptsRoot = Keccak.EmptyTreeHash;
            header.Bloom = Bloom.Empty;
            return Build.A.Block.WithHeader(header).WithTransactions(published.Transactions.Select(SyncSettlementFixture.Decode).ToArray()).TestObject;
        }

        public void Dispose()
        {
        }
    }
}
