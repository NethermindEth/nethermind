// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.JsonRpc.Test;
using Nethermind.JsonRpc.Test.Modules;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Newtonsoft.Json.Linq;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Optimism.Test.Rpc;

/// <summary>
/// The call-argument RPC routes on a chain that runs <see cref="OptimismTransactionProcessor"/> with a non-zero L1 data
/// fee and operator fee: eth_call, eth_estimateGas, debug_traceCall (plain and with txIndex), eth_simulateV1 (with and
/// without validation), trace_call and trace_callMany. op-geth reserves neither fee when it buys gas for a call built
/// from arguments; here none of these routes charges either fee to the call, while mined transactions, and their
/// replays, pay both.
/// </summary>
[Parallelizable(ParallelScope.All)]
public class OptimismEthCallRollupFeeTests
{
    private const ulong L1Cost = 7_000_000;
    private const ulong OperatorFeePerGas = 3;
    private const ulong CallGas = 100_000;
    private const ulong MaxFeePerGas = 20_000_000_000;
    private static readonly Address Unfunded = new("0x00000000000000000000000000000000000c0ffe");
    private static readonly Address L1FeeRecipient = TestItem.AddressF;
    private static readonly Address OverriddenAccount = new("0x00000000000000000000000000000000000dead1");

    [Test]
    public async Task Eth_call_is_not_charged_rollup_fees([Values] bool funded, [Values] bool withStateOverride)
    {
        using Context ctx = await Context.Create();
        Address sender = funded ? TestItem.AddressB : Unfunded;

        string response = await ctx.Chain.TestEthRpc("eth_call", Params($"[{CallFrom(sender, ctx.Probe)}, \"latest\"{Override(withStateOverride)}]"));

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        AssertBalance(json["result"], ctx.HeadBalance(sender), response);
    }

    [Test]
    public async Task Debug_traceCall_is_not_charged_rollup_fees([Values] bool funded)
    {
        using Context ctx = await Context.Create();
        Address sender = funded ? TestItem.AddressB : Unfunded;

        string response = await RpcTest.TestSerializedRequest(ctx.Chain.DebugRpcModule, "debug_traceCall",
            Params($"[{CallFrom(sender, ctx.Probe)}, \"latest\", {{\"disableStack\":true}}]"));

        AssertTraceReturns(response, ctx.HeadBalance(sender));
    }

    [Test]
    public async Task Eth_simulateV1_without_validation_is_not_charged_rollup_fees()
    {
        using Context ctx = await Context.Create();

        foreach (Address sender in new[] { Unfunded, TestItem.AddressB })
        {
            (JToken block, string blockResponse) = await SimulateCall(ctx, CallFrom(sender, ctx.Probe), validation: false);
            AssertBalance(block["calls"]?[0]?["returnData"], ctx.HeadBalance(sender), blockResponse);
        }
    }

