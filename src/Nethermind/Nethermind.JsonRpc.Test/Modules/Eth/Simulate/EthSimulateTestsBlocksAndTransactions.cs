// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Trace;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.State.Flat;
using Nethermind.State.Flat.History;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Proofs;
using Nethermind.State.Repositories;
using Nethermind.Trie.Pruning;
using NUnit.Framework;
using ResultType = Nethermind.Facade.Proxy.Models.Simulate.ResultType;

namespace Nethermind.JsonRpc.Test.Modules.Eth.Simulate;

public class EthSimulateTestsBlocksAndTransactions
{
    private const string Calls = "\"calls\":[{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc100000000000000000000000000000000000000\"}]";

    [TestCase("{\"blockOverrides\":{\"bogusField\":\"0x1\"}," + Calls + "}", TestName = "Simulate rejects an unknown block override key")]
    [TestCase("{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"balance\":\"0x1\",\"bogusField\":\"0x1\"}}," + Calls + "}", TestName = "Simulate rejects an unknown account override key")]
    [TestCase("{\"blockOverrides\":{\"difficulty\":\"0x1\"}," + Calls + "}", TestName = "Simulate rejects a difficulty override")]
    [TestCase("{\"blockOverrides\":{\"number\":\"0x80\",\"Number\":\"0x81\"}," + Calls + "}", TestName = "Simulate rejects two block override keys for one field")]
    [TestCase("{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"code\":\"0x00\",\"Code\":\"0x01\"}}," + Calls + "}", TestName = "Simulate rejects two account override keys for one field")]
    public async Task Simulate_rejects_override_keys_it_does_not_support(string blockStateCall)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson(blockStateCall), "latest");

        Assert.That(ErrorCode(response), Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    [TestCase("{\"blockOverrides\":{\"Number\":\"0x80\"}," + Calls + "}", TestName = "Simulate takes a block override key in another case")]
    [TestCase("{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"Code\":\"0x00\"}}," + Calls + "}", TestName = "Simulate takes an account override key in another case")]
    [TestCase("{\"blockOverrides\":{\"number\":\"0x80\",\"time\":\"0xffffffff\",\"gasLimit\":\"0x1c9c380\",\"feeRecipient\":\"0xc200000000000000000000000000000000000000\",\"prevRandao\":\"0x0000000000000000000000000000000000000000000000000000000000000001\",\"baseFeePerGas\":\"0x0\",\"blobBaseFee\":\"0x1\",\"withdrawals\":[]},\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"nonce\":\"0x1\",\"balance\":\"0x1\",\"code\":\"0x00\",\"stateDiff\":{\"0x0000000000000000000000000000000000000000000000000000000000000001\":\"0x0000000000000000000000000000000000000000000000000000000000000002\"}},\"0xc200000000000000000000000000000000000000\":{\"state\":{\"0x0000000000000000000000000000000000000000000000000000000000000001\":\"0x0000000000000000000000000000000000000000000000000000000000000002\"}},\"0x0000000000000000000000000000000000000001\":{\"movePrecompileToAddress\":\"0xc400000000000000000000000000000000000000\"}}," + Calls + "}", TestName = "Simulate takes every supported override key")]
    public async Task Simulate_takes_override_keys_it_supports(string blockStateCall)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson(blockStateCall), "latest");

        Assert.That(ErrorCode(response), Is.Null, response);
    }

    [Test]
    public async Task Simulate_puts_the_higher_of_two_moved_precompiles_at_their_destination([Values] bool higherListedFirst)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        const string ecMul = "\"0x0000000000000000000000000000000000000007\":{\"movePrecompileToAddress\":\"0xc200000000000000000000000000000000000000\"}";
        const string identity = "\"0x0000000000000000000000000000000000000004\":{\"movePrecompileToAddress\":\"0xc200000000000000000000000000000000000000\"}";
        string stateOverrides = higherListedFirst ? ecMul + "," + identity : identity + "," + ecMul;
        // On 96 zero bytes, ecMul returns the 64-byte point at infinity and identity returns the 96 bytes.
        string call = "{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc200000000000000000000000000000000000000\",\"input\":\"0x" + new string('0', 192) + "\"}";

        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson("{\"stateOverrides\":{" + stateOverrides + "},\"calls\":[" + call + "]}"), "latest");

        using JsonDocument document = JsonDocument.Parse(response);
        Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("calls")[0].GetProperty("returnData").GetString(), Is.EqualTo("0x" + new string('0', 128)), response);
    }

    [Test]
    public async Task Simulate_processes_withdrawal_overrides()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);
        // PUSH20 0xc3.. BALANCE PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        const string balanceOfRecipient = "0x73c30000000000000000000000000000000000000031600052602060" + "00f3";
        const string withdrawal = "{\"index\":\"0x0\",\"validatorIndex\":\"0x1\",\"address\":\"0xc300000000000000000000000000000000000000\",\"amount\":\"0x2\"}";
        JsonElement payload = SimulatePayloadJson(
            "{\"blockOverrides\":{\"withdrawals\":[" + withdrawal + "]},\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"code\":\"" + balanceOfRecipient + "\"}}}," +
            "{" + Calls + "}");

        string response = await chain.TestEthRpc("eth_simulateV1", payload, "latest");

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement blocks = document.RootElement.GetProperty("result");
        Hash256 expectedRoot = new WithdrawalTrie([new Withdrawal { Index = 0, ValidatorIndex = 1, Address = new Address("0xc300000000000000000000000000000000000000"), AmountInGwei = 2 }]).RootHash;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocks[0].GetProperty("withdrawals").GetArrayLength(), Is.EqualTo(1), response);
            Assert.That(blocks[0].GetProperty("withdrawalsRoot").GetString(), Is.EqualTo(expectedRoot.ToString()), response);
            Assert.That(blocks[1].GetProperty("withdrawalsRoot").GetString(), Is.EqualTo(Keccak.EmptyTreeHash.ToString()), response);
            Assert.That(blocks[1].GetProperty("calls")[0].GetProperty("returnData").GetString(), Is.EqualTo("0x" + 2_000_000_000UL.ToString("x64")), response);
        }
    }

    [TestCase("debug_simulateV1")]
    [TestCase("trace_simulateV1")]
    public async Task Debug_and_trace_simulate_reject_an_unknown_override_key(string method)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        JsonElement payload = SimulatePayloadJson("{\"blockOverrides\":{\"bogusField\":\"0x1\"}," + Calls + "}");

        string response = method == "debug_simulateV1"
            ? await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, payload, "latest")
            : await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, payload, "latest");

        Assert.That(ErrorCode(response), Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    private const string FeeCapBelowPriorityFee = ",\"maxFeePerGas\":\"0x1\",\"maxPriorityFeePerGas\":\"0x2\"";

    [Test]
    public async Task Simulate_rejects_a_priority_fee_above_the_fee_cap(
        [Values("eth_simulateV1", "debug_simulateV1", "trace_simulateV1")] string method, [Values] bool validation, [Values(null, 1UL)] ulong? feeCap)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        string fees = (feeCap is null ? "" : $",\"maxFeePerGas\":\"0x{feeCap.Value:x}\"") + ",\"maxPriorityFeePerGas\":\"0x2\"";

        string response = await SimulateWithFees(chain, method, fees, validation);

        AssertError(response, ErrorCodes.InvalidParams, RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(feeCap ?? 0, 2));
    }

    [TestCase(false, ",\"gasPrice\":\"0x1\"", RpcTransactionErrors.GasPriceInEip1559, TestName = "Simulate reports gasPrice with EIP-1559 fees before the fee order")]
    [TestCase(true, "", "maxFeePerGas (1) < maxPriorityFeePerGas (2)", TestName = "Simulate reports the fee order in place of the fork error before London")]
    public async Task Simulate_reports_a_conversion_error_with_the_fee_order_as_invalid_input(bool beforeLondon, string fields, string expectedMessage)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(beforeLondon ? Berlin.Instance : London.Instance);

        string response = await SimulateWithFees(chain, "eth_simulateV1", FeeCapBelowPriorityFee + fields, validation: true);

        AssertError(response, ErrorCodes.InvalidInput, expectedMessage);
    }

    private static void AssertError(string response, int expectedCode, string expectedMessage)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement error = document.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(expectedCode), response);
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo(expectedMessage), response);
        }
    }

    [Test]
    public async Task Simulate_without_validation_accepts_zero_or_omitted_fees(
        [Values("eth_simulateV1", "debug_simulateV1", "trace_simulateV1")] string method,
        [Values("", ",\"maxFeePerGas\":\"0x0\",\"maxPriorityFeePerGas\":\"0x0\"")] string fees)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        string response = await SimulateWithFees(chain, method, fees, validation: false);

        Assert.That(ErrorCode(response), Is.Null, response);
    }

    private static Task<string> SimulateWithFees(TestRpcBlockchain chain, string method, string fees, bool validation)
    {
        JsonElement payload = ParseJson($"{{\"blockStateCalls\":[{{\"calls\":[{{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc100000000000000000000000000000000000000\"{fees}}}]}}],\"validation\":{(validation ? "true" : "false")}}}");
        return method switch
        {
            "debug_simulateV1" => RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, payload, "latest"),
            "trace_simulateV1" => RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, payload, "latest"),
            _ => chain.TestEthRpc(method, payload, "latest"),
        };
    }

    [Test]
    public async Task Simulate_returns_a_legacy_transaction_without_chain_id([Values("", ",\"chainId\":\"0x1\"")] string requestedChainId)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        const string call = "{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc100000000000000000000000000000000000000\"";
        JsonElement payload = ParseJson("{\"returnFullTransactions\":true,\"blockStateCalls\":[{\"calls\":[" +
            call + ",\"gasPrice\":\"0x0\"" + requestedChainId + "}," +
            call + ",\"maxFeePerGas\":\"0x0\"}]}]}");

        string response = await chain.TestEthRpc("eth_simulateV1", payload, "latest");

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement transactions = document.RootElement.GetProperty("result")[0].GetProperty("transactions");
        JsonElement legacy = transactions[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(legacy.GetProperty("type").GetString(), Is.EqualTo("0x0"), response);
            Assert.That(legacy.TryGetProperty("chainId", out _), Is.False, response);
            Assert.That(legacy.GetProperty("v").GetString(), Is.EqualTo("0x0"), response);
            Assert.That(legacy.GetProperty("r").GetString(), Is.EqualTo("0x0"), response);
            Assert.That(legacy.GetProperty("s").GetString(), Is.EqualTo("0x0"), response);
            Assert.That(transactions[1].GetProperty("type").GetString(), Is.EqualTo("0x2"), response);
            Assert.That(transactions[1].GetProperty("chainId").GetString(), Is.EqualTo($"0x{chain.SpecProvider.ChainId:x}"), response);
        }
    }

    [Test]
    public async Task Simulate_selects_tx_type_per_fee_fields_and_fork()
    {
        const string from = "0xc000000000000000000000000000000000000000";
        const string to = "0xc100000000000000000000000000000000000000";
        const string funded = "\"stateOverrides\":{\"" + from + "\":{\"balance\":\"0xde0b6b3a7640000\"}}";

        using TestRpcBlockchain london = await EthRpcSimulateTestsBase.CreateChain();
        string accessListOnly = await london.TestEthRpc("eth_simulateV1", ParseJson(
            "{\"returnFullTransactions\":true,\"blockStateCalls\":[{" + funded +
            ",\"calls\":[{\"from\":\"" + from + "\",\"to\":\"" + to + "\",\"accessList\":[]}]}]}"), "latest");
        string gasPriceAccessList = await london.TestEthRpc("eth_simulateV1", ParseJson(
            "{\"returnFullTransactions\":true,\"blockStateCalls\":[{" + funded +
            ",\"calls\":[{\"from\":\"" + from + "\",\"to\":\"" + to + "\",\"gasPrice\":\"0x0\",\"accessList\":[]}]}]}"), "latest");

        using TestRpcBlockchain berlin = await EthRpcSimulateTestsBase.CreateChain(Berlin.Instance);
        string defaultBeforeLondon = await berlin.TestEthRpc("eth_simulateV1", ParseJson(
            "{\"returnFullTransactions\":true,\"blockStateCalls\":[{" + funded +
            ",\"calls\":[{\"from\":\"" + from + "\",\"to\":\"" + to + "\"}]}]}"), "latest");
        string accessListBeforeLondon = await berlin.TestEthRpc("eth_simulateV1", ParseJson(
            "{\"returnFullTransactions\":true,\"blockStateCalls\":[{" + funded +
            ",\"calls\":[{\"from\":\"" + from + "\",\"to\":\"" + to + "\",\"accessList\":[]}]}]}"), "latest");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TxTypeOf(accessListOnly), Is.EqualTo("0x2"), accessListOnly);
            Assert.That(TxTypeOf(gasPriceAccessList), Is.EqualTo("0x1"), gasPriceAccessList);
            Assert.That(TxTypeOf(defaultBeforeLondon), Is.EqualTo("0x0"), defaultBeforeLondon);
            Assert.That(TxTypeOf(accessListBeforeLondon), Is.EqualTo("0x1"), accessListBeforeLondon);
        }

        static string TxTypeOf(string response)
        {
            using JsonDocument document = JsonDocument.Parse(response);
            Assert.That(ErrorCode(response), Is.Null, response);
            return document.RootElement.GetProperty("result")[0].GetProperty("transactions")[0].GetProperty("type").GetString()!;
        }
    }

    private const string ConflictingStorage = "\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"state\":{},\"stateDiff\":{}}}";
    private const string MixedFeeCalls = "\"calls\":[{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc100000000000000000000000000000000000000\",\"gasPrice\":\"0x1\",\"maxFeePerGas\":\"0x2\"}]";

    [TestCase("null", "{}")]
    [TestCase("""{"calls":[null]}""", """{"calls":[{}]}""")]
    public async Task Simulate_treats_null_entries_as_empty_objects(string blockStateCall, string equivalentCall)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson(blockStateCall), "latest");

        string expected = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson(equivalentCall), "latest");

        Assert.That(response, Is.EqualTo(expected));
    }

    [Test]
    public async Task Rpc_rejects_null_storage_override_values([Values("state", "stateDiff")] string field, [Values] bool simulate)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        string stateOverrides = $$"""
            {"0xc100000000000000000000000000000000000000": {"{{field}}": {"{{Hash256.Zero}}": null} } }
            """;

        string response = simulate
            ? await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson("{\"stateOverrides\":" + stateOverrides + "}"), "latest")
            : await chain.TestEthRpc("eth_call", ParseJson("""{"to":"0xc100000000000000000000000000000000000000"}"""), "latest", ParseJson(stateOverrides));

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement error = document.RootElement.GetProperty("error");
        Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    [TestCase("{" + ConflictingStorage + "}", ErrorCodes.InvalidParams, null, TestName = "Simulate rejects conflicting storage overrides in a block without calls")]
    [TestCase("{" + ConflictingStorage + "," + Calls + "}", ErrorCodes.InvalidParams, null, TestName = "Simulate rejects conflicting storage overrides")]
    [TestCase("{" + ConflictingStorage + "," + MixedFeeCalls + "}", ErrorCodes.InvalidParams, null, TestName = "Simulate rejects conflicting storage overrides before the calls of their block")]
    [TestCase("{" + MixedFeeCalls + "},{" + ConflictingStorage + "}", ErrorCodes.InvalidInput, RpcTransactionErrors.GasPriceInEip1559, TestName = "Simulate rejects the calls of an earlier block before conflicting storage overrides")]
    [TestCase("{" + ConflictingStorage + "},{\"blockOverrides\":{\"number\":\"0x0\"}}", ErrorCodes.InvalidInputBlocksOutOfOrder, SimulateErrorMessages.BlockNumberNotIncreasing, TestName = "Simulate orders its blocks before rejecting conflicting storage overrides")]
    public async Task Simulate_rejects_conflicting_storage_overrides(string blockStateCalls, int expectedCode, string? expectedMessage)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        JsonElement payload = ParseJson($"{{\"validation\":true,\"blockStateCalls\":[{blockStateCalls}]}}");

        string response = await chain.TestEthRpc("eth_simulateV1", payload, "latest");

        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement error = document.RootElement.GetProperty("error");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error.GetProperty("code").GetInt32(), Is.EqualTo(expectedCode), response);
            Assert.That(error.GetProperty("message").GetString(),
                Is.EqualTo(expectedMessage ?? $"account {new Address("0xc100000000000000000000000000000000000000").ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'"), response);
        }
    }

    [Test]
    public async Task Debug_and_trace_simulate_reject_conflicting_storage_overrides([Values("debug_simulateV1", "trace_simulateV1")] string method)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        JsonElement payload = SimulatePayloadJson("{" + ConflictingStorage + "," + Calls + "}");

        string response = method == "debug_simulateV1"
            ? await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, payload, "latest")
            : await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, payload, "latest");

        AssertError(response, ErrorCodes.InvalidParams, $"account {new Address("0xc100000000000000000000000000000000000000").ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'");
    }

    [Test]
    public async Task Simulate_applies_a_lone_storage_override([Values("state", "stateDiff")] string field)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        // PUSH1 0 SLOAD PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        JsonElement payload = SimulatePayloadJson("{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"code\":\"0x60005460005260206000f3\",\"" + field + "\":{\"" + Hash256.Zero + "\":\"" + Keccak.OfAnEmptyString + "\"}}}," + Calls + "}");

        string response = await chain.TestEthRpc("eth_simulateV1", payload, "latest");

        using JsonDocument document = JsonDocument.Parse(response);
        Assert.That(document.RootElement.GetProperty("result")[0].GetProperty("calls")[0].GetProperty("returnData").GetString(), Is.EqualTo(Keccak.OfAnEmptyString.ToString()), response);
    }

    [TestCase("\"input\":\"0x1234\",\"data\":\"0xabcd\"", "0x1234")]
    [TestCase("\"data\":\"0xabcd\",\"input\":\"0x1234\"", "0x1234")]
    [TestCase("\"input\":\"0x1234\",\"data\":\"0x1234\"", "0x1234")]
    [TestCase("\"input\":\"0x1234\"", "0x1234")]
    [TestCase("\"input\":null,\"data\":\"0xabcd\"", "0xabcd")]
    [TestCase("\"input\":\"0x\",\"data\":\"0xabcd\"", "0x")]
    public async Task Simulate_prefers_non_null_input_over_data(string aliases, string expected)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        JsonElement actual = await Simulate(aliases);
        JsonElement inputOnly = await Simulate($"\"input\":\"{expected}\"");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.GetProperty("status").GetString(), Is.EqualTo("0x1"));
            Assert.That(inputOnly.GetProperty("status").GetString(), Is.EqualTo("0x1"));
            Assert.That(actual.GetProperty("returnData").GetString(), Is.EqualTo(inputOnly.GetProperty("returnData").GetString()));
            Assert.That(actual.GetProperty("returnData").GetString(), Is.EqualTo(expected));
        }

        async Task<JsonElement> Simulate(string fields)
        {
            // CALLDATASIZE PUSH1 0 PUSH1 0 CALLDATACOPY CALLDATASIZE PUSH1 0 RETURN
            JsonElement payload = SimulatePayloadJson(
                "{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"code\":\"0x366000600037366000f3\"}},\"calls\":[{\"from\":\"0xc000000000000000000000000000000000000000\",\"to\":\"0xc100000000000000000000000000000000000000\",\"gas\":\"0x186a0\"," + fields + "}]}");
            string response = await chain.TestEthRpc("eth_simulateV1", payload, "latest");
            Assert.That(ErrorCode(response), Is.Null, response);
            using JsonDocument document = JsonDocument.Parse(response);
            return document.RootElement.GetProperty("result")[0].GetProperty("calls")[0].Clone();
        }
    }

    private static JsonElement SimulatePayloadJson(string blockStateCall) => ParseJson($"{{\"blockStateCalls\":[{blockStateCall}]}}");

    private static JsonElement ParseJson(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static int? ErrorCode(string response)
    {
        using JsonDocument document = JsonDocument.Parse(response);
        return document.RootElement.TryGetProperty("error", out JsonElement error) ? error.GetProperty("code").GetInt32() : null;
    }

    private const ulong StateGasBlockLimit = 200_000;
    private const ulong RemainingStateGasAfterSstore = StateGasBlockLimit - (ulong)GasCostOf.SSetState;
    private const ulong TwoSstoreRequestGasCap = 200_000;

    public static SimulatePayload<TransactionForRpc> CreateSerializationPayload(TestRpcBlockchain chain)
    {
        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction txToFail = GetTransferTxData(nonceA, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 10_000_000);
        ulong nextNonceA = ++nonceA;
        Transaction tx = GetTransferTxData(nextNonceA, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 4_000_000);

        return new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { Number = 10, BaseFeePerGas = 0 },
                    Calls = [ToRpcForInput(txToFail), ToRpcForInput(tx)],
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 2100.Ether } }
                    }
                }
            ],
            TraceTransfers = true,
            Validation = true
        };
    }

    public static SimulatePayload<TransactionForRpc> CreateEthMovedPayload(TestRpcBlockchain chain, ulong nonceA)
    {
        Transaction txAtoB1 = GetTransferTxData(nonceA + 1, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);
        Transaction txAtoB2 = GetTransferTxData(nonceA + 2, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);
        Transaction txAtoB3 = GetTransferTxData(nonceA + 3, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);
        Transaction txAtoB4 = GetTransferTxData(nonceA + 4, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);

        return new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides =
                        new BlockOverride
                        {
                            Number = chain.BlockFinder.Head!.Number + 2,
                            GasLimit = 5_000_000,
                            FeeRecipient = TestItem.AddressC,
                            BaseFeePerGas = 0
                        },
                    Calls = [ToRpcForInput(txAtoB1), ToRpcForInput(txAtoB2)]
                },
                new()
                {
                    BlockOverrides =
                        new BlockOverride
                        {
                            Number = checked(chain.Bridge.HeadBlock!.Number + 10),
                            GasLimit = 5_000_000,
                            FeeRecipient = TestItem.AddressC,
                            BaseFeePerGas = 0
                        },
                    Calls = [ToRpcForInput(txAtoB3), ToRpcForInput(txAtoB4)]
                }
            ],
            TraceTransfers = true
        };
    }

    // Helper to convert Transaction to RPC format suitable for input (clears GasPrice for EIP-1559+ to avoid ambiguity)
    private static TransactionForRpc ToRpcForInput(Transaction tx)
    {
        TransactionForRpc rpc = TransactionForRpc.FromTransaction(tx);
        if (rpc is EIP1559TransactionForRpc eip1559Rpc)
            eip1559Rpc.GasPrice = null;
        return rpc;
    }

    public static SimulatePayload<TransactionForRpc> CreateTransactionsForcedFail(TestRpcBlockchain chain, ulong nonceA)
    {
        //shall be Ok
        Transaction txAtoB1 =
            GetTransferTxData(nonceA + 1, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);

        //shall fail
        Transaction txAtoB2 =
            GetTransferTxData(nonceA + 2, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, UInt256.MaxValue);

        LegacyTransactionForRpc transactionForRpc = (LegacyTransactionForRpc)ToRpcForInput(txAtoB2);
        transactionForRpc.Nonce = null;
        LegacyTransactionForRpc transactionForRpc2 = (LegacyTransactionForRpc)ToRpcForInput(txAtoB1);
        transactionForRpc2.Nonce = null;

        return new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides =
                        new BlockOverride
                        {
                            Number = checked(chain.Bridge.HeadBlock!.Number + 10),
                            GasLimit = 5_000_000,
                            FeeRecipient = TestItem.AddressC,
                            BaseFeePerGas = 0
                        },
                    Calls = [transactionForRpc2]
                },
                new()
                {
                    BlockOverrides =
                        new BlockOverride
                        {
                            Number = 123,
                            GasLimit = 5_000_000,
                            FeeRecipient = TestItem.AddressC,
                            BaseFeePerGas = 0
                        },
                    Calls = new[] { transactionForRpc }
                }
            ],
            TraceTransfers = true,
            Validation = true
        };
    }

    public static Transaction GetTransferTxData(ulong nonce, IEthereumEcdsa ethereumEcdsa, PrivateKey from, Address to, UInt256 amount, TxType type = TxType.EIP1559)
    {
        Transaction tx = new()
        {
            Type = type,
            Value = amount,
            Nonce = nonce,
            GasLimit = 50_000,
            SenderAddress = from.Address,
            To = to,
            GasPrice = 20.GWei,
            DecodedMaxFeePerGas = type >= TxType.EIP1559 ? 20_000_000_000UL : 0UL
        };

        ethereumEcdsa.Sign(from, tx);
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    [Test]
    public async Task Test_eth_simulate_serialization()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        SimulatePayload<TransactionForRpc> payload = CreateSerializationPayload(chain);

        //Force persistence of head block in main chain
        chain.BlockTree.TryUpdateMainChain(chain.BlockFinder.Head!.Header, true, true, preloadedBlocks: [chain.BlockFinder.Head!]);
        chain.BlockTree.UpdateHeadBlock(chain.BlockFinder.Head!.Hash!);

        //will mock our GetCachedCodeInfo function - it shall be called 3 times if redirect is working, 2 times if not
        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, chain.RpcConfig, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> data = result.Data;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.EqualTo(true), result.Result.ToString());
            Assert.That(data, Has.Count.EqualTo(7));
        }

        SimulateBlockResult<SimulateCallResult> blockResult = data.Last();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blockResult.Calls.Select(static c => c.Status), Is.EqualTo(new[] { (ulong)ResultType.Success, (ulong)ResultType.Success }));
            Assert.That(blockResult.Calls.All(static c => c.MaxUsedGas.HasValue && c.GasUsed.HasValue && c.MaxUsedGas.Value >= c.GasUsed.Value), Is.True);
        }

    }


    [Test]
    public async Task Test_eth_simulateV1_empty_blockStateCalls_returns_error()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [] };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(result.Result.Error, Is.EqualTo(SimulateErrorMessages.EmptyBlockStateCalls));
        }
    }

    [TestCase(true, SimulateErrorMessages.NullBlock)]
    [TestCase(false, SimulateErrorMessages.NullCall)]
    public async Task Simulate_executor_rejects_null_entries_built_in_code(bool nullBlock, string expectedError)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = nullBlock ? [null!] : [new BlockStateCall<TransactionForRpc> { Calls = [null!] }]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(result.Result.Error, Is.EqualTo(expectedError));
        }
    }

    [Test]
    public async Task Simulate_uses_the_default_zero_address_for_an_omitted_withdrawal_address()
    {
        const string PayloadJson = """{"blockStateCalls":[{"blockOverrides":{"withdrawals":[{"index":"0x0","validatorIndex":"0x0","amount":"0x1"}]},"calls":[]}]}""";
        SimulatePayload<TransactionForRpc> payload = new EthereumJsonSerializer().Deserialize<SimulatePayload<TransactionForRpc>>(PayloadJson)
            ?? throw new AssertionException("Expected a simulate payload.");
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance);

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.ToString());
        Withdrawal withdrawal = result.Data.Single().Withdrawals?.Single() ?? throw new AssertionException("Expected a withdrawal.");
        Assert.That(withdrawal.Address, Is.EqualTo(Address.Zero));
    }

    [Test]
    public async Task Simulate_rejects_null_withdrawals(
        [Values("null", """{"index":"0x0","validatorIndex":"0x0","address":null,"amount":"0x1"}""",
            """{"index":"0x0","validatorIndex":"0x0","address":"0x00000000000000000000000000000000000000aa","amount":"0x1"},null""")] string withdrawal,
        [Values] bool cancun)
    {
        string payloadJson = $$"""{"blockStateCalls":[{"blockOverrides":{"withdrawals":[{{withdrawal}}]},"calls":[]}]}""";
        SimulatePayload<TransactionForRpc> payload = new EthereumJsonSerializer().Deserialize<SimulatePayload<TransactionForRpc>>(payloadJson)!;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(cancun ? Cancun.Instance : London.Instance);

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
            Assert.That(result.Result.Error, Is.EqualTo(SimulateErrorMessages.NullWithdrawal));
        }
    }

    [TestCase(3, 2, "too many calls: 4 > 3", TestName = "Test_eth_simulateV1_total_calls_above_cap_returns_error")]
    [TestCase(4, 1, "too many calls in block: 2 > 1", TestName = "Test_eth_simulateV1_block_calls_above_cap_returns_error")]
    [TestCase(4, 2, null, TestName = "Test_eth_simulateV1_calls_at_caps_are_accepted")]
    public async Task Test_eth_simulateV1_calls_are_limited(long callsCap, long callsPerBlockCap, string? expectedError)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new() { Calls = [TransferForRpc(nonceA), TransferForRpc(nonceA + 1)] },
                new() { Calls = [TransferForRpc(nonceA + 2), TransferForRpc(nonceA + 3)] }
            ]
        };

        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder,
            new JsonRpcConfig { MaxSimulateCallsCap = callsCap, MaxSimulateCallsPerBlockCap = callsPerBlockCap, Timeout = -1 },
            chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.EqualTo(expectedError is null), result.Result.ToString());
            Assert.That(result.Result.Error, Is.EqualTo(expectedError));
            Assert.That(result.ErrorCode == ErrorCodes.ClientLimitExceededError, Is.EqualTo(expectedError is not null));
        }

        static TransactionForRpc TransferForRpc(ulong nonce) => new LegacyTransactionForRpc
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Nonce = nonce,
            Gas = 21_000,
            GasPrice = 0
        };
    }

    [TestCase(new[] { 5001 }, "too many calls in block: 5001 > 5000", TestName = "Test_eth_simulateV1_null_block_calls_cap_uses_the_default")]
    [TestCase(new[] { 5000, 5000, 1 }, "too many calls: 10001 > 10000", TestName = "Test_eth_simulateV1_null_total_calls_cap_uses_the_default")]
    public async Task Test_eth_simulateV1_null_calls_caps_use_the_defaults(int[] callsPerBlock, string expectedError)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = [.. callsPerBlock.Select(static count => new BlockStateCall<TransactionForRpc>
            {
                Calls = [.. Enumerable.Range(0, count).Select(static _ => (TransactionForRpc)new LegacyTransactionForRpc
                {
                    From = TestItem.AddressA,
                    To = TestItem.AddressB,
                    Gas = 21_000,
                    GasPrice = 0
                })]
            })]
        };

        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder,
            new JsonRpcConfig { MaxSimulateCallsCap = null, MaxSimulateCallsPerBlockCap = null, Timeout = -1 },
            chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ClientLimitExceededError));
            Assert.That(result.Result.Error, Is.EqualTo(expectedError));
        }
    }

    [TestCase((ulong)long.MaxValue + 1, ErrorCodes.ClientLimitExceededError, TestName = "Test_eth_simulateV1_gas_limit_above_long_max_is_a_client_limit")]
    [TestCase((ulong)long.MaxValue, null, TestName = "Test_eth_simulateV1_gas_limit_at_long_max_is_accepted")]
    public async Task Test_eth_simulateV1_gas_limit_override_cap(ulong gasLimit, int? expectedErrorCode)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = [new() { BlockOverrides = new BlockOverride { GasLimit = gasLimit }, Calls = [] }]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.EqualTo(expectedErrorCode is null), result.Result.ToString());
            Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode ?? 0));
        }
    }

    [Test]
    public async Task Test_eth_simulateV1_gap_expansion_exceeding_cap_returns_error()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new() { BlockOverrides = new BlockOverride { Number = checked(chain.Bridge.HeadBlock!.Number + 130) }, Calls = [] },
                new() { BlockOverrides = new BlockOverride { Number = checked(chain.Bridge.HeadBlock.Number + 260) }, Calls = [] }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ClientLimitExceededError));
        }
    }

    [TestCase(false, TestName = "Test_eth_simulateV1_default_time_after_max_time_is_rejected")]
    [TestCase(true, TestName = "Test_eth_simulateV1_gap_fill_time_after_max_time_is_rejected")]
    public async Task Test_eth_simulateV1_default_time_overflow_is_rejected(bool fillGap)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new() { BlockOverrides = new BlockOverride { Time = ulong.MaxValue }, Calls = [] },
                new()
                {
                    BlockOverrides = fillGap ? new BlockOverride { Number = checked(chain.Bridge.HeadBlock!.Number + 3) } : null,
                    Calls = []
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.False);
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.BlockTimestampNotIncreased));
        }
    }

    [Test]
    public async Task Test_eth_simulateV1_block_time_override_crossing_a_fork_uses_the_post_fork_spec()
    {
        const ulong shanghaiTimestamp = 2_000_000_000;
        CustomSpecProvider specProvider = new(
            ((ForkActivation)0, Paris.Instance),
            (ForkActivation.TimestampOnly(shanghaiTimestamp), Shanghai.Instance));
        specProvider.UpdateMergeTransitionInfo(0, 0);

        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new GenesisOnlyRpcBlockchain()).Build(specProvider);
        Assert.That(chain.BlockFinder.Head!.Header.Timestamp, Is.LessThan(shanghaiTimestamp));

        Address contract = new("0xc200000000000000000000000000000000000000");
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { Time = shanghaiTimestamp },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { contract, new AccountOverride { Code = Bytes.FromHexString("0x5f00") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = contract, Gas = 100_000, GasPrice = 0 }
                    ]
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.ToString());
        SimulateCallResult callResult = result.Data.First().Calls.First();
        Assert.That(callResult.Status, Is.EqualTo((ulong)ResultType.Success), callResult.Error?.Message);
    }

    private static IEnumerable<TestCaseData> SerializedBeaconRootCases()
    {
        foreach (IReleaseSpec spec in new IReleaseSpec[] { Paris.Instance, Shanghai.Instance, Cancun.Instance, Amsterdam.Instance })
        {
            foreach ((string name, string json, Hash256 root) in new[]
            {
                ("nonnull", $"{{\"beaconRoot\":\"{TestItem.KeccakA}\"}}", TestItem.KeccakA),
                ("null", "{\"beaconRoot\":null}", Hash256.Zero),
                ("case_null", "{\"BEACONROOT\":null}", Hash256.Zero),
                ("escaped_null", "{\"bea\\u0063onRoot\":null}", Hash256.Zero),
                ("case_nonnull", $"{{\"BEACONROOT\":\"{TestItem.KeccakA}\"}}", TestItem.KeccakA),
                ("escaped_nonnull", $"{{\"bea\\u0063onRoot\":\"{TestItem.KeccakA}\"}}", TestItem.KeccakA),
                ("omitted", "{}", Hash256.Zero),
                ("zero", $"{{\"beaconRoot\":\"{Hash256.Zero}\"}}", Hash256.Zero)
            })
                yield return new TestCaseData(spec, json, spec.IsBeaconBlockRootAvailable ? root : null)
                    .SetName($"Simulate_serialized_beacon_root_{spec.Name}_{name}");
        }
    }

    [TestCaseSource(nameof(SerializedBeaconRootCases))]
    public async Task Simulate_serialized_beacon_root(IReleaseSpec spec, string overrideJson, Hash256? expectedRoot)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new GenesisOnlyRpcBlockchain()).Build(new TestSpecProvider(spec));
        ulong timestamp = chain.BlockFinder.Head!.Timestamp + 12;
        string call = $"\"calls\":[{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{Eip4788Constants.BeaconRootsAddress}\",\"gas\":\"0x186a0\",\"gasPrice\":\"0x0\",\"input\":\"{new UInt256(timestamp).ToBigEndian().ToHexString(true)}\"}}]";
        string state = $"\"stateOverrides\":{{\"{Eip4788Constants.BeaconRootsAddress}\":{{\"code\":\"{Eip4788TestConstants.Code.ToHexString(true)}\"}}}}";
        JsonElement block = await Simulate(overrideJson);
        JsonElement baseline = await Simulate("{}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.TryGetProperty("parentBeaconBlockRoot", out JsonElement root), Is.EqualTo(spec.IsBeaconBlockRootAvailable));
            if (spec.IsBeaconBlockRootAvailable)
            {
                Assert.That(root.GetString(), Is.EqualTo(expectedRoot!.ToString()));
                JsonElement result = block.GetProperty("calls")[0];
                Assert.That(result.GetProperty("status").GetString(), Is.EqualTo("0x1"), "system call precedes transaction");
                Assert.That(result.GetProperty("returnData").GetString(), Is.EqualTo(expectedRoot.ToString()), "EIP-4788 storage");
            }
            Assert.That(block.GetProperty("hash").GetString() == baseline.GetProperty("hash").GetString(),
                Is.EqualTo(expectedRoot is null || expectedRoot == Hash256.Zero), "only an effective nonzero beacon root changes the block hash");
        }

        async Task<JsonElement> Simulate(string json)
        {
            string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson($"{{\"blockOverrides\":{json},{state},{call}}}"), "latest");
            using JsonDocument document = JsonDocument.Parse(response);
            Assert.That(ErrorCode(response), Is.Null, response);
            return document.RootElement.GetProperty("result")[0].Clone();
        }
    }

    private static IEnumerable<TestCaseData> CanonicalHeaderEncodingCases()
    {
        foreach (IReleaseSpec spec in new IReleaseSpec[] { Berlin.Instance, London.Instance, Paris.Instance })
            yield return new TestCaseData(spec).SetName($"Simulated_header_matches_the_canonical_encoding_{spec.Name}");
    }

    /// <summary>
    /// Without validation a simulated block has a zero base fee. EIP-1559 puts the base fee in every header from London,
    /// so <c>hash</c> and <c>size</c> must count it before Shanghai too, where no later field follows it. Later simulated
    /// blocks must see the same hash: the next block as its parent hash, the one after it through BLOCKHASH, which reads
    /// the simulated chain.
    /// </summary>
    [TestCaseSource(nameof(CanonicalHeaderEncodingCases))]
    public async Task Simulated_header_matches_the_canonical_encoding(IReleaseSpec spec)
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new GenesisOnlyRpcBlockchain()).Build(new TestSpecProvider(spec));
        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson("{\"calls\":[]},{\"calls\":[]}," + GrandparentHashReader), "latest");
        Assert.That(ErrorCode(response), Is.Null, response);
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement block = document.RootElement.GetProperty("result")[0];
        JsonElement child = document.RootElement.GetProperty("result")[1];
        JsonElement grandchild = document.RootElement.GetProperty("result")[2];
        byte[] header = EncodeHeader(block, spec);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.TryGetProperty("baseFeePerGas", out JsonElement baseFee) ? baseFee.GetString() : null,
                Is.EqualTo(spec.IsEip1559Enabled ? "0x0" : null));
            Assert.That(block.GetProperty("hash").GetString(), Is.EqualTo(Keccak.Compute(header).ToString()));
            // The block is [header, transactions, uncles], both lists empty.
            Assert.That(Quantity(block, "size"), Is.EqualTo((ulong)Rlp.LengthOfSequence(header.Length + 2)));
            Assert.That(child.GetProperty("parentHash").GetString(), Is.EqualTo(block.GetProperty("hash").GetString()));
            Assert.That(grandchild.GetProperty("calls")[0].GetProperty("returnData").GetString(), Is.EqualTo(block.GetProperty("hash").GetString()));
            Assert.That(grandchild.GetProperty("calls")[0].GetProperty("logs")[0].GetProperty("blockHash").GetString(), Is.EqualTo(grandchild.GetProperty("hash").GetString()));
        }
    }

    // NUMBER PUSH1 2 SWAP1 SUB BLOCKHASH PUSH1 0 MSTORE PUSH1 32 PUSH1 0 LOG0 PUSH1 32 PUSH1 0 RETURN: logs and returns the hash of the block two back.
    private const string GrandparentHashReader = "{\"stateOverrides\":{\"0xc100000000000000000000000000000000000000\":{\"code\":\"0x43600290034060005260206000a060206000f3\"}}," + Calls + "}";

    /// <summary>Encodes the header that a block in a simulation response describes, for a fork up to Paris.</summary>
    private static byte[] EncodeHeader(JsonElement block, IReleaseSpec spec)
    {
        List<byte[]> fields =
        [
            Rlp.Encode(new Hash256(block.GetProperty("parentHash").GetString()!)),
            Rlp.Encode(new Hash256(block.GetProperty("sha3Uncles").GetString()!)),
            Rlp.Encode(Bytes.FromHexString(block.GetProperty("miner").GetString()!)),
            Rlp.Encode(new Hash256(block.GetProperty("stateRoot").GetString()!)),
            Rlp.Encode(new Hash256(block.GetProperty("transactionsRoot").GetString()!)),
            Rlp.Encode(new Hash256(block.GetProperty("receiptsRoot").GetString()!)),
            Rlp.Encode(Bytes.FromHexString(block.GetProperty("logsBloom").GetString()!)),
            Rlp.Encode(Quantity(block, "difficulty")),
            Rlp.Encode(Quantity(block, "number")),
            Rlp.Encode(Quantity(block, "gasLimit")),
            Rlp.Encode(Quantity(block, "gasUsed")),
            Rlp.Encode(Quantity(block, "timestamp")),
            Rlp.Encode(Bytes.FromHexString(block.GetProperty("extraData").GetString()!)),
            Rlp.Encode(new Hash256(block.GetProperty("mixHash").GetString()!)),
            Rlp.Encode(Bytes.FromHexString(block.GetProperty("nonce").GetString()!)),
        ];
        if (spec.IsEip1559Enabled) fields.Add(Rlp.Encode(Quantity(block, "baseFeePerGas")));
        return RlpTestHelper.EncodeSequence([.. fields]);
    }

    private static ulong Quantity(JsonElement block, string name) => Convert.ToUInt64(block.GetProperty(name).GetString(), 16);

    /// <summary>
    /// A flat state served from history has the base block's values and root, but not the trie needed to compute a new
    /// root after state writes. The returned root also determines the block's hash, the next block's parent hash and BLOCKHASH.
    /// </summary>
    [Test]
    public async Task Simulated_state_root_is_zero_only_over_state_without_trie(
        [Values("eth_simulateV1", "debug_simulateV1", "trace_simulateV1")] string method, [Values] bool withoutTrie,
        [Values("Berlin", "London", "Paris")] string fork)
    {
        bool postMerge = fork == "Paris";
        IReleaseSpec spec = postMerge ? Paris.Instance : fork == "London" ? London.Instance : Berlin.Instance;
        await using IContainer container = CreateFlatSimulationContainer(spec);
        (Block old, Block head) = SetUpFlatSimulationBlocks(container, postMerge);
        Block baseBlock = withoutTrie ? old : head;
        Assert.That(container.Resolve<IWorldStateManager>().GlobalStateReader.HasStateForBlock(baseBlock.Header), Is.True, "precondition: the base state is readable");

        Address funded = new("0xc200000000000000000000000000000000000000");
        const string empty = "{\"calls\":[]}";
        // Paris has neither mining rewards nor system writes here: only the third block changes state.
        JsonElement payload = SimulatePayloadJson(postMerge
            ? $"{empty},{empty},{GrandparentHashReader},{empty}"
            : $"{{\"stateOverrides\":{{\"{funded}\":{{\"balance\":\"0x1\"}}}},\"calls\":[]}},{{{Calls}}},{GrandparentHashReader}");
        string number = $"0x{baseBlock.Number:x}";
        string response = await (method switch
        {
            "debug_simulateV1" => RpcTest.TestSerializedRequest(container.Resolve<IRpcModuleFactory<IDebugRpcModule>>().Create(), method, payload, number),
            "trace_simulateV1" => RpcTest.TestSerializedRequest(container.Resolve<IRpcModuleFactory<ITraceRpcModule>>().Create(), method, payload, number, new[] { "trace" }),
            _ => RpcTest.TestSerializedRequest(container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create(), method, payload, number),
        });

        Assert.That(ErrorCode(response), Is.Null, response);
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement[] blocks = [.. document.RootElement.GetProperty("result").EnumerateArray()];
        string[] roots = [.. blocks.Select(static block => block.GetProperty("stateRoot").GetString()!)];
        using (Assert.EnterMultipleScope())
        {
            if (postMerge)
            {
                Assert.That(roots[..2], Is.All.EqualTo(baseBlock.StateRoot!.ToString()), "the first two blocks preserve the base state");
                if (withoutTrie)
                    Assert.That(roots[2..], Is.All.EqualTo(Keccak.Zero.ToString()), "after the first write the root stays unknown");
                else
                {
                    Assert.That(roots[2], Is.Not.EqualTo(roots[1]).And.Not.EqualTo(Keccak.Zero.ToString()));
                    Assert.That(roots[3], Is.EqualTo(roots[2]), "the last block preserves the new state");
                }
            }
            else if (withoutTrie)
            {
                Assert.That(roots, Is.All.EqualTo(Keccak.Zero.ToString()), "each block changes state without a trie");
            }
            else
            {
                StateTree fundedOnly = new();
                fundedOnly.Set(funded, new Account(UInt256.One));
                fundedOnly.UpdateRootHash();
                Assert.That(roots[0], Is.EqualTo(fundedOnly.RootHash.ToString()), "the root of the base state with the override");
                Assert.That(roots, Is.Unique.And.None.EqualTo(Keccak.Zero.ToString()), "every block changes the state");
            }

            Assert.That(blocks[0].GetProperty("parentHash").GetString(), Is.EqualTo(baseBlock.Hash!.ToString()));
            for (int i = 0; i < blocks.Length; i++)
            {
                Assert.That(blocks[i].GetProperty("hash").GetString(), Is.EqualTo(Keccak.Compute(EncodeHeader(blocks[i], spec)).ToString()), $"hash of block {i}");
                if (i > 0) Assert.That(blocks[i].GetProperty("parentHash").GetString(), Is.EqualTo(blocks[i - 1].GetProperty("hash").GetString()), $"parent of block {i}");
            }

            // The call in the last block returns what BLOCKHASH gives for the first: as returnData, returnValue or output.
            Assert.That(blocks[2].GetRawText(), Does.Contain(blocks[0].GetProperty("hash").GetString()![2..]), "BLOCKHASH of the first simulated block");
            if (method == "eth_simulateV1")
            {
                JsonElement call = blocks[2].GetProperty("calls")[0];
                Assert.That(call.GetProperty("status").GetString(), Is.EqualTo("0x1"));
                Assert.That(call.GetProperty("logs")[0].GetProperty("blockHash").GetString(), Is.EqualTo(blocks[2].GetProperty("hash").GetString()));
            }
        }
    }

    [TestCase(0, "state", -1, false, false)]
    [TestCase(1, "state", -1, false, true)]
    [TestCase(0, "state", 1, false, true)]
    [TestCase(1, "state", 1, false, false)]
    [TestCase(1, "state", 1, true, true)]
    [TestCase(1, "state", 2, false, true)]
    [TestCase(1, "state", 0, false, true)]
    [TestCase(0, "stateDiff", 0, false, false)]
    [TestCase(1, "stateDiff", 1, false, false)]
    [TestCase(1, "stateDiff", 0, false, true)]
    [TestCase(1, "stateDiff", 2, false, true)]
    [TestCase(0, "balance", 1, false, false)]
    [TestCase(0, "balance", 2, false, true)]
    public async Task Historical_simulation_keeps_root_for_no_op_overrides(int originalSlot, string field, int value, bool hasSecondSlot, bool changedState)
    {
        await using IContainer container = CreateFlatSimulationContainer(Paris.Instance);
        (Block historical, _) = SetUpFlatSimulationBlocks(container, postMerge: true);
        Address address = TestItem.AddressA;
        UInt256 secondIndex = new(2);
        byte secondValue = hasSecondSlot ? (byte)3 : (byte)0;
        HistoryRowFormat rowFormat = container.Resolve<HistoryRowFormat>();
        IColumnsDb<FlatHistoryColumns> columns = container.Resolve<IColumnsDb<FlatHistoryColumns>>();
        ValueHash256 accountPath = address.ToAccountPath;
        StorageTree storageTree = new(NullTrieStore.Instance, LimboLogs.Instance);
        SeedSlot(UInt256.One, (byte)originalSlot);
        SeedSlot(secondIndex, secondValue);
        storageTree.UpdateRootHash();
        Account account = new(1, UInt256.One, storageTree.RootHash, Keccak.OfAnEmptyString);
        byte[] key = new byte[HistoryKeyLayout.AccountKeyLength + sizeof(ulong)];
        accountPath.Bytes.CopyTo(key);
        rowFormat.EncodeSuffixBlock(key.AsSpan(HistoryKeyLayout.AccountKeyLength), historical.Number);
        columns.GetColumnDb(FlatHistoryColumns.AccountHistory).Set(key, AccountDecoder.Slim.Encode(account));

        IStateReader reader = container.Resolve<IWorldStateManager>().GlobalStateReader;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.TryGetAccount(historical.Header, address, out AccountStruct stored) ? stored.StorageRoot : (ValueHash256?)null,
                Is.EqualTo(storageTree.RootHash.ValueHash256));
            reader.GetStorage(historical.Header, address, UInt256.One, out UInt256 storedSlot);
            Assert.That(storedSlot, Is.EqualTo(new UInt256((ulong)originalSlot)));
            reader.GetStorage(historical.Header, address, secondIndex, out UInt256 storedSecondSlot);
            Assert.That(storedSecondSlot, Is.EqualTo(new UInt256(secondValue)));
        }

        const string empty = "{\"calls\":[]}";
        const string slot = "0x0000000000000000000000000000000000000000000000000000000000000001";
        string overrideValue = field == "balance" ? $"\"0x{value:x}\"" : value < 0 ? "{}" : $"{{\"{slot}\":\"0x{value:x64}\"}}";
        string overridden = $"{{\"stateOverrides\":{{\"{address}\":{{\"{field}\":{overrideValue}}}}},\"calls\":[]}}";
        IEthRpcModule rpc = container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        string blockNumber = $"0x{historical.Number:x}";
        using JsonDocument baseline = await Simulate($"{empty},{empty}");
        using JsonDocument simulation = await Simulate($"{overridden},{empty}");
        JsonElement expected = baseline.RootElement.GetProperty("result");
        JsonElement actual = simulation.RootElement.GetProperty("result");
        for (int i = 0; i < 2; i++)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual[i].GetProperty("stateRoot").GetString(),
                    Is.EqualTo((changedState ? Keccak.Zero : historical.StateRoot!).ToString()));
                Assert.That(actual[i].GetProperty("hash").GetString() == expected[i].GetProperty("hash").GetString(),
                    Is.EqualTo(!changedState));
            }
        }

        void SeedSlot(in UInt256 index, byte slotValue)
        {
            if (slotValue == 0) return;
            // History stores [4B address path | hashed slot | remaining 16B address key | block suffix].
            byte[] storageKey = new byte[HistoryKeyLayout.Storage.FlatKeyLength + sizeof(ulong)];
            accountPath.Bytes[..4].CopyTo(storageKey);
            ValueHash256 slotHash = ValueKeccak.Zero;
            StorageTree.ComputeKeyWithLookup(index, ref slotHash);
            slotHash.Bytes.CopyTo(storageKey.AsSpan(4));
            accountPath.Bytes[4..HistoryKeyLayout.ScopeKeyLength].CopyTo(storageKey.AsSpan(4 + Hash256.Size));
            rowFormat.EncodeSuffixBlock(storageKey.AsSpan(HistoryKeyLayout.Storage.FlatKeyLength), historical.Number);
            byte[] valueBytes = [slotValue];
            columns.GetColumnDb(FlatHistoryColumns.StorageHistory).Set(storageKey, valueBytes);
            storageTree.Set(index, valueBytes);
        }

        async Task<JsonDocument> Simulate(string blockCalls)
        {
            string response = await RpcTest.TestSerializedRequest(rpc, "eth_simulateV1", SimulatePayloadJson(blockCalls), blockNumber);
            Assert.That(ErrorCode(response), Is.Null, response);
            return JsonDocument.Parse(response);
        }
    }

    [Test]
    public async Task Historical_simulation_requires_unretained_storage_only_when_execution_reads_it([Values] bool overrideSlot)
    {
        await using IContainer container = CreateFlatSimulationContainer(Paris.Instance, windowed: true);
        (Block historical, Block head) = SetUpFlatSimulationBlocks(container, postMerge: true);
        Address address = TestItem.AddressA;
        HistoryRowFormat rowFormat = container.Resolve<HistoryRowFormat>();
        IColumnsDb<FlatHistoryColumns> columns = container.Resolve<IColumnsDb<FlatHistoryColumns>>();

        // The account existed before the clear at head. An over-cap clear records the account and clear
        // but omits per-slot pre-values, so the slot can't be read from the retained base.
        byte[] key = new byte[HistoryKeyLayout.AccountKeyLength + sizeof(ulong)];
        address.ToAccountPath.Bytes.CopyTo(key);
        rowFormat.EncodeSuffixBlock(key.AsSpan(HistoryKeyLayout.AccountKeyLength), head.Number);
        columns.GetColumnDb(FlatHistoryColumns.AccountHistory).Set(key,
            AccountDecoder.Slim.Encode(new Account(1, UInt256.One, TestItem.KeccakA, Keccak.OfAnEmptyString)));
        BinaryPrimitives.WriteUInt64BigEndian(key.AsSpan(HistoryKeyLayout.AccountKeyLength), head.Number);
        columns.GetColumnDb(FlatHistoryColumns.StorageClears).PutSpan(key, "poisoned"u8);

        // Apply the blind write in its own block so a code change cannot short-circuit the root comparison.
        string firstBlock = overrideSlot
            ? $"{{\"stateOverrides\":{{\"{address}\":{{\"stateDiff\":{{\"{Hash256.Zero}\":\"0x{42:x64}\"}}}}}},\"calls\":[]}}"
            : "{\"calls\":[]}";
        // PUSH1 0 SLOAD PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        string secondBlock = $"{{\"stateOverrides\":{{\"{address}\":{{\"code\":\"0x60005460005260206000f3\"}}}},\"calls\":[{{\"to\":\"{address}\"}}]}}";
        IEthRpcModule rpc = container.Resolve<IRpcModuleFactory<IEthRpcModule>>().Create();
        string response = await RpcTest.TestSerializedRequest(rpc, "eth_simulateV1",
            SimulatePayloadJson($"{firstBlock},{secondBlock}"), $"0x{historical.Number:x}");

        if (!overrideSlot)
        {
            AssertError(response, ErrorCodes.InternalError, $"Historical state for block {historical.Number} is unavailable");
            return;
        }

        Assert.That(ErrorCode(response), Is.Null, response);
        using JsonDocument document = JsonDocument.Parse(response);
        JsonElement result = document.RootElement.GetProperty("result");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result[0].GetProperty("stateRoot").GetString(), Is.EqualTo(Keccak.Zero.ToString()));
            Assert.That(result[1].GetProperty("calls")[0].GetProperty("returnData").GetString(), Is.EqualTo($"0x{42:x64}"));
        }
    }

    private static IContainer CreateFlatSimulationContainer(IReleaseSpec spec, bool windowed = false) => new ContainerBuilder()
        .AddModule(new TestNethermindModule(new FlatDbConfig
        {
            Enabled = true,
            HistoryEnabled = true,
            Layout = FlatLayout.Flat,
            HistoryRetention = windowed ? HistoryRetentionMode.Rolling : HistoryRetentionMode.None,
            HistoryRetentionBlocks = windowed ? 100UL : 0UL,
        }))
        .AddSingleton<ISpecProvider>(new TestSpecProvider(spec))
        .Build();

    private static (Block Historical, Block Head) SetUpFlatSimulationBlocks(IContainer container, bool postMerge)
    {
        container.Resolve<IBlockProcessingPauseControl>().Pause();
        IBlockTree blockTree = container.Resolve<IBlockTree>();
        Block genesis = Build.A.Block.WithNumber(0).TestObject;
        // History serves the old block. The head is the persisted state: no accounts, and the trie of none.
        BlockBuilder oldBuilder = Build.A.Block.WithParent(genesis).WithStateRoot(TestItem.KeccakB);
        Block old = (postMerge ? oldBuilder.WithDifficulty(UInt256.Zero) : oldBuilder).TestObject;
        BlockBuilder headBuilder = Build.A.Block.WithParent(old).WithStateRoot(Keccak.EmptyTreeHash);
        Block head = (postMerge ? headBuilder.WithDifficulty(UInt256.Zero) : headBuilder).TestObject;
        foreach (Block block in new[] { genesis, old, head })
        {
            blockTree.SuggestBlock(block);
            blockTree.TryUpdateMainChain(block.Header, wereProcessed: true, forceUpdateHeadBlock: true, block);
        }

        container.Resolve<IPersistence>().CreateWriteBatch(StateId.PreGenesis, new StateId(head.Header)).Dispose();
        byte format = container.Resolve<HistoryRowFormat>().FormatVersion;
        using (IColumnsWriteBatch<FlatHistoryColumns> batch = container.Resolve<IColumnsDb<FlatHistoryColumns>>().StartWriteBatch())
        {
            HistoryAvailability.MarkBlock(batch.GetColumnBatch(FlatHistoryColumns.AvailableBlocks), old.Number, old.StateRoot!, format);
        }
        container.Resolve<HistoryAvailability>().PublishWatermark(head.Number, format);
        return (old, head);
    }

    [Test]
    public async Task Simulate_rejects_invalid_beacon_root_overrides(
        [Values("{\"beaconRoot\":\"0x01\"}", "{\"beaconRoot\":true}", "{\"beaconRoot\":null,\"BEACONROOT\":null}")] string overrideJson)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        string response = await chain.TestEthRpc("eth_simulateV1", SimulatePayloadJson($"{{\"blockOverrides\":{overrideJson},{Calls}}}"), "latest");
        Assert.That(ErrorCode(response), Is.EqualTo(ErrorCodes.InvalidParams), response);
    }

    private static IEnumerable<TestCaseData> SimulationOverrideCases()
    {
        foreach ((IReleaseSpec spec, IReleaseSpec? previousSpec) in new (IReleaseSpec, IReleaseSpec?)[]
        {
            (Paris.Instance, null), (Shanghai.Instance, Paris.Instance),
            (Cancun.Instance, Shanghai.Instance), (Amsterdam.Instance, Osaka.Instance)
        })
        {
            foreach ((string name, string json, Hash256 root, bool hasWithdrawal) in new[]
            {
                ("nonempty", $"{{\"beaconRoot\":\"{TestItem.KeccakA}\",\"withdrawals\":[{{\"index\":\"0x0\",\"validatorIndex\":\"0x0\",\"address\":\"{TestItem.AddressD}\",\"amount\":\"0x7\"}}]}}", TestItem.KeccakA, spec.WithdrawalsEnabled),
                ("omitted", "{}", Hash256.Zero, false),
                ("null", "{\"beaconRoot\":null,\"withdrawals\":null}", Hash256.Zero, false),
                ("empty", $"{{\"beaconRoot\":\"{Hash256.Zero}\",\"withdrawals\":[]}}", Hash256.Zero, false)
            })
            {
                yield return new TestCaseData(spec, null, json, root, hasWithdrawal)
                    .SetName($"Simulation_consumes_beacon_root_and_withdrawals_{spec.Name}_{name}");
                if (previousSpec is not null)
                    yield return new TestCaseData(spec, previousSpec, json, root, hasWithdrawal)
                        .SetName($"Simulation_consumes_beacon_root_and_withdrawals_crossing_{spec.Name}_{name}");
            }
        }
    }

    [TestCaseSource(nameof(SimulationOverrideCases))]
    public async Task Simulation_consumes_beacon_root_and_withdrawals(
        IReleaseSpec spec, IReleaseSpec? previousSpec, string overrideJson, Hash256 expectedRoot, bool hasWithdrawal)
    {
        const ulong forkTimestamp = 2_000_000_000;
        ISpecProvider provider = new TestSpecProvider(spec);
        if (previousSpec is not null)
        {
            CustomSpecProvider crossingProvider = new(
                ((ForkActivation)0, previousSpec),
                (ForkActivation.TimestampOnly(forkTimestamp), spec));
            crossingProvider.UpdateMergeTransitionInfo(0, 0);
            provider = crossingProvider;
        }
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new GenesisOnlyRpcBlockchain()).Build(provider);
        Block canonicalHead = chain.BlockFinder.Head!;
        ulong timestamp = previousSpec is not null ? forkTimestamp : canonicalHead.Timestamp + 12;
        Address recipient = TestItem.AddressD;
        Address reader = TestItem.AddressC;
        Withdrawal withdrawal = new() { Index = 0, ValidatorIndex = 0, Address = recipient, AmountInGwei = 7 };
        BlockOverride overrides = new EthereumJsonSerializer().Deserialize<BlockOverride>(overrideJson)!;
        overrides.Time = timestamp;
        TransactionForRpc[] calls =
        [
            new LegacyTransactionForRpc { From = TestItem.AddressA, To = reader, Gas = 100_000, GasPrice = 0 },
            new LegacyTransactionForRpc { From = TestItem.AddressA, To = Eip4788Constants.BeaconRootsAddress, Gas = 100_000, GasPrice = 0, Input = new UInt256(timestamp).ToBigEndian() },
            new LegacyTransactionForRpc { From = TestItem.AddressA, To = Eip4788Constants.BeaconRootsAddress, Gas = 100_000, GasPrice = 0, Input = new UInt256(timestamp + 12).ToBigEndian() }
        ];
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = overrides,
                    StateOverrides = new()
                    {
                        [recipient] = new() { Balance = 0 },
                        [reader] = new() { Code = Bytes.FromHexString($"73{recipient.ToString()[2..]}3160005260206000f3") },
                        [Eip4788Constants.BeaconRootsAddress] = new() { Code = Eip4788TestConstants.Code }
                    },
                    Calls = calls
                },
                new() { BlockOverrides = new() { Time = timestamp + 12, BeaconRoot = TestItem.KeccakB }, Calls = calls }
            ]
        };
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.ToString());
        SimulateBlockResult<SimulateCallResult> first = result.Data[0];
        SimulateCallResult[] firstCalls = first.Calls.ToArray();
        SimulateCallResult[] nextCalls = result.Data[1].Calls.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ParentBeaconBlockRoot, Is.EqualTo(spec.IsBeaconBlockRootAvailable ? expectedRoot : null), "header root");
            Assert.That(first.Withdrawals?.Length, Is.EqualTo(spec.WithdrawalsEnabled ? (hasWithdrawal ? 1 : 0) : (int?)null), "block withdrawals");
            Assert.That(firstCalls[0].ReturnData, Is.EqualTo(UInt256.Zero.ToBigEndian()), "withdrawals follow transactions");
            Assert.That(nextCalls[0].ReturnData, Is.EqualTo(new UInt256(hasWithdrawal ? 7_000_000_000UL : 0UL).ToBigEndian()), "withdrawals fund next block");
            if (hasWithdrawal)
            {
                Withdrawal actual = first.Withdrawals![0];
                Assert.That((actual.Index, actual.ValidatorIndex, actual.Address, actual.AmountInGwei),
                    Is.EqualTo((withdrawal.Index, withdrawal.ValidatorIndex, withdrawal.Address, withdrawal.AmountInGwei)));
                Assert.That(first.WithdrawalsRoot, Is.EqualTo(WithdrawalTrie.CalculateRoot([withdrawal])));
            }
            if (spec.IsBeaconBlockRootAvailable)
            {
                Assert.That(firstCalls[1].Status, Is.EqualTo(1), "beacon root system call precedes transactions");
                Assert.That(firstCalls[1].ReturnData, Is.EqualTo(expectedRoot.BytesToArray()), "beacon root storage");
                Assert.That(nextCalls[1].ReturnData, Is.EqualTo(expectedRoot.BytesToArray()), "beacon root persists");
                Assert.That(nextCalls[2].Status, Is.EqualTo(1));
                Assert.That(nextCalls[2].ReturnData, Is.EqualTo(TestItem.KeccakB.BytesToArray()), "next block system update");
            }
            Assert.That(chain.BlockFinder.Head!.Hash, Is.EqualTo(canonicalHead.Hash));
            Assert.That(chain.ReadOnlyState.GetBalance(recipient), Is.EqualTo(UInt256.Zero));
        }

        AssertSimulationRequestIsolation(chain, payload, spec, recipient);
    }

    private static void AssertSimulationRequestIsolation(
        TestRpcBlockchain chain, SimulatePayload<TransactionForRpc> payload, IReleaseSpec spec, Address recipient)
    {
        payload.BlockStateCalls![0].StateOverrides!.Remove(recipient);
        payload.BlockStateCalls[0].BlockOverrides!.Withdrawals = null;
        payload.BlockStateCalls[0].BlockOverrides!.BeaconRoot = null;
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> isolated = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That(isolated.Result.ResultType, Is.EqualTo(Core.ResultType.Success), isolated.Result.ToString());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(isolated.Data[1].Calls.First().ReturnData, Is.EqualTo(UInt256.Zero.ToBigEndian()), "withdrawals do not leak across requests");
            if (spec.IsBeaconBlockRootAvailable)
                Assert.That(isolated.Data[0].Calls.ElementAt(1).ReturnData, Is.EqualTo(Hash256.Zero.BytesToArray()), "beacon roots do not leak across requests");
        }
    }

    private sealed class GenesisOnlyRpcBlockchain : TestRpcBlockchain
    {
        protected override Task AddBlocksOnStart() => Task.CompletedTask;
    }

    /// <summary>
    /// Genesis persisted, the block below still queued: a body is readable only through the store that queued
    /// its deferred write, so eth_simulateV1 must read through that store or silently build on an older parent.
    /// </summary>
    [Test]
    public async Task Test_eth_simulateV1_builds_on_requested_parent_while_its_body_write_is_pending()
    {
        PausedDeferredBlockDataWriter deferredWriter = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain
            .ForTest(new GenesisOnlyRpcBlockchain())
            .Build((builder) => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(London.Instance))
                .AddSingleton<IDeferredBlockDataWriter>(deferredWriter));

        deferredWriter.Drain();
        Block parent = await chain.AddBlock();

        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [new()] };

        SimulateBlockResult<SimulateCallResult> simulated =
            chain.EthRpcModule.eth_simulateV1(payload, new BlockParameter(parent.Number)).Data[0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(simulated.ParentHash, Is.EqualTo(parent.Hash));
            Assert.That(simulated.Number, Is.EqualTo(parent.Number + 1));
        }
    }

    /// <summary>
    /// A simulation based on a side-chain block hash builds on that block, not on the canonical block at its height.
    /// </summary>
    [Test]
    public async Task Test_eth_simulateV1_builds_on_a_side_chain_base_block()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Prague.Instance);
        Block canonical = chain.BlockTree.FindBlock(1)!;
        // Reuses the canonical block's state root so the side-chain block has state at its height.
        Block side = Build.A.Block.WithParent(chain.BlockTree.FindBlock(0)!).WithStateRoot(canonical.StateRoot!).WithExtraData([1]).TestObject;
        chain.BlockTree.SuggestBlock(side, BlockTreeSuggestOptions.ForceDontSetAsMain);
        Address contract = TestItem.AddressC;
        byte[] code = Prepare.EvmCode
            .PushData(side.Number)
            .Op(Instruction.BLOCKHASH)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride> { { contract, new AccountOverride { Code = code } } },
                    Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = contract, Gas = 100_000, GasPrice = UInt256.Zero }],
                },
            ],
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, new BlockParameter(side.Hash!));

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        SimulateBlockResult<SimulateCallResult> simulated = result.Data[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.BlockTree.Head!.Number, Is.GreaterThan(side.Number + 1));
            Assert.That(simulated.Number, Is.EqualTo(side.Number + 1));
            Assert.That(simulated.ParentHash, Is.EqualTo(side.Hash));
            Assert.That(new Hash256(simulated.Calls.Single().ReturnData!), Is.EqualTo(side.Hash));
        }
    }

    [Test]
    public async Task Test_eth_simulateV1_does_not_keep_execution_requests_of_simulated_blocks()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Prague.Instance);
        BlockRecordingSimulateTracer tracer = new(chain.SpecProvider);
        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [new(), new()] };

        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, chain.RpcConfig, chain.SpecProvider, new FixedTracerFactory(tracer));
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((bool)result.Result, Is.True, result.Result.ToString());
            Assert.That(tracer.Blocks, Has.Count.EqualTo(2));
            Assert.That(tracer.Blocks.Select(static block => block.ExecutionRequests), Is.All.Null, "simulated blocks are not kept with their execution requests");
        }
    }

    [Test]
    public async Task Test_eth_simulateV1_reuses_environment_after_real_head_advances()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        SimulatePayload<TransactionForRpc> firstPayload = new() { BlockStateCalls = [new()] };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> first =
            chain.EthRpcModule.eth_simulateV1(firstPayload, BlockParameter.Latest);
        Assert.That(first.Result.ResultType, Is.EqualTo(Core.ResultType.Success), first.Result.Error);

        Block previousHead = chain.BlockTree.Head!;
        Block realHead = await chain.AddBlock();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(realHead.Number, Is.EqualTo(previousHead.Number + 1));
            Assert.That(first.Data![0].Number, Is.EqualTo(realHead.Number));
            Assert.That(first.Data![0].Hash, Is.Not.EqualTo(realHead.Hash));
        }

        SimulatePayload<TransactionForRpc> secondPayload = new() { BlockStateCalls = [new()] };
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> second =
            chain.EthRpcModule.eth_simulateV1(secondPayload, BlockParameter.Latest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Result.ResultType, Is.EqualTo(Core.ResultType.Success), second.Result.Error);
            Assert.That(second.Data![0].ParentHash, Is.EqualTo(realHead.Hash));
            Assert.That(chain.BlockTree.Head!.Hash, Is.EqualTo(realHead.Hash));
        }
    }

    /// <summary>
    /// A node whose head is far below its best known level (e.g. snap sync once headers reach genesis) holds
    /// contiguous canonical levels above the head. Starting a simulation must not rewrite every one of them into
    /// the env's in-memory block info store, and the levels must not change the simulation result.
    /// </summary>
    [Test]
    public async Task Test_eth_simulateV1_does_not_rewrite_canonical_levels_above_head()
    {
        const int levelsAboveHead = 2_048;
        BlockInfosDbWithWriteCountingOverlays blockInfosDb = new();
        using TestRpcBlockchain chain = await TestRpcBlockchain
            .ForTest(new TestRpcBlockchain())
            .Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(London.Instance))
                .AddKeyedSingleton<IDb>(DbNames.BlockInfos, blockInfosDb));

        ulong headNumber = chain.BlockTree.Head!.Number;
        ChainLevelInfoRepository levels = new(blockInfosDb);
        for (ulong number = headNumber + 1; number <= headNumber + levelsAboveHead; number++)
        {
            levels.PersistLevel(number, new ChainLevelInfo(true, new BlockInfo(TestItem.KeccakA, UInt256.One)));
        }

        long writesBefore = blockInfosDb.OverlayWrites;
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> withLevelsAboveHead =
            chain.EthRpcModule.eth_simulateV1(CreateTransfersAcrossGapPayload(chain), BlockParameter.Latest);
        long overlayWrites = blockInfosDb.OverlayWrites - writesBefore;

        for (ulong number = headNumber + 1; number <= headNumber + levelsAboveHead; number++)
        {
            levels.Delete(number);
        }

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> withoutLevelsAboveHead =
            chain.EthRpcModule.eth_simulateV1(CreateTransfersAcrossGapPayload(chain), BlockParameter.Latest);

        EthereumJsonSerializer serializer = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(withLevelsAboveHead.Result.ResultType, Is.EqualTo(Core.ResultType.Success), withLevelsAboveHead.Result.Error);
            Assert.That(withLevelsAboveHead.Data, Has.Count.EqualTo(10));
            // Simulated levels and the overlay head are written; the levels above them are not.
            Assert.That(overlayWrites, Is.LessThan(64), "simulation rewrote the canonical levels above the head");
            Assert.That(serializer.Serialize(withLevelsAboveHead.Data), Is.EqualTo(serializer.Serialize(withoutLevelsAboveHead.Data)));
        }
    }

    private static SimulatePayload<TransactionForRpc> CreateTransfersAcrossGapPayload(TestRpcBlockchain chain)
    {
        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction first = GetTransferTxData(nonceA, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);
        Transaction second = GetTransferTxData(nonceA + 1, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1);

        return new()
        {
            BlockStateCalls =
            [
                new() { Calls = [ToRpcForInput(first)] },
                new()
                {
                    BlockOverrides = new BlockOverride { Number = chain.BlockTree.Head!.Number + 10 },
                    Calls = [ToRpcForInput(second)]
                }
            ]
        };
    }

    /// <summary>Counts writes into the in-memory stores of every read-only view created over this db.</summary>
    private sealed class BlockInfosDbWithWriteCountingOverlays : TestMemDb, IDb
    {
        private long _overlayWrites;

        public long OverlayWrites => Interlocked.Read(ref _overlayWrites);

        IReadOnlyDb IDb.CreateReadOnly(bool createInMemWriteStore) =>
            new WriteCountingReadOnlyDb(this, createInMemWriteStore, () => Interlocked.Increment(ref _overlayWrites));
    }

    private sealed class WriteCountingReadOnlyDb(IDb wrappedDb, bool createInMemWriteStore, Action onWrite)
        : ReadOnlyDb(wrappedDb, createInMemWriteStore), IWriteOnlyKeyValueStore
    {
        void IWriteOnlyKeyValueStore.Set(ReadOnlySpan<byte> key, byte[]? value, WriteFlags flags)
        {
            onWrite();
            Set(key, value, flags);
        }

        void IWriteOnlyKeyValueStore.PutSpan(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value, WriteFlags flags)
        {
            onWrite();
            PutSpan(key, value, flags);
        }
    }

    private sealed class PausedDeferredBlockDataWriter : IDeferredBlockDataWriter
    {
        private readonly List<Action> _queued = [];

        public bool Enabled => true;

        public void Enqueue(Action work)
        {
            lock (_queued) _queued.Add(work);
        }

        public void Drain()
        {
            Action[] pending;
            lock (_queued)
            {
                pending = [.. _queued];
                _queued.Clear();
            }

            foreach (Action work in pending) work();
        }

        public ValueTask DisposeAsync()
        {
            Drain();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>
    ///     This test verifies that a temporary forked blockchain can make transactions, blocks and report on them
    ///     We test on blocks before current head and after it,
    ///     Note that if we get blocks before head we set simulation start state to one of that first block
    /// </summary>
    [Test]
    public async Task Test_eth_simulate_eth_moved()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction txMainnetAtoB = GetTransferTxData(nonceA, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1, type: TxType.Legacy);

        SimulatePayload<TransactionForRpc> payload = CreateEthMovedPayload(chain, nonceA);

        //Test that transfer tx works on mainchain
        UInt256 before = chain.ReadOnlyState.GetBalance(TestItem.AddressA);
        await chain.AddBlock(txMainnetAtoB);
        UInt256 after = chain.ReadOnlyState.GetBalance(TestItem.AddressA);
        Assert.That(after, Is.LessThan(before));

        chain.Bridge.GetReceipt(txMainnetAtoB.Hash!);

        //Force persistence of head block in main chain
        chain.BlockTree.TryUpdateMainChain(chain.BlockFinder.Head!.Header, true, true, preloadedBlocks: [chain.BlockFinder.Head!]);
        chain.BlockTree.UpdateHeadBlock(chain.BlockFinder.Head!.Hash!);

        //will mock our GetCachedCodeInfo function - it shall be called 3 times if redirect is working, 2 times if not
        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, chain.RpcConfig, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            executor.Execute(payload, BlockParameter.Latest);
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> data = result.Data;

        Assert.That(data.Count, Is.EqualTo(9));

        SimulateBlockResult<SimulateCallResult> blockResult = data[0];
        Assert.That(blockResult.Calls.Count, Is.EqualTo(2));
        blockResult = data.Last();
        Assert.That(blockResult.Calls.Count, Is.EqualTo(2));
    }

    /// <summary>
    ///     This test verifies that a temporary forked blockchain can make transactions, blocks and report on them
    /// </summary>
    [Test]
    public async Task Test_eth_simulate_transactions_forced_fail()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);

        Transaction txMainnetAtoB =
            GetTransferTxData(nonceA, chain.EthereumEcdsa, TestItem.PrivateKeyA, TestItem.AddressB, 1, type: TxType.Legacy);

        SimulatePayload<TransactionForRpc> payload = CreateTransactionsForcedFail(chain, nonceA);

        //Test that transfer tx works on mainchain
        UInt256 before = chain.ReadOnlyState.GetBalance(TestItem.AddressA);
        await chain.AddBlock(txMainnetAtoB);
        UInt256 after = chain.ReadOnlyState.GetBalance(TestItem.AddressA);
        Assert.That(after, Is.LessThan(before));

        chain.Bridge.GetReceipt(txMainnetAtoB.Hash!);

        //Force persistence of head block in main chain
        chain.BlockTree.TryUpdateMainChain(chain.BlockFinder.Head!.Header, true, true, preloadedBlocks: [chain.BlockFinder.Head!]);
        chain.BlockTree.UpdateHeadBlock(chain.BlockFinder.Head!.Hash!);

        //will mock our GetCachedCodeInfo function - it shall be called 3 times if redirect is working, 2 times if not
        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, chain.RpcConfig, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            executor.Execute(payload, BlockParameter.Latest);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result!.Error, Is.EqualTo(SimulateErrorMessages.InsufficientFunds));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InsufficientFunds));
        }
    }


    public static SimulatePayload<TransactionForRpc> CreateTransferLogsAddressPayload()
    {
        EthereumJsonSerializer serializer = new();
        string input = """
                       {
                              "traceTransfers": true,
                        "blockStateCalls": [
                          {
                            "blockOverrides": {
                              "baseFeePerGas": "0xa"
                            },
                            "stateOverrides": {
                              "0xc000000000000000000000000000000000000000": {
                                "balance": "0x35a4ece8"
                              }
                            },
                            "calls": [
                              {
                                "type": "0x2",
                                "from": "0xc000000000000000000000000000000000000000",
                                "to": "0xc100000000000000000000000000000000000000",
                                "gas": "0x5208",
                                "maxFeePerGas": "0x14",
                                "maxPriorityFeePerGas": "0x1",
                                "maxFeePerBlobGas": "0x0",
                                "value": "0x65",
                                "nonce": "0x0",
                                "input": "0x"
                              }
                            ]
                          }
                        ]
                       }
                       """;
        return serializer.Deserialize<SimulatePayload<TransactionForRpc>>(input)!;
    }

    [TestCaseSource(typeof(EthRpcSimulateTestsBase), nameof(EthRpcSimulateTestsBase.GasCapSimulateCases))]
    public async Task Test_eth_simulate_respects_gas_cap(ulong gasCap, ulong? requestGas, bool expectCapped)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        chain.RpcConfig.GasCap = gasCap;

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(
            EthRpcSimulateTestsBase.CreateGasProbePayload(requestGas),
            BlockParameter.Latest);
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        SimulateCallResult callResult = result.Data.First().Calls.First();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callResult.Status, Is.EqualTo((ulong)ResultType.Success));
            Assert.That(callResult.ReturnData, Is.Not.Null, "gas probe call should return the remaining-gas result");
        }

        if (expectCapped)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(callResult.MaxUsedGas, Is.Not.Null);
                Assert.That(callResult.GasUsed, Is.Not.Null);
            }
            ulong maxUsedGas = callResult.MaxUsedGas ?? 0;
            ulong gasUsed = callResult.GasUsed ?? 0;
            Assert.That(maxUsedGas, Is.GreaterThanOrEqualTo(gasUsed));
        }

        UInt256 gasAvailable = new(callResult.ReturnData!, isBigEndian: true);
        if (expectCapped)
        {
            Assert.That(gasAvailable, Is.LessThan((UInt256)gasCap));
        }

        Assert.That(gasAvailable, Is.GreaterThan(UInt256.Zero));
    }

    [Test]
    public async Task TestTransferLogsAddress([Values] bool eip7708)
    {
        SimulatePayload<TransactionForRpc> payload = CreateTransferLogsAddressPayload();
        OverridableReleaseSpec spec = new(London.Instance);
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(spec);
        spec.IsEip7708Enabled = eip7708;
        Console.WriteLine("current test: simulateTransferOverBlockStateCalls");
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload!, BlockParameter.Latest);
        Log[] logs = result.Data.First().Calls.First().Logs.ToArray();
        Assert.That(logs.Length, Is.EqualTo(1));
        Assert.That(logs.First().Address == (eip7708 ? TransferLog.Sender : TransferLog.Erc20Sender));
    }

    private static readonly Address CallCodeCaller = new("0xc100000000000000000000000000000000000000");
    private static readonly Address CallCodeTarget = new("0xc200000000000000000000000000000000000000");
    private static readonly Address CallCodeInnerTarget = new("0xc300000000000000000000000000000000000000");
    private const string Log0Code = "60006000a0";

    private static IEnumerable<TestCaseData> CallCodeTransferLogCases()
    {
        yield return new TestCaseData("00", false, Array.Empty<Address>())
            .SetName("CALLCODE logs no transfer to the code address");
        // The code at 0xc2 runs as 0xc1, so its CALL with value 1 moves ether from 0xc1 to 0xc3.
        yield return new TestCaseData($"6000600060006000600173{CallCodeInnerTarget.Bytes.ToHexString()}5af15000", false, new[] { TransferLog.Erc20Sender })
            .SetName("CALL inside a CALLCODE frame logs its transfer");
        yield return new TestCaseData("60006000fd", true, new[] { CallCodeCaller })
            .SetName("CALLCODE frame that reverts keeps the caller's earlier log");
    }

    [TestCaseSource(nameof(CallCodeTransferLogCases))]
    public async Task Test_eth_simulateV1_traces_transfers_of_callcode(string targetCode, bool callerLogsFirst, Address[] expectedLogAddresses)
    {
        // CALLCODE(gas, 0xc2, 1, 0, 0, 0, 0), discard the success flag, STOP.
        string callerCode = (callerLogsFirst ? Log0Code : "") + $"6000600060006000600173{CallCodeTarget.Bytes.ToHexString()}5af25000";

        SimulatePayload<TransactionForRpc> payload = new()
        {
            TraceTransfers = true,
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } },
                        { CallCodeCaller, new AccountOverride { Balance = 10, Code = Bytes.FromHexString(callerCode) } },
                        { CallCodeTarget, new AccountOverride { Code = Bytes.FromHexString(targetCode) } }
                    },
                    Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = CallCodeCaller, Gas = 200_000, GasPrice = 0 }]
                }
            ]
        };

        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(new OverridableReleaseSpec(London.Instance));
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That((bool)result.Result, Is.True, result.Result.ToString());
        SimulateCallResult call = result.Data[0].Calls.First();
        Log[] logs = call.Logs.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Status, Is.EqualTo(StatusCode.Success));
            Assert.That(logs.Select(static l => l.Address), Is.EqualTo(expectedLogAddresses));
            foreach (Log transfer in logs.Where(static l => l.Address == TransferLog.Erc20Sender))
            {
                Assert.That(transfer.Topics, Is.EqualTo(new[] { TransferLog.TransferSignature, CallCodeCaller.ToHash().ToHash256(), CallCodeInnerTarget.ToHash().ToHash256() }));
                Assert.That(new UInt256(transfer.Data, isBigEndian: true), Is.EqualTo(UInt256.One));
            }
        }
    }

    [Test]
    public async Task TestSerializationEthSimulate()
    {
        SimulatePayload<TransactionForRpc> payload = CreateTransferLogsAddressPayload();
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();
        JsonRpcResponse response = await RpcTest.TestRequest(chain.EthRpcModule, "eth_simulateV1", payload!, "latest");
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> data = RpcTest.AssertSuccess<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>>(response);
        Log[] logs = data[0].Calls.First().Logs.ToArray();
        Assert.That(logs.First().Address == new Address("0xEeeeeEeeeEeEeeEeEeEeeEEEeeeeEeeeeeeeEEeE"));
    }

    [Test]
    public async Task Test_eth_simulate_log_index_increments_across_transactions([Values] bool eip8116Enabled)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(new OverridableReleaseSpec(Bogota.Instance) { IsEip8116Enabled = eip8116Enabled });

        Address contractWith2Logs = new("0xc200000000000000000000000000000000000000");
        Address contractWith1Log = new("0xc300000000000000000000000000000000000000");

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } },
                        { contractWith2Logs, new AccountOverride { Code = Bytes.FromHexString("0x60006000a060006000a0") } },
                        { contractWith1Log, new AccountOverride { Code = Bytes.FromHexString("0x60006000a0") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = contractWith2Logs,
                            Gas = 100_000,
                            GasPrice = 0
                        },
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = contractWith1Log,
                            Gas = 100_000,
                            GasPrice = 0
                        }
                    ]
                }
            ]
        };

        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, chain.RpcConfig, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        SimulateBlockResult<SimulateCallResult> block = result.Data.First();
        Assert.That(block.Calls, Has.Count.EqualTo(2));

        SimulateCallResult[] calls = block.Calls.ToArray();

        Log[] tx0Logs = calls[0].Logs.ToArray();
        Assert.That(tx0Logs, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tx0Logs[0].LogIndex, Is.EqualTo(0ul));
            Assert.That(tx0Logs[1].LogIndex, Is.EqualTo(1ul));
        }

        Log[] tx1Logs = calls[1].Logs.ToArray();
        Assert.That(tx1Logs, Has.Length.EqualTo(1));
        // EIP-8116 counts logIndex within the receipt.
        Assert.That(tx1Logs[0].LogIndex, Is.EqualTo(eip8116Enabled ? 0ul : 2ul));
    }

    [Test]
    public async Task Test_eth_simulateV1_drops_logs_and_transfers_of_reverted_frames([Values] bool eip7708)
    {
        Address caller = new("0xc400000000000000000000000000000000000000");
        Address reverter = new("0xc500000000000000000000000000000000000000");
        Address logger = new("0xc600000000000000000000000000000000000000");

        // CALL(gas, target, value, 0, 0, 0, 0) and discard the success flag.
        static string Call(Address target, byte value) => $"600060006000600060{value:x2}73{target.Bytes.ToHexString()}5af150";
        const string Log0 = "60006000a0";
        // logger: LOG0, STOP. reverter: pays logger 1 wei, LOG0, REVERT. caller: pays reverter 5 wei and
        // swallows its revert, pays logger 2 wei, LOG0, STOP.
        string loggerCode = Log0 + "00";
        string reverterCode = Call(logger, 1) + Log0 + "60006000fd";
        string callerCode = Call(reverter, 5) + Call(logger, 2) + Log0 + "00";

        SimulatePayload<TransactionForRpc> payload = new()
        {
            TraceTransfers = true,
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } },
                        { caller, new AccountOverride { Balance = 1.Ether, Code = Bytes.FromHexString(callerCode) } },
                        { reverter, new AccountOverride { Code = Bytes.FromHexString(reverterCode) } },
                        { logger, new AccountOverride { Code = Bytes.FromHexString(loggerCode) } }
                    },
                    Calls =
                    [
                        // A reverted transaction emits no logs, so it must not consume log indices either.
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = reverter, Gas = 200_000, GasPrice = 0 },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = caller, Gas = 200_000, GasPrice = 0 }
                    ]
                }
            ]
        };

        OverridableReleaseSpec spec = new(London.Instance);
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(spec);
        spec.IsEip7708Enabled = eip7708;
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That((bool)result.Result, Is.True, result.Result.ToString());
        SimulateCallResult[] calls = result.Data[0].Calls.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Status, Is.EqualTo(StatusCode.Failure));
            Assert.That(calls[0].Logs, Is.Empty);
            Assert.That(calls[1].Status, Is.EqualTo(StatusCode.Success));
        }

        Log[] logs = calls[1].Logs.ToArray();
        Address transferSender = eip7708 ? TransferLog.Sender : TransferLog.Erc20Sender;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(logs.Select(static l => l.Address), Is.EqualTo(new[] { transferSender, logger, caller }));
            Assert.That(logs[0].Topics, Is.EqualTo(new[] { TransferLog.TransferSignature, caller.ToHash().ToHash256(), logger.ToHash().ToHash256() }));
            Assert.That(new UInt256(logs[0].Data, isBigEndian: true), Is.EqualTo((UInt256)2));
            Assert.That(logs.Select(static l => l.LogIndex), Is.EqualTo(new ulong[] { 0, 1, 2 }));
        }
    }

    [Test]
    public async Task Test_eth_simulateV1_failed_create_uses_no_log_index()
    {
        Address logger = new("0xc600000000000000000000000000000000000000");
        const string Log0 = "60006000a0";
        // LOG0, then return the code 0xEF, which EIP-3541 rejects.
        string initCode = Log0 + "60ef60005360016000f3";

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } },
                        { logger, new AccountOverride { Code = Bytes.FromHexString(Log0 + "00") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, Input = Bytes.FromHexString(initCode), Gas = 200_000, GasPrice = 0 },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = logger, Gas = 200_000, GasPrice = 0 }
                    ]
                }
            ]
        };

        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(new OverridableReleaseSpec(London.Instance));
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That((bool)result.Result, Is.True, result.Result.ToString());
        SimulateCallResult[] calls = result.Data[0].Calls.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Status, Is.EqualTo(StatusCode.Failure));
            Assert.That(calls[0].Logs, Is.Empty);
            Assert.That(calls[1].Logs.Select(static l => l.LogIndex), Is.EqualTo(new ulong[] { 0 }));
        }
    }

    private static readonly Address CallTracingTarget = new("0xc700000000000000000000000000000000000000");
    private static readonly Address CallTracingReverter = new("0xc800000000000000000000000000000000000000");
    private static readonly Address CallTracingHalter = new("0xc900000000000000000000000000000000000000");

    private static IEnumerable<TestCaseData> CallTracingCases()
    {
        // CALL(gas, target, 0, 0, 0, 0, 0) or STATICCALL(gas, target, 0, 0, 0, 0), and discard the success flag.
        static string Call(Address target) => $"6000600060006000600073{target.Bytes.ToHexString()}5af150";
        static string StaticCall(Address target) => $"600060006000600073{target.Bytes.ToHexString()}5afa50";
        const string Log0 = "60006000a0";
        const string RevertEmpty = "60006000fd";
        // Copies the 100-byte Error(string) payload after the code to memory and reverts with it.
        const string RevertWithPayload = "6064600c60003960646000fd";
        // Error(string) with the reason "OutOfGas", the name of an EVM exception.
        const string OutOfGasReason = "08c379a0"
            + "0000000000000000000000000000000000000000000000000000000000000020"
            + "0000000000000000000000000000000000000000000000000000000000000008"
            + "4f75744f66476173000000000000000000000000000000000000000000000000";

        yield return new TestCaseData(CallTracingTarget,
                Call(CallTracingReverter) + Call(TestItem.AddressB) + StaticCall(new Address("0x0000000000000000000000000000000000000004")) + Log0 + "00",
                "", 200_000UL, null, null)
        { TestName = "Call tracing: nested reverted call with logs, call to an account without code, static precompile call" };
        yield return new TestCaseData(CallTracingTarget, RevertEmpty, "", 100_000UL, ErrorCodes.ExecutionReverted, "execution reverted")
        { TestName = "Call tracing: revert without data" };
        yield return new TestCaseData(CallTracingTarget, RevertWithPayload + OutOfGasReason, "", 100_000UL, ErrorCodes.ExecutionReverted, "execution reverted: OutOfGas")
        { TestName = "Call tracing: revert with a reason that names an EVM exception" };
        yield return new TestCaseData(CallTracingTarget, "fe", "", 100_000UL, ErrorCodes.VMError, "invalid instruction")
        { TestName = "Call tracing: invalid opcode" };
        yield return new TestCaseData(CallTracingTarget, "01", "", 100_000UL, ErrorCodes.VMError, "stack underflow")
        { TestName = "Call tracing: stack underflow" };
        yield return new TestCaseData(CallTracingTarget, "600056", "", 100_000UL, ErrorCodes.VMError, "invalid jump destination")
        { TestName = "Call tracing: invalid jump destination" };
        yield return new TestCaseData(CallTracingTarget, "5b600056", "", 100_000UL, ErrorCodes.VMError, "out of gas")
        { TestName = "Call tracing: out of gas" };
        yield return new TestCaseData(CallTracingTarget, Call(CallTracingHalter) + Log0 + RevertEmpty, "", 200_000UL, ErrorCodes.ExecutionReverted, "execution reverted")
        { TestName = "Call tracing: revert after a halted nested call" };
        yield return new TestCaseData(CallTracingTarget, Call(CallTracingReverter) + Log0 + "fe", "", 200_000UL, ErrorCodes.VMError, "invalid instruction")
        { TestName = "Call tracing: invalid opcode after a reverted nested call" };
        // BN254 addition of the point (1, 1), which is not on the curve, halts and uses all gas.
        yield return new TestCaseData(new Address("0x0000000000000000000000000000000000000006"), null,
                "0000000000000000000000000000000000000000000000000000000000000001" + "0000000000000000000000000000000000000000000000000000000000000001",
                100_000UL, ErrorCodes.VMError, "out of gas")
        { TestName = "Call tracing: precompile call with invalid input" };
        yield return new TestCaseData(new Address("0x0000000000000000000000000000000000000002"), null, "", 21_010UL, ErrorCodes.VMError, "out of gas")
        { TestName = "Call tracing: precompile call out of gas" };
    }

    [TestCaseSource(nameof(CallTracingCases))]
    public async Task Test_eth_simulateV1_result_does_not_depend_on_call_tracing(Address to, string? code, string input, ulong gas, int? expectedErrorCode, string? expectedMessage)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(new OverridableReleaseSpec(London.Instance));

        // Without value transfers, traceTransfers adds no logs, but it keeps call tracing on.
        // The reverter and the halter both emit a log first, then REVERT or INVALID.
        (string Json, SimulateCallResult Call) Simulate(bool traceTransfers)
        {
            Dictionary<Address, AccountOverride> stateOverrides = new()
            {
                { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } },
                { CallTracingReverter, new AccountOverride { Code = Bytes.FromHexString("60006000a060006000fd") } },
                { CallTracingHalter, new AccountOverride { Code = Bytes.FromHexString("60006000a0fe") } }
            };
            if (code is not null) stateOverrides.Add(to, new AccountOverride { Code = Bytes.FromHexString(code) });

            return SimulateSingleCall(chain, traceTransfers, stateOverrides,
                new LegacyTransactionForRpc { From = TestItem.AddressA, To = to, Input = Bytes.FromHexString(input), Gas = gas, GasPrice = 0 });
        }

        (string tracedJson, _) = Simulate(traceTransfers: true);
        (string json, SimulateCallResult call) = Simulate(traceTransfers: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Is.EqualTo(tracedJson));
            Assert.That(call.Error?.Code, Is.EqualTo(expectedErrorCode));
            Assert.That(call.Error?.Message, Is.EqualTo(expectedMessage));
        }
    }

    /// <summary>
    /// A value transfer to a new account gives the same result with call tracing on and off: on Amsterdam the
    /// EIP-7708 transfer log is in the receipt. One gas short, the transfer halts on the EIP-8037 new-account state gas.
    /// </summary>
    [Test]
    public async Task Test_eth_simulateV1_value_transfer_does_not_depend_on_call_tracing([Values] bool runsOutOfGas)
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();
        Address newAccount = new("0xca00000000000000000000000000000000000000");

        (string Json, SimulateCallResult Call) Simulate(bool traceTransfers, ulong gas) =>
            SimulateSingleCall(chain, traceTransfers,
                new Dictionary<Address, AccountOverride> { { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } } },
                new LegacyTransactionForRpc { From = TestItem.AddressA, To = newAccount, Value = 1, Gas = gas, GasPrice = 0 });

        ulong gas = runsOutOfGas ? Simulate(traceTransfers: false, 1_000_000).Call.GasUsed!.Value - 1 : 1_000_000;
        (string tracedJson, _) = Simulate(traceTransfers: true, gas);
        (string json, SimulateCallResult call) = Simulate(traceTransfers: false, gas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(json, Is.EqualTo(tracedJson));
            Assert.That(call.Error?.Code, Is.EqualTo(runsOutOfGas ? (int?)ErrorCodes.VMError : null));
            Assert.That(call.Error?.Message, Is.EqualTo(runsOutOfGas ? "out of gas" : null));
            Assert.That(call.Logs, Has.Count.EqualTo(runsOutOfGas ? 0 : 1));
        }
    }

    private static (string Json, SimulateCallResult Call) SimulateSingleCall(
        TestRpcBlockchain chain, bool traceTransfers, Dictionary<Address, AccountOverride> stateOverrides, LegacyTransactionForRpc call)
    {
        SimulatePayload<TransactionForRpc> payload = new()
        {
            TraceTransfers = traceTransfers,
            BlockStateCalls = [new() { StateOverrides = stateOverrides, Calls = [call] }]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());
        return (new EthereumJsonSerializer().Serialize(result.Data), result.Data[0].Calls.Single());
    }

    [TestCase(
        """{"blockStateCalls":[{"stateOverrides":{"0x0000000000000000000000000000000000000001":{"MovePrecompileToAddress":"0x0000000000000000000000000000000000000001"}}}]}""",
        ErrorCodes.MovePrecompileSelfReference,
        "MovePrecompileToAddress referenced itself in replacement",
        TestName = "SelfReference_38022")]
    public async Task eth_simulateV1_MovePrecompileToAddress_invalid_override_returns_error(string payloadJson, int expectedErrorCode, string expectedMessage)
    {
        EthereumJsonSerializer serializer = new();
        SimulatePayload<TransactionForRpc> payload = serializer.Deserialize<SimulatePayload<TransactionForRpc>>(payloadJson)!;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode));
            Assert.That(result.Result.Error, Is.EqualTo(expectedMessage));
        }
    }

    /// <remarks>Any override of a precompile's address, even <c>null</c>, turns it into an empty account, so the
    /// identity precompile echoes its input only when no override is given.</remarks>
    [TestCase("null", "0x")]
    [TestCase("{}", "0x")]
    [TestCase(null, "0x1234")]
    public async Task eth_simulateV1_accepts_null_account_override(string? accountOverride, string expectedReturnData)
    {
        string stateOverrides = accountOverride is null ? "" : $"\"stateOverrides\":{{\"0x0000000000000000000000000000000000000004\":{accountOverride}}},";
        string payloadJson = $$"""{"blockStateCalls":[{{{stateOverrides}}"calls":[{"from":"{{TestItem.AddressA}}","to":"0x0000000000000000000000000000000000000004","input":"0x1234"}]}]}""";
        SimulatePayload<TransactionForRpc> payload = new EthereumJsonSerializer().Deserialize<SimulatePayload<TransactionForRpc>>(payloadJson)!;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

#pragma warning disable NUnit2045 // The operation must succeed before inspecting its result.
        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
#pragma warning restore NUnit2045
        Assert.That(result.Data.Single().Calls.Single().ReturnData, Is.EqualTo(Bytes.FromHexString(expectedReturnData)));
    }

    // PUSH1 0, PUSH1 0, PUSH1 0, CREATE, PUSH1 0, MSTORE, PUSH1 32, PUSH1 0, RETURN: returns the created address, or zero on a collision.
    private static readonly byte[] CreateAndReturnAddress = [0x60, 0x00, 0x60, 0x00, 0x60, 0x00, 0xf0, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xf3];

    /// <remarks>On Mainnet 0x8398…8462 was created by 0x9ca2…9f79 at nonce 0, so a factory placed there collides with it
    /// exactly when EIP-8253 has bumped its nonce: in the simulated fork block, and not in the block after.</remarks>
    [Test]
    public async Task eth_simulateV1_applies_the_eip8253_bump_only_in_the_simulated_fork_block()
    {
        Address target = Eip8253TestData.MainnetAccounts[5];
        Address creator = new("0x9ca228250f9d8f86c23690074c2b96d5f5479f79");
        TestSpecProvider specProvider = new(Bogota.Instance)
        {
            NextForkSpec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8253Enabled = true, Eip8253Accounts = [target] },
            ForkOnBlockNumber = ulong.MaxValue,
            ChainId = BlockchainIds.Mainnet,
            AllowTestChainOverride = false,
        };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
        specProvider.ForkOnBlockNumber = chain.BlockTree.Head!.Number + 1;

        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [CreateAtTarget(), CreateAtTarget()] };
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        byte[] expected = new byte[32];
        target.Bytes.CopyTo(expected.AsSpan(12));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0].Number, Is.EqualTo(specProvider.ForkOnBlockNumber), "precondition: the first simulated block is the fork block");
            Assert.That(result.Data[0].Calls.Single().ReturnData, Is.EqualTo(new byte[32]), "the fork block bumps the target, so CREATE collides");
            Assert.That(result.Data[1].Calls.Single().ReturnData, Is.EqualTo(expected), "the next block does not bump again");
        }

        BlockStateCall<TransactionForRpc> CreateAtTarget() => new()
        {
            StateOverrides = new Dictionary<Address, AccountOverride>
            {
                { creator, new AccountOverride { Code = CreateAndReturnAddress, Nonce = 0 } },
                { target, new AccountOverride { Nonce = 0, Balance = 1.Ether } },
                { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
            },
            Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = creator, Gas = 1_000_000 }],
        };
    }

    /// <remarks>
    /// EIP-7709 serves <c>BLOCKHASH</c> from the simulated EIP-2935 storage, so a state override of the history
    /// contract changes the result; without it the hash comes from the block tree.
    /// </remarks>
    [Test]
    public async Task eth_simulateV1_blockhash_follows_history_contract_overrides_only_under_eip7709([Values] bool eip7709)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(new OverridableReleaseSpec(Prague.Instance) { IsEip7709Enabled = eip7709 });
        // Not the head, whose slot the simulated block's own EIP-2935 system call overwrites.
        ulong requestedBlock = chain.BlockFinder.Head!.Number - 1;
        Hash256 canonicalHash = chain.BlockTree.FindHeader(requestedBlock)!.Hash!;
        Address contract = TestItem.AddressC;
        byte[] code = Prepare.EvmCode
            .PushData(requestedBlock)
            .Op(Instruction.BLOCKHASH)
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(32)
            .PushData(0)
            .Op(Instruction.RETURN)
            .Done;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        {
                            Eip2935Constants.BlockHashHistoryAddress,
                            new AccountOverride { StateDiff = new() { [requestedBlock % Eip2935Constants.RingBufferSize] = TestItem.KeccakA } }
                        },
                        { contract, new AccountOverride { Code = code } },
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                    },
                    Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = contract, Gas = 100_000 }],
                },
            ],
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
            Assert.That(new Hash256(result.Data[0].Calls.Single().ReturnData!), Is.EqualTo(eip7709 ? TestItem.KeccakA : canonicalHash));
        }
    }

    // Minimal bytecode: PREVRANDAO PUSH1 0x00 MSTORE PUSH1 0x20 PUSH1 0x00 RETURN
    private static readonly byte[] PrevRandaoBytecode = [0x44, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xF3];

    private static Task<TestRpcBlockchain> CreatePostMergeChain()
    {
        TestRpcBlockchain chain = new();
        // MergeBlockNumber = 0 ensures simulated blocks have IsPostMerge = true,
        // so PREVRANDAO reads header.MixHash rather than header.Difficulty.
        TestSpecProvider specProvider = new(Cancun.Instance);
        specProvider.UpdateMergeTransitionInfo(0);
        return TestRpcBlockchain.ForTest(chain).Build(specProvider);
    }

    [TestCase("0xc300000000000000000000000000000000000000000000000000000000000001",
        TestName = "prevrandao_with_nonzero_override_returns_overridden_value")]
    [TestCase("0x0000000000000000000000000000000000000000000000000000000000000000",
        TestName = "prevrandao_with_zero_override_returns_zero")]
    [TestCase(null,
        TestName = "prevrandao_without_override_returns_zero")]
    public async Task eth_simulateV1_prevrandao_opcode_returns_expected_value(string? overrideHex)
    {
        using TestRpcBlockchain chain = await CreatePostMergeChain();
        Hash256? overrideHash = overrideHex is not null ? new Hash256(overrideHex) : null;
        Hash256 expected = overrideHash ?? Hash256.Zero;
        Address contractAddress = TestItem.AddressC;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = overrideHash is not null ? new BlockOverride { PrevRandao = overrideHash } : null,
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { contractAddress, new AccountOverride { Code = PrevRandaoBytecode } },
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = contractAddress,
                            Gas = 100_000
                        }
                    ]
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
        SimulateCallResult callResult = result.Data.First().Calls.First();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callResult.Status, Is.EqualTo((ulong)ResultType.Success));
            Assert.That(callResult.ReturnData, Is.Not.Null);
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callResult.ReturnData!.Length, Is.EqualTo(32));
            Assert.That(new Hash256(callResult.ReturnData), Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task eth_simulateV1_reports_total_difficulty_on_a_chain_with_no_merge_configured()
    {
        TestSpecProvider specProvider = new(Cancun.Instance);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
        BlockHeader head = chain.BlockFinder.Head!.Header;
        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = [new() { Calls = [] }] };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.ToString());
        SimulateBlockResult<SimulateCallResult> simulated = result.Data.Single();
        Assert.That(simulated.TotalDifficulty, Is.EqualTo(chain.BlockFinder.GetTotalDifficulty(head) + simulated.Difficulty));
    }

    /// <summary>
    /// On a chain that merges by terminal total difficulty without pinning the terminal block (Mainnet, Sepolia), the
    /// merge block number stays unknown. A block simulated on top of the terminal PoW block is post-merge (EIP-3675), so
    /// PREVRANDAO reads <c>blockOverrides.prevRandao</c> rather than the difficulty the block inherits from its parent.
    /// </summary>
    [TestCase("0xc300000000000000000000000000000000000000000000000000000000000001", TestName = "prevrandao_on_terminal_block_returns_overridden_value")]
    [TestCase(null, TestName = "prevrandao_on_terminal_block_without_override_returns_zero")]
    public async Task eth_simulateV1_prevrandao_on_terminal_block_of_chain_merged_by_ttd(string? overrideHex)
    {
        TestSpecProvider specProvider = new(Cancun.Instance);
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
        BlockHeader head = chain.BlockFinder.Head!.Header;
        specProvider.TerminalTotalDifficulty = chain.BlockFinder.GetTotalDifficulty(head);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(specProvider.MergeBlockNumber, Is.Null);
            Assert.That(head.Difficulty, Is.Not.EqualTo(UInt256.Zero));
        }

        Hash256? overrideHash = overrideHex is not null ? new Hash256(overrideHex) : null;
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = overrideHash is not null ? new BlockOverride { PrevRandao = overrideHash } : null,
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressC, new AccountOverride { Code = PrevRandaoBytecode } },
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressC, Gas = 100_000 }]
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        SimulateCallResult callResult = result.Data.Single().Calls.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(callResult.Status, Is.EqualTo((ulong)ResultType.Success));
            Assert.That(new Hash256(callResult.ReturnData!), Is.EqualTo(overrideHash ?? Hash256.Zero));
        }
    }

    // Regression test for https://github.com/NethermindEth/nethermind/issues/8480
    // Verifies that blockOverrides.time is respected by the EVM TIMESTAMP opcode in eth_simulateV1
    [Test]
    public async Task Test_eth_simulateV1_block_override_time_is_seen_by_timestamp_opcode([Values] bool validation)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        Address contractAddress = new("0xc200000000000000000000000000000000000000");
        ulong headTimestamp = chain.BlockFinder.Head!.Header.Timestamp;
        ulong futureTimestamp = headTimestamp + 24000;

        // Contract: TIMESTAMP PUSH1 0 MSTORE PUSH1 0x20 PUSH1 0 RETURN (reads block.timestamp and returns it)
        SimulatePayload<TransactionForRpc> payload = new()
        {
            Validation = validation,
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { Time = futureTimestamp, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { contractAddress, new AccountOverride { Code = Bytes.FromHexString("0x4260005260206000f3") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = contractAddress,
                            Gas = 100_000,
                            GasPrice = 0
                        }
                    ]
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        SimulateCallResult call = result.Data.First().Calls.First();
        Assert.That(call.Error, Is.Null, call.Error?.Message);

        // returnData should be the 32-byte ABI encoding of futureTimestamp
        byte[] returnData = call.ReturnData ?? [];
        UInt256 returnedTimestamp = new(returnData, isBigEndian: true);
        Assert.That((ulong)returnedTimestamp, Is.EqualTo(futureTimestamp),
            $"Expected block.timestamp = {futureTimestamp} (overridden), got {returnedTimestamp}");
    }

    private static SimulatePayload<TransactionForRpc> BlockNumberNotIncreasingPayload() => new()
    {
        BlockStateCalls =
        [
            new() { BlockOverrides = new BlockOverride { Number = 10 }, Calls = [] },
            // Strictly less than the previous BlockStateCall.
            new() { BlockOverrides = new BlockOverride { Number = 9 }, Calls = [] }
        ]
    };

    private static SimulatePayload<TransactionForRpc> InsufficientFundsPayload(bool validation) => new()
    {
        BlockStateCalls =
        [
            new() { Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 1_000_000.Ether }] }
        ],
        Validation = validation
    };

    private static SimulatePayload<TransactionForRpc> FeeCapBelowBaseFeePayload() => new()
    {
        // baseFeePerGas = 100 gwei, maxFeePerGas = 1 gwei → fee cap is below base fee
        BlockStateCalls =
        [
            new()
            {
                BlockOverrides = new BlockOverride { BaseFeePerGas = 100.GWei },
                StateOverrides = new Dictionary<Address, AccountOverride>
                {
                    { TestItem.AddressA, new AccountOverride { Balance = 100.Ether } }
                },
                Calls =
                [
                    new EIP1559TransactionForRpc
                    {
                        From = TestItem.AddressA,
                        To = TestItem.AddressB,
                        Value = UInt256.Zero,
                        Gas = 21_000,
                        MaxFeePerGas = 1.GWei,
                        MaxPriorityFeePerGas = UInt256.Zero
                    }
                ]
            }
        ],
        Validation = true
    };

    private static SimulatePayload<TransactionForRpc> IntrinsicGasPayload() => new()
    {
        // Gas = 1 is below the intrinsic gas cost of 21_000 for a basic transfer.
        BlockStateCalls =
        [
            new()
            {
                BlockOverrides = new BlockOverride { BaseFeePerGas = UInt256.Zero },
                StateOverrides = new Dictionary<Address, AccountOverride>
                {
                    { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                },
                Calls =
                [
                    new LegacyTransactionForRpc
                    {
                        From = TestItem.AddressA,
                        To = TestItem.AddressB,
                        Value = UInt256.Zero,
                        Gas = 1,
                        GasPrice = UInt256.Zero
                    }
                ]
            }
        ],
        Validation = true
    };

    private static SimulatePayload<TransactionForRpc> NoncePayload(ulong accountNonce, ulong txNonce) => new()
    {
        BlockStateCalls =
        [
            new()
            {
                StateOverrides = new Dictionary<Address, AccountOverride>
                {
                    { TestItem.AddressA, new AccountOverride { Balance = 1.Ether, Nonce = accountNonce } }
                },
                Calls =
                [
                    new LegacyTransactionForRpc
                    {
                        From = TestItem.AddressA,
                        To = TestItem.AddressB,
                        Value = UInt256.Zero,
                        Nonce = txNonce,
                        GasPrice = UInt256.Zero,
                        Gas = 21_000
                    }
                ]
            }
        ],
        Validation = true
    };

    private static IEnumerable<TestCaseData> SpecErrorCases()
    {
        foreach (bool validation in new[] { false, true })
        {
            yield return new TestCaseData(
                (Func<SimulatePayload<TransactionForRpc>>)(() => new()
                {
                    BlockStateCalls = [new() { Calls = [new SetCodeTransactionForRpc { From = TestItem.AddressA, Input = [0], AuthorizationList = [] }] }],
                    Validation = validation
                }),
                ErrorCodes.InvalidInput,
                Nethermind.Core.Messages.TxErrorMessages.NotAllowedCreateTransaction)
                .SetName($"AuthorizationCreation_validation_{validation}_32000");
        }

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)BlockNumberNotIncreasingPayload,
            ErrorCodes.InvalidInputBlocksOutOfOrder,
            SimulateErrorMessages.BlockNumberNotIncreasing)
            .SetName("BlockNumberNotIncreasing_38020");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)(static () => InsufficientFundsPayload(validation: true)),
            ErrorCodes.InsufficientFunds,
            SimulateErrorMessages.InsufficientFunds)
            .SetName("InsufficientFunds_validation_true_38014");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)(static () => InsufficientFundsPayload(validation: false)),
            ErrorCodes.InsufficientFunds,
            SimulateErrorMessages.InsufficientFunds)
            .SetName("InsufficientFunds_validation_false_38014");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)FeeCapBelowBaseFeePayload,
            ErrorCodes.FeeCapBelowBaseFee,
            SimulateErrorMessages.FeeCapBelowBaseFee)
            .SetName("FeeCapBelowBaseFee_38012");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)IntrinsicGasPayload,
            ErrorCodes.IntrinsicGas,
            "err: intrinsic gas too low: have 1, want 21000 (supplied gas 1)")
            .SetName("IntrinsicGas_38013");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)(static () => NoncePayload(accountNonce: 10, txNonce: 0)),
            ErrorCodes.NonceTooLow,
            null)
            .SetName("NonceTooLow_38010");

        yield return new TestCaseData(
            (Func<SimulatePayload<TransactionForRpc>>)(static () => NoncePayload(accountNonce: 0, txNonce: 100)),
            ErrorCodes.NonceTooHigh,
            null)
            .SetName("NonceTooHigh_38011");
    }

    /// <summary>
    /// Regression test covering the execution-apis spec error codes/messages eth_simulateV1 must
    /// return for well-known input/validation failures. See linked issues per case:
    /// 11217 (insufficient funds), 11215 (fee cap below base fee), 11218 (intrinsic gas), 11219
    /// (block number not increasing), nonce too low/high.
    /// </summary>
    [TestCaseSource(nameof(SpecErrorCases))]
    public async Task eth_simulateV1_returns_spec_error(
        Func<SimulatePayload<TransactionForRpc>> payloadFactory,
        int expectedErrorCode,
        string? expectedMessage)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain();

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payloadFactory(), BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode));
        if (expectedMessage is not null)
            Assert.That(result.Result!.Error, Is.EqualTo(expectedMessage));
    }

    /// <summary>
    /// eth_simulateV1 does not apply EIP-8037's TX_MAX_TOTAL_GAS_LIMIT to an explicit <c>gas</c>, with or without validation.
    /// </summary>
    /// <remarks>
    /// Only reachable when the RPC gas cap does not already clamp the request, i.e. when
    /// <c>JsonRpc.GasCap</c> is the "no cap" sentinel <c>0</c> or is itself above the consensus cap.
    /// </remarks>
    [Test]
    public async Task eth_simulateV1_runs_gas_above_eip8037_total_cap([Values] bool validation)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Amsterdam.Instance);
        chain.RpcConfig.GasCap = 0;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    // Above the cap so the block-level EIP-8037 inclusion check cannot reject first.
                    BlockOverrides = new BlockOverride { GasLimit = Eip8037Constants.TxMaxTotalGasLimit + 1_000_000, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressB,
                            Value = UInt256.Zero,
                            Gas = Eip8037Constants.TxMaxTotalGasLimit + 1,
                            GasPrice = UInt256.Zero
                        }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

