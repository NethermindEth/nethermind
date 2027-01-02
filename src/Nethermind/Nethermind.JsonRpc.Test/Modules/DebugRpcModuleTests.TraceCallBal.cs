// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing.GethStyle;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.DebugModule;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules;

public partial class DebugRpcModuleTests
{
    /// <summary>
    /// Regression test for #12723: under EIP-7928 the block-access-list pool's per-worker adapters must honour the
    /// debug tracer's runtime Execute↔Trace swap. A <c>debug_traceCall</c> from a sender that has deployed code is
    /// rejected by Execute (EIP-3607, "sender has deployed code") but allowed by Trace, which skips sender
    /// validation; a BAL worker stuck on Execute fails the trace on the sender-code check.
    /// </summary>
    [Test]
    public async Task Debug_traceCall_from_contract_sender_traces_on_bal_path()
    {
        // Amsterdam activates both EIP-7928 (the BAL pool) and EIP-3607 (reject contract senders).
        Assert.That(Amsterdam.Instance.IsEip7928Enabled && Amsterdam.Instance.IsEip3607Enabled, Is.True);
        TestSpecProvider specProvider = new(Amsterdam.Instance) { AllowTestChainOverride = false };
        using Context ctx = await Context.Create(specProvider);

        LegacyTransactionForRpc call = new()
        {
            From = TestItem.AddressA,
            To = TestItem.AddressB,
            Value = 0,
            Gas = 100_000,
            GasPrice = UInt256.Zero,
        };
        // A non-default tracer forces the buffered (eager) path so the trace actually runs the transaction; the
        // default struct-log tracer streams lazily and would never execute it. The sender is given deployed code:
        // Execute rejects it (EIP-3607), Trace skips that check.
        GethTraceOptions options = new()
        {
            Tracer = "callTracer",
            StateOverrides = new Dictionary<Address, AccountOverride>
            {
                { TestItem.AddressA, new AccountOverride { Code = Bytes.FromHexString("0x00") } }
            }
        };

        ResultWrapper<GethLikeTxTrace> result = ctx.DebugRpcModule.debug_traceCall(call, BlockParameter.Latest, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), () => result.Result.Error ?? string.Empty);
            Assert.That(result.Data, Is.Not.Null);
        }
        Assert.That(result.Data!.Failed, Is.False, "the contract-sender call must trace under skipped validation");
    }

    /// <summary>A moved precompile and code at a precompile address behave on the block access list path as in <c>eth_call</c>.</summary>
    [TestCase("move", BalPrecompileOverrideCases.Destination, BalPrecompileOverrideCases.Input, TestName = "Debug_traceCall_applies_precompile_overrides_on_bal_path(moved precompile runs at its destination)")]
    [TestCase("move", BalPrecompileOverrideCases.Origin, "0x", TestName = "Debug_traceCall_applies_precompile_overrides_on_bal_path(moved precompile leaves its origin)")]
    [TestCase("code", BalPrecompileOverrideCases.Origin, BalPrecompileOverrideCases.Word42, TestName = "Debug_traceCall_applies_precompile_overrides_on_bal_path(code at a precompile address runs)")]
    public async Task Debug_traceCall_applies_precompile_overrides_on_bal_path(string overrides, string to, string expected)
    {
        using Context ctx = await Context.Create(BalPrecompileOverrideCases.CreateSpecProvider());
        Dictionary<string, object>? stateOverrides = BalPrecompileOverrideCases.Overrides(overrides);

        string? traced = await TraceCallReturnValue(ctx.DebugRpcModule, to, overrides);
        string ethCall = await RpcTest.TestSerializedRequest(ctx.Blockchain.EthRpcModule, "eth_call",
            BalPrecompileOverrideCases.Call(to), "latest", stateOverrides);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(traced, Is.EqualTo(expected), "debug_traceCall");
            Assert.That((string?)JToken.Parse(ethCall)["result"], Is.EqualTo(expected), ethCall);
        }
    }

    [Test]
    [Ignore("EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE")]
    public async Task Debug_traceCall_keeps_old_code_at_overridden_precompile_address_until_the_call_ends_on_bal_path()
    {
        TestSpecProvider specProvider = BalPrecompileOverrideCases.CreateSetCodeFromSpecProvider();
        using Context ctx = await Context.Create(specProvider);
        BalPrecompileOverrideCases.AssertSetCodeFromOnBalPath(specProvider, ctx.Blockchain.BlockTree.Head!.Header);

        string response = await RpcTest.TestSerializedRequest(ctx.DebugRpcModule, "debug_traceCall",
            BalPrecompileOverrideCases.DriverCall(), "latest", new { stateOverrides = BalPrecompileOverrideCases.SetCodeFromOverrides() });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
            Assert.That((string?)json["result"]?["returnValue"], Is.EqualTo(BalPrecompileOverrideCases.SetCodeFromResult), "debug_traceCall");
        }
    }

    /// <summary>The block access list worker outlives a request, so it must read each request's overrides afresh.</summary>
    [Test]
    public async Task Debug_traceCall_reads_precompile_overrides_per_request_on_bal_path()
    {
        using Context ctx = await Context.Create(BalPrecompileOverrideCases.CreateSpecProvider());
        IDebugRpcModule module = ctx.DebugRpcModule;
        string[] sequence = ["none", "move", "none"];
        List<string?> returned = [];
        foreach (string overrides in sequence)
        {
            returned.Add(await TraceCallReturnValue(module, BalPrecompileOverrideCases.Destination, overrides));
        }

        Assert.That(returned, Is.EqualTo(new[] { "0x", BalPrecompileOverrideCases.Input, "0x" }));
    }

    /// <summary>A block replay takes state overrides too: the block's own call to the destination runs the moved precompile.</summary>
    /// <remarks>The destination is an existing account: a transfer of the builder's default 1 wei to the empty
    /// <see cref="BalPrecompileOverrideCases.Destination"/> would incur the Amsterdam new-account charge, which exceeds the
    /// transaction's 100,000 gas limit.</remarks>
    [Test]
    public async Task Debug_traceBlockByNumber_applies_precompile_move_on_bal_path()
    {
        using Context ctx = await Context.Create(BalPrecompileOverrideCases.CreateSpecProvider());
        ulong nonce = ctx.Blockchain.WorldStateManager.GlobalStateReader.GetNonce(ctx.Blockchain.BlockTree.Head!.Header, TestItem.AddressB);
        Block block = await ctx.Blockchain.AddBlock(Build.A.Transaction.WithNonce(nonce)
            .WithTo(TestItem.AddressC).WithData(Bytes.FromHexString(BalPrecompileOverrideCases.Input))
            .WithGasPrice(1_000_000_000).WithGasLimit(100_000).SignedAndResolved(TestItem.PrivateKeyB).TestObject);
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        IDebugRpcModule module = ctx.DebugRpcModule;
        Dictionary<string, object> move = new() { [BalPrecompileOverrideCases.Origin] = new { movePrecompileToAddress = TestItem.AddressC.ToString() } };
        Dictionary<string, object>?[] sequence = [null, move, null];
        List<string?> returned = [];
        foreach (Dictionary<string, object>? stateOverrides in sequence)
        {
            string response = stateOverrides is null
                ? await RpcTest.TestSerializedRequest(module, "debug_traceBlockByNumber", block.Number)
                : await RpcTest.TestSerializedRequest(module, "debug_traceBlockByNumber", block.Number, new { stateOverrides });
            JToken json = JToken.Parse(response);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(json["error"], Is.Null, response);
                Assert.That((bool?)json["result"]?[0]?["result"]?["failed"], Is.False, response);
            }

            returned.Add((string?)json["result"]?[0]?["result"]?["returnValue"]);
        }

        Assert.That(returned, Is.EqualTo(new[] { "0x", BalPrecompileOverrideCases.Input, "0x" }));
    }

    private static async Task<string?> TraceCallReturnValue(IDebugRpcModule module, string to, string overrides)
    {
        Dictionary<string, object>? stateOverrides = BalPrecompileOverrideCases.Overrides(overrides);
        object call = BalPrecompileOverrideCases.Call(to);
        string response = stateOverrides is null
            ? await RpcTest.TestSerializedRequest(module, "debug_traceCall", call, "latest")
            : await RpcTest.TestSerializedRequest(module, "debug_traceCall", call, "latest", new { stateOverrides });
        JToken json = JToken.Parse(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(json["error"], Is.Null, response);
            // An empty output is an expected value, and a failed execution can return one too.
            Assert.That((bool?)json["result"]?["failed"], Is.False, response);
        }

        return (string?)json["result"]?["returnValue"];
    }
}