    [Test]
    public async Task Validated_eth_simulateV1_matches_the_chain_without_rollup_fees()
    {
        using Context ctx = await Context.Create();

        // With a 1 wei tip the validated call runs at a positive price, so it prepays its gas and settles after it.
        // The same chain without rollup fees must see the same balance during the call and end in the same state.
        using Context withoutFees = await Context.Create(feesOn: false);
        string priced = $"{{\"from\":\"{TestItem.AddressB}\",\"to\":\"{ctx.Probe}\",\"gas\":\"0x{CallGas:x}\",\"maxFeePerGas\":\"0x{MaxFeePerGas:x}\",\"maxPriorityFeePerGas\":\"0x1\",\"value\":\"0x0\"}}";

        (JToken charged, string response) = await SimulateCall(ctx, priced, validation: true);
        (JToken reference, string referenceResponse) = await SimulateCall(withoutFees, priced, validation: true);

        ulong baseFee = System.Convert.ToUInt64(reference["baseFeePerGas"]!.Value<string>(), 16);
        UInt256 gasReservation = (UInt256)CallGas * System.Math.Min(MaxFeePerGas, baseFee + 1);
        AssertBalance(reference["calls"]?[0]?["returnData"], withoutFees.HeadBalance(TestItem.AddressB) - gasReservation, referenceResponse);
        string both = $"{response}{System.Environment.NewLine}{referenceResponse}";
        Assert.That(reference["stateRoot"]?.Value<string>(), Is.Not.Null.And.Match("^0x[0-9a-fA-F]{64}$"), referenceResponse);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(charged["calls"]?[0]?["returnData"]?.Value<string>(), Is.EqualTo(reference["calls"]?[0]?["returnData"]?.Value<string>()), both);
            Assert.That(charged["stateRoot"]?.Value<string>(), Is.EqualTo(reference["stateRoot"]?.Value<string>()), both);
        }
    }

    [Test]
    public async Task Trace_call_and_callMany_are_not_charged_rollup_fees([Values("trace_call", "trace_callMany")] string method, [Values] bool funded)
    {
        using Context ctx = await Context.Create();
        Address sender = funded ? TestItem.AddressB : Unfunded;
        string call = CallFrom(sender, ctx.Probe);
        string parameters = method == "trace_call" ? $"[{call}, [\"trace\"], \"latest\"]" : $"[[[{call}, [\"trace\"]]], \"latest\"]";

        string response = await RpcTest.TestSerializedRequest(ctx.Chain.TraceRpcModule, method, Params(parameters));

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        JToken? result = method == "trace_call" ? json["result"] : json["result"]?[0];
        AssertBalance(result?["output"], ctx.HeadBalance(sender), response);
    }

    [Test]
    public async Task Eth_estimateGas_from_unfunded_sender_succeeds()
    {
        using Context ctx = await Context.Create();

        string response = await ctx.Chain.TestEthRpc("eth_estimateGas", Params($"[{CallFrom(Unfunded, ctx.Probe)}, \"latest\"]"));

        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"]?.Value<string>(), Is.Not.Null, response);
        }
    }

    /// <summary>
    /// A mined block pays both fees. debug_traceCall with txIndex 1 replays the block's first transaction, which pays
    /// again, and runs the call in place of the second one, exempt.
    /// </summary>
    [Test]
    public async Task Mined_transactions_pay_and_only_the_indexed_call_is_exempt()
    {
        using Context ctx = await Context.Create();
        UInt256 l1VaultBefore = ctx.HeadBalance(L1FeeRecipient);
        UInt256 operatorVaultBefore = ctx.HeadBalance(PreDeploys.OperatorFeeRecipient);
        Transaction tx0 = ctx.Transfer(TestItem.PrivateKeyB);
        Transaction tx1 = ctx.Transfer(TestItem.PrivateKeyA);

        Block block = await ctx.Chain.AddBlock(tx0, tx1);

        TxReceipt[] receipts = ctx.Chain.ReceiptStorage.Get(block);
        Assert.That(block.Transactions, Has.Length.EqualTo(2), "precondition: both transactions are mined");
        Address first = block.Transactions[0].SenderAddress!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.AnyOf(TestItem.AddressA, TestItem.AddressB), "precondition: the first transaction is one of the transfers");
            Assert.That(block.Beneficiary, Is.Not.AnyOf(TestItem.AddressA, TestItem.AddressB, L1FeeRecipient, PreDeploys.OperatorFeeRecipient), "precondition: the beneficiary is no party");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts, Has.Length.EqualTo(2));
            Assert.That(ctx.HeadBalance(L1FeeRecipient) - l1VaultBefore, Is.EqualTo((UInt256)(2 * L1Cost)), "L1 fee vault");
            Assert.That(ctx.HeadBalance(PreDeploys.OperatorFeeRecipient) - operatorVaultBefore,
                Is.EqualTo((UInt256)(receipts[0].GasUsed + receipts[1].GasUsed) * OperatorFeePerGas), "operator fee vault");
        }

        // Both transfers go to AddressC, so the head balance of the first sender is its balance after the first transfer.
        string response = await RpcTest.TestSerializedRequest(ctx.Chain.DebugRpcModule, "debug_traceCall",
            Params($"[{CallFrom(first, ctx.Probe)}, \"latest\", {{\"txIndex\":\"0x1\",\"disableStack\":true}}]"));

        AssertTraceReturns(response, ctx.HeadBalance(first));
    }

    /// <summary>Simulates one block with one call and returns that block.</summary>
    private static async Task<(JToken Block, string Response)> SimulateCall(Context ctx, string call, bool validation)
    {
        string response = await ctx.Chain.TestEthRpc("eth_simulateV1",
            Params($"[{{\"blockStateCalls\":[{{\"calls\":[{call}]}}],\"validation\":{(validation ? "true" : "false")}}}, \"latest\"]"));

        JToken json = JToken.Parse(response);
        Assert.That(json["error"], Is.Null, response);
        JToken block = json["result"]![0]!;
        Assert.That(block["calls"]?[0]?["status"]?.Value<string>(), Is.EqualTo("0x1"), response);
        return (block, response);
    }

    private static void AssertTraceReturns(string response, UInt256 balance)
    {
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That(json["result"]?["failed"]?.Value<bool>(), Is.False, response);
        }

        AssertBalance(json["result"]?["returnValue"], balance, response);
    }

    /// <summary>The probe returns BALANCE(CALLER) as one 32-byte word.</summary>
    private static void AssertBalance(JToken? returned, UInt256 balance, string response)
    {
        byte[] bytes = Bytes.FromHexString(returned?.Value<string>() ?? "0x");
        Assert.That(bytes, Has.Length.EqualTo(32), response);
        UInt256 seen = new(bytes, isBigEndian: true);
        Assert.That(seen, Is.EqualTo(balance), $"the call saw {(seen > balance ? seen - balance : balance - seen)} wei {(seen > balance ? "more" : "less")} than the balance; {response}");
    }

    private static string CallFrom(Address from, Address to) =>
        $"{{\"from\":\"{from}\",\"to\":\"{to}\",\"gas\":\"0x{CallGas:x}\",\"gasPrice\":\"0x0\",\"value\":\"0x0\"}}";

    // Any state override routes eth_call through the exclusive processing scope instead of the shareable one.
    private static string Override(bool withStateOverride) =>
        withStateOverride ? $", {{\"{OverriddenAccount}\":{{\"balance\":\"0x1\"}}}}" : "";

    private static object?[] Params(string json) => [.. JsonDocument.Parse(json).RootElement.Clone().EnumerateArray()];

    private sealed class Context : System.IDisposable
    {
        private bool _feesOn;

        public TestRpcBlockchain Chain { get; private set; } = null!;
        public Address Probe { get; private set; } = null!;

        /// <param name="feesOn">False keeps both rollup fees at zero, as a baseline.</param>
        public static async Task<Context> Create(bool feesOn = true)
        {
            Context ctx = new();

            ICostHelper costHelper = Substitute.For<ICostHelper>();
            costHelper.ComputeL1Cost(Arg.Any<Transaction>(), Arg.Any<BlockHeader>(), Arg.Any<IWorldState>())
                .Returns(_ => ctx._feesOn ? (UInt256)L1Cost : UInt256.Zero);
            costHelper.ComputeOperatorCost(Arg.Any<ulong>(), Arg.Any<BlockHeader>(), Arg.Any<IWorldState>())
                .Returns(call => ctx._feesOn ? (UInt256)call.ArgAt<ulong>(0) * OperatorFeePerGas : UInt256.Zero);

            IOptimismSpecHelper specHelper = Substitute.For<IOptimismSpecHelper>();
            specHelper.IsBedrock(Arg.Any<BlockHeader>()).Returns(_ => ctx._feesOn);
            specHelper.IsIsthmus(Arg.Any<BlockHeader>()).Returns(_ => ctx._feesOn);
            specHelper.L1FeeReceiver.Returns(L1FeeRecipient);

            ctx.Chain = await TestRpcBlockchain.ForTest(SealEngineType.Optimism).Build(builder => builder
                .AddSingleton<ISpecProvider>(new TestSpecProvider(Prague.Instance))
                .AddSingleton(specHelper)
                .AddSingleton(costHelper)
                // As OptimismPlugin registers it.
                .AddScoped<ITransactionProcessor, OptimismTransactionProcessor>());

            // A contract that returns BALANCE(CALLER), and a funded operator fee vault, before the fees start.
            byte[] runtime = Prepare.EvmCode
                .Op(Instruction.CALLER).Op(Instruction.BALANCE)
                .PushData(0).Op(Instruction.MSTORE)
                .Return(32, 0)
                .Done;
            ulong nonce = ctx.Chain.StateReader.GetNonce(ctx.Chain.BlockTree.Head!.Header, TestItem.AddressA);
            Transaction deploy = Pay(Build.A.Transaction.WithCode(Prepare.EvmCode.ForInitOf(runtime).Done)
                .WithNonce(nonce).WithGasLimit(200_000), ctx.Chain).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction fundVault = Pay(Build.A.Transaction.To(PreDeploys.OperatorFeeRecipient).WithValue(1)
                .WithNonce(nonce + 1), ctx.Chain).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await ctx.Chain.AddBlock(deploy, fundVault);
            ctx.Probe = ContractAddress.From(TestItem.AddressA, nonce);

            BlockHeader head = ctx.Chain.BlockTree.Head!.Header;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ctx.Chain.StateReader.GetCode(head, ctx.Probe), Is.EqualTo(runtime), "precondition: the probe is deployed");
                Assert.That(ctx.Chain.StateReader.GetBalance(head, Unfunded), Is.EqualTo(UInt256.Zero), "precondition: the sender is unfunded");
            }

            ctx._feesOn = feesOn;
            return ctx;
        }

        public UInt256 HeadBalance(Address address) => Chain.StateReader.GetBalance(Chain.BlockTree.Head!.Header, address);

        /// <summary>A priced transfer of 1 wei to <see cref="TestItem.AddressC"/>.</summary>
        public Transaction Transfer(PrivateKey sender) =>
            Pay(Build.A.Transaction.To(TestItem.AddressC).WithValue(1)
                .WithNonce(Chain.StateReader.GetNonce(Chain.BlockTree.Head!.Header, sender.Address)), Chain).SignedAndResolved(sender).TestObject;

        private static TransactionBuilder<Transaction> Pay(TransactionBuilder<Transaction> builder, TestRpcBlockchain chain) => builder
            .WithType(TxType.EIP1559).WithMaxFeePerGas(20.GWei).WithMaxPriorityFeePerGas(5.GWei).WithChainId(chain.SpecProvider.ChainId);

        public void Dispose() => Chain?.Dispose();
    }
}
