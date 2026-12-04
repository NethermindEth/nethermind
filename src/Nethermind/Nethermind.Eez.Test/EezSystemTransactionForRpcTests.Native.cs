// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Rpc;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public partial class EezSystemTransactionForRpcTests
{
    [OneTimeSetUp]
    public void RegisterNativeRpcType() => TransactionForRpc.RegisterTransactionType<EezNativeSystemTransactionForRpc>();

    [Test]
    public void Serialize_NativeTransaction_PreservesActualFieldsAndFixedPlaceholders([Values] bool history)
    {
        Transaction tx = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 901,
            Hash = TestItem.KeccakA,
            ExtensionData = TestItem.KeccakB,
            SenderAddress = Address.SystemUser,
            To = history ? EezConstants.L1HistoryAddress : EezConstants.RollupXEezl2Address,
            GasLimit = history ? EezConstants.L1HistoryTxGasCap : 123_456UL,
            Value = history ? UInt256.Zero : (UInt256)7,
            Data = new byte[] { 1, 2 },
        };
        using JsonDocument json = JsonDocument.Parse(new EthereumJsonSerializer().Serialize(
            TransactionForRpc.FromTransaction(tx, new TransactionForRpcContext(901))));
        JsonElement root = json.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("0x45"));
            Assert.That(root.GetProperty("version").GetString(), Is.EqualTo("0x1"));
            Assert.That(root.GetProperty("chainId").GetString(), Is.EqualTo("0x385"));
            Assert.That(root.GetProperty("hash").GetString(), Is.EqualTo(tx.Hash.ToString()));
            Assert.That(root.GetProperty("sourceHash").GetString(), Is.EqualTo(TestItem.KeccakB.ToString()));
            Assert.That(root.GetProperty("from").GetString(), Is.EqualTo(Address.SystemUser.ToString()));
            Assert.That(root.GetProperty("to").GetString(), Is.EqualTo(tx.To.ToString()));
            Assert.That(root.GetProperty("input").GetString(), Is.EqualTo("0x0102"));
            Assert.That(root.GetProperty("value").GetString(), Is.EqualTo(history ? "0x0" : "0x7"));
            Assert.That(root.GetProperty("gas").GetString(), Is.EqualTo(history ? "0x1e8480" : "0x1e240"));
            foreach (string field in new[] { "nonce", "gasPrice", "v", "r", "s", "yParity" })
                Assert.That(root.GetProperty(field).GetString(), Is.EqualTo("0x0"), field);
            foreach (string field in new[] { "accessList", "blobVersionedHashes", "authorizationList" })
                Assert.That(root.GetProperty(field).GetArrayLength(), Is.Zero, field);
        }
    }

    [Test]
    public void Serialize_ContractNativeRpc_MatchesDedicatedEnvelopeFields([Values] bool history)
    {
        Transaction tx = history ? new NativeHistoryTransaction(NativeHistoryEnvelope.Create(901, [TestItem.KeccakA.ValueHash256])) : new Transaction
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 901,
            SenderAddress = Address.SystemUser,
            To = EezConstants.RollupXEezl2Address,
            ExtensionData = TestItem.KeccakB,
            GasLimit = 123456,
            Hash = TestItem.KeccakC
        };
        EezSystemTransactionForRpc rpc = history ? new EezNativeHistoryTransactionForRpc(tx, new TransactionForRpcContext(901))
            : new EezNativeContractTransactionForRpc(tx, new TransactionForRpcContext(901));
        using JsonDocument json = JsonDocument.Parse(new EthereumJsonSerializer().Serialize<TransactionForRpc>(rpc));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json.RootElement.GetProperty("type").GetString(), Is.EqualTo(history ? "0x46" : "0x45"));
            Assert.That(json.RootElement.TryGetProperty("version", out JsonElement version), Is.EqualTo(history));
            if (history)
            {
                Assert.That(version.GetString(), Is.EqualTo("0x1"));
                Assert.That(json.RootElement.GetProperty("hashes")[0].GetString(), Is.EqualTo(TestItem.KeccakA.ToString()));
                Assert.That(json.RootElement.TryGetProperty("sourceHash", out _), Is.False);
            }
            else Assert.That(json.RootElement.GetProperty("sourceHash").GetString(), Is.EqualTo(TestItem.KeccakB.ToString()));
            Assert.That(rpc.ToTransaction().IsError, Is.True);
        }
    }

    [Test]
    public void Serialize_ExplicitHistory_PreservesSparseNumbersAndHashes()
    {
        NativeHistoryTransaction transaction = new(NativeHistoryEnvelope.CreateBlocks(901,
            [new(1, TestItem.KeccakA.ValueHash256), new(32, TestItem.KeccakB.ValueHash256)]));
        EezNativeHistoryTransactionForRpc rpc = new(transaction, new TransactionForRpcContext(901));
        using JsonDocument json = JsonDocument.Parse(new EthereumJsonSerializer().Serialize<TransactionForRpc>(rpc));
        JsonElement root = json.RootElement;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("0x46"));
            Assert.That(root.GetProperty("version").GetString(), Is.EqualTo("0x1"));
            Assert.That(root.GetProperty("blocks")[0].GetProperty("number").GetString(), Is.EqualTo("0x1"));
            Assert.That(root.GetProperty("blocks")[0].GetProperty("blockHash").GetString(), Is.EqualTo(TestItem.KeccakA.ToString()));
            Assert.That(root.GetProperty("blocks")[1].GetProperty("number").GetString(), Is.EqualTo("0x20"));
            Assert.That(root.GetProperty("blocks")[1].GetProperty("blockHash").GetString(), Is.EqualTo(TestItem.KeccakB.ToString()));
            Assert.That(root.TryGetProperty("hashes", out _), Is.False);
            Assert.That(root.TryGetProperty("sourceHash", out _), Is.False);
            Assert.That(root.GetProperty("input").GetString(), Is.EqualTo("0x"));
            Assert.That(rpc.ToTransaction().IsError, Is.True);
        }
    }

    [Test]
    public void ToTransaction_NativeRpcType_RefusesSubmissionAndSimulation([Values] bool validateUserInput)
    {
        EezNativeSystemTransactionForRpc rpc = new()
        {
            ChainId = 901,
            SourceHash = TestItem.KeccakA,
            From = Address.SystemUser,
            To = EezConstants.RollupXEezl2Address,
            Value = 7,
            Gas = EezChainRules.RollupXSystemTxGasCap
        };
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.ToTransaction(validateUserInput).IsError, Is.True);
            Assert.That(rpc.ShouldSetBaseFee(), Is.False);
        }
    }
}
