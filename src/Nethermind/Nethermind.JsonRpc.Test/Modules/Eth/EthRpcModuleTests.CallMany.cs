// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

public partial class EthRpcModuleTests
{
    private static readonly Address CallManyTarget = TestItem.AddressF;

    /// <summary>Adds one to slot 0 and returns it.</summary>
    private static readonly byte[] CounterCode = Prepare.EvmCode
        .PushData(0).Op(Instruction.SLOAD).PushData(1).Op(Instruction.ADD)
        .Op(Instruction.DUP1).PushData(0).Op(Instruction.SSTORE)
        .PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;

    [Test]
    public async Task Eth_callMany_keeps_state_across_calls_and_bundles([Values(-1, "0x2")] object transactionIndex)
    {
        using Context ctx = await Context.Create();
        object call = new { to = CallManyTarget };

        string serialized = await ctx.Test.TestEthRpc("eth_callMany",
            new object[] { new { transactions = new[] { call, call } }, new { transactions = Array.Empty<object>() }, new { transactions = new[] { call } } },
            new { blockNumber = "latest", transactionIndex },
            CodeOverride(CounterCode));

        JToken expected = JToken.Parse($$"""[[{"value":"{{Word(1)}}"},{"value":"{{Word(2)}}"}],[],[{"value":"{{Word(3)}}"}]]""");
        Assert.That(JToken.Parse(serialized)["result"], Is.EqualTo(expected).Using(JToken.EqualityComparer), serialized);

        static string Word(int value) => ((UInt256)value).ToBigEndian().ToHexString(true);
    }

    [Test]
    public async Task Eth_callMany_applies_block_overrides_to_their_bundle_only()
    {
        using Context ctx = await Context.Create();
        ulong number = ctx.Test.BlockTree.Head!.Number;
        byte[] code = Prepare.EvmCode.Op(Instruction.NUMBER).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [Bundle(1), new CallManyBundle { Transactions = [TargetCall()], BlockOverride = new BlockOverride { Number = number + 10 } }, Bundle(1)],
            stateOverride: CodeOverride(code));

