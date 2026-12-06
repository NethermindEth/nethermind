// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Block = Nethermind.Core.Block;
using PostBatch = Nethermind.Eez.Execution.Settlement.PostBatch;

namespace Nethermind.Eez.Test;

public partial class EezStatelessExecutorTests
{
    [TestCase(0, 2, 0, TestName = "BuildNative_WholeCapture_PreservesBothGroups")]
    [TestCase(1, 1, 2, TestName = "BuildNative_ConsumedOutbound_PreservesInboundOrdinal")]
    [NonParallelizable]
    public void BuildNative_CapturedGroups_ReconstructsOriginalFields(int skip, int take, int first)
    {
        NativeGroupCase input = LoadNativeGroups();
        byte[][] encoded = input.Groups.BuildNative(new ProducingSlice(skip, take), input.Source, input.Rules);
        Assert.That(encoded.Length, Is.EqualTo(input.Execution.Block.Transactions.Length - first));
        using (new NativeDecoderScope(input.Rules))
            for (int index = 0; index < encoded.Length; index++)
            {
                Transaction actual = TxDecoder.Instance.Decode(encoded[index], RlpBehaviors.SkipTypedWrapping)!;
                Transaction expected = input.Execution.Block.Transactions[first + index];
                if (actual.Type == EezConstants.NativeSystemTxType) actual.GasLimit = expected.GasLimit;
                Assert.That(TxDecoder.Instance.Encode(actual, RlpBehaviors.SkipTypedWrapping),
                    Is.EqualTo(TxDecoder.Instance.Encode(expected, RlpBehaviors.SkipTypedWrapping)),
                    "only position-dependent gas is left for the derived execution scope");
            }
    }