#pragma warning disable NUnit2045 // The operation must succeed before accessing its result.
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());
#pragma warning restore NUnit2045
        Assert.That(result.Data![0].Calls.First().Error, Is.Null);
    }

    private const ulong Eip7825GasCap = 16_777_216;

    /// <summary>
    /// With validation, eth_simulateV1 applies EIP-7825's cap to the gas limit of a call from Osaka until Amsterdam:
    /// an explicit <c>gas</c> above it fails with <c>-32602</c>, before the RPC gas cap can lower it, and an omitted
    /// <c>gas</c> defaults to at most the cap.
    /// </summary>
    [TestCase("Osaka", true, null, 50_000_000ul, Eip7825GasCap, null)]
    [TestCase("Osaka", true, Eip7825GasCap, 50_000_000ul, Eip7825GasCap, null)]
    [TestCase("Osaka", true, Eip7825GasCap + 1, 50_000_000ul, null, ErrorCodes.InvalidParams)]
    [TestCase("Osaka", true, Eip7825GasCap + 1, Eip7825GasCap, null, ErrorCodes.InvalidParams)]
    [TestCase("Osaka", false, null, 50_000_000ul, 30_000_000ul, null)]
    [TestCase("Osaka", false, Eip7825GasCap + 1, 50_000_000ul, Eip7825GasCap + 1, null)]
    [TestCase("Prague", true, Eip7825GasCap + 1, 50_000_000ul, Eip7825GasCap + 1, null)]
    [TestCase("Amsterdam", true, Eip7825GasCap + 1, 50_000_000ul, Eip7825GasCap + 1, null)]
    public async Task eth_simulateV1_applies_eip7825_gas_cap_with_validation_until_amsterdam(
        string fork, bool validation, ulong? gas, ulong rpcGasCap, ulong? expectedGas, int? expectedErrorCode)
    {
        IReleaseSpec spec = fork switch
        {
            "Prague" => Prague.Instance,
            "Osaka" => Osaka.Instance,
            _ => Amsterdam.Instance
        };
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(spec);
        chain.RpcConfig.GasCap = rpcGasCap;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = 30_000_000, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = gas, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            ReturnFullTransactionObjects = true,
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        if (expectedErrorCode is not null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode));
                Assert.That(result.Result.Error, Is.EqualTo(TxErrorMessages.TxGasLimitCapExceeded(gas!.Value, Eip7825Constants.DefaultTxGasLimitCap)));
            }
            return;
        }

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data![0].Calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(((LegacyTransactionForRpc)result.Data[0].Transactions!.Full![0]).Gas, Is.EqualTo(expectedGas));
        }
    }

    /// <summary>
    /// Regression test for the Hive <c>ethSimulate-simple-send-from-contract-with-validation</c> case:
    /// eth_simulateV1 must allow a state-overridden contract address as the <c>from</c> sender even
    /// when <c>validation:true</c>. EIP-3607 must not be enforced inside simulate.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_contract_sender_with_state_override_succeeds_when_validation_enabled()
    {
        OverridableReleaseSpec spec = new(London.Instance) { IsEip3607Enabled = true };
        TestSpecProvider specProvider = new(spec) { AllowTestChainOverride = false };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);

        // Override TestItem.AddressC with contract code and balance — the simulate call uses it as sender.
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        {
                            TestItem.AddressC,
                            new AccountOverride
                            {
                                Balance = 1.Ether,
                                Code = Bytes.FromHexString("0x60006000")
                            }
                        }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc
                        {
                            From = TestItem.AddressC,
                            To = TestItem.AddressB,
                            Value = UInt256.Zero,
                            GasPrice = UInt256.Zero,
                            Gas = 21_000
                        }
                    ]
                }
            ],
            Validation = true
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        Assert.That(result.Data![0].Calls.First().Error, Is.Null);
    }

    /// <summary>
    /// Regression test for the glamsterdam-devnet-8 Hive divergence: under EIP-7928 the block-access-list
    /// execution path must also skip EIP-3607, so a state-overridden contract sender is not rejected with
    /// "sender has deployed code" (-38024) — a funded one succeeds, an unfunded one reaches the normal
    /// balance check (-38014).
    /// </summary>
    [TestCase(true, null, TestName = "Amsterdam contract sender: funded succeeds")]
    [TestCase(false, ErrorCodes.InsufficientFunds, TestName = "Amsterdam contract sender: unfunded fails on funds, not EIP-3607")]
    public async Task eth_simulateV1_contract_sender_skips_eip3607_on_bal_path(bool funded, int? expectedErrorCode)
    {
        OverridableReleaseSpec spec = new(Amsterdam.Instance) { IsEip3607Enabled = true };
        TestSpecProvider specProvider = new(spec) { AllowTestChainOverride = false };
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);

        // Pin the EIP-7928 premise so the test can't silently degrade into a duplicate of the London case.
        Assert.That(spec.BlockLevelAccessListsEnabled, Is.True);

        // Explicit Gas avoids the EIP-8037 block-gas-limit default masking the result with -38015 (#12692);
        // zero gas price makes the unfunded failure unambiguously the value transfer (-38014), not the fee.
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressC, new AccountOverride { Balance = funded ? 1.Ether : UInt256.Zero, Code = Bytes.FromHexString("0x60006000") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressC, To = TestItem.AddressB, Value = 1000, Gas = 100_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = true
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        if (expectedErrorCode is null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
                Assert.That(result.Data![0].Calls.First().Error, Is.Null);
            }
        }
        else
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode.Value));
        }
    }

    /// <summary>Builds a chain on the Amsterdam fork with the EIP-7928 block-access-list path active.</summary>
    private static async Task<TestRpcBlockchain> BuildAmsterdamBalChain(bool setCodeFrom = false)
    {
        OverridableReleaseSpec spec = new(Amsterdam.Instance);
        if (setCodeFrom) spec.IsEip8298Enabled = true;
        TestSpecProvider specProvider = new(spec) { AllowTestChainOverride = false };
        // Pin the EIP-7928 premise so a spec change can't silently turn these into non-BAL tests.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec.BlockLevelAccessListsEnabled, Is.True);
            // Pin the EIP-8037 premise so a spec change can't silently defang the two-dimensional gas tests.
            Assert.That(spec.IsEip8037Enabled, Is.True);
        }
        return await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
    }

    /// <summary>
    /// Block <c>gasUsed</c> is <c>max(Σ execution, Σ state)</c>: an execution-dominated block with state gas in it reports
    /// the execution sum. The state-dominated side is covered by <see cref="eth_simulateV1_reports_multidimensional_block_gas_used"/>.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_block_gas_used_is_max_of_execution_and_state_dimensions([Values] bool validation)
    {
        const ulong callGas = 300_000;
        // EIP-2780 value transfer to a new account: TX_BASE_COST + cold recipient access + TX_VALUE_COST.
        const ulong newAccountTransferExecutionGas =
            GasCostOf.TransactionEip2780 + Eip8038Constants.ColdAccountAccess + GasCostOf.TxValueCostEip2780;
        Address invalidOpcodeContract = Address.FromNumber(0xfe);

        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                        { invalidOpcodeContract, new AccountOverride { Code = Bytes.FromHexString("0xfe") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = Address.FromNumber(0xdead7778), Value = 1000, Gas = callGas, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = invalidOpcodeContract, Gas = callGas, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
        SimulateCallResult[] calls = result.Data![0].Calls.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Error, Is.Null);
            Assert.That(calls[1].Error, Is.Not.Null);
            // 321_000 of execution against 183_600 of state; a sum would give 504_600, "state when non-zero" 183_600.
            Assert.That(result.Data![0].GasUsed, Is.EqualTo(newAccountTransferExecutionGas + callGas));
        }
    }

    /// <summary>
    /// On forks without EIP-7778 the block <c>gasUsed</c> reported by eth_simulateV1 must be the gas
    /// the calls actually spent, not their gas limits. This is the behaviour that applies to every
    /// currently deployed fork.
    /// </summary>
    [TestCase(true, TestName = "block gasUsed is the spent gas, not the call gas limit (validation=true)")]
    [TestCase(false, TestName = "block gasUsed is the spent gas, not the call gas limit (validation=false)")]
    public async Task eth_simulateV1_block_gas_used_is_spent_gas_without_eip7778(bool validation)
    {
        // Default chain is Berlin: neither EIP-7778 nor EIP-8037, so the funded transfer costs exactly
        // the 21k intrinsic while the call asks for 300k.
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build();

        // Pin the pre-EIP-7778 premise so a default-spec change can't silently invert this test.
        Assert.That(chain.SpecProvider.GetSpec(chain.BlockFinder.Head!.Header).IsEip7778Enabled, Is.False);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 1000, Gas = 300_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data![0].Calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(result.Data![0].GasUsed, Is.EqualTo(GasCostOf.Transaction));
        }
    }

    /// <summary>
    /// Regression test for #12692: under EIP-7928 the block-access-list path must honour
    /// <c>validation:false</c>. Routing its tx processors through the simulate adapter makes the BAL
    /// path pick <c>Trace</c> (skipping sender validation) instead of always calling <c>Execute</c>,
    /// so a call carrying a stale nonce still simulates successfully when validation is off.
    /// </summary>
    [TestCase(true, ErrorCodes.NonceTooHigh, TestName = "validation=true rejects wrong nonce on BAL path")]
    [TestCase(false, null, TestName = "validation=false skips nonce validation on BAL path")]
    public async Task eth_simulateV1_honours_validation_flag_on_bal_path(bool validation, int? expectedErrorCode)
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        // Funded sender, zero gas price (no fee pre-validation), but a nonce far ahead of the account's:
        // only skipped validation (Trace) lets it through.
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 100_000, GasPrice = UInt256.Zero, Nonce = 99 }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        if (expectedErrorCode is null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
                Assert.That(result.Data![0].Calls.First().Error, Is.Null);
            }
        }
        else
        {
            Assert.That(result.ErrorCode, Is.EqualTo(expectedErrorCode.Value));
        }
    }

    /// <summary>
    /// EIP-2681: a sender at the maximum nonce fails the request with or without validation, on the EIP-7928 path
    /// (Amsterdam) and on the sequential one (Osaka), instead of wrapping the nonce to 0.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_rejects_sender_at_max_nonce([Values] bool validation, [Values] bool balPath)
    {
        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether, Nonce = ulong.MaxValue } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 100_000, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 100_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InternalError));
    }

    /// <summary>
    /// An omitted nonce is read when the call runs, so a call after one with an explicit nonce from the same sender
    /// takes the next nonce, as in geth's <c>sanitizeCall</c>.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_fills_an_omitted_nonce_after_an_explicit_one([Values] bool validation, [Values] bool balPath)
    {
        const ulong accountNonce = 4;
        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether, Nonce = accountNonce } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero, Nonce = accountNonce },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            ReturnFullTransactionObjects = true,
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        TransactionForRpc[] transactions = result.Data![0].Transactions!.Full!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0].Calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(transactions.Select(static t => ((LegacyTransactionForRpc)t).Nonce), Is.EqualTo(new ulong?[] { accountNonce, accountNonce + 1 }));
            Assert.That(transactions.Select(static t => t.Hash), Is.EqualTo(transactions.Select(static t => t.ToTransaction().Data!.CalculateHash())));
        }
    }

    /// <summary>
    /// A call whose explicit gas is above the gas the block can still include fails the request with
    /// <c>-38015</c>, with or without validation, instead of running past the block gas limit.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_rejects_explicit_gas_above_remaining_block_gas([Values] bool validation, [Values] bool balPath)
    {
        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = 50_000, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                        { TestItem.AddressB, new AccountOverride { Code = Bytes.FromHexString("0x5b600056") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.BlockGasLimitReached));
    }

    public enum FeeOrderCall { OnOsaka, OnAmsterdamWithBlockAccessLists, BlobOnShanghai, BlobWithoutBlobFeeCapOnShanghai, SetCodeOnCancun }

    public enum FailureBeforeFeeOrder { None, BlockGasOfTheCall, BlockGasOfAnEarlierCall, Nonce, MaxSenderNonce }

    /// <summary>
    /// As in geth, a priority fee above the fee cap fails the call when it runs: after the block gas and nonce checks,
    /// and before the fork check of a blob or set-code call.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_checks_the_fee_order_after_the_block_gas_limit_and_the_nonce(
        [Values] FeeOrderCall feeOrderCall, [Values] bool validation, [Values] FailureBeforeFeeOrder failure)
    {
        using TestRpcBlockchain chain = feeOrderCall switch
        {
            FeeOrderCall.OnAmsterdamWithBlockAccessLists => await BuildAmsterdamBalChain(),
            FeeOrderCall.BlobOnShanghai or FeeOrderCall.BlobWithoutBlobFeeCapOnShanghai => await EthRpcSimulateTestsBase.CreateChain(Shanghai.Instance),
            FeeOrderCall.SetCodeOnCancun => await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance),
            _ => await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance)
        };
        EIP1559TransactionForRpc call = feeOrderCall switch
        {
            FeeOrderCall.BlobOnShanghai => new BlobTransactionForRpc { BlobVersionedHashes = [[0x01, .. new byte[31]]], MaxFeePerBlobGas = 1 },
            FeeOrderCall.BlobWithoutBlobFeeCapOnShanghai => new BlobTransactionForRpc { BlobVersionedHashes = [[0x01, .. new byte[31]]] },
            FeeOrderCall.SetCodeOnCancun => new SetCodeTransactionForRpc { AuthorizationList = new AuthorizationListForRpc() },
            _ => new EIP1559TransactionForRpc()
        };
        call.From = TestItem.AddressA;
        call.To = TestItem.AddressB;
        call.Gas = failure == FailureBeforeFeeOrder.BlockGasOfTheCall ? 100_000UL : 21_000UL;
        call.Nonce = failure == FailureBeforeFeeOrder.Nonce ? 1_000UL : null;
        call.MaxFeePerGas = 1;
        call.MaxPriorityFeePerGas = 2;
        TransactionForRpc[] calls = failure == FailureBeforeFeeOrder.BlockGasOfAnEarlierCall
            ? [new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero }, call]
            : [call];
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = 50_000, BaseFeePerGas = 0 },
                    StateOverrides = failure == FailureBeforeFeeOrder.MaxSenderNonce
                        ? new Dictionary<Address, AccountOverride> { { TestItem.AddressA, new AccountOverride { Nonce = ulong.MaxValue } } }
                        : null,
                    Calls = calls
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        int expectedCode = failure switch
        {
            FailureBeforeFeeOrder.BlockGasOfTheCall or FailureBeforeFeeOrder.BlockGasOfAnEarlierCall => ErrorCodes.BlockGasLimitReached,
            FailureBeforeFeeOrder.Nonce when validation => ErrorCodes.NonceTooHigh,
            FailureBeforeFeeOrder.MaxSenderNonce => ErrorCodes.InternalError,
            _ => ErrorCodes.InvalidParams
        };
        Assert.That(result.ErrorCode, Is.EqualTo(expectedCode), result.Result.Error);
    }

    /// <summary>
    /// A frame call's wrong account nonce comes before its fee order, unless the call uses EIP-8250 nonce keys. The fee order
    /// reports the requested fee cap, not the one the frame transaction derives from its budget.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_checks_the_fee_order_of_a_frame_call_after_its_account_nonce([Values] bool nonceKeys)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Eip8250Prototype.Instance);
        FrameTransactionForRpc call = new()
        {
            From = TestItem.AddressA,
            To = TestItem.AddressA,
            Nonce = 0,
            NonceKeys = nonceKeys ? [1] : null,
            MaxFeePerGas = 1_000_000,
            MaxPriorityFeePerGas = 1_000_001,
            Frames =
            [
                new FrameForRpc { Mode = (byte)FrameMode.Verify, Flags = (byte)FrameFlags.ApproveExecutionAndPayment, ExecutionGas = 50_000 },
                new FrameForRpc { Mode = (byte)FrameMode.Sender, Target = TestItem.AddressB, ExecutionGas = 50_000 },
            ],
        };
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride> { { TestItem.AddressA, new AccountOverride { Nonce = 5 } } },
                    Calls = [call]
                }
            ],
            Validation = true
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(nonceKeys ? ErrorCodes.InvalidParams : ErrorCodes.NonceTooLow), result.Result.Error);
            Assert.That(result.Result.Error, nonceKeys
                ? Is.EqualTo(RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(1_000_000, 1_000_001))
                : Does.StartWith("nonce too low"));
        }
    }

    /// <summary>
    /// Regression test for #12692: under EIP-7928 the block-access-list path must enforce the
    /// <c>JsonRpc.GasCap</c> budget across the calls of a request. The clamp to the running
    /// <c>TotalGasLeft</c> lives in the simulate adapter, so with a tight cap the second call is
    /// clamped below intrinsic gas and rejected. Without the adapter the cap is ignored and both
    /// calls run with their full requested gas.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_enforces_gas_cap_across_calls_on_bal_path()
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        // Under Amsterdam (EIP-2780) the intrinsic for this value-free transfer is TX_BASE_COST 12000 +
        // cold-account 2600 = 14600. With GasCap 20000 the first call leaves 5400 < 14600, so the second
        // call — clamped to the remaining budget — is rejected below intrinsic. (Pinned so a reprice that
        // pushes two calls under the cap can't silently make this pass without exercising the clamp.)
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 20_000, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 20_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = true
        };

        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder, new JsonRpcConfig { GasCap = 20_000, Timeout = -1 }, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        // With the budget enforced, the first call spends most of it and the second call's clamped
        // gas falls below intrinsic. Without the adapter both calls run unclamped and the request succeeds.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.IntrinsicGas));
        }
    }

    private static IEnumerable<TestCaseData> MissingGasBudgetCases()
    {
        // A GasCap of 0 is "uncapped" (GasCapExtensions.EffectiveGasCap), so the block budget is what binds;
        // 100M sits below the block budget and binds ahead of it.
        (ulong BlockGasLimit, ulong GasCap, string Dimension)[] budgets =
        [
            (5_000_000UL, 0UL, "a small block's gas budget (execution dimension)"),
            (30_000_000UL, 0UL, "a realistic block's gas budget (state dimension)"),
            (0x200000000UL, 0UL, "a block budget above the EIP-8037 total cap"),
            (0x200000000UL, 100_000_000UL, "the RPC gas cap when it is below the block budget")
        ];

        foreach ((ulong blockGasLimit, ulong gasCap, string dimension) in budgets)
        {
            foreach (bool validation in new[] { true, false })
            {
                yield return new TestCaseData(blockGasLimit, gasCap, validation)
                    .SetName($"no-gas call fits {dimension}, validation {validation}");
            }
        }
    }

    /// <summary>
    /// #12692 (item 1): a no-gas call defaults to the budget still available rather than to the raw
    /// RPC <c>GasCap</c>, even above EIP-8037's <c>TX_MAX_TOTAL_GAS_LIMIT</c>, which eth_simulateV1 does not apply.
    /// </summary>
    /// <remarks>
    /// The cases pin the distinct limits the clamp can resolve to. The <c>GasCap</c> values dropped here sat
    /// above their case's block budget, so they resolved to that budget like the cases already listed.
    /// </remarks>
    [TestCaseSource(nameof(MissingGasBudgetCases))]
    public async Task eth_simulateV1_defaults_missing_gas_to_available_budget(ulong blockGasLimit, ulong gasCap, bool validation)
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();
        chain.RpcConfig.GasCap = gasCap;

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = blockGasLimit },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data![0].Calls.First().Error, Is.Null);
        }
    }

    /// <summary>
    /// EIP-7825's execution-gas cap is enforced by <c>GasLimitCapTxValidator</c> and the gas estimator, never by the
    /// transaction processor, so <see cref="SimulateTransactionProcessorAdapter"/> must not clamp the no-gas default
    /// by it. 16,777,216 sits below a typical block gas limit, so clamping there would silently under-execute a
    /// gas-less call against a block that can afford far more.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_defaults_missing_gas_above_the_eip7825_execution_cap()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);
        chain.RpcConfig.GasCap = Eip7825Constants.DefaultTxGasLimitCap * 4;

        SimulatePayload<TransactionForRpc> payload = EthRpcSimulateTestsBase.CreateGasProbePayload();
        payload.BlockStateCalls![0].BlockOverrides =
            new BlockOverride { GasLimit = Eip7825Constants.DefaultTxGasLimitCap * 2 };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        UInt256 gasAvailable = new(result.Data.First().Calls.First().ReturnData!, isBigEndian: true);
        Assert.That(gasAvailable, Is.GreaterThan((UInt256)Eip7825Constants.DefaultTxGasLimitCap),
            $"gas available ({gasAvailable}) should reflect the block budget, not the EIP-7825 execution-gas cap");
    }

    /// <summary>
    /// After EIP-8037, <c>validation: false</c> lifts the TX_MAX_GAS_LIMIT cap on execution gas, so the whole gas limit is
    /// execution gas. With validation the protocol cap applies and the rest goes into the state gas reservoir.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_lifts_the_execution_gas_cap_only_without_validation([Values] bool validation, [Values] bool balPath)
    {
        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Amsterdam.Instance);
        chain.RpcConfig.GasCap = Eip7825Constants.DefaultTxGasLimitCap * 4;

        SimulatePayload<TransactionForRpc> payload = EthRpcSimulateTestsBase.CreateGasProbePayload();
        payload.BlockStateCalls![0].BlockOverrides =
            new BlockOverride { GasLimit = Eip7825Constants.DefaultTxGasLimitCap * 2, BaseFeePerGas = 0 };
        payload.Validation = validation;

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That((bool)result.Result, Is.True, result.Result.ToString());

        UInt256 gasAvailable = new(result.Data.First().Calls.First().ReturnData!, isBigEndian: true);
        Assert.That(gasAvailable, validation
            ? Is.LessThan((UInt256)Eip7825Constants.DefaultTxGasLimitCap)
            : Is.GreaterThan((UInt256)Eip7825Constants.DefaultTxGasLimitCap));
    }

    /// <summary>
    /// #12692 (item 1): the no-gas default tracks the running budget, so multiple gas-less calls in one block all fit.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_defaults_missing_gas_for_multiple_calls_on_bal_path()
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = true
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

