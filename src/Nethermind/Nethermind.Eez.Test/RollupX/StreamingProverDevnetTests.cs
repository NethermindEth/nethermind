// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Net.Client;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Int256;
using Nethermind.JsonRpc.Client;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Block = Nethermind.Core.Block;
using BlockWitness = Nethermind.Eez.Prove.BlockWitness;

namespace Nethermind.Eez.Test.RollupX;

/// <summary>
/// Proves the latest Sync interval of a running rollupX Kurtosis devnet with its reference signer. Set
/// <c>EEZ_DEVNET</c> to <c>l1Rpc,l2Rpc,l2Front,signer,proofSystem,attester,vkey</c>.
/// </summary>
[Explicit("needs a running rollupX devnet")]
[NonParallelizable]
public class StreamingProverDevnetTests
{
    private const ulong RollupId = 1;
    private const ulong SyncInterval = 6;
    private const ulong L1SlotSeconds = 12;

    [Test]
    public async Task Prove_LatestSyncInterval_ReferenceSignerSignsOurBatch()
    {
        string[] config = (Environment.GetEnvironmentVariable("EEZ_DEVNET") ?? throw new IgnoreException("EEZ_DEVNET is not set")).Split(',');
        EthereumJsonSerializer serializer = new();
        using BasicJsonRpcClient l1 = new(new Uri(config[0]), serializer, LimboLogs.Instance);
        using BasicJsonRpcClient l2 = new(new Uri(config[1]), serializer, LimboLogs.Instance);
        using BasicJsonRpcClient front = new(new Uri(config[2]), serializer, LimboLogs.Instance);
        using GrpcChannel channel = GrpcChannel.ForAddress(config[3], new GrpcChannelOptions { MaxSendMessageSize = 1 << 30 });
        Address proofSystem = new(config[4]), attester = new(config[5]);
        ValueHash256 vkey = new(config[6]);
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
        CancellationToken token = timeout.Token;
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder(NativeSystemTxFormat.ContractV7));
        await KzgPolynomialCommitments.InitializeAsync();
        try
        {
            ulong head = Convert.ToUInt64(await l2.Post<string>("eth_blockNumber"), 16);
            ulong terminal = head / SyncInterval * SyncInterval, anchor = terminal - SyncInterval;
            (Block Block, byte[] Rlp) anchorBlock = await RawBlock(l2, anchor);
            List<(Block Block, byte[] Rlp)> span = [];
            for (ulong n = anchor + 1; n <= terminal; n++) span.Add(await RawBlock(l2, n));

            UInt256 stored = new(Bytes.FromHexString((await l2.Post<string>("eth_getStorageAt", EezConstants.L1HistoryAddress, "0x1", anchorBlock.Block.Hash!))!), true);
            BlockHeader l1Parent = Rlp.Decode<BlockHeader>((await l1.Post<byte[]>("debug_getRawHeader", await l1.Post<string>("eth_blockNumber")))!)!;
            (ulong From, ulong To)[] ranges = StreamingEvidence.L1Ranges((ulong)stored, span.Select(static b => b.Block).ToArray(), (ulong)l1Parent.Number);

            Finalize finalize = new()
            {
                FromBlock = anchor + 1,
                ToBlock = terminal,
                TerminalHash = ByteString.CopyFrom(span[^1].Block.Hash!.Bytes),
            };
            List<BlockWitness> blocks = [];
            for (int i = 0; i < span.Count; i++)
            {
                FrontWitness witness = await FrontWitness.Read(front, span[i].Block.Hash!, token) ?? throw new InvalidOperationException("no witness");
                List<ReadOnlyMemory<byte>> headers = [];
                for (ulong n = ranges[i].From; n <= ranges[i].To; n++) headers.Add((await l1.Post<byte[]>("debug_getRawHeader", n.ToHexString(true)))!);
                blocks.Add(StreamingEvidence.Block(span[i].Block, span[i].Rlp, witness, headers));
            }

            byte[][] blobs = BlobStream.Pack(RollupXAnchorBatch.Stream(RollupId, span.Select(static b => b.Block).ToArray()));
            PostBatch batch = RollupXAnchorBatch.Build(RollupId, anchorBlock.Block.Hash!.ValueHash256, span[^1].Block.Hash!.ValueHash256, blobs.Length, [proofSystem]);
            L1PostingTarget target = new(l1Parent.Timestamp + L1SlotSeconds, l1Parent.Hash!);
            finalize.Settlement = new SettlementInput
            {
                AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch)),
                PostingContext = new L1PostingContext
                {
                    ChainId = Convert.ToUInt64(await l1.Post<string>("eth_chainId"), 16),
                    TargetTimestamp = target.Timestamp,
                    ParentNumber = (ulong)l1Parent.Number,
                    ParentHash = ByteString.CopyFrom(l1Parent.Hash!.Bytes),
                },
            };
            finalize.Settlement.Blobs.AddRange(blobs.Select(static blob => ByteString.CopyFrom(blob)));
            Begin begin = new()
            {
                RollupId = RollupId,
                AnchorNumber = anchor,
                AnchorHash = ByteString.CopyFrom(anchorBlock.Block.Hash!.Bytes),
                AnchorStateRoot = ByteString.CopyFrom(anchorBlock.Block.StateRoot!.Bytes),
            };

            StreamingProver prover = new(new Prover.ProverClient(channel));
            CapabilitiesResponse capabilities = await prover.Capabilities(token);
            Proof proof = await prover.Prove(new StreamingProveRequest(begin, blocks, finalize), capabilities.ValidationIdentity, token);

            ValueHash256 expected = RollupXPostBatchProfile.PublicInputsHash(batch, RollupId, vkey, blobs.Select(VersionedHash).ToArray(), target);
            byte[] signature = proof.Proof_.ToByteArray();
            Address? signer = new EthereumEcdsa(0).RecoverAddress(new Signature(signature.AsSpan(0, 64), signature[64] - 27), in expected);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(new ValueHash256(proof.PublicInputsHash.Span), Is.EqualTo(expected), "the signer derives our public inputs");
                Assert.That(signer, Is.EqualTo(attester), "the registered attester signed our batch");
            }
        }
        finally
        {
            TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
        }
    }

    private static async Task<(Block, byte[])> RawBlock(IJsonRpcClient rpc, ulong number)
    {
        byte[] rlp = (await rpc.Post<byte[]>("debug_getRawBlock", number.ToHexString(true)))!;
        return (Rlp.Decode<Block>(rlp)!, rlp);
    }

    private static Hash256 VersionedHash(byte[] blob)
    {
        byte[] commitment = new byte[48], hash = new byte[Hash256.Size];
        KzgPolynomialCommitments.ComputeCommitment(blob, commitment);
        return KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitment, hash) ? new Hash256(hash) : throw new InvalidOperationException();
    }
}