    [TestCase(0, 2, 0, TestName = "VerifyNativeSuffix_WholeCapture_PreservesBothOriginalGroups")]
    [TestCase(1, 1, 2, TestName = "VerifyNativeSuffix_ConsumedOutbound_PreservesInboundOrdinal")]
    [TestCase(2, 0, 3, TestName = "VerifyNativeSuffix_ConsumedWholeCapture_AcceptsEmptySuffix")]
    [NonParallelizable]
    public void VerifyNativeSuffix_CapturedGroups_MatchesUnchangedExecution(int skip, int take, int firstTransaction)
    {
        NativeGroupCase input = LoadNativeGroups();
        Transaction[] transactions = input.Execution.Block.Transactions;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(transactions, Has.Length.EqualTo(3), "precondition: the capture has one load/user pair and one inbound delivery");
            Assert.That(transactions[0].GetEezSourceHash()!.ValueHash256,
                Is.EqualTo(new ValueHash256("0xa1e7a278f7d4b4d49dcdc96383a2f4bba769000ad7d9783bc81710bcf2a1cfce")), "unchanged upstream outbound source oracle");
            Assert.That(transactions[2].GetEezSourceHash()!.ValueHash256,
                Is.EqualTo(new ValueHash256("0x94ac0e3d51c11a40b72ace0634fc59cee9ed70237c9c0fab780c3f2d7d7e10dd")), "unchanged upstream inbound source oracle");
        }
        Assert.DoesNotThrow(() => VerifySuffix(input, firstTransaction, skip, take));
    }

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_MutatedCapturedTransaction_Rejects(
        [Values("source", "gas", "value", "data", "chain", "target", "nonce", "sender", "fee", "signature", "user")] string field)
    {
        NativeGroupCase input = LoadNativeGroups();
        Transaction native = input.Execution.Block.Transactions[0];
        switch (field)
        {
            case "source": native.ExtensionData = TestItem.KeccakA; break;
            case "gas": native.GasLimit--; break;
            case "value": native.Value = native.Value + UInt256.One; break;
            case "data": native.Data = new byte[] { 0 }; break;
            case "chain": native.ChainId = native.ChainId!.Value + 1; break;
            case "target": native.To = TestItem.AddressA; break;
            case "nonce": native.Nonce = 1; break;
            case "sender": native.SenderAddress = TestItem.AddressA; break;
            case "fee": native.GasPrice = UInt256.One; break;
            case "signature": native.Signature = new Signature(1, 2, 27); break;
            default: input.Execution.Block.Transactions[1].Value += UInt256.One; break;
        }
        AssertSuffixRejected(input, 0, 0, 2, "supplied transaction fields cannot replace independently reconstructed contents");
    }

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_RebasedConsumedGroup_Rejects()
    {
        NativeGroupCase input = LoadNativeGroups();
        input.Execution.Block.Transactions[2].ExtensionData = new Hash256(input.Source.Entry(0).Bytes);
        AssertSuffixRejected(input, 2, 1, 1, "an applied suffix retains ordinal one from the complete original stream");
    }

    [TestCase(-1, 1, 0, TestName = "VerifyNativeSuffix_NegativeSkip_Rejects")]
    [TestCase(0, -1, 0, TestName = "VerifyNativeSuffix_NegativeTake_Rejects")]
    [TestCase(3, 0, 3, TestName = "VerifyNativeSuffix_SkipPastLastGroup_Rejects")]
    [TestCase(1, 2, 2, TestName = "VerifyNativeSuffix_TakePastLastGroup_Rejects")]
    [TestCase(1, 1, 1, TestName = "VerifyNativeSuffix_StartInsideLoadUserPair_Rejects")]
    [TestCase(0, 1, 0, TestName = "VerifyNativeSuffix_UnconsumedTrailingDelivery_Rejects")]
    [TestCase(0, 2, 3, TestName = "VerifyNativeSuffix_MissingGroup_Rejects")]
    [TestCase(2, 0, 4, TestName = "VerifyNativeSuffix_TransactionOffsetPastBlock_Rejects")]
    [TestCase(0, 2, -1, TestName = "VerifyNativeSuffix_NegativeTransactionOffset_Rejects")]
    [NonParallelizable]
    public void VerifyNativeSuffix_InvalidSelection_Rejects(int skip, int take, int firstTransaction) =>
        AssertSuffixRejected(LoadNativeGroups(), firstTransaction, skip, take,
            "reconstruction must cover complete groups and the exact selected transaction suffix");

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_InconsistentGasEvidence_Rejects([Values("decrease", "limit", "terminal")] string field)
    {
        NativeGroupCase input = LoadNativeGroups();
        TxReceipt[] receipts = input.Execution.Receipts;
        switch (field)
        {
            case "decrease": receipts[1].GasUsedTotal = receipts[0].GasUsedTotal - 1; break;
            case "limit":
                receipts[^1].GasUsedTotal = input.Execution.Block.GasLimit + 1;
                input.Execution.Block.Header.GasUsed = receipts[^1].GasUsedTotal;
                break;
            default: receipts[^1].GasUsedTotal--; break;
        }
        AssertSuffixRejected(input, 0, 0, 2, "position gas must come from complete monotonic execution evidence");
    }

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_WrongReceiptCount_Rejects([Values] bool extra)
    {
        NativeGroupCase input = LoadNativeGroups();
        TxReceipt[] receipts = extra ? [.. input.Execution.Receipts, new TxReceipt()] : input.Execution.Receipts[..^1];
        AssertSuffixRejected(input with { Execution = input.Execution with { Receipts = receipts } }, 0, 0, 2,
            "the checked gas facts must cover every actual transaction");
    }

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_GasBelowCap_RequiresTheExactExecutedPosition([Values] bool exact)
    {
        NativeGroupCase input = LoadNativeGroups();
        // This arithmetic-only case changes checked gas inputs; it does not claim a new executed block or sealed hash.
        ulong priorGas = input.Execution.Block.GasLimit - EezChainRules.RollupXSystemTxGasCap + 1;
        input.Execution.Receipts[1].GasUsedTotal = priorGas;
        input.Execution.Receipts[2].GasUsedTotal = priorGas + 1;
        input.Execution.Block.Header.GasUsed = priorGas + 1;
        input.Execution.Block.Transactions[2].GasLimit = EezChainRules.RollupXSystemTxGasCap - (exact ? 1UL : 0UL);
        if (exact) Assert.DoesNotThrow(() => VerifySuffix(input, 2, 1, 1));
        else AssertSuffixRejected(input, 2, 1, 1, "the global cap cannot replace a smaller remaining block budget");
    }

    [Test]
    [NonParallelizable]
    public void VerifyNativeSuffix_OtherChainOrProfile_Rejects([Values] bool otherChain)
    {
        NativeGroupCase input = LoadNativeGroups();
        if (otherChain)
        {
            NativeLiveSource source = new(input.Source.ChainId + 1, TestItem.KeccakA.ValueHash256);
            input.Execution.Block.Transactions[0].ExtensionData = new Hash256(source.Entry(0).Bytes);
            input.Execution.Block.Transactions[2].ExtensionData = new Hash256(source.Entry(1).Bytes);
            input = input with { Source = source };
        }
        else input = input with { Rules = EezChainRules.Rollup0 };
        AssertSuffixRejected(input, 0, 0, 2, "reconstruction is available only for the native RollupX chain");
    }

    [Test]
    [NonParallelizable]
    public void VerifyNative_CapturedSettlement_RequiresTheSourceReconstructionGate([Values("unchanged", "source", "gas", "chain")] string mutation)
    {
        List<ClientFrame> frames = ReadNativeFrames(NativeCapture);
        NativeGenesisSnapshot genesis = ReadNativeGenesis(NativeCapture);
        NativeL1Rules l1 = NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf(NativeCapture, "l1-genesis.json")));
        JsonElement fields = StatelessFixtures.ReadJson(NativeCapture, "identity.json");
        EezSettlementContext context = new(frames[0].Begin.RollupId, genesis.Specs.ChainId,
            new Address(fields.GetProperty("proof_system").GetString()!), new ValueHash256(fields.GetProperty("vkey").GetString()!), 1);
        NativeL1HeaderChain history = new();
        List<EezStatelessBlockResult> window = [];
        using (new NativeDecoderScope(genesis.Rules))
        {
            EezStatelessExecutor executor = new(genesis, history, LimboLogs.Instance);
            foreach (BlockWitness input in NativeBlocks(frames))
            {
                AppendL1(history, input, l1.Headers);
                int[] positions = input.Number == frames[^1].Finalize.ToBlock
                    ? RollupXCheckpointPlan.Create(Rlp.Decode<Block>(input.Rlp.ToByteArray())!).Positions.ToArray() : [];
                window.Add(ExecuteNative(executor, input, positions));
            }
            SettlementInput settlement = frames[^1].Finalize.Settlement;
            NativeStream stream = DecodeNativeStream(settlement, context.RollupId);
            PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(settlement.AbiCalldata.Span);
            NativeNetworkProfile.Inputs network = l1.Profile(genesis);
            NativeEvidenceAnchor anchor = new(settlement.PostingContext.ParentNumber, new ValueHash256(settlement.PostingContext.ParentHash.Span), settlement.PostingContext.TargetTimestamp);
            NativeOfflineContext offline = new(in network, new Address(fields.GetProperty("registry_address").GetString()!),
                new Address(fields.GetProperty("rollup_manager_address").GetString()!), context.RollupId, in anchor, history.Endpoint);
            Assert.That(() => RollupXSettlementVerifier.VerifyNative(batch, stream, window, context, genesis.Rules, offline, default), Throws.Nothing,
                "precondition: the unchanged full capture passes every native semantic gate");
            Transaction native = window[^1].Block.Transactions[RollupXCheckpointPlan.Create(window[^1].Block).OrdinaryTransactions];
            switch (mutation)
            {
                case "source": native.ExtensionData = TestItem.KeccakA; break;
                case "gas": native.GasLimit--; break;
                case "chain": native.ChainId = native.ChainId!.Value + 1; break;
            }
            if (mutation != "unchanged")
                Assert.That(() => RollupXSettlementVerifier.VerifyNative(batch, stream, window, context, genesis.Rules, offline, default),
                    Throws.TypeOf<EezSettlementException>(), "the caller must enforce source identity, chain and position gas before settlement can pass");
        }
    }

    private static void VerifySuffix(NativeGroupCase input, int firstTransaction, int skip, int take) =>
        input.Groups.VerifyNativeSuffix(input.Execution, firstTransaction, new ProducingSlice(skip, take), input.Source, input.Rules);

    private static void AssertSuffixRejected(NativeGroupCase input, int firstTransaction, int skip, int take, string because) =>
        Assert.That(() => VerifySuffix(input, firstTransaction, skip, take), Throws.TypeOf<EezSettlementException>(), because);

    private static NativeStream DecodeNativeStream(SettlementInput settlement, ulong rollupId) =>
        NativeStream.Decode(BlobStream.Unpack(settlement.Blobs.Select(static blob => blob.ToByteArray()).ToArray()), rollupId);

    private static NativeGroupCase LoadNativeGroups()
    {
        List<ClientFrame> frames = ReadNativeFrames(NativeCapture);
        NativeGenesisSnapshot genesis = ReadNativeGenesis(NativeCapture);
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain evidence = new();
        BlockWitness terminal = null!;
        foreach (BlockWitness input in NativeBlocks(frames))
        {
            terminal = input;
            AppendL1(evidence, input, headerRules);
        }
        SettlementInput settlement = frames[^1].Finalize.Settlement;
        EezSettlementContext context = new(frames[0].Begin.RollupId, genesis.Specs.ChainId, Address.Zero, default, 1);
        NativeTransactions groups = NativeTransactions.Parse(DecodeNativeStream(settlement, context.RollupId).Messages, context);
        NativeLiveSource source = new(context.ChainId, new ValueHash256(settlement.PostingContext.ParentHash.Span));
        using (new NativeDecoderScope(genesis.Rules))
        {
            EezStatelessBlockResult execution = ExecuteNative(new EezStatelessExecutor(genesis, evidence, LimboLogs.Instance), terminal, []);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(execution.Hash.ValueHash256, Is.EqualTo(new ValueHash256(terminal.Hash.Span)), "precondition: replay matches the original sealed terminal block");
                Assert.That(Rlp.Encode(execution.Block), Is.EqualTo(terminal.Rlp.ToByteArray()), "precondition: original consensus bytes remain unchanged");
            }
            return new NativeGroupCase(groups, source, genesis.Rules, execution);
        }
    }

    private sealed record NativeGroupCase(NativeTransactions Groups, NativeLiveSource Source, EezChainRules Rules, EezStatelessBlockResult Execution);
}
