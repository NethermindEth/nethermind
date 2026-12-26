// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Profiles;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Evm;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;
using static Nethermind.Eez.Test.TestWords;
using static Nethermind.Eez.Test.SyncSettlementFixture;

namespace Nethermind.Eez.Test;

[NonParallelizable]
public class SyncSettlementTests
{
    private static readonly Address OtherEezl2 = new("0x00000000000000000000000000000000000Ee702");
    private static readonly EezChainRules OtherRules = Rollup0ExecutionProfile.Instance.Create(eezl2Address: OtherEezl2);

    private NativeDecoderScope _decoders = null!;

    [SetUp]
    public void RegisterRollup0Decoder() => _decoders = new NativeDecoderScope(EezChainRules.Rollup0);

    [TearDown]
    public void RestoreDecoder() => _decoders.Dispose();

    [Test]
    public void BuildTransactions_MixedEffects_LoadsEachOutboundBeforeItsUserThenDeliversInbound([Values(1, 2)] int outboundCalls)
    {
        SyncSettlementFixture fixture = new(outboundCalls);
        Transaction load = Decode(fixture.SyncTransactions[0]);
        Transaction delivery = Decode(fixture.SyncTransactions[2]);
        ExecutionTable table = EezCalldata.DecodeLoadExecutionTable(load.Data.Span);
        Assert.That(fixture.SyncTransactions, Has.Length.EqualTo(3), "one load stages every call of its user transaction");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(fixture.SyncTransactions[1], Is.EqualTo(fixture.UserTransaction), "the user transaction consumes the load right before it");
        Assert.That((load.GetEezSourceHash(), delivery.GetEezSourceHash()), Is.EqualTo((new Hash256(Source.Entry(0)), new Hash256(Source.Entry(1)))),
            "source ordinals run in transaction order");
        Assert.That((load.Value, delivery.Value), Is.EqualTo((UInt256.Zero, (UInt256)7)), "only a delivery carries value");
        Assert.That(load.ChainId, Is.EqualTo(ChainId));
        Assert.That(table.Entries, Has.Length.EqualTo(outboundCalls), "the load stages one row per call");
        Assert.That(table.StaticEntries, Is.Empty);
        for (int i = 0; i < table.Entries.Length; i++)
        {
            ValueHash256 proxy = fixture.EventCallHashes[i];
            Assert.That((table.Entries[i].ProxyEntryHash, table.Entries[i].RollingHash), Is.EqualTo((proxy, RollingHash.SeedL2(proxy))),
                $"row {i} is keyed by the call at its position");
            Assert.That((table.Entries[i].Success, table.Entries[i].ReturnData), Is.EqualTo((true, fixture.OutboundResults[i])),
                $"row {i} returns its call's L1 result to the user transaction");
            Assert.That((table.Entries[i].IncomingCalls, table.Entries[i].ExpectedOutgoingCalls), Is.EqualTo((Array.Empty<CrossChainCall>(),
                Array.Empty<ExpectedCall>())), $"row {i} re-executes nothing on L2");
        }

        Assert.That(EezCalldata.EncodeEntry(fixture.Observation.DerivedDaEntry), Is.EqualTo(EezCalldata.EncodeEntry(fixture.InboundAction.ToEntry(RollupId))),
            "the delivery re-inspects to the entry derivation rebuilds from its action");
    }

    [TestCaseSource(nameof(UnloweredEntries))]
    public void BuildTransactions_EntryThatCannotBeLowered_Throws(Func<ExecutionEntry, ExecutionEntry> mutate, bool asOutbound)
    {
        SyncSettlementFixture fixture = new();
        ExecutionEntry entry = mutate(asOutbound ? fixture.OutboundDaEntry : fixture.InboundAction.ToEntry(RollupId));
        Assert.Throws<EezSettlementException>(() => SyncBlock.BuildNativeTransactions(asOutbound ? [([entry], fixture.UserTransaction)] : [], asOutbound ? [] : [entry],
            RollupId, 0, EezConstants.Eezl2Address, Source));
    }

    [Test]
    public void Verify_SyncEffectWindow_EveryCheckPassesAndSignsTheLiveDigest()
    {
        SyncSettlementFixture fixture = new();
        TestSpecProvider specs = new(London.Instance);
        EezSettlementContext context = new(RollupId, ChainId, TestItem.AddressC, Keccak.Compute("verification key").ValueHash256, 2);
        BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithTimestamp(1_000).WithGasLimit(GasLimit).TestObject;
        genesis.Hash = genesis.CalculateHash();
        Block preceding = Derived(genesis, context, [], fixture.PrecedingBlock.Transactions);
        Block settling = Derived(preceding.Header, context, [9], fixture.Settling.Transactions);
        ValueHash256 emptyPrefix = Keccak.Compute("empty prefix").ValueHash256;
        ValueHash256 outboundEnd = Keccak.Compute("outbound end").ValueHash256;
        EezStatelessBlockResult[] window =
        [
            new(preceding, genesis, [new TxReceipt { StatusCode = StatusCode.Success, Logs = [] }], []),
            new(settling, preceding.Header, fixture.SettlingReceipts(),
            [
                new(EezTransactionCheckpoint.PreExecution, Keccak.Zero, new Hash256(emptyPrefix)),
                new(1, Keccak.Zero, new Hash256(outboundEnd)),
                new(2, Keccak.Zero, settling.Hash!),
            ]),
        ];
        RollupUpdate anchorUpdate = new(RollupId, genesis.Hash.ValueHash256, emptyPrefix, Int256.Int256.Zero);
        ExecutionEntry anchor = new([anchorUpdate], default, [], [], RollingHash.SeedL1(anchorUpdate, default), RollupId, true, []);
        (ExecutionEntry outbound, _, ExecutionEntry inbound, _) = fixture.ClaimedEntries(emptyPrefix, outboundEnd, settling.Hash!.ValueHash256);
        PostBatch batch = new([], [anchor, outbound, inbound], [], 2, 0, [context.ProofSystem], [new RollupProofSystems(RollupId, [0])], [],
            fixture.Payload(), [], ulong.MaxValue, false);
        byte[] calldata = EezCalldata.EncodePostAndVerifyBatch(batch);

        ValueHash256 digest = EezSettlementVerifier.Verify(calldata, window, context, specs, EezChainRules.Rollup0, Target);

        ValueHash256 reference = PublicInputs.Compute(PostBatchRules.EntryHashes(batch), [], [], batch.CallData,
            [new RollupProofAssignment(RollupId, [0], [context.VerificationKey], Target.CustomData())], 1, Address.Zero)[0];
        EezAttestationSigner signer = new(TestItem.PrivateKeyD);
        byte[] signature = signer.Sign(digest);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(digest, Is.EqualTo(reference), "the verified window signs the public inputs hash of its entries, DA and live L1 context");
        Assert.That(new EthereumEcdsa(0).RecoverAddress(new Signature(signature.AsSpan(0, 64), signature[64] - 27), in digest), Is.EqualTo(signer.Address),
            "the attester signs the raw digest");
        Assert.That(EezSettlementVerifier.Verify(calldata, window, context, specs, EezChainRules.Rollup0, Target with { Timestamp = Target.Timestamp + 1 }),
            Is.Not.EqualTo(digest), "the target time is part of the digest");
        Assert.That(() => EezSettlementVerifier.Verify(calldata, window, context, specs, EezChainRules.Rollup0, Target with { ParentHash = TestItem.KeccakA }),
            Throws.TypeOf<EezSettlementException>(), "the native source hashes bind the effects to the posting L1 parent");
    }

