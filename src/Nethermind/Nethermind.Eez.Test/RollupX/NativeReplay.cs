// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Facade.Eth;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez.Test.RollupX;

/// <summary>
/// A native RollupX devnet window captured by the live CI: the L1 blocks, the registry logs, the posting transactions
/// and slot blobs of four settled batches, and the hash of every L2 block they derive.
/// </summary>
internal sealed class NativeReplay : IDisposable
{
    public const string Fixture = "rollupx/native-replay";
    public const ulong RollupId = 1;
    public const ulong L1ChainId = 7331;
    public const ulong L2ChainId = 696990;
    public static readonly Address Registry = new("0xe7f1725e7734ce288f8367e1bb143e90bb3f0512");
    public static readonly Address ProofSystem = new("0x9fe46736679d2d9a65f0992f2272de9f3c7fa6e0");
    public static readonly Address Attester = new("0x70997970C51812dc3A010C7d01b50e0d17dc79C8");
    public static readonly ValueHash256 VerificationKey = new("0xe95cb8895dfec22448d9325b10e9f98f13914ec781654917bfdb7f36fa8057c3");

    private readonly JsonDocument _document = JsonDocument.Parse(File.ReadAllText(StatelessFixtures.PathOf(Fixture, "replay.json")));
    private readonly Dictionary<ulong, JsonElement> _l1Headers = [];

    public NativeReplay()
    {
        JsonElement root = _document.RootElement;
        foreach (JsonElement block in root.GetProperty("l1Blocks").EnumerateArray())
            _l1Headers[Quantity(block, "number")] = block;
        Logs = [.. root.GetProperty("logs").EnumerateArray().Select(static log => new EezL1Log
        {
            Address = new Address(log.GetProperty("address").GetString()!),
            Topics = [.. log.GetProperty("topics").EnumerateArray().Select(static t => new Hash256(t.GetString()!))],
            Data = Bytes.FromHexString(log.GetProperty("data").GetString()!),
            BlockNumber = Quantity(log, "blockNumber"),
            BlockHash = new Hash256(log.GetProperty("blockHash").GetString()!),
            TransactionHash = new Hash256(log.GetProperty("transactionHash").GetString()!),
            TransactionIndex = Quantity(log, "transactionIndex"),
            LogIndex = Quantity(log, "logIndex"),
        })];
        Batches = [.. root.GetProperty("batches").EnumerateArray().Select(ReadBatch)];
        L2Hashes = [.. root.GetProperty("l2Hashes").EnumerateArray().Select(static h => new Hash256(h.GetString()!))];
    }

    public EezL1Log[] Logs { get; }
    public Batch[] Batches { get; }
    public Hash256[] L2Hashes { get; }
    public ulong L1Head => _l1Headers.Keys.Max();

    public EezL1Block L1Block(ulong number)
    {
        JsonElement header = _l1Headers[number];
        return new EezL1Block
        {
            Number = number,
            Hash = new Hash256(header.GetProperty("hash").GetString()!),
            ParentHash = new Hash256(header.GetProperty("parentHash").GetString()!),
            Timestamp = Quantity(header, "timestamp"),
            MixHash = new Hash256(header.GetProperty("mixHash").GetString()!),
        };
    }

    public bool HasL1Block(ulong number) => _l1Headers.ContainsKey(number);

