// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Abi;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.Int256;
using Nethermind.Core.Specs;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Newtonsoft.Json.Linq;
using Nethermind.JsonRpc.Test.Data;
using NSubstitute;
using NUnit.Framework;
using Nethermind.Core.Messages;
using Nethermind.Trie.PruningTrieStore;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private const ulong Eip8037NewAccountTransferGas = GasCostOf.TransactionEip2780
        + Eip8038Constants.ColdAccountAccess
        + GasCostOf.TxValueCostEip2780
        + (ulong)GasCostOf.NewAccountState;
    private const string FreshRecipientAddress = "0xc278000000000000000000000000000000000000";

    [Test]
    public async Task Successive_calls_do_not_share_block_overrides()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        Address target = TestItem.AddressB;
        Dictionary<Address, AccountOverride> overrides = new()
        {
            [target] = new() { Code = Prepare.EvmCode.Op(Instruction.TIMESTAMP).MSTORE(0).RETURN(0, 32).Done }
        };
        ulong timestamp = ctx.Test.BlockTree.Head!.Timestamp;
        foreach (ulong? time in new ulong?[] { timestamp + 1, null, timestamp + 2, null })
        {
            BlockOverride? blockOverride = time is null ? null : new() { Time = time };
            ResultWrapper<HexBytes> result = ctx.Test.EthRpcModule.eth_call(ProbeCall(target, gasPrice: null), null, overrides, blockOverride);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
                Assert.That(new UInt256(result.Data.Bytes.Span, isBigEndian: true), Is.EqualTo((UInt256)(time ?? timestamp)));
            }
        }
    }

    [Test]
    public async Task EthCall_FrameTransactions_RequireActivation([Values] bool enabled)
    {
        IReleaseSpec spec = enabled ? Eip8141Prototype.Instance : Osaka.Instance;
        using Context ctx = await Context.Create(new TestSpecProvider(spec));

        string response = await ctx.Test.TestEthRpc("eth_call", UnsignedFrameRequest());

        JToken parsed = JToken.Parse(response);
        if (enabled)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed["error"], Is.Null, response);
                Assert.That(parsed["result"]!.Value<string>(), Is.EqualTo("0x"), response);
            }
        }
        else
        {
            Assert.That(parsed["error"], Is.Not.Null, response);
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(spec.Name)), response);
        }
    }

    [Test]
    public async Task Rpc_accepts_empty_account_override(
        [Values("eth_call", "eth_estimateGas")] string method, [Values("null", "{}")] string accountOverride)
    {
        using Context ctx = await Context.Create();
        const string address = "0x0000000000000000000000000000000000000004";
        Dictionary<string, JsonElement> stateOverrides = new()
        {
            [address] = JsonSerializer.Deserialize<JsonElement>(accountOverride)
        };

        string response = await ctx.Test.TestEthRpc(method, new { to = address, data = "0x1234" }, "latest", stateOverrides);

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"], method == "eth_call" ? Is.EqualTo("0x") : Is.Not.Null.And.Not.Empty, response);
        }
    }

    public record ForkGatedField(string Name, string Fields, IReleaseSpec Before, IReleaseSpec At)
    {
        public override string ToString() => Name;
    }

    // Shaped like trace-interop's fork-*-before and fork-*-at probes: no transaction at the earlier fork can carry these
    // fields, even with zero or empty values, so the call is rejected rather than run without them.
    public static IEnumerable<ForkGatedField> ForkGatedFields() =>
    [
        new("accessList", "\"accessList\":[]", Istanbul.Instance, Berlin.Instance),
        new("maxFeePerGas", "\"maxFeePerGas\":\"0x0\"", Berlin.Instance, London.Instance),
        new("maxPriorityFeePerGas", "\"maxPriorityFeePerGas\":\"0x0\"", Berlin.Instance, London.Instance),
        new("blobVersionedHashes", $"\"blobVersionedHashes\":[\"0x01{new string('0', 62)}\"]", Shanghai.Instance, Cancun.Instance),
        new("authorizationList",
            $"\"authorizationList\":[{{\"chainId\":\"0x1\",\"address\":\"{TestItem.AddressC}\",\"nonce\":\"0x0\",\"yParity\":\"0x0\",\"r\":\"0x1\",\"s\":\"0x1\"}}]",
            Cancun.Instance, Prague.Instance),
    ];

    [Test]
    public async Task Rpc_rejects_fields_before_their_fork(
        [ValueSource(nameof(ForkGatedFields))] ForkGatedField field,
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool active)
    {
        IReleaseSpec spec = active ? field.At : field.Before;
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\",{field.Fields}}}");

        string response = await ctx.Test.TestEthRpc(method, call.RootElement, "latest");

        JToken? error = JToken.Parse(response)["error"];
        if (active)
        {
            Assert.That(error, Is.Null, response);
        }
        else
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error?["code"]?.Value<int>(), Is.Not.Null.And.Not.EqualTo(ErrorCodes.InternalError), response);
                Assert.That(error?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(spec.Name)), response);
            }
        }
    }

    // Trace-interop H14: a defect in any block (fee cap below the priority fee) wins over a field the block's fork lacks.
    [Test]
    public async Task Rpc_reports_fee_cap_order_before_the_fork([Values("eth_call", "eth_estimateGas")] string method)
    {
        ForkGatedField authorizations = ForkGatedFields().Single(static f => f.Name == "authorizationList");
        using Context ctx = await Context.Create(new TestSpecProvider(authorizations.Before));
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\",\"maxFeePerGas\":\"0x1\",\"maxPriorityFeePerGas\":\"0x2\",{authorizations.Fields}}}");

        string response = await ctx.Test.TestEthRpc(method, call.RootElement, "latest");

        Assert.That(JToken.Parse(response)["error"]?["message"]?.Value<string>(),
            Does.Contain(RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(1, 2)), response);
    }

    [Test]
    public async Task Rpc_skips_an_authorization_whose_chain_id_exceeds_64_bits(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));

        async Task<JToken> Call(string chainId)
        {
            using JsonDocument call = JsonDocument.Parse(
                $"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\",\"authorizationList\":[{{\"chainId\":\"{chainId}\",\"address\":\"{TestItem.AddressC}\",\"nonce\":\"0x0\",\"yParity\":\"0x0\",\"r\":\"0x1\",\"s\":\"0x1\"}}]}}");
            return JToken.Parse(await ctx.Test.TestEthRpc(method, call.RootElement, "latest"));
        }

        JToken wrongChain = await Call("0x2");
        JToken wideChain = await Call("0x10000000000000001");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(wideChain["error"], Is.Null, wideChain.ToString());
            Assert.That(JToken.DeepEquals(wideChain["result"], wrongChain["result"]), Is.True, $"{wideChain} vs {wrongChain}");
        }
    }

    [Test]
    public async Task Rpc_rejects_unsupported_call_block_overrides(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values("beaconRoot", "withdrawals", "nonemptyWithdrawals", "both", "null")] string field)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString() };
        object blockOverride = JsonSerializer.Deserialize<object>(field switch
        {
            "beaconRoot" => $"{{\"beaconRoot\":\"{Hash256.Zero}\"}}",
            "withdrawals" => """{"withdrawals": []}""",
            "nonemptyWithdrawals" => $$"""{"withdrawals":[{"index":"0x0","validatorIndex":"0x0","address":"{{TestItem.AddressB}}","amount":"0x1"}]}""",
            "both" => $"{{\"beaconRoot\":\"{TestItem.KeccakA}\",\"withdrawals\":[]}}",
            _ => """{"beaconRoot":null,"withdrawals":null}"""
        })!;

        string response = await ctx.Test.TestEthRpc(method, call, "latest", null, blockOverride);
        JToken? error = JToken.Parse(response)["error"];
        if (field == "null")
        {
            Assert.That(error, Is.Null, response);
            return;
        }
        string rejectedField = field switch { "both" => "beaconRoot", "nonemptyWithdrawals" => "withdrawals", _ => field };
        string expectedMessage = rejectedField == "withdrawals"
            ? BlockOverride.WithdrawalsNotSupported
            : BlockOverride.BeaconRootNotSupported;
        AssertCallBlockOverrideError(error, expectedMessage, response);
    }

    private static void AssertCallBlockOverrideError(JToken? error, string expectedMessage, string response, int expectedCode = ErrorCodes.InvalidParams)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(expectedCode), response);
            Assert.That(error?["message"]?.Value<string>(), Is.EqualTo(expectedMessage), response);
        }
    }

    [Test]
    public async Task Simulation_block_overrides_are_not_rejected_by_call_validation()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object payload = new
        {
            blockStateCalls = new[]
            {
                new
                {
                    blockOverrides = new { withdrawals = Array.Empty<object>() },
                    calls = new[] { new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString() } }
                }
            }
        };

        string response = await ctx.Test.TestEthRpc("eth_simulateV1", payload, "latest");
        JToken result = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result["error"], Is.Null, response);
            Assert.That(result["result"]?[0]?["calls"]?[0]?["status"]?.Value<string>(), Is.EqualTo("0x1"), response);
        }
    }

    [Test]
    public async Task Unsupported_block_overrides_precede_transaction_and_state_override_validation(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool invalidTransactionType)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object call = invalidTransactionType
            ? new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), authorizationList = Array.Empty<object>() }
            : new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), maxFeePerGas = "0x1", maxPriorityFeePerGas = "0x2" };
        if (invalidTransactionType)
        {
            string withoutOverride = await ctx.Test.TestEthRpc(method, call, "latest");
            Assert.That(JToken.Parse(withoutOverride)["error"]?["message"]?.Value<string>(),
                Does.Contain(TxErrorMessages.InvalidTxType(Cancun.Instance.Name)), withoutOverride);
        }
        object stateOverride = new Dictionary<string, object>
        {
            [TestItem.AddressA.ToString()] = new { state = new { }, stateDiff = new { } }
        };
        object blockOverride = new { withdrawals = Array.Empty<object>() };

        string response = await ctx.Test.TestEthRpc(method, call, "latest", stateOverride, blockOverride);
        JToken? error = JToken.Parse(response)["error"];
        AssertCallBlockOverrideError(error, BlockOverride.WithdrawalsNotSupported, response);
    }

    [Test]
    public async Task Rpc_rejects_conflicting_storage_overrides_before_fee_validation(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [Values] bool mixedFees,
        [Values] bool reverse)
    {
        using Context ctx = await Context.Create();
        Dictionary<string, object> call = new() { ["from"] = TestItem.AddressA.ToString(), ["to"] = TestItem.AddressB.ToString() };
        if (mixedFees)
        {
            call["gasPrice"] = "0x1";
            call["maxFeePerGas"] = "0x2";
            string withoutOverride = await ctx.Test.TestEthRpc(method, call, "latest");
            Assert.That(JToken.Parse(withoutOverride)["error"], Is.Not.Null, withoutOverride);
        }
        string[] conflicting = reverse
            ? ["0xc200000000000000000000000000000000000000", "0x000000000000000000000000000000000000dead"]
            : ["0x000000000000000000000000000000000000dead", "0xc200000000000000000000000000000000000000"];
        Dictionary<string, object> stateOverride = conflicting.ToDictionary(static address => address, static object (_) => new { state = new { }, stateDiff = new { } });

        string response = await ctx.Test.TestEthRpc(method, call, "latest", stateOverride);

        AssertCallBlockOverrideError(JToken.Parse(response)["error"], "account 0x000000000000000000000000000000000000dEaD has both 'state' and 'stateDiff'", response);
    }

    [Test]
    public async Task Rpc_applies_a_lone_storage_override(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [Values("state", "stateDiff", null)] string? field)
    {
        using Context ctx = await Context.Create();
        // PUSH1 0 SLOAD ISZERO PUSH1 8 JUMPI STOP JUMPDEST PUSH1 0 DUP1 REVERT: reverts while slot 0 is empty.
        Dictionary<string, object> accountOverride = new() { ["code"] = "0x60005415600857005b600080fd" };
        if (field is not null) accountOverride[field] = new Dictionary<string, string> { [Hash256.Zero.ToString()] = Keccak.OfAnEmptyString.ToString() };
        object stateOverride = new Dictionary<string, object> { [TestItem.AddressC.ToString()] = accountOverride };

        string response = await ctx.Test.TestEthRpc(method, new { from = TestItem.AddressA.ToString(), to = TestItem.AddressC.ToString() }, "latest", stateOverride);

        JToken json = JToken.Parse(response);
        bool reverted = json["error"] is not null || (json["result"] is JObject result && result["error"]?.Type == JTokenType.String);
        Assert.That(reverted, Is.EqualTo(field is null), response);
    }

    [Test]
    public async Task Rpc_resolves_a_call_against_its_block_override(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool dynamicFees)
    {
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Berlin.Instance), ((ForkActivation)1, London.Instance)));
        string fees = dynamicFees ? ",\"maxFeePerGas\":\"0x0\"" : "";
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\"{fees}}}");
        object blockOverride = new { number = "0x0" };

        string response = await ctx.Test.TestEthRpc(method, call.RootElement, "latest", null, blockOverride);

        // Overridden to a Berlin block, a call without fee fields still runs, and one with dynamic fees is rejected.
        JToken? error = JToken.Parse(response)["error"];
        if (dynamicFees)
            Assert.That(error?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(Berlin.Instance.Name)), response);
        else
            Assert.That(error, Is.Null, response);
    }

    /// <summary>
    /// On a block from before the merge a <c>prevRandao</c> override decides PREVRANDAO when the overridden block is from
    /// London on, as in geth's <c>eth_call</c>. The estimate follows the call, although geth's estimator reads the difficulty.
    /// </summary>
    [Test]
    public async Task Rpc_call_on_a_pre_merge_block_takes_a_prevRandao_override_from_London_on(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool london)
    {
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Berlin.Instance), ((ForkActivation)1, London.Instance)),
            configurer: builder => builder.AddSingleton<IPoSSwitcher>(NoPoS.Instance));
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        head.Difficulty = (UInt256)5;
        head.MixHash = TestItem.KeccakH;
        head.IsPostMerge = false;
        // PUSH32 X PREVRANDAO EQ PUSH1 42 JUMPI PUSH1 0 DUP1 REVERT JUMPDEST STOP: stops only when PREVRANDAO is X.
        string code = $"0x7f{TestItem.KeccakA.ToString(false)}4414602a57600080fd5b00";
        object stateOverride = new Dictionary<string, object> { [TestItem.AddressC.ToString()] = new { code } };
        object blockOverride = london ? new { prevRandao = TestItem.KeccakA.ToString() } : new { prevRandao = TestItem.KeccakA.ToString(), number = "0x0" };

        string response = await ctx.Test.TestEthRpc(method, new { from = TestItem.AddressA.ToString(), to = TestItem.AddressC.ToString() }, "latest", stateOverride, blockOverride);

        // Under London the call succeeds. On a Berlin block it reads the difficulty and reverts with no data; any other
        // error fails the test.
        JToken? expectedError = london ? null : JObject.FromObject(new { code = ErrorCodes.ExecutionReverted, message = "execution reverted", data = "0x" });
        Assert.That(JToken.DeepEquals(JToken.Parse(response)["error"], expectedError), Is.True, response);
    }

    [Test]
    public async Task Rpc_call_does_not_mutate_the_cached_header(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool withBlockOverride)
    {
        using Context ctx = await Context.Create();
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        BlockHeader snapshot = head.Clone();
        Bloom bloom = head.Bloom!;
        byte[] bloomBytes = bloom.Bytes.ToArray();
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\"}}");
        object blockOverride = new { gasLimit = "0x1000000", baseFeePerGas = "0x7", blobBaseFee = "0x3", time = $"0x{head.Timestamp + 1:x}" };

        string response = withBlockOverride
            ? await ctx.Test.TestEthRpc(method, call.RootElement, "latest", null, blockOverride)
            : await ctx.Test.TestEthRpc(method, call.RootElement, "latest");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(response)["error"], Is.Null, response);
            Assert.That(head.GasUsed, Is.EqualTo(snapshot.GasUsed));
            Assert.That(head.GasLimit, Is.EqualTo(snapshot.GasLimit));
            Assert.That(head.BaseFeePerGas, Is.EqualTo(snapshot.BaseFeePerGas));
            Assert.That(head.Timestamp, Is.EqualTo(snapshot.Timestamp));
            Assert.That(head.BlobGasUsed, Is.EqualTo(snapshot.BlobGasUsed));
            Assert.That(head.StateRoot, Is.EqualTo(snapshot.StateRoot));
            Assert.That(head.IsPostMerge, Is.EqualTo(snapshot.IsPostMerge));
            Assert.That(head.Bloom, Is.SameAs(bloom));
            Assert.That(bloom.Bytes.ToArray(), Is.EqualTo(bloomBytes));
        }
    }

    [Test]
    public async Task A_lone_blob_fee_cap_is_rejected_in_a_call_and_ignored_in_a_simulation([Values("eth_call", "eth_simulateV1")] string method)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        object call = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), maxFeePerBlobGas = "0x0" };

        string response = method == "eth_call"
            ? await ctx.Test.TestEthRpc(method, call, "latest")
            : await ctx.Test.TestEthRpc(method, new { blockStateCalls = new[] { new { calls = new[] { call } } } });

        // A blob fee cap only describes a blob transaction, which carries at least one versioned hash; eth_simulateV1
        // keeps accepting a lone cap, as its spec fixtures expect.
        JToken? error = JToken.Parse(response)["error"];
        if (method == "eth_call")
            Assert.That(error?["message"]?.Value<string>(), Does.Contain(RpcTransactionErrors.BlobFeeCapWithoutBlobHashes), response);
        else
            Assert.That(error, Is.Null, response);
    }

    [Test]
    public async Task Eth_simulateV1_rejects_dynamic_fees_before_london([Values] bool validation, [Values] bool dynamicFees)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Berlin.Instance));
        object call = dynamicFees
            ? new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString(), maxFeePerGas = "0x0" }
            : new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString() };
        object payload = new { blockStateCalls = new[] { new { calls = new[] { call } } }, validation };

        string response = await ctx.Test.TestEthRpc("eth_simulateV1", payload);

        JToken? error = JToken.Parse(response)["error"];
        if (dynamicFees)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(error?["code"]?.Value<int>(), Is.Not.Null.And.Not.EqualTo(ErrorCodes.InternalError), response);
                Assert.That(error?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(Berlin.Instance.Name)), response);
            }
        }
        else
        {
            Assert.That(error, Is.Null, response);
        }
    }

    [Test]
    public async Task Fill_transaction_is_outside_the_fork_rule([Values] bool estimated)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Berlin.Instance));
        string gas = estimated ? "" : "\"gas\":\"0x5208\",";
        using JsonDocument request = JsonDocument.Parse(
            $"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\",{gas}\"maxFeePerGas\":\"0x1\",\"maxPriorityFeePerGas\":\"0x1\"}}");

        string response = await ctx.Test.TestEthRpc("eth_fillTransaction", request.RootElement);

        // The filled transaction can only be included in a later block, whose fork the head doesn't determine.
        Assert.That(JToken.Parse(response)["error"], Is.Null, response);
    }

    [TestCase("eth_fillTransaction", true)]
    [TestCase("eth_fillTransaction", false)]
    [TestCase("eth_sendTransaction", true)]
    [TestCase("eth_sendTransaction", false)]
    public async Task Fill_transaction_rejects_a_list_the_head_fork_does_not_support(string method, bool authorizationList)
    {
        IReleaseSpec spec = authorizationList ? Cancun.Instance : Istanbul.Instance;
        using Context ctx = await Context.Create(new TestSpecProvider(spec));
        string fields = authorizationList
            ? $"\"maxFeePerGas\":\"0x1\",\"maxPriorityFeePerGas\":\"0x1\",\"authorizationList\":[{{\"chainId\":\"0x1\",\"address\":\"{TestItem.AddressC}\",\"nonce\":\"0x0\",\"yParity\":\"0x0\",\"r\":\"0x1\",\"s\":\"0x1\"}}]"
            : "\"gasPrice\":\"0x1\",\"accessList\":[]";
        using JsonDocument request = JsonDocument.Parse(
            $"{{\"from\":\"{HeldAccount}\",\"to\":\"{TestItem.AddressB}\",{fields}}}");

        string response = await ctx.Test.TestEthRpc(method, request.RootElement);

        JToken? error = JToken.Parse(response)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput), response);
            Assert.That(error?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(spec.Name)), response);
        }
    }

    [Test]
    public async Task Eth_simulateV1_converts_each_call_against_its_simulated_block([Values] bool authorizationsFirst)
    {
        // The head runs Cancun; Prague activates at a timestamp only the second simulated block reaches.
        const ulong pragueTime = 4_000_000_000;
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Cancun.Instance), (new ForkActivation(0, pragueTime), Prague.Instance)));
        object plain = new { from = TestItem.AddressA.ToString(), to = TestItem.AddressB.ToString() };
        object authorizing = new
        {
            from = TestItem.AddressA.ToString(),
            to = TestItem.AddressB.ToString(),
            authorizationList = new[] { new { chainId = "0x1", address = TestItem.AddressC.ToString(), nonce = "0x0", yParity = "0x0", r = "0x1", s = "0x1" } }
        };
        object payload = new
        {
            blockStateCalls = new object[]
            {
                new { calls = new[] { authorizationsFirst ? authorizing : plain } },
                new { blockOverrides = new { time = $"0x{pragueTime:x}" }, calls = new[] { authorizationsFirst ? plain : authorizing } }
            }
        };

        string response = await ctx.Test.TestEthRpc("eth_simulateV1", payload);

        JToken? error = JToken.Parse(response)["error"];
        if (authorizationsFirst)
            Assert.That(error?["message"]?.Value<string>(), Does.Contain(TxErrorMessages.InvalidTxType(Cancun.Instance.Name)), response);
        else
            Assert.That(error, Is.Null, response);
    }

    [Test]
    public async Task Rpc_discards_unobserved_logs(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [Range(0, 4)] int topicCount,
        [Values(0, 128)] int logSize,
        [Values] bool stateOverride)
    {
        Hash256[] topics = new Hash256[topicCount];
        Array.Fill(topics, TestItem.KeccakA);
        byte[] code = Prepare.EvmCode.PushData(7).Op(Instruction.SLOAD).Op(Instruction.POP)
            .PushData(0x42).Log(logSize, 1024, topics)
            .Op(Instruction.MSIZE).PushData(0).Op(Instruction.MSTORE)
            .PushData(32).Op(Instruction.MSTORE)
            .PushData(64).PushData(0).Op(Instruction.RETURN).Done;
        await AssertRpcLogSuppression(method, code, stateOverride, expectLogs: true);
    }

    [Test]
    public async Task Rpc_log_suppression_preserves_failures(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [ValueSource(nameof(FailingRpcLogCode))] byte[] code)
        => await AssertRpcLogSuppression(method, code, stateOverride: true, expectLogs: false);

    private static IEnumerable<byte[]> FailingRpcLogCode()
    {
        yield return Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.LOG4).Done;
        yield return Prepare.EvmCode.PushData(1).PushData(UInt256.MaxValue).Op(Instruction.LOG0).Done;
        yield return Prepare.EvmCode.Log(1_000_000, 0).Done;
        yield return Prepare.EvmCode.Log(128, 1024).PushData(32).PushData(1024).Op(Instruction.REVERT).Done;
    }

    private static async Task AssertRpcLogSuppression(string method, byte[] code, bool stateOverride, bool expectLogs)
    {
        using RpcLogObserver observer = new();
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance), configurer: builder =>
            builder.AddDecorator<ITransactionProcessor>((_, processor) => new LogObservingProcessor(processor, observer)));
        Transaction tx = Build.A.Transaction.WithGasLimit(500_000).WithGasPrice(0)
            .WithTo(stateOverride ? TestItem.AddressB : null)
            .WithData(stateOverride ? [] : code).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(BlockchainIds.Mainnet));
        // An access list request with a zero gas price after London is rejected before it runs.
        if (method == "eth_createAccessList")
            transaction.GasPrice = null;

        object[] parameters = stateOverride
            ? [transaction, "latest", new Dictionary<Address, AccountOverride> { [TestItem.AddressB] = new() { Code = code } }]
            : [transaction, "latest"];

        TestRpcBlockchain test = ctx.Test;
        observer.LogCount = 0;
        string baseline = await test.TestEthRpc(method, parameters);
        int baselineLogs = observer.LogCount;
        observer.SuppressLogs = true;
        observer.LogCount = 0;
        observer.ExecutionCount = 0;
        string optimized = await test.TestEthRpc(method, parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(optimized, Is.EqualTo(baseline));
            Assert.That(observer.ExecutionCount, Is.GreaterThan(0));
            Assert.That(observer.LogCount, Is.Zero);
            if (expectLogs)
            {
                Assert.That(baselineLogs, Is.GreaterThan(0));
                if (method == "eth_createAccessList" && stateOverride)
                    Assert.That(JToken.Parse(optimized)["result"]!["accessList"]!.HasValues, Is.True);
            }
        }
    }

    private sealed class RpcLogObserver : TxTracer
    {
        public override bool IsTracingReceipt => true;
        public override bool IsCollectingLogs => !SuppressLogs;
        public bool SuppressLogs { get; set; }
        public int LogCount { get; set; }
        public int ExecutionCount { get; set; }

        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
            => LogCount += logs.Length;
    }

    private sealed class LogObservingProcessor(ITransactionProcessor inner, RpcLogObserver observer) : ITransactionProcessor
    {
        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
        {
            observer.ExecutionCount++;
            return inner.Process(transaction, new CompositeTxTracer(txTracer, observer), options);
        }

        public void SetBlockExecutionContext(BlockHeader blockHeader) => inner.SetBlockExecutionContext(blockHeader);
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) => inner.SetBlockExecutionContext(in blockExecutionContext);
    }

    [Test]
    public async Task Eth_call_web3_sample()
    {
        using Context ctx = await Context.Create();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"data\": \"{BalanceOfCallData}\", \"to\": \"{BatTokenAddress}\"}}")!;
        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "0x0");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_web3_sample_not_enough_gas_system_account()
    {
        using Context ctx = await Context.Create();
        AssertAccountDoesNotExist(ctx, Address.SystemUser);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"data\": \"{BalanceOfCallData}\", \"to\": \"{BatTokenAddress}\"}}")!;
        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "0x0");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
        AssertAccountDoesNotExist(ctx, Address.SystemUser);
    }

    [Test]
    public async Task Eth_call_web3_should_return_insufficient_balance_error()
    {
        using Context ctx = await Context.Create();
        AssertAccountDoesNotExist(ctx, TestAccount);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\":\"{TestAccountAddress}\",\"gasPrice\":\"0x100000\", \"data\": \"{BalanceOfCallData}\", \"to\": \"{BatTokenAddress}\", \"value\": 500, \"gas\": 1000000}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        JToken parsed = JToken.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain(TxErrorMessages.InsufficientFundsForGas));
        }
        AssertAccountDoesNotExist(ctx, TestAccount);
    }

    /// <summary>
    /// A call with the fields and signature of a signed transaction runs as its <c>from</c>, here a sender with no account, or
    /// as the zero address when <c>from</c> is omitted, as an unsigned call does.
    /// </summary>
    [Test]
    public async Task Rpc_runs_a_signed_call_as_its_from(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList", "eth_simulateV1")] string method, [Values] bool fromOmitted)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));
        Address from = fromOmitted ? Address.Zero : TestItem.AddressF;
        // eth_createAccessList requires a non-zero fee cap; priced, the call names the sender that cannot pay for it.
        bool priced = method == "eth_createAccessList";
        EIP1559TransactionForRpc call = SignedCallScenario.BuildCall(ctx.Test.EthereumEcdsa, ctx.Test.SpecProvider.ChainId, fromOmitted ? null : from, unpriced: !priced);
        // Stops when the caller is `from` and hits an invalid instruction otherwise.
        Dictionary<string, object> stateOverride = new() { [TestItem.AddressB.ToString()] = new { code = $"0x73{from.ToString(false, false)}3314601b57fe5b00" } };

        string response = method == "eth_simulateV1"
            ? await ctx.Test.TestEthRpc(method, new { blockStateCalls = new[] { new { stateOverrides = stateOverride, calls = new[] { call } } }, validation = false })
            : await ctx.Test.TestEthRpc(method, call, "latest", stateOverride);

        JToken parsed = JToken.Parse(response);
        if (priced)
        {
            Assert.That(response, Does.Contain($"insufficient funds for gas * price + value: address {from}").IgnoreCase);
            return;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"], Is.Null, response);
            if (method == "eth_simulateV1") Assert.That((string?)parsed["result"]?[0]?["calls"]?[0]?["status"], Is.EqualTo("0x1"), response);
        }
    }

    [Test]
    public async Task Eth_call_with_r_and_s_but_no_v_reports_the_missing_v()
    {
        using Context ctx = await Context.Create();
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\",\"r\":\"0x1\",\"s\":\"0x2\"}}");

        string response = await ctx.Test.TestEthRpc("eth_call", call.RootElement, "latest");

        Assert.That(response, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":-32000,"message":"missing or invalid v for the signature in r and s"},"id":67}"""));
    }

    [Test]
    public async Task Eth_call_web3_sample_not_enough_gas_other_account()
    {
        using Context ctx = await Context.Create();
        AssertAccountDoesNotExist(ctx, TestAccount);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\":\"{TestAccountAddress}\", \"data\": \"{BalanceOfCallData}\", \"to\": \"{BatTokenAddress}\"}}")!;
        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "0x0");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
        AssertAccountDoesNotExist(ctx, TestAccount);
    }

    [Test]
    public async Task Eth_call_no_sender()
    {
        using Context ctx = await Context.Create();
        LegacyTransactionForRpc transaction = new(new Transaction(), new(BlockchainIds.Mainnet))
        {
            To = TestItem.AddressB,
            Gas = 1000000
        };

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [TestCase("0xfe", "invalid opcode: INVALID", TestName = "Designated invalid opcode")]
    [TestCase("0x0c", "invalid opcode: opcode 0xc not defined", TestName = "Unassigned opcode")]
    [TestCase("0x01", "stack underflow (0 <=> 2)", TestName = "Stack underflow")]
    [TestCase("0x600056", "invalid jump destination", TestName = "Invalid jump destination")]
    public async Task Eth_call_execution_failure_is_reported_with_the_standard_text(string code, string expected)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"0xc200000000000000000000000000000000000000","data":"0x01"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $$$"""{"0xc200000000000000000000000000000000000000":{"code":"{{{code}}}"}}""");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo(expected), serialized);
    }

    [Test]
    public async Task Eth_call_invalid_use_of_an_opcode_the_spec_defines_keeps_its_text()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        // PUSH1 0, PUSH1 0, PUSH1 0, APPROVE: APPROVE outside a frame transaction is a bad instruction.
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"0xc200000000000000000000000000000000000000","data":"0x01"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            """{"0xc200000000000000000000000000000000000000":{"code":"0x600060006000aa"}}""");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo("invalid instruction"), serialized);
    }

    [Test]
    public async Task Eth_call_stack_overflow_is_reported_with_the_standard_text()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance));
        string code = "0x" + string.Concat(Enumerable.Repeat("5f", 1025));
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"0xc200000000000000000000000000000000000000","data":"0x01"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $$$"""{"0xc200000000000000000000000000000000000000":{"code":"{{{code}}}"}}""");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo("stack limit reached 1024 (1023)"), serialized);
    }

    /// <summary>Each call starts from the block's state, whatever an earlier call or run on the same env changed.</summary>
    /// <remarks>
    /// The sender pays for the gas of one run only, and a successful run writes a storage slot that the next run would
    /// return instead of zero. A failed run consumes all its gas, so the rerun that names the failure has the funds only
    /// when it starts from the block's state.
    /// </remarks>
    /// <param name="fails">Whether the call fails with an invalid opcode, which a rerun then names.</param>
    /// <param name="overridesState">Whether the call runs with a state override, in the env that applies it, rather than in a shared env.</param>
    [Test]
    public async Task Eth_call_repeated_starts_from_the_state_of_the_block([Values] bool fails, [Values] bool overridesState)
    {
        const string contract = "0xc200000000000000000000000000000000000000";
        const string sender = "0xc300000000000000000000000000000000000000";
        // Without fails: return slot 0, then write 1 to it. With fails: INVALID.
        string code = fails ? "0xfe" : "0x600054600160005560005260206000f3";
        // With overridesState, the block has STOP, so a run that loses the override fails the assertions.
        string genesisCode = overridesState ? "0x00" : code;
        // 100,000 gas at 1 gwei costs 1e14 wei.
        UInt256 balance = 150_000_000_000_000;
        using Context ctx = await Context.Create(new TestSpecProvider(Osaka.Instance), configurer: builder => builder
            .WithGenesisPostProcessor((_, state) =>
            {
                state.CreateAccount(new Address(sender), balance);
                state.CreateAccount(new Address(contract), UInt256.Zero);
                state.InsertCode(new Address(contract), Bytes.FromHexString(genesisCode), Osaka.Instance);
            }));
        object? transaction = JsonSerializer.Deserialize<object>(
            $$"""{"from":"{{sender}}","to":"{{contract}}","gas":"0x186a0","gasPrice":"0x3b9aca00"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>($$$"""{"{{{contract}}}":{"code":"{{{code}}}"}}""");

        for (int call = 0; call < 3; call++)
        {
            string serialized = overridesState
                ? await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride)
                : await ctx.Test.TestEthRpc("eth_call", transaction, "latest");

            JToken response = JToken.Parse(serialized);
            if (fails)
                Assert.That(response["error"]?["message"]?.Value<string>(), Is.EqualTo("invalid opcode: INVALID"), $"call {call}: {serialized}");
            else
                Assert.That(response["result"]?.Value<string>(), Is.EqualTo("0x" + new string('0', 64)), $"call {call}: {serialized}");
        }
    }

    [Test]
    public async Task Eth_call_no_recipient_should_work_as_init()
    {
        using Context ctx = await Context.Create();
        LegacyTransactionForRpc transaction = new(new Transaction(), new(BlockchainIds.Mainnet))
        {
            From = TestItem.AddressA,
            Input = [1, 2, 3],
            Gas = 1000000
        };

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"stack underflow (0 <=> 2)\"},\"id\":67}"));
    }


    [Test]
    public async Task should_not_reject_transactions_with_deployed_code_when_eip3607_enabled()
    {
        OverridableReleaseSpec releaseSpec = new(London.Instance) { Eip1559TransitionBlock = 1, IsEip3607Enabled = true };
        TestSpecProvider specProvider = new(releaseSpec) { AllowTestChainOverride = false };
        using Context ctx = await Context.Create(specProvider, configurer: builder => builder
            .WithGenesisPostProcessor((block, state) =>
            {
                state.InsertCode(TestItem.AddressA, "H"u8.ToArray(), London.Instance);
            }));

        Transaction tx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet))
        {
            To = TestItem.AddressB,
            GasPrice = 0
        };

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_ethereum_recipient()
    {
        using Context ctx = await Context.Create();
        string serialized = await ctx.Test.TestEthRpc("eth_call",
            "{\"data\":\"0x12\",\"from\":\"0x7301cfa0e1756b71869e93d4e4dca5c7d0eb0aa6\",\"to\":\"ethereum\"}",
            "latest");
        Assert.That(serialized.StartsWith("{\"jsonrpc\":\"2.0\",\"error\""), Is.True);
    }

    [Test]
    public async Task Eth_call_ok()
    {
        using Context ctx = await Context.Create();
        LegacyTransactionForRpc transaction = new(new Transaction(), new(BlockchainIds.Mainnet))
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Gas = 1000000
        };

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_with_blockhash_ok()
    {
        using Context ctx = await Context.Create();
        LegacyTransactionForRpc transaction = new(new Transaction(), new(BlockchainIds.Mainnet))
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB
        };

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "{\"blockHash\":\"0xf0b3f69cbd4e1e8d9b0ef02ff5d1384d18e19d251a4052f5f90bab190c5e8937\"}");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"header not found\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_methods_share_empty_creation_defaults(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));
        ctx.Test.Container.Resolve<IJsonRpcConfig>().EstimateErrorMargin = 0;
        string response = await ctx.Test.TestEthRpc(method,
            new { from = TestItem.AddressA.ToString(), gas = "0x186a0" }, "latest");
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            if (method == "eth_createAccessList")
            {
                Assert.That((string?)json["result"]?["gasUsed"], Is.EqualTo("0xcf08"), response);
                Assert.That(json["result"]?["accessList"], Is.Empty, response);
            }
            else
            {
                Assert.That((string?)json["result"], Is.EqualTo(method == "eth_call" ? "0x" : "0xcf08"), response);
            }
        }
    }


    [Test]
    public async Task Eth_call_create_tx_with_empty_data()
    {
        using Context ctx = await Context.Create();
        LegacyTransactionForRpc transaction = new()
        {
            From = TestItem.AddressA,
            Gas = 100_000
        };
        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_missing_state_after_fast_sync()
    {
        // Simulates pruned/missing patricia state (clears StateDb, persists the pruning trie store); flat has no equivalent.
        using Context ctx = await Context.Create(useFlatDb: false);
        LegacyTransactionForRpc transaction = new(new Transaction(), new(BlockchainIds.Mainnet))
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB
        };

        ctx.Test.Container.Resolve<MainPruningTrieStoreFactory>().PruningTrieStore.PersistCache(CancellationToken.None);
        ctx.Test.StateDb.Clear();

        string serialized =
            await ctx.Test.TestEthRpc("eth_call", transaction, "latest");
        Assert.That(serialized, Does.StartWith("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32002,"));
    }

    [Test]
    public async Task Eth_call_with_accessList()
    {
        using TestRpcBlockchain test = await TestRpcBlockchain.ForTest(SealEngineType.NethDev)
            .Build(new TestSpecProvider(Berlin.Instance));

        (byte[] code, AccessListForRpc accessList) = GetTestAccessList();

        AccessListTransactionForRpc transaction =
            test.JsonSerializer.Deserialize<AccessListTransactionForRpc>(
                $"{{\"type\":\"0x1\", \"data\": \"{code.ToHexString(true)}\"}}")!;

        transaction.AccessList = accessList;
        string serialized = await test.TestEthRpc("eth_call", transaction, "0x0");
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x010203\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_without_gas_pricing()
    {
        using Context ctx = await Context.Create();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{BatTokenAddress}\", \"to\": \"{BatTokenAddress}\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_keeps_explicit_zero_gas_limit()
    {
        using Context ctx = await Context.Create();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"to\": \"{SecondaryTestAddress}\", \"gas\": \"0x0\"}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            JToken.Parse(serialized)["error"]!["message"]!.Value<string>(),
            Does.Contain("intrinsic gas too low"));
    }

    [TestCase(Eip8037NewAccountTransferGas - 1, true)]
    [TestCase(Eip8037NewAccountTransferGas, false)]
    public async Task Eth_call_value_transfer_to_fresh_account_reports_runtime_out_of_gas(ulong gasLimit, bool expectedError)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        LegacyTransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<LegacyTransactionForRpc>(
            $$"""{"from":"{{SecondaryTestAddress}}","to":"{{FreshRecipientAddress}}","value":"0x1","gas":"0x{{gasLimit:X}}"}""")
            ?? throw new InvalidOperationException("Transaction deserialization returned null.");
        object stateOverride = JsonSerializer.Deserialize<object>(
            $"{{\"{SecondaryTestAddress}\":{{\"balance\":\"0xde0b6b3a7640000\"}}}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);
        JToken response = JToken.Parse(serialized);

        if (expectedError)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(response["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
                Assert.That(response["error"]!["message"]!.Value<string>(), Is.EqualTo("out of gas"));
            }
        }
        else
        {
            Assert.That(response["result"]!.Value<string>(), Is.EqualTo("0x"));
        }
    }

    [Test]
    public async Task Eth_call_with_gas_pricing()
    {
        using Context ctx = await Context.Create();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{TestItem.AddressA}\", \"to\": \"{SecondaryTestAddress}\", \"gasPrice\": \"0x10\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_without_gas_pricing_after_1559_legacy()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{TestItem.AddressA}\", \"to\": \"{SecondaryTestAddress}\", \"gasPrice\": \"0x100000000\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_without_gas_pricing_after_1559_new_type_of_transaction()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"to\": \"{SecondaryTestAddress}\", \"type\": \"0x2\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_with_base_fee_opcode_should_return_0()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string dataStr = BaseFeeReturnCode.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"type\": \"0x2\", \"data\": \"{dataStr}\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_with_base_fee_opcode_without_from_address_should_return_0()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string dataStr = BaseFeeReturnCode.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"type\": \"0x2\", \"data\": \"{dataStr}\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x0000000000000000000000000000000000000000000000000000000000000000\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_with_coinbase_opcode_should_return_block_override_fee_recipient()
    {
        using Context ctx = await Context.Create();

        string dataStr = CoinbaseReturnCode.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"data\": \"{dataStr}\"}}")!;
        object? blockOverride = JsonSerializer.Deserialize<object>(
            $"{{\"feeRecipient\":\"{TestItem.AddressC}\"}}");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", null, blockOverride);

        Assert.That(JToken.Parse(serialized).Value<string>("result")!, Is.EqualTo($"0x{new string('0', 24)}{TestItem.AddressC.Bytes.ToHexString()}"));
    }

    [Test]
    public async Task Eth_call_with_value_transfer_without_from_address_should_throw()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string dataStr = BaseFeeReturnCode.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"type\": \"0x2\", \"value\":\"{1.Ether}\", \"data\": \"{dataStr}\"}}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        JToken parsed = JToken.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain(TxErrorMessages.InsufficientFundsForGas));
        }
    }

    [TestCase("wrong-parameters")]
    [TestCase("réverted ✓")]
    [TestCase("a\nb\tc", @"a\nb\tc")]
    public async Task Eth_call_with_revert(string errorMessage, string? jsonEscapedMessage = null)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        AbiSignature<string> errorSignature = new AbiSignature("Error").With(AbiType.String);
        byte[] encodedError = AbiCodec.Encode(errorSignature, errorMessage);
        string abiEncodedErrorMessage = encodedError.ToHexString(true);

        byte[] code = Prepare.EvmCode
            .RevertWithSolidityErrorEncoding(errorMessage)
            .Done;

        string dataStr = code.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $$"""{"from": "{{SecondaryTestAddress}}", "type": "0x2", "data": "{{dataStr}}", "gas": 1000000}""")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(
            serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":3,"message":"execution reverted: {{jsonEscapedMessage ?? errorMessage}}","data":"{{abiEncodedErrorMessage}}"},"id":67}"""));
    }

    [Test]
    public async Task Eth_call_with_custom_error_revert_puts_bytes_only_in_data()
    {
        // When a contract reverts with a custom error (unknown 4-byte selector), message must be
        // plain "execution reverted" and the raw bytes must appear only in data — matching Geth.
        // See: https://github.com/NethermindEth/nethermind/issues/11095
        using Context ctx = await Context.CreateWithLondonEnabled();

        byte[] selector = Keccak.Compute("ActionFailed()").Bytes[..4].ToArray();

        byte[] code = Prepare.EvmCode
            .RevertWithCustomError(selector)
            .Done;

        string dataStr = code.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $$"""{"from": "{{SecondaryTestAddress}}", "type": "0x2", "data": "{{dataStr}}", "gas": 1000000}""")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(
            serialized, Is.EqualTo("""{"jsonrpc":"2.0","error":{"code":3,"message":"execution reverted","data":"0x080a1c27"},"id":67}"""));
    }

    [Test]
    public async Task Eth_call_with_revert_sentinel_string_as_message_still_appends_decoded_message()
    {
        // require(false, "revert") produces Error(string) ABI-encoded with the literal string "revert".
        // The old sentinel-based check would have mistaken this for the Revert sentinel and emitted
        // plain "execution reverted". The raw-byte prefix check fixes this: we see the Error(string)
        // selector in the revert data, so we correctly emit "execution reverted: revert".
        using Context ctx = await Context.CreateWithLondonEnabled();

        AbiSignature<string> errorSignature = new AbiSignature("Error").With(AbiType.String);
        string errorMessage = "revert"; // deliberately equals the sentinel constant
        byte[] encodedError = AbiCodec.Encode(errorSignature, errorMessage);
        string abiEncodedErrorMessage = encodedError.ToHexString(true);

        byte[] code = Prepare.EvmCode
            .RevertWithSolidityErrorEncoding(errorMessage)
            .Done;

        string dataStr = code.ToHexString(true);
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $$"""{"from": "{{SecondaryTestAddress}}", "type": "0x2", "data": "{{dataStr}}", "gas": 1000000}""")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(
            serialized, Is.EqualTo($$"""{"jsonrpc":"2.0","error":{"code":3,"message":"execution reverted: revert","data":"{{abiEncodedErrorMessage}}"},"id":67}"""));
    }

    [TestCase(
        "Nonce override doesn't cause failure",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"nonce":"0x123"}}""",
        """{"jsonrpc":"2.0","result":"0x","id":67}"""
    )]
    [TestCase(
        "Uses account balance from state override",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","value":"0x100"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"balance":"0x100"}}""",
        """{"jsonrpc":"2.0","result":"0x","id":67}"""
    )]
    [TestCase(
        "Executes code from state override",
        """{"from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0xc200000000000000000000000000000000000000","input":"0xf8b2cb4f000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x608060405234801561001057600080fd5b506004361061002b5760003560e01c8063f8b2cb4f14610030575b600080fd5b61004a600480360381019061004591906100e4565b610060565b604051610057919061012a565b60405180910390f35b60008173ffffffffffffffffffffffffffffffffffffffff16319050919050565b600080fd5b600073ffffffffffffffffffffffffffffffffffffffff82169050919050565b60006100b182610086565b9050919050565b6100c1816100a6565b81146100cc57600080fd5b50565b6000813590506100de816100b8565b92915050565b6000602082840312156100fa576100f9610081565b5b6000610108848285016100cf565b91505092915050565b6000819050919050565b61012481610111565b82525050565b600060208201905061013f600083018461011b565b9291505056fea2646970667358221220172c443a163d8a43e018c339d1b749c312c94b6de22835953d960985daf228c764736f6c63430008120033"}}""",
        """{"jsonrpc":"2.0","result":"0x00000000000000000000000000000000000000000000003635c9adc5de9f09e5","id":67}"""
    )]
    [TestCase(
        "Executes precompile using overridden address",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xB6E16D27AC5AB427A7F68900AC5559CE272DC6C37C82B3E052246C82244C50E4000000000000000000000000000000000000000000000000000000000000001C7B8B1991EB44757BC688016D27940DF8FB971D7C87F77A6BC4E938E3202C44037E9267B0AEAA82FA765361918F2D8ABD9CDD86E64AA6F2B81D3C4E0B69A7B055"}""",
        """{"0x0000000000000000000000000000000000000001":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000", "code": "0x"}}""",
        """{"jsonrpc":"2.0","result":"0x000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099","id":67}"""
    )]
    public async Task Eth_call_with_state_override(string name, string transactionJson, string stateOverrideJson, string expectedResult)
    {
        object? transaction = JsonSerializer.Deserialize<object>(transactionJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);

        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse(expectedResult)).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Call_methods_reject_an_invalid_precompile_move_as_invalid_input(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [Values("not a precompile", "onto an overridden account", "onto itself")] string move)
    {
        string stateOverrideJson = move switch
        {
            "not a precompile" => """{"0xc100000000000000000000000000000000000000":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"}}""",
            "onto an overridden account" => """{"0x0000000000000000000000000000000000000004":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"},"0xc200000000000000000000000000000000000000":{"balance":"0x1"}}""",
            _ => """{"0x0000000000000000000000000000000000000004":{"movePrecompileToAddress":"0x0000000000000000000000000000000000000004"}}"""
        };
        object? transaction = JsonSerializer.Deserialize<object>("""{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""");
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc(method, transaction, "latest", JsonSerializer.Deserialize<object>(stateOverrideJson));

        Assert.That(JToken.Parse(serialized)["error"]?["code"]?.Value<int>(), Is.EqualTo(ErrorCodes.InvalidInput), serialized);
    }

    // Geth checks accounts in ascending address order and the move of an account before its storage.
    [TestCase("""{"0xc300000000000000000000000000000000000000":{"state":{},"stateDiff":{}},"0xc100000000000000000000000000000000000000":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"}}""",
        TestName = "Call methods report the invalid entry with the lowest address")]
    [TestCase("""{"0xc100000000000000000000000000000000000000":{"state":{},"stateDiff":{},"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"}}""",
        TestName = "Call methods report an invalid move before a storage conflict")]
    [TestCase("""{"0xc300000000000000000000000000000000000000":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"},"0xc100000000000000000000000000000000000000":{"state":{},"stateDiff":{}}}""",
        "has both 'state' and 'stateDiff'", ErrorCodes.InvalidParams, TestName = "Call methods report a lower storage conflict before an invalid move")]
    public async Task Call_methods_report_the_first_invalid_state_override(string stateOverrideJson, string reason = "is not a precompile", int expectedCode = ErrorCodes.InvalidInput)
    {
        object? transaction = JsonSerializer.Deserialize<object>("""{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""");
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", JsonSerializer.Deserialize<object>(stateOverrideJson));

        JToken? error = JToken.Parse(serialized)["error"];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(error?["code"]?.Value<int>(), Is.EqualTo(expectedCode), serialized);
            Assert.That(error?["message"]?.Value<string>(), Is.EqualTo($"account {new Address("0xc100000000000000000000000000000000000000").ToString(withEip55Checksum: true)} {reason}"), serialized);
        }
    }

    [Test]
    public async Task Call_methods_check_a_precompile_move_against_the_fork_of_the_block_override(
        [Values("eth_call", "eth_estimateGas")] string method,
        [Values] bool intoOsaka)
    {
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Prague.Instance), ((ForkActivation)1, Osaka.Instance)));
        object? transaction = JsonSerializer.Deserialize<object>("""{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000"}""");
        // P256VERIFY is a precompile from Osaka on.
        object? stateOverride = JsonSerializer.Deserialize<object>("""{"0x0000000000000000000000000000000000000100":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000"}}""");
        object blockOverride = new { number = intoOsaka ? "0x1" : "0x0" };

        string serialized = await ctx.Test.TestEthRpc(method, transaction, intoOsaka ? "0x0" : "latest", stateOverride, blockOverride);

        Assert.That(JToken.Parse(serialized)["error"]?["code"]?.Value<int>(), intoOsaka ? Is.Null : Is.EqualTo(ErrorCodes.InvalidInput), serialized);
    }

    [Test]
    public async Task Call_methods_check_account_override_keys(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList", "debug_traceCall")] string method,
        [Values("\"bogusField\":\"0x1\"", "\"Balance\":\"0x2\"", "\"Code\":\"0x00\"")] string key)
    {
        using Context ctx = await Context.Create();
        object? transaction = JsonSerializer.Deserialize<object>("""{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc100000000000000000000000000000000000000"}""");
        string stateOverride = "{\"0xc100000000000000000000000000000000000000\":{\"balance\":\"0x1\"," + key + "}}";

        string serialized = method == "debug_traceCall"
            ? await RpcTest.TestSerializedRequest(ctx.Test.DebugRpcModule, method, transaction, "latest", JsonSerializer.Deserialize<object>("{\"stateOverrides\":" + stateOverride + "}"))
            : await ctx.Test.TestEthRpc(method, transaction, "latest", JsonSerializer.Deserialize<object>(stateOverride));

        // A key in another case names its field, so only a second key for the field or an unknown key is rejected.
        Assert.That(JToken.Parse(serialized)["error"]?["code"]?.Value<int>(), key.StartsWith("\"Code\"") ? Is.Null : Is.EqualTo(ErrorCodes.InvalidParams), serialized);
    }

    [Test]
    public async Task Eth_call_puts_the_higher_of_two_moved_precompiles_at_their_destination([Values] bool higherListedFirst)
    {
        const string ecMul = "\"0x0000000000000000000000000000000000000007\":{\"movePrecompileToAddress\":\"0xc200000000000000000000000000000000000000\"}";
        const string identity = "\"0x0000000000000000000000000000000000000004\":{\"movePrecompileToAddress\":\"0xc200000000000000000000000000000000000000\"}";
        string stateOverrideJson = "{" + (higherListedFirst ? ecMul + "," + identity : identity + "," + ecMul) + "}";
        // On 96 zero bytes, ecMul returns the 64-byte point at infinity and identity returns the 96 bytes.
        object? transaction = JsonSerializer.Deserialize<object>(
            """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0x""" + new string('0', 192) + "\"}");
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", JsonSerializer.Deserialize<object>(stateOverrideJson));

        Assert.That(JToken.Parse(serialized)["result"]?.Value<string>(), Is.EqualTo("0x" + new string('0', 128)), serialized);
    }

    [TestCase(
        "When balance and nonce is overridden",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xbe5c953dd0ddb0ce033a98f36c981f1b74d3b33f","value":"0x1"}""",
        """{"0x7f554713be84160fdf0178cc8df86f5aabd33397":{"balance":"0x123", "nonce": "0x123"}}"""
    )]
    [TestCase(
        "When address code is overridden",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xf8b2cb4f000000000000000000000000b7705ae4c6f81b66cdb323c65f4e8133690fc099"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x608060405234801561001057600080fd5b506004361061002b5760003560e01c8063f8b2cb4f14610030575b600080fd5b61004a600480360381019061004591906100e4565b610060565b604051610057919061012a565b60405180910390f35b60008173ffffffffffffffffffffffffffffffffffffffff16319050919050565b600080fd5b600073ffffffffffffffffffffffffffffffffffffffff82169050919050565b60006100b182610086565b9050919050565b6100c1816100a6565b81146100cc57600080fd5b50565b6000813590506100de816100b8565b92915050565b6000602082840312156100fa576100f9610081565b5b6000610108848285016100cf565b91505092915050565b6000819050919050565b61012481610111565b82525050565b600060208201905061013f600083018461011b565b9291505056fea2646970667358221220172c443a163d8a43e018c339d1b749c312c94b6de22835953d960985daf228c764736f6c63430008120033"}}"""
    )]
    [TestCase(
        "When precompile address is changed",
        """{"from":"0x7f554713be84160fdf0178cc8df86f5aabd33397","to":"0xc200000000000000000000000000000000000000","input":"0xB6E16D27AC5AB427A7F68900AC5559CE272DC6C37C82B3E052246C82244C50E4000000000000000000000000000000000000000000000000000000000000001C7B8B1991EB44757BC688016D27940DF8FB971D7C87F77A6BC4E938E3202C44037E9267B0AEAA82FA765361918F2D8ABD9CDD86E64AA6F2B81D3C4E0B69A7B055"}""",
        """{"0x0000000000000000000000000000000000000001":{"movePrecompileToAddress":"0xc200000000000000000000000000000000000000", "code": "0x"}}"""
    )]
    public async Task Eth_call_with_state_override_does_not_affect_other_calls(string name, string transactionJson, string stateOverrideJson)
    {
        object? transaction = JsonSerializer.Deserialize<object>(transactionJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);

        using Context ctx = await Context.Create();

        string resultOverrideBefore = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        string resultNoOverride = await ctx.Test.TestEthRpc("eth_call", transaction, "latest");

        string resultOverrideAfter = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(resultOverrideBefore), Is.EqualTo(JToken.Parse(resultOverrideAfter)).Using(JToken.EqualityComparer));
            Assert.That(JToken.Parse(resultNoOverride), Is.Not.EqualTo(JToken.Parse(resultOverrideAfter)).Using(JToken.EqualityComparer));
        }
    }

    [Test]
    public async Task Eth_call_uses_gas_cap_when_not_specified()
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = 5_000_000;

        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"data\": \"{InfiniteLoopCode.ToHexString(true)}\"}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse($"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32000,\"message\":\"out of gas\"}},\"id\":67}}")).Using(JToken.EqualityComparer));
    }

    [Test]
    public async Task Eth_call_uses_specified_gas_limit()
    {
        using Context ctx = await Context.Create();
        await TestEthCallOutOfGas(ctx, 30000000);
    }

    [Test]
    public async Task Eth_call_cannot_exceed_gas_cap()
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = 50000000;
        await TestEthCallOutOfGas(ctx, 300000000);
    }

    /// <summary>
    /// Verifies gas cap is enforced by measuring actual gas available to the EVM.
    /// Gas cap enforcement is in the shared <c>TxExecutor.Execute()</c> base class,
    /// so this also covers <c>eth_estimateGas</c> and <c>eth_createAccessList</c>.
    /// </summary>
    [Test]
    public async Task Eth_call_gas_available_is_capped_by_gas_cap()
    {
        using Context ctx = await Context.Create();
        ulong gasCap = 50_000;
        ctx.Test.RpcConfig.GasCap = gasCap;

        // Contract: GAS PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        // Returns gas available at start of execution as a 32-byte uint256
        object? stateOverride = JsonSerializer.Deserialize<object>(
            """{"0xc200000000000000000000000000000000000000":{"code":"0x5a60005260206000f3"}}""");

        // Request 100K gas — should be capped to 50K by GasCap
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            """{"to":"0xc200000000000000000000000000000000000000", "gas":"0x186A0"}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        string result = JToken.Parse(serialized).Value<string>("result")!;
        ulong gasAvailable = (ulong)Bytes.FromHexString(result).ToUInt256();

        // gas available = gasLimit - intrinsicGas; if gas cap works, gasLimit ≤ 50K so gas available < 50K
        // Without gas cap, gas available would be ~79K (100K - 21K intrinsic)
        Assert.That(gasAvailable, Is.LessThan(gasCap));
        Assert.That(gasAvailable, Is.GreaterThan(0UL));
    }

    /// <summary>
    /// Regression test for: when no gas is specified, Nethermind must default to gasCap, not the block gas
    /// limit. On chains where gasCap &gt; blockGasLimit (e.g. Gnosis: gasCap=600M, blockGasLimit=17M),
    /// calls that need more gas than the block limit were silently under-executing and returning wrong values.
    /// </summary>
    [Test]
    public async Task Eth_call_without_gas_defaults_to_gas_cap_not_block_gas_limit()
    {
        using Context ctx = await Context.Create();

        string blockNumberResponse = await ctx.Test.TestEthRpc("eth_blockNumber");
        string blockNumber = JToken.Parse(blockNumberResponse).Value<string>("result")!;
        string blockResponse = await ctx.Test.TestEthRpc("eth_getBlockByNumber", blockNumber, false);
        ulong blockGasLimit = Convert.ToUInt64(JToken.Parse(blockResponse).SelectToken("result.gasLimit")!.Value<string>(), 16);

        ulong gasCap = blockGasLimit * 10;

        // With the bug: gas available ≈ blockGasLimit - intrinsicGas < blockGasLimit
        // With the fix: gas available ≈ gasCap - intrinsicGas > blockGasLimit
        UInt256 gasAvailable = await GasAvailableForGaslessCall(ctx, gasCap);

        Assert.That(gasAvailable, Is.GreaterThan((UInt256)blockGasLimit), $"gas available ({gasAvailable}) should reflect gasCap ({gasCap}), not block gas limit ({blockGasLimit})");
    }

    /// <summary>
    /// EIP-7825's execution-gas cap is enforced by <c>TxValidator</c> and the gas estimator, never by the
    /// transaction processor, so it must not clamp the gas-less default on the validation-skipping call paths.
    /// 16,777,216 is below both a typical <c>JsonRpc.GasCap</c> and the mainnet block gas limit, so clamping
    /// there would silently under-execute heavy simulations that omit <c>gas</c>.
    /// </summary>
    [Test]
    public async Task Eth_call_without_gas_under_eip7825_still_defaults_to_gas_cap()
    {
        using Context ctx = await Context.CreateWithOsakaEnabled();

        ulong gasCap = Eip7825Constants.DefaultTxGasLimitCap * 4;

        UInt256 gasAvailable = await GasAvailableForGaslessCall(ctx, gasCap);

        Assert.That(gasAvailable, Is.GreaterThan((UInt256)Eip7825Constants.DefaultTxGasLimitCap),
            $"gas available ({gasAvailable}) should reflect gasCap ({gasCap}), not the EIP-7825 execution-gas cap ({Eip7825Constants.DefaultTxGasLimitCap})");
    }

    /// <summary>
    /// Sets <c>ctx.Test.RpcConfig.GasCap</c>, then runs an <c>eth_call</c> with no <c>gas</c> field
    /// and returns the gas available at the start of contract execution.
    /// </summary>
    private static async Task<UInt256> GasAvailableForGaslessCall(Context ctx, ulong gasCap)
    {
        ctx.Test.RpcConfig.GasCap = gasCap;

        // Contract: GAS PUSH1 0 MSTORE PUSH1 32 PUSH1 0 RETURN
        // Returns the gas available at the start of execution as a uint256.
        object? stateOverride = JsonSerializer.Deserialize<object>(
            """{"0xc200000000000000000000000000000000000000":{"code":"0x5a60005260206000f3"}}""");

        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            """{"to":"0xc200000000000000000000000000000000000000"}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);

        return Bytes.FromHexString(JToken.Parse(serialized).Value<string>("result")!).ToUInt256();
    }

    /// <summary>
    /// A gas-less call defaults its gas limit to the RPC gas cap, which is unbounded when
    /// <c>JsonRpc.GasCap</c> is unset or <c>0</c>. The default is clamped to EIP-8037's
    /// TX_MAX_TOTAL_GAS_LIMIT, which eth_estimateGas and eth_createAccessList, sharing the default, reject above.
    /// </summary>
    [TestCase(0UL, TestName = "Eth_call_without_gas_is_clamped_to_eip8037_total_cap(uncapped)")]
    [TestCase(1_000_000_000_000UL, TestName = "Eth_call_without_gas_is_clamped_to_eip8037_total_cap(above cap)")]
    public async Task Eth_call_without_gas_is_clamped_to_eip8037_total_cap(ulong gasCap)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        ctx.Test.RpcConfig.GasCap = gasCap;

        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{TestItem.AddressA}\", \"to\": \"{SecondaryTestAddress}\"}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    /// <summary>
    /// eth_call and debug_traceCall skip the transaction gas caps (execution-apis#977): all gas after the intrinsic
    /// cost is execution gas, and a gas limit above EIP-8037's TX_MAX_TOTAL_GAS_LIMIT still runs.
    /// </summary>
    [Test]
    public async Task Call_methods_give_all_gas_after_intrinsic_to_execution(
        [Values("eth_call", "debug_traceCall")] string method,
        [Values(0x2000000UL, Eip8037Constants.TxMaxTotalGasLimit + 1)] ulong gas)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        ctx.Test.RpcConfig.GasCap = gas * 2;

        string serialized = await RunGasCapCall(ctx, method, EthRpcSimulateTestsBase.GasProbeBytecode, gas);

        JToken response = JToken.Parse(serialized);
        string? result = method == "eth_call"
            ? response["result"]?.Value<string>()
            : response["result"]?["returnValue"]?.Value<string>();
#pragma warning disable NUnit2045 // The later assertion consumes or dereferences the value checked by the earlier guard, including through a constraint or conversion.
        Assert.That(result, Is.Not.Null, serialized);
#pragma warning restore NUnit2045
        // Before GAS runs, the call pays TX_BASE_COST, the recipient's cold access and GAS itself.
        ulong expected = gas - GasCostOf.TransactionEip2780 - Eip8038Constants.ColdAccountAccess - GasCostOf.Base;
        Assert.That(new UInt256(Bytes.FromHexString(result!), isBigEndian: true), Is.EqualTo((UInt256)expected), serialized);
    }

    /// <summary>
    /// The calldata floor of 450,000 non-zero bytes exceeds EIP-7825's cap, which limits the intrinsic and floor costs of
    /// a transaction but not of eth_call and debug_traceCall.
    /// </summary>
    [Test]
    public async Task Call_methods_skip_the_cap_on_the_intrinsic_cost([Values("eth_call", "debug_traceCall")] string method)
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        const ulong gas = 0x1c9c380;
        ctx.Test.RpcConfig.GasCap = gas * 2;

        string serialized = await RunGasCapCall(ctx, method, "0x00", gas, data: new string('1', 900_000).Insert(0, "0x"));

        JToken response = JToken.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Null, serialized);
            if (method == "debug_traceCall") Assert.That(response["result"]?["failed"]?.Value<bool>(), Is.False, serialized);
        }
    }

    /// <summary>
    /// The rerun that names a failing operation follows the call's gas rules, so it still runs gas above EIP-8037's
    /// TX_MAX_TOTAL_GAS_LIMIT.
    /// </summary>
    [Test]
    public async Task Eth_call_names_the_failing_operation_above_the_eip8037_total_cap()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        const ulong gas = Eip8037Constants.TxMaxTotalGasLimit + 1;
        ctx.Test.RpcConfig.GasCap = gas * 2;

        string serialized = await RunGasCapCall(ctx, "eth_call", "0xfe", gas);

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo("invalid opcode: INVALID"), serialized);
    }

    /// <summary>
    /// eth_estimateGas keeps the transaction rule, since its result goes into a transaction: gas above EIP-7825's cap
    /// goes to the state-gas reservoir, so code that needs more execution gas than the cap cannot succeed.
    /// </summary>
    [Test]
    public async Task Eth_estimateGas_keeps_the_execution_gas_cap()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        const ulong gas = 0x2000000;
        ctx.Test.RpcConfig.GasCap = gas * 2;
        // Reverts unless GAS reads at least EIP-7825's cap.
        const string needsMoreThanTheCap = "0x5a6301000000111560105760006000fd5b00";

        string call = await RunGasCapCall(ctx, "eth_call", needsMoreThanTheCap, gas);
        string estimate = await RunGasCapCall(ctx, "eth_estimateGas", needsMoreThanTheCap, gas);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(call)["error"], Is.Null, call);
            Assert.That(JToken.Parse(estimate)["error"]?["message"]?.Value<string>(), Is.EqualTo("execution reverted"), estimate);
        }
    }

    private static Task<string> RunGasCapCall(Context ctx, string method, string code, ulong gas, string data = "0x")
    {
        Address probe = EthRpcSimulateTestsBase.GasProbeContractAddress;
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $$"""{"from":"{{TestItem.AddressA}}","to":"{{probe}}","gas":"0x{{gas:X}}","data":"{{data}}"}""")!;
        object stateOverride = JsonSerializer.Deserialize<object>($$$"""{"{{{probe}}}":{"code":"{{{code}}}"}}""")!;
        object blockOverride = JsonSerializer.Deserialize<object>($$"""{"gasLimit":"0x{{gas:X}}"}""")!;
        return method == "debug_traceCall"
            ? RpcTest.TestSerializedRequest(ctx.Test.DebugRpcModule, method, transaction, "latest",
                new { stateOverrides = stateOverride, blockOverrides = blockOverride })
            : ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride, blockOverride);
    }

    /// <summary>
    /// A <c>blockOverride.gasLimit</c> above <c>JsonRpc.GasCap</c> is rejected, but <c>GasCap</c> being
    /// <see langword="null"/> or <c>0</c> means uncapped everywhere else (<see cref="GasCapExtensions"/>):
    /// a null cap must not throw, and a zero cap must not reject every override as "too large".
    /// </summary>
    [TestCase(null, null, null, TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(null cap, no override)")]
    [TestCase(0UL, null, null, TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(zero cap, no override)")]
    [TestCase(null, "0x2540BE400", null, TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(null cap, huge override)")]
    [TestCase(0UL, "0x2540BE400", null, TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(zero cap, huge override)")]
    [TestCase(1_000_000UL, "0xF4240", null, TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(capped, override at cap)")]
    [TestCase(1_000_000UL, "0xF4241", "GasLimit value is too large, max value 1000000", TestName = "Eth_call_blockOverride_gasLimit_vs_gas_cap(capped, override above cap)")]
    public async Task Eth_call_blockOverride_gasLimit_vs_gas_cap(ulong? gasCap, string? gasLimitOverrideHex, string? expectedError)
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = gasCap;

        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\", \"to\": \"{SecondaryTestAddress}\", \"gas\": \"0x5208\"}}")!;
        object? blockOverride = gasLimitOverrideHex is null
            ? null
            : JsonSerializer.Deserialize<object>($$"""{"gasLimit":"{{gasLimitOverrideHex}}"}""");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", null, blockOverride);
        JToken parsed = JToken.Parse(serialized);

        if (expectedError is null)
            Assert.That(parsed["error"], Is.Null, serialized);
        else
            Assert.That(parsed["error"]?["message"]?.Value<string>(), Is.EqualTo(expectedError));
    }

    [Test]
    public async Task Eth_call_ignores_invalid_nonce()
    {
        using Context ctx = await Context.Create();
        byte[] code = Prepare.EvmCode
         .Op(Instruction.STOP)
         .Done;
        Transaction tx = Build.A.Transaction
            .WithNonce(123)
            .WithGasLimit(100000)
            .WithData(code)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.GasPrice = null;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_contract_creation()
    {
        using Context ctx = await Context.Create();
        byte[] code = Prepare.EvmCode
            .Op(Instruction.STOP)
            .Done;
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_contract_creation_reports_runtime_out_of_gas()
    {
        using Context ctx = await Context.CreateWithAmsterdamEnabled();
        byte[] code = Prepare.EvmCode
            .Op(Instruction.STOP)
            .Done;
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(1_000_000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        EthereumIntrinsicGas intrinsicGas = IntrinsicGasCalculator.Calculate(tx, Amsterdam.Instance);
        tx.GasLimit = intrinsicGas.Standard + (ulong)GasCostOf.CreateState - 1;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        JToken response = JToken.Parse(serialized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(response["error"]!["message"]!.Value<string>(), Is.EqualTo("out of gas"));
        }
    }

    [Test]
    public async Task Eth_call_contract_creation_reports_code_deposit_out_of_gas()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        byte[] code = Prepare.EvmCode
            .PushData(32) // size
            .PushData(0) // offset
            .Op(Instruction.RETURN) // returns 32 zero bytes; deposit costs 32 * GasCostOf.CodeDeposit
            .Done;
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(1_000_000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        tx.To = null;
        EthereumIntrinsicGas intrinsicGas = IntrinsicGasCalculator.Calculate(tx, Cancun.Instance);
        // Covers intrinsic and initcode execution but not the 6,400 gas code deposit.
        tx.GasLimit = intrinsicGas.Standard + 1_000;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        JToken response = JToken.Parse(serialized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(response["error"]!["message"]!.Value<string>(), Is.EqualTo("out of gas"));
        }
    }

    [Test]
    public async Task Eth_call_contract_creation_reports_ef_prefix_invalid_code()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        byte[] code = Prepare.EvmCode
            .PushData(new byte[] { 0xEF, 0x00 })
            .PushData(0)
            .Op(Instruction.MSTORE)
            .PushData(2)
            .PushData(30)
            .Op(Instruction.RETURN) // returns 0xEF00, rejected by EIP-3541
            .Done;
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(1_000_000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        JToken response = JToken.Parse(serialized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(response["error"]!["message"]!.Value<string>(), Is.EqualTo("invalid code: must not begin with 0xef"));
        }
    }

    [Test]
    public async Task Eth_call_contract_creation_reports_address_collision()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        byte[] code = Prepare.EvmCode
            .Op(Instruction.STOP)
            .Done;
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(1_000_000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;

        Address collisionAddress = ContractAddress.From(TestItem.AddressA, 0);
        object stateOverride = JsonSerializer.Deserialize<object>(
            $"{{\"{TestItem.AddressA}\":{{\"nonce\":\"0x0\"}},\"{collisionAddress}\":{{\"code\":\"0x6000\"}}}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride);
        JToken response = JToken.Parse(serialized);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(response["error"]!["message"]!.Value<string>(), Is.EqualTo("contract address collision"));
        }
    }

    [TestCase(null)]
    [TestCase(new byte[0])]
    public async Task Eth_call_to_is_null_with_empty_initcode_creates_a_contract(byte[]? data)
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;
        transaction.Input = data;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"result\":\"0x\",\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_gas_price_in_eip1559_tx()
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .To(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        EIP1559TransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.GasPrice = new UInt256(1);
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"both gasPrice and (maxFeePerGas or maxPriorityFeePerGas) specified\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_no_blobs_in_blob_tx([Values] bool isNull)
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .WithBlobVersionedHashes(isNull ? null : [])
            .To(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        BlobTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.GasPrice = null;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"need at least 1 blob for a blob transaction\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_missing_to_in_blob_tx()
    {
        using Context ctx = await Context.Create();
        byte[] code = Prepare.EvmCode
            .Op(Instruction.STOP)
            .Done;
        byte[] validHash = new byte[32];
        validHash[0] = 0x01; // KZG version
        Transaction tx = Build.A.Transaction
            .WithData(code)
            .WithGasLimit(100000)
            .WithMaxFeePerBlobGas(1)
            .WithBlobVersionedHashes([validHash])
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        BlobTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));
        transaction.To = null;
        transaction.GasPrice = null;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"missing \\\"to\\\" in blob transaction\"},\"id\":67}"));
    }

    private const string TipFeeSender = "0x7f554713be84160fdf0178cc8df86f5aabd33397";
    private const string TipFeeTarget = "0xc200000000000000000000000000000000000000";
    private const ulong TipFeeGas = 100_000;
    private const string OneEtherBalance = "0xde0b6b3a7640000";

    // PUSH1 1, PUSH1 0, SSTORE, STOP
    private const string TipFeeTargetCode = "0x600160005500";

    [TestCase("""{"type":"0x2","maxPriorityFeePerGas":"0x3b9aca00"}""", OneEtherBalance, "0", TestName = "Priority fee only")]
    [TestCase("""{"type":"0x2","maxPriorityFeePerGas":"0x3b9aca00"}""", "0x0", "0", TestName = "Priority fee only, empty sender")]
    [TestCase("""{"type":"0x2","maxFeePerGas":"0xa","maxPriorityFeePerGas":"0x3b9aca00"}""", OneEtherBalance, "10", TestName = "Fee cap below the priority fee")]
    [TestCase("""{"type":"0x2","maxFeePerGas":"0xa","maxPriorityFeePerGas":"0x3b9aca00"}""", "0x0", "10", TestName = "Fee cap below the priority fee, empty sender")]
    public async Task Eth_call_priority_fee_above_fee_cap_fails_before_execution(string feeFields, string balance, string maxFeePerGas)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string serialized = await ctx.Test.TestEthRpc("eth_call", TipFeeRequest(feeFields), "latest", TipFeeState(balance));

        string sender = new Address(TipFeeSender).ToString(withEip55Checksum: true);
        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(),
            Is.EqualTo($"err: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: 1000000000, maxFeePerGas: {maxFeePerGas} (supplied gas {TipFeeGas})"),
            serialized);
    }

    [Test]
    public async Task Eth_call_legacy_gas_price_is_unaffected_by_the_fee_order_check()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string serialized = await ctx.Test.TestEthRpc("eth_call", TipFeeRequest("""{"gasPrice":"0x3b9aca00"}"""), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse("""{"jsonrpc":"2.0","result":"0x","id":67}""")).Using(JToken.EqualityComparer), serialized);
    }

    [TestCase("""{"type":"0x2","maxFeePerGas":"0xa","maxPriorityFeePerGas":"0x3b9aca00"}""", "maxFeePerGas (0xa) < maxPriorityFeePerGas (0x3b9aca00)", TestName = "Fee cap below the priority fee")]
    [TestCase("""{"type":"0x2","maxFeePerGas":"0x0","maxPriorityFeePerGas":"0x3b9aca00"}""", "maxFeePerGas must be non-zero", TestName = "Zero fee cap below the priority fee")]
    [TestCase("""{"type":"0x2","maxFeePerGas":"0x0","maxPriorityFeePerGas":"0x0"}""", "maxFeePerGas must be non-zero", TestName = "Zero fee cap and zero priority fee")]
    [TestCase("""{"gasPrice":"0x0"}""", "gasPrice must be non-zero after london fork", TestName = "Zero gas price")]
    [TestCase("""{"type":"0x2","gasPrice":"0x1","maxFeePerGas":"0xa"}""", "both gasPrice and (maxFeePerGas or maxPriorityFeePerGas) specified", TestName = "Gas price next to a fee cap")]
    public async Task Eth_createAccessList_rejects_malformed_fee_fields(string feeFields, string expected)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", TipFeeRequest(feeFields), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo(expected), serialized);
    }

    [TestCase("""{"type":"0x2","maxFeePerGas":"0x3b9aca00"}""", TestName = "Fee cap only")]
    [TestCase("""{"gasPrice":"0x3b9aca00"}""", TestName = "Gas price")]
    [TestCase("""{"type":"0x2","maxFeePerGas":"0x3b9aca00","maxPriorityFeePerGas":"0x3b9aca00"}""", TestName = "Fee cap equal to the priority fee")]
    public async Task Eth_createAccessList_well_formed_fee_fields_run(string feeFields)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList", TipFeeRequest(feeFields), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(serialized)["result"]?["gasUsed"], Is.Not.Null, serialized);
    }

    [Test]
    public async Task Eth_createAccessList_fee_fields_before_london_are_rejected()
    {
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxPriorityFeePerGas":"0x3b9aca00"}"""), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(),
            Is.EqualTo("maxFeePerGas and maxPriorityFeePerGas are not valid before London is active"), serialized);
    }

    // Chain 1, nonce 0, 100000 gas, no value or data; the cases differ in the recipient and the access list.
    [TestCase("", "0xbfa8edae1a51ad390e4b8db674e2c44d4964c3c30973ff14db0f67fb82cd0e28", TestName = "Fee cap beyond 256 bits names a call")]
    [TestCase(""","to":null""", "0x8e5bf475233b54bb39af2a960ff11fdf9efab2dbfd3e6ac0e003c6ad8a434230", TestName = "Fee cap beyond 256 bits names a contract creation")]
    [TestCase(""","accessList":[{"address":"0x00000000000000000000000000000000000000aa","storageKeys":["0x0000000000000000000000000000000000000000000000000000000000000001"]}]""", "0x6bba4617a334e048a917b2f0761a50ca98f60c5c0442538a5d36c8489d307e49", TestName = "Fee cap beyond 256 bits names a call with an access list")]
    public async Task Eth_createAccessList_priority_fee_whose_filled_fee_cap_exceeds_256_bits_fails_on_the_low_bits(string extraFields, string expectedHash)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        UInt256 baseFee = ctx.Test.BlockTree.Head!.BaseFeePerGas;
        UInt256 priorityFee = UInt256.MaxValue;

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest($$"""{"type":"0x2","maxPriorityFeePerGas":"{{priorityFee.ToHexString(skipLeadingZeros: true)}}"{{extraFields}}}"""), "latest", TipFeeState(OneEtherBalance));

        string sender = new Address(TipFeeSender).ToString(withEip55Checksum: true);
        UInt256 lowBits = baseFee * 2 - 1;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseFee, Is.EqualTo((UInt256)765_625_000), "the hash below is for this base fee");
            // The transaction is named with the 257-bit fee cap it was filled with.
            Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(),
                Is.EqualTo($"failed to apply transaction: {expectedHash} err: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: {priorityFee}, maxFeePerGas: {lowBits}"),
                serialized);
        }
    }

    [Test]
    public async Task Eth_createAccessList_priority_fee_only_fills_the_fee_cap_from_the_base_fee()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string priced = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxPriorityFeePerGas":"0x3b9aca00"}"""), "latest", TipFeeState(OneEtherBalance));
        string unpriced = await ctx.Test.TestEthRpc("eth_createAccessList", TipFeeRequest("""{"type":"0x2"}"""), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(priced)["result"]?["gasUsed"]?.Value<string>(), Is.EqualTo(JToken.Parse(unpriced)["result"]?["gasUsed"]?.Value<string>()).And.Not.Null,
            $"a funded sender runs as an unpriced request: {priced}");
    }

    [Test]
    public async Task Eth_createAccessList_priority_fee_only_charges_the_filled_fee_cap()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        UInt256 baseFee = ctx.Test.BlockTree.Head!.BaseFeePerGas;

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxPriorityFeePerGas":"0x3b9aca00"}"""), "latest", TipFeeState("0x0"));

        string sender = new Address(TipFeeSender).ToString(withEip55Checksum: true);
        UInt256 want = TipFeeGas * (1_000_000_000 + baseFee * 2);
        string? message = JToken.Parse(serialized)["error"]?["message"]?.Value<string>();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message, Does.StartWith("failed to apply transaction: 0x"), serialized);
            Assert.That(message, Does.EndWith($" err: insufficient funds for gas * price + value: address {sender} have 0 want {want}"),
                "the fee cap is the priority fee plus twice the base fee");
        }
    }

    [TestCase(Instruction.GASPRICE, TestName = "GASPRICE")]
    [TestCase(Instruction.BASEFEE, TestName = "BASEFEE")]
    public async Task Eth_createAccessList_zero_priority_fee_only_runs_with_the_filled_fee_cap(Instruction opcode)
    {
        // The target reads the balance of the address its fee opcode returns, so that value lands in the access list.
        using Context ctx = await Context.CreateWithLondonEnabled();
        UInt256 baseFee = ctx.Test.BlockTree.Head!.BaseFeePerGas;
        string code = Prepare.EvmCode.Op(opcode).Op(Instruction.BALANCE).Op(Instruction.POP).Op(Instruction.STOP).Done.ToHexString(true);
        string explicitFeeCap = (baseFee * 2).ToHexString(skipLeadingZeros: true);

        string defaulted = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxPriorityFeePerGas":"0x0"}"""), "latest", TipFeeState(OneEtherBalance, code));
        string priced = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest($$"""{"type":"0x2","maxPriorityFeePerGas":"0x0","maxFeePerGas":"{{explicitFeeCap}}"}"""), "latest", TipFeeState(OneEtherBalance, code));

        Address observed = new(baseFee.ToBigEndian()[12..]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(baseFee.IsZero, Is.False, "precondition: the head block has a base fee");
            Assert.That(JToken.Parse(defaulted)["result"], Is.EqualTo(JToken.Parse(priced)["result"]).Using(JToken.EqualityComparer),
                $"a zero priority fee with a filled fee cap runs as the explicitly priced request: {defaulted}");
            Assert.That(JToken.Parse(defaulted)["result"]?["accessList"]?[0]?["address"]?.Value<string>(), Is.EqualTo(observed.ToString()),
                "the fee opcode sees the base fee");
        }
    }

    [Test]
    public async Task Eth_estimateGas_fee_cap_below_the_priority_fee_fails_before_any_gas_is_bought()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();

        string serialized = await ctx.Test.TestEthRpc("eth_estimateGas",
            TipFeeRequest("""{"type":"0x2","maxFeePerGas":"0xa","maxPriorityFeePerGas":"0x3b9aca00"}"""), "latest", TipFeeState(OneEtherBalance));

        string sender = new Address(TipFeeSender).ToString(withEip55Checksum: true);
        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(),
            Is.EqualTo($"failed with {TipFeeGas} gas: max priority fee per gas higher than max fee per gas: address {sender}, maxPriorityFeePerGas: 1000000000, maxFeePerGas: 10"),
            serialized);
    }

    private static readonly UInt256 SuggestedPriorityFee = 2_000_000_000;

    [TestCase(true, TestName = "After London")]
    [TestCase(false, TestName = "Before London")]
    public async Task Eth_createAccessList_without_fees_stays_unpriced(bool london)
    {
        using TestRpcBlockchain test = await BuildWithSuggestedFees(london ? London.Instance : Berlin.Instance);

        string serialized = await test.TestEthRpc("eth_createAccessList", TipFeeRequest("{}"), "latest", TipFeeState("0x0"));

        Assert.That(JToken.Parse(serialized)["result"]?["gasUsed"], Is.Not.Null, $"a sender that cannot afford suggested fees still gets its access list: {serialized}");
    }

    [Test]
    public async Task Eth_createAccessList_zero_priority_fee_only_fills_twice_the_base_fee()
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        UInt256 baseFee = ctx.Test.BlockTree.Head!.BaseFeePerGas;
        Assume.That(baseFee, Is.Not.EqualTo(UInt256.Zero), "the fee cap is twice a nonzero base fee");

        string serialized = await ctx.Test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxPriorityFeePerGas":"0x0"}"""), "latest", TipFeeState("0x0"));

        UInt256 want = TipFeeGas * (baseFee * 2);
        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Does.EndWith($" have 0 want {want}"),
            $"a zero priority fee still gets a fee cap of twice the base fee of {baseFee}: {serialized}");
    }

    [Test]
    public async Task Eth_createAccessList_fee_cap_below_the_suggested_priority_fee_is_rejected()
    {
        using TestRpcBlockchain test = await BuildWithSuggestedFees(London.Instance);

        string serialized = await test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxFeePerGas":"0x3b9aca00"}"""), "latest", TipFeeState(OneEtherBalance));

        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Is.EqualTo("maxFeePerGas (0x3b9aca00) < maxPriorityFeePerGas (0x77359400)"), serialized);
    }

    [Test]
    public async Task Eth_createAccessList_fee_cap_above_the_suggested_priority_fee_is_charged()
    {
        using TestRpcBlockchain test = await BuildWithSuggestedFees(London.Instance);

        string serialized = await test.TestEthRpc("eth_createAccessList",
            TipFeeRequest("""{"type":"0x2","maxFeePerGas":"0x2540be400"}"""), "latest", TipFeeState("0x0"));

        UInt256 want = TipFeeGas * (UInt256)10_000_000_000;
        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Does.EndWith($" have 0 want {want}"), serialized);
    }

    private static async Task<TestRpcBlockchain> BuildWithSuggestedFees(IReleaseSpec spec)
    {
        IGasPriceOracle oracle = Substitute.For<IGasPriceOracle>();
        oracle.GetMaxPriorityGasFeeEstimate().Returns(SuggestedPriorityFee);
        return await TestRpcBlockchain.ForTest(SealEngineType.NethDev).WithGasPriceOracle(oracle).Build(new TestSpecProvider(spec));
    }

    private static object? TipFeeRequest(string feeFields)
    {
        JsonObject request = JsonNode.Parse(feeFields)!.AsObject();
        request["from"] = TipFeeSender;
        if (!request.ContainsKey("to")) request["to"] = TipFeeTarget;
        request["gas"] = TipFeeGas.ToHexString(true);
        return JsonSerializer.Deserialize<object>(request.ToJsonString());
    }

    private static object? TipFeeState(string balance, string code = TipFeeTargetCode) =>
        JsonSerializer.Deserialize<object>($$$"""{"{{{TipFeeSender}}}":{"balance":"{{{balance}}}"},"{{{TipFeeTarget}}}":{"code":"{{{code}}}"}}""");

    [Test]
    public async Task Eth_call_maxFeePerGas_smaller_then_maxPriorityFeePerGas()
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        EIP1559TransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet))
        {
            MaxFeePerGas = 1,
            MaxPriorityFeePerGas = 2,
            GasPrice = null
        };

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        // Before London no transaction carries the fee fields, but a fee cap below the tip is wrong in any block, so it is reported first.
        Assert.That(JToken.Parse(serialized)["error"]?["message"]?.Value<string>(), Does.Contain(RpcTransactionErrors.MaxFeePerGasSmallerThanMaxPriorityFeePerGas(1, 2)), serialized);
    }

    [TestCase(null, RpcTransactionErrors.InvalidBlobVersionedHashSize, TestName = "BlobVersionedHash null")]
    [TestCase(new byte[] { 0x01 }, RpcTransactionErrors.InvalidBlobVersionedHashSize, TestName = "BlobVersionedHash too short")]
    [TestCase(new byte[] { 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RpcTransactionErrors.InvalidBlobVersionedHashSize, TestName = "BlobVersionedHash too long")]
    [TestCase(new byte[] { 0x00, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RpcTransactionErrors.InvalidBlobVersionedHashVersion, TestName = "BlobVersionedHash invalid version 0x00")]
    [TestCase(new byte[] { 0x02, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }, RpcTransactionErrors.InvalidBlobVersionedHashVersion, TestName = "BlobVersionedHash invalid version 0x02")]
    public async Task Eth_call_invalid_blob_versioned_hash(byte[]? hash, string expectedError)
    {
        using Context ctx = await Context.Create();
        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .WithMaxFeePerBlobGas(1)
            .WithBlobVersionedHashes([hash!])
            .To(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        BlobTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet))
        {
            GasPrice = null
        };
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32000,\"message\":\"{expectedError}\"}},\"id\":67}}"));
    }

    [Test]
    public async Task Eth_call_rejects_blob_transaction_with_too_many_blob_hashes()
    {
        using Context ctx = await Context.Create(new SingleReleaseSpecProvider(Cancun.Instance, BlockchainIds.Mainnet, BlockchainIds.Mainnet));

        byte[][] hashes = new byte[7][];
        for (int i = 0; i < hashes.Length; i++)
        {
            hashes[i] = new byte[32];
            hashes[i][0] = 0x01;
            hashes[i][31] = (byte)i;
        }

        Transaction tx = Build.A.Transaction
            .WithGasLimit(100000)
            .WithMaxFeePerBlobGas(1)
            .WithBlobVersionedHashes(hashes)
            .To(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;

        BlobTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet))
        {
            GasPrice = null
        };

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(
            serialized,
            Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"BlockBlobGasExceeded: A block cannot have more than 786432 blob gas, blobs count 7, blobs gas used: 917504.\"},\"id\":67}"));
    }

    [Test]
    public async Task Eth_call_bubbles_up_precompile_errors()
    {
        using Context ctx = await Context.Create(new SingleReleaseSpecProvider(Osaka.Instance, BlockchainIds.Mainnet, BlockchainIds.Mainnet));
        Transaction tx = Build.A.Transaction
            .WithData(Bytes.FromHexString("0x00000000000000000000000000000000000000000000000000000000000004010000000000000000000000000000000000000000000000000000000000000001000000000000000000000000000000000000000000000000000000000000000101"))
            .WithTo(new Address("0x0000000000000000000000000000000000000005"))
            .WithGasLimit(1000000)
            .SignedAndResolved(TestItem.PrivateKeyA)
            .TestObject;
        LegacyTransactionForRpc transaction = new(tx, new(tx.ChainId ?? BlockchainIds.Mainnet));

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);

        Assert.That(serialized, Is.EqualTo("{\"jsonrpc\":\"2.0\",\"error\":{\"code\":-32000,\"message\":\"one or more of base/exponent/modulus length exceeded 1024 bytes\"},\"id\":67}"));
    }

    [TestCase("""{"input":"0x23e52","gasPrice":"0x1"}""", TestName = "Legacy tx odd-length input")]
    [TestCase("""{"data":"0xABC","gasPrice":"0x1"}""", TestName = "Legacy tx odd-length data")]
    [TestCase("""{"input":"0x1ab"}""", TestName = "EIP1559 tx odd-length input")]
    [TestCase("""{"data":"0x1ab","maxFeePerGas":"0x1"}""", TestName = "EIP1559 tx odd-length data")]
    public async Task Eth_call_odd_length_input_returns_invalid_params(string txJson)
    {
        using Context ctx = await Context.Create();
        JsonElement txParam = JsonDocument.Parse(txJson).RootElement;
        string serialized = await ctx.Test.TestEthRpc("eth_call", txParam, "latest");
        Assert.That(JToken.Parse(serialized)["error"]!["code"]!.Value<int>(), Is.EqualTo(-32602));
    }

    [Test]
    public async Task Eth_call_null_input_or_data_is_omitted(
        [Values(
            """{"data":"0x602a60005260206000f3","input":null}""",
            """{"input":null,"data":"0x602a60005260206000f3"}""",
            """{"input":"0x602a60005260206000f3","data":null}""")] string calldata)
    {
        using Context ctx = await Context.Create();
        string from = $"\"from\":\"{TestItem.AddressA}\"";
        using JsonDocument withNull = JsonDocument.Parse($"{{{from},{calldata[1..]}");
        using JsonDocument omitted = JsonDocument.Parse($"{{{from},\"data\":\"0x602a60005260206000f3\"}}");

        string serialized = await ctx.Test.TestEthRpc("eth_call", withNull.RootElement, "latest");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{new UInt256(42).ToBigEndian().ToHexString()}\",\"id\":67}}"));
            Assert.That(serialized, Is.EqualTo(await ctx.Test.TestEthRpc("eth_call", omitted.RootElement, "latest")));
        }
    }

    // Shaped like trace-interop's field-data-input-equal and field-data-input-differ probes.
    [Test]
    public async Task Eth_call_accepts_data_or_input_when_they_agree([ValueSource(typeof(TransactionForRpcDeserializationTests), nameof(TransactionForRpcDeserializationTests.MatchingCallData))] string calldata)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",{calldata}}}");

        string serialized = await ctx.Test.TestEthRpc("eth_call", call.RootElement, "latest");

        Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{new UInt256(42).ToBigEndian().ToHexString()}\",\"id\":67}}"));
    }

    [Test]
    public async Task Eth_call_prefers_input_when_data_differs([ValueSource(typeof(TransactionForRpcDeserializationTests), nameof(TransactionForRpcDeserializationTests.DifferingCallData))] string calldata)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));
        using JsonDocument call = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",{calldata}}}");

        string serialized = await ctx.Test.TestEthRpc("eth_call", call.RootElement, "latest");

        using JsonDocument reference = JsonDocument.Parse($"{{\"from\":\"{TestItem.AddressA}\",\"input\":{call.RootElement.GetProperty("input").GetRawText()}}}");
        string expected = call.RootElement.GetProperty("input").GetString() == "0x"
            ? "0x" : "0x0000000000000000000000000000000000000000000000000000000000000001";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(serialized)["error"], Is.Null, serialized);
            Assert.That((string?)JToken.Parse(serialized)["result"], Is.EqualTo(expected), serialized);
            Assert.That(serialized, Is.EqualTo(await ctx.Test.TestEthRpc("eth_call", reference.RootElement, "latest")));
        }
    }

    // Shaped like trace-interop's field-null-blobVersionedHashes-unpriced and field-null-authorizationList-unpriced probes.
    [TestCase("blobVersionedHashes", RpcTransactionErrors.AtLeastOneBlobInBlobTransaction)]
    [TestCase("authorizationList", TxErrorMessages.NotAllowedCreateTransaction)]
    public async Task Eth_call_null_blob_or_authorization_list_selects_no_type(string list, string typeError)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Prague.Instance));
        string call = $"\"from\":\"{TestItem.AddressA}\",\"data\":\"0x602a60005260206000f3\"";
        using JsonDocument withNull = JsonDocument.Parse($"{{{call},\"{list}\":null}}");
        using JsonDocument withList = JsonDocument.Parse($"{{{call},\"{list}\":[]}}");
        using JsonDocument omitted = JsonDocument.Parse($"{{{call}}}");

        string serialized = await ctx.Test.TestEthRpc("eth_call", withNull.RootElement, "latest");
        string typed = await ctx.Test.TestEthRpc("eth_call", withList.RootElement, "latest");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(serialized, Is.EqualTo($"{{\"jsonrpc\":\"2.0\",\"result\":\"0x{new UInt256(42).ToBigEndian().ToHexString()}\",\"id\":67}}"));
            Assert.That(serialized, Is.EqualTo(await ctx.Test.TestEthRpc("eth_call", omitted.RootElement, "latest")));
            // A non-null list still selects its type, which can't create a contract.
            Assert.That(JToken.Parse(typed)["error"]?["message"]?.Value<string>(), Does.Contain(typeError), typed);
        }
    }

    [Test]
    public async Task Eth_call_non_existent_block_returns_not_found()
    {
        using Context ctx = await Context.Create();
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>("{\"from\":\"0xEF04bc7821433f080461BBAE815182E3d7bBb61A\",\"to\":\"0x4debB0dF4da8D1f51EF67B727c3F1c0eCC7ed009\",\"gas\":\"0x5208\"}")!;
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "0xFFFFFFFF");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(serialized)["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(JToken.Parse(serialized)["error"]!["message"]!.Value<string>(), Is.EqualTo("header not found"));
        }
    }

    private static async Task TestEthCallOutOfGas(Context ctx, ulong? specifiedGasLimit)
    {
        string gasParam = specifiedGasLimit.HasValue ? $", \"gas\": \"0x{specifiedGasLimit.Value:X}\"" : "";
        TransactionForRpc transaction = ctx.Test.JsonSerializer.Deserialize<TransactionForRpc>(
            $"{{\"from\": \"{SecondaryTestAddress}\"{gasParam}, \"data\": \"{InfiniteLoopCode.ToHexString(true)}\"}}")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction);
        Assert.That(JToken.Parse(serialized), Is.EqualTo(JToken.Parse($"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":-32000,\"message\":\"out of gas\"}},\"id\":67}}")).Using(JToken.EqualityComparer));
    }

    // Each test uses a state override to inject one-opcode contract code at the target address,
    // then verifies the returned value matches what was supplied in blockOverride.
    [TestCase(
        "NUMBER opcode returns overridden block number",
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4360005260206000f3"}}""",
        """{"number":"0x89543F"}""",
        "0x000000000000000000000000000000000000000000000000000000000089543f"
    )]
    [TestCase(
        "TIMESTAMP opcode returns overridden timestamp",
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4260005260206000f3"}}""",
        """{"time":"0x68E0F100"}""",
        "0x0000000000000000000000000000000000000000000000000000000068e0f100"
    )]
    [TestCase(
        "GASLIMIT opcode returns overridden gas limit",
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4560005260206000f3"}}""",
        """{"gasLimit":"0x7E1200"}""",
        "0x00000000000000000000000000000000000000000000000000000000007e1200"
    )]
    [TestCase(
        "COINBASE opcode returns overridden fee recipient",
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4160005260206000f3"}}""",
        """{"feeRecipient":"0x1111111111111111111111111111111111111111"}""",
        "0x0000000000000000000000001111111111111111111111111111111111111111"
    )]
    public async Task Eth_call_with_block_override(string name, string txJson, string stateOverrideJson, string blockOverrideJson, string expectedResult)
    {
        object? transaction = JsonSerializer.Deserialize<object>(txJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);
        object? blockOverride = JsonSerializer.Deserialize<object>(blockOverrideJson);

        // Pin to flat to validate the block-override fix under flat's (number, root)-keyed state addressing.
        using Context ctx = await Context.Create(useFlatDb: true);

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride, blockOverride);

        Assert.That(JToken.Parse(serialized)["result"]!.Value<string>(), Is.EqualTo(expectedResult));
    }

    // A pre-Amsterdam head has no slot number, so a time override past the fork runs SLOTNUM on a slotless header.
    [Test]
    public async Task Rpc_with_time_override_past_amsterdam_reads_a_missing_slot_as_zero([Values("eth_call", "eth_estimateGas")] string method)
    {
        const ulong amsterdamTime = 4_000_000_000;
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, BPO2.Instance), (new ForkActivation(0, amsterdamTime), Amsterdam.Instance)));
        object? transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>("""{"0xc200000000000000000000000000000000000000":{"code":"0x4b60005260206000f3"}}""");
        object blockOverride = new { time = $"0x{amsterdamTime:x}" };

        string serialized = await ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride, blockOverride);

        JToken response = JToken.Parse(serialized);
        Assert.That(response["error"], Is.Null, serialized);
        if (method == "eth_call")
            Assert.That(response["result"]!.Value<string>(), Is.EqualTo("0x" + new string('0', 64)));
    }

    [Test]
    public async Task Rpc_with_time_override_past_cancun_executes_blobbasefee([Values("eth_call", "eth_estimateGas")] string method)
    {
        const ulong cancunTime = 4_000_000_000;
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Shanghai.Instance), (new ForkActivation(0, cancunTime), Cancun.Instance)));
        object? transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>("""{"0xc200000000000000000000000000000000000000":{"code":"0x4a5f5260205ff3"}}""");
        object blockOverride = new { time = $"0x{cancunTime:x}" };

        string serialized = await ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride, blockOverride);

        JToken response = JToken.Parse(serialized);
        Assert.That(response["error"], Is.Null, serialized);
        if (method == "eth_call")
            Assert.That(response["result"]!.Value<string>(), Is.EqualTo("0x" + new string('0', 63) + "1"));
    }

    [Test]
    public async Task Rpc_with_time_override_past_cancun_executes_blob_call([Values("eth_call", "eth_estimateGas")] string method)
    {
        const ulong cancunTime = 4_000_000_000;
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Shanghai.Instance), (new ForkActivation(0, cancunTime), Cancun.Instance)));
        object? transaction = JsonSerializer.Deserialize<object>("""{"from":"0xa94f5374fce5edbc8e2a8697c15331677e6ebf0b","to":"0xc200000000000000000000000000000000000000","gas":"0x30D40","blobVersionedHashes":["0x0100000000000000000000000000000000000000000000000000000000000000"],"maxFeePerBlobGas":"0x1"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>("""{"0xa94f5374fce5edbc8e2a8697c15331677e6ebf0b":{"balance":"0x10000000000000000"},"0xc200000000000000000000000000000000000000":{"code":"0x5f5fa000"}}""");
        object blockOverride = new { time = $"0x{cancunTime:x}" };

        string serialized = await ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride, blockOverride);

        JToken response = JToken.Parse(serialized);
        Assert.That(response["error"], Is.Null, serialized);
    }

    // Withdrawals need a block to be processed in; a single call builds none, so the override is refused, not ignored.
    [TestCase("eth_call")]
    [TestCase("eth_estimateGas")]
    public async Task Single_call_methods_reject_a_withdrawals_block_override(string method)
    {
        object? transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000","gas":"0x30D40"}""");
        object? blockOverride = JsonSerializer.Deserialize<object>("""{"withdrawals":[{"index":"0x0","validatorIndex":"0x0","address":"0x00000000000000000000000000000000000000ee","amount":"0x1"}]}""");
        using Context ctx = await Context.Create();

        string serialized = await ctx.Test.TestEthRpc(method, transaction, "latest", null, blockOverride);

        JToken error = JToken.Parse(serialized)["error"]!;
        AssertCallBlockOverrideError(error, BlockOverride.WithdrawalsNotSupported, serialized);
    }

    [Test]
    public async Task Eth_call_feeless_with_positive_blockOverride_baseFeePerGas_uses_zero_base_fee()
    {
        // Scenario: caller sends no fee fields (fee-less call) but blockOverride.baseFeePerGas > 0.
        using Context ctx = await Context.CreateWithLondonEnabled();

        object? transaction = JsonSerializer.Deserialize<object>(
            $"{{\"from\":\"{SecondaryTestAddress}\",\"to\":\"{SecondaryTestAddress}\",\"data\":\"{BaseFeeReturnCode.ToHexString(true)}\"}}");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            $"{{\"{SecondaryTestAddress}\":{{\"code\":\"{BaseFeeReturnCode.ToHexString(true)}\"}}}}");
        object? blockOverride = JsonSerializer.Deserialize<object>("""{"baseFeePerGas":"0x100"}""");

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride, blockOverride);

        Assert.That(JToken.Parse(serialized)["result"]?.Value<string>(), Is.EqualTo("0x0000000000000000000000000000000000000000000000000000000000000000"));
    }

    [TestCase(
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x100000"}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4a60005260206000f3"}}""",
        """{"blobBaseFee":"0x2"}""",
        "0x0000000000000000000000000000000000000000000000000000000000000002",
        null,
        TestName = "BLOBBASEFEE opcode returns overridden value")]
    [TestCase(
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x100000","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"]}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4a60005260206000f3"}}""",
        "null",
        "0x0000000000000000000000000000000000000000000000000000000000000000",
        null,
        TestName = "blob call without maxFeePerBlobGas sees a zero BLOBBASEFEE and pays no blob fee")]
    [TestCase(
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x100000","maxFeePerBlobGas":"0x0","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"]}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4a60005260206000f3"}}""",
        "null",
        "0x0000000000000000000000000000000000000000000000000000000000000000",
        null,
        TestName = "blob call with a zero maxFeePerBlobGas sees a zero BLOBBASEFEE and pays no blob fee")]
    [TestCase(
        """{"to":"0xc200000000000000000000000000000000000000","gas":"0x100000","maxFeePerBlobGas":"0x0","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"]}""",
        """{"0xc200000000000000000000000000000000000000":{"code":"0x4a60005260206000f3"}}""",
        """{"blobBaseFee":"0x2"}""",
        "0x0000000000000000000000000000000000000000000000000000000000000000",
        null,
        TestName = "blob call with a zero maxFeePerBlobGas sees a zero BLOBBASEFEE over a blobBaseFee override")]

    [TestCase(
        """{"from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","type":"0x3","maxFeePerGas":"0x3B9ACA00","maxPriorityFeePerGas":"0x1","maxFeePerBlobGas":"0xa","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"],"gas":"0x5208"}""",
        """{"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099":{"balance":"0x56BC75E2D63100000"}}""",
        """{"blobBaseFee":"0xb","baseFeePerGas":"0x1"}""",
        null,
        "max fee per blob gas less than block blob gas fee",
        TestName = "blob tx rejected when maxFeePerBlobGas below blobBaseFee override")]
    [TestCase(
        """{"from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","maxFeePerBlobGas":"0xa","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"],"gas":"0x5208"}""",
        """{"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099":{"balance":"0x56BC75E2D63100000"}}""",
        """{"blobBaseFee":"0xb","baseFeePerGas":"0x1"}""",
        null,
        "max fee per blob gas less than block blob gas fee",
        TestName = "blob tx rejected when maxFeePerBlobGas below blobBaseFee override")]

    public async Task Eth_call_blobBaseFeePerGas_override_test(
        string txJson, string stateOverrideJson, string blockOverrideJson,
        string? expectedResult, string? expectedError)
    {
        ISpecProvider specProvider = new TestSpecProvider(Cancun.Instance);
        Block[] blocks = [Build.A.Block.WithNumber(0).WithExcessBlobGas(1ul).TestObject];
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;

        using TestRpcBlockchain test = await TestRpcBlockchain
            .ForTest(SealEngineType.NethDev)
            .WithBlockFinder(blockTree)
            .Build(specProvider);

        object? transaction = JsonSerializer.Deserialize<object>(txJson);
        object? stateOverride = JsonSerializer.Deserialize<object>(stateOverrideJson);
        object? blockOverride = JsonSerializer.Deserialize<object>(blockOverrideJson);

        string serialized = await test.TestEthRpc("eth_call", transaction, "latest", stateOverride, blockOverride);
        JToken parsed = JToken.Parse(serialized);

        if (expectedResult is not null)
        {
            Assert.That(parsed["error"], Is.Null, "opcode must be valid under Cancun");
            UInt256 fee = Bytes.FromHexString(parsed["result"]!.Value<string>()!).ToUInt256();
            Assert.That(fee, Is.EqualTo(Bytes.FromHexString(expectedResult!).ToUInt256()));
        }
        else
        {
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain(expectedError!));
        }
    }

    [Test]
    public async Task Eth_call_blob_tx_rejected_when_maxFeePerBlobGas_below_block_blobBaseFee([Values] bool chargeFees)
    {
        // ExcessBlobGas of 10_000_000 produces blobBaseFee ≈ 20 via fake_exponential(1, 10_000_000, 3338477).
        // maxFeePerBlobGas=0xa (10) is below that, so the tx must be rejected, also when eth_call charges no fees.
        ISpecProvider specProvider = new TestSpecProvider(Cancun.Instance);
        Block[] blocks = [Build.A.Block.WithNumber(0).WithExcessBlobGas(10_000_000ul).TestObject];
        BlockTree blockTree = Build.A.BlockTree(blocks[0]).WithBlocks(blocks).TestObject;
        using TestRpcBlockchain test = await TestRpcBlockchain
            .ForTest(SealEngineType.NethDev)
            .WithBlockFinder(blockTree)
            .Build(builder =>
            {
                builder.AddSingleton<ISpecProvider>(specProvider);
                builder.AddScoped<ITransactionProcessor, RpcCallFeeTransactionProcessor>();
                builder.AddSingleton<ICallTransactionProcessorDecorator>(new RpcCallFeeDecorator(chargeFees, validateLegacyGasPrice: true));
            });

        object? tx = JsonSerializer.Deserialize<object>(
            """{"from":"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099","to":"0x942921b14f1b1c385cd7e0cc2ef7abe5598c8358","type":"0x3","maxFeePerGas":"0x3B9ACA00","maxPriorityFeePerGas":"0x1","maxFeePerBlobGas":"0xa","blobVersionedHashes":["0x0122000000000000000000000000000000000000000000000000000000000000"],"gas":"0x5208"}""");
        object? stateOverride = JsonSerializer.Deserialize<object>(
            """{"0xb7705ae4c6f81b66cdb323c65f4e8133690fc099":{"balance":"0x56BC75E2D63100000"}}""");

        string serialized = await test.TestEthRpc("eth_call", tx, "latest", stateOverride, null);
        Assert.That(
            JToken.Parse(serialized)["error"]!["message"]!.Value<string>(),
            Does.Contain("max fee per blob gas less than block blob gas fee"));
    }

    [TestCase(
        """{"from":"0x0001020304050607080910111213141516171819","to":"0x0000000000000000000000000000000000000000","value":"0x0","type":"0x4","authorizationList":[]}""",
        TxErrorMessages.MissingAuthorizationList,
        TestName = "Empty authorization list")]
    [TestCase(
        """{"from":"0x0001020304050607080910111213141516171819","value":"0x0","type":"0x4","data":"0x60006000f3","authorizationList":[{"chainId":"0x1","address":"0x0000000000000000000000000000000000000001","nonce":"0x1","yParity":"0x0","r":"0x0101010101010101010101010101010101010101010101010101010101010101","s":"0x0101010101010101010101010101010101010101010101010101010101010101"}]}""",
        TxErrorMessages.NotAllowedCreateTransaction,
        TestName = "Contract creation")]
    public async Task Eth_call_setCode_invalid_transaction_returns_error(string txJson, string expectedMessage)
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        using Context ctx = await Context.Create(specProvider);

        object transaction = JsonSerializer.Deserialize<object>(txJson)!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest");

        JToken parsed = JToken.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain(expectedMessage));
        }
    }

    [Test]
    public async Task Eth_call_setCode_missing_yParity_returns_error()
    {
        TestSpecProvider specProvider = new(Prague.Instance);
        using Context ctx = await Context.Create(specProvider);

        object transaction = JsonSerializer.Deserialize<object>(
            $$$"""{"from":"0x0001020304050607080910111213141516171819","to":"0x0000000000000000000000000000000000000000","type":"0x4","authorizationList":[{"chainId":"0x1","address":"{{{TestItem.AddressA}}}","nonce":"0x1","r":"0x0101010101010101010101010101010101010101010101010101010101010101","s":"0x0101010101010101010101010101010101010101010101010101010101010101"}]}""")!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest");

        JToken parsed = JToken.Parse(serialized);
        Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32602));
    }

    [TestCaseSource(nameof(ZeroBalanceWantCases))]
    public async Task Eth_call_zero_balance_reports_full_required_balance(
        string transactionJson, string? blockOverrideJson, string expectedDetailSubstring)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Cancun.Instance));

        object stateOverride = JsonSerializer.Deserialize<object>(
            """{"0x1111111111111111111111111111111111111111":{"balance":"0x0"}}""")!;
        object transaction = JsonSerializer.Deserialize<object>(transactionJson)!;

        object? blockOverride = blockOverrideJson is null ? null : JsonSerializer.Deserialize<object>(blockOverrideJson);
        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", stateOverride, blockOverride);

        JToken parsed = JToken.Parse(serialized);
        string message = parsed["error"]!["message"]!.Value<string>()!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32000));
            Assert.That(message, Does.Contain(TxErrorMessages.InsufficientFundsForGas));
            Assert.That(message, Does.Contain(expectedDetailSubstring));
        }
    }

    private static IEnumerable<TestCaseData> ZeroBalanceWantCases()
    {
        const string sender = "0x1111111111111111111111111111111111111111";
        const string recipient = "0xd8dA6BF26964aF9D7eEd9e03E53415D37aA96045";

        // gasLimit=0x100000 (1,048,576) × maxFeePerGas=10 gwei → want = 10,485,760,000,000,000.
        yield return new TestCaseData(
            $$"""
            {
                "from": "{{sender}}",
                "to":   "{{recipient}}",
                "gas":  "0x100000",
                "value": "0x0",
                "maxFeePerGas": "0x2540BE400",
                "maxPriorityFeePerGas": "0x3B9ACA00",
                "type": "0x2"
            }
            """,
            null,
            "have 0 want 10485760000000000")
        { TestName = "Eip1559: want includes gasLimit*maxFeePerGas" };

        // gasLimit × maxFeePerGas + blobGas(131072) × maxFeePerBlobGas → 11,796,480,000,000,000.
        yield return new TestCaseData(
            $$"""
            {
                "from": "{{sender}}",
                "to":   "{{recipient}}",
                "gas":  "0x100000",
                "value": "0x0",
                "maxFeePerGas": "0x2540BE400",
                "maxPriorityFeePerGas": "0x3B9ACA00",
                "maxFeePerBlobGas": "0x2540BE400",
                "blobVersionedHashes": ["0x0100000000000000000000000000000000000000000000000000000000000000"],
                "type": "0x3"
            }
            """,
            """{"blobBaseFee":"0x1"}""",
            "have 0 want 11796480000000000")
        { TestName = "Blob: want includes blobGas*maxFeePerBlobGas" };

        // blobBaseFee block override = UInt256.MaxValue → blobGas × MaxValue overflows during fee calc.
        yield return new TestCaseData(
            $$"""
            {
                "from": "{{sender}}",
                "to":   "{{recipient}}",
                "gas":  "0x100000",
                "value": "0x0",
                "maxFeePerGas": "0x2540BE400",
                "maxPriorityFeePerGas": "0x3B9ACA00",
                "maxFeePerBlobGas": "0x2540BE400",
                "blobVersionedHashes": ["0x0100000000000000000000000000000000000000000000000000000000000000"],
                "type": "0x3"
            }
            """,
            """{"blobBaseFee":"0xffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff"}""",
            "required balance exceeds 256 bits")
        { TestName = "Blob: blob base fee overflow reports 256-bit limit" };
    }

    // #16378: unknown block override keys must surface as -32602 on the call/trace/estimate entry points.
    [TestCase("eth_call")]
    [TestCase("eth_estimateGas")]
    [TestCase("debug_traceCall")]
    [TestCase("debug_traceCallMany")]
    public async Task Rpc_rejects_unknown_block_override_keys(string method)
    {
        using Context ctx = await Context.Create();
        object transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000"}""")!;
        object unknown = JsonSerializer.Deserialize<object>("""{"fooBar":"0x1"}""")!;

        string serialized = method switch
        {
            "debug_traceCall" => await RpcTest.TestSerializedRequest(ctx.Test.DebugRpcModule, method, transaction, "latest",
                new { blockOverrides = unknown }),
            "debug_traceCallMany" => await RpcTest.TestSerializedRequest(ctx.Test.DebugRpcModule, method,
                new[] { new { transactions = new[] { transaction }, blockOverride = unknown } }, "latest"),
            _ => await ctx.Test.TestEthRpc(method, transaction, "latest", null, unknown),
        };

        // JsonRpcService reports only the index of the argument that fails to deserialize, not the converter message.
        Assert.That(JToken.Parse(serialized)["error"]!["code"]!.Value<int>(), Is.EqualTo(ErrorCodes.InvalidParams), serialized);
    }

    // EIP-1474: QUANTITY fields in BlockOverrides must not have leading zero digits.
    [TestCase("""{"number":"0x0b"}""", TestName = "leading zero in number")]
    [TestCase("""{"time":"0x0b"}""", TestName = "leading zero in time")]
    [TestCase("""{"gasLimit":"0x0b"}""", TestName = "leading zero in gasLimit")]
    [TestCase("""{"baseFeePerGas":"0x0b"}""", TestName = "leading zero in baseFeePerGas")]
    [TestCase("""{"blobBaseFee":"0x0b"}""", TestName = "leading zero in blobBaseFee")]
    public async Task Eth_call_block_override_leading_zero_quantity_is_rejected(string blockOverrideJson)
    {
        using Context ctx = await Context.Create();
        object transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000"}""")!;
        object blockOverride = JsonSerializer.Deserialize<object>(blockOverrideJson)!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", null, blockOverride);

        JToken parsed = JToken.Parse(serialized);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(parsed["error"]!["code"]!.Value<int>(), Is.EqualTo(-32602));
            Assert.That(parsed["error"]!["message"]!.Value<string>(), Does.Contain("leading zero"));
        }
    }

    [TestCase("""{"number":"0x0"}""", TestName = "zero is valid in number")]
    [TestCase("""{"number":"0xb"}""", TestName = "no leading zero in number")]
    [TestCase("""{"time":"0xb"}""", TestName = "no leading zero in time")]
    [TestCase("""{"gasLimit":"0xb"}""", TestName = "no leading zero in gasLimit")]
    [TestCase("""{"baseFeePerGas":"0xb"}""", TestName = "no leading zero in baseFeePerGas")]
    [TestCase("""{"blobBaseFee":"0xb"}""", TestName = "no leading zero in blobBaseFee")]
    public async Task Eth_call_block_override_valid_quantity_is_accepted(string blockOverrideJson)
    {
        using Context ctx = await Context.Create();
        object transaction = JsonSerializer.Deserialize<object>("""{"to":"0xc200000000000000000000000000000000000000"}""")!;
        object blockOverride = JsonSerializer.Deserialize<object>(blockOverrideJson)!;

        string serialized = await ctx.Test.TestEthRpc("eth_call", transaction, "latest", null, blockOverride);

        Assert.That(JToken.Parse(serialized)["error"], Is.Null);
    }

    [Test]
    public async Task Calls_with_overrides_leave_the_head_header_unchanged(
        [Values("eth_call", "eth_estimateGas", "eth_createAccessList")] string method,
        [Values] bool priced)
    {
        using Context ctx = await Context.CreateWithLondonEnabled();
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        BlockHeader snapshot = head.Clone();
        string fees = priced ? $",\"gasPrice\":\"0x{head.BaseFeePerGas * 2:x}\"" : "";
        object transaction = JsonSerializer.Deserialize<object>($"{{\"from\":\"{TestItem.AddressA}\",\"to\":\"{TestItem.AddressB}\"{fees}}}")!;
        object stateOverride = JsonSerializer.Deserialize<object>($"{{\"{TestItem.AddressB}\":{{\"balance\":\"0x1\"}}}}")!;
        object blockOverride = JsonSerializer.Deserialize<object>($"{{\"gasLimit\":\"0x1000000\",\"time\":\"0x{head.Timestamp + 1:x}\"}}")!;

        string serialized = method == "eth_createAccessList"
            ? await ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride)
            : await ctx.Test.TestEthRpc(method, transaction, "latest", stateOverride, blockOverride);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(serialized)["error"], Is.Null, serialized);
            Assert.That(head.GasUsed, Is.EqualTo(snapshot.GasUsed));
            Assert.That(head.GasLimit, Is.EqualTo(snapshot.GasLimit));
            Assert.That(head.BaseFeePerGas, Is.EqualTo(snapshot.BaseFeePerGas));
            Assert.That(head.Timestamp, Is.EqualTo(snapshot.Timestamp));
            Assert.That(head.BlobGasUsed, Is.EqualTo(snapshot.BlobGasUsed));
            Assert.That(head.StateRoot, Is.EqualTo(snapshot.StateRoot));
            Assert.That(head.IsPostMerge, Is.EqualTo(snapshot.IsPostMerge));
        }
    }

}