#pragma warning disable NUnit2045 // The operation must succeed before accessing its result.
        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
#pragma warning restore NUnit2045
        Assert.That(result.Data![0].Calls.All(static c => c.Error is null), Is.True);
    }

    [Test]
    public async Task eth_simulateV1_clamps_omitted_gas_to_remaining_state_budget(
        [Values] bool eip8037Enabled,
        [Values] bool validation)
    {
        IReleaseSpec spec = eip8037Enabled ? Amsterdam.Instance : Osaka.Instance;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(spec);
        SimulatePayload<TransactionForRpc> payload = CreateTwoSstorePayload(secondGas: null, validation);

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        SimulateBlockResult<SimulateCallResult> block = result.Data![0];
        SimulateCallResult[] calls = block.Calls.ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Error, Is.Null);
            Assert.That(calls.Select(static call => call.GasUsed), Is.All.Not.Null);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[1].Error, eip8037Enabled ? Is.Not.Null : Is.Null);
            if (eip8037Enabled)
            {
                Assert.That(calls[1].GasUsed, Is.EqualTo(RemainingStateGasAfterSstore));
            }

            Assert.That(block.GasLimit, Is.EqualTo(StateGasBlockLimit));
        }
    }

    /// <summary>
    /// A call that omits <c>gas</c> defaults to the gas the block can still include, even when that is below its intrinsic gas.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_rejects_default_gas_clamped_below_intrinsic_gas([Values] bool validation)
    {
        const ulong blockGasLimit = 2 * GasCostOf.Transaction - 1;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = blockGasLimit, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = GasCostOf.Transaction, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.IntrinsicGas));
            Assert.That(result.Result.Error, Is.EqualTo($"err: intrinsic gas too low: have {GasCostOf.Transaction - 1}, want {GasCostOf.Transaction} (supplied gas {GasCostOf.Transaction - 1})"));
        }
    }

    /// <summary>
    /// The block budget checks an explicit <c>gas</c> as requested, before the RPC gas cap clamps it.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_checks_explicit_gas_against_the_block_before_the_gas_cap([Values] bool validation)
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);
        chain.RpcConfig.GasCap = 30_000;
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = 50_000, BaseFeePerGas = 0 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, Value = 0, Gas = 100_000, GasPrice = UInt256.Zero }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.BlockGasLimitReached));
    }

    [Test]
    public async Task eth_simulateV1_reports_two_state_writes_in_block_gas_used()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Amsterdam.Instance);
        const ulong blockGasLimit = 250_000;
        SimulatePayload<TransactionForRpc> payload = CreateTwoSstorePayload(secondGas: blockGasLimit - (ulong)GasCostOf.SSetState, validation: false);
        payload.BlockStateCalls![0].BlockOverrides!.GasLimit = blockGasLimit;

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        SimulateBlockResult<SimulateCallResult> block = result.Data![0];
        SimulateCallResult[] calls = block.Calls.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static call => call.Error), Is.All.Null);
            Assert.That(calls.Select(static call => call.GasUsed), Is.All.Not.Null);
            Assert.That(block.GasLimit, Is.EqualTo(blockGasLimit));
            Assert.That(block.GasUsed, Is.EqualTo(2 * (ulong)GasCostOf.SSetState));
        }
    }

    [TestCase(RemainingStateGasAfterSstore, Core.ResultType.Success, TestName = "state budget exact fit is admitted")]
    [TestCase(RemainingStateGasAfterSstore + 1, Core.ResultType.Failure, TestName = "state budget exceeded by one is rejected")]
    public async Task eth_simulateV1_enforces_remaining_state_budget_at_inclusion(ulong secondGas, Core.ResultType expectedResult)
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();
        SimulatePayload<TransactionForRpc> payload = CreateTwoSstorePayload(secondGas, validation: true);

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(expectedResult));
        if (expectedResult == Core.ResultType.Success)
        {
            SimulateCallResult[] calls = result.Data![0].Calls.ToArray();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(calls[0].Error, Is.Null);
                Assert.That(calls[1].Error, Is.Not.Null);
                Assert.That(calls[1].GasUsed, Is.EqualTo(secondGas));
            }
        }
        else
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.BlockGasLimitReached));
        }
    }

    /// <summary>
    /// A storage write spends far more state gas than execution gas, so a request cap depleted by the
    /// execution dimension alone lets one request burn a multiple of <c>JsonRpc.GasCap</c>.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_request_gas_cap_counts_state_gas()
    {
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();
        SimulatePayload<TransactionForRpc> payload = CreateTwoSstorePayload(secondGas: null, validation: false);
        // A block budget above the request cap, so only the cap can leave the second write short.
        payload.BlockStateCalls![0].BlockOverrides!.GasLimit = 2 * StateGasBlockLimit;

        // Each write costs ~125k: SSetState 97_920 of state gas plus ~27k of execution. The cap admits the
        // first and leaves the second short only while both dimensions deplete it; counting execution alone
        // would leave ~173k and let both writes through, spending ~250k against a 200k cap.
        SimulateTxExecutor<SimulateCallResult> executor = new(chain.Bridge, chain.BlockFinder,
            new JsonRpcConfig { GasCap = TwoSstoreRequestGasCap, Timeout = -1 }, chain.SpecProvider, new SimulateBlockMutatorTracerFactory());
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = executor.Execute(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
        SimulateCallResult[] calls = result.Data![0].Calls.ToArray();
        ulong totalGasUsed = 0;
        foreach (SimulateCallResult call in calls)
        {
            totalGasUsed += call.GasUsed ?? 0;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].Error, Is.Null);
            Assert.That(calls[1].Error, Is.Not.Null, "the second write must exhaust the request budget");
            Assert.That(totalGasUsed, Is.LessThanOrEqualTo(TwoSstoreRequestGasCap));
        }
    }

    private static SimulatePayload<TransactionForRpc> CreateTwoSstorePayload(ulong? secondGas, bool validation)
    {
        byte[] secondSlot = new byte[32];
        secondSlot[^1] = 1;
        return new SimulatePayload<TransactionForRpc>
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { GasLimit = StateGasBlockLimit },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                        { TestItem.AddressC, new AccountOverride { Code = Bytes.FromHexString("0x600160003555") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressC, Gas = StateGasBlockLimit, GasPrice = UInt256.Zero, Input = new byte[32] },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressC, Gas = secondGas, GasPrice = UInt256.Zero, Input = secondSlot }
                    ]
                }
            ],
            Validation = validation
        };
    }

    /// <summary>
    /// Regression test: simulated block <c>gasUsed</c> must preserve the EIP-8037 maximum of the
    /// cumulative execution and state dimensions instead of reporting only execution gas.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_reports_multidimensional_block_gas_used(
        [Values] bool eip8037Enabled,
        [Values] bool validation)
    {
        IReleaseSpec spec = eip8037Enabled ? Amsterdam.Instance : Amsterdam.NoEip8037Instance;
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(spec);
        // CreateChain re-wraps the spec (OverridableSpecProvider/OverridableReleaseSpec), so pin the
        // flag the chain actually resolved rather than the literal that was passed in.
        Assert.That(chain.SpecProvider.GetSpec(chain.BlockTree.Head!.Header).IsEip8037Enabled, Is.EqualTo(eip8037Enabled));

        SimulatePayload<TransactionForRpc> payload = CreateTwoStorageWritesPayload(validation);
        if (!eip8037Enabled)
        {
            // Setting and then clearing one slot earns a refund, which separates block gas from receipt gas.
            BlockStateCall<TransactionForRpc> blockStateCall = payload.BlockStateCalls![0];
            blockStateCall.StateOverrides!.Add(TestItem.AddressD, new AccountOverride { Code = Bytes.FromHexString("0x60016000556000600055") });
            blockStateCall.Calls = [.. blockStateCall.Calls!, new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressD, Gas = 200_000, GasPrice = UInt256.Zero }];
        }

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success));
            Assert.That(result.Data, Is.Not.Null);
        }
        SimulateBlockResult<SimulateCallResult> block = result.Data![0];
        SimulateCallResult[] calls = block.Calls.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static call => call.Error), Is.All.Null);
            Assert.That(calls.Select(static call => call.GasUsed), Is.All.Not.Null);
        }

        // Calldata: tx 1 passes 32 zero bytes, tx 2 passes 31 zero bytes and one non-zero byte.
        const ulong cumulativeIntrinsicGas = 2 * (GasCostOf.TransactionEip2780 + Eip8038Constants.ColdAccountAccess)
            + (32 + 31) * GasCostOf.TxDataZero + GasCostOf.TxDataNonZeroEip2028;
        const ulong cumulativeOpcodeGas = 2 * (3 * GasCostOf.VeryLow + Eip8038Constants.ColdStorageAccess);
        const ulong cumulativeExecutionGas = cumulativeIntrinsicGas + cumulativeOpcodeGas + 2 * Eip8038Constants.StorageWrite;
        const ulong cumulativeStateGas = 2 * (ulong)GasCostOf.SSetState;

        ulong cumulativePaidGas = calls.Aggregate(0UL, static (total, call) => total + call.GasUsed!.Value);

        using (Assert.EnterMultipleScope())
        {
            if (eip8037Enabled)
            {
                Assert.That(cumulativePaidGas, Is.EqualTo(cumulativeExecutionGas + cumulativeStateGas));
                Assert.That(cumulativeStateGas, Is.GreaterThan(cumulativeExecutionGas));
                Assert.That(block.GasUsed, Is.EqualTo(cumulativeStateGas));
            }
            else
            {
                // EIP-7778: block gas is counted before refunds, receipt gas after them.
                Assert.That(block.GasUsed, Is.GreaterThan(cumulativePaidGas));
            }
        }
    }

    /// <summary>
    /// Regression test: the next simulated block's EIP-1559 base fee must be derived from the parent's
    /// EIP-8037 <c>gasUsed</c> (max of both dimensions), so a state-dominated parent above the gas target raises it.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_child_base_fee_uses_multidimensional_parent_gas_used()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Amsterdam.Instance);

        // Gas target 180_000 sits between the execution (54_486) and state (195_840) dimensions.
        SimulatePayload<TransactionForRpc> payload = CreateTwoStorageWritesPayload(
            validation: true, new BlockOverride { GasLimit = 360_000, BaseFeePerGas = 1.GWei });
        payload.BlockStateCalls!.Add(new() { Calls = [] });

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data![0].Calls.Select(static call => call.Error), Is.All.Null);
            Assert.That(result.Data[0].GasUsed, Is.EqualTo(2 * (ulong)GasCostOf.SSetState));
            // 1 gwei + 1 gwei * (195_840 - 180_000) / 180_000 / 8
            Assert.That(result.Data[1].BaseFeePerGas, Is.EqualTo((UInt256)1_011_000_000));
        }
    }

    private static SimulatePayload<TransactionForRpc> CreateTwoStorageWritesPayload(bool validation, BlockOverride? blockOverrides = null)
    {
        UInt256 gasPrice = blockOverrides?.BaseFeePerGas ?? UInt256.Zero;
        byte[] secondSlot = new byte[32];
        secondSlot[^1] = 1;
        return new SimulatePayload<TransactionForRpc>
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = blockOverrides,
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                        { TestItem.AddressC, new AccountOverride { Code = Bytes.FromHexString("0x600160003555") } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressC, Gas = 200_000, GasPrice = gasPrice, Input = new byte[32] },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressC, Gas = 200_000, GasPrice = gasPrice, Input = secondSlot }
                    ]
                }
            ],
            Validation = validation
        };
    }

    /// <summary>
    /// Regression test: blob tx rejected when <c>maxFeePerBlobGas</c> is below the <c>blobBaseFee</c>
    /// block override. The decorated calculator must be used for validation, not the static
    /// <c>BlobGasCalculator.TryCalculateFeePerBlobGas</c> which reads from the raw header.
    /// </summary>
    /// <remarks>
    /// With <c>validation = false</c>, <see cref="ProcessingOptions.NoValidation"/> is set but
    /// <c>ShouldValidateGas</c> still returns <c>true</c> when <c>MaxFeePerGas != 0</c>, so the
    /// blob fee cap check runs regardless and the result is identical(mirrors geth).
    /// </remarks>
    [TestCase(true, false, TestName = "validation=true rejects blob tx when maxFeePerBlobGas below blobBaseFee override")]
    [TestCase(false, false, TestName = "validation=false rejects blob tx when maxFeePerBlobGas below blobBaseFee override")]
    [TestCase(true, true, TestName = "validation=true rejects blob tx when an omitted maxFeePerBlobGas is below blobBaseFee override")]
    public async Task eth_simulateV1_blob_tx_rejected_when_max_fee_per_blob_gas_below_block_override(bool validation, bool blobFeeCapOmitted)
    {
        // excessBlobGas=0 so the static calculator gives feePerBlobGas=1 (would pass),
        // but the blobBaseFee override is 11 > maxFeePerBlobGas=10, so must fail.
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance);

        byte[] validHash = new byte[32];
        validHash[0] = 0x01;
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { BlobBaseFee = 11, BaseFeePerGas = 1 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new BlobTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressB,
                            MaxFeePerGas = 1_000_000_000,
                            MaxPriorityFeePerGas = 1,
                            MaxFeePerBlobGas = blobFeeCapOmitted ? null : 10,
                            BlobVersionedHashes = [validHash],
                            GasPrice = null
                        }
                    ]
                }
            ],
            Validation = validation
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InsufficientFunds));
            Assert.That(result.Result.Error, Is.EqualTo(SimulateErrorMessages.InsufficientFunds));
        }
    }

    /// <summary>
    /// Regression test: with or without validation the blob base fee is the EIP-4844 fee, here the minimum since
    /// <c>excessBlobGas</c> is zero, unless <c>blobBaseFee</c> overrides it (execution-apis#1068). A blob call
    /// without a blob fee cap pays no blob fee but still reads the block's fee.
    /// </summary>
    [TestCase(false, null, 1, false, TestName = "validation=false reads the EIP-4844 blob base fee")]
    [TestCase(false, null, 1, true, TestName = "validation=false reads the EIP-4844 blob base fee in a zero-cap blob call")]
    [TestCase(false, 2, 2, false, TestName = "validation=false reads the blobBaseFee override")]
    [TestCase(true, null, 1, false, TestName = "validation=true reads the EIP-4844 blob base fee")]
    public async Task eth_simulateV1_blob_base_fee_follows_validation_mode(bool validation, int? blobBaseFee, int expected, bool zeroCapBlobCall)
    {
        Address blobBaseFeeProbe = new("0xc200000000000000000000000000000000000000");
        // BLOBBASEFEE PUSH0 MSTORE PUSH1 0x20 PUSH0 RETURN
        byte[] probeBytecode = Bytes.FromHexString("0x4a5f5260205ff3");

        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { BlobBaseFee = (UInt256?)blobBaseFee },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } },
                        { blobBaseFeeProbe, new AccountOverride { Code = probeBytecode } }
                    },
                    Calls =
                    [
                        zeroCapBlobCall
                            ? new BlobTransactionForRpc
                            {
                                From = TestItem.AddressA,
                                To = blobBaseFeeProbe,
                                MaxFeePerGas = 1_000_000_000,
                                MaxPriorityFeePerGas = 0,
                                MaxFeePerBlobGas = 0,
                                BlobVersionedHashes = [ValidBlobVersionedHash],
                                GasPrice = null
                            }
                            : new EIP1559TransactionForRpc
                            {
                                From = TestItem.AddressA,
                                To = blobBaseFeeProbe,
                                MaxFeePerGas = 1_000_000_000,
                                MaxPriorityFeePerGas = 0,
                                GasPrice = null
                            }
                    ]
                }
            ],
            Validation = validation
        };

        SimulateCallResult call = SimulateSingleBlock(chain, payload).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Error, Is.Null);
            Assert.That(new UInt256(call.ReturnData, isBigEndian: true), Is.EqualTo((UInt256)expected));
        }
    }

    private static readonly byte[] ValidBlobVersionedHash = Bytes.FromHexString("0x0100000000000000000000000000000000000000000000000000000000000000");

    /// <summary>
    /// Regression test: without validation a blob call with a zero or omitted <c>maxFeePerBlobGas</c> is accepted
    /// and pays no blob fee, though the block's blob base fee is not zero, while a positive cap pays the block's
    /// EIP-4844 fee, here the minimum since <c>excessBlobGas</c> is zero.
    /// </summary>
    [TestCase(null, 0ul, TestName = "omitted blob fee cap pays no blob fee")]
    [TestCase(0, 0ul, TestName = "zero blob fee cap pays no blob fee")]
    [TestCase(1, Eip4844Constants.GasPerBlob, TestName = "positive blob fee cap pays the EIP-4844 blob fee")]
    public async Task eth_simulateV1_charges_blob_fee_without_validation(int? maxFeePerBlobGas, ulong expectedBlobFee)
    {
        UInt256 initialBalance = 1.Ether;
        Address balanceProbe = new("0xc200000000000000000000000000000000000000");

        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance);

        // PUSH20 <AddressA> BALANCE PUSH0 MSTORE PUSH1 0x20 PUSH0 RETURN
        byte[] probeBytecode = Bytes.Concat(Bytes.FromHexString("0x73"), TestItem.AddressA.Bytes, Bytes.FromHexString("0x315f5260205ff3"));
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = initialBalance } },
                        { TestItem.AddressB, new AccountOverride { Balance = initialBalance } },
                        { balanceProbe, new AccountOverride { Code = probeBytecode } }
                    },
                    Calls =
                    [
                        new BlobTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressC,
                            MaxFeePerGas = 0,
                            MaxPriorityFeePerGas = 0,
                            MaxFeePerBlobGas = (UInt256?)maxFeePerBlobGas,
                            BlobVersionedHashes = [ValidBlobVersionedHash],
                            GasPrice = null
                        },
                        new EIP1559TransactionForRpc
                        {
                            From = TestItem.AddressB,
                            To = balanceProbe,
                            MaxFeePerGas = 0,
                            MaxPriorityFeePerGas = 0,
                            GasPrice = null
                        }
                    ]
                }
            ],
            Validation = false
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(new UInt256(calls[1].ReturnData, isBigEndian: true), Is.EqualTo(initialBalance - expectedBlobFee));
        }
    }

    /// <summary>
    /// Regression test: without validation a positive <c>maxFeePerBlobGas</c> below the block's blob base fee is
    /// still rejected.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_rejects_blob_fee_cap_below_blob_base_fee_without_validation()
    {
        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Cancun.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { BlobBaseFee = 2 },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                    },
                    Calls =
                    [
                        new BlobTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressC,
                            MaxFeePerGas = 0,
                            MaxPriorityFeePerGas = 0,
                            MaxFeePerBlobGas = 1,
                            BlobVersionedHashes = [ValidBlobVersionedHash],
                            GasPrice = null
                        }
                    ]
                }
            ],
            Validation = false
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InsufficientFunds));
            Assert.That(result.Result.Error, Is.EqualTo(SimulateErrorMessages.InsufficientFunds));
        }
    }

    private static readonly Address Return42Contract = new("0xc300000000000000000000000000000000000000");
    // PUSH1 0x2a PUSH0 MSTORE PUSH1 0x20 PUSH0 RETURN
    private static readonly byte[] Return42Code = Bytes.FromHexString("0x602a5f5260205ff3");
    // ecrecover(hash, v, r, s) input whose signer is 0xb11cad98ad3f8114e0b3a1f6e7228bc8424df48a.
    private static readonly byte[] EcrecoverInput = Bytes.FromHexString("0x1c8aff950685c2ed4bc3174f3472287b56d9517b9c948127319a09a7a36deac8000000000000000000000000000000000000000000000000000000000000001cb7cf302145348387b9e69fde82d8e634a0f8761e78da3bfa059efced97cbed0d2a66b69167cafe0ccfc726aec6ee393fea3cf0e4f3f9c394705e0f56d9bfe1c9");

    /// <summary>Runs a one-block simulation, asserts that it succeeds and returns the block's call results.</summary>
    private static SimulateCallResult[] SimulateSingleBlock(TestRpcBlockchain chain, SimulatePayload<TransactionForRpc> payload)
    {
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        return result.Data![0].Calls.ToArray();
    }

    /// <summary>
    /// Regression test: under EIP-7928 each call runs on a per-transaction processor, which must charge the
    /// blob fee at the <c>blobBaseFee</c> override rather than at the fee derived from <c>excessBlobGas</c>.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_charges_blob_fee_at_block_override_on_bal_path([Values(0, 3)] int blobBaseFee)
    {
        const ulong baseFee = 0xf;
        UInt256 initialBalance = 1.Ether;
        Address balanceProbe = new("0xc200000000000000000000000000000000000000");

        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        byte[] validHash = new byte[32];
        validHash[0] = 0x01;
        // PUSH20 <AddressA> BALANCE PUSH0 MSTORE PUSH1 0x20 PUSH0 RETURN
        byte[] probeBytecode = Bytes.Concat(Bytes.FromHexString("0x73"), TestItem.AddressA.Bytes, Bytes.FromHexString("0x315f5260205ff3"));
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    BlockOverrides = new BlockOverride { BlobBaseFee = (UInt256)blobBaseFee, BaseFeePerGas = baseFee },
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressA, new AccountOverride { Balance = initialBalance } },
                        { TestItem.AddressB, new AccountOverride { Balance = initialBalance } },
                        { balanceProbe, new AccountOverride { Code = probeBytecode } }
                    },
                    Calls =
                    [
                        new BlobTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressC,
                            MaxFeePerGas = baseFee,
                            MaxPriorityFeePerGas = 0,
                            MaxFeePerBlobGas = 10,
                            BlobVersionedHashes = [validHash],
                            GasPrice = null
                        },
                        new EIP1559TransactionForRpc
                        {
                            From = TestItem.AddressB,
                            To = balanceProbe,
                            MaxFeePerGas = baseFee,
                            MaxPriorityFeePerGas = 0,
                            GasPrice = null
                        }
                    ]
                }
            ],
            Validation = true
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);
        Assert.That(calls.Select(static c => c.Error), Is.All.Null);
        UInt256 expected = initialBalance - calls[0].GasUsed!.Value * baseFee - Eip4844Constants.GasPerBlob * (UInt256)blobBaseFee;
        Assert.That(new UInt256(calls[1].ReturnData, isBigEndian: true), Is.EqualTo(expected));
    }

    /// <summary>
    /// Regression test: under EIP-7928 each call runs on a per-transaction processor, whose code repository must
    /// see <c>movePrecompileToAddress</c>. The moved-to address runs the precompile; the original address does not.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_moves_precompile_on_bal_path()
    {
        Address movedTo = Address.FromNumber(0x123456);
        byte[] signer = Bytes.FromHexString("0x000000000000000000000000b11cad98ad3f8114e0b3a1f6e7228bc8424df48a");

        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { Address.FromNumber(1), new AccountOverride { MovePrecompileToAddress = movedTo } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = movedTo, Input = EcrecoverInput, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = Address.FromNumber(1), Input = EcrecoverInput, GasPrice = UInt256.Zero }
                    ]
                }
            ]
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls[0].ReturnData, Is.EqualTo(signer));
            Assert.That(calls[1].ReturnData, Is.Empty);
        }
    }

    /// <summary>
    /// Under EIP-7928 a delegation designation at a moved precompile's origin resolves like on any other account: to
    /// the target's code, and to empty code when the target is a precompile (EIP-7702).
    /// </summary>
    [TestCase("0xc300000000000000000000000000000000000000", true, TestName = "designation at a moved origin runs the target's code")]
    [TestCase("0x0000000000000000000000000000000000000004", false, TestName = "designation at a moved origin to a precompile runs empty code")]
    public async Task eth_simulateV1_resolves_designation_at_moved_precompile_origin_on_bal_path(string target, bool expectReturn42)
    {
        Address origin = Address.FromNumber(1);
        byte[] designation = Bytes.Concat(Eip7702Constants.DelegationHeader, new Address(target).Bytes);

        using TestRpcBlockchain chain = await BuildAmsterdamBalChain();

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { origin, new AccountOverride { MovePrecompileToAddress = Address.FromNumber(0x123456), Code = designation } },
                        { Return42Contract, new AccountOverride { Code = Return42Code } }
                    },
                    Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = origin, Input = EcrecoverInput, GasPrice = UInt256.Zero }]
                }
            ]
        };

        SimulateCallResult call = SimulateSingleBlock(chain, payload).Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(call.Error, Is.Null);
            Assert.That(call.ReturnData, expectReturn42 ? Is.EqualTo(new UInt256(42).ToBigEndian()) : Is.Empty);
        }
    }

    /// <summary>
    /// Regression test: as in geth, any override of a precompile's address turns it into an ordinary account, which
    /// runs its code instead of the precompile, both when called and through a delegation, on the EIP-7928 path and on
    /// the sequential one.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_overridden_precompile_address_runs_code([Values] bool balPath, [Values] bool overrideCode)
    {
        Address identity = Address.FromNumber(4);
        Address delegator = new("0xc400000000000000000000000000000000000000");

        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { identity, overrideCode ? new AccountOverride { Code = Return42Code } : new AccountOverride { Balance = 1.Ether } },
                        { delegator, new AccountOverride { Code = Bytes.Concat(Eip7702Constants.DelegationHeader, identity.Bytes) } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = identity, Input = EcrecoverInput, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = delegator, Input = EcrecoverInput, GasPrice = UInt256.Zero }
                    ]
                }
            ]
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(calls.Select(static c => c.ReturnData), overrideCode ? Is.All.EqualTo(new UInt256(42).ToBigEndian()) : Is.All.Empty);
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public async Task eth_simulateV1_runs_code_adopted_at_overridden_precompile_address_on_bal_path()
    {
        Address precompile = new(BalPrecompileOverrideCases.Origin);
        LegacyTransactionForRpc Call() => new() { From = TestItem.AddressB, To = precompile, Gas = 200_000, GasPrice = UInt256.Zero };
        using TestRpcBlockchain chain = await BuildAmsterdamBalChain(setCodeFrom: true);
        BalPrecompileOverrideCases.AssertSetCodeFromOnBalPath(chain.SpecProvider, chain.BlockTree.Head!.Header);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { precompile, new AccountOverride { Code = BalPrecompileOverrideCases.AdoptingCode } },
                        { new Address(BalPrecompileOverrideCases.SetCodeSource), new AccountOverride { Code = Bytes.FromHexString(BalPrecompileOverrideCases.Return42) } }
                    },
                    Calls = [Call(), Call()]
                }
            ],
            Validation = false
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> blocks = result.Data!;
        Assert.That(blocks, Has.Count.EqualTo(1));
        SimulateCallResult[] calls = [.. blocks[0].Calls];
        Assert.That(calls, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Status), Is.All.EqualTo((ulong)ResultType.Success));
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(calls.Select(static c => c.ReturnData), Is.EqualTo(new[] { new UInt256(7).ToBigEndian(), new UInt256(42).ToBigEndian() }));
        }
    }

    /// <summary>
    /// Regression test: as in geth, precompile moves and overrides last for their own block only. The next block
    /// starts from the spec's precompiles, even when it has no overrides, while a delegation to an overridden
    /// precompile address still runs the code left there in the state.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_precompile_overrides_do_not_carry_into_next_block([Values] bool balPath)
    {
        Address ecrecover = Address.FromNumber(1);
        Address identity = Address.FromNumber(4);
        Address movedTo = Address.FromNumber(0x123456);
        Address delegator = new("0xc400000000000000000000000000000000000000");
        byte[] signer = Bytes.FromHexString("0x000000000000000000000000b11cad98ad3f8114e0b3a1f6e7228bc8424df48a");

        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { ecrecover, new AccountOverride { MovePrecompileToAddress = movedTo } },
                        { identity, new AccountOverride { Code = Return42Code } },
                        { delegator, new AccountOverride { Code = Bytes.Concat(Eip7702Constants.DelegationHeader, identity.Bytes) } }
                    }
                },
                new()
                {
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = movedTo, Input = EcrecoverInput, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = ecrecover, Input = EcrecoverInput, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = identity, Input = EcrecoverInput, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = delegator, Input = EcrecoverInput, GasPrice = UInt256.Zero }
                    ]
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        SimulateCallResult[] calls = result.Data![1].Calls.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(calls[0].ReturnData, Is.Empty);
            Assert.That(calls[1].ReturnData, Is.EqualTo(signer));
            Assert.That(calls[2].ReturnData, Is.EqualTo(EcrecoverInput));
            Assert.That(calls[3].ReturnData, Is.EqualTo(new UInt256(42).ToBigEndian()));
        }
    }

    /// <summary>Regression test: as in geth, a precompile cannot be moved onto an account that is overridden itself.</summary>
    [Test]
    public async Task eth_simulateV1_rejects_moving_precompile_onto_overridden_account()
    {
        Address movedTo = Address.FromNumber(0x123456);

        using TestRpcBlockchain chain = await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { Address.FromNumber(1), new AccountOverride { MovePrecompileToAddress = movedTo } },
                        { movedTo, new AccountOverride { Balance = 1.Ether } }
                    }
                }
            ]
        };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        Assert.That(result.Result.Error, Is.EqualTo($"account {movedTo} is already overridden"));
    }

    /// <summary>
    /// Regression test: a delegation to a move destination runs empty code (EIP-7702), both from the transaction and
    /// from a nested <c>CALL</c>, on the EIP-7928 path and on the sequential one. A plain call to the destination
    /// still runs the precompile.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_delegation_to_moved_precompile_runs_empty_code([Values] bool balPath)
    {
        Address movedTo = Address.FromNumber(0x123456);
        Address delegator = new("0xc400000000000000000000000000000000000000");
        Address nestedCaller = new("0xc500000000000000000000000000000000000000");
        byte[] input = Bytes.FromHexString("0x1234");
        // CALL(gas, delegator, 0, 0, 0x20, 0, 0x20) POP; return RETURNDATASIZE as a word.
        byte[] nestedCallerCode = Bytes.Concat(
            Bytes.FromHexString("0x60205f60205f5f73"), delegator.Bytes, Bytes.FromHexString("0x5af1503d5f5260205ff3"));

        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { Address.FromNumber(4), new AccountOverride { MovePrecompileToAddress = movedTo } },
                        { delegator, new AccountOverride { Code = Bytes.Concat(Eip7702Constants.DelegationHeader, movedTo.Bytes) } },
                        { nestedCaller, new AccountOverride { Code = nestedCallerCode } }
                    },
                    Calls =
                    [
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = delegator, Input = input, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = nestedCaller, GasPrice = UInt256.Zero },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = movedTo, Input = input, GasPrice = UInt256.Zero }
                    ]
                }
            ]
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(calls[0].ReturnData, Is.Empty);
            Assert.That(calls[1].ReturnData, Is.EqualTo(UInt256.Zero.ToBigEndian()));
            Assert.That(calls[2].ReturnData, Is.EqualTo(input));
        }
    }

    /// <summary>
    /// An EIP-7702 delegation set by one call must be visible to the next call, even when the authority's code was
    /// overridden: an override is a pre-state write, not a layer over the state.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_delegation_replaces_code_override([Values] bool balPath)
    {
        using TestRpcBlockchain chain = balPath ? await BuildAmsterdamBalChain() : await EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

        AuthorizationTuple authorization = new EthereumEcdsa(chain.SpecProvider.ChainId)
            .Sign(TestItem.PrivateKeyB, chain.SpecProvider.ChainId, Return42Contract, 0);
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls =
            [
                new()
                {
                    StateOverrides = new Dictionary<Address, AccountOverride>
                    {
                        { TestItem.AddressB, new AccountOverride { Code = [] } },
                        { Return42Contract, new AccountOverride { Code = Return42Code } }
                    },
                    Calls =
                    [
                        new SetCodeTransactionForRpc
                        {
                            From = TestItem.AddressA,
                            To = TestItem.AddressC,
                            AuthorizationList = AuthorizationListForRpc.FromAuthorizationList([authorization]),
                            MaxFeePerGas = 0,
                            MaxPriorityFeePerGas = 0,
                            GasPrice = null
                        },
                        new LegacyTransactionForRpc { From = TestItem.AddressA, To = TestItem.AddressB, GasPrice = UInt256.Zero }
                    ]
                }
            ]
        };

        SimulateCallResult[] calls = SimulateSingleBlock(chain, payload);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(new UInt256(calls[1].ReturnData, isBigEndian: true), Is.EqualTo((UInt256)42));
        }
    }

    private static readonly Address FreshAccountSender = TestItem.AddressD;
    private static readonly PrivateKey FreshAuthorityKey = TestItem.PrivateKeys[200];
    private static readonly Address FreshAccount = new("0xd100000000000000000000000000000000000000");
    private static readonly Address StopContract = new("0xc400000000000000000000000000000000000000");

    /// <summary>
    /// eth_simulateV1 charges the accounts a call creates as eth_call does: a fresh EIP-7702 authority that is also the
    /// call target, and a value transfer to a fresh account, pay NEW_ACCOUNT (EIP-8037 state gas on Amsterdam), and an
    /// authority that does not exist earns no EIP-7702 refund (Osaka). A fresh sender that authorizes itself exists by
    /// then, its nonce bumped first, so it pays neither. With one gas short the call fails, or is rejected, in both.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_charges_a_fresh_account_like_eth_call(
        [Values("Osaka", "Amsterdam")] string fork,
        [Values("authority is target", "authority is sender", "value transfer")] string scenario,
        [Values] bool tightGas,
        [Values] bool validation)
    {
        using TestRpcBlockchain chain = await BuildFreshAccountChain(fork);
        TransactionForRpc CreateCall(ulong gas) => scenario switch
        {
            "authority is target" => CreateAuthorizationCall(chain, FreshAuthorityKey.Address, gas),
            "authority is sender" => CreateAuthorizationCall(chain, TestItem.AddressB, gas, from: FreshAuthorityKey.Address, authorizationNonce: 1),
            _ => new LegacyTransactionForRpc { From = FreshAccountSender, To = FreshAccount, Value = 1, Gas = gas, GasPrice = UInt256.Zero }
        };

        ulong gas = 400_000;
        if (tightGas)
        {
            CallOutput ample = CallLikeEthCall(chain, CreateCall(gas));
            Assert.That(ample.Error, Is.Null);
            gas = ample.GasSpent - 1;
        }

        CallOutput expected = CallLikeEthCall(chain, CreateCall(gas));
        if (expected.InputError)
        {
            // One gas short of a charge that is intrinsic gas is rejected before execution.
#pragma warning disable NUnit2045 // The tight-gas prerequisite must hold before running the failure simulation.
            Assert.That(tightGas, Is.True, expected.Error);
#pragma warning restore NUnit2045
            Assert.That(RunFreshAccountSimulation(chain, validation, [CreateCall(gas)]).Result.ResultType, Is.EqualTo(Core.ResultType.Failure));
            return;
        }

        SimulateCallResult actual = SimulateFreshAccountBlocks(chain, validation, [CreateCall(gas)])[0].Calls.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual.GasUsed, Is.EqualTo(expected.GasSpent));
            Assert.That(actual.Status, Is.EqualTo(expected.Error is null ? 1UL : 0UL), expected.Error);
            if (fork == "Amsterdam" && !tightGas)
            {
                Assert.That(actual.GasUsed, scenario == "authority is sender"
                    ? Is.LessThan((ulong)GasCostOf.NewAccountState)
                    : Is.GreaterThan((ulong)GasCostOf.NewAccountState));
            }
        }
    }

    /// <summary>
    /// A fresh EIP-7702 authority stays fresh for the call that authorizes it when a later call in the block targets it
    /// or is sent by it.
    /// </summary>
    [Test]
    public async Task eth_simulateV1_charges_a_fresh_authority_that_a_later_call_uses(
        [Values("Osaka", "Amsterdam")] string fork,
        [Values] bool laterCallSentByAuthority,
        [Values] bool validation)
    {
        using TestRpcBlockchain chain = await BuildFreshAccountChain(fork);
        CallOutput expected = CallLikeEthCall(chain, CreateAuthorizationCall(chain, TestItem.AddressB, 400_000));

        SimulateCallResult[] calls = SimulateFreshAccountBlocks(chain, validation,
        [
            CreateAuthorizationCall(chain, TestItem.AddressB, 400_000),
            laterCallSentByAuthority
                ? new LegacyTransactionForRpc { From = FreshAuthorityKey.Address, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero }
                : new LegacyTransactionForRpc { From = FreshAccountSender, To = FreshAuthorityKey.Address, Gas = 100_000, GasPrice = UInt256.Zero }
        ])[0].Calls.ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected.Error, Is.Null);
            Assert.That(calls.Select(static c => c.Error), Is.All.Null);
            Assert.That(calls[0].GasUsed, Is.EqualTo(expected.GasSpent));
        }
    }

    /// <summary>
    /// A call to a fresh account leaves no account behind: the block's state root is the one a zero-value call to an
    /// existing account gives, and a later block still charges that address as a fresh EIP-7702 authority. A zero-value
    /// call touches the account, so EIP-158 would delete an empty one; a value transfer one gas short of EIP-8037
    /// NEW_ACCOUNT runs out of gas without touching it, so an empty account created before the block would stay.
    /// </summary>
    [TestCase("Osaka", false, false)]
    [TestCase("Osaka", false, true)]
    [TestCase("Amsterdam", false, false)]
    [TestCase("Amsterdam", false, true)]
    [TestCase("Amsterdam", true, false)]
    [TestCase("Amsterdam", true, true)]
    public async Task eth_simulateV1_call_to_a_fresh_account_leaves_no_account(string fork, bool transferRunsOutOfGas, bool validation)
    {
        using TestRpcBlockchain chain = await BuildFreshAccountChain(fork);
        Address authority = FreshAuthorityKey.Address;
        CallOutput expected = CallLikeEthCall(chain, CreateAuthorizationCall(chain, TestItem.AddressB, 400_000));

        LegacyTransactionForRpc CreateTransfer(ulong gas) =>
            new() { From = FreshAccountSender, To = authority, Value = transferRunsOutOfGas ? UInt256.One : UInt256.Zero, Gas = gas, GasPrice = UInt256.Zero };
        ulong gas = transferRunsOutOfGas ? CallLikeEthCall(chain, CreateTransfer(100_000)).GasSpent - 1 : 100_000;

        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> toFresh = SimulateFreshAccountBlocks(chain, validation,
            [CreateTransfer(gas)],
            [CreateAuthorizationCall(chain, TestItem.AddressB, 400_000)]);
        IReadOnlyList<SimulateBlockResult<SimulateCallResult>> toExisting = SimulateFreshAccountBlocks(chain, validation,
            [new LegacyTransactionForRpc { From = FreshAccountSender, To = TestItem.AddressB, Gas = 100_000, GasPrice = UInt256.Zero }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expected.Error, Is.Null);
            Assert.That(toFresh[0].Calls.Single().Status, Is.EqualTo(transferRunsOutOfGas ? 0UL : 1UL));
            Assert.That(toFresh[1].Calls.Single().Error, Is.Null);
            Assert.That(toFresh[0].StateRoot, Is.EqualTo(toExisting[0].StateRoot));
            Assert.That(toFresh[1].Calls.Single().GasUsed, Is.EqualTo(expected.GasSpent));
        }
    }

    private static Task<TestRpcBlockchain> BuildFreshAccountChain(string fork) =>
        fork == "Amsterdam" ? BuildAmsterdamBalChain() : EthRpcSimulateTestsBase.CreateChain(Osaka.Instance);

    private static Dictionary<Address, AccountOverride> FreshAccountStateOverrides() => new()
    {
        { FreshAccountSender, new AccountOverride { Balance = 1.Ether } },
        { StopContract, new AccountOverride { Code = [0x00] } }
    };

    /// <summary>
    /// A call from <paramref name="from"/> (<see cref="FreshAccountSender"/> by default) to <paramref name="to"/> that
    /// delegates <see cref="FreshAuthorityKey"/> to <see cref="StopContract"/>.
    /// </summary>
    private static SetCodeTransactionForRpc CreateAuthorizationCall(
        TestRpcBlockchain chain, Address to, ulong gas, Address? from = null, ulong authorizationNonce = 0)
    {
        AuthorizationTuple authorization = new EthereumEcdsa(chain.SpecProvider.ChainId)
            .Sign(FreshAuthorityKey, chain.SpecProvider.ChainId, StopContract, authorizationNonce);
        return new SetCodeTransactionForRpc
        {
            From = from ?? FreshAccountSender,
            To = to,
            Gas = gas,
            AuthorizationList = AuthorizationListForRpc.FromAuthorizationList([authorization]),
            MaxFeePerGas = 0,
            MaxPriorityFeePerGas = 0,
            GasPrice = null
        };
    }

    /// <summary>Runs <paramref name="call"/> through the eth_call path, on the head state with the same overrides as the simulation.</summary>
    private static CallOutput CallLikeEthCall(TestRpcBlockchain chain, TransactionForRpc call) =>
        chain.Bridge.Call(chain.BlockTree.Head!.Header, call.ToTransaction().Data!, FreshAccountStateOverrides());

    private static IReadOnlyList<SimulateBlockResult<SimulateCallResult>> SimulateFreshAccountBlocks(
        TestRpcBlockchain chain, bool validation, params TransactionForRpc[][] blocks)
    {
        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result = RunFreshAccountSimulation(chain, validation, blocks);
        Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.Error);
        return result.Data!;
    }

    private static ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> RunFreshAccountSimulation(
        TestRpcBlockchain chain, bool validation, params TransactionForRpc[][] blocks)
    {
        SimulatePayload<TransactionForRpc> payload = new()
        {
            BlockStateCalls = blocks.Select((calls, i) => new BlockStateCall<TransactionForRpc>
            {
                BlockOverrides = new BlockOverride { BaseFeePerGas = 0 },
                StateOverrides = i == 0 ? FreshAccountStateOverrides() : null,
                Calls = calls
            }).ToList(),
            Validation = validation
        };

        return chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);
    }

    /// <summary>
    /// Regression test for #13683: under EIP-7843 <c>SLOTNUM</c> must return a value instead of faulting
    /// with an invalid instruction, and the value must advance block by block across a multi-block
    /// simulation. Covers an already-post-fork chain, a pre-fork head whose block override activates the
    /// fork, and a chain whose spec carries a beacon genesis, where the slot is the beacon chain's own.
    /// </summary>
    [TestCase(false, false, TestName = "slotnum_on_post_activation_chain")]
    [TestCase(true, false, TestName = "slotnum_with_time_override_activating_the_fork")]
    [TestCase(false, true, TestName = "slotnum_derived_from_the_beacon_genesis")]
    public async Task eth_simulateV1_slotnum_returns_a_slot_advancing_per_block(bool crossFork, bool withBeaconGenesis)
    {
        const int blockCount = 3;

        using TestRpcBlockchain chain = await BuildSlotnumChain(crossFork, withBeaconGenesis);
        ulong? firstBlockTime = crossFork ? SlotnumAmsterdamTimestamp : null;
        ulong firstSlot = withBeaconGenesis ? SlotnumHeadBeaconSlot + 1 : 0;
        if (crossFork)
        {
            Assert.That(chain.BlockFinder.Head!.Header.Timestamp, Is.LessThan(SlotnumAmsterdamTimestamp));
        }

        // The residual case #13683 is about: there is no slot on the head for the simulation to inherit.
        Assert.That(chain.BlockFinder.Head!.Header.SlotNumber, Is.Null);

        Address contract = new("0xc200000000000000000000000000000000000000");
        // SLOTNUM PUSH0 MSTORE PUSH1 0x20 PUSH0 RETURN — returns the slot number as a 32-byte word.
        byte[] probeBytecode = Bytes.FromHexString("0x4b5f5260205ff3");

        List<BlockStateCall<TransactionForRpc>> blockStateCalls = [with(blockCount)];
        for (int i = 0; i < blockCount; i++)
        {
            blockStateCalls.Add(new BlockStateCall<TransactionForRpc>
            {
                BlockOverrides = i == 0 && firstBlockTime is not null ? new BlockOverride { Time = firstBlockTime } : null,
                StateOverrides = new Dictionary<Address, AccountOverride>
                {
                    { contract, new AccountOverride { Code = probeBytecode } },
                    { TestItem.AddressA, new AccountOverride { Balance = 1.Ether } }
                },
                Calls = [new LegacyTransactionForRpc { From = TestItem.AddressA, To = contract, Gas = 200_000, GasPrice = UInt256.Zero }]
            });
        }

        SimulatePayload<TransactionForRpc> payload = new() { BlockStateCalls = blockStateCalls };

        ResultWrapper<IReadOnlyList<SimulateBlockResult<SimulateCallResult>>> result =
            chain.EthRpcModule.eth_simulateV1(payload, BlockParameter.Latest);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(Core.ResultType.Success), result.Result.ToString());
            Assert.That(result.Data, Has.Count.EqualTo(blockCount));
        }

        for (int i = 0; i < blockCount; i++)
        {
            SimulateCallResult call = result.Data[i].Calls.First();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(call.Status, Is.EqualTo((ulong)ResultType.Success), call.Error?.Message);
                Assert.That(call.ReturnData, Is.Not.Null);
            }
            UInt256 returnedSlot = new(call.ReturnData!, isBigEndian: true);
            Assert.That((ulong)returnedSlot, Is.EqualTo(firstSlot + (ulong)i), $"SLOTNUM in simulated block {i}");
        }
    }

    private const ulong SlotnumAmsterdamTimestamp = 2_000_000_000;
    private const ulong MainnetSecondsPerSlot = 12;
    private const ulong SlotnumHeadBeaconSlot =
        (MainnetSpecProvider.OsakaBlockTimestamp - MainnetSpecProvider.BeaconChainGenesisTimestampConst) / MainnetSecondsPerSlot;

    private static async Task<TestRpcBlockchain> BuildSlotnumChain(bool crossFork, bool withBeaconGenesis)
    {
        if (withBeaconGenesis)
        {
            TestSpecProvider specProvider = new(Amsterdam.Instance) { AllowTestChainOverride = false };
            TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(new TestRpcBlockchain()).Build(specProvider);
            ulong secondsPerSlot = chain.Container.Resolve<IBlocksConfig>().SecondsPerSlot;
            // Place the beacon genesis so the head sits on mainnet's Osaka activation slot.
            specProvider.BeaconChainGenesisTimestamp = chain.BlockFinder.Head!.Header.Timestamp - SlotnumHeadBeaconSlot * secondsPerSlot;
            return chain;
        }

        if (crossFork)
        {
            CustomSpecProvider specProvider = new(
                ((ForkActivation)0, Prague.Instance),
                (ForkActivation.TimestampOnly(SlotnumAmsterdamTimestamp), Amsterdam.Instance));
            specProvider.UpdateMergeTransitionInfo(0, 0);
            return await TestRpcBlockchain.ForTest(new GenesisOnlyRpcBlockchain()).Build(specProvider);
        }

        return await BuildAmsterdamBalChain();
    }

    private sealed class BlockRecordingSimulateTracer(ISpecProvider specProvider) : SimulateBlockTracer(false, specProvider)
    {
        public List<Block> Blocks { get; } = [];

        public override void StartNewBlockTrace(Block block)
        {
            Blocks.Add(block);
            base.StartNewBlockTrace(block);
        }
    }

    private sealed class FixedTracerFactory(IBlockTracer<SimulateCallResult> tracer) : ISimulateBlockTracerFactory<SimulateCallResult>
    {
        public IBlockTracer<SimulateCallResult> CreateSimulateBlockTracer(bool isTracingLogs, IWorldState worldState, ISpecProvider spec, BlockHeader block) => tracer;
    }
}