    public static NativeL1Rules L1Rules() => NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf(Fixture, "l1-genesis.json")));

    public static NativeGenesisSnapshot L2Genesis() => NativeGenesisSnapshot.Load(File.ReadAllBytes(StatelessFixtures.PathOf(Fixture, "l2-genesis.json")));

    public NativeL1Header L1Header(ulong number, NativeL1Rules rules) =>
        NativeL1Rpc.Decode(new EthereumJsonSerializer().Deserialize<BlockHeaderForRpc>(L1HeaderJson(number))!, number, rules.Headers);

    public string L1HeaderJson(ulong number) => _l1Headers.TryGetValue(number, out JsonElement header) ? header.GetRawText() : "null";

    public void Dispose() => _document.Dispose();

    private Batch ReadBatch(JsonElement batch)
    {
        EezL1Block block = L1Block(Quantity(batch, "l1Number"));
        JsonElement tx = batch.GetProperty("transactions").EnumerateArray().Single();
        EezL1Transaction transaction = new()
        {
            Hash = new Hash256(tx.GetProperty("hash").GetString()!),
            To = new Address(tx.GetProperty("to").GetString()!),
            Input = Bytes.FromHexString(tx.GetProperty("input").GetString()!),
            BlobVersionedHashes = [.. tx.GetProperty("blobVersionedHashes").EnumerateArray().Select(static h => new Hash256(h.GetString()!))],
        };
        byte[] blobs = File.ReadAllBytes(StatelessFixtures.PathOf(Fixture, batch.GetProperty("blobFile").GetString()!));
        byte[][] slot = [.. blobs.Chunk(BlobStream.BytesPerBlob)];
        return new Batch(block, transaction, Quantity(tx, "transactionIndex"), [.. Logs.Where(l => l.BlockNumber == block.Number)], slot);
    }

    private static ulong Quantity(JsonElement element, string property) =>
        element.GetProperty(property) is { ValueKind: JsonValueKind.Number } number
            ? number.GetUInt64()
            : ulong.Parse(element.GetProperty(property).GetString().AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>A settled batch: its L1 block, posting transaction and index, the registry logs of the block and the slot's blobs.</summary>
    internal sealed record Batch(EezL1Block Block, EezL1Transaction Transaction, ulong Index, EezL1Log[] Logs, byte[][] SlotBlobs);

    /// <summary>L1 as the capture saw it, up to its last recorded block.</summary>
    internal sealed class L1(NativeReplay replay) : IEezL1Api
    {
        public Task<ulong?> GetChainId(CancellationToken token) => Task.FromResult<ulong?>(L1ChainId);

        public Task<EezL1Block?> GetBlockByNumber(ulong number, CancellationToken token) =>
            Task.FromResult<EezL1Block?>(replay.HasL1Block(number) ? replay.L1Block(number) : null);

        public Task<EezL1Block?> GetLatestBlock(CancellationToken token) => Task.FromResult<EezL1Block?>(replay.L1Block(replay.L1Head));

        public Task<EezL1Block?> GetFinalizedBlock(CancellationToken token) => Task.FromResult<EezL1Block?>(replay.L1Block(replay.L1Head));

        public Task<EezL1Log[]?> GetLogs(Address address, Hash256 topic0, Hash256? topic1, ulong fromBlock, ulong toBlock, CancellationToken token) =>
            Task.FromResult<EezL1Log[]?>([.. replay.Logs.Where(l => l.Address == address && l.Topics[0] == topic0
                && (topic1 is null || (l.Topics.Length > 1 && l.Topics[1] == topic1)) && l.BlockNumber >= fromBlock && l.BlockNumber <= toBlock)]);

        public Task<EezL1Transaction?> GetTransactionByBlockHashAndIndex(Hash256 blockHash, ulong index, CancellationToken token) =>
            Task.FromResult<EezL1Transaction?>(replay.Batches.FirstOrDefault(b => b.Block.Hash == blockHash && b.Index == index)?.Transaction);

        public Task<byte[]?> Call(Address to, byte[] data, CancellationToken token) => Task.FromResult<byte[]?>(null);

        public Task<byte[]?> Call(Address to, byte[] data, Hash256 block, CancellationToken token) => Task.FromResult<byte[]?>(null);
    }

    /// <summary>The beacon node as the captured slots served it.</summary>
    internal sealed class Blobs(NativeReplay replay) : IL1BlobSource
    {
        public Task<IReadOnlyDictionary<Hash256, byte[]>> GetSlotBlobs(EezL1Block block, CancellationToken token) =>
            Task.FromResult<IReadOnlyDictionary<Hash256, byte[]>>(BlobSelection.ByVersionedHash(replay.Batches.Single(b => b.Block.Number == block.Number).SlotBlobs));
    }

    /// <summary>The L1 node's <c>eth_getBlockByNumber</c> as the capture recorded it.</summary>
    internal sealed class Headers(NativeReplay replay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            using JsonDocument body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            string number = body.RootElement.GetProperty("params")[0].GetString()!;
            string header = replay.L1HeaderJson(ulong.Parse(number.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"jsonrpc":"2.0","id":1,"result":{{header}}}""") };
        }
    }
}
