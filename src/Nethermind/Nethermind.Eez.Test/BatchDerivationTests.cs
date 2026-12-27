// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Text.Json;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

[NonParallelizable]
public class BatchDerivationTests
{
    private const string Window = "captured-devnet-anchor-402";
    private const int From = 397;
    private const int To = 402;

    private static readonly Lazy<ISpecProvider> Spec = new(static () => StatelessFixtures.ReadSpecProvider(Window, "chain-config.json"));

    private SyncSettlementFixture _fixture = null!;

    [SetUp]
    public void SetUp() => _fixture = new SyncSettlementFixture();

    /// <summary>
    /// The composer's recorded window, rebuilt from its batch alone:
    /// 1. decode the DA of the <c>postAndVerifyBatch</c> L1 accepted, which settled the window with an anchor;
    /// 2. rebuild each block's transactions, the Sync block's system transactions included;
    /// 3. build each header on the previous recorded one and compare every field derivation fixes.
    /// </summary>
    [Test]
    public void Derive_RecordedDevnetWindow_RebuildsEveryBlock()
    {
        (Block[] recorded, DerivedBlock[] derived, EezSettlementContext context) = RecordedWindow();
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(StatelessFixtures.ReadPostBatch(Window));
        Assert.That(derived, Has.Length.EqualTo(recorded.Length), "the DA spans the recorded window");
        BlockHeader parent = WindowParent();
        for (int i = 0; i < recorded.Length; i++)
        {
            Block block = recorded[i];
            Assert.That(derived[i].Transactions, Is.EqualTo(block.Transactions.Select(SyncSettlementFixture.Encode).ToArray()),
                $"block {block.Number} gets the recorded transactions, byte for byte");
            IReleaseSpec spec = Spec.Value.GetSpec(block.Header);
            BlockHeader header = DerivedHeader.Build(parent, spec, context, derived[i].Beneficiary, derived[i].ExtraData);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Inputs(header), Is.EqualTo(Inputs(block.Header)), $"block {block.Number} gets the recorded header inputs");
                Assert.That(DerivedHeader.Withdrawals(spec), Is.EqualTo(block.Withdrawals), $"block {block.Number} gets the recorded withdrawals");
            }
            parent = block.Header;
        }

        Assert.That(recorded[^1].Transactions.Count(static t => t.IsEezSystemTransaction()), Is.EqualTo(batch.Entries.Length - 1),
            "precondition: the Sync block carries a system transaction per effect");
    }

    /// <summary>
    /// Each block of the recorded window, built from its derived header and transactions on the recorded parent
    /// state, produces the hash the composer settled: roots, gas and bloom come out of execution alone.
    /// </summary>
    [Test]
    public void Build_RecordedDevnetWindow_ReproducesEveryBlockHash()
    {
        (Block[] recorded, DerivedBlock[] derived, EezSettlementContext context) = RecordedWindow();
        EezStatelessExecutor executor = new(Spec.Value, EezChainRules.Rollup0, LimboLogs.Instance);
        DerivedBlockBuilder builder = new(Spec.Value, new Rollup0HeaderRules(Spec.Value, context));
        BlockHeader parent = WindowParent();
        for (int i = 0; i < recorded.Length; i++)
        {
            using Witness witness = StatelessFixtures.ReadWitness(Window, $"witness-{recorded[i].Number}.json");
            StatelessBlockProcessingEnv env = executor.CreateEnvironment(witness);
            (Block built, _) = builder.Build(parent, derived[i], env.BlockProcessor, env.WorldState);
            Assert.That(built.Hash, Is.EqualTo(recorded[i].Hash), $"block {recorded[i].Number} builds to the recorded hash");
            parent = recorded[i].Header;
        }
    }

    [Test]
    public void Build_TransactionInvalidOnTheParentState_Throws()
    {
        (_, DerivedBlock[] derived, EezSettlementContext context) = RecordedWindow();
        using Witness witness = StatelessFixtures.ReadWitness(Window, $"witness-{From}.json");
        StatelessBlockProcessingEnv env = new EezStatelessExecutor(Spec.Value, EezChainRules.Rollup0, LimboLogs.Instance).CreateEnvironment(witness);
        DerivedBlock replayed = derived[0] with { Transactions = [.. derived[0].Transactions, derived[0].Transactions[0]] };
        EezSettlementException error = Assert.Throws<EezSettlementException>(() =>
            new DerivedBlockBuilder(Spec.Value, new Rollup0HeaderRules(Spec.Value, context)).Build(WindowParent(), replayed, env.BlockProcessor, env.WorldState))!;
        Assert.That(error.Message, Does.Contain("does not execute"), "a replayed user transaction fails the block instead of being left out");
    }

    [Test]
    public void Derive_WholeBatchSettled_RebuildsTheSyncBlock([Values(1, 2)] int outboundCalls)
    {
        SyncSettlementFixture fixture = new(outboundCalls);
        DerivedBlock[] derived = Derive(new ProducingSlice(0, 2), fixture.Payload());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(derived[0].Transactions, Is.EqualTo(new[] { fixture.PrecedingTransaction }), "a block before the Sync block keeps its published transactions");
        Assert.That(derived[1].Transactions, Is.EqualTo(fixture.SyncTransactions), "the Sync block is [load, user, delivery], the load staging every call");
        Assert.That(derived[1].ExtraData, Is.EqualTo(new byte[] { 9 }), "the Sync block keeps its published extra data");
    }

    /// <summary>
    /// A competing batch in the same L1 block already applied the outbound effect:
    /// 1. its load and user transaction are not rebuilt, the user transaction is dropped;
    /// 2. the delivery keeps the source ordinal after the skipped load.
    /// When L1 applied only the outbound effect, the inbound effect gets no delivery.
    /// </summary>
    [TestCase(1, 1, 2, 3, TestName = "Derive_OutboundEffectAlreadyApplied_RebuildsOnlyTheDelivery")]
    [TestCase(0, 1, 0, 2, TestName = "Derive_OnlyTheOutboundEffectSettled_DropsTheDelivery")]
    public void Derive_PartlyAppliedEffects_RebuildsOnlyTheAppliedOnes(int skip, int take, int from, int to) =>
        Assert.That(Derive(new ProducingSlice(skip, take), _fixture.Payload())[1].Transactions, Is.EqualTo(_fixture.SyncTransactions[from..to]),
            "only the effects L1 applied in this batch are rebuilt, at their original source ordinals");

    [Test]
    public void Derive_TrailingUserTransaction_FollowsTheEffects()
    {
        byte[] trailing = _fixture.PrecedingTransaction;
        DerivedBlock[] derived = Derive(new ProducingSlice(0, 2), _fixture.Payload(settlingPublished: [_fixture.UserTransaction, trailing]));
        Assert.That(derived[1].Transactions, Is.EqualTo(_fixture.SyncTransactions.Append(trailing).ToArray()),
            "a published transaction that pairs with no effect runs after the deliveries");
    }

    [TestCase(false, TestName = "Derive_FewerUserTransactionsThanOutboundEffects_Throws")]
    [TestCase(true, TestName = "Derive_PayloadOfAnotherRollup_Throws")]
    public void Derive_PayloadThatCannotBeRebuilt_Throws(bool otherRollup)
    {
        EezSettlementException error = Assert.Throws<EezSettlementException>(() => _ = otherRollup
            ? BatchDerivation.Derive(DaPayloadCodec.Decode(_fixture.Payload()), new ProducingSlice(0, 2), SyncSettlementFixture.ChainId,
                SyncSettlementFixture.RollupId + 1, SyncSettlementFixture.L1Parent, EezConstants.Eezl2Address)
            : Derive(new ProducingSlice(0, 2), _fixture.Payload(settlingPublished: [])))!;
        if (!otherRollup) Assert.That(error.Failure, Is.EqualTo(EezSettlementFailure.InvalidDaPayload), "the DA cannot pair every outbound effect with its user transaction");
    }

    [TestCase(0, 1, 0, 0, TestName = "AnchorOnly")]
    [TestCase(0, 3, 0, 2, TestName = "AnchorAndTwoEffects")]
    [TestCase(1, 2, 0, 2, TestName = "AnchorAlreadyApplied")]
    [TestCase(3, 1, 2, 1, TestName = "LastEffectOnly")]
    public void OfSettledRun_ClaimedSteps_SkipsTheAnchor(int start, int length, int skip, int take) =>
        Assert.That(ProducingSlice.OfSettledRun(start, length), Is.EqualTo(new ProducingSlice(skip, take)), "claimed step i is effect i - 1");

    /// <summary>The recorded blocks and the blocks derivation rebuilds from the batch that settled them, all of it applied.</summary>
    private static (Block[] Recorded, DerivedBlock[] Derived, EezSettlementContext Context) RecordedWindow()
    {
        Block[] recorded = Enumerable.Range(From, To - From + 1)
            .Select(static n => Rlp.Decode<Block>(StatelessFixtures.ReadBlock(Window, $"block-{n}.rlp.hex"))!).ToArray();
        JsonElement oracle = StatelessFixtures.ReadJson(Window, "oracle.json");
        PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(StatelessFixtures.ReadPostBatch(Window));
        EezSettlementContext context = new(oracle.GetProperty("rollup_id").GetUInt64(), oracle.GetProperty("l2_chain_id").GetUInt64(), Address.Zero, default,
            oracle.GetProperty("l2_block_time_seconds").GetUInt64());
        DerivedBlock[] derived = BatchDerivation.Derive(DaPayloadCodec.Decode(batch.CallData), ProducingSlice.OfSettledRun(0, batch.Entries.Length),
            context.ChainId, context.RollupId, null, EezConstants.Eezl2Address);
        return (recorded, derived, context);
    }

    [TestCase(0UL, TestName = "Derive_Rollup0EffectsOutsideALiveL1Block_Throws")]
    [TestCase(ulong.MaxValue, TestName = "Derive_Rollup0EffectsInALiveL1Block_RebuildsTheWindow")]
    public void Derive_Rollup0Effects_SettleOnlyInALiveL1Block(ulong anchorSelector)
    {
        EezSettlementContext context = new(SyncSettlementFixture.RollupId, SyncSettlementFixture.ChainId, Address.Zero, default, 2);
        DecodedBatch decoded = new Rollup0BatchDerivation(context, EezChainRules.Rollup0).Decode(_fixture.Payload());
        DerivationInputs inputs = new(Keccak.Zero, Build.A.BlockHeader.TestObject,
            new L1Anchor(1, Keccak.Zero, 0, Keccak.Zero) { ParentHash = SyncSettlementFixture.L1Parent }, false)
        { AnchorSelector = anchorSelector };
        if (anchorSelector == ulong.MaxValue)
            Assert.That(decoded.Derive(new ProducingSlice(0, 2), in inputs)[1].Transactions, Is.EqualTo(_fixture.SyncTransactions),
                "a live L1 block settles the native effects");
        else
            Assert.That(() => decoded.Derive(new ProducingSlice(0, 2), in inputs),
                Throws.TypeOf<EezSettlementException>().With.Message.Contains("outside a live L1 block"));
    }

    [Test]
    public void Derive_Rollup0RulesWithAnotherEezl2_TargetsItsSystemTransactionsAtIt()
    {
        Address otherEezl2 = new("0x00000000000000000000000000000000000Ee702");
        EezChainRules otherRules = Rollup0ExecutionProfile.Instance.Create(eezl2Address: otherEezl2);
        SyncSettlementFixture fixture = new(rules: otherRules);
        EezSettlementContext context = new(SyncSettlementFixture.RollupId, SyncSettlementFixture.ChainId, Address.Zero, default, 2);
        DerivationInputs inputs = new(Keccak.Zero, Build.A.BlockHeader.TestObject,
            new L1Anchor(1, Keccak.Zero, 0, Keccak.Zero) { ParentHash = SyncSettlementFixture.L1Parent }, false)
        { AnchorSelector = ulong.MaxValue };

        byte[][] derived = new Rollup0BatchDerivation(context, otherRules).Decode(fixture.Payload()).Derive(new ProducingSlice(0, 2), in inputs)[1].Transactions;
        byte[][] underDefault = new Rollup0BatchDerivation(context, EezChainRules.Rollup0).Decode(fixture.Payload()).Derive(new ProducingSlice(0, 2), in inputs)[1].Transactions;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Settling.Transactions[0].To, Is.EqualTo(otherEezl2), "precondition: the window's system transactions call the other manager");
            Assert.That(derived, Is.EqualTo(fixture.SyncTransactions), "derivation under the rules rebuilds the system transactions to the rules' EEZL2");
            Assert.That(underDefault, Is.Not.EqualTo(fixture.SyncTransactions), "the default EEZL2 rebuilds other system transactions");
        }
    }

    private static DerivedBlock[] Derive(ProducingSlice slice, byte[] payload) =>
        BatchDerivation.Derive(DaPayloadCodec.Decode(payload), slice, SyncSettlementFixture.ChainId, SyncSettlementFixture.RollupId,
            SyncSettlementFixture.L1Parent, EezConstants.Eezl2Address);

    /// <summary>The block before the window, which the first block's witness carries.</summary>
    private static BlockHeader WindowParent()
    {
        using Witness witness = StatelessFixtures.ReadWitness(Window, $"witness-{From}.json");
        return witness.Headers.Select(static h => Rlp.Decode<BlockHeader>(h)!).Single(static h => h.Number == From - 1);
    }

    private static object Inputs(BlockHeader header) => new
    {
        header.ParentHash,
        header.Number,
        header.Beneficiary,
        ExtraData = Convert.ToHexString(header.ExtraData),
        header.Timestamp,
        header.GasLimit,
        header.MixHash,
        header.Nonce,
        header.Difficulty,
        header.UnclesHash,
        header.ParentBeaconBlockRoot,
        header.BaseFeePerGas,
        header.ExcessBlobGas,
    };
}
