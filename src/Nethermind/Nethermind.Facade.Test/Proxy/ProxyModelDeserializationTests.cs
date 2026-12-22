// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Nethermind.Core.Crypto;
using Nethermind.Facade.Proxy.Models;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Facade.Test.Proxy;

public class ProxyModelDeserializationTests
{
    // No JSON context of the client registers the proxy models, so their metadata comes from reflection.
    private static readonly JsonSerializerOptions Options = new(EthereumJsonSerializer.JsonOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    [Test]
    public void Reads_admin_peers_entry_without_details()
    {
        PeerInfoModel peer = JsonSerializer.Deserialize<PeerInfoModel>(
            """{"enode":"enode://abc@127.0.0.1:30303","id":"0x01","name":"Nethermind","caps":[],"network":{},"protocols":{}}""", Options)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.Enode, Is.EqualTo("enode://abc@127.0.0.1:30303"));
            Assert.That(peer.ClientType, Is.Null);
            Assert.That(peer.EthDetails, Is.Null);
            Assert.That(peer.LastSignal, Is.Null);
        }
    }

    [Test]
    public void Reads_AuRa_block_without_mix_hash()
    {
        string hash = Keccak.Zero.ToString();
        BlockModel<Hash256> block = JsonSerializer.Deserialize<BlockModel<Hash256>>(
            $$"""
            {
              "number":"0x1","extraData":"0x","hash":"{{hash}}","miner":"0x0000000000000000000000000000000000000000",
              "parentHash":"{{hash}}","receiptsRoot":"{{hash}}","sha3Uncles":"{{hash}}","stateRoot":"{{hash}}",
              "transactions":[],"transactionsRoot":"{{hash}}","step":"1","signature":"00"
            }
            """, Options)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Number, Is.EqualTo(1UL));
            Assert.That(block.MixHash, Is.Null);
        }
    }
}
