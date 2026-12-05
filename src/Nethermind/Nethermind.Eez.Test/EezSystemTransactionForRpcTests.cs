// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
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
    public void RegisterRpcType() => TransactionForRpc.RegisterTransactionType<EezSystemTransactionForRpc>();

    [Test]
    public void Serialize_SystemTransaction_HasTheFixedGasPriceAndSignaturePlaceholders()
    {
        Transaction tx = SystemTransactions.Create(chainId: 1, nonce: 3, value: 5, data: [1, 2]);
        tx.Hash = tx.CalculateHash();
        using JsonDocument json = SerializeRpc(TransactionForRpc.FromTransaction(tx, new TransactionForRpcContext(1)));
        Assert.That(json.RootElement.TryGetProperty("yParity", out _), Is.False, "an unsigned transaction has no y parity");
        AssertRpcFields(json.RootElement,
            ("type", "0x76", "RPC consumers identify the system transaction type"),
            ("hash", tx.Hash!.ToString(), "the hash is the keccak of the wire bytes"),
            ("chainId", "0x1", "the chain id is a body field"),
            ("nonce", "0x3", "the nonce is a body field"),
            ("gas", "0x1000000", "the RollupX system gas cap is shown as the gas limit"),
            ("gasPrice", "0x0", "system transactions pay no gas price"),
            ("from", EezConstants.SystemAddress.ToString(), "the fixed sender is exposed as from"),
            ("v", "0x0", "the missing signature is shown as a zero v"),
            ("r", "0x0", "the missing signature is shown as a zero r"),
            ("s", "0x0", "the missing signature is shown as a zero s"));
    }

    [Test]
    public void ToTransaction_SystemTransaction_IsRefused() =>
        Assert.That(new EezSystemTransactionForRpc { To = EezConstants.Eezl2Address, Value = UInt256.One }.ToTransaction().IsError, Is.True,
            "eth_call, eth_estimateGas and eth_sendTransaction must not build a system transaction from user input");

    private static JsonDocument SerializeRpc(TransactionForRpc rpc) => JsonDocument.Parse(new EthereumJsonSerializer().Serialize(rpc));

    private static void AssertRpcFields(JsonElement root, params (string Name, string Value, string Because)[] fields)
    {
        using (Assert.EnterMultipleScope())
            foreach ((string name, string value, string because) in fields)
                Assert.That(root.GetProperty(name).GetString(), Is.EqualTo(value), because);
    }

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
        using JsonDocument json = SerializeRpc(TransactionForRpc.FromTransaction(tx, new TransactionForRpcContext(901)));
        JsonElement root = json.RootElement;
        AssertRpcFields(root, ("type", "0x45", "type"), ("chainId", "0x385", "chainId"), ("hash", tx.Hash.ToString(), "hash"),
            ("sourceHash", TestItem.KeccakB.ToString(), "sourceHash"), ("from", Address.SystemUser.ToString(), "from"), ("to", tx.To.ToString(), "to"),
            ("input", "0x0102", "input"), ("value", history ? "0x0" : "0x7", "value"), ("gas", history ? "0x1e8480" : "0x1e240", "gas"),
            ("nonce", "0x0", "nonce"), ("gasPrice", "0x0", "gasPrice"), ("v", "0x0", "v"), ("r", "0x0", "r"), ("s", "0x0", "s"), ("yParity", "0x0", "yParity"));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(root.TryGetProperty("version", out _), Is.False);
        foreach (string field in new[] { "accessList", "blobVersionedHashes", "authorizationList" })
            Assert.That(root.GetProperty(field).GetArrayLength(), Is.Zero, field);
    }

    [Test]
    public void Serialize_NativeRpc_MatchesDedicatedEnvelopeFields()
    {
        Transaction tx = new()
        {
            Type = EezConstants.NativeSystemTxType,
            ChainId = 901,
            SenderAddress = Address.SystemUser,
            To = EezConstants.RollupXEezl2Address,
            ExtensionData = TestItem.KeccakB,
            GasLimit = 123456,
            Hash = TestItem.KeccakC
        };
        EezSystemTransactionForRpc rpc = new EezNativeSystemTransactionForRpc(tx, new TransactionForRpcContext(901));
        using JsonDocument json = SerializeRpc(rpc);
        AssertRpcFields(json.RootElement, ("type", "0x45", "type"), ("sourceHash", TestItem.KeccakB.ToString(), "sourceHash"));
        Assert.That((json.RootElement.TryGetProperty("version", out _), rpc.ToTransaction().IsError), Is.EqualTo((false, true)));
    }

    [Test]
    public void Serialize_ExplicitHistory_PreservesSparseNumbersAndHashes()
    {
        NativeHistoryTransaction transaction = new(NativeHistoryEnvelope.CreateBlocks(901,
            [new(1, TestItem.KeccakA.ValueHash256), new(32, TestItem.KeccakB.ValueHash256)]));
        EezNativeHistoryTransactionForRpc rpc = new(transaction, new TransactionForRpcContext(901));
        using JsonDocument json = SerializeRpc(rpc);
        JsonElement root = json.RootElement;
        AssertRpcFields(root, ("type", "0x46", "type"), ("version", "0x1", "version"), ("input", "0x", "input"));
        AssertRpcFields(root.GetProperty("blocks")[0], ("number", "0x1", "first number"), ("blockHash", TestItem.KeccakA.ToString(), "first hash"));
        AssertRpcFields(root.GetProperty("blocks")[1], ("number", "0x20", "sparse number"), ("blockHash", TestItem.KeccakB.ToString(), "sparse hash"));
        Assert.That((root.TryGetProperty("hashes", out _), root.TryGetProperty("sourceHash", out _), rpc.ToTransaction().IsError), Is.EqualTo((false, false, true)));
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
        Assert.That((rpc.ToTransaction(validateUserInput).IsError, rpc.ShouldSetBaseFee()), Is.EqualTo((true, false)));
    }
}