        Assert.That(Values(result), Is.EqualTo(new UInt256[] { number, number + 10, number }));
    }

    [Test]
    public async Task Eth_callMany_runs_at_the_transaction_index([Values(0, 1, 2, -1)] long transactionIndex, [Values] bool blockAccessLists)
    {
        using Context ctx = blockAccessLists ? await Context.CreateWithAmsterdamEnabled() : await Context.Create();
        BlockHeader head = ctx.Test.BlockTree.Head!.Header;
        BlockHeader parent = ctx.Test.BlockTree.FindParentHeader(head, Nethermind.Blockchain.BlockTreeLookupOptions.None)!;
        ctx.Test.StateReader.TryGetAccount(parent, TestItem.AddressA, out AccountStruct sender);
        // A contract created by the sender of both transactions of the block returns its own address, which names the nonce.
        byte[] initCode = Prepare.EvmCode.Op(Instruction.ADDRESS).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        CallManyBundle create = new() { Transactions = [new LegacyTransactionForRpc { From = TestItem.AddressA, Input = initCode }] };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [create, create], new CallManyStateContext { BlockNumber = new BlockParameter(head.Number), TransactionIndex = transactionIndex });

        ulong nonce = sender.Nonce + (transactionIndex < 0 ? 2UL : (ulong)transactionIndex);
        Assert.That(Values(result), Is.EqualTo(new[] { AddressWord(nonce), AddressWord(nonce + 1) }));

        static UInt256 AddressWord(ulong nonce) => new(ContractAddress.From(TestItem.AddressA, nonce).Bytes, isBigEndian: true);
    }

    [Test]
    public async Task Eth_callMany_applies_state_override_after_the_replayed_transactions()
    {
        using Context ctx = await Context.Create();
        byte[] code = Prepare.EvmCode.Op(Instruction.SELFBALANCE).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        Address recipient = ctx.Test.BlockTree.Head!.Transactions[0].To!;
        Dictionary<Address, AccountOverride> stateOverride = new() { [recipient] = new AccountOverride { Code = code, Balance = 5 } };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [new CallManyBundle { Transactions = [new LegacyTransactionForRpc { To = recipient }] }], new CallManyStateContext { TransactionIndex = 1 }, stateOverride);

        Assert.That(Values(result), Is.EqualTo(new UInt256[] { 5 }));
    }

    [Test]
    public async Task Eth_callMany_reports_failed_calls_and_goes_on([Values] bool reverts)
    {
        using Context ctx = await Context.Create();
        byte[] failingCode = reverts
            ? Prepare.EvmCode.PushData(0).PushData(0).Op(Instruction.REVERT).Done
            : Prepare.EvmCode.Op(Instruction.INVALID).Done;
        byte[] initCode = Prepare.EvmCode.Op(Instruction.ADDRESS).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        ctx.Test.StateReader.TryGetAccount(ctx.Test.BlockTree.Head!.Header, TestItem.AddressA, out AccountStruct sender);

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [new CallManyBundle
            {
                Transactions =
                [
                    new LegacyTransactionForRpc { From = TestItem.AddressA, To = CallManyTarget, Gas = 100_000 },
                    new LegacyTransactionForRpc { From = TestItem.AddressA, Input = initCode }
                ]
            }],
            stateOverride: CodeOverride(failingCode));

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0][0].Value, Is.Null);
            Assert.That(result.Data[0][0].Error, reverts ? Is.EqualTo("execution reverted") : Is.Not.Empty);
            // The failed call still used the sender's nonce.
            Assert.That(new Address(result.Data[0][1].Value!.AsSpan(12)), Is.EqualTo(ContractAddress.From(TestItem.AddressA, sender.Nonce + 1)));
        }
    }

    [Test]
    public async Task Eth_callMany_shares_the_gas_cap_between_calls()
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = 100_000;
        byte[] burnAll = Prepare.EvmCode.Op(Instruction.INVALID).Done;

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([Bundle(1), Bundle(1)], stateOverride: CodeOverride(burnAll));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.ExecutionError));
            Assert.That(result.Result.Error, Does.StartWith("bundle 1, transaction 0:"));
        }
    }

    private static IEnumerable<TestCaseData> InvalidCallManyRequests()
    {
        yield return new TestCaseData(Array.Empty<CallManyBundle>(), null, ErrorCodes.InvalidParams).SetName("No bundles");
        yield return new TestCaseData(new[] { new CallManyBundle() }, null, ErrorCodes.InvalidParams).SetName("Null transactions");
        yield return new TestCaseData(new[] { Bundle(3) }, null, ErrorCodes.ClientLimitExceededError).SetName("Too many calls in a bundle");
        yield return new TestCaseData(new[] { Bundle(2), Bundle(2) }, null, ErrorCodes.ClientLimitExceededError).SetName("Too many calls");
        yield return new TestCaseData(new[] { Bundle(1) }, new CallManyStateContext { TransactionIndex = 3 }, ErrorCodes.InvalidParams).SetName("Transaction index past the block");
        yield return new TestCaseData(new[] { Bundle(1) }, new CallManyStateContext { TransactionIndex = -2 }, ErrorCodes.InvalidParams).SetName("Negative transaction index");
        yield return new TestCaseData(new[] { Bundle(1) }, new CallManyStateContext { BlockNumber = new BlockParameter(1000UL) }, ErrorCodes.ResourceNotFound).SetName("Unknown block");
    }

    [TestCaseSource(nameof(InvalidCallManyRequests))]
    public async Task Eth_callMany_rejects(CallManyBundle[] bundles, CallManyStateContext? stateContext, int errorCode)
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.MaxSimulateCallsPerBlockCap = 2;
        ctx.Test.RpcConfig.MaxSimulateCallsCap = 3;

        Assert.That(ctx.Test.EthRpcModule.eth_callMany(bundles, stateContext).ErrorCode, Is.EqualTo(errorCode));
    }

    private static LegacyTransactionForRpc TargetCall() => new() { To = CallManyTarget };

    private static CallManyBundle Bundle(int calls) => new() { Transactions = [.. Enumerable.Range(0, calls).Select(static _ => TargetCall())] };

    private static Dictionary<Address, AccountOverride> CodeOverride(byte[] code) => new() { [CallManyTarget] = new AccountOverride { Code = code } };

    private static UInt256[] Values(ResultWrapper<CallManyResult[][]> result)
    {
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        return [.. result.Data.SelectMany(static bundle => bundle).Select(static call => new UInt256(call.Value, isBigEndian: true))];
    }
}
