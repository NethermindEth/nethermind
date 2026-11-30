// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Net.Client;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Proving;
using Nethermind.Eez.Sequencer;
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
/// Composes RollupX windows from a running rollupX Kurtosis devnet and has its provers sign them. Set <c>EEZ_DEVNET</c>
/// to a JSON <see cref="Config"/>.
/// </summary>
[Explicit("needs a running rollupX devnet")]
[NonParallelizable]
public class RollupXDevnetTests
{
    private const ulong RollupId = 1;
    private const ulong SyncInterval = 6;
    private const ulong L1SlotSeconds = 12;

    [Test]
    public async Task Attest_LatestSyncInterval_EveryProverSignsOurBatch()
    {
        await using Devnet devnet = await Devnet.Open();
        ulong terminal = await devnet.LatestSync();
        (ProveRequest request, _) = await devnet.Window(terminal - SyncInterval, terminal);

        Attestation[] attestations = await devnet.Attest(request);

        Assert.That(attestations.Select(static a => a.ProofSystem), Is.EqualTo(devnet.ProofSystems), "every prover signs the public inputs we derive");
    }

    [Test]
    public async Task Settle_FromTheSettledBlock_LandsWithEveryProof()
    {
        await using Devnet devnet = await Devnet.Open();
        ulong anchor = await devnet.Settled(), terminal = await devnet.LatestSync();
        Assume.That(terminal, Is.GreaterThan(anchor), "a Sync block past the settled one");
        (ProveRequest request, BundleTarget target) = await devnet.Window(anchor, terminal);
        PostBatch batch = AttestationQuorum.Attested(request.Batch, RollupId, await devnet.Attest(request));

        PostBatchPoster poster = devnet.Poster(batch);
        SignedPostBatch signed = await poster.Sign(EezCalldata.EncodePostAndVerifyBatch(batch), request.RollupX!.Blobs, devnet.Token);
        TimeSpan lead = DateTimeOffset.FromUnixTimeSeconds((long)target.Timestamp) - TimeSpan.FromMilliseconds(7_500) - DateTimeOffset.UtcNow;
        if (lead > TimeSpan.Zero) await Task.Delay(lead, devnet.Token);
        ulong block = await poster.Submit([signed.Raw], target, devnet.Token);
        PostResult result = await poster.Observe(signed.Hash, block, target, new ValueHash256(request.RollupX.Blocks[^1].Hash.Span), devnet.Token);

        Assert.That(result, Is.EqualTo(new PostResult(PostOutcome.Settled, target.Block)), $"batch {signed.Hash} settles block {terminal}");
    }

    private sealed record Config(Uri L1Rpc, Uri L2Rpc, Uri L2Front, Uri Builder, Address Registry, string PosterKey, ProverConfig[] Provers);

    /// <param name="ComposerPfx">With <paramref name="ServerPem"/>, connects over mutual TLS and pins the server certificate.</param>
    private sealed record ProverConfig(Uri Url, Address ProofSystem, Address Signer, Hash256 VerificationKey, string? ComposerPfx = null, string? ServerPem = null);

    private sealed class Devnet : IAsyncDisposable
    {
        private readonly Config _config;
        private readonly EthereumJsonSerializer _serializer = new();
        private readonly BasicJsonRpcClient _l1, _l2, _front, _builder;
        private readonly GrpcChannel[] _channels;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromMinutes(3));

        private Devnet(Config config)
        {
            _config = config;
            _l1 = new(config.L1Rpc, _serializer, LimboLogs.Instance);
            _l2 = new(config.L2Rpc, _serializer, LimboLogs.Instance);
            _front = new(config.L2Front, _serializer, LimboLogs.Instance);
            _builder = new(config.Builder, _serializer, LimboLogs.Instance);
            _channels = [.. config.Provers.Select(Channel)];
            ProofSystems = [.. config.Provers.Select(static p => p.ProofSystem).Order()];
        }

        public CancellationToken Token => _timeout.Token;

