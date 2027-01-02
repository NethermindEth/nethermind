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
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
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
                    new LegacyTransactionForRpc { From = TestItem.AddressA, To = CallManyTarget },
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
    public async Task Eth_callMany_reports_calls_past_the_shared_gas_cap([Values(90_000UL, 100_000UL)] ulong burnt)
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = 100_000;
        byte[] burnAll = Prepare.EvmCode.Op(Instruction.INVALID).Done;
        CallManyBundle first = new() { Transactions = [new LegacyTransactionForRpc { To = CallManyTarget, Gas = burnt }] };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([first, Bundle(1)], stateOverride: CodeOverride(burnAll));

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0][0].Error, Is.Not.Empty.And.Not.Contains("gas cap"));
            Assert.That(result.Data[1][0].Error, Does.Contain("JsonRpc.GasCap"));
        }
    }

    [Test]
    public async Task Eth_callMany_reports_a_call_without_gas_whose_intrinsic_gas_is_above_the_gas_cap()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Shanghai.Instance));
        ctx.Test.RpcConfig.GasCap = 50_000;
        LegacyTransactionForRpc large = new() { To = TestItem.AddressD, Input = new byte[8 * 1024] };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([new CallManyBundle { Transactions = [large, TargetCall()] }]);

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0][0].Error, Does.Contain("JsonRpc.GasCap"));
            Assert.That(result.Data[0][1].Value, Is.Empty);
        }
    }

    [Test]
    public async Task Eth_callMany_lowers_the_gas_of_a_call_to_what_is_left_of_the_gas_cap()
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = 100_000;
        byte[] code = Prepare.EvmCode.Op(Instruction.GAS).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        LegacyTransactionForRpc transfer = new() { To = TestItem.AddressD, Gas = GasCostOf.Transaction };
        LegacyTransactionForRpc call = new() { To = CallManyTarget, Gas = 100_000 };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([new CallManyBundle { Transactions = [transfer, call] }], stateOverride: CodeOverride(code));

        Assert.That(Values(result)[1], Is.EqualTo((UInt256)(100_000 - 2 * GasCostOf.Transaction - GasCostOf.Base)));
    }

    [Test]
    public async Task Eth_callMany_gives_a_call_without_gas_the_block_gas_limit([Values(null, 1_000_000UL)] ulong? gasLimitOverride)
    {
        using Context ctx = await Context.Create();
        ulong gasLimit = gasLimitOverride ?? ctx.Test.BlockTree.Head!.GasLimit;
        ctx.Test.RpcConfig.GasCap = gasLimit * 2;
        byte[] code = Prepare.EvmCode.Op(Instruction.GAS).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        CallManyBundle bundle = new() { Transactions = [TargetCall()], BlockOverride = new BlockOverride { GasLimit = gasLimitOverride } };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([bundle], stateOverride: CodeOverride(code));

        Assert.That(Values(result).Single(), Is.EqualTo((UInt256)(gasLimit - GasCostOf.Transaction - GasCostOf.Base)));
    }

    [Test]
    public async Task Eth_callMany_calls_a_contract_an_earlier_call_created()
    {
        using Context ctx = await Context.Create();
        ctx.Test.StateReader.TryGetAccount(ctx.Test.BlockTree.Head!.Header, TestItem.AddressA, out AccountStruct sender);
        Address counter = ContractAddress.From(TestItem.AddressA, sender.Nonce);
        LegacyTransactionForRpc call = new() { To = counter };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [new CallManyBundle { Transactions = [new LegacyTransactionForRpc { From = TestItem.AddressA, Input = Prepare.EvmCode.ForInitOf(CounterCode).Done }, call, call] }]);

        Assert.That(Values(result)[1..], Is.EqualTo(new UInt256[] { 1, 2 }));
    }

    [Test]
    public async Task Eth_callMany_releases_revert_data()
    {
        using Context ctx = await Context.Create();
        byte[] code = Prepare.EvmCode.PushData(32).PushData(0).Op(Instruction.REVERT).Done;
        Transaction tx = Build.A.Transaction.WithTo(CallManyTarget).WithGasLimit(100_000).WithSenderAddress(TestItem.AddressA).TestObject;

        Result<CallOutput[][]> result = ctx.Test.Bridge.CallMany(ctx.Test.BlockTree.Head!.Header, [new CallBundle([new BundledCall(tx, NoBaseFee: true, FrameRequest: null)], null)],
            replayedBlock: null, transactionIndex: 0, CodeOverride(code), gasBudget: 100_000, frameGasErrorMargin: 0, default);

        Assert.That(result.Success(out CallOutput[][]? outputs, out string? error), Is.True, error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(outputs![0][0].Error, Is.EqualTo("execution reverted"));
            Assert.That(outputs[0][0].OutputData, Is.Null);
        }
    }

    [Test]
    public async Task Eth_callMany_counts_the_intrinsic_gas_of_a_frame_transaction([Values] bool fits)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        FrameTransactionForRpc request = UnsignedFrameRequest();
        foreach (FrameForRpc frame in request.Frames!) frame.StateGas = 0;
        Transaction tx = request.ToCallTransaction(Eip8141Prototype.Instance).Data!;
        Assert.That(FrameTxValidation.TryCalculateGasBudget(tx, Eip8141Prototype.Instance, out _, out _, out ulong maxGas), Is.True);
        ctx.Test.RpcConfig.GasCap = fits ? maxGas : maxGas - 1;

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([new CallManyBundle { Transactions = [request] }]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data?[0][0].Error, fits ? Is.Null : Does.Contain("JsonRpc.GasCap"));
        }
    }

    [Test]
    public async Task Eth_callMany_keeps_the_results_around_a_frame_transaction_whose_limits_are_above_the_gas_cap()
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        FrameTransactionForRpc request = UnsignedFrameRequest();
        foreach (FrameForRpc frame in request.Frames!) frame.StateGas = 0;
        ctx.Test.RpcConfig.GasCap = FrameTxValidation.TotalGasLimit(request.ToCallTransaction(Eip8141Prototype.Instance).Data!.Frames!) - 1;

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany([new CallManyBundle { Transactions = [TargetCall(), request, TargetCall()] }]);

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0][0].Value, Is.Empty);
            Assert.That(result.Data[0][1].Error, Does.Contain("JsonRpc.GasCap"));
            Assert.That(result.Data[0][2].Value, Is.Empty);
        }
    }

    [Test]
    public async Task Eth_callMany_estimates_omitted_frame_gas_on_the_state_of_earlier_calls([Values] bool funded)
    {
        using Context ctx = await Context.Create(new TestSpecProvider(Eip8141Prototype.Instance));
        ctx.Test.StateReader.TryGetAccount(ctx.Test.BlockTree.Head!.Header, TestItem.AddressC, out AccountStruct sender);
        FrameTransactionForRpc transfer = FrameGasRequest();
        // Only affordable after the first call.
        transfer.Frames![2].Value = sender.Balance + 1;
        byte[] code = Prepare.EvmCode.PushData(transfer.Frames[2].Target!).Op(Instruction.BALANCE).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;
        LegacyTransactionForRpc funding = new() { From = TestItem.AddressA, To = TestItem.AddressC, Value = funded ? UInt256.One : UInt256.Zero };

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [new CallManyBundle { Transactions = [funding, transfer, TargetCall()] }], stateOverride: CodeOverride(code));

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data[0][1].Error, funded ? Is.Null : Is.Not.Empty);
            Assert.That(new UInt256(result.Data[0][2].Value, isBigEndian: true), Is.EqualTo(funded ? sender.Balance + 1 : UInt256.Zero));
        }
    }

    [Test]
    public async Task Eth_callMany_replays_blob_transactions_without_the_blob_fee_of_an_earlier_request()
    {
        using Context ctx = await Context.CreateWithCancunEnabled();
        ctx.Test.StateReader.TryGetAccount(ctx.Test.BlockTree.Head!.Header, TestItem.AddressB, out AccountStruct sender);
        Transaction blobTx = Build.A.Transaction.WithShardBlobTxTypeAndFields(1).WithNonce(sender.Nonce).WithTo(TestItem.AddressC).WithGasLimit(21_000)
            .WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(1).WithMaxFeePerBlobGas(1.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block head = ctx.Test.BlockTree.Head;
        Block block = Build.A.Block.WithParent(head).WithBaseFeePerGas(head.BaseFeePerGas).WithExcessBlobGas(0).WithBlobGasUsed(Eip4844Constants.GasPerBlob)
            .WithParentBeaconBlockRoot(Keccak.Zero).WithWithdrawals([]).WithTransactions(blobTx, Build.A.Transaction.SignedAndResolved().TestObject).TestObject;
        byte[] initCode = Prepare.EvmCode.Op(Instruction.ADDRESS).PushData(0).Op(Instruction.MSTORE).RETURN(0, 32).Done;

        CallBefore(0, new BlockOverride { BlobBaseFee = 1.Ether });
        CallOutput output = CallBefore(1, null);

        Assert.That(new Address(output.OutputData.AsSpan(12)), Is.EqualTo(ContractAddress.From(TestItem.AddressB, sender.Nonce + 1)));

        CallOutput CallBefore(int transactionIndex, BlockOverride? blockOverride)
        {
            Transaction tx = Build.A.Transaction.WithTo(null).WithData(initCode).WithGasLimit(100_000).WithSenderAddress(TestItem.AddressB).TestObject;
            Result<CallOutput[][]> result = ctx.Test.Bridge.CallMany(block.Header, [new CallBundle([new BundledCall(tx, NoBaseFee: true, FrameRequest: null)], blockOverride)],
                block, transactionIndex, stateOverride: null, gasBudget: 100_000, frameGasErrorMargin: 0, default);
            Assert.That(result.Success(out CallOutput[][]? outputs, out string? error), Is.True, error);
            return outputs![0][0];
        }
    }

    [Test]
    public async Task Eth_callMany_validates_state_overrides_by_the_requested_block([Values] bool emptyFirstBundle)
    {
        const ulong cancunTime = 10_000_000_000;
        using Context ctx = await Context.Create(new CustomSpecProvider(((ForkActivation)0, Shanghai.Instance), (ForkActivation.TimestampOnly(cancunTime), Cancun.Instance)));
        CallManyBundle bundle = new() { Transactions = emptyFirstBundle ? [] : [TargetCall()], BlockOverride = new BlockOverride { Time = cancunTime } };
        Address pointEvaluation = Address.FromNumber(0x0a);

        ResultWrapper<CallManyResult[][]> result = ctx.Test.EthRpcModule.eth_callMany(
            [bundle], stateOverride: new() { [pointEvaluation] = new AccountOverride { MovePrecompileToAddress = CallManyTarget } });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(result.Result.Error, Does.Contain("is not a precompile"));
        }
    }

    [Test]
    public async Task Eth_callMany_rejects_a_gas_limit_no_header_holds_without_a_gas_cap([Values(null, 0UL)] ulong? gasCap)
    {
        using Context ctx = await Context.Create();
        ctx.Test.RpcConfig.GasCap = gasCap;
        CallManyBundle bundle = new() { Transactions = [TargetCall()], BlockOverride = new BlockOverride { GasLimit = long.MaxValue + 1UL } };

        Assert.That(ctx.Test.EthRpcModule.eth_callMany([bundle]).ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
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
