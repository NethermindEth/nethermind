// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using NUnit.Framework.Constraints;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private const string FeePolicySender = "0xc010000000000000000000000000000000000000";
    private const string FeePolicyTarget = "0xc020000000000000000000000000000000000000";
    private const string FeePolicyChild = "0xc030000000000000000000000000000000000000";
    // GASPRICE, BASEFEE, CALLER BALANCE, ORIGIN BALANCE, SELFBALANCE, CALLVALUE.
    private const string FeePolicySnapshot = "0x3a6000524860205233316040523231606052476080523460a05260c06000f3";
    private const string FeePolicyLegacy = "\"gasPrice\":\"0x14\"";
    private const string FeePolicy1559 = "\"maxFeePerGas\":\"0x14\",\"maxPriorityFeePerGas\":\"0x3\"";

    private const RpcCallKind EveryCallKind = RpcCallKind.Call | RpcCallKind.CreateAccessList | RpcCallKind.EstimateGas | RpcCallKind.TraceCall;

    /// <summary>A context whose calls of <paramref name="appliesTo"/> follow <paramref name="chargeFees"/> and <paramref name="validateLegacy"/>,
    /// composed around the chain's processor as a plugin would; only the default decorator when <paramref name="chargeFees"/> is null.</summary>
    private static Task<Context> FeePolicyContext(bool? chargeFees = false, bool validateLegacy = false,
        FeePolicyExecutions? executions = null, RpcCallKind appliesTo = RpcCallKind.Call, IBlockPreprocessorStep? preprocessorStep = null) =>
        Context.Create(new TestSpecProvider(London.Instance), configurer: builder =>
    {
        if (preprocessorStep is not null) builder.AddLast<IBlockPreprocessorStep>(_ => preprocessorStep);
        if (!chargeFees.HasValue) return;
        RpcCallFeeDecorator decorator = new(chargeFees.Value, validateLegacy, appliesTo);
        builder.AddScoped<ITransactionProcessor, RpcCallFeeTransactionProcessor>();
        builder.AddSingleton<ICallTransactionProcessorDecorator>(executions is null ? decorator : new FeePolicyRecordingDecorator(decorator, executions));
    });

    private static JsonElement FeePolicyRequest(string fees = FeePolicyLegacy, string gas = "0x186a0", string value = "0x0") =>
        JsonSerializer.Deserialize<JsonElement>($$"""{"from":"{{FeePolicySender}}","to":"{{FeePolicyTarget}}","gas":"{{gas}}","value":"{{value}}"{{(fees.Length == 0 ? "" : "," + fees)}}} """);

    private static Dictionary<string, object> FeePolicyState(string balance = "0x0", string code = FeePolicySnapshot) => new()
    {
        [FeePolicySender] = new { balance, nonce = "0x0", code = "0x" },
        [FeePolicyTarget] = new { balance = "0x7", code },
    };

    private static async Task<JToken> FeePolicyCall(Context ctx, JsonElement request,
        Dictionary<string, object>? state = null, string baseFee = "0x1", string method = "eth_call") =>
        JToken.Parse(await ctx.Test.TestEthRpc(method, request, "latest", state ?? FeePolicyState(),
            new { baseFeePerGas = baseFee }));

    private static string FeePolicyWords(params ulong[] words) => "0x" + string.Concat(words.Select(word => word.ToString("x64")));

    private static void AssertFeePolicyOutput(JToken response, string expected)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Null, response.ToString());
            Assert.That((string?)response["result"], Is.EqualTo(expected), response.ToString());
        }
    }

    [Test]
    public async Task RpcCallFeePolicy_unfunded_explicit_gas_requires_opt_in(
        [Values(null, true, false)] bool? chargeFees, [Values] bool dynamicFees)
    {
        using Context ctx = await FeePolicyContext(chargeFees, validateLegacy: true);
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(dynamicFees ? FeePolicy1559 : FeePolicyLegacy));
        if (chargeFees is false)
            AssertFeePolicyOutput(response, FeePolicyWords(dynamicFees ? 4UL : 20UL, 1, 0, 0, 7, 0));
        else
            Assert.That((string?)response["error"]?["message"], Does.Contain(TxErrorMessages.InsufficientFundsForGas), response.ToString());
    }

    [Test]
    public async Task RpcCallFeePolicy_balance_opcodes_observe_only_value_or_upfront_fee_debit(
        [Values(null, true, false)] bool? chargeFees, [Values] bool dynamicFees)
    {
        using Context ctx = await FeePolicyContext(chargeFees, validateLegacy: true);
        ulong price = dynamicFees ? 4UL : 20UL;
        ulong balance = 10_000_000;
        ulong remaining = balance - 5 - (chargeFees is false ? 0 : 100_000 * price);
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(dynamicFees ? FeePolicy1559 : FeePolicyLegacy, value: "0x5"),
            FeePolicyState("0x989680"));
        AssertFeePolicyOutput(response, FeePolicyWords(price, 1, remaining, remaining, 12, 5));
    }

    [TestCase("", 0UL)]
    [TestCase("\"gasPrice\":\"0x0\"", 0UL)]
    [TestCase("\"maxFeePerGas\":\"0x0\",\"maxPriorityFeePerGas\":\"0x0\"", 0UL)]
    public async Task RpcCallFeePolicy_zero_fees_preserve_zero_basefee_context(string fees, ulong price)
    {
        using Context ctx = await FeePolicyContext();
        AssertFeePolicyOutput(await FeePolicyCall(ctx, FeePolicyRequest(fees), baseFee: "0x64"),
            FeePolicyWords(price, 0, 0, 0, 7, 0));
    }

    [TestCase("0x0", true)]
    [TestCase("0x5", true)]
    [TestCase("0x6", false)]
    public async Task RpcCallFeePolicy_value_affordability_is_not_disabled(string value, bool succeeds)
    {
        using Context ctx = await FeePolicyContext();
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(value: value), FeePolicyState("0x5"));
        if (succeeds)
        {
            ulong transferred = Convert.ToUInt64(value[2..], 16);
            AssertFeePolicyOutput(response, FeePolicyWords(20, 1, 5 - transferred, 5 - transferred, 7 + transferred, transferred));
        }
        else
            Assert.That(response["error"], Is.Not.Null, response.ToString());
    }

    [Test]
    public async Task RpcCallFeePolicy_fields_are_independent([Values] bool chargeFees, [Values] bool validateLegacy)
    {
        using Context ctx = await FeePolicyContext(chargeFees, validateLegacy);
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest("\"gasPrice\":\"0x2\""),
            FeePolicyState("0x989680"), "0x64");
        if (validateLegacy)
            Assert.That((string?)response["error"]?["message"], Does.Contain("max fee per gas less than block base fee"), response.ToString());
        else
        {
            ulong remaining = 10_000_000UL - (chargeFees ? 200_000UL : 0);
            AssertFeePolicyOutput(response, FeePolicyWords(2, 100, remaining, remaining, 7, 0));
        }
    }

    [Test]
    public async Task RpcCallFeePolicy_fee_cap_validation_precedes_intrinsic_gas_and_invalid_opcode(
        [Values("0x0", "0x186a0")] string gas, [Values] bool priorityAboveCap,
        [Values] bool validateLegacy)
    {
        using Context ctx = await FeePolicyContext(false, validateLegacy);
        string fees = "\"maxFeePerGas\":\"0x2\",\"maxPriorityFeePerGas\":\"" + (priorityAboveCap ? "0x3" : "0x1") + "\"";
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(fees, gas), FeePolicyState(code: "0xfe"), "0x64");
        string expected = priorityAboveCap
            ? "max priority fee per gas higher than max fee per gas"
            : "max fee per gas less than block base fee";
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int?)response["error"]?["code"], Is.EqualTo(-32000), response.ToString());
            Assert.That((string?)response["error"]?["message"], Does.Contain(expected), response.ToString());
            if (priorityAboveCap)
                Assert.That((string?)response["error"]?["message"], Does.Contain("maxPriorityFeePerGas: 3, maxFeePerGas: 2"), response.ToString());
        }
    }

    [Test]
    public async Task RpcCallFeePolicy_huge_legacy_price_does_not_multiply_fees_or_require_funding([Values(32, 64)] int hexDigits)
    {
        using Context ctx = await FeePolicyContext();
        string quantity = new('f', hexDigits);
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest($"\"gasPrice\":\"0x{quantity}\""));
        AssertFeePolicyOutput(response, "0x" + quantity.PadLeft(64, '0') + FeePolicyWords(1, 0, 0, 7, 0)[2..]);
    }

    [Test]
    public async Task RpcCallFeePolicy_nested_call_preserves_caller_origin_and_value_balances()
    {
        using Context ctx = await FeePolicyContext();
        // CALL child with value 3, copying its six-word snapshot into memory; return it plus the CALL success bit.
        string parentCode = "0x60c0600060006000600373" + FeePolicyChild[2..] + "5af160c05260e06000f3";
        Dictionary<string, object> state = FeePolicyState("0x5", parentCode);
        state[FeePolicyChild] = new { balance = "0xb", code = FeePolicySnapshot };
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(value: "0x5"), state);
        AssertFeePolicyOutput(response, FeePolicyWords(20, 1, 9, 0, 14, 3, 1));
    }

    [Test]
    public async Task RpcCallFeePolicy_intrinsic_gas_is_still_required([Values] bool dynamicFees)
    {
        using Context ctx = await FeePolicyContext();
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(dynamicFees ? FeePolicy1559 : FeePolicyLegacy, gas: "0x0"));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Not.Null, response.ToString());
            Assert.That((string?)response["error"]?["message"], Does.Contain("intrinsic gas"), response.ToString());
        }
    }

    [TestCase("fe", "invalid opcode", false)]
    [TestCase("01", "stack underflow", false)]
    [TestCase("20", "stack underflow", true)]
    public async Task RpcCallFeePolicy_failure_text_runs_through_the_decorator_and_restores_state(string opcode, string message, bool replay)
    {
        FeePolicyExecutions executions = new();
        using Context ctx = await FeePolicyContext(executions: executions);
        _ = ctx.Test;
        executions.Options.Clear();
        // SSTORE first. The unfunded sender makes any run that escapes the decorator fail on gas funds.
        JToken response = await FeePolicyCall(ctx, FeePolicyRequest(), FeePolicyState(code: "0x6001600055" + opcode));
        const ExecutionOptions call = ExecutionOptions.SkipValidation | ExecutionOptions.BuildUp | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps;
        ExecutionOptions[] expected = replay ? [call, ExecutionOptions.CommitAndRestore | ExecutionOptions.SkipTxGasCaps] : [call];
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)response["error"]?["message"], Does.Contain(message), response.ToString());
            Assert.That(executions.Options, Is.EqualTo(expected));
        }
        AssertFeePolicyOutput(await FeePolicyCall(ctx, FeePolicyRequest(), FeePolicyState(code: "0x60005460005260206000f3")), FeePolicyWords(0));
    }

    [Test]
    public async Task RpcCallFeePolicy_successive_calls_restore_overrides_balances_and_storage()
    {
        using Context ctx = await FeePolicyContext();
        string balanceBefore = await ctx.Test.TestEthRpc("eth_getBalance", FeePolicySender, "latest");
        string targetBefore = await ctx.Test.TestEthRpc("eth_getBalance", FeePolicyTarget, "latest");
        for (int i = 0; i < 2; i++)
        {
            AssertFeePolicyOutput(await FeePolicyCall(ctx, FeePolicyRequest(value: "0x5"), FeePolicyState("0x5")),
                FeePolicyWords(20, 1, 0, 0, 12, 5));
            AssertFeePolicyOutput(await FeePolicyCall(ctx, FeePolicyRequest(FeePolicy1559)), FeePolicyWords(4, 1, 0, 0, 7, 0));
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await ctx.Test.TestEthRpc("eth_getBalance", FeePolicySender, "latest"), Is.EqualTo(balanceBefore));
            Assert.That(await ctx.Test.TestEthRpc("eth_getBalance", FeePolicyTarget, "latest"), Is.EqualTo(targetBefore));
        }
        JToken unoverridden = JToken.Parse(await ctx.Test.TestEthRpc("eth_call", FeePolicyRequest(""), "latest"));
        AssertFeePolicyOutput(unoverridden, "0x");
    }

    [Test]
    public async Task RpcCallFeePolicy_estimate_keeps_affordability_after_fee_free_call([Values] bool dynamicFees)
    {
        using Context ctx = await FeePolicyContext();
        JsonElement request = FeePolicyRequest(dynamicFees ? FeePolicy1559 : FeePolicyLegacy);
        AssertFeePolicyOutput(await FeePolicyCall(ctx, request), FeePolicyWords(dynamicFees ? 4UL : 20UL, 1, 0, 0, 7, 0));
        JToken estimate = await FeePolicyCall(ctx, request, method: "eth_estimateGas");
        Assert.That((string?)estimate["error"]?["message"], Does.Contain("insufficient funds"), estimate.ToString());
        AssertFeePolicyOutput(await FeePolicyCall(ctx, request), FeePolicyWords(dynamicFees ? 4UL : 20UL, 1, 0, 0, 7, 0));
    }

    [Test]
    public async Task RpcCallFeePolicy_debug_retains_upfront_payment_unless_opted_in(
        [Values(null, RpcCallKind.Call, RpcCallKind.Call | RpcCallKind.TraceCall)] RpcCallKind? appliesTo)
    {
        using Context ctx = await FeePolicyContext(appliesTo is null ? null : false, appliesTo: appliesTo ?? RpcCallKind.None);
        JsonElement request = FeePolicyRequest();
        Dictionary<string, object> state = FeePolicyState("0x989680");
        if (appliesTo is not null)
            AssertFeePolicyOutput(await FeePolicyCall(ctx, request, state), FeePolicyWords(20, 1, 10_000_000, 10_000_000, 7, 0));
        string response = await RpcTest.TestSerializedRequest(ctx.Test.DebugRpcModule, "debug_traceCall", request, "latest",
            new { tracer = "callTracer", stateOverrides = state, blockOverrides = new { baseFeePerGas = "0x1" } });
        JToken json = JToken.Parse(response);
        ulong remaining = appliesTo?.HasFlag(RpcCallKind.TraceCall) == true ? 10_000_000UL : 8_000_000UL;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"]?["output"], Is.EqualTo(FeePolicyWords(20, 1, remaining, remaining, 7, 0)), response);
        }
    }

    [Test]
    public async Task RpcCallFeePolicy_default_decorator_wraps_no_call()
    {
        using Context ctx = await FeePolicyContext(chargeFees: null);
        Assert.That(ctx.Test.Container.Resolve<ICallTransactionProcessorDecorator>(), Is.SameAs(NullCallTransactionProcessorDecorator.Instance));
    }

    [Test]
    public async Task RpcCallFeePolicy_wraps_a_call_only_when_its_kind_is_opted_in(
        [Values("eth_call", "eth_createAccessList", "eth_estimateGas", "eth_fillTransaction", "debug_traceCall", "debug_traceCallMany", "trace_call", "trace_callMany")] string method,
        [Values] bool optedIn)
    {
        RpcCallKind kind = method switch
        {
            "eth_call" => RpcCallKind.Call,
            "eth_createAccessList" => RpcCallKind.CreateAccessList,
            "eth_estimateGas" or "eth_fillTransaction" => RpcCallKind.EstimateGas,
            _ => RpcCallKind.TraceCall,
        };
        IResolveConstraint wrappedRuns = method switch
        {
            // A search runs the call as many times as it needs.
            "eth_createAccessList" or "eth_estimateGas" or "eth_fillTransaction" => Is.Not.Empty,
            "debug_traceCallMany" or "trace_callMany" => Has.Count.EqualTo(2),
            _ => Has.Count.EqualTo(1),
        };
        FeePolicyExecutions executions = new();
        using Context ctx = await FeePolicyContext(chargeFees: true, executions: executions, appliesTo: optedIn ? kind : EveryCallKind & ~kind);
        JToken response = JToken.Parse(await CallFamilyRequest(ctx.Test, method));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response["error"], Is.Null, response.ToString());
            Assert.That(executions.Options, optedIn ? wrappedRuns : Is.Empty, "runs through the decorator");
            Assert.That(executions.RunsWithoutBlockContext, Is.Zero, "decorated runs started without a block execution context");
        }
    }

    [Test]
    public async Task RpcCallFeePolicy_debug_traceCall_sees_what_preprocessing_fills_in([Values] bool optedIn, [Values] bool prevRandaoOverride)
    {
        AuthorRecovery authorRecovery = new();
        using Context ctx = await FeePolicyContext(chargeFees: optedIn ? false : null, appliesTo: RpcCallKind.TraceCall, preprocessorStep: authorRecovery);
        TestRpcBlockchain chain = ctx.Test;
        // Set once the chain is built, so only the traced call's block gets the author.
        authorRecovery.Author = TestItem.AddressF;
        // COINBASE, returned as a word.
        Dictionary<string, object> state = new() { [FeePolicyTarget] = new { code = "0x4160005260206000f3" } };
        string response = await RpcTest.TestSerializedRequest(chain.DebugRpcModule, "debug_traceCall", FeePolicyRequest(""), "latest",
            new { tracer = "callTracer", stateOverrides = state, blockOverrides = prevRandaoOverride ? new { prevRandao = TestItem.KeccakA } : null });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((string?)json["result"]?["output"], Is.EqualTo(TestItem.AddressF.Bytes.PadLeft(32).ToHexString(true)), response);
        }
    }

    [TestCase("eth_simulateV1", 0)]
    [TestCase("debug_traceCallMany", 0)] // A bundle with its own override runs the bundles as a simulation.
    [TestCase("trace_rawTransaction", 0)]
    [TestCase("debug_traceTransaction", 0)]
    [TestCase("trace_replayTransaction", 0)]
    [TestCase("debug_traceCall", 1)] // At a txIndex: only the call, not the mined transaction replayed ahead of it.
    public async Task RpcCallFeePolicy_never_wraps_simulations_signed_transactions_or_replays(string method, int wrappedRuns)
    {
        FeePolicyExecutions executions = new();
        using Context ctx = await FeePolicyContext(chargeFees: true, executions: executions, appliesTo: EveryCallKind);
        TestRpcBlockchain chain = ctx.Test;
        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
        Block block = await chain.AddBlock(SignedTransfer(nonce), SignedTransfer(nonce + 1));
        Assert.That(block.Transactions, Has.Length.EqualTo(2), "precondition: both transactions are included");
        executions.Options.Clear();

        JsonElement call = FeePolicyRequest("");
        string[] types = ["trace"];
        string response = method switch
        {
            "eth_simulateV1" => await chain.TestEthRpc(method, new { blockStateCalls = new[] { new { calls = new[] { call } } } }, "latest"),
            "debug_traceCallMany" => await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method,
                new[] { new { transactions = new[] { call }, blockOverride = new { baseFeePerGas = "0x1" } } }, "latest"),
            "trace_rawTransaction" => await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method,
                TxDecoder.Instance.Encode(SignedTransfer(nonce + 2), RlpBehaviors.SkipTypedWrapping), types),
            "debug_traceTransaction" => await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, block.Transactions[1].Hash!),
            "trace_replayTransaction" => await RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, block.Transactions[1].Hash!, types),
            "debug_traceCall" => await RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, call, "latest", new { txIndex = "0x1" }),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, null),
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(JToken.Parse(response)["error"], Is.Null, response);
            Assert.That(executions.Options, Has.Count.EqualTo(wrappedRuns), "runs through the decorator");
        }
    }

    private static Transaction SignedTransfer(ulong nonce) => Build.A.Transaction.WithTo(TestItem.AddressC).WithNonce(nonce)
        .WithGasPrice(2.GWei).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

    /// <summary>
    /// Runs <paramref name="method"/> with a zero-priced call, made twice by the <c>*_callMany</c> methods. As
    /// <c>eth_fillTransaction</c> prices what it fills, it fills a transfer from a funded account instead.
    /// </summary>
    private static Task<string> CallFamilyRequest(TestRpcBlockchain chain, string method)
    {
        JsonElement call = FeePolicyRequest("");
        string[] types = ["trace"];
        return method switch
        {
            "eth_fillTransaction" => chain.TestEthRpc(method, new { from = TestItem.AddressB, to = TestItem.AddressC }),
            "debug_traceCall" => RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, call, "latest"),
            "debug_traceCallMany" => RpcTest.TestSerializedRequest(chain.DebugRpcModule, method, new[] { new { transactions = new[] { call, call } } }, "latest"),
            "trace_call" => RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, call, types, "latest"),
            "trace_callMany" => RpcTest.TestSerializedRequest(chain.TraceRpcModule, method, new[] { new object[] { call, types }, new object[] { call, types } }, "latest"),
            _ => chain.TestEthRpc(method, call, "latest"),
        };
    }

    [Test]
    public async Task RpcCallFeePolicy_simulate_retains_fee_debit_and_settlement([Values] bool validation)
    {
        using Context ctx = await FeePolicyContext();
        // STOP costs exactly intrinsic gas, making the second call's observed balance deterministic.
        var payload = new
        {
            validation,
            blockStateCalls = new[]
            {
                new
                {
                    blockOverrides = new { baseFeePerGas = "0x1" },
                    stateOverrides = FeePolicyState("0x989680", "0x00"),
                    calls = new[]
                    {
                        FeePolicyRequest(),
                        FeePolicyRequest("\"gasPrice\":\"0x14\"", value: "0x0")
                    }
                }
            }
        };
        // Observe sender balance through a separate target so the first call has no VM gas cost.
        Dictionary<string, object> state = payload.blockStateCalls[0].stateOverrides;
        state[FeePolicyChild] = new { code = FeePolicySnapshot, balance = "0x7" };
        JsonElement second = JsonSerializer.Deserialize<JsonElement>(FeePolicyRequest().GetRawText().Replace(FeePolicyTarget, FeePolicyChild));
        payload.blockStateCalls[0].calls[1] = second;
        JToken response = JToken.Parse(await ctx.Test.TestEthRpc("eth_simulateV1", payload, "latest"));
        Assert.That(response["error"], Is.Null, response.ToString());
        JToken calls = response["result"]![0]!["calls"]!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((string?)calls[0]?["status"], Is.EqualTo("0x1"), response.ToString());
            Assert.That((string?)calls[1]?["status"], Is.EqualTo("0x1"), response.ToString());
            Assert.That((string?)calls[1]?["returnData"], Is.EqualTo(FeePolicyWords(20, 1, 7_580_000, 7_580_000, 7, 0)), response.ToString());
        }
    }

    /// <summary>Sets the author of the blocks it preprocesses once <see cref="Author"/> is set, as Clique's author recovery does.</summary>
    private sealed class AuthorRecovery : IBlockPreprocessorStep
    {
        public Address? Author { get; set; }

        public void RecoverData(Block block)
        {
            if (Author is not null) block.Header.Author = Author;
        }
    }

    private sealed class FeePolicyExecutions
    {
        public List<ExecutionOptions> Options { get; } = [];
        public int RunsWithoutBlockContext { get; set; }
    }

    private sealed class FeePolicyRecordingDecorator(ICallTransactionProcessorDecorator inner, FeePolicyExecutions executions)
        : ICallTransactionProcessorDecorator
    {
        public RpcCallKind AppliesTo => inner.AppliesTo;

        public ITransactionProcessor Decorate(ITransactionProcessor processor) => new Recording(inner.Decorate(processor), executions);

        private sealed class Recording(ITransactionProcessor inner, FeePolicyExecutions executions) : ITransactionProcessor
        {
            private bool _hasBlockContext;

            public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
            {
                executions.Options.Add(options);
                if (!_hasBlockContext) executions.RunsWithoutBlockContext++;
                return inner.Process(transaction, txTracer, options);
            }

            public void SetBlockExecutionContext(BlockHeader blockHeader)
            {
                _hasBlockContext = true;
                inner.SetBlockExecutionContext(blockHeader);
            }

            public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext)
            {
                _hasBlockContext = true;
                inner.SetBlockExecutionContext(in blockExecutionContext);
            }
        }
    }
}
