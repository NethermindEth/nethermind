// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Eez.CrossChain;
using Nethermind.Eez.Follower;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs.Forks;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX.CrossChain;

public class CrossChainIngressTests
{
    private const ulong L1ChainId = 1;
    private const ulong L2ChainId = 42;
    private static readonly Address Manager = Address.FromNumber(0xee);
    private static readonly Address Target = Address.FromNumber(0x7a);
    private static readonly HeldPoolLimits Unbounded = new(int.MaxValue, int.MaxValue, long.MaxValue);

    [Test]
    public async Task Hold_MatchingSourceChainId_IsHeld()
    {
        Fixture fixture = new();
        Transaction transaction = Inbound().TestObject;

        CrossChainSubmission submission = await fixture.Hold(transaction, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission, Is.EqualTo(new CrossChainSubmission(transaction.Hash!, null)), "rX:crates/eez-node/src/ingress.rs matching_source_chain_id_is_accepted");
            Assert.That(fixture.Pool.Locate(transaction.Hash!), Is.EqualTo(HeldLocation.Queued));
        }
    }

    [Test]
    public async Task Hold_Outbound_ChecksTheL2()
    {
        Fixture fixture = new();
        Transaction transaction = Outbound().TestObject;

        CrossChainSubmission submission = await fixture.Hold(transaction, CrossChainDirection.Outbound);
        CrossChainSubmission onL1 = await fixture.Hold(Outbound().WithNonce(1).TestObject, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Held, Is.True);
            Assert.That(onL1.Error, Is.EqualTo($"wrong source-chain id {L2ChainId} for a Inbound submission: expected {L1ChainId}"));
        }
    }

    [Test]
    public async Task Hold_WrongSourceChainId_IsRefusedWithoutPoolMutation()
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Signed(Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(5)
            .WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(1).WithGasLimit(21_000).WithTo(Target), 5), CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Error, Is.EqualTo($"wrong source-chain id 5 for a Inbound submission: expected {L1ChainId}"),
                "rX:crates/eez-node/src/ingress.rs wrong_source_chain_id_is_rejected_without_pool_mutation");
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    [Test]
    public async Task Hold_UnprotectedLegacy_IsRefused()
    {
        Fixture fixture = new();
        Transaction transaction = Build.A.Transaction.WithType(TxType.Legacy).WithGasPrice(10).WithGasLimit(21_000).WithTo(Target)
            .SignedAndResolved(new EthereumEcdsa(L1ChainId), TestItem.PrivateKeyA, isEip155Enabled: false).TestObject;

        CrossChainSubmission submission = await fixture.Hold(transaction, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Does.StartWith("missing source-chain id"), "rX:crates/eez-node/src/ingress.rs missing_source_chain_id_is_rejected");
    }

    [TestCase(TxType.Blob)]
    [TestCase(TxType.SetCode)]
    public void CheckEnvelope_TypeOutsideTheAllowlist_IsRefused(TxType type)
    {
        Transaction transaction = Build.A.Transaction.WithType(type).WithChainId(L1ChainId).WithGasLimit(21_000).WithTo(Target).TestObject;

        Assert.That(CrossChainIngress.CheckEnvelope(transaction, Source(CrossChainDirection.Inbound, L1ChainId, new FakeSourceState())),
            Does.StartWith($"unsupported transaction type {type}"), "rX:crates/eez-node/src/ingress.rs blob_envelope_is_rejected");
    }

    [Test]
    public async Task Hold_PriorityFeeAboveFeeCap_IsRefused()
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Inbound(maxFee: 10, priorityFee: 11).TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo("max_priority_fee_per_gas 11 exceeds max_fee_per_gas 10"),
            "rX:crates/eez-node/src/ingress.rs priority_fee_above_fee_cap_is_rejected_at_submission");
    }

    [TestCase(20_999UL, "gas limit 20999 is below the transaction's intrinsic gas 21000")]
    [TestCase(CrossChainIngress.TransactionGasCap + 1, "gas limit 16777217 exceeds the per-transaction cap 16777216 (EIP-7825)")]
    public async Task Hold_GasLimitOutOfBounds_IsRefused(ulong gasLimit, string error)
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Inbound(gasLimit: gasLimit).TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo(error), "rX:crates/eez-node/src/ingress.rs gas_limit_below_intrinsic_gas / above_the_per_transaction_cap");
    }

    [Test]
    public async Task Hold_GasLimitAboveTheSourceBlockGasLimit_IsRefused()
    {
        Fixture fixture = new();
        fixture.L1.GasLimit = 1_000_000;

        CrossChainSubmission submission = await fixture.Hold(Inbound(gasLimit: 1_000_001).TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo("gas limit 1000001 exceeds the source chain's block gas limit 1000000"),
            "rX:crates/eez-node/src/ingress.rs gas_limit_above_source_block_gas_limit_is_rejected_at_submission");
    }

    [Test]
    public async Task Hold_FeeCapBelowTheBaseFeeFloor_IsRefused()
    {
        Fixture fixture = new();
        fixture.L1.BaseFeePerGas = 100;

        CrossChainSubmission low = await fixture.Hold(Inbound(maxFee: 87).TestObject, CrossChainDirection.Inbound);
        CrossChainSubmission atFloor = await fixture.Hold(Inbound(maxFee: 88).TestObject, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(low.Error, Is.EqualTo("max_fee_per_gas 87 is below 88, the source chain's base fee less one block's largest fall; raise the fee cap"));
            Assert.That(atFloor.Held, Is.True, "a cap the base fee can fall to in one block may run in the slot");
            Assert.That(fixture.Pool.Count, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task Hold_BoundaryGasLimitsAndEqualTip_AreHeld()
    {
        Fixture fixture = new();
        fixture.L1.GasLimit = CrossChainIngress.TransactionGasCap;

        CrossChainSubmission intrinsic = await fixture.Hold(Inbound(gasLimit: 21_000, maxFee: 10, priorityFee: 10).TestObject, CrossChainDirection.Inbound);
        CrossChainSubmission cap = await fixture.Hold(Inbound(nonce: 1, gasLimit: CrossChainIngress.TransactionGasCap).TestObject, CrossChainDirection.Inbound);

        Assert.That((intrinsic.Error, cap.Error), Is.EqualTo(((string?)null, (string?)null)),
            "rX:crates/eez-node/src/ingress.rs boundary_gas_limits_and_equal_tip_are_accepted");
    }

    [Test]
    public async Task Hold_Legacy_GasPriceIsBothCapAndTipForReplacement()
    {
        Fixture fixture = new();
        CrossChainSubmission first = await fixture.Hold(Legacy(100), CrossChainDirection.Inbound);

        CrossChainSubmission underpriced = await fixture.Hold(Legacy(109), CrossChainDirection.Inbound);
        CrossChainSubmission replaced = await fixture.Hold(Legacy(110), CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Held, Is.True);
            Assert.That(underpriced.Error, Is.EqualTo($"replacement underpriced for {TestItem.AddressA} nonce 0: max_fee_per_gas 109 (need 110), priority fee 109 (need 110)"),
                "rX:crates/eez-node/src/ingress.rs legacy_gas_price_is_both_cap_and_tip_for_replacement");
            Assert.That(replaced.Held, Is.True);
            Assert.That(fixture.Pool.Candidates(), Has.Length.EqualTo(1));
        }

        static Transaction Legacy(ulong gasPrice) => Build.A.Transaction.WithType(TxType.Legacy).WithChainId(L1ChainId).WithGasPrice(gasPrice)
            .WithGasLimit(21_000).WithTo(Target).SignedAndResolved(new EthereumEcdsa(L1ChainId), TestItem.PrivateKeyA).TestObject;
    }

    [Test]
    public async Task Hold_UpfrontCostOverflow_IsRefused()
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Signed(Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(L1ChainId).WithValue(UInt256.MaxValue)
            .WithMaxFeePerGas(10).WithMaxPriorityFeePerGas(1).WithGasLimit(21_000).WithTo(Target), L1ChainId), CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo("upfront cost overflow: value + gas_limit * max_fee_per_gas"),
            "rX:crates/eez-node/src/ingress.rs upfront_cost_overflow_is_rejected");
    }

    [Test]
    public async Task Hold_CodelessTarget_IsRefusedWithTheRemedy()
    {
        Fixture fixture = new();
        fixture.L1.Code = false;

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Error, Does.StartWith($"target {Target} has no code on the source chain").And.Contain("create the proxy first"),
                "rX:crates/eez-node/src/ingress.rs codeless_target_is_rejected_with_the_remedy_and_pool_untouched");
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    [Test]
    public async Task Hold_InsufficientBalance_IsRefused()
    {
        Fixture fixture = new();
        fixture.L1.Funds = 21_000 * 10;

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo($"insufficient balance for {TestItem.AddressA}: have 210000, need 210001 (value + gas_limit * max_fee)"));
    }

    [Test]
    public async Task Hold_NonceAheadOfTheChain_NamesTheExpectedNonce()
    {
        Fixture fixture = new();
        fixture.L1.Nonce = 3;

        CrossChainSubmission submission = await fixture.Hold(Inbound(nonce: 5).TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Is.EqualTo($"invalid nonce 5 for {TestItem.AddressA}: expected next unreserved nonce 3 (source-chain nonce 3)"));
    }

    [Test]
    public async Task Hold_Creation_IsRefusedDefensively()
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Inbound(gasLimit: 100_000, creation: true).TestObject, CrossChainDirection.Inbound);

        Assert.That(submission.Error, Does.StartWith("creations are not cross-chain"), "rX:crates/eez-node/src/ingress.rs gate_refuses_a_creation_defensively");
    }

    [Test]
    public async Task Hold_SourceReadFails_IsRefusedWithoutPoolMutation()
    {
        Fixture fixture = new();
        fixture.L1.Failure = "source-chain balance lookup failed: connection refused";

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Error, Is.EqualTo("source-chain balance lookup failed: connection refused"));
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    [Test]
    public async Task Hold_BeforeReady_IsRefusedWithoutPoolMutation()
    {
        Fixture fixture = new(ready: false);

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Error, Is.EqualTo(CrossChainIngress.StartingUp),
                "rX:crates/eez-node/src/ingress.rs front_refuses_submissions_until_ready_without_touching_the_pool");
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    [Test]
    public async Task Classify_AsksTheSourceClassifierWithTheSender()
    {
        Fixture fixture = new();
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), TestItem.AddressA, Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));

        bool? crossChain = await fixture.Ingress.Classify(Inbound().TestObject, CrossChainDirection.Inbound, CancellationToken.None);
        bool? creation = await fixture.Ingress.Classify(Inbound(creation: true).TestObject, CrossChainDirection.Inbound, CancellationToken.None);

        Assert.That((crossChain, creation), Is.EqualTo(((bool?)true, (bool?)false)), "rX:crates/eez-node/src/ingress.rs creation_is_forwarded_upstream_and_never_held");
    }

    [Test]
    public async Task Classify_EnvelopeNoBlockIncludes_RunsNothing()
    {
        Fixture fixture = new();

        bool? overCap = await fixture.Ingress.Classify(Inbound(gasLimit: CrossChainIngress.TransactionGasCap + 1).TestObject, CrossChainDirection.Inbound, CancellationToken.None);
        bool? wrongChain = await fixture.Ingress.Classify(Typed(L2ChainId, 0, 21_000, 10, 1, false).TestObject, CrossChainDirection.Inbound, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((overCap, wrongChain), Is.EqualTo(((bool?)false, (bool?)false)));
            await fixture.L1Classifier.DidNotReceiveWithAnyArgs().IsCrossChain(null!, null!, default);
        }
    }

    [Test]
    public async Task Classify_SlowRun_CountsAsUnknownAtItsDeadline()
    {
        Fixture fixture = new(checkTimeout: TimeSpan.FromMilliseconds(100));
        CancellationToken seen = default;
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Do<CancellationToken>(t => seen = t))
            .Returns(new TaskCompletionSource<bool?>(TaskCreationOptions.RunContinuationsAsynchronously).Task);

        bool? result = await fixture.Ingress.Classify(Inbound().TestObject, CrossChainDirection.Inbound, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.Null, "fails closed: rX:crates/eez-node/src/ingress.rs:917");
            Assert.That(seen.IsCancellationRequested, Is.True, "the run is told its deadline passed");
        }
    }

    [Test]
    public async Task Classify_AtTheConcurrencyBound_WaitsNoLongerThanItsDeadline()
    {
        Fixture fixture = new(checkTimeout: TimeSpan.FromMilliseconds(200), maxChecks: 1);
        TaskCompletionSource<bool?> stuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(stuck.Task);

        Task<bool?> first = fixture.Ingress.Classify(Inbound().TestObject, CrossChainDirection.Inbound, CancellationToken.None);
        bool? second = await fixture.Ingress.Classify(Inbound(nonce: 1).TestObject, CrossChainDirection.Inbound, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.Null);
            Assert.That(await first.WaitAsync(TimeSpan.FromSeconds(5)), Is.Null);
            await fixture.L1Classifier.ReceivedWithAnyArgs(1).IsCrossChain(null!, null!, default);
        }

        stuck.SetResult(true);
    }

    [Test]
    public async Task Rpc_SenderCannotPay_IsRefusedBeforeTheTrace()
    {
        Fixture fixture = new();
        fixture.L1.Funds = 21_000 * 10;
        EezCrossChainRpcModule rpc = new(fixture.Ingress);

        ResultWrapper<Hash256> sent = await rpc.eez_sendRawCrossChainTransaction(Raw(Inbound().TestObject));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Result.Error, Is.EqualTo($"insufficient balance for {TestItem.AddressA}: have 210000, need 210001 (value + gas_limit * max_fee)"));
            await fixture.L1Classifier.DidNotReceiveWithAnyArgs().IsCrossChain(null!, null!, default);
        }
    }

    [Test]
    public async Task Hold_SourceReadsOutlastTheDeadline_IsRefused()
    {
        Fixture fixture = new(checkTimeout: TimeSpan.FromMilliseconds(100));
        fixture.L1.Stalled = true;

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound).WaitAsync(TimeSpan.FromSeconds(5));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(submission.Error, Does.StartWith("the source-chain checks did not finish"));
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    [Test]
    public async Task Hold_ReadsTheLatestBlockOnce()
    {
        Fixture fixture = new();

        CrossChainSubmission submission = await fixture.Hold(Inbound().TestObject, CrossChainDirection.Inbound);

        Assert.That((submission.Held, fixture.L1.LatestReads), Is.EqualTo((true, 1)), "the gas limit and the base fee come from one read");
    }

    [Test]
    public async Task Rpc_BeforeReady_RefusesWithoutRunningTheTransaction()
    {
        Fixture fixture = new(ready: false);
        EezCrossChainRpcModule rpc = new(fixture.Ingress);

        ResultWrapper<Hash256> sent = await rpc.eez_sendRawCrossChainTransaction(Raw(Inbound().TestObject));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Result.Error, Is.EqualTo(CrossChainIngress.StartingUp));
            await fixture.L1Classifier.DidNotReceiveWithAnyArgs().IsCrossChain(null!, null!, default);
        }
    }

    [Test]
    public void Dispatch_NestedEntrypoint_IsFound()
    {
        EezL1CallFrame ordinary = new() { To = Target, Input = [1, 2, 3, 4] };
        EezL1CallFrame read = new() { To = Manager, Input = Keccak.Compute("rollups(uint256)").Bytes[..4].ToArray() };
        EezL1CallFrame dispatch = new() { To = Manager, Input = Keccak.Compute("executeCrossChainCall(address,bytes)").Bytes[..4].ToArray() };
        EezL1CallFrame staticCall = new() { To = Manager, Input = Keccak.Compute("staticCrossChainCall(address,bytes)").Bytes[..4].ToArray() };
        EezL1CallFrame elsewhere = new() { To = Target, Input = dispatch.Input };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CrossChainDispatch.Contains(new EezL1CallFrame { To = Target, Calls = [ordinary, new EezL1CallFrame { To = Target, Calls = [dispatch] }] }, Manager),
                Is.True, "rX:crates/eez-node/src/ingress.rs call_trace_classifier_finds_nested_cross_chain_entrypoint");
            Assert.That(CrossChainDispatch.Contains(new EezL1CallFrame { To = Target, Calls = [staticCall] }, Manager), Is.True);
            Assert.That(CrossChainDispatch.Contains(new EezL1CallFrame { To = Target, Calls = [read, elsewhere] }, Manager), Is.False,
                "rX:crates/eez-node/src/ingress.rs call_trace_classifier_ignores_ordinary_dispatch_reads");
        }
    }

    [TestCase(false)]
    [TestCase(null)]
    public async Task TxSender_OrdinaryOrUnknown_GoesToThePool(bool? crossChain)
    {
        Fixture fixture = new();
        ITxSender inner = Inner();
        fixture.L2Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult(crossChain));
        Transaction transaction = Outbound().TestObject;

        (Hash256 hash, AcceptTxResult? result) = await new CrossChainTxSender(inner, fixture.Ingress).SendTransaction(new MempoolTransaction(transaction, null), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((hash, result), Is.EqualTo((transaction.Hash, (AcceptTxResult?)AcceptTxResult.Accepted)));
            Assert.That(fixture.Pool.Count, Is.Zero);
            await inner.Received(1).SendTransaction(Arg.Any<MempoolTransaction>(), TxHandlingOptions.None);
        }
    }

    [Test]
    public async Task TxSender_CrossChain_IsHeld()
    {
        Fixture fixture = new();
        ITxSender inner = Inner();
        fixture.L2Classifier.IsCrossChain(Arg.Any<Transaction>(), TestItem.AddressA, Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));
        Transaction transaction = Outbound().TestObject;

        (Hash256 hash, AcceptTxResult? result) = await new CrossChainTxSender(inner, fixture.Ingress).SendTransaction(new MempoolTransaction(transaction, null), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((hash, result), Is.EqualTo((transaction.Hash, (AcceptTxResult?)AcceptTxResult.Accepted)));
            Assert.That(fixture.Pool.Locate(transaction.Hash!), Is.EqualTo(HeldLocation.Queued));
            await inner.DidNotReceiveWithAnyArgs().SendTransaction(null!, default);
        }
    }

    [Test]
    public async Task TxSender_InboundChecksAtTheirBound_DoNotHoldUpTheL2()
    {
        Fixture fixture = new(checkTimeout: TimeSpan.FromSeconds(1), maxChecks: 1);
        ITxSender inner = Inner();
        TaskCompletionSource<bool?> stuck = new(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(stuck.Task);
        fixture.L2Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));
        Task<bool?> inbound = fixture.Ingress.Classify(Inbound().TestObject, CrossChainDirection.Inbound, CancellationToken.None);
        Transaction transaction = Outbound().TestObject;

        await new CrossChainTxSender(inner, fixture.Ingress).SendTransaction(new MempoolTransaction(transaction, null), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inbound.IsCompleted, Is.False, "precondition: the inbound check holds its only place");
            await fixture.L2Classifier.ReceivedWithAnyArgs(1).IsCrossChain(null!, null!, default);
            Assert.That(fixture.Pool.Locate(transaction.Hash!), Is.EqualTo(HeldLocation.Queued), "the L2 classification has places of its own");
        }

        stuck.SetResult(true);
    }

    [Test]
    public async Task TxSender_SenderCannotPay_GoesToThePoolUnclassified()
    {
        Fixture fixture = new();
        ITxSender inner = Inner();
        fixture.L2.Funds = 0;

        await new CrossChainTxSender(inner, fixture.Ingress).SendTransaction(new MempoolTransaction(Outbound().TestObject, null), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            await inner.ReceivedWithAnyArgs(1).SendTransaction(null!, default);
            await fixture.L2Classifier.DidNotReceiveWithAnyArgs().IsCrossChain(null!, null!, default);
        }
    }

    [Test]
    public async Task TxSender_NoL2HeadYet_GoesToThePool()
    {
        Fixture fixture = new();
        ITxSender inner = Inner();
        fixture.L2.HeadFailure = "the L2 has no head yet";

        await new CrossChainTxSender(inner, fixture.Ingress).SendTransaction(new MempoolTransaction(Outbound().TestObject, null), TxHandlingOptions.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await fixture.Ingress.Classify(Outbound().TestObject, CrossChainDirection.Outbound, CancellationToken.None), Is.Null);
            await inner.ReceivedWithAnyArgs(1).SendTransaction(null!, default);
        }
    }

    [Test]
    public async Task TxSender_RefusedCrossChain_ReportsTheReason()
    {
        Fixture fixture = new();
        fixture.L2.Code = false;
        fixture.L2Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));

        (_, AcceptTxResult? result) = await new CrossChainTxSender(Inner(), fixture.Ingress).SendTransaction(new MempoolTransaction(Outbound().TestObject, null),
            TxHandlingOptions.None);

        Assert.That(result?.ToString(), Does.Contain($"target {Target} has no code on the source chain"));
    }

    [Test]
    public async Task TxSender_UnsignedOrCreation_GoesToThePoolUnclassified()
    {
        Fixture fixture = new();
        ITxSender inner = Inner();
        CrossChainTxSender sender = new(inner, fixture.Ingress);

        await sender.SendTransaction(new MempoolTransaction(Build.A.Transaction.WithTo(Target).TestObject, null), TxHandlingOptions.None);
        await sender.SendTransaction(new MempoolTransaction(Outbound(creation: true).TestObject, null), TxHandlingOptions.None);

        await inner.ReceivedWithAnyArgs(2).SendTransaction(null!, default);
        await fixture.L2Classifier.DidNotReceiveWithAnyArgs().IsCrossChain(null!, null!, default);
    }

    [Test]
    public async Task Rpc_SendRawCrossChainTransaction_HoldsInboundAndReportsIt()
    {
        Fixture fixture = new();
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));
        EezCrossChainRpcModule rpc = new(fixture.Ingress);
        Transaction transaction = Inbound().TestObject;

        ResultWrapper<Hash256> sent = await rpc.eez_sendRawCrossChainTransaction(Raw(transaction));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sent.Data, Is.EqualTo(transaction.Hash));
            Assert.That(rpc.eez_getCrossChainQueueStatus().Data, Is.EqualTo(new CrossChainQueueStatus(true, 1, 0)));
            Assert.That(rpc.eez_getCrossChainTransaction(transaction.Hash!).Data, Is.EqualTo(new CrossChainTransactionStatus(transaction.Hash!, "queued")));
            Assert.That(rpc.eez_getCrossChainTransaction(Keccak.Zero).Data, Is.Null);
        }

        _ = fixture.Pool.Take(1);
        Assert.That(rpc.eez_getCrossChainTransaction(transaction.Hash!).Data?.Location, Is.EqualTo("composing"));
    }

    [Test]
    public async Task Rpc_StatusFollowsTheTransactionThroughItsSyncBlock()
    {
        Fixture fixture = new();
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(true));
        IRollupXCrossChain crossChain = Substitute.For<IRollupXCrossChain>();
        EezCrossChainRpcModule rpc = new(fixture.Ingress, crossChain);
        Transaction transaction = Inbound().TestObject;
        await rpc.eez_sendRawCrossChainTransaction(Raw(transaction));
        HeldTransaction[] sources = fixture.Pool.Take(1);
        BlockHeader sync = Build.A.BlockHeader.WithNumber(7).TestObject;
        crossChain.Current.Returns(new CrossChainAttempt(new ComposedSync([], [], sources, []), sync, sync, Keccak.Zero));
        fixture.Pool.Requeue(sources, HeldCharge.Settlement);
        _ = fixture.Pool.Take(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.eez_getCrossChainQueueStatus().Data, Is.EqualTo(new CrossChainQueueStatus(true, 0, 1, 7)));
            Assert.That(rpc.eez_getCrossChainTransaction(transaction.Hash!).Data, Is.EqualTo(new CrossChainTransactionStatus(transaction.Hash!, "composing", 1, 0, 7)));
        }

        fixture.Pool.Release(sources, 7);
        crossChain.Current.Returns((CrossChainAttempt?)null);

        Assert.That(rpc.eez_getCrossChainTransaction(transaction.Hash!).Data, Is.EqualTo(new CrossChainTransactionStatus(transaction.Hash!, "settled", 1, 0, 7)));
    }

    [Test]
    public async Task Rpc_OrdinaryOrMalformedTransaction_IsRefused()
    {
        Fixture fixture = new();
        fixture.L1Classifier.IsCrossChain(Arg.Any<Transaction>(), Arg.Any<Address>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<bool?>(false));
        EezCrossChainRpcModule rpc = new(fixture.Ingress);

        ResultWrapper<Hash256> ordinary = await rpc.eez_sendRawCrossChainTransaction(Raw(Inbound().TestObject));
        ResultWrapper<Hash256> malformed = await rpc.eez_sendRawCrossChainTransaction([0xc0, 0x01]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((ordinary.ErrorCode, ordinary.Result.Error), Is.EqualTo((ErrorCodes.TransactionRejected,
                "the transaction makes no cross-chain call on L1; send it to an L1 node instead")));
            Assert.That(malformed.ErrorCode, Is.EqualTo(ErrorCodes.InvalidInput));
            Assert.That(fixture.Pool.Count, Is.Zero);
        }
    }

    private static TransactionBuilder<Transaction> Inbound(ulong nonce = 0, ulong gasLimit = 21_000, ulong maxFee = 10, ulong priorityFee = 1, bool creation = false) =>
        Typed(L1ChainId, nonce, gasLimit, maxFee, priorityFee, creation);

    private static TransactionBuilder<Transaction> Outbound(ulong nonce = 0, bool creation = false) => Typed(L2ChainId, nonce, 21_000, 10, 1, creation);

    private static TransactionBuilder<Transaction> Typed(ulong chainId, ulong nonce, ulong gasLimit, ulong maxFee, ulong priorityFee, bool creation) =>
        Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(chainId).WithNonce(nonce).WithMaxFeePerGas(maxFee)
            .WithMaxPriorityFeePerGas(priorityFee).WithGasLimit(gasLimit).WithTo(creation ? null : Target)
            .SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyA);

    private static Transaction Signed(TransactionBuilder<Transaction> builder, ulong chainId) =>
        builder.SignedAndResolved(new EthereumEcdsa(chainId), TestItem.PrivateKeyA).TestObject;

    private static byte[] Raw(Transaction transaction) => TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping);

    private static ITxSender Inner()
    {
        ITxSender inner = Substitute.For<ITxSender>();
        inner.SendTransaction(Arg.Any<MempoolTransaction>(), Arg.Any<TxHandlingOptions>())
            .Returns(static call => new ValueTask<(Hash256, AcceptTxResult?)>((call.Arg<MempoolTransaction>().Transaction.Hash!, AcceptTxResult.Accepted)));
        return inner;
    }

    private static CrossChainSource Source(CrossChainDirection direction, ulong chainId, ISourceChainState state, ICrossChainClassifier? classifier = null) =>
        new(direction, chainId, state, classifier ?? Substitute.For<ICrossChainClassifier>());

    private sealed class Fixture
    {
        public Fixture(bool ready = true, TimeSpan? checkTimeout = null, int maxChecks = CrossChainIngress.MaxConcurrentChecks)
        {
            Ingress = new CrossChainIngress(Pool, Source(CrossChainDirection.Inbound, L1ChainId, L1, L1Classifier),
                Source(CrossChainDirection.Outbound, L2ChainId, L2, L2Classifier), LimboLogs.Instance, checkTimeout, maxChecks);
            if (ready) Ingress.MarkReady();
        }

        public HeldPool Pool { get; } = new(Unbounded);
        public FakeSourceState L1 { get; } = new();
        public FakeSourceState L2 { get; } = new();
        public ICrossChainClassifier L1Classifier { get; } = Substitute.For<ICrossChainClassifier>();
        public ICrossChainClassifier L2Classifier { get; } = Substitute.For<ICrossChainClassifier>();
        public CrossChainIngress Ingress { get; }

        public Task<CrossChainSubmission> Hold(Transaction transaction, CrossChainDirection direction) =>
            Ingress.Hold(transaction, Raw(transaction), direction, CancellationToken.None);
    }

    private sealed class FakeSourceState : ISourceChainState
    {
        public UInt256 Funds { get; set; } = UInt256.MaxValue;
        public ulong Nonce { get; set; }
        public bool Code { get; set; } = true;
        public ulong GasLimit { get; set; } = 30_000_000;
        public UInt256 BaseFeePerGas { get; set; }
        public string? Failure { get; set; }
        public string? HeadFailure { get; set; }
        public bool Stalled { get; set; }
        public int LatestReads { get; private set; }

        public IReleaseSpec Spec => HeadFailure is null ? Prague.Instance : throw new SourceChainException(HeadFailure);

        public Task<UInt256> Balance(Address address, CancellationToken token) => Failure is null ? Task.FromResult(Funds) : throw new SourceChainException(Failure);
        public Task<ulong> PendingNonce(Address address, CancellationToken token) => Task.FromResult(Nonce);
        public Task<bool> HasCode(Address address, CancellationToken token) => Task.FromResult(Code);

        public Task<LatestBlock> Latest(CancellationToken token)
        {
            LatestReads++;
            return Stalled ? Stall(token) : Task.FromResult(new LatestBlock { GasLimit = GasLimit, BaseFeePerGas = BaseFeePerGas });
        }

        private static async Task<LatestBlock> Stall(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return default;
        }
    }
}
