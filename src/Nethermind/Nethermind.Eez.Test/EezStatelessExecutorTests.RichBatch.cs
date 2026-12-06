// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Block = Nethermind.Core.Block;
using PostBatch = Nethermind.Eez.Execution.Settlement.PostBatch;

namespace Nethermind.Eez.Test;

public partial class EezStatelessExecutorTests
{
    [Test]
    [NonParallelizable]
    public void RichBatch_CapturedGroups_RebuildsTheCapturedBatch()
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
            PostBatch captured = EezCalldata.DecodePostAndVerifyBatch(settlement.AbiCalldata.Span);
            OperationsVersion version = OperationsPayload.Decode(stream.Operations, genesis.Rules.TransactionDecoder).Version;

            PostBatch built = RollupXRichBatch.Build(context.RollupId, window[0].Block.ParentHash!.ValueHash256, stream.Messages, window[^1],
                captured.BlobIndices.Length, captured.ProofSystems, version, captured.BlockNumber);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(captured.Entries.Length, Is.GreaterThan(1), "precondition: the capture settles cross-chain groups");
                Assert.That(built.Entries.Select(EezCalldata.EntryHash), Is.EqualTo(captured.Entries.Select(EezCalldata.EntryHash)),
                    "every root update and L1 entry, as the upstream sequencer posted them");
                Assert.That(built.StaticEntries.Select(EezCalldata.StaticEntryHash), Is.EqualTo(captured.StaticEntries.Select(EezCalldata.StaticEntryHash)));
                Assert.That((built.ImmediateEntryCount, built.ImmediateStaticEntryCount), Is.EqualTo((captured.ImmediateEntryCount, captured.ImmediateStaticEntryCount)));
                Assert.That(built.ExpectedRoots, Is.EqualTo(captured.ExpectedRoots));
            }

            NativeNetworkProfile.Inputs network = l1.Profile(genesis);
            NativeEvidenceAnchor anchor = new(settlement.PostingContext.ParentNumber, new ValueHash256(settlement.PostingContext.ParentHash.Span), settlement.PostingContext.TargetTimestamp);
            NativeOfflineContext offline = new(in network, new Address(fields.GetProperty("registry_address").GetString()!),
                new Address(fields.GetProperty("rollup_manager_address").GetString()!), context.RollupId, in anchor, history.Endpoint);
            Assert.That(() => RollupXSettlementVerifier.VerifyNative(built, stream, window, context, genesis.Rules, offline, default), Throws.Nothing,
                "the sequencer's own batch passes the attesters' native verification");
        }
    }

    [TestCase(false, false, TestName = "RichSettlement_CapturedTerminal_SettlesWithItsStream")]
    [TestCase(true, false, TestName = "RichSettlement_TerminalThatExecutesToAnotherHash_IsRefused")]
    [TestCase(false, true, TestName = "RichSettlement_StreamWithoutOneOfTheBlocksGroups_IsRefused")]
    [NonParallelizable]
    public void RichSettlement_SelfVerify(bool tamperHash, bool dropGroup)
    {
        List<ClientFrame> frames = ReadNativeFrames(NativeCapture);
        NativeGenesisSnapshot genesis = ReadNativeGenesis(NativeCapture);
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain history = new();
        List<BlockWitness> inputs = [.. NativeBlocks(frames)];
        foreach (BlockWitness input in inputs) AppendL1(history, input, headerRules);
        ulong rollupId = frames[0].Begin.RollupId;
        SettlementInput settlement = frames[^1].Finalize.Settlement;
        NativeStream captured = DecodeNativeStream(settlement, rollupId);
        int second = Array.FindIndex(captured.Messages, 1, static message => message is StreamMessage.Initiate);
        byte[] stream = NativeStream.Encode(rollupId, captured.Operations.Span, dropGroup ? captured.Messages[..second] : captured.Messages);
        BlockWitness last = inputs[^1];
        FrontWitness witness = new([.. last.Witness.State.Select(static b => b.ToByteArray())], [.. last.Witness.Codes.Select(static b => b.ToByteArray())],
            [.. last.Witness.Keys.Select(static b => b.ToByteArray())], [.. last.Witness.Headers.Select(static b => b.ToByteArray())]);
        using (new NativeDecoderScope(genesis.Rules))
        {
            BlockHeader first = Rlp.Decode<Block>(inputs[0].Rlp.ToByteArray())!.Header;
            BlockHeader anchor = new(first.ParentHash!, first.UnclesHash!, first.Beneficiary!, first.Difficulty, first.Number - 1, first.GasLimit, first.Timestamp, [])
            {
                Hash = first.ParentHash,
            };
            Block terminal = Rlp.Decode<Block>(last.Rlp.ToByteArray())!;
            if (tamperHash) terminal.Header.Hash = Keccak.Compute("another terminal");
            RollupXRichSettlement rich = new(genesis.Specs, genesis.Rules, genesis.History, rollupId, LimboLogs.Instance);
            Action build = () => rich.Build(anchor, terminal, witness, history, new Hash256(settlement.PostingContext.ParentHash.Span), stream,
                settlement.Blobs.Count, [Address.Zero], default);

            if (tamperHash || dropGroup)
                Assert.That(() => build(), Throws.TypeOf<EezSequencerException>(),
                    "a batch whose terminal block does not execute to its hash, or does not settle with its stream, never reaches an attester");
            else
                Assert.That(() => build(), Throws.Nothing);
        }
    }

    [Test]
    [NonParallelizable]
    public void RichBatch_StreamThatDiffersFromTheBlock_IsRefused()
    {
        List<ClientFrame> frames = ReadNativeFrames(NativeCapture);
        NativeGenesisSnapshot genesis = ReadNativeGenesis(NativeCapture);
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain history = new();
        List<EezStatelessBlockResult> window = [];
        using (new NativeDecoderScope(genesis.Rules))
        {
            EezStatelessExecutor executor = new(genesis, history, LimboLogs.Instance);
            foreach (BlockWitness input in NativeBlocks(frames))
            {
                AppendL1(history, input, headerRules);
                int[] positions = input.Number == frames[^1].Finalize.ToBlock
                    ? RollupXCheckpointPlan.Create(Rlp.Decode<Block>(input.Rlp.ToByteArray())!).Positions.ToArray() : [];
                window.Add(ExecuteNative(executor, input, positions));
            }
            ulong rollupId = frames[0].Begin.RollupId;
            StreamMessage[] messages = DecodeNativeStream(frames[^1].Finalize.Settlement, rollupId).Messages;
            int second = Array.FindIndex(messages, 1, static message => message is StreamMessage.Initiate);

            Assert.That(() => RollupXRichBatch.Build(rollupId, window[0].Block.ParentHash!.ValueHash256, messages[..second], window[^1], 1, [Address.Zero]),
                Throws.TypeOf<EezSettlementException>(), "a block with more groups than the stream cannot settle with it");
        }
    }
}