    [TestCase(false, TestName = "Verify_EffectsWithoutPostingContext_Throws")]
    [TestCase(true, TestName = "Verify_EffectsWithZeroL1Parent_Throws")]
    public void Verify_EffectsWithoutLiveParent_Throw(bool zeroParent)
    {
        SyncSettlementFixture f = new();
        L1PostingTarget? target = zeroParent ? Target with { ParentHash = Hash256.Zero } : null;
        Assert.That(Assert.Throws<EezSettlementException>(() =>
            DaVerification.Verify(f.Payload(), f.Window, f.Outbound, f.Inbound, ChainId, RollupId, target, f.SettlingReceipts(), EezConstants.Eezl2Address))!.Message,
            Does.Contain("live L1 parent"));
    }

    [TestCase("L", TestName = "EffectTransactionsOf_BlockEndingInsideAGroup_Throws")]
    [TestCase("LD", TestName = "EffectTransactionsOf_LoadWithoutItsUser_Throws")]
    public void EffectTransactionsOf_IncompleteNativeGroup_Throws(string layout) =>
        Assert.That(() => SettlingBlock.EffectTransactionsOf(Build.A.Block.WithTransactions(Layout(layout)).TestObject, EezConstants.Eezl2Address), Throws.TypeOf<EezSettlementException>());

    [TestCase("", new int[0], TestName = "NoTransactions")]
    [TestCase("UUU", new int[0], TestName = "UserTransactionsEndNoEffect")]
    [TestCase("LU", new[] { 1 }, TestName = "LoadPairsWithItsUser")]
    [TestCase("DD", new[] { 0, 1 }, TestName = "DeliveriesStandAlone")]
    [TestCase("UD", new[] { 1 }, TestName = "TrailingDelivery")]
    [TestCase("LULU", new[] { 1, 3 }, TestName = "TwoOutboundPairs")]
    public void EffectTransactionsOf_EndsAnEffectAtEachCompleteNativeGroup(string layout, int[] expected) =>
        Assert.That(SettlingBlock.EffectTransactionsOf(Build.A.Block.WithTransactions(Layout(layout)).TestObject, EezConstants.Eezl2Address), Is.EqualTo(expected));

    private static Transaction[] Layout(string layout) => Array.ConvertAll(layout.ToCharArray(), static c => c switch
    {
        'L' => SystemTransactions.Native(1, data: Bytes.FromHexString(EezCalldata.LoadExecutionTableSelector.ToString("x8"))),
        'D' => SystemTransactions.Native(1, data: Bytes.FromHexString(EezCalldata.ExecuteIncomingCrossChainCallSelector.ToString("x8"))),
        _ => Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject,
    });

    private static Block Derived(BlockHeader parent, EezSettlementContext context, byte[] extraData, Transaction[] transactions)
    {
        IReleaseSpec spec = London.Instance;
        BlockHeader header = DerivedHeader.Build(parent, spec, context, Beneficiary, extraData);
        header.Hash = header.CalculateHash();
        return new Block(header, transactions, [], DerivedHeader.Withdrawals(spec));
    }

    [Test]
    public void Inspect_SyncBlock_ObservesTheDeliveryAndTheOutboundEvent([Values(1, 2)] int outboundCalls)
    {
        SyncSettlementFixture fixture = new(outboundCalls);
        SettlingBlock observed = SettlingBlock.Inspect(fixture.Settling, fixture.SettlingReceipts(), RollupId, EezConstants.Eezl2Address);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(observed.SystemTransactions, Is.EqualTo(new[] { true, false, true }));
        Assert.That(observed.EffectTransactions, Is.EqualTo(new[] { 1, 2 }));
        Assert.That(observed.InboundCandidates, Is.EqualTo(new[] { new InboundCandidate(2, fixture.Observation, null, false) }).Using<InboundCandidate>(SameCandidate));
        Assert.That(observed.OutboundEvents, Is.EqualTo(fixture.EventCallHashes.Select(static (h, i) => new OutboundEvent(1, i, true, h, 0))),
            "the user transaction emits one event per call, in call order");
    }

    [Test]
    public void Inspect_RevertedLoad_Throws()
    {
        SyncSettlementFixture fixture = new();
        EezSettlementException e = Assert.Throws<EezSettlementException>(() => SettlingBlock.Inspect(fixture.Settling, fixture.SettlingReceipts(StatusCode.Failure), RollupId, EezConstants.Eezl2Address))!;
        Assert.That((e.Message.Contains("reverted"), e.PoisonedTransactionIndex), Is.EqualTo((true, (int?)1)), "the user transaction the load stages can be evicted");
    }