        public Address[] ProofSystems { get; }

        public static async Task<Devnet> Open()
        {
            string path = Environment.GetEnvironmentVariable("EEZ_DEVNET") ?? throw new IgnoreException("EEZ_DEVNET is not set");
            Config config = new EthereumJsonSerializer().Deserialize<Config>(await File.ReadAllTextAsync(path)) ?? throw new InvalidDataException(path);
            TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder(NativeSystemTxFormat.ContractV7));
            await KzgPolynomialCommitments.InitializeAsync();
            return new Devnet(config);
        }

        public async Task<ulong> LatestSync() => Number(await _l2.Post<string>("eth_blockNumber")) / SyncInterval * SyncInterval;

        /// <summary>The L2 block whose hash the registry stores as the rollup's root.</summary>
        public async Task<ulong> Settled()
        {
            string call = "0x" + Keccak.Compute("rollups(uint64)").Bytes[..4].ToHexString() + RollupId.ToString("x64");
            byte[] state = Bytes.FromHexString((await _l1.Post<string>("eth_call", new { to = _config.Registry, data = call }, "latest"))!);
            return (ulong)Rlp.Decode<BlockHeader>((await _l2.Post<byte[]>("debug_getRawHeader", new Hash256(state.AsSpan(32, 32))))!)!.Number;
        }

        /// <summary>The window settling <paramref name="terminal"/> on <paramref name="anchor"/>, posted in the L1 block after the next head.</summary>
        public async Task<(ProveRequest, BundleTarget)> Window(ulong anchor, ulong terminal)
        {
            Block anchorBlock = (await RawBlock(anchor)).Block;
            List<(Block Block, byte[] Rlp, FrontWitness Witness)> span = [];
            for (ulong n = anchor + 1; n <= terminal; n++)
            {
                (Block block, byte[] rlp) = await RawBlock(n);
                span.Add((block, rlp, await FrontWitness.Read(_front, block.Hash!, Token) ?? throw new InvalidOperationException($"no witness of {n}")));
            }

            UInt256 endpoint = new(Bytes.FromHexString((await _l2.Post<string>("eth_getStorageAt", EezConstants.L1HistoryAddress, "0x1", anchorBlock.Hash!))!), true);
            Block[] blocks = [.. span.Select(static b => b.Block)];
            BlockHeader parent = await NextL1Head();
            (ulong From, ulong To)[] ranges = StreamingEvidence.L1Ranges((ulong)endpoint, blocks, (ulong)parent.Number);
            List<BlockWitness> witnesses = [];
            for (int i = 0; i < span.Count; i++)
            {
                List<ReadOnlyMemory<byte>> headers = [];
                for (ulong n = ranges[i].From; n <= ranges[i].To; n++) headers.Add((await _l1.Post<byte[]>("debug_getRawHeader", n.ToHexString(true)))!);
                witnesses.Add(StreamingEvidence.Block(span[i].Block, span[i].Rlp, span[i].Witness, headers));
            }

            byte[][] blobs = BlobStream.Pack(RollupXAnchorBatch.Stream(RollupId, blocks));
            PostBatch batch = RollupXAnchorBatch.Build(RollupId, anchorBlock.Hash!.ValueHash256, blocks[^1].Hash!.ValueHash256, blobs.Length, ProofSystems);
            ulong timestamp = parent.Timestamp + L1SlotSeconds;
            L1PostingContext posting = new()
            {
                ChainId = Number(await _l1.Post<string>("eth_chainId")),
                TargetTimestamp = timestamp,
                ParentNumber = (ulong)parent.Number,
                ParentHash = ByteString.CopyFrom(parent.Hash!.Bytes),
            };
            Begin begin = new()
            {
                RollupId = RollupId,
                AnchorNumber = anchor,
                AnchorHash = ByteString.CopyFrom(anchorBlock.Hash.Bytes),
                AnchorStateRoot = ByteString.CopyFrom(anchorBlock.StateRoot!.Bytes),
            };
            RollupXEvidence evidence = new(begin, witnesses, blobs, [.. blobs.Select(VersionedHash)], posting);
            return (new ProveRequest(RollupId, anchor + 1, terminal, batch, [], evidence), new BundleTarget((ulong)parent.Number + 1, timestamp));
        }

        /// <returns>A proof of every prover, each checked against the public inputs derived here.</returns>
        public async Task<Attestation[]> Attest(ProveRequest request)
        {
            IAttester[] attesters = [.. _config.Provers.Select((p, i) => new StreamingAttester(new StreamingProver(new Prover.ProverClient(_channels[i])), p.ProofSystem, p.Signer))];
            AttestationQuorum quorum = new(attesters, new ProveRetry(new RollupTiming(12_000, 2_000, 8_000, 1_000), Timestamper.Default), TimeSpan.Zero, LimboLogs.Instance);
            ValueHash256[] keys = [.. quorum.Attesters.Select(a => _config.Provers.Single(p => p.ProofSystem == a.ProofSystem).VerificationKey.ValueHash256)];
            return await quorum.Attest(request, new QuorumRegistration(keys.Length, keys), BundleTarget.NextBlock, Token);
        }

        public PostBatchPoster Poster(PostBatch batch)
        {
            PrivateKey key = new(_config.PosterKey);
            ulong chainId = Number(_l1.Post<string>("eth_chainId").GetAwaiter().GetResult());
            PostingSettings settings = new(chainId, _config.Registry, RollupId, key.Address, 1_000_000_000, PostBatchGas.Needed(batch, batch.ProofSystems.Length), true);
            return new(new L1PostingApi(_l1, _builder, _serializer), new EezL1Api(_l1), new Signer(chainId, key, LimboLogs.Instance), settings, LimboLogs.Instance);
        }

        private async Task<BlockHeader> NextL1Head()
        {
            string head = (await _l1.Post<string>("eth_blockNumber"))!;
            string next;
            while ((next = (await _l1.Post<string>("eth_blockNumber"))!) == head) await Task.Delay(200, Token);
            return Rlp.Decode<BlockHeader>((await _l1.Post<byte[]>("debug_getRawHeader", next))!)!;
        }

        private async Task<(Block Block, byte[] Rlp)> RawBlock(ulong number)
        {
            byte[] rlp = (await _l2.Post<byte[]>("debug_getRawBlock", number.ToHexString(true)))!;
            return (Rlp.Decode<Block>(rlp)!, rlp);
        }

        private static GrpcChannel Channel(ProverConfig prover)
        {
            GrpcChannelOptions options = new() { MaxSendMessageSize = 1 << 30 };
            if (prover is { ComposerPfx: { } pfx, ServerPem: { } pem })
            {
                string server = X509CertificateLoader.LoadCertificateFromFile(pem).GetCertHashString(HashAlgorithmName.SHA256);
                options.HttpHandler = new SocketsHttpHandler
                {
                    SslOptions =
                    {
                        ClientCertificates = [X509CertificateLoader.LoadPkcs12FromFile(pfx, null)],
                        RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate?.GetCertHashString(HashAlgorithmName.SHA256) == server,
                    },
                };
            }

            return GrpcChannel.ForAddress(prover.Url, options);
        }

        private static ulong Number(string? hex) => Convert.ToUInt64(hex, 16);

        private static Hash256 VersionedHash(byte[] blob)
        {
            byte[] commitment = new byte[48], hash = new byte[Hash256.Size];
            KzgPolynomialCommitments.ComputeCommitment(blob, commitment);
            return KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitment, hash) ? new Hash256(hash) : throw new InvalidOperationException();
        }

        public ValueTask DisposeAsync()
        {
            TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
            foreach (GrpcChannel channel in _channels) channel.Dispose();
            foreach (BasicJsonRpcClient client in (BasicJsonRpcClient[])[_l1, _l2, _front, _builder]) client.Dispose();
            _timeout.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
