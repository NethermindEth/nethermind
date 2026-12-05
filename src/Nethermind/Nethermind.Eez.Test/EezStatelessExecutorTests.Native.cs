// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Google.Protobuf;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Attester;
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

namespace Nethermind.Eez.Test;

public partial class EezStatelessExecutorTests
{
    private const string NativeCapture = UpstreamVectors.RollupXSigner + "native-offline-bidirectional";

    [Test]
    [NonParallelizable]
    public void Execute_NativeUpstreamCapture_ReproducesEverySealedBlockWithoutChangingInputs()
    {
        List<ClientFrame> frames = ReadNativeFrames(NativeCapture);
        Begin begin = frames[0].Begin;
        NativeGenesisSnapshot profile = ReadNativeGenesis(NativeCapture);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(begin.AnchorNumber, Is.Zero, "precondition: the cold capture starts at genesis");
            Assert.That(profile.GenesisHash, Is.EqualTo(new ValueHash256(begin.AnchorHash.Span)), "the allocation-derived genesis equals the independently captured anchor");
        }
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain evidence = new();
        using (new NativeDecoderScope(profile.Rules))
        {
            EezStatelessExecutor executor = new(profile, evidence, LimboLogs.Instance);
            ByteString parentHash = begin.AnchorHash;
            ByteString preState = begin.AnchorStateRoot;
            int count = 0, imports = 0, ordinary = 0;
            foreach (BlockWitness input in NativeBlocks(frames))
            {
                AppendL1(evidence, input, headerRules);
                EezStatelessBlockResult result = ExecuteNative(executor, input, []);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Block.Number, Is.EqualTo(input.Number), "recorded block number");
                    Assert.That(result.Hash.ValueHash256, Is.EqualTo(new ValueHash256(input.Hash.Span)), $"block {input.Number}: independently sealed hash");
                    Assert.That(result.Parent.Hash!.ValueHash256, Is.EqualTo(new ValueHash256(parentHash.Span)), $"block {input.Number}: exact predecessor");
                    Assert.That(result.PreStateRoot.ValueHash256, Is.EqualTo(new ValueHash256(preState.Span)), $"block {input.Number}: authenticated pre-state");
                    Assert.That(Rlp.Encode(result.Block), Is.EqualTo(input.Rlp.ToByteArray()), $"block {input.Number}: unchanged consensus bytes");
                }
                foreach (Transaction tx in result.Block.Transactions)
                {
                    if (tx.To == EezConstants.L1HistoryAddress && tx.IsEezSystemTransaction()) imports++;
                    else if (!tx.IsEezSystemTransaction()) ordinary++;
                }
                parentHash = input.Hash;
                preState = ByteString.CopyFrom(result.PostStateRoot.Bytes);
                count++;
            }
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(count, Is.EqualTo(30), "all captured blocks must execute");
            Assert.That(frames[^1].Finalize.TerminalHash, Is.EqualTo(parentHash));
            Assert.That(imports, Is.GreaterThan(0), "recorded native history imports execute with metered gas");
            Assert.That(ordinary, Is.GreaterThan(0), "the capture also executes signed user transactions");
        }
    }

    [Test]
    [NonParallelizable]
    public void Execute_NativeCaptureWithoutL1Evidence_RejectsWithoutFallback()
    {
        BlockWitness input = ReadNativeFrames(NativeCapture)[1].Block.Data;
        Assert.That(input.Witness.L1HeadersRlp.Count, Is.GreaterThan(0), "precondition: the original first block supplies its parent history endpoint");
        NativeGenesisSnapshot profile = ReadNativeGenesis(NativeCapture);
        using (new NativeDecoderScope(profile.Rules))
        {
            EezStatelessExecutor executor = new(profile, new NativeL1HeaderChain(), LimboLogs.Instance);
            Assert.Throws<EezSettlementException>(() => ExecuteNative(executor, input, []));
        }
    }

    [Test]
    [NonParallelizable]
    public void Execute_NativeCheckpoints_RejectsUnpairedLoadAndAcceptsCompleteUserPrefix()
    {
        NativeGenesisSnapshot profile = ReadNativeGenesis(NativeCapture);
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain evidence = new();
        using (new NativeDecoderScope(profile.Rules))
        {
            EezStatelessExecutor executor = new(profile, evidence, LimboLogs.Instance);
            foreach (BlockWitness input in NativeBlocks(ReadNativeFrames(NativeCapture)))
            {
                AppendL1(evidence, input, headerRules);
                Block decoded = Rlp.Decode<Block>(input.Rlp.ToByteArray())!;
                for (int index = 0; index < decoded.Transactions.Length; index++)
                {
                    Transaction tx = decoded.Transactions[index];
                    if (tx.Type != EezConstants.NativeSystemTxType || tx.Data.Length < 4 ||
                        BinaryPrimitives.ReadUInt32BigEndian(tx.Data.Span) != EezCalldata.LoadExecutionTableSelector) continue;
                    int loadIndex = index;
                    Assert.That(() => ExecuteNative(executor, input, [loadIndex]), Throws.TypeOf<EezSettlementException>(),
                        "a prefix after a load but before its user cannot be a candidate block");
                    Assert.That(index + 1, Is.LessThan(decoded.Transactions.Length));
                    int last = decoded.Transactions.Length - 1;
                    EezStatelessBlockResult result = ExecuteNative(executor, input, index + 1 == last ? [last] : [index + 1, last]);
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(result.Checkpoints[0].TransactionIndex, Is.EqualTo(index + 1));
                        Assert.That(result.Checkpoints[^1].StateRoot, Is.EqualTo(result.PostStateRoot));
                        Assert.That(result.Checkpoints[^1].BlockHash.ValueHash256, Is.EqualTo(new ValueHash256(input.Hash.Span)),
                            "the complete final prefix equals the independently sealed upstream block");
                    }
                    return;
                }
            }
        }
        Assert.Fail("The unchanged upstream capture must contain an outbound load/user group.");
    }

    [Test]
    [NonParallelizable]
    public void Execute_NativeEmptyPrefix_RequiresInheritedRandomness([Values] bool changedOrigin)
    {
        NativeGenesisSnapshot profile = ReadNativeGenesis(NativeCapture);
        NativeL1HeaderRules headerRules = ReadNativeHeaderRules(NativeCapture);
        NativeL1HeaderChain evidence = new();
        ValueHash256 previousMix = profile.Rules.Schedule!.L1Reference.PrevRandao.ValueHash256;
        using (new NativeDecoderScope(profile.Rules))
        {
            EezStatelessExecutor executor = new(profile, evidence, LimboLogs.Instance);
            foreach (BlockWitness input in NativeBlocks(ReadNativeFrames(NativeCapture)))
            {
                AppendL1(evidence, input, headerRules);
                Block block = Rlp.Decode<Block>(input.Rlp.ToByteArray())!;
                bool changed = block.Header.MixHash!.ValueHash256 != previousMix;
                previousMix = block.Header.MixHash.ValueHash256;
                if (changed != changedOrigin) continue;
                if (changed)
                {
                    Assert.That((byte)block.Transactions[0].Type, Is.EqualTo(NativeHistoryEnvelope.Type));
                    Assert.That(() => ExecuteNative(executor, input, [EezTransactionCheckpoint.PreExecution]),
                        Throws.TypeOf<EezSettlementException>().With.Message.Contains("empty prefix PREVRANDAO"));
                }
                else
                {
                    EezStatelessBlockResult result = ExecuteNative(executor, input, [EezTransactionCheckpoint.PreExecution]);
                    Assert.That((result.Checkpoints[0].TransactionIndex, result.Hash.ValueHash256),
                        Is.EqualTo((EezTransactionCheckpoint.PreExecution, new ValueHash256(input.Hash.Span))));
                }
                return;
            }
        }
        Assert.Fail("The unchanged upstream capture must cover both inherited and newly selected randomness.");
    }

    private static List<ClientFrame> ReadNativeFrames(string capture)
    {
        byte[] bytes = File.ReadAllBytes(StatelessFixtures.PathOf(capture, "request.v2.protobuf"));
        Assert.That(ValueKeccak.Compute(bytes), Is.EqualTo(new ValueHash256("0xb2e42e07bef03c231f66973cd43afad57f3c5720d6ce7eb9e391a0e391dd3278")),
            "the upstream captured request remains byte-for-byte unchanged");
        return ReadDelimitedFrames(bytes);
    }

    private static List<ClientFrame> ReadDelimitedFrames(byte[] bytes)
    {
        using MemoryStream stream = new(bytes, writable: false);
        List<ClientFrame> frames = [];
        while (stream.Position < stream.Length) frames.Add(ClientFrame.Parser.ParseDelimitedFrom(stream));
        return frames;
    }

    private static IEnumerable<BlockWitness> NativeBlocks(List<ClientFrame> frames) =>
        frames.Where(static frame => frame.KindCase == ClientFrame.KindOneofCase.Block).Select(static frame => frame.Block.Data);

    private static NativeGenesisSnapshot ReadNativeGenesis(string capture) =>
        NativeGenesisSnapshot.Load(File.ReadAllBytes(StatelessFixtures.PathOf(capture, "l2-genesis.json")));

    private static void AppendL1(NativeL1HeaderChain chain, BlockWitness input, in NativeL1HeaderRules rules) =>
        chain.Append(input.Witness.L1HeadersRlp.Select(static header => header.Memory).ToArray(), in rules);

    private static EezStatelessBlockResult ExecuteNative(EezStatelessExecutor executor, BlockWitness input, int[] checkpoints)
    {
        using Witness witness = StreamingBlockExecutor.ToL2Witness(input.Witness);
        return executor.Execute([new EezStatelessBlock(input.Rlp.ToByteArray(), witness)], checkpoints)[0];
    }

    private sealed class NativeDecoderScope : IDisposable
    {
        internal NativeDecoderScope(EezChainRules rules)
        {
            TxDecoder.Instance.RegisterDecoder(EezTxType.CreateDecoder(rules));
            if (rules.UsesNativeContract) TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
        }

        public void Dispose()
        {
            TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address));
            TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
        }
    }

    private static NativeL1HeaderRules ReadNativeHeaderRules(string capture)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(capture, "l1-genesis.json")));
        JsonElement config = document.RootElement.GetProperty("config");
        return new NativeL1HeaderRules(Fork("londonBlock"), Fork("shanghaiTime"), Fork("cancunTime"), Fork("pragueTime"), null);
        ulong? Fork(string name) => config.TryGetProperty(name, out JsonElement value) && value.ValueKind != JsonValueKind.Null
            ? value.GetUInt64() : null;
    }

    [Test]
    [NonParallelizable]
    public void Execute_UpstreamHistoryDonationFixture_ClosedCheckpointsMatchUntouchedSealedBlocks([Values("static", "lookup")] string kind)
    {
        const string capture = UpstreamVectors.RollupXSigner + "native-history-observations";
        string request = kind + "-correct.v2.protobuf";
        byte[] bytes = File.ReadAllBytes(StatelessFixtures.PathOf(capture, request));
        foreach (JsonElement expected in StatelessFixtures.ReadJson(capture, "identity.json").GetProperty("cases").EnumerateArray())
            if (expected.GetProperty("request").GetString() == request)
                Assert.That(ValueKeccak.Compute(bytes), Is.EqualTo(new ValueHash256(expected.GetProperty("request_hash").GetString()!)));
        List<ClientFrame> frames = ReadDelimitedFrames(bytes);
        NativeGenesisSnapshot genesis = ReadNativeGenesis(capture);
        NativeL1HeaderRules headers = ReadNativeHeaderRules(capture);
        NativeL1HeaderChain evidence = new();
        int blocks = 0;
        using (new NativeDecoderScope(genesis.Rules))
        {
            EezStatelessExecutor executor = new(genesis, evidence, LimboLogs.Instance);
            foreach (BlockWitness input in NativeBlocks(frames))
            {
                AppendL1(evidence, input, headers);
                Block decoded = Rlp.Decode<Block>(input.Rlp.ToByteArray())!;
                bool terminal = input.Number == frames[^1].Finalize.ToBlock;
                if (terminal)
                    Assert.That((decoded.Transactions.Length, decoded.Transactions[1].To, decoded.Transactions[1].ValueRef),
                        Is.EqualTo((2, Address.SystemUser, (UInt256)7)));
                EezStatelessBlockResult result = ExecuteNative(executor, input, terminal ? [0, 1] : []);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Hash.ValueHash256, Is.EqualTo(new ValueHash256(input.Hash.Span)));
                    Assert.That(Rlp.Encode(result.Block), Is.EqualTo(input.Rlp.ToByteArray()));
                    if (terminal)
                    {
                        Assert.That(result.Checkpoints[^1].StateRoot, Is.EqualTo(result.PostStateRoot));
                        Assert.That(result.Checkpoints[^1].BlockHash.ValueHash256, Is.EqualTo(new ValueHash256(input.Hash.Span)),
                            "the independently supplied closed block burns the donation without rewriting the captured request");
                    }
                }
                blocks++;
            }
        }
        Assert.That(blocks, Is.EqualTo(6), "the complete supplied execution fixture must replay");
    }
}