    [Test]
    public void Inspect_RevertedSystemTransactionThatIsNotALoad_PoisonsNothing()
    {
        Block block = Build.A.Block.WithTransactions(SystemTransactions.Native(ChainId, data: [1, 2, 3, 4]),
            Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject).TestObject;
        EezSettlementException e = Assert.Throws<EezSettlementException>(() => SettlingBlock.Inspect(block,
            [new TxReceipt { StatusCode = StatusCode.Failure, Logs = [] }, new TxReceipt { StatusCode = StatusCode.Success, Logs = [] }], RollupId, EezConstants.Eezl2Address))!;

        Assert.That(e.PoisonedTransactionIndex, Is.Null);
    }

    [Test]
    public void Inspect_RevertedDelivery_KeepsItAsAnInvalidCandidate()
    {
        SyncSettlementFixture fixture = new();
        SettlingBlock observed = SettlingBlock.Inspect(fixture.Settling, fixture.SettlingReceipts(deliveryStatus: StatusCode.Failure), RollupId, EezConstants.Eezl2Address);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(observed.InboundCandidates, Has.Length.EqualTo(1));
        Assert.That((observed.InboundCandidates[0].TransactionIndex, observed.InboundCandidates[0].Observation), Is.EqualTo((2, (InboundObservation?)null)));
        Assert.That(observed.InboundCandidates[0].Error, Does.Contain("reverted"));
    }

    [TestCaseSource(nameof(EnsureNoEffectsCases))]
    public void EnsureNoEffects_RejectsEveryEffect(Func<SyncSettlementFixture, (Block, TxReceipt[])> window, bool throws)
    {
        (Block block, TxReceipt[] receipts) = window(new SyncSettlementFixture());
        Action ensure = () => SettlingBlock.EnsureNoEffects(block, receipts, EezConstants.Eezl2Address);
        if (throws) Assert.Throws<EezSettlementException>(ensure.Invoke);
        else Assert.DoesNotThrow(ensure.Invoke);
    }

    [TestCaseSource(nameof(EventLogs))]
    public bool Observe_EventLog_DecodesOnlyTheCanonicalEncoding(LogEntry log) =>
        OutboundEvent.Observe([new TxReceipt { Logs = [log] }], EezConstants.Eezl2Address) is [{ IsCanonical: true }];

    [Test]
    public void Observe_OtherEmitterOrEvent_IsIgnored() =>
        Assert.That(OutboundEvent.Observe([new TxReceipt { Logs = [EventLog(default, emitter: L1Target), new(EezConstants.Eezl2Address, [], [Keccak.Zero])] }], EezConstants.Eezl2Address),
            Is.Empty);

    [Test]
    public void EnsureNoEffects_AnotherEezl2_SeesItsEvents()
    {
        Block preceding = new SyncSettlementFixture().PrecedingBlock;
        TxReceipt[] receipts = [new TxReceipt { Logs = [EventLog(EventCallHash, emitter: OtherEezl2)] }];

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.DoesNotThrow(() => SettlingBlock.EnsureNoEffects(preceding, receipts, EezConstants.Eezl2Address));
        Assert.Throws<EezSettlementException>(() => SettlingBlock.EnsureNoEffects(preceding, receipts, OtherEezl2));
    }

    [Test]
    public void BuildNativeTransactions_AnotherEezl2_TargetsItAndGroupsAroundIt()
    {
        SyncSettlementFixture fixture = new();
        byte[][] bytes = SyncBlock.BuildNativeTransactions([(fixture.OutboundDaEntries, fixture.UserTransaction)],
            [fixture.InboundAction.ToEntry(RollupId)], RollupId, 0, OtherEezl2, Source);
        using NativeDecoderScope decoders = new(OtherRules);
        Transaction[] transactions = Array.ConvertAll(bytes, Decode);
        Block block = Build.A.Block.WithTransactions(transactions).TestObject;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((transactions[0].To, transactions[2].To), Is.EqualTo(((Address?)OtherEezl2, (Address?)OtherEezl2)));
        Assert.That(SettlingBlock.EffectTransactionsOf(block, OtherEezl2), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(() => SettlingBlock.EffectTransactionsOf(block, EezConstants.Eezl2Address), Throws.TypeOf<EezSettlementException>());
    }

    [Test]
    public void Derive_AnotherEezl2_TargetsItsSystemTransactions()
    {
        SyncSettlementFixture fixture = new();

        DerivedBlock[] blocks = BatchDerivation.Derive(DaPayloadCodec.Decode(fixture.Payload()), new ProducingSlice(0, 2), ChainId, RollupId, L1Parent, OtherEezl2);

        using NativeDecoderScope decoders = new(OtherRules);
        Assert.That(Decode(blocks[^1].Transactions[0]).To, Is.EqualTo(OtherEezl2));
    }

    [Test]
    public void Verify_WindowBuiltWithAnotherEezl2_PassesOnlyUnderIt()
    {
        SyncSettlementFixture fixture = new(rules: OtherRules);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(fixture.Settling.Transactions[0].To, Is.EqualTo(OtherEezl2));
        Assert.DoesNotThrow(() => DaVerification.Verify(fixture.Payload(), fixture.Window, fixture.Outbound, fixture.Inbound, ChainId, RollupId, Target,
            fixture.SettlingReceipts(), OtherEezl2));
        Assert.That(() => DaVerification.Verify(fixture.Payload(), fixture.Window, fixture.Outbound, fixture.Inbound, ChainId, RollupId, Target,
            fixture.SettlingReceipts(), EezConstants.Eezl2Address), Throws.TypeOf<RlpReaderException>().With.Message.Contains("destination"),
            "the default EEZL2 codec cannot carry a system transaction to another manager");
    }

    [TestCase(true, TestName = "Verify_SyncBlockAndItsPayload_Passes")]
    [TestCase(false, TestName = "Verify_WindowWithoutEffects_PublishesTheSettlingBlockWhole")]
    public void Verify_ValidWindow_Passes(bool effects)
    {
        SyncSettlementFixture fixture = new();
        Action verify = effects ? VerifyPayload(fixture, fixture.Payload())
            : () => DaVerification.Verify(DaPayloadCodec.Encode(RollupId, [new DaBlock(Beneficiary, [], [fixture.PrecedingTransaction])], []),
                [fixture.PrecedingBlock], [], [], ChainId, RollupId, null, [], EezConstants.Eezl2Address);

        Assert.DoesNotThrow(verify.Invoke);
    }

    [TestCase("source")]
    [TestCase("gas")]
    [TestCase("parent")]
    [TestCase("none")]
    public void Verify_NativeSyncBlockBindsSourceAndPositionalGas(string mutation)
    {
        SyncSettlementFixture fixture = new();
        Hash256 parent = Keccak.Compute("L1 parent");
        NativeLiveSource source = new(ChainId, parent.ValueHash256);
        TxReceipt[] receipts = fixture.SettlingReceipts();
        receipts[0].GasUsedTotal = 100_000;
        receipts[1].GasUsedTotal = 15_000_000;
        receipts[2].GasUsedTotal = 15_100_000;
        const ulong gasLimit = 30_000_000;
        NativeRollup0Decoder decoder = new();
        byte[][] bytes = SyncBlock.BuildNativeTransactions([([fixture.OutboundDaEntry], fixture.UserTransaction)],
            [fixture.InboundAction.ToEntry(RollupId)], RollupId, 0, EezConstants.Eezl2Address, source, receipts, gasLimit);
        Transaction[] transactions = Array.ConvertAll(bytes, encoded => decoder.Decode(encoded, RlpBehaviors.SkipTypedWrapping)!);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactions[2].GasLimit, Is.EqualTo(15_000_000UL));
            Assert.That(transactions[2].GetEezSourceHash(), Is.EqualTo(new Hash256(source.Entry(1))));
        }
        if (mutation == "source") transactions[2].ExtensionData = new Hash256(source.Entry(0));
        if (mutation == "gas") transactions[2].GasLimit++;
        if (mutation == "parent") parent = Keccak.Compute("other L1 parent");
        Block settling = Build.A.Block.WithNumber(2).WithGasLimit(gasLimit).WithBeneficiary(Beneficiary).WithExtraData([9])
            .WithTransactions(transactions).TestObject;
        void Verify() => DaVerification.Verify(fixture.Payload(), [fixture.PrecedingBlock, settling], fixture.Outbound,
            fixture.Inbound, ChainId, RollupId, new L1PostingTarget(123, parent), receipts, EezConstants.Eezl2Address);
        if (mutation == "none") Assert.DoesNotThrow(Verify);
        else Assert.That(Verify, Throws.TypeOf<EezSettlementException>());
    }

    [Test]
    public void Derive_ConsumedNativePrefixPreservesOriginalSourceOrdinal()
    {
        SyncSettlementFixture fixture = new();
        Hash256 parent = Keccak.Compute("L1 parent");
        DerivedBlock[] blocks = BatchDerivation.Derive(DaPayloadCodec.Decode(fixture.Payload()), new ProducingSlice(1, 1), ChainId, RollupId, parent, EezConstants.Eezl2Address);
        Assert.That(blocks[^1].Transactions, Has.Length.EqualTo(1));
        Transaction delivery = new NativeRollup0Decoder().Decode(blocks[^1].Transactions[0], RlpBehaviors.SkipTypedWrapping)!;
        NativeLiveSource source = new(ChainId, parent.ValueHash256);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(delivery.GetEezSourceHash(), Is.EqualTo(new Hash256(source.Entry(1))));
        Assert.That(delivery.Nonce, Is.Zero);
        Assert.That(delivery.SenderAddress, Is.EqualTo(Address.SystemUser));
    }

    private sealed class NativeRollup0Decoder : TxDecoder<Transaction>
    {
        public NativeRollup0Decoder() => RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.Eezl2Address));
    }

    [TestCaseSource(nameof(Rejections))]
    public void Rejection_NamesTheBrokenRule(Func<SyncSettlementFixture, Action> act, string rule) =>
        Assert.That(Assert.Throws<EezSettlementException>(act(new SyncSettlementFixture()).Invoke)!.Message, Does.Contain(rule));

    [TestCaseSource(nameof(Failures))]
    public void Rejection_HasTheFailureKind(Func<SyncSettlementFixture, Action> act, EezSettlementFailure failure) =>
        Assert.That(Assert.Throws<EezSettlementException>(act(new SyncSettlementFixture()).Invoke)!.Failure, Is.EqualTo(failure));

    [Test]
    public void AuthorizeAll_BoundSyncBlock_AuthorizesBothEffectsAndDerivesTheirDaEntries([Values(1, 2)] int outboundCalls)
    {
        SyncSettlementFixture fixture = new(outboundCalls);
        (BoundEffect[] effects, SettlingBlock observed) = Bound(fixture);
        AuthorizedInbound[] inbound = InboundDelivery.AuthorizeAll(effects, observed.InboundCandidates, RollupId);
        AuthorizedOutbound[] outbound = OutboundCall.AuthorizeAll(effects, observed.OutboundEvents, observed.SystemTransactions, RollupId);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(inbound, Has.Length.EqualTo(1));
        Assert.That((inbound[0].TransactionIndex, inbound[0].Observation.CallHash), Is.EqualTo((2, fixture.Observation.CallHash)));
        Assert.That(outbound, Has.Length.EqualTo(1));
        Assert.That((outbound[0].LoadTransactionIndex, outbound[0].TransactionIndex), Is.EqualTo((0, 1)));
        Assert.That(EezCalldata.EncodeEntry(outbound[0].BaseDaEntry), Is.EqualTo(EezCalldata.EncodeEntry(fixture.OutboundBaseDaEntry)),
            "the L1 entry publishes no result, so the DA entry starts without one");
        Assert.That(outbound[0].CallHashes, Is.EqualTo(fixture.EventCallHashes), "each call is bound to its event, in call order");
        Assert.That(outbound[0].RollingHashWith(fixture.OutboundResults), Is.EqualTo(outbound[0].ClaimedRollingHash),
            "DA's results close the rolling hash the L1 entry claims");
        Assert.DoesNotThrow(() => DaVerification.Verify(fixture.Payload(), fixture.Window, outbound, inbound, ChainId, RollupId, Target, fixture.SettlingReceipts(), EezConstants.Eezl2Address),
            "the authorized effects are exactly what the DA check consumes");
    }

    [TestCase(1, 0b1, 0)]
    [TestCase(3, 0b101, 1)]
    public void StaticOutboundReads_BindDaAndRebuildTheExecutionTable(int calls, int staticMask, int mutableCalls)
    {
        SyncSettlementFixture fixture = new(calls, staticMask);
        (BoundEffect[] effects, SettlingBlock observed) = Bound(fixture);
        AuthorizedInbound[] inbound = InboundDelivery.AuthorizeAll(effects, observed.InboundCandidates, RollupId);
        AuthorizedOutbound[] outbound = OutboundCall.AuthorizeAll(effects, observed.OutboundEvents, observed.SystemTransactions, RollupId);
        byte[] payload = fixture.Payload();
        ExecutionTable table = EezCalldata.DecodeLoadExecutionTable(fixture.Settling.Transactions[0].Data.Span);
        DerivedBlock[] derived = BatchDerivation.Derive(DaPayloadCodec.Decode(payload), new ProducingSlice(0, 2), ChainId, RollupId, L1Parent, EezConstants.Eezl2Address);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(observed.OutboundEvents, Has.Length.EqualTo(mutableCalls));
        Assert.That(table.Entries, Has.Length.EqualTo(mutableCalls));
        Assert.That(table.StaticEntries.Select(static entry => entry.ExpectedEntryIndex),
            Is.EqualTo(mutableCalls == 0 ? new UInt256[] { 0 } : new UInt256[] { 0, 1 }));
        Assert.That(derived[1].Transactions[0], Is.EqualTo(fixture.SyncTransactions[0]));
        Assert.DoesNotThrow(() => DaVerification.Verify(payload, fixture.Window, outbound, inbound, ChainId, RollupId, Target, fixture.SettlingReceipts(), EezConstants.Eezl2Address));

        DaAction[][] tampered = fixture.Actions;
        tampered[0][0] = tampered[0][0] with { ReturnData = [0xff] };
        Assert.That(Assert.Throws<EezSettlementException>(VerifyPayload(fixture, fixture.Payload(actions: tampered)).Invoke)!.Message,
            Does.Contain("does not record"));
    }

    [TestCase(0, TestName = "AuthorizeAll_UnclaimedDelivery_Throws")]
    [TestCase(1, TestName = "AuthorizeAll_InboundEntryWithoutDelivery_Throws")]
    [TestCase(2, TestName = "AuthorizeAll_DeliveryAtAnOutboundTransaction_Throws")]
    [TestCase(3, TestName = "AuthorizeAll_OutboundAfterInbound_Throws")]
    public void AuthorizeAll_EffectsThatDoNotLineUp_Throw(int shape)
    {
        SyncSettlementFixture fixture = new();
        (BoundEffect[] effects, SettlingBlock observed) = Bound(fixture);
        InboundCandidate[] candidates = shape switch
        {
            1 => [],
            2 => [new InboundCandidate(1, fixture.Observation, null, false)],
            _ => observed.InboundCandidates,
        };
        Assert.Throws<EezSettlementException>(() => _ = shape switch
        {
            0 => InboundDelivery.AuthorizeAll(effects[..1], candidates, RollupId).Length,
            3 => OutboundCall.AuthorizeAll([effects[1] with { TransactionIndex = 0 }, effects[0]], observed.OutboundEvents, observed.SystemTransactions, RollupId).Length,
            _ => InboundDelivery.AuthorizeAll(effects, candidates, RollupId).Length,
        });
    }

    [Test]
    public void AuthorizeAll_InvalidDelivery_Throws()
    {
        (BoundEffect[] effects, _) = Bound(new SyncSettlementFixture());
        EezSettlementException e = Assert.Throws<EezSettlementException>(() =>
            InboundDelivery.AuthorizeAll(effects, [new InboundCandidate(2, null, "malformed", false)], RollupId))!;
        Assert.That((e.Message.Contains("malformed"), e.PoisonedEntryIndex), Is.EqualTo((true, (int?)null)), "only a reverted delivery can be evicted");
    }

    [Test]
    public void AuthorizeAll_RevertedDelivery_PoisonsItsEntry()
    {
        SyncSettlementFixture fixture = new();
        (BoundEffect[] effects, _) = Bound(fixture);
        SettlingBlock observed = SettlingBlock.Inspect(fixture.Settling, fixture.SettlingReceipts(deliveryStatus: StatusCode.Failure), RollupId, EezConstants.Eezl2Address);
        EezSettlementException e = Assert.Throws<EezSettlementException>(() => InboundDelivery.AuthorizeAll(effects, observed.InboundCandidates, RollupId))!;
        Assert.That((e.Failure, e.PoisonedEntryIndex, e.PoisonedTransactionIndex), Is.EqualTo((EezSettlementFailure.Rejected, (int?)2, (int?)null)));
    }

    [TestCaseSource(nameof(BadEvents))]
    public void AuthorizeAll_EventsThatDoNotMatchTheOutboundEntry_Throw(OutboundEvent[] events, bool[] system, string rule, int? poisoned)
    {
        (BoundEffect[] effects, _) = Bound(new SyncSettlementFixture());
        EezSettlementException e = Assert.Throws<EezSettlementException>(() => OutboundCall.AuthorizeAll(effects, events, system, RollupId))!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(e.Message, Does.Contain(rule));
        Assert.That(e.PoisonedTransactionIndex, Is.EqualTo(poisoned), "only a missing, malformed or gas-carrying event lets the composer evict the call");
    }

    [TestCaseSource(nameof(SiblingRejections))]
    public void Rejection_OfSiblingCalls_NamesTheBrokenRule(Func<SyncSettlementFixture, Action> act, string rule, int? poisoned)
    {
        EezSettlementException e = Assert.Throws<EezSettlementException>(act(new SyncSettlementFixture(outboundCalls: 2)).Invoke)!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(e.Message, Does.Contain(rule));
        Assert.That(e.PoisonedTransactionIndex, Is.EqualTo(poisoned), "only a missing event lets the composer evict the transaction");
    }

    [Test]
    public void Verify_DaResultTheRollingHashDoesNotRecord_Throws()
    {
        SyncSettlementFixture fixture = new();
        byte[] payload = fixture.Payload(actions: [[DaAction.FromEntry(fixture.OutboundDaEntry with { ReturnData = [0xcd] }, RollupId)], [fixture.InboundAction]]);
        Assert.That(Assert.Throws<EezSettlementException>(VerifyPayload(fixture, payload).Invoke)!.Message,
            Does.Contain("does not record"), "only the result the L1 entry's rolling hash records may be published for the call");
    }

    private static Action VerifyPayload(SyncSettlementFixture f, byte[] payload) =>
        () => DaVerification.Verify(payload, f.Window, f.Outbound, f.Inbound, ChainId, RollupId, Target, f.SettlingReceipts(), EezConstants.Eezl2Address);

    private static Action VerifySettling(SyncSettlementFixture f, Block settling, byte[]? payload = null) =>
        () => DaVerification.Verify(payload ?? f.Payload(), [f.PrecedingBlock, settling], f.Outbound, f.Inbound, ChainId, RollupId, Target,
            [.. f.SettlingReceipts(), new TxReceipt()], EezConstants.Eezl2Address);

    private static Block SettlingWith(params Transaction[] transactions) =>
        Build.A.Block.WithNumber(2).WithGasLimit(GasLimit).WithBeneficiary(Beneficiary).WithExtraData([9]).WithTransactions(transactions).TestObject;

    private static Action InspectAlone(Transaction transaction) =>
        () => SettlingBlock.Inspect(Build.A.Block.WithTransactions(transaction).TestObject, [new TxReceipt { StatusCode = StatusCode.Success }], RollupId, EezConstants.Eezl2Address);

    private static Action InspectMisdirected()
    {
        Block block = Build.A.Block.WithTransactions(SystemTransactions.Native(ChainId)).TestObject;
        block.Transactions[0].To = L1Target;
        return () => SettlingBlock.Inspect(block, [new TxReceipt { StatusCode = StatusCode.Success }], RollupId, EezConstants.Eezl2Address);
    }

    private static Transaction WithoutSender()
    {
        Transaction transaction = SystemTransactions.Native(ChainId);
        transaction.SenderAddress = null;
        return transaction;
    }

    private static Action BuildUndeliverable(ulong destination, int calls)
    {
        ExecutionEntry entry = new SyncSettlementFixture().InboundAction.ToEntry(RollupId);
        entry = entry with { DestinationRollupId = destination, Calls = entry.Calls[..calls] };
        return () => SyncBlock.BuildNativeTransactions([], [entry], RollupId, 0, EezConstants.Eezl2Address, Source);
    }

    private static Action AuthorizeOutbound(SyncSettlementFixture f, Func<BoundEffect[], BoundEffect[]> tamper)
    {
        (BoundEffect[] effects, SettlingBlock observed) = Bound(f);
        return () => OutboundCall.AuthorizeAll(tamper(effects), observed.OutboundEvents, observed.SystemTransactions, RollupId);
    }

    private static TestCaseData Case(string name, Func<SyncSettlementFixture, Action> act, object expected) => new(act, expected) { TestName = name };

    private static TestCaseData[] Rejections() =>
    [
        Case("InboundForAnotherRollup", static _ => BuildUndeliverable(RollupId + 1, 1), "deliver exactly one call"),
        Case("InboundWithoutACall", static _ => BuildUndeliverable(RollupId, 0), "deliver exactly one call"),
        Case("Inspect_SystemTransactionToAnotherTarget_Throws", static _ => InspectMisdirected(), "without being a system transaction to EEZL2"),
        Case("Inspect_SystemSenderOnAnOrdinaryTransaction_Throws", static _ => InspectAlone(Build.A.Transaction.WithTo(EezConstants.Eezl2Address)
            .WithSenderAddress(Address.SystemUser).TestObject), "without being a system transaction to EEZL2"),
        Case("Verify_SyncBlockWithATransactionItsEffectsDoNotRebuild_Throws", static f =>
        {
            Transaction extra = Build.A.Transaction.WithNonce(1).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            return VerifySettling(f, SettlingWith([.. f.Settling.Transactions, extra]), f.Payload(settlingPublished: [f.UserTransaction, Encode(extra)]));
        }, "but its effects rebuild 3"),
        Case("AuthorizeAll_InboundClaimWithOtherResult_Throws", static f =>
        {
            (BoundEffect[] effects, SettlingBlock observed) = Bound(f);
            BoundEffect[] tampered = [effects[0], effects[1] with { Entry = effects[1].Entry with { ReturnData = [0xcd] } }];
            return () => InboundDelivery.AuthorizeAll(tampered, observed.InboundCandidates, RollupId);
        }, "different result"),
        Case("AuthorizeAll_OutboundClaimForAnotherCall_Throws", static f => AuthorizeOutbound(f,
            e => [e[0] with { Entry = e[0].Entry with { Calls = [f.OutboundCall with { Data = [9] }] } }, e[1]]), "different call"),
        Case("AuthorizeAll_OutboundEffectAtTheFirstTransaction_HasNoLoad", static f =>
        {
            (BoundEffect[] effects, _) = Bound(f);
            return () => OutboundCall.AuthorizeAll([effects[0] with { TransactionIndex = 0 }], [new OutboundEvent(0, 0, true, EventCallHash, 0)], [false], RollupId);
        }, "no system load"),
        Case("MissingAction", static f => VerifyPayload(f, f.Payload(actions: [f.Actions[0]])), "carries 1 action brackets"),
        Case("ActionsSwapped", static f => VerifyPayload(f, f.Payload(actions: [f.Actions[1], f.Actions[0]])), "does not record"),
        Case("ActionClaimsOtherResult", static f => VerifyPayload(f, f.Payload(actions: [f.Actions[0], [f.InboundAction with { ReturnData = [0xcd] }]])), "does not rebuild"),
        Case("UserTransactionOmitted", static f => VerifyPayload(f, f.Payload(settlingPublished: [])), "publishes 0 transactions"),
        Case("SystemTransactionsPublished", static f => VerifyPayload(f, f.Payload(settlingPublished: f.SyncTransactions)), "publishes 3 transactions"),
        Case("OtherUserTransaction", static f => VerifyPayload(f, f.Payload(settlingPublished: [f.PrecedingTransaction])), "does not publish transaction 1"),
        Case("OtherExtraData", static f => VerifyPayload(f, f.Payload(settlingExtraData: [8])), "other extra data"),
        Case("OtherRollup", static f => VerifyPayload(f, DaPayloadCodec.Encode(RollupId + 1, [new DaBlock(Beneficiary, [], [])], [])), "carries rollup 2"),
        Case("MissingBlock", static f => VerifyPayload(f, DaPayloadCodec.Encode(RollupId, [new DaBlock(Beneficiary, [9], [f.UserTransaction])], f.Actions)),
            "covers 1 blocks"),
        Case("OtherBeneficiary", static f => VerifyPayload(f, DaPayloadCodec.Encode(RollupId,
            [new DaBlock(Address.Zero, [], [f.PrecedingTransaction]), new DaBlock(Beneficiary, [9], [f.UserTransaction])], f.Actions)), "another beneficiary"),
    ];

    private static TestCaseData[] Failures() =>
    [
        Case("Inspect_ReceiptCountDiffers_IsTheCallersFault", static f => () => SettlingBlock.Inspect(f.Settling, [], RollupId, EezConstants.Eezl2Address),
            EezSettlementFailure.InternalInvariant),
        Case("Verify_EffectsTheSettlingBlockCannotHold_IsTheCallersFault", static f => VerifySettling(f, SettlingWith()), EezSettlementFailure.InternalInvariant),
        Case("Verify_AuthorizedEffectsThatCannotBeRebuilt_IsTheCallersFault", static f =>
        {
            AuthorizedOutbound valid = f.Outbound[0];
            ExecutionEntry failed = valid.BaseDaEntry with { Success = false };
            AuthorizedOutbound[] outbound =
                [valid with { BaseDaEntry = failed, ClaimedRollingHash = RollingHash.CallEnd(RollingHash.CallBegin(valid.PendingRollingHash, EventCallHash), false, f.OutboundDaEntry.ReturnData) }];
            byte[] payload = f.Payload(actions: [[DaAction.FromEntry(failed with { ReturnData = f.OutboundDaEntry.ReturnData }, RollupId)], [f.InboundAction]]);
            return () => DaVerification.Verify(payload, f.Window, outbound, f.Inbound, ChainId, RollupId, Target, f.SettlingReceipts(), EezConstants.Eezl2Address);
        }, EezSettlementFailure.InternalInvariant),
        Case("Verify_DaForAnotherRollup_IsInvalidDaPayload", static f => VerifyPayload(f, DaPayloadCodec.Encode(RollupId + 1, [new DaBlock(Beneficiary, [], [])], [])),
            EezSettlementFailure.InvalidDaPayload),
    ];

    private static TestCaseData[] EnsureNoEffectsCases() =>
    [
        new((Func<SyncSettlementFixture, (Block, TxReceipt[])>)(static f => (f.Settling, [])), true) { TestName = "EnsureNoEffects_BlockWithASystemTransaction_Throws" },
        new((Func<SyncSettlementFixture, (Block, TxReceipt[])>)(static _ =>
            (Build.A.Block.WithTransactions(WithoutSender()).TestObject, [])), true)
            { TestName = "EnsureNoEffects_SystemTypeWithoutTheSystemSender_Throws" },
        new((Func<SyncSettlementFixture, (Block, TxReceipt[])>)(static _ =>
            (Build.A.Block.WithTransactions(Build.A.Transaction.WithSenderAddress(Address.SystemUser).TestObject).TestObject, [])), true)
            { TestName = "EnsureNoEffects_SystemSenderOnAnOrdinaryTransaction_Throws" },
        new((Func<SyncSettlementFixture, (Block, TxReceipt[])>)(static f => (f.PrecedingBlock, [new TxReceipt { Logs = [EventLog(EventCallHash)] }])), true)
            { TestName = "EnsureNoEffects_BlockWithAnOutboundEvent_Throws" },
        new((Func<SyncSettlementFixture, (Block, TxReceipt[])>)(static f => (f.PrecedingBlock, [new TxReceipt { Logs = [] }])), false)
            { TestName = "EnsureNoEffects_OrdinaryBlock_Passes" },
    ];

    private static TestCaseData[] SiblingRejections()
    {
        return
        [
            Sibling("AuthorizeAll_MissingSecondEvent_PoisonsTheTransaction", static f => AuthorizeWithEvents(f, static e => e[..1]), "no event at transaction 1 for call 1", 1),
            Sibling("AuthorizeAll_ExtraEvent_IsUnclaimed", static f => AuthorizeWithEvents(f, static e => [.. e, e[^1] with { LogIndex = 2 }]), "claimed by no outbound entry"),
            Sibling("AuthorizeAll_EventsOutOfCallOrder_Throws", static f => AuthorizeWithEvents(f, static e => [e[1] with { LogIndex = 0 }, e[0] with { LogIndex = 1 }]),
                "different call"),
            Sibling("Verify_BracketMissingACall_Throws", static f => VerifyPayload(f, f.Payload(actions: [f.Actions[0][..1], f.Actions[1]])),
                "carries 1 calls, but its entry executes 2"),
            Sibling("Verify_SiblingResultsSwapped_Throws", static f => VerifyPayload(f, f.Payload(actions:
                [[f.Actions[0][0] with { ReturnData = f.OutboundResults[1] }, f.Actions[0][1] with { ReturnData = f.OutboundResults[0] }], f.Actions[1]])), "does not record"),
            Sibling("Verify_SiblingsSplitIntoTwoBrackets_Throws", static f => VerifyPayload(f, f.Payload(actions: [[f.Actions[0][0]], [f.Actions[0][1]], f.Actions[1]])),
                "carries 3 action brackets"),
            Sibling("Verify_InboundBracketWithTwoCalls_Throws", static f => VerifyPayload(f, f.Payload(actions: [f.Actions[0], [f.InboundAction, f.InboundAction]])),
                "a delivery is one call"),
            Sibling("Derive_InboundBracketWithTwoCalls_Throws", static f => () => BatchDerivation.Derive(
                DaPayloadCodec.Decode(f.Payload(actions: [f.Actions[0], [f.InboundAction, f.InboundAction]])), new ProducingSlice(0, 2), ChainId, RollupId, L1Parent, EezConstants.Eezl2Address),
                "a delivery is one call"),
        ];

        static TestCaseData Sibling(string name, Func<SyncSettlementFixture, Action> act, string rule, int? poisoned = null) => new(act, rule, poisoned) { TestName = name };
    }

    private static Action AuthorizeWithEvents(SyncSettlementFixture fixture, Func<OutboundEvent[], OutboundEvent[]> events)
    {
        (BoundEffect[] effects, SettlingBlock observed) = Bound(fixture);
        return () => OutboundCall.AuthorizeAll(effects, events(observed.OutboundEvents), observed.SystemTransactions, RollupId);
    }

    private static (BoundEffect[] Effects, SettlingBlock Observed) Bound(SyncSettlementFixture fixture)
    {
        SettlingBlock observed = SettlingBlock.Inspect(fixture.Settling, fixture.SettlingReceipts(), RollupId, EezConstants.Eezl2Address);
        (ExecutionEntry outbound, RollupUpdate outboundUpdate, ExecutionEntry inbound, RollupUpdate inboundUpdate) =
            fixture.ClaimedEntries(fixture.Settling.ParentHash!.ValueHash256, Word(3), Word(4));
        return ([new BoundEffect(1, 1, EntryShape.Outbound, outbound, outboundUpdate), new BoundEffect(2, 2, EntryShape.Inbound, inbound, inboundUpdate)], observed);
    }

    private static TestCaseData Mutation(string name, Func<ExecutionEntry, ExecutionEntry> mutate, bool asOutbound) => new(mutate, asOutbound) { TestName = name };

    private static TestCaseData[] UnloweredEntries() =>
    [
        Mutation("OutboundMultiCall", static e => e with { Calls = [e.Calls[0], e.Calls[0]] }, true),
        Mutation("OutboundWithoutCall", static e => e with { Calls = [] }, true),
        Mutation("OutboundFailed", static e => e with { Success = false }, true),
        Mutation("OutboundStatic", static e => e with { Calls = [e.Calls[0] with { IsStatic = true }] }, true),
        Mutation("InboundWithGas", static e => e with { Calls = [e.Calls[0] with { Gas = 1 }] }, false),
        Mutation("InboundRevertingNext", static e => e with { Calls = [e.Calls[0] with { RevertNextNCalls = 1 }] }, false),
        Mutation("InboundExpectingCalls", static e => e with { ExpectedCalls = [new ExpectedCall(default, [], default, true, [])] }, false),
    ];

    private static TestCaseData[] EventLogs()
    {
        byte[] dirtyPadding = EventData(0);
        dirtyPadding[^1] = 1;
        byte[] offCanonicalOffset = EventData(0);
        offCanonicalOffset[63] = 0xa0;
        byte[] dirtySource = EventData(0);
        dirtySource[0] = 1;
        byte[] dirtyCallGas = EventData(0);
        dirtyCallGas[3 * 32] = 1;
        byte[] dirtyProxy = new byte[32];
        dirtyProxy[0] = 1;
        LogEntry proxyWithHighBits = new(EezConstants.Eezl2Address, EventData(0), [OutboundEvent.Signature, Keccak.Zero, new Hash256(dirtyProxy)]);
        return
        [
            new(EventLog(Keccak.OfAnEmptyString.ValueHash256)) { ExpectedResult = true, TestName = "Canonical" },
            new(EventLog(default, topicCount: 2)) { ExpectedResult = false, TestName = "MissingProxyTopic" },
            new(EventLog(default, data: [.. EventData(0), 0])) { ExpectedResult = false, TestName = "TrailingData" },
            new(EventLog(default, data: dirtyPadding)) { ExpectedResult = false, TestName = "DirtyPadding" },
            new(EventLog(default, data: offCanonicalOffset)) { ExpectedResult = false, TestName = "NonCanonicalOffset" },
            new(proxyWithHighBits) { ExpectedResult = false, TestName = "ProxyWithHighBits" },
            new(EventLog(default, data: dirtySource)) { ExpectedResult = false, TestName = "DirtySourceAddress" },
            new(EventLog(default, data: dirtyCallGas)) { ExpectedResult = false, TestName = "DirtyCallGas" },
            new(new LogEntry(EezConstants.Eezl2Address, EventData(0), [.. EventLog(default).Topics, Keccak.Zero])) { ExpectedResult = false, TestName = "ExtraTopic" },
        ];
    }

    private static TestCaseData[] BadEvents()
    {
        bool[] system = [true, false, true];
        OutboundEvent valid = new(1, 0, true, EventCallHash, 0);
        return
        [
            new(Array.Empty<OutboundEvent>(), system, "no event at transaction 1", 1) { TestName = "NoEvent" },
            new(new[] { valid, valid with { LogIndex = 1 } }, system, "claimed by no outbound entry", null) { TestName = "TwoEventsInOneTransaction" },
            new(new[] { valid with { TransactionIndex = 0 }, valid }, system, "no event at transaction 1", 1) { TestName = "EventBeforeTheEffect" },
            new(new[] { valid, valid with { TransactionIndex = 2 } }, system, "claimed by no outbound entry", null) { TestName = "EventAtTheDelivery" },
            new(new[] { valid with { TransactionIndex = 2 } }, system, "no event at transaction 1", 1) { TestName = "OnlyEventIsAtTheDelivery" },
            new(new[] { valid with { IsCanonical = false } }, system, "malformed", 1) { TestName = "MalformedEvent" },
            new(new[] { valid with { CallHash = Keccak.Zero.ValueHash256 } }, system, "different call", null) { TestName = "OtherCall" },
            new(new[] { valid with { CallGas = 1 } }, system, "call with gas", 1) { TestName = "EventWithGas" },
            new(new[] { valid }, new[] { false, false, true }, "no system load", null) { TestName = "NoLoadBeforeTheUser" },
        ];
    }

    private static bool SameCandidate(InboundCandidate x, InboundCandidate y) =>
        x.TransactionIndex == y.TransactionIndex && x.Error == y.Error && (x.Observation is null) == (y.Observation is null)
        && (x.Observation is null || x.Observation.CallHash == y.Observation!.CallHash);
}
