// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Consensus.Decoders;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Stateless;
using Nethermind.Consensus.Transactions;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Utils;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Test;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

public partial class EngineModuleTests
{
    [Test]
    public void Inclusion_list_bal_view_skips_state_for_full_or_included_blocks_with_separate_lists([Values] bool fullBlock)
    {
        Transaction entry = BuildInclusionListTransferWithSeparateLists();
        Block block = Build.A.Block.WithGasLimit(30_000_000).WithGasUsed(fullBlock ? 30_000_000UL : 0)
            .WithTransactions(fullBlock ? [] : [entry]).TestObject;
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        IReadOnlyStateProvider parent = Substitute.For<IReadOnlyStateProvider>();
        InclusionListCommittedState state = new(committed, (uint)block.Transactions.Length + 1,
            () => throw new AssertionException("The validator must not decode an unused BAL."), () => parent);

        bool satisfied = Eip8369InclusionListValidator.IsSatisfied(block, [[entry]], state, Eip8369Prototype.Instance, Substitute.For<ITxValidator>(), 0, null);

        Assert.That(satisfied, Is.True);
        committed.DidNotReceive().TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>());
        parent.DidNotReceive().TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>());
    }

    [Test]
    public void Inclusion_list_committed_state_uses_latest_bal_values_with_separate_lists([Values(0U, 1U)] uint priorIndex, [Values] bool generated)
    {
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];
        AccountStruct finalAccount = new(9, 3.Ether, Keccak.EmptyTreeHash, ValueKeccak.Compute([0x00]));
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        committed.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>()).Returns(call => { call[1] = finalAccount; return true; });
        ValueHash256 oldCodeHash = ValueKeccak.Compute(delegation);
        byte[] initialCode = [0x01];
        GeneratedBlockAccessList list = new();
        if (priorIndex == 1)
        {
            BlockAccessListAtIndex first = new() { Index = 0 };
            first.AddBalanceChange(TestItem.AddressB, 0, 1.Ether);
            first.AddNonceChange(TestItem.AddressB, 0, 7);
            first.AddCodeChange(TestItem.AddressB, default, initialCode);
            first.AddStorageChange(TestItem.AddressB, UInt256.One, 0, 4);
            list.Merge(first);
        }
        BlockAccessListAtIndex prior = new() { Index = priorIndex };
        prior.AddBalanceChange(TestItem.AddressB, 1.Ether, 2.Ether);
        prior.AddNonceChange(TestItem.AddressB, 7, 8);
        prior.AddCodeChange(TestItem.AddressB, initialCode, delegation);
        prior.AddStorageChange(TestItem.AddressB, UInt256.One, 4, 6);
        BlockAccessListAtIndex final = new() { Index = 2 };
        final.AddBalanceChange(TestItem.AddressB, 2.Ether, 3.Ether);
        final.AddNonceChange(TestItem.AddressB, 8, 9);
        final.AddCodeChange(TestItem.AddressB, delegation, new byte[] { 0 });
        final.AddStorageChange(TestItem.AddressB, UInt256.One, 6, 5);
        list.Merge(prior);
        list.Merge(final);
        InclusionListCommittedState state = new(committed, 2,
            () => generated ? throw new AssertionException("Generated BAL must be read directly")
                : BlockAccessListDecoder.Instance.Decode(BlockAccessListDecoder.EncodeToBytes(list)),
            () => throw new AssertionException("A complete BAL prefix must not require parent state."))
        { Generated = generated ? list : null };

        state.TryGetAccount(TestItem.AddressB, out AccountStruct account);
        state.Get(new StorageCell(TestItem.AddressB, UInt256.One), out UInt256 storage);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storage, Is.EqualTo((UInt256)6));
            Assert.That(account.Balance, Is.EqualTo(2.Ether));
            Assert.That(account.Nonce, Is.EqualTo(8));
            Assert.That(account.CodeHash, Is.EqualTo(oldCodeHash));
            Assert.That(((IReadOnlyStateProvider)state).IsDelegatedCode(TestItem.AddressB), Is.True);
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_restores_storage_with_separate_lists([Values] bool priorChange, [Values] bool finalizationChanged)
    {
        StorageCell cell = new(TestItem.AddressB, UInt256.One);
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        committed.When(state => state.Get(in cell, out Arg.Any<UInt256>())).Do(call => call[1] = (UInt256)5);
        IReadOnlyStateProvider parent = Substitute.For<IReadOnlyStateProvider>();
        parent.When(state => state.Get(in cell, out Arg.Any<UInt256>())).Do(call => call[1] = (UInt256)3);
        StorageChange[] changes = finalizationChanged
            ? priorChange ? [new(1, 4), new(2, 5)] : [new(2, 5)]
            : [new(1, 5)];
        ReadOnlyAccountChanges account = new(TestItem.AddressB, [new(cell.Index, changes)], [], [], [], []);
        InclusionListCommittedState state = new(committed, 2, () => new([account], 1), () => parent);

        state.Get(in cell, out UInt256 value);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(value, Is.EqualTo((UInt256)(finalizationChanged ? priorChange ? 4 : 3 : 5)));
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_reads_addresses_outside_the_bal_with_separate_lists()
    {
        AccountStruct expected = new(0, 1.Ether);
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        committed.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>()).Returns(call => { call[1] = expected; return true; });
        InclusionListCommittedState state = new(committed, 2, () => new(), () => null);

        bool found = state.TryGetAccount(TestItem.AddressB, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.True);
            Assert.That(account, Is.EqualTo(expected));
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_preserves_empty_account_existence_with_separate_lists([Values] bool existed, [Values] bool finalizationCreatedBalance)
    {
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        AccountStruct finalAccount = finalizationCreatedBalance ? new(1.Ether) : AccountStruct.TotallyEmpty;
        committed.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>())
            .Returns(call => { call[1] = finalAccount; return finalizationCreatedBalance || existed; });
        IReadOnlyStateProvider parent = Substitute.For<IReadOnlyStateProvider>();
        parent.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>())
            .Returns(call => { call[1] = AccountStruct.TotallyEmpty; return existed; });
        ReadOnlyAccountChanges changes = new(TestItem.AddressB, [], [], finalizationCreatedBalance ? [new(2, 1.Ether)] : [], [], []);
        InclusionListCommittedState state = new(committed, 2, () => new([changes], 1), () => parent);

        bool found = state.TryGetAccount(TestItem.AddressB, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(found, Is.EqualTo(existed));
            Assert.That(state.AccountExists(TestItem.AddressB), Is.EqualTo(existed), "cached existence");
            Assert.That(account.IsEmpty, Is.True);
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_serves_empty_code_without_reading_state_with_separate_lists()
    {
        InclusionListCommittedState state = new(Substitute.For<IReadOnlyStateProvider>(), 2,
            () => throw new AssertionException("Empty code needs no BAL."), () => null);

        ReadOnlyMemory<byte> code = state.GetCode(Keccak.OfAnEmptyString.ValueHash256);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(code.IsEmpty, Is.True);
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_marks_missing_code_unavailable_with_separate_lists([Values] bool codeAvailable)
    {
        byte[] expected = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];
        ValueHash256 hash = ValueKeccak.Compute(expected);
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        committed.GetCode(in hash).Returns(codeAvailable ? new ReadOnlyMemory<byte>(expected) : default);
        InclusionListCommittedState state = new(committed, 2, () => new(), () => null);

        ReadOnlyMemory<byte> code = state.GetCode(in hash);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(code.ToArray(), Is.EqualTo(codeAvailable ? expected : Array.Empty<byte>()));
            Assert.That(state.Available, Is.EqualTo(codeAvailable));
        }
    }

    [Test]
    public void Inclusion_list_committed_state_keeps_accounts_deleted_before_finalization_absent_with_separate_lists()
    {
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        AccountStruct finalAccount = new(1.Ether);
        committed.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>()).Returns(call => { call[1] = finalAccount; return true; });
        ReadOnlyAccountChanges changes = new(TestItem.AddressB, [], [], [new(1, 0), new(2, 1.Ether)], [], []);
        InclusionListCommittedState state = new(committed, 2, () => new([changes], 1),
            () => throw new AssertionException("The prefix already records the account deletion."));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.AccountExists(TestItem.AddressB), Is.False);
            Assert.That(state.Available, Is.True);
        }
    }

    [Test]
    public void Inclusion_list_committed_state_requires_parent_only_for_missing_prefix_with_separate_lists([Values] bool parentAvailable, [Values] bool finalizationChanged)
    {
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        AccountStruct finalAccount = new(0, 2.Ether);
        committed.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>()).Returns(call => { call[1] = finalAccount; return true; });
        IReadOnlyStateProvider parent = Substitute.For<IReadOnlyStateProvider>();
        AccountStruct parentAccount = new(0, 1.Ether);
        parent.TryGetAccount(TestItem.AddressB, out Arg.Any<AccountStruct>()).Returns(call => { call[1] = parentAccount; return true; });
        ReadOnlyAccountChanges changes = new(TestItem.AddressB, [], [], finalizationChanged ? [new(2, 2.Ether)] : [], [], []);
        InclusionListCommittedState state = new(committed, 2, () => new([changes], 1), () => parentAvailable ? parent : null);

        state.TryGetAccount(TestItem.AddressB, out AccountStruct account);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(state.Available, Is.EqualTo(parentAvailable || !finalizationChanged));
            if (state.Available) Assert.That(account.Balance, Is.EqualTo(finalizationChanged ? 1.Ether : 2.Ether));
        }
    }

    [Test]
    public async Task Inclusion_list_recheck_needs_a_valid_bal_only_for_account_checks_with_separate_lists([Values] UnavailableBalWithSeparateLists reason, [Values] bool omittedEntry)
    {
        IBlockAccessListStore unavailable = Substitute.For<IBlockAccessListStore>();
        if (reason == UnavailableBalWithSeparateLists.Corrupt) unavailable.Get(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(_ => throw new RlpReaderException("Malformed BAL"));
        if (reason == UnavailableBalWithSeparateLists.Mismatched) unavailable.Get(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(new ReadOnlyBlockAccessList([], 0, Keccak.Zero));
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton(unavailable)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlockWithSeparateLists(chain, chain.BlockTree.HeadHash, 2);
        byte[][] list = omittedEntry ? [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())] : [];

        bool? result = await Recheck(chain, payload, list, reason == UnavailableBalWithSeparateLists.CarriedMismatch
            ? new ReadOnlyBlockAccessList([], 0, Keccak.Zero) : null);

        Assert.That(result, Is.EqualTo(omittedEntry ? (bool?)null : true));
    }

    public enum UnavailableBalWithSeparateLists { Missing, Corrupt, Mismatched, CarriedMismatch }

    [Test]
    public async Task NewPayloadV6_ignores_blob_entries_without_hiding_ordinary_omissions_with_separate_lists([Values] bool ordinaryOmitted)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        ResultWrapper<GetPayloadV7Result?> built = await BuildBogotaPayload(rpc, parent, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        Assert.That(payload.Transactions, Is.Empty);
        Transaction blob = Build.A.Transaction.WithType(TxType.Blob).WithNonce(0).WithGasLimit(100_000)
            .WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithMaxFeePerBlobGas(1.GWei)
            .WithBlobVersionedHashes(1).WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] list = ordinaryOmitted
            ? [Rlp.Encode(blob), Rlp.Encode(BuildInclusionListTransferWithSeparateLists())] : [Rlp.Encode(blob)];

        ResultWrapper<PayloadStatusV2> result = await NewPayloadV6(rpc, payload, built.Data.ExecutionRequests, list);
        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), payloadAttributes: null);
        bool? rechecked = await Recheck(chain, payload, list);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.InclusionListSatisfied, Is.EqualTo(!ordinaryOmitted));
            Assert.That(rechecked, Is.EqualTo(!ordinaryOmitted));
        }
    }

    [Test]
    public async Task NewPayloadV6_rechecks_changed_list_before_finalization_with_separate_lists([Values] FinalizationChangeWithSeparateLists change)
    {
        Address sender = TestItem.PrivateKeyD.Address;
        byte[] ordinaryCode = [0x00];
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];
        bool funded = change is not (FinalizationChangeWithSeparateLists.Funding or FinalizationChangeWithSeparateLists.Withdrawal);
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" }, configurer: builder => builder
                .WithGenesisPostProcessor((_, state) =>
                {
                    state.CreateAccount(sender, funded ? 1.Ether : 0);
                    byte[] code = change == FinalizationChangeWithSeparateLists.Code ? ordinaryCode
                        : change == FinalizationChangeWithSeparateLists.Delegation ? delegation : [];
                    if (code.Length > 0) state.InsertCode(sender, ValueKeccak.Compute(code), code, Eip8369Prototype.Instance);
                })
                .AddDecorator<IExecutionRequestsProcessor>((context, inner) => new FinalizationAccountChangeWithSeparateLists(inner, (state, spec) =>
                {
                    switch (change)
                    {
                        case FinalizationChangeWithSeparateLists.Funding:
                            state.AddToBalanceAndCreateIfNotExists(sender, 1.Ether, spec);
                            break;
                        case FinalizationChangeWithSeparateLists.Debit:
                            state.SubtractFromBalance(sender, state.GetBalance(sender), spec, out _);
                            break;
                        case FinalizationChangeWithSeparateLists.Nonce:
                            state.SetNonce(sender, 1);
                            break;
                        case FinalizationChangeWithSeparateLists.Code:
                        case FinalizationChangeWithSeparateLists.Delegation:
                            byte[] code = change == FinalizationChangeWithSeparateLists.Code ? [] : ordinaryCode;
                            state.InsertCode(sender, ValueKeccak.Compute(code), code, spec);
                            break;
                    }
                })));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []);
        if (change == FinalizationChangeWithSeparateLists.Withdrawal)
            attributes.Withdrawals = [Build.A.Withdrawal.WithRecipient(sender).WithAmount(1_000_000_000).TestObject];
        ResultWrapper<GetPayloadV7Result?> built = await BuildBogotaPayload(rpc, parent, attributes);
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        ResultWrapper<PayloadStatusV2> initial = await NewPayloadV6(rpc, payload, built.Data.ExecutionRequests, []);
        Assert.That(initial.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(new(payload.BlockHash, payload.BlockHash, payload.BlockHash), null);
        Transaction omitted = Build.A.Transaction.WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithGasLimit(100_000).WithValue(0).WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyD).TestObject;
        byte[][] inclusionList = [Rlp.Encode(omitted)];

        ResultWrapper<PayloadStatusV2> resend = await NewPayloadV6(rpc, payload, built.Data.ExecutionRequests, inclusionList);
        bool? storedAnswer = await Recheck(chain, payload, inclusionList);
        bool expected = change is FinalizationChangeWithSeparateLists.Funding or FinalizationChangeWithSeparateLists.Withdrawal or FinalizationChangeWithSeparateLists.Code;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(resend.Data.InclusionListSatisfied, Is.EqualTo(expected));
            Assert.That(storedAnswer, Is.EqualTo(expected));
        }
    }

    public enum FinalizationChangeWithSeparateLists { Funding, Debit, Nonce, Code, Delegation, Withdrawal }

    private sealed class FinalizationAccountChangeWithSeparateLists(IExecutionRequestsProcessor inner, Action<IWorldState, IReleaseSpec> change) : IExecutionRequestsProcessor
    {
        public void ProcessExecutionRequests(Block block, IWorldState state, TxReceipt[] receipts, IReleaseSpec spec)
        {
            inner.ProcessExecutionRequests(block, state, receipts, spec);
            if (block.Number > 0) change(state, spec);
        }
    }

    [Test]
    public async Task Should_process_block_as_expected_V7_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        PayloadAttributes payloadAttrs = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []);
        ForkchoiceStateV1 fcuState = new(startingHead, Keccak.Zero, startingHead);

        ResultWrapper<ForkchoiceUpdatedV2Result> fcuResult = await rpc.engine_forkchoiceUpdatedV5(fcuState, payloadAttrs);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcuResult.Result.ResultType, Is.EqualTo(ResultType.Success), fcuResult.Result.Error);
            Assert.That(fcuResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcuResult.Data.PayloadId, Is.Not.Null);
        }

        ResultWrapper<GetPayloadV7Result?> payloadResult = await rpc.engine_getPayloadV7(Bytes.FromHexString(fcuResult.Data.PayloadId!));
        Assert.That(payloadResult.Data, Is.Not.Null);
        ExecutionPayloadV4 executionPayload = payloadResult.Data!.ExecutionPayload;
        Assert.That(executionPayload.Transactions, Is.Empty);

        ResultWrapper<PayloadStatusV2> newPayload = await NewPayloadV6(rpc, executionPayload, payloadResult.Data!.ExecutionRequests, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayload.Result.ResultType, Is.EqualTo(ResultType.Success), newPayload.Result.Error);
            Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(newPayload.Data.LatestValidHash, Is.EqualTo(executionPayload.BlockHash));
            Assert.That(newPayload.Data.InclusionListSatisfied, Is.True);
        }

        // VALID comes before the commit, which the forkchoice waits for only a bounded time before answering SYNCING.
        await chain.WaitForCommitted(executionPayload.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV2Result> finalFcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(executionPayload.BlockHash, executionPayload.BlockHash, executionPayload.BlockHash),
            payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalFcu.Result.ResultType, Is.EqualTo(ResultType.Success), finalFcu.Result.Error);
            Assert.That(finalFcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(finalFcu.Data.PayloadStatus.LatestValidHash, Is.EqualTo(executionPayload.BlockHash));
            Assert.That(finalFcu.Data.PayloadId, Is.Null);
        }
    }

    [Test]
    public async Task NewPayloadV6_accepts_empty_hex_logs_bloom_of_log_less_block_with_separate_lists([Values] bool eip7668)
    {
        IReleaseSpec spec = eip7668 ? new OverridableReleaseSpec(Eip8369Prototype.Instance) { IsEip7668Enabled = true } : Eip8369Prototype.Instance;
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;
        ResultWrapper<ForkchoiceUpdatedV2Result> fcuResult = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));
        ResultWrapper<GetPayloadV7Result?> payloadResult = await rpc.engine_getPayloadV7(Bytes.FromHexString(fcuResult.Data.PayloadId!));

        // Before EIP-7668 "0x" reads as the zero bloom, so the hash computed over 256 zero bytes still matches.
        JsonNode payloadJson = JsonNode.Parse(chain.JsonSerializer.Serialize(payloadResult.Data!.ExecutionPayload))!;
        payloadJson["logsBloom"] = "0x";
        ExecutionPayloadV4 executionPayload = chain.JsonSerializer.Deserialize<ExecutionPayloadV4>(payloadJson.ToJsonString())!;

        ResultWrapper<PayloadStatusV2> newPayload = await NewPayloadV6(rpc, executionPayload, payloadResult.Data!.ExecutionRequests, []);

        Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid), newPayload.Data.ValidationError);
    }

    [Test]
    public async Task NewPayloadV6_should_report_unsatisfied_inclusion_list_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 emptyPayload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);

        // A transfer that fits the empty payload, so its omission is censorship.
        ResultWrapper<PayloadStatusV2> result = await NewPayloadV6(rpc, emptyPayload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);

        // EIP-7805: a censoring payload stays VALID, and its inclusion check completes unsatisfied.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.LatestValidHash, Is.EqualTo(emptyPayload.BlockHash));
            Assert.That(result.Data.InclusionListSatisfied, Is.False);
        }
    }

    [Test]
    public async Task NewPayloadV6_should_reject_a_payload_without_a_block_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        payload.BlockHash = null!;

        ResultWrapper<PayloadStatusV2> result = await NewPayloadV6(rpc, payload, [], []);

        Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams), result.Result.Error);
    }

    [TestCase(0, ExpectedResult = true, TestName = "NewPayloadV6_excuses_an_entry_the_block_access_list_bytes_leave_no_room_for")]
    [TestCase(1, ExpectedResult = false, TestName = "NewPayloadV6_reports_an_entry_that_fits_beside_the_block_access_list_bytes")]
    public async Task<bool?> NewPayloadV6_counts_the_payload_bytes_toward_the_size_limit(int room)
    {
        Transaction entry = BuildInclusionListTransferWithSeparateLists();
        int entryBytes = TxDecoder.Instance.GetLength(entry, RlpBehaviors.SkipTypedWrapping) + (int)Eip7805Constants.TxFramingBytes;
        using MergeTestBlockchain sizing = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        int payloadBytes = (await BuildEmptyPayload(sizing.EngineRpcModule, sizing.BlockTree.HeadHash)).BlockAccessList!.Length;
        Assert.That(payloadBytes, Is.Positive);
        OverridableReleaseSpec spec = new(Eip8369Prototype.Instance)
        {
            Eip7934MaxRlpBlockSize = (int)Eip7805Constants.PayloadSizeMargin + entryBytes + (room == 0 ? 0 : payloadBytes),
        };
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 emptyPayload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        Assert.That(emptyPayload.BlockAccessList!.Length, Is.EqualTo(payloadBytes));

        ResultWrapper<PayloadStatusV2> result = await NewPayloadV6(rpc, emptyPayload, [], [Rlp.Encode(entry)]);

        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        return result.Data.InclusionListSatisfied;
    }

    /// <summary>bogota.md § Inclusion checking: one payload under other inputs is checked again, each answer for its
    /// own inputs.</summary>
    [Test]
    public async Task NewPayloadV6_checks_the_same_block_against_each_call_s_inclusion_lists([Values] bool censoringListLast)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 emptyPayload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        byte[][] censoringList = [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())];

        ResultWrapper<PayloadStatusV2> first = await NewPayloadV6(rpc, emptyPayload, [], censoringListLast ? [] : censoringList);
        bool? firstVerdict = first.Data.InclusionListSatisfied;
        ResultWrapper<PayloadStatusV2> second = await NewPayloadV6(rpc, emptyPayload, [], censoringListLast ? censoringList : []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(second.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(firstVerdict, Is.EqualTo(censoringListLast));
            Assert.That(second.Data.InclusionListSatisfied, Is.EqualTo(!censoringListLast));
        }
    }

    /// <summary>A check whose block state is unavailable answers SYNCING with no verdict, so it is never taken as
    /// satisfied; resubmitting the original inputs once the state is back runs it again.</summary>
    [Test]
    public async Task Undecidable_inclusion_check_answers_syncing_until_the_inputs_are_resubmitted()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        byte[][] censoringList = [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())];

        headState.PrunedBlock = payload.BlockHash;
        ResultWrapper<PayloadStatusV2> unavailable = await NewPayloadV6(rpc, payload, [], censoringList);
        headState.PrunedBlock = null;
        ResultWrapper<PayloadStatusV2> resubmitted = await NewPayloadV6(rpc, payload, [], censoringList);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unavailable.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "VALID must carry a completed verdict");
            Assert.That(unavailable.Data.InclusionListSatisfied, Is.Null);
            Assert.That(resubmitted.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(resubmitted.Data.InclusionListSatisfied, Is.False);
        }
    }

    /// <summary>bogota.md engine_forkchoiceUpdatedV5 point 2: a <c>VALID</c> head reports the verdict of the inclusion
    /// lists it was checked against.</summary>
    [Test]
    public async Task ForkchoiceUpdatedV5_reports_the_head_verdict_of_its_newPayloadV6([Values] bool censored)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);

        ResultWrapper<PayloadStatusV2> newPayload = await NewPayloadV6(rpc, payload, [], censored ? [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())] : []);
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayload.Data.InclusionListSatisfied, Is.EqualTo(!censored));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.EqualTo(!censored));
            Assert.That(new EthereumJsonSerializer().Serialize(fcu.Data), Does.Contain($"\"inclusionListSatisfied\":{(!censored).ToString().ToLowerInvariant()}"));
        }
    }

    /// <summary>bogota.md engine_forkchoiceUpdatedV5 point 2.2: a head whose newPayloadV6 answered without a verdict
    /// is checked against the inclusion lists and omission claims retained from that call.</summary>
    [Test]
    public async Task ForkchoiceUpdatedV5_checks_the_head_against_inclusion_inputs_retained_without_a_verdict()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);

        headState.PrunedBlock = payload.BlockHash;
        ResultWrapper<PayloadStatusV2> unavailable = await NewPayloadV6(rpc, payload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        headState.PrunedBlock = null;
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unavailable.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.False);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_checks_a_branch_tip_against_inputs_retained_past_many_later_payloads()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        ExecutionPayloadV4 tip = await BuildEmptyPayload(rpc, parent);
        ExecutionPayloadV4 orphan = (await BuildBogotaPayload(rpc, parent, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], slotNumber: 2))).Data!.ExecutionPayload;

        headState.PrunedBlock = tip.BlockHash;
        ResultWrapper<PayloadStatusV2> unavailable = await NewPayloadV6(rpc, tip, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        headState.PrunedBlock = null;
        orphan.ExecutionRequests = [];
        for (int i = 0; i < 100; i++)
        {
            orphan.ParentHash = Keccak.Compute(((ulong)i).ToBigEndianByteArray());
            orphan.BlockHash = orphan.TryGetBlock().Data!.CalculateHash();
            ResultWrapper<PayloadStatusV2> later = await NewPayloadV6(rpc, orphan, [], []);
            Assert.That(later.Data.Status, Is.AnyOf(PayloadStatus.Syncing, PayloadStatus.Accepted), later.Data.ValidationError);
        }
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(tip.BlockHash, tip.BlockHash, tip.BlockHash));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(unavailable.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.False);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_checks_the_head_against_inputs_retained_after_an_earlier_verdict()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        ForkchoiceStateV1 forkchoice = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);

        ResultWrapper<PayloadStatusV2> decided = await NewPayloadV6(rpc, payload, [], []);
        headState.PrunedBlock = payload.BlockHash;
        ResultWrapper<PayloadStatusV2> undecided = await NewPayloadV6(rpc, payload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: payload.Timestamp + 1, slotNumber: 2);
        ResultWrapper<ForkchoiceUpdatedV2Result> whileUndecidable = await rpc.engine_forkchoiceUpdatedV5(forkchoice, attributes);
        string payloadId = attributes.GetPayloadId(chain.BlockTree.FindHeader(payload.BlockHash)!);
        ResultWrapper<GetPayloadV7Result?> builtWhileUndecidable = await rpc.engine_getPayloadV7(Bytes.FromHexString(payloadId));
        headState.PrunedBlock = null;
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(forkchoice, attributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decided.Data.InclusionListSatisfied, Is.True);
            Assert.That(undecided.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(whileUndecidable.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(whileUndecidable.Data.PayloadStatus.LatestValidHash, Is.Null);
            Assert.That(whileUndecidable.Data.PayloadId, Is.Null);
            Assert.That(HeadVerdict(whileUndecidable), Is.Null);
            Assert.That(builtWhileUndecidable.ErrorCode, Is.EqualTo(MergeErrorCodes.UnknownPayload));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.False);
            Assert.That(fcu.Data.PayloadId, Is.EqualTo(payloadId));
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_keeps_a_later_forkchoice_that_arrives_during_the_head_check()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        InclusionCheckInterceptor inclusionChecks = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState,
            configure: builder => builder.AddDecorator<IInclusionChecks>((_, inner) =>
            {
                inclusionChecks.Inner = inner;
                return inclusionChecks;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        ExecutionPayloadV4 earlier = await BuildEmptyPayload(rpc, parent);
        ExecutionPayloadV4 later = (await BuildBogotaPayload(rpc, parent, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], slotNumber: 2))).Data!.ExecutionPayload;

        headState.PrunedBlock = earlier.BlockHash;
        ResultWrapper<PayloadStatusV2> undecided = await NewPayloadV6(rpc, earlier, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        headState.PrunedBlock = null;
        ResultWrapper<PayloadStatusV2> decided = await NewPayloadV6(rpc, later, [], []);
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: earlier.Timestamp + 1, slotNumber: 3);
        string payloadId = attributes.GetPayloadId(chain.BlockTree.FindHeader(earlier.BlockHash)!);
        ResultWrapper<ForkchoiceUpdatedV2Result>? interleaved = null;
        inclusionChecks.BeforeCheck = async () => interleaved = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(later.BlockHash, Keccak.Zero, parent));
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(earlier.BlockHash, Keccak.Zero, parent), attributes);
        ResultWrapper<GetPayloadV7Result?> built = await rpc.engine_getPayloadV7(Bytes.FromHexString(payloadId));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(undecided.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(decided.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(interleaved?.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(later.BlockHash));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.False);
            Assert.That(fcu.Data.PayloadId, Is.Null);
            Assert.That(built.ErrorCode, Is.EqualTo(MergeErrorCodes.UnknownPayload));
        }
    }

    [Test]
    public void ForkchoiceUpdatedHandler_keeps_the_three_argument_contract()
    {
        Type contract = typeof(IForkchoiceUpdatedHandler);
        System.Reflection.MethodInfo? handle = contract.GetMethod(nameof(IForkchoiceUpdatedHandler.Handle), [typeof(ForkchoiceStateV1), typeof(PayloadAttributes), typeof(int)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handle, Is.Not.Null);
            Assert.That(handle?.ReturnType, Is.EqualTo(typeof(Task<ResultWrapper<ForkchoiceUpdatedV1Result>>)));
            Assert.That(contract.GetMethods(), Has.Length.EqualTo(1));
            Assert.That(contract.GetProperties(), Is.Empty);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_applies_the_forkchoice_and_starts_the_build_once()
    {
        PayloadPreparationCounter preparations = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<IPayloadPreparationService>((_, inner) =>
            {
                preparations.Inner = inner;
                return preparations;
            }));
        int forkchoiceUpdates = 0;
        chain.BlockTree.OnForkChoiceUpdated += (_, _) => forkchoiceUpdates++;
        int startedBefore = preparations.Started;
        Hash256 head = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> result = await chain.EngineRpcModule.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.PayloadId, Is.Not.Null);
            Assert.That(forkchoiceUpdates, Is.EqualTo(1));
            Assert.That(preparations.Started - startedBefore, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_starts_no_build_when_the_head_inputs_are_retained_during_the_call()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        InclusionCheckInterceptor inclusionChecks = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState,
            configure: builder => builder.AddDecorator<IInclusionChecks>((_, inner) =>
            {
                inclusionChecks.Inner = inner;
                return inclusionChecks;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        ForkchoiceStateV1 forkchoice = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);

        ResultWrapper<PayloadStatusV2> decided = await NewPayloadV6(rpc, payload, [], []);
        TaskCompletionSource checkReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource checkRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);
        inclusionChecks.BeforeCheck = () =>
        {
            checkReached.SetResult();
            return checkRelease.Task;
        };
        TimeSpan waitBound = TimeSpan.FromSeconds(5);
        Task<ResultWrapper<PayloadStatusV2>> sameHead = NewPayloadV6(rpc, payload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        bool retainedDuringCall = false;
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: payload.Timestamp + 1, slotNumber: 2);
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu;
        ResultWrapper<PayloadStatusV2> undecided;
        try
        {
            await checkReached.Task.WaitAsync(waitBound);
            chain.BlockTree.OnForkChoiceUpdated += (_, _) =>
            {
                headState.PrunedBlock = payload.BlockHash;
                checkRelease.TrySetResult();
                retainedDuringCall = sameHead.Wait(waitBound);
            };
            fcu = await rpc.engine_forkchoiceUpdatedV5(forkchoice, attributes);
            undecided = await sameHead.WaitAsync(waitBound);
        }
        finally
        {
            checkRelease.TrySetResult();
        }
        string payloadId = attributes.GetPayloadId(chain.BlockTree.FindHeader(payload.BlockHash)!);
        ResultWrapper<GetPayloadV7Result?> built = await rpc.engine_getPayloadV7(Bytes.FromHexString(payloadId));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decided.Data.InclusionListSatisfied, Is.True);
            Assert.That(retainedDuringCall, Is.True);
            Assert.That(undecided.Data.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(fcu.Data.PayloadId, Is.Null);
            Assert.That(HeadVerdict(fcu), Is.Null);
            Assert.That(built.ErrorCode, Is.EqualTo(MergeErrorCodes.UnknownPayload));
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_simulates_no_build_while_the_head_verdict_is_undecidable()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        PayloadPreparationCounter preparations = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState,
            new MergeConfig { TerminalTotalDifficulty = "0", SimulateBlockProduction = true },
            builder => builder.AddDecorator<IPayloadPreparationService>((_, inner) =>
            {
                preparations.Inner = inner;
                return preparations;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        ForkchoiceStateV1 forkchoice = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);

        await NewPayloadV6(rpc, payload, [], []);
        headState.PrunedBlock = payload.BlockHash;
        await NewPayloadV6(rpc, payload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        int startedBefore = preparations.Started;
        ResultWrapper<ForkchoiceUpdatedV2Result> whileUndecidable = await rpc.engine_forkchoiceUpdatedV5(forkchoice);
        int startedWhileUndecidable = preparations.Started - startedBefore;
        headState.PrunedBlock = null;
        ResultWrapper<ForkchoiceUpdatedV2Result> decided = await rpc.engine_forkchoiceUpdatedV5(forkchoice);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileUndecidable.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(startedWhileUndecidable, Is.Zero);
            Assert.That(decided.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(decided), Is.False);
            Assert.That(preparations.Started - startedBefore, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_logs_the_three_argument_handler_once([Values] bool wrappedForReprocessing)
    {
        TestLogger logger = new() { IsWarn = false, IsInfo = false, IsDebug = false, IsTrace = false };
        ILogManager logManager = new OneLoggerLogManager(new ILogger(logger));
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder
                .AddSingleton(logManager)
                .AddDecorator<IForkchoiceUpdatedHandler>((ctx, inner) =>
                {
                    ThreeArgumentForkchoiceUpdatedHandler legacyHandler = new(inner);
                    return wrappedForReprocessing
                        ? new ReprocessingForkchoiceUpdatedHandler(legacyHandler, ctx.Resolve<IBlockTree>(), ctx.Resolve<IStateReader>(),
                            ctx.Resolve<IBlockProcessingQueue>(), ctx.Resolve<IReceiptConfig>(), logManager)
                        : legacyHandler;
                }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 head = chain.BlockTree.HeadHash;
        ForkchoiceStateV1 forkchoice = new(head, head, head);

        ResultWrapper<ForkchoiceUpdatedV2Result> first = await rpc.engine_forkchoiceUpdatedV5(forkchoice);
        ResultWrapper<ForkchoiceUpdatedV2Result> second = await rpc.engine_forkchoiceUpdatedV5(forkchoice);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(second.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(logger.GetSnapshot().Where(static entry => entry.Contains(nameof(ThreeArgumentForkchoiceUpdatedHandler))),
                Has.Exactly(1).Items);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_rejects_a_three_argument_handler_without_applying_or_building()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        PayloadPreparationCounter preparations = new();
        ThreeArgumentForkchoiceUpdatedHandler legacyHandler = null!;
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState,
            new MergeConfig { TerminalTotalDifficulty = "0", SimulateBlockProduction = true },
            builder => builder
                .AddDecorator<IPayloadPreparationService>((_, inner) =>
                {
                    preparations.Inner = inner;
                    return preparations;
                })
                .AddDecorator<IForkchoiceUpdatedHandler>((_, inner) => legacyHandler = new ThreeArgumentForkchoiceUpdatedHandler(inner)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        PayloadAttributes initialAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []);
        ResultWrapper<ForkchoiceUpdatedV1Result> initialForkchoice = await legacyHandler.Handle(
            new ForkchoiceStateV1(parent, Keccak.Zero, parent), initialAttributes, EngineApiVersions.Fcu.V5);
        Assert.That(initialForkchoice.Data.PayloadId, Is.Not.Null, initialForkchoice.Result.Error);
        ExecutionPayloadV4 payload = (await rpc.engine_getPayloadV7(Bytes.FromHexString(initialForkchoice.Data.PayloadId!))).Data!.ExecutionPayload;
        ForkchoiceStateV1 forkchoice = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: payload.Timestamp + 1, slotNumber: 2);

        await NewPayloadV6(rpc, payload, [], []);
        headState.PrunedBlock = payload.BlockHash;
        await NewPayloadV6(rpc, payload, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        int forkchoiceUpdates = 0;
        chain.BlockTree.OnForkChoiceUpdated += (_, _) => forkchoiceUpdates++;
        int startedBefore = preparations.Started;
        ResultWrapper<ForkchoiceUpdatedV2Result> whileUndecidable = await rpc.engine_forkchoiceUpdatedV5(forkchoice, attributes);
        int startedWhileUndecidable = preparations.Started - startedBefore;
        headState.PrunedBlock = null;
        ResultWrapper<ForkchoiceUpdatedV2Result> whileDecidable = await rpc.engine_forkchoiceUpdatedV5(forkchoice, attributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(whileUndecidable.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(whileUndecidable.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(startedWhileUndecidable, Is.Zero);
            Assert.That(whileDecidable.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(whileDecidable.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(forkchoiceUpdates, Is.Zero);
            Assert.That(preparations.Started - startedBefore, Is.Zero);
        }
    }

    [TestCase(false, TestName = "ForkchoiceUpdatedV5_reports_the_verdict_of_a_valid_tip_past_many_later_verdicts")]
    [TestCase(true, TestName = "ForkchoiceUpdatedV5_reports_the_verdict_of_an_accepted_tip_past_many_later_verdicts")]
    public async Task ForkchoiceUpdatedV5_reports_the_verdict_of_a_live_tip_past_many_later_verdicts(bool undecidedAtFirst)
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        ExecutionPayloadV4 tip = await BuildEmptyPayload(rpc, parent);
        ExecutionPayloadV4 sibling = (await BuildBogotaPayload(rpc, parent, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], slotNumber: 2))).Data!.ExecutionPayload;
        ForkchoiceStateV1 forkchoice = new(tip.BlockHash, parent, parent);

        if (undecidedAtFirst) headState.PrunedBlock = tip.BlockHash;
        await NewPayloadV6(rpc, tip, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        headState.PrunedBlock = null;
        ResultWrapper<ForkchoiceUpdatedV2Result> first = await rpc.engine_forkchoiceUpdatedV5(forkchoice);
        sibling.ExecutionRequests = [];
        for (int i = 0; i < 2100; i++)
        {
            sibling.PrevRandao = Keccak.Compute(((ulong)i).ToBigEndianByteArray());
            sibling.BlockHash = sibling.TryGetBlock().Data!.CalculateHash();
            ResultWrapper<PayloadStatusV2> later = await NewPayloadV6(rpc, sibling, [], []);
            Assert.That(later.Data.InclusionListSatisfied, Is.True, later.Data.ValidationError);
        }
        ResultWrapper<ForkchoiceUpdatedV2Result> second = await rpc.engine_forkchoiceUpdatedV5(forkchoice);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HeadVerdict(first), Is.False);
            Assert.That(second.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(second), Is.False);
        }
    }

    [Test]
    public async Task NewPayloadV6_releases_retained_inclusion_inputs_once_a_resubmission_gets_a_verdict()
    {
        HeadStateInterceptorWithSeparateLists headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadStateWithSeparateLists(headState);
        EngineRpcModule rpc = (EngineRpcModule)chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildEmptyPayload(rpc, chain.BlockTree.HeadHash);
        byte[][] censoringList = [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())];

        headState.PrunedBlock = payload.BlockHash;
        await NewPayloadV6(rpc, payload, [], censoringList);
        InclusionInputRetention.Inputs? retainedWithoutVerdict = rpc.RetainedInclusionInputs.Lookup(payload.BlockHash).Retained;
        headState.PrunedBlock = null;
        ResultWrapper<PayloadStatusV2> resubmitted = await NewPayloadV6(rpc, payload, [], censoringList);
        Assert.That(retainedWithoutVerdict, Is.Not.Null);
        rpc.RetainedInclusionInputs.Decide(retainedWithoutVerdict!, true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resubmitted.Data.InclusionListSatisfied, Is.False);
            Assert.That(rpc.RetainedInclusionInputs.Lookup(payload.BlockHash).Verdict, Is.False);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_reports_no_verdict_for_a_head_newPayloadV6_never_checked()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        Hash256 head = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await chain.EngineRpcModule.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(head, head, head));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(HeadVerdict(fcu), Is.Null);
            Assert.That(new EthereumJsonSerializer().Serialize(fcu.Data), Does.Contain("\"inclusionListSatisfied\":null"));
        }
    }

    private static bool? HeadVerdict(ResultWrapper<ForkchoiceUpdatedV2Result> fcu)
    {
        Assert.That(fcu.Data.PayloadStatus, Is.TypeOf<PayloadStatusV2>());
        return ((PayloadStatusV2)fcu.Data.PayloadStatus).InclusionListSatisfied;
    }

    /// <summary>bogota.md engine_newPayloadV6 point 2.1: one list per committee position, each within its byte cap
    /// before deduplication, and no empty entry; point 2.2: at most MAX_OMISSION_CLAIMS claims. Each is paired with an
    /// arm at the bound, so a method rejecting everything cannot pass.</summary>
    public static IEnumerable<TestCaseData> InclusionListBounds
    {
        get
        {
            static TestCaseData Case(string name, byte[][][] inclusionLists, int claims, bool invalid) =>
                new(inclusionLists, claims, invalid) { TestName = name };
            byte[] full = new byte[Eip7805Constants.MaxBytesPerInclusionList];
            byte[] half = new byte[Eip7805Constants.MaxBytesPerInclusionList / 2];

            yield return Case("Every position's list at its byte cap is valid", [.. Enumerable.Repeat<byte[][]>([full], Eip7805Constants.InclusionListCommitteeSize)], 0, false);
            yield return Case("A list one byte over its cap is invalid", AtPositions([full], [[.. full, 0]]), 0, true);
            yield return Case("A duplicate counts toward the cap before deduplication", AtPositions([half, half, [0]]), 0, true);
            yield return Case("A duplicate within the cap is valid", AtPositions([half, half]), 0, false);
            yield return Case("Two-byte entries filling every position are valid",
                [.. Enumerable.Repeat<byte[][]>([.. Enumerable.Range(0, Eip7805Constants.MaxBytesPerInclusionList / 2).Select(i => new[] { (byte)(i >> 8), (byte)i })], Eip7805Constants.InclusionListCommitteeSize)], 0, false);
            yield return Case("Fifteen lists are invalid", [.. Enumerable.Repeat<byte[][]>([], Eip7805Constants.InclusionListCommitteeSize - 1)], 0, true);
            yield return Case("Seventeen lists are invalid", [.. Enumerable.Repeat<byte[][]>([], Eip7805Constants.InclusionListCommitteeSize + 1)], 0, true);
            yield return Case("An empty entry is invalid", AtPositions([Array.Empty<byte>()]), 0, true);
            yield return Case("Claims at MAX_OMISSION_CLAIMS are valid", AtPositions(), Eip8369Constants.MaxOmissionClaims, false);
            yield return Case("Claims over MAX_OMISSION_CLAIMS are invalid", AtPositions(), Eip8369Constants.MaxOmissionClaims + 1, true);
        }
    }

    [TestCaseSource(nameof(InclusionListBounds))]
    public async Task NewPayloadV6_bounds_inclusion_lists_and_claims(byte[][][] inclusionLists, int claims, bool invalid)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        ExecutionPayloadV4 payload = await BuildEmptyPayload(chain.EngineRpcModule, chain.BlockTree.HeadHash);

        ResultWrapper<PayloadStatusV2> result = await chain.EngineRpcModule.engine_newPayloadV6(
            payload, [], Keccak.Zero, [], inclusionLists, [.. Enumerable.Repeat(new OmissionClaim(Keccak.Zero, 0), claims)]);

        Assert.That(result.ErrorCode, Is.EqualTo(invalid ? ErrorCodes.InvalidParams : ErrorCodes.None), result.Result.Error);
    }

    [TestCaseSource(nameof(InclusionListBounds))]
    public async Task ForkchoiceUpdatedV5_bounds_inclusion_lists(byte[][][] inclusionLists, int claims, bool invalid)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        Hash256 head = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> result = await chain.EngineRpcModule.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildBogotaPayloadAttributesWithSeparateLists(inclusionLists));

        // Payload attributes carry no claims, so only the list arms apply.
        Assert.That(result.ErrorCode, Is.EqualTo(invalid && claims == 0 ? MergeErrorCodes.InvalidPayloadAttributes : ErrorCodes.None), result.Result.Error);
    }

    /// <summary>bogota.md engine_newPayloadV6 point 2.2: a claim must match <c>OmissionClaimV1</c> on the wire, its index a
    /// canonical <c>QUANTITY</c> (common.md), while an index above the payload's transaction count is well formed and
    /// only clamped by EIP-7805.</summary>
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0xffffffffffffffff"}""", false, TestName = "Claim at the largest uint64 index is well formed")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0x10000000000000000"}""", true, TestName = "Claim index overflowing uint64 is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000"}""", true, TestName = "Claim without an index is invalid params")]
    [TestCase("""{"evaluationIndex":"0x0"}""", true, TestName = "Claim without a hash is invalid params")]
    [TestCase("""{"transactionHash":"0x00","evaluationIndex":"0x0"}""", true, TestName = "Claim with a short hash is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0x0"}""", false, TestName = "Claim at index zero is well formed")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0xAbC"}""", false, TestName = "Claim index in either hex case is well formed")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0x01"}""", true, TestName = "Claim index with a leading zero is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0x00"}""", true, TestName = "Claim index zero with a leading zero is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"0x"}""", true, TestName = "Claim index without digits is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":"1"}""", true, TestName = "Claim index without 0x is invalid params")]
    [TestCase("""{"transactionHash":"0x0000000000000000000000000000000000000000000000000000000000000000","evaluationIndex":1}""", true, TestName = "Claim index as a JSON number is invalid params")]
    public async Task NewPayloadV6_rejects_a_malformed_claim(string claim, bool invalid)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        ExecutionPayloadV4 payload = await BuildEmptyPayload(chain.EngineRpcModule, chain.BlockTree.HeadHash);

        string response = await RpcTest.TestSerializedRequest(chain.EngineRpcModule, nameof(IEngineRpcModule.engine_newPayloadV6),
            payload, Array.Empty<string>(), Keccak.Zero, Array.Empty<string>(), AtPositions(), JsonDocument.Parse($"[{claim}]").RootElement);

        Assert.That(response, invalid ? Does.Contain($"\"code\":{ErrorCodes.InvalidParams}") : Does.Contain("\"status\":\"VALID\""));
    }

    [Test]
    public async Task NewPayloadV5_is_unsupported_at_Bogota_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, chain.BlockTree.HeadHash, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));

        // At and after Bogota, engine_newPayloadV5 must be rejected with -38005.
        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV5(
            payloadResult.Data!.ExecutionPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
        }
    }

    // The witness wrapper delegates to a newPayload version, so rejecting V5 would leave it without an
    // entry point unless it gains its own V6.
    [Test]
    public async Task NewPayloadWithWitnessV6_supersedes_V5_at_Bogota_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, chain.BlockTree.HeadHash, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));
        ExecutionPayloadV4 executionPayload = payloadResult.Data!.ExecutionPayload;
        byte[][]? executionRequests = payloadResult.Data!.ExecutionRequests;

        using ResultWrapper<NewPayloadWithWitnessV1Result> v5 = await rpc.engine_newPayloadWithWitnessV5(
            executionPayload, [], Keccak.Zero, executionRequests);
        using ResultWrapper<NewPayloadWithWitnessV1Result> v6 = await rpc.engine_newPayloadWithWitnessV6(
            executionPayload, [], Keccak.Zero, executionRequests, AtPositions(), []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(v5.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(v5.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(v6.Result.ResultType, Is.EqualTo(ResultType.Success), v6.Result.Error);
            Assert.That(v6.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(v6.Data.LatestValidHash, Is.EqualTo(executionPayload.BlockHash));
        }
    }

    [Test]
    public async Task NewPayloadV6_is_unsupported_before_Bogota_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block genesis = chain.BlockFinder.FindGenesisBlock()!;

        PayloadAttributes attrs = CreateAmsterdamPayloadAttributes(genesis.Header);
        ForkchoiceStateV1 fcuState = new(genesis.Hash!, genesis.Hash!, genesis.Hash!);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await rpc.engine_forkchoiceUpdatedV4(fcuState, attrs);
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        // Before Bogota, engine_newPayloadV6 must be rejected with -38005, ahead of any parameter check.
        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(
            payloadResult.Data!.ExecutionPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, (byte[][][])[], []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
        }
    }

    // bogota.md: PayloadAttributesV5 appends inclusionLists unconditionally, so sixteen empty lists are how a
    // proposer says it has none — omitting the field leaves the attributes V4-shaped.
    [Test]
    public async Task ForkchoiceUpdatedV5_rejects_attributes_without_inclusion_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> missing = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: null!));
        ResultWrapper<ForkchoiceUpdatedV2Result> empty = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(missing.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
            Assert.That(empty.Result.ResultType, Is.EqualTo(ResultType.Success), empty.Result.Error);
            Assert.That(empty.Data.PayloadId, Is.Not.Null);
        }
    }

    [Test]
    public async Task Should_build_block_with_inclusion_list_transactions_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction tx = Build.A.Transaction
            .WithNonce(0)
            .WithMaxFeePerGas(10.GWei)
            .WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;
        byte[] txBytes = Rlp.Encode(tx);

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [txBytes]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadId, Is.Not.Null);
        }

        // Even the producer's EmptyBlock fast path carries the IL, so the first getPayload is populated.
        ResultWrapper<GetPayloadV7Result?> payloadResult = await rpc.engine_getPayloadV7(Bytes.FromHexString(fcu.Data.PayloadId!));
        Assert.That(payloadResult.Data, Is.Not.Null);
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.Transactions, Has.Length.EqualTo(1));
            Assert.That(payload.Transactions[0], Is.EqualTo(txBytes));
            Assert.That(payloadResult.Data.OmissionClaims, Is.Empty);
        }

        // The block-as-built must round-trip through newPayloadV6 with the same lists.
        ResultWrapper<PayloadStatusV2> verify = await NewPayloadV6(rpc, payload, [], [txBytes]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify.Result.ResultType, Is.EqualTo(ResultType.Success), verify.Result.Error);
            Assert.That(verify.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(verify.Data.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task NewPayloadV6_resubmitting_canonical_block_requires_state([Values] bool statePruned)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, releaseSpec: Eip8369Prototype.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction tx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] inclusionList = [Rlp.Encode(tx)];

        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, startingHead, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: inclusionList));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        ResultWrapper<PayloadStatusV2> first = await NewPayloadV6(rpc, payload, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(first.Data.InclusionListSatisfied, Is.True);
        }

        // Promote to canonical head, then re-submit the same payload and lists.
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), payloadAttributes: null);
        if (statePruned) pruned[payload.BlockHash] = 0;

        // Execution validity is only reused while the state that established it is available.
        ResultWrapper<PayloadStatusV2> resend = await NewPayloadV6(rpc, payload, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(statePruned ? PayloadStatus.Syncing : PayloadStatus.Valid));
            Assert.That(resend.Data.InclusionListSatisfied, statePruned ? Is.Null : Is.True, "a verdict is present exactly when execution is VALID");
        }
    }

    [Test]
    public async Task Should_build_block_including_reversed_nonce_inclusion_list_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Transaction tx0 = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction tx1 = Build.A.Transaction
            .WithNonce(1).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        // Reversed order (nonce 1 before nonce 0), split across two positions: a one-pass producer would skip
        // nonce 1 forever.
        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, chain.BlockTree.HeadHash,
            BuildBogotaPayloadAttributesWithSeparateLists(AtPositions([Rlp.Encode(tx1)], [Rlp.Encode(tx0)])));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        // Both IL txs must be produced, in ascending-nonce order.
        Assert.That(payload.Transactions, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.Transactions[0], Is.EqualTo(Rlp.Encode(tx0)));
            Assert.That(payload.Transactions[1], Is.EqualTo(Rlp.Encode(tx1)));
        }
    }

    [Test]
    public async Task Should_build_block_including_inclusion_list_transaction_funded_by_later_entry_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        (Transaction spend, Transaction fund) = BuildSpendFundedByLaterTransactionWithSeparateLists();
        byte[] spendBytes = Rlp.Encode(spend);
        byte[] fundBytes = Rlp.Encode(fund);
        byte[][] inclusionList = [spendBytes, fundBytes];

        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, chain.BlockTree.HeadHash,
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: inclusionList));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        Assert.That(payload.Transactions, Is.EqualTo(new[] { fundBytes, spendBytes }));

        ResultWrapper<PayloadStatusV2> verify = await NewPayloadV6(rpc, payload, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(verify.Data.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task Affordable_blob_follows_an_underpriced_nonce_only_when_the_inclusion_list_consumes_it_with_separate_lists([Values] bool withInclusionList)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddSingleton<ITxPoolConfig>(new TxPoolConfig { CurrentBlobBaseFeeRequired = false }));
        MempoolTransaction Blob(ulong nonce, ulong maxBlobFee) => Build.A.Transaction
            .WithShardBlobTxTypeAndFields(1, spec: Eip8369Prototype.Instance)
            .WithNonce(nonce).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithMaxFeePerBlobGas(maxBlobFee)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

        MempoolTransaction underpriced = Blob(0, 0);
        MempoolTransaction affordable = Blob(1, 1000);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TxPool.SubmitTx(underpriced, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(chain.TxPool.SubmitTx(affordable, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }
        Transaction listed = BuildInclusionListTransferWithSeparateLists();
        PayloadAttributes attributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: withInclusionList ? [Rlp.Encode(listed)] : []);
        chain.InclusionListTxSource!.Set(attributes.InclusionLists!, Eip8369Prototype.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: attributes);

        Assert.That(block!.Transactions.Select(static tx => tx.Hash), Is.EqualTo(withInclusionList ? new[] { listed.Hash, affordable.Hash } : Array.Empty<Hash256>()));
    }

    [Test]
    public async Task Should_build_block_including_inclusion_list_transaction_after_pool_fills_nonce_gap_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction tx0 = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction tx1 = Build.A.Transaction
            .WithNonce(1).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TxPool.SubmitTx(tx0, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(chain.TxPool.SubmitTx(tx1, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(tx1)]);
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { tx0.Hash, tx1.Hash }));
    }

    [Test]
    public async Task Should_not_offer_inclusion_list_transaction_again_while_its_sender_is_unchanged_with_separate_lists()
    {
        CountingTransactionPickerWithSeparateLists.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPickerWithSeparateLists(inner, counter)));

        Transaction unfunded = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(Build.A.PrivateKey.TestObject).TestObject;
        (Transaction spend, Transaction fund) = BuildSpendFundedByLaterTransactionWithSeparateLists();
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(unfunded), Rlp.Encode(spend), Rlp.Encode(fund)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionLists!, Eip8369Prototype.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { fund.Hash, spend.Hash }));
            Assert.That(counter.OffersPerBlock(unfunded.Hash!), Is.EqualTo(counter.OffersPerBlock(spend.Hash!)));
        }
    }

    [Test]
    public async Task Should_offer_inclusion_list_transaction_again_after_its_sender_changes_in_a_later_pass_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });

        PrivateKey spender = Build.A.PrivateKey.TestObject;
        Transaction spend = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(spender).TestObject;
        Transaction relay = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithValue(1.Ether).WithGasLimit(1_000_000)
            .WithTo(spender.Address).SignedAndResolved(TestItem.PrivateKeyE).TestObject;
        Transaction fund = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithValue(2.Ether).WithGasLimit(1_000_000)
            .WithTo(TestItem.AddressE).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(spend), Rlp.Encode(relay), Rlp.Encode(fund)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionLists!, Eip8369Prototype.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { fund.Hash, relay.Hash, spend.Hash }));
    }

    [Test]
    public async Task Should_offer_inclusion_list_transactions_again_when_the_improvement_timeout_stops_the_build_with_separate_lists()
    {
        CountingTransactionPickerWithSeparateLists.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPickerWithSeparateLists(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionListWithSeparateLists(chain);
        TimeSpan timeout = TimeSpan.FromMilliseconds(500);
        counter.OnNextOffer(() => Thread.Sleep(timeout * 4));

        using BlockImprovementContext context = new(null, chain.BlockProducer!, timeout, chain.BlockTree.Head!.Header, payloadAttributes,
            DateTimeOffset.UtcNow, UInt256.Zero, new SharedCancellationTokenSource(new CancellationTokenSource()));
        Block? block = await context.ImprovementTask;

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { first.Hash, second.Hash }));
    }

    [Test]
    public async Task Should_not_offer_inclusion_list_transactions_again_when_the_build_is_abandoned_with_separate_lists()
    {
        CountingTransactionPickerWithSeparateLists.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPickerWithSeparateLists(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionListWithSeparateLists(chain);
        using CancellationTokenSource round = new();
        counter.OnNextOffer(round.Cancel);

        using BlockImprovementContext context = new(null, chain.BlockProducer!, TimeSpan.FromMinutes(10), chain.BlockTree.Head!.Header, payloadAttributes,
            DateTimeOffset.UtcNow, UInt256.Zero, new SharedCancellationTokenSource(round));
        await context.ImprovementTask;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counter.OffersPerBlock(first.Hash!), Is.Not.Empty);
            Assert.That(counter.OffersPerBlock(second.Hash!), Is.Empty);
        }
    }

    [Test]
    public async Task Should_not_offer_inclusion_list_transactions_again_when_a_build_without_an_abandon_token_is_cancelled_with_separate_lists()
    {
        CountingTransactionPickerWithSeparateLists.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPickerWithSeparateLists(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionListWithSeparateLists(chain);
        using CancellationTokenSource cts = new();
        counter.OnNextOffer(cts.Cancel);

        await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes, cancellationToken: cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counter.OffersPerBlock(first.Hash!), Is.Not.Empty);
            Assert.That(counter.OffersPerBlock(second.Hash!), Is.Empty);
        }
    }

    private (Transaction First, Transaction Second, PayloadAttributes PayloadAttributes) SetTwoSenderInclusionListWithSeparateLists(MergeTestBlockchain chain)
    {
        Transaction first = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction second = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(first), Rlp.Encode(second)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionLists!, Eip8369Prototype.Instance);
        return (first, second, payloadAttributes);
    }

    private static (Transaction Spend, Transaction Fund) BuildSpendFundedByLaterTransactionWithSeparateLists()
    {
        Transaction spend = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyE).TestObject;
        Transaction fund = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithValue(1.Ether).WithGasLimit(1_000_000)
            .WithTo(TestItem.AddressE).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        return (spend, fund);
    }

    private sealed class CountingTransactionPickerWithSeparateLists(BlockProcessor.IBlockProductionTransactionPicker inner, CountingTransactionPickerWithSeparateLists.Counter counter)
        : BlockProcessor.IBlockProductionTransactionPicker
    {
        public sealed class Counter
        {
            private readonly ConcurrentDictionary<(int Block, Hash256 Tx), int> _offers = new();
            private Action? _onNextOffer;

            public void OnNextOffer(Action action) => _onNextOffer = action;

            public void Add(Block block, Hash256 tx)
            {
                Interlocked.Exchange(ref _onNextOffer, null)?.Invoke();
                _offers.AddOrUpdate((RuntimeHelpers.GetHashCode(block), tx), 1, static (_, count) => count + 1);
            }

            public Dictionary<int, int> OffersPerBlock(Hash256 tx) => _offers.Where(entry => entry.Key.Tx == tx).ToDictionary(static entry => entry.Key.Block, static entry => entry.Value);
        }

        public event EventHandler<BlockProcessor.AddingTxEventArgs>? AddingTransaction
        {
            add => inner.AddingTransaction += value;
            remove => inner.AddingTransaction -= value;
        }

        public BlockProcessor.AddingTxEventArgs CanAddTransaction(Block block, Transaction currentTx, IReadOnlySet<Transaction> transactionsInBlock,
            IReadOnlyStateProvider stateProvider, ulong cumulativeBlockExecutionGas, ulong cumulativeBlockStateGas)
        {
            if (currentTx.Hash is not null) counter.Add(block, currentTx.Hash);
            return inner.CanAddTransaction(block, currentTx, transactionsInBlock, stateProvider, cumulativeBlockExecutionGas, cumulativeBlockStateGas);
        }
    }

    public async Task Can_get_inclusion_list_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        Transaction tx1 = Build.A.Transaction
            .WithNonce(0)
            .WithMaxFeePerGas(10.GWei)
            .WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;

        Transaction tx2 = Build.A.Transaction
            .WithNonce(1)
            .WithMaxFeePerGas(15.GWei)
            .WithMaxPriorityFeePerGas(3.GWei)
            .WithTo(TestItem.AddressB)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;

        chain.TxPool.SubmitTx(tx1, TxHandlingOptions.PersistentBroadcast);
        chain.TxPool.SubmitTx(tx2, TxHandlingOptions.PersistentBroadcast);

        using InclusionListBytes inclusionList = (await rpc.engine_getInclusionListV1()).Data!;

        byte[] tx1Bytes = Rlp.Encode(tx1);
        byte[] tx2Bytes = Rlp.Encode(tx2);
        byte[][] inclusionListBytes = inclusionList.Select(b => b.AsSpan().ToArray()).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inclusionList, Is.Not.Null);
            Assert.That(inclusionList.Count, Is.EqualTo(2));
            Assert.That(inclusionListBytes, Does.Contain(tx1Bytes));
            Assert.That(inclusionListBytes, Does.Contain(tx2Bytes));
        }
    }

    // The consensus layer names the block the list is requested for, so the parameter has to reach the
    // handler: dispatched as a no-argument method the call answers -32602 and no list is ever built.
    [TestCase(false, TestName = "GetInclusionListV1_without_a_parent_block_hash_builds_on_the_head")]
    [TestCase(true, TestName = "GetInclusionListV1_accepts_the_parent_block_hash")]
    public async Task GetInclusionListV1_serves_both_request_shapes_with_separate_lists(bool withParentBlockHash)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance);
        object?[] parameters = withParentBlockHash ? [chain.BlockTree.HeadHash] : [];

        string response = await RpcTest.TestSerializedRequest(chain.EngineRpcModule,
            nameof(IEngineRpcModule.engine_getInclusionListV1), parameters);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response, Does.Contain("\"result\""));
            Assert.That(response, Does.Not.Contain("\"error\""));
        }
    }

    // The zero hash names no block, so it must fall back to the head rather than being looked up.
    [Test]
    public async Task GetInclusionListV1_treats_the_zero_parent_block_hash_as_unspecified_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance);

        ResultWrapper<InclusionListBytes> result =
            await chain.EngineRpcModule.engine_getInclusionListV1(Hash256.Zero);
        result.Data?.Dispose();

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
    }

    // A list built on a block this node does not have could not be appended to it.
    [Test]
    public async Task GetInclusionListV1_rejects_an_unknown_parent_block_hash_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance);

        ResultWrapper<InclusionListBytes> result =
            await chain.EngineRpcModule.engine_getInclusionListV1(TestItem.KeccakA);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task GetInclusionListV1_before_Bogota_is_unsupported_fork_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ResultWrapper<InclusionListBytes> result = await rpc.engine_getInclusionListV1();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
        }
    }

    // The fallback payload has to satisfy the inclusion list, but must not pay for a mempool selection.
    [Test]
    public async Task Empty_block_fallback_carries_the_inclusion_list_without_the_mempool_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction inclusionListTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction mempoolTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        Assert.That(chain.TxPool.SubmitTx(mempoolTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(inclusionListTx)]);
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes);

        Block? emptyBlock = await chain.BlockProducer!.BuildBlock(
            chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes, flags: IBlockProducer.Flags.PrepareEmptyBlock);

        Assert.That(emptyBlock!.Transactions.Select(t => t.Hash), Is.EqualTo(new[] { inclusionListTx.Hash }));
    }

    // A late payload id makes the consensus client propose the payload of its previous update, built for an older list.
    [Test]
    [CancelAfter(30000)]
    public async Task ForkchoiceUpdatedV5_returns_the_payload_id_before_the_inclusion_list_is_executed_with_separate_lists()
    {
        using ManualResetEventSlim inclusionListRelease = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<IInclusionListTxSource>((_, source) => new GatedInclusionListTxSourceWithSeparateLists(source, inclusionListRelease)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;
        Transaction inclusionListTx = BuildInclusionListTransferWithSeparateLists();
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [Rlp.Encode(inclusionListTx)]);

        try
        {
            ResultWrapper<ForkchoiceUpdatedV2Result> forkchoiceUpdated = await Task.Run(() => rpc.engine_forkchoiceUpdatedV5(
                new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes)).WaitAsync(TimeSpan.FromSeconds(5));

            Task<ResultWrapper<GetPayloadV7Result?>> getPayload = rpc.engine_getPayloadV7(Bytes.FromHexString(forkchoiceUpdated.Data.PayloadId!));
            bool waitedForBuild = !getPayload.IsCompleted;
            inclusionListRelease.Set();
            ExecutionPayloadV4 payload = (await getPayload).Data!.ExecutionPayload;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(waitedForBuild, Is.True);
                Assert.That(payload.TryGetTransactions().Data!.Select(t => t.Hash), Does.Contain(inclusionListTx.Hash));
            }
        }
        finally
        {
            inclusionListRelease.Set();
        }
    }

    private sealed class GatedInclusionListTxSourceWithSeparateLists(IInclusionListTxSource inner, ManualResetEventSlim release) : IInclusionListTxSource
    {
        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
        {
            release.Wait();
            return inner.GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource);
        }

        public bool SupportsBlobs => inner.SupportsBlobs;

        public void Set(byte[][] inclusionListTransactions, IReleaseSpec spec) => inner.Set(inclusionListTransactions, spec);

        public void Set(byte[][][] inclusionLists, IReleaseSpec spec) => inner.Set(inclusionLists, spec);

        public IReadOnlySet<Hash256AsKey>? GetProfile2Candidates(PayloadAttributes? payloadAttributes) =>
            inner.GetProfile2Candidates(payloadAttributes);
    }

    // A canonical block this node ran is VALID, and its inclusion check is judged against its own state; once that
    // state is pruned below finality the check cannot be decided, so it is answered SYNCING. A block this node never
    // ran is answered SYNCING rather than re-executed, and no check is run.
    [TestCase(true, false, PayloadStatus.Valid)]
    [TestCase(true, true, PayloadStatus.Syncing)]
    [TestCase(false, false, PayloadStatus.Syncing)]
    public async Task NewPayloadV6_checks_inclusion_behind_head_against_its_own_state(
        bool runHere, bool statePruned, string expected)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, releaseSpec: Eip8369Prototype.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayloadV4 first = await BuildAndInsertEmptyBlockWithSeparateLists(chain, chain.BlockTree.HeadHash, slot: 2);
        ExecutionPayloadV4 second = await BuildAndInsertEmptyBlockWithSeparateLists(chain, first.BlockHash, slot: 3);
        ulong bestKnown = chain.BlockTree.BestKnownNumber;
        // What the pre-pivot header backfill leaves behind: on the main chain, never run by this node.
        if (!runHere) chain.BlockTree.GetInfo(first.BlockNumber, first.BlockHash).Info!.WasProcessed = false;
        if (statePruned) pruned[first.BlockHash] = 0;

        int processed = 0;
        chain.BranchProcessor.BlockProcessing += (_, _) => Interlocked.Increment(ref processed);
        ResultWrapper<PayloadStatusV2> resend = await NewPayloadV6(rpc, first, [], [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(expected),
                runHere ? "a block this node ran is answered from the tree" : "a block this node never ran is not answered from a state root");
            Assert.That(resend.Data.InclusionListSatisfied, expected == PayloadStatus.Valid ? Is.False : Is.Null);
            Assert.That(processed, Is.Zero, "a block on the node's own chain is not re-executed");
            Assert.That(chain.BlockTree.BestKnownNumber, Is.EqualTo(bestKnown));
            foreach (ExecutionPayloadV4 block in new[] { first, second })
            {
                Assert.That(chain.BlockTree.FindBlock(block.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"block {block.BlockNumber}");
            }
        }
    }

    /// <summary>
    /// The inclusion counterpart of <c>newPayloadV1_answers_valid_for_a_head_resent_while_its_re_execution_commits</c>:
    /// the resent head waits for its commit, and its inclusion check is judged against the restored state.
    /// </summary>
    [Test]
    public async Task NewPayloadV6_checks_inclusion_for_a_head_resent_while_its_re_execution_commits()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        CommitWaitProbe probe = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned,
            builder => builder.AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(NewPayloadHandler))),
            Eip8369Prototype.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesisHash = chain.BlockTree.HeadHash!;

        // Built and made head without finalizing it, so the head can move back below it.
        ResultWrapper<GetPayloadV7Result?> built = await BuildBogotaPayload(rpc, genesisHash,
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: Timestamper.UnixTime.Seconds + 2, slotNumber: 2), finalizedHash: Keccak.Zero);
        ExecutionPayloadV4 block = built.Data!.ExecutionPayload;
        byte[][] requests = built.Data!.ExecutionRequests!;
        Assert.That((await NewPayloadV6(rpc, block, requests, [])).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(block.BlockHash, Keccak.Zero, Keccak.Zero), payloadAttributes: null);

        // The Hive shape: the head moves back, the block's state is pruned, and the block is sent again and re-executed.
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(genesisHash, Keccak.Zero, Keccak.Zero), payloadAttributes: null);
        pruned[block.BlockHash] = 0;

        TaskCompletionSource commit = HoldCommit(chain, block.BlockHash);

        Assert.That((await NewPayloadV6(rpc, block, requests, [])).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        MoveHeadBeforeCommit(chain, block.BlockHash);

        // Release the commit once the re-send waits on it or answers.
        probe.Watch(block.BlockHash);
        Task<ResultWrapper<PayloadStatusV2>> resent = NewPayloadV6(rpc, block, requests, [Rlp.Encode(BuildInclusionListTransferWithSeparateLists())]);
        await Task.WhenAny(probe.WaitEntered.Task, resent, Task.Delay(TimeSpan.FromSeconds(20)));
        bool waitedForCommit = probe.WaitEntered.Task.IsCompleted;
        commit.SetResult();
        ResultWrapper<PayloadStatusV2> result = await resent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedForCommit, Is.True, "the re-send must wait for the head's committing re-execution");
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid),
                "the head's own re-execution is committing, so its execution validity is known");
            Assert.That(result.Data.InclusionListSatisfied, Is.False);
        }
    }

    // The check must judge the list on the dimensions execution recorded, not on the max(execution, state) the
    // header reduces them to. The two differ only above the EIP-7825 execution cap: past it a transaction reserves
    // the cap on the execution dimension but its whole gas on the state one, so an entry that fits both dimensions
    // reads as unappendable against the max, and real censorship goes unreported. After cache loss, bounds still
    // prove some verdicts; an ambiguous check is forgotten rather than guessed, as recovering its exact answer needs
    // safe re-execution.
    [TestCase(50, false, InclusionListEntryWithSeparateLists.Boundary, false, TestName = "NewPayloadV6_checks_a_resent_block_on_the_recorded_gas_dimensions")]
    [TestCase(1, false, InclusionListEntryWithSeparateLists.Boundary, false, TestName = "NewPayloadV6_checks_a_resent_block_on_the_recorded_gas_dimensions_after_the_payload_cache_evicts_it")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Boundary, false, TestName = "NewPayloadV6_forgets_a_check_once_both_caches_lose_the_gas_dimensions")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Included, false, TestName = "NewPayloadV6_checks_an_included_list_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Boundary, true, TestName = "NewPayloadV6_forgets_a_check_of_an_omitted_list_for_the_head_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Included, true, TestName = "NewPayloadV6_checks_an_included_list_for_the_head_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Small, false, TestName = "NewPayloadV6_reports_censorship_proven_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.Small, true, TestName = "NewPayloadV6_reports_censorship_for_the_head_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.WrongNonce, false, TestName = "NewPayloadV6_checks_an_unappendable_list_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntryWithSeparateLists.WrongNonce, true, TestName = "NewPayloadV6_checks_an_unappendable_list_for_the_head_without_gas_dimensions")]
    public async Task NewPayloadV6_checks_a_resent_block_on_the_recorded_gas_dimensions(
        int newPayloadCacheSize, bool dimensionsLost, InclusionListEntryWithSeparateLists entry, bool resendHead)
    {
        // Genesis is raised to the production target so the block's remaining gas exceeds the execution cap;
        // the 4M default leaves no room for a transaction big enough to tell the two rules apart.
        const ulong gasLimit = 30_000_000UL;
        AccountReadCountingStateReaderWithSeparateLists accountReader = null!;
        using MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadCacheSize = newPayloadCacheSize },
            configurer: builder => builder
                .WithGenesisPostProcessor((genesis, _) => genesis.Header.GasLimit = gasLimit)
                // Every handler resolves its own decorated reader, so all share the first one's count.
                .AddDecorator<IStateReader>((_, reader) =>
                    accountReader ??= new AccountReadCountingStateReaderWithSeparateLists(reader, TestItem.AddressC)));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // A transaction of its own, so the block's execution dimension outgrows its state dimension.
        Transaction included = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] firstList = [Rlp.Encode(included)];

        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, chain.BlockTree.HeadHash,
            BuildBogotaPayloadAttributesWithSeparateLists(firstList, targetGasLimit: gasLimit, timestamp: Timestamper.UnixTime.Seconds + 2, slotNumber: 2));
        ExecutionPayloadV4 first = payloadResult.Data!.ExecutionPayload;

        await NewPayloadV6(rpc, first, payloadResult.Data!.ExecutionRequests, firstList);
        await BuildAndInsertEmptyBlockWithSeparateLists(chain, first.BlockHash, slot: 3, finalize: !resendHead);

        Block executed = chain.BlockTree.FindBlock(first.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!;
        Assert.That(executed.Header.GasUsedPerDimension, Is.Not.Null, "the dimensions must reach the block a check is handed");
        (ulong execution, ulong state) = executed.Header.GasUsedPerDimension!.Value;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(executed.Transactions, Has.Length.EqualTo(1));
            Assert.That(Math.Max(execution, state), Is.EqualTo(executed.GasUsed), "EIP-8037 reduces the dimensions to their maximum");
            Assert.That(execution, Is.GreaterThan(state), "the max must exceed the state dimension for the two rules to differ");
        }

        // Reserves the whole remaining state dimension, and only the execution cap on the execution dimension:
        // appendable on the recorded dimensions, over budget against max(execution, state).
        Transaction censored = Build.A.Transaction
            .WithNonce(entry == InclusionListEntryWithSeparateLists.WrongNonce ? 99UL : 0UL)
            .WithGasLimit(entry is InclusionListEntryWithSeparateLists.Small or InclusionListEntryWithSeparateLists.WrongNonce ? 100_000UL : gasLimit - state).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        if (entry == InclusionListEntryWithSeparateLists.Boundary)
            Assert.That(censored.GasLimit, Is.GreaterThan(gasLimit - execution), "the entry must not fit the max");

        // What a restart leaves behind: the payload cache is already past this block at size 1, and a header
        // read back from disk carries no dimensions.
        if (resendHead)
        {
            await rpc.engine_forkchoiceUpdatedV5(
                new ForkchoiceStateV1(first.BlockHash, first.BlockHash, first.BlockHash), payloadAttributes: null);
            Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(first.BlockHash), "the resend must target the current head");
        }

        if (dimensionsLost)
        {
            executed.Header.GasUsedPerDimension = null;
            chain.BlockTree.FindHeader(first.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!.GasUsedPerDimension = null;
        }

        accountReader.TrackedBlockHash = first.BlockHash;

        ResultWrapper<PayloadStatusV2> resend = await NewPayloadV6(rpc, first, [], entry == InclusionListEntryWithSeparateLists.Included ? firstList : [Rlp.Encode(censored)]);
        bool? verdict = resend.Data.InclusionListSatisfied;

        bool answerUnavailable = dimensionsLost && entry == InclusionListEntryWithSeparateLists.Boundary;
        bool expectedSatisfied = entry is InclusionListEntryWithSeparateLists.Included or InclusionListEntryWithSeparateLists.WrongNonce;
        using (Assert.EnterMultipleScope())
        {
            if (dimensionsLost && entry is InclusionListEntryWithSeparateLists.WrongNonce)
                Assert.That(accountReader.AccountReads, Is.EqualTo(1), "all gas-bound passes must share the sender account read");
            Assert.That(resend.Data.Status, Is.EqualTo(answerUnavailable ? PayloadStatus.Syncing : PayloadStatus.Valid));
            Assert.That(verdict, answerUnavailable ? Is.Null : Is.EqualTo(expectedSatisfied),
                answerUnavailable ? "without the dimensions the check must not be guessed"
                    : expectedSatisfied ? "the entry is included or cannot be appended"
                    : "the omitted entry fits the remaining gas dimensions");
            Assert.That(executed.Header.GasUsedPerDimension, dimensionsLost ? Is.Null : Is.Not.Null, "bounds must not alter the tree's header");
        }
    }

    /// <summary>Wraps the chain's <see cref="IStateReader"/> so one block's state can be made unreadable.</summary>
    /// <remarks>
    /// <see cref="Inner"/> is assigned once the chain is built, because the reader being wrapped is itself one
    /// of the chain's components; nothing reads state during the build.
    /// </remarks>
    private sealed class HeadStateInterceptorWithSeparateLists : IStateReader
    {
        public IStateReader Inner { get; set; } = null!;

        /// <summary>Block whose state must appear pruned, as it is once the block leaves the pruning window.</summary>
        public Hash256? PrunedBlock { get; set; }

        /// <summary>Block whose account reads must throw, as they do when a subtrie node is absent under a present root.</summary>
        public Hash256? MissingNodeBlock { get; set; }

        public bool HasStateForBlock(BlockHeader? baseBlock) => !Matches(baseBlock, PrunedBlock) && Inner.HasStateForBlock(baseBlock);

        public bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account) =>
            Matches(baseBlock, MissingNodeBlock)
                ? throw new MissingTrieNodeException("Node missing", null, TreePath.Empty, Keccak.Zero)
                : Inner.TryGetAccount(baseBlock, address, out account);

        public void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) =>
            Inner.GetStorage(baseBlock, address, in index, out value);

        public byte[]? GetCode(Hash256 codeHash) => Inner.GetCode(codeHash);

        public byte[]? GetCode(in ValueHash256 codeHash) => Inner.GetCode(in codeHash);

        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions = null, VisitingStats? diagnostics = null)
            where TCtx : struct, INodeContext<TCtx> => Inner.RunTreeVisitor(treeVisitor, baseBlock, visitingOptions, diagnostics);

        public void RunTreeVisitor<TCtx>(INodeRecordVisitor<TCtx> visitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions, VisitingStats? diagnostics)
            where TCtx : struct, INodeContext<TCtx> => Inner.RunTreeVisitor(visitor, baseBlock, visitingOptions, diagnostics);

        private static bool Matches(BlockHeader? header, Hash256? hash) => hash is not null && header?.Hash == hash;
    }

    /// <summary>Wraps the chain's <see cref="IInclusionChecks"/> so a call can be made while a check is pending.</summary>
    private sealed class InclusionCheckInterceptor : IInclusionChecks
    {
        public IInclusionChecks Inner { get; set; } = null!;

        /// <summary>Runs once, before the next check starts.</summary>
        public Func<Task>? BeforeCheck { get; set; }

        public async Task<bool?> CheckAsync(ExecutionPayload executionPayload, byte[][][] inclusionLists, OmissionClaim[] claims, CancellationToken cancellationToken)
        {
            if (BeforeCheck is { } beforeCheck)
            {
                BeforeCheck = null;
                await beforeCheck();
            }

            return await Inner.CheckAsync(executionPayload, inclusionLists, claims, cancellationToken);
        }
    }

    /// <summary>Wraps the chain's <see cref="IPayloadPreparationService"/> to count the builds it is asked to start.</summary>
    private sealed class PayloadPreparationCounter : IPayloadPreparationService
    {
        public IPayloadPreparationService Inner { get; set; } = null!;

        public int Started { get; private set; }

        public string? StartPreparingPayload(BlockHeader parentHeader, PayloadAttributes payloadAttributes)
        {
            Started++;
            return Inner.StartPreparingPayload(parentHeader, payloadAttributes);
        }

        public ValueTask<IBlockProductionContext?> GetPayload(string payloadId, bool skipCancel = false) => Inner.GetPayload(payloadId, skipCancel);

        public void CancelBlockProduction(string payloadId) => Inner.CancelBlockProduction(payloadId);
    }

    /// <summary>Hides <see cref="IForkchoiceUpdatedBuildHandler"/> of the chain's <see cref="IForkchoiceUpdatedHandler"/>.</summary>
    private sealed class ThreeArgumentForkchoiceUpdatedHandler(IForkchoiceUpdatedHandler inner) : IForkchoiceUpdatedHandler
    {
        public Task<ResultWrapper<ForkchoiceUpdatedV1Result>> Handle(ForkchoiceStateV1 forkchoiceState, PayloadAttributes? payloadAttributes, int fcuVersion)
            => inner.Handle(forkchoiceState, payloadAttributes, fcuVersion);
    }

    /// <summary>Builds a Bogota chain whose <see cref="NewPayloadHandler"/> reads state through <paramref name="headState"/>.</summary>
    private async Task<MergeTestBlockchain> CreateBlockchainWithHeadStateWithSeparateLists(HeadStateInterceptorWithSeparateLists headState,
        MergeConfig? mergeConfig = null, Action<ContainerBuilder>? configure = null)
    {
        MergeTestBlockchain chain = await CreateBlockchain(Eip8369Prototype.Instance, mergeConfig ?? new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder =>
            {
                builder.UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton<IStateReader>(headState));
                configure?.Invoke(builder);
            });
        headState.Inner = chain.StateReader;
        return chain;
    }

    /// <summary>Occupies the block processor so the payload sent next has to queue and its newPayload times out.</summary>
    /// <returns>The block that holds the processor until <paramref name="processingRelease"/> completes.</returns>
    internal static Block OccupyBlockProcessorWithSeparateLists(MergeTestBlockchain chain, Block parent, Task processingRelease)
    {
        using ManualResetEventSlim processingStarted = new(false);
        TestBranchProcessorInterceptor branchProcessor = (TestBranchProcessorInterceptor)chain.BranchProcessor;
        branchProcessor.ProcessingStarted = processingStarted;
        branchProcessor.ProcessingRelease = processingRelease;
        Block occupyBlock = Build.A.Block.WithNumber(parent.Number + 1).WithParent(parent)
            .WithNonce(0).WithDifficulty(0).WithStateRoot(parent.StateRoot!).TestObject;
        occupyBlock.Header.TotalDifficulty = parent.TotalDifficulty;
        try
        {
            _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(
                occupyBlock, ProcessingOptions.ForceProcessing | ProcessingOptions.DoNotUpdateHead));
            Assert.That(processingStarted.Wait(TimeSpan.FromSeconds(5)), Is.True, "the block processor was never occupied");
        }
        finally
        {
            // Later blocks must not signal an event disposed here while the chain is still processing.
            branchProcessor.ProcessingStarted = null;
        }

        return occupyBlock;
    }

    /// <summary>A transfer that fits an empty Bogota payload, so a list holding it is unsatisfied unless the block includes it.</summary>
    private static Transaction BuildInclusionListTransferWithSeparateLists() => Build.A.Transaction
        .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithGasLimit(100_000)
        .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

    [Test]
    public async Task Account_read_count_tracks_only_the_resend_execution_context_with_separate_lists()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        BlockHeader header = chain.BlockTree.Head!.Header;
        AccountReadCountingStateReaderWithSeparateLists reader = new(chain.StateReader, TestItem.AddressC)
        {
            TrackedBlockHash = header.Hash
        };
        TaskCompletionSource<(bool Exists, AccountStruct Account)> unrelatedRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            try
            {
                bool exists = reader.TryGetAccount(header, TestItem.AddressC, out AccountStruct account);
                unrelatedRead.SetResult((exists, account));
            }
            catch (Exception exception)
            {
                unrelatedRead.SetException(exception);
            }
        }, null);

        (bool exists, AccountStruct account) = await unrelatedRead.Task.WaitAsync(chain.CancellationToken);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.True);
            Assert.That(account.Balance, Is.GreaterThan(UInt256.Zero));
            Assert.That(reader.AccountReads, Is.Zero, "background reports are outside the payload resend");
        }

        bool resendExists = reader.TryGetAccount(header, TestItem.AddressC, out AccountStruct resendAccount);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resendExists, Is.True);
            Assert.That(resendAccount.Balance, Is.EqualTo(account.Balance));
            Assert.That(reader.AccountReads, Is.EqualTo(1), "the resend still charges its real account read");
        }
    }

    /// <summary>Entries exercising known and ambiguous compliance after gas-dimension cache loss.</summary>
    public enum InclusionListEntryWithSeparateLists { Boundary, Included, Small, WrongNonce }

    /// <summary>Counts a selected sender's account reads during one payload resend.</summary>
    private sealed class AccountReadCountingStateReaderWithSeparateLists(IStateReader inner, Address sender) : IStateReader
    {
        private int _accountReads;
        private readonly AsyncLocal<Hash256?> _trackedBlockHash = new();
        public Hash256? TrackedBlockHash
        {
            get => _trackedBlockHash.Value;
            set => _trackedBlockHash.Value = value;
        }
        public int AccountReads => Volatile.Read(ref _accountReads);

        public bool TryGetAccount(BlockHeader? baseBlock, Address address, out AccountStruct account)
        {
            if (TrackedBlockHash is { } hash && baseBlock?.Hash == hash && address == sender)
                Interlocked.Increment(ref _accountReads);
            return inner.TryGetAccount(baseBlock, address, out account);
        }

        public bool HasStateForBlock(BlockHeader? baseBlock) => inner.HasStateForBlock(baseBlock);
        public void GetStorage(BlockHeader? baseBlock, Address address, in UInt256 index, out UInt256 value) =>
            inner.GetStorage(baseBlock, address, in index, out value);
        public byte[]? GetCode(Hash256 codeHash) => inner.GetCode(codeHash);
        public byte[]? GetCode(in ValueHash256 codeHash) => inner.GetCode(in codeHash);
        public void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions = null, VisitingStats? diagnostics = null)
            where TCtx : struct, INodeContext<TCtx> => inner.RunTreeVisitor(treeVisitor, baseBlock, visitingOptions, diagnostics);

        public void RunTreeVisitor<TCtx>(INodeRecordVisitor<TCtx> visitor, BlockHeader? baseBlock, VisitingOptions? visitingOptions, VisitingStats? diagnostics)
            where TCtx : struct, INodeContext<TCtx> => inner.RunTreeVisitor(visitor, baseBlock, visitingOptions, diagnostics);
    }

    /// <summary>Builds an empty block on <paramref name="parent"/>, inserts it and makes it the head.</summary>
    /// <remarks>
    /// A forkchoice update waits only a bounded time for its head's commit and then answers SYNCING without moving
    /// the head, so the parent and the new block are both awaited to their commit first.
    /// </remarks>
    private async Task<ExecutionPayloadV4> BuildAndInsertEmptyBlockWithSeparateLists(MergeTestBlockchain chain, Hash256 parent, ulong slot,
        bool finalize = true, Hash256? finalizedHash = null)
    {
        IEngineRpcModule rpc = chain.EngineRpcModule;
        await chain.WaitForCommitted(parent);
        ResultWrapper<GetPayloadV7Result?> payloadResult = await BuildBogotaPayload(rpc, parent,
            BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: [], timestamp: Timestamper.UnixTime.Seconds + slot, slotNumber: slot), finalizedHash ?? parent);
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        await NewPayloadV6(rpc, payload, payloadResult.Data!.ExecutionRequests, []);
        await chain.WaitForCommitted(payload.BlockHash);
        Hash256 checkpoint = finalize ? payload.BlockHash : finalizedHash ?? parent;
        ResultWrapper<ForkchoiceUpdatedV2Result> head = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, checkpoint, checkpoint), payloadAttributes: null);
        Assert.That(head.Data?.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid),
            $"block {payload.BlockHash} must become the head (error: {head.Result.Error ?? "none"})");
        return payload;
    }

    /// <summary>
    /// <see cref="BuildAndInsertEmptyBlockWithSeparateLists"/> makes its block the head and the finalized block when the block's commit
    /// lags behind its verdict for longer than a forkchoice update waits for it, and fails rather than returning with
    /// the head on the parent when its wait ends before that commit.
    /// </summary>
    /// <remarks>
    /// The forkchoice update's commit budget is cut to <see cref="CommitGatedBlockchainWithSeparateLists.CommitBudgetMs"/>, and the
    /// commit of the helper's block is held after its verdict. With <paramref name="waitReachesCommit"/> the hold ends
    /// when the helper awaits the block with <see cref="MergeTestBlockchain.WaitForCommitted"/>; without it that wait
    /// returns on the verdict while the hold outlasts the head update.
    /// A head update sent while the commit is held gets SYNCING once the budget runs out and leaves the head on the
    /// parent. Queuing the payload before its verdict also checks that the helper calls the gated wait when newPayload
    /// exhausts its processing budget before execution starts.
    /// </remarks>
    [Test]
    public async Task BuildAndInsertEmptyBlock_makes_its_block_the_head_when_its_commit_lags_its_verdict_with_separate_lists(
        [Values] bool waitReachesCommit, [Values] bool queueBeforeVerdict)
    {
        using CommitGatedBlockchainWithSeparateLists chain = (CommitGatedBlockchainWithSeparateLists)await new CommitGatedBlockchainWithSeparateLists(waitReachesCommit) { ParallelExecutionOverride = Parallel }
            .Build(new Nethermind.Specs.TestSingleReleaseSpecProvider(Eip8369Prototype.Instance));
        Block parent = chain.BlockTree.Head!;
        TaskCompletionSource processingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Hash256? helperBlock = null;
        bool? verdictWaitPending = null;
        try
        {
            if (queueBeforeVerdict) OccupyBlockProcessorWithSeparateLists(chain, parent, processingRelease.Task);
            chain.HoldCommitOf(parent.Header);
            if (waitReachesCommit)
            {
                helperBlock = (await RunHelper()).BlockHash;
            }
            else
            {
                // Starting the helper inside ThrowsAsync isolates its expected assertion from the test's result.
                AssertionException? failure = await Assert.ThrowsAsync<AssertionException>(RunHelper);
                Assert.That(failure!.Message, Does.Contain("must become the head"));
            }
        }
        finally
        {
            processingRelease.TrySetResult();
            chain.ReleaseCommit();
        }

        Hash256 held = chain.HeldBlock ?? throw new AssertionException("the helper's block never reached its verdict");
        await chain.WaitForCommitted(held);
        using (Assert.EnterMultipleScope())
        {
            if (queueBeforeVerdict)
            {
                Assert.That(verdictWaitPending, Is.True, "the gated wait must still be pending on the queued block's verdict");
            }
            if (waitReachesCommit)
            {
                Assert.That(helperBlock, Is.EqualTo(held), "the helper's block must be the one held");
                Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(held));
                Assert.That(chain.BlockTree.FinalizedHash, Is.EqualTo(held));
            }
            else
            {
                // What the helper's failure stands in for: the commit landed, and the head stayed on the parent.
                Assert.That(chain.BlockTree.HeadHash, Is.EqualTo(parent.Hash));
                Assert.That(chain.BlockTree.FinalizedHash, Is.Not.EqualTo(held));
            }
        }

        async Task<ExecutionPayloadV4> RunHelper()
        {
            Task<ExecutionPayloadV4> helper = BuildAndInsertEmptyBlockWithSeparateLists(chain, parent.Hash!, slot: 2);
            if (queueBeforeVerdict)
            {
                Task wait = await chain.WaitForCommitWait(helper);
                verdictWaitPending = !wait.IsCompleted;
                processingRelease.TrySetResult();
            }
            return await helper;
        }
    }

    /// <summary>
    /// A chain whose forkchoice update waits only briefly for its head's commit, and which can hold one block's
    /// commit after its verdict.
    /// </summary>
    /// <param name="waitReleasesCommit">
    /// Whether <see cref="WaitForCommitted"/> for the held block ends the hold and waits for the commit, or returns on
    /// the verdict while the hold lasts.
    /// </param>
    private sealed class CommitGatedBlockchainWithSeparateLists(bool waitReleasesCommit)
        : MergeTestBlockchain(new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = CommitBudgetMs })
    {
        /// <summary>The newPayload budget, and with it the forkchoice update's commit wait.</summary>
        public const int CommitBudgetMs = 250;

        private readonly ManualResetEventSlim _commitRelease = new();
        private readonly TaskCompletionSource _verdict = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<Task> _commitWaitStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ulong? _heldNumber;
        private Hash256? _heldParent;
        private Hash256? _requestedBlock;
        private Hash256? _heldBlock;

        /// <summary>The block whose commit was held, once its verdict was given.</summary>
        public Hash256? HeldBlock => Volatile.Read(ref _heldBlock);

        /// <summary>Reports the helper's wait task without hiding a helper failure behind the verdict wait.</summary>
        public async Task<Task> WaitForCommitWait(Task helper)
        {
            using AutoCancelTokenSource cts = CreateCancellationSource();
            if (await Task.WhenAny(helper, _commitWaitStarted.Task).WaitAsync(cts.Token) == helper)
            {
                await helper;
                Assert.Fail("the helper completed without waiting for its queued verdict");
            }
            return await _commitWaitStarted.Task;
        }

        /// <summary>Holds the next block's commit after its verdict.</summary>
        public void HoldCommitOf(BlockHeader parent)
        {
            _heldNumber = parent.Number + 1;
            _heldParent = parent.Hash;
            // Subscribed after the processing queue, so the verdict goes out before the hold.
            BranchProcessor.BlockExecuted += HoldAfterVerdict;
        }

        public void ReleaseCommit() => _commitRelease.Set();

        public override Task WaitForCommitted(Hash256 blockHash)
        {
            if (!_commitRelease.IsSet && _heldParent is { } parent && blockHash != parent)
            {
                Volatile.Write(ref _requestedBlock, blockHash);
                Task wait = WaitForHeldCommit(blockHash);
                _commitWaitStarted.TrySetResult(wait);
                return wait;
            }

            return base.WaitForCommitted(blockHash);
        }

        private async Task WaitForHeldCommit(Hash256 blockHash)
        {
            using AutoCancelTokenSource cts = CreateCancellationSource();
            await _verdict.Task.WaitAsync(cts.Token);
            if (!waitReleasesCommit) return;
            ReleaseCommit();
            await base.WaitForCommitted(blockHash);
        }

        private void HoldAfterVerdict(object? sender, BlockExecutedEventArgs e)
        {
            if (e.Block.Number != _heldNumber
                || (Volatile.Read(ref _requestedBlock) is { } requested && e.Block.Hash != requested)
                || Interlocked.CompareExchange(ref _heldBlock, e.Block.Hash, null) is not null) return;
            _verdict.TrySetResult();
            _commitRelease.Wait(TimeSpan.FromMilliseconds(TestTimeout));
        }

        public override void Dispose()
        {
            _verdict.TrySetCanceled();
            _commitWaitStarted.TrySetCanceled();
            ReleaseCommit();
            base.Dispose();
        }
    }

    /// <summary>
    /// A block that runs EIP-8360 TCREATE twice at one address and then pays the wiped account is accepted by a
    /// second node in the fixture's execution mode, and its witness re-executes statelessly to the same state root.
    /// </summary>
    [Test]
    public virtual async Task Eip8360_tcreate_block_validates_on_another_node_and_from_its_witness_with_separate_lists()
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Eip8369Prototype.Instance) { IsEip8360Enabled = true };
        using MergeTestBlockchain producer = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        using MergeTestBlockchain validator = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });

        byte[] salt = new UInt256(8360).ToBigEndian();
        byte[] runtime = Prepare.EvmCode.PushData(42).PushData(0).Op(Instruction.MSTORE).Return(32, 0).Done;
        // Sends 2 of its endowment of 5 out and writes transient storage before deploying.
        byte[] init = Prepare.EvmCode.CallWithValue(TestItem.AddressB, 100_000, 2).Op(Instruction.POP).SSTORE(0, [7]).ForInitOf(runtime).Done;
        ulong nonce = producer.ReadOnlyState.GetNonce(TestItem.AddressA);
        Address factory = ContractAddress.From(TestItem.AddressA, nonce);
        Address tcreated = ContractAddress.FromTransientCreate(factory, salt, init);
        byte[] factoryCode = Prepare.EvmCode
            .TCreate(init, salt, 5).PushData(0).Op(Instruction.SSTORE)
            .PushData(32).PushData(0).PushData(0).PushData(0).PushData(0).PushData(tcreated).PushData(200_000)
            .Op(Instruction.CALL).Op(Instruction.POP)
            .PushData(0).Op(Instruction.MLOAD).PushData(1).Op(Instruction.SSTORE)
            .STOP().Done;
        Transaction[] txs =
        [
            Build.A.Transaction.WithNonce(nonce).WithCode(Prepare.EvmCode.ForInitOf(factoryCode).Done).WithGasLimit(800_000)
                .SignedAndResolved(producer.EthereumEcdsa, TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(nonce + 1).WithTo(factory).WithValue(5).WithGasLimit(900_000)
                .SignedAndResolved(producer.EthereumEcdsa, TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(nonce + 2).WithTo(factory).WithValue(5).WithGasLimit(900_000)
                .SignedAndResolved(producer.EthereumEcdsa, TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(nonce + 3).WithTo(tcreated).WithValue(1).WithGasLimit(900_000)
                .SignedAndResolved(producer.EthereumEcdsa, TestItem.PrivateKeyA).TestObject,
        ];
        foreach (Transaction tx in txs)
        {
            Assert.That(producer.TxPool.SubmitTx(tx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }

        Hash256 head = producer.BlockTree.HeadHash;
        Task improved = producer.WaitForImprovedBlock(head, minTransactions: txs.Length);
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await producer.EngineRpcModule.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []));
        Assert.That(fcu.Result.ResultType, Is.EqualTo(ResultType.Success), fcu.Result.Error);
        await improved;
        ResultWrapper<GetPayloadV7Result?> payload = await producer.EngineRpcModule.engine_getPayloadV7(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 executionPayload = payload.Data!.ExecutionPayload;
        Assert.That(executionPayload.Transactions, Has.Length.EqualTo(txs.Length));

        BlockHeader parent = validator.BlockTree.Head!.Header;
        ResultWrapper<NewPayloadWithWitnessV1Result> result = await validator.EngineRpcModule.engine_newPayloadWithWitnessV6(
            executionPayload, [], Keccak.Zero, payload.Data.ExecutionRequests, AtPositions(), []);
        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid), result.Data.ValidationError);

        Block suggested = executionPayload.TryGetBlock().Data!;
        StatelessBlockProcessingEnv stateless = new(result.Data.ExecutionWitness!, validator.SpecProvider, Always.Valid, LimboLogs.Instance);
        Hash256? statelessRoot;
        using (stateless.WorldState.BeginScope(parent))
        {
            (Block processed, _) = stateless.BlockProcessor.ProcessOne(suggested, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, validator.SpecProvider.GetSpec(suggested.Header));
            statelessRoot = processed.Header.StateRoot;
        }

        await validator.EngineRpcModule.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(executionPayload.BlockHash, executionPayload.BlockHash, executionPayload.BlockHash), null);
        BlockHeader block = validator.BlockTree.Head!.Header;
        validator.StateReader.GetStorage(block, factory, 0, out UInt256 lastTCreate);
        validator.StateReader.GetStorage(block, factory, 1, out UInt256 calledCode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(statelessRoot, Is.EqualTo(executionPayload.StateRoot), "the witness covers the end-of-transaction wipe");
            Assert.That(block.Hash, Is.EqualTo(executionPayload.BlockHash));
            Assert.That(lastTCreate, Is.EqualTo(new UInt256(tcreated.Bytes, isBigEndian: true)), "the second TCREATE in the block succeeds");
            Assert.That(calledCode, Is.EqualTo((UInt256)42));
            Assert.That(validator.StateReader.GetBalance(block, tcreated), Is.EqualTo((UInt256)7));
            Assert.That(validator.StateReader.GetNonce(block, tcreated), Is.Zero);
            Assert.That(validator.StateReader.GetCodeHash(block, tcreated), Is.EqualTo(Keccak.OfAnEmptyString.ValueHash256));
        }
    }

    /// <summary>Builds an empty Bogota payload on <paramref name="parent"/> without sending it back.</summary>
    private async Task<ExecutionPayloadV4> BuildEmptyPayload(IEngineRpcModule rpc, Hash256 parent) =>
        (await BuildBogotaPayload(rpc, parent, BuildBogotaPayloadAttributesWithSeparateLists(inclusionList: []))).Data!.ExecutionPayload;

    private static async Task<ResultWrapper<GetPayloadV7Result?>> BuildBogotaPayload(IEngineRpcModule rpc, Hash256 parent, PayloadAttributes attributes,
        Hash256? finalizedHash = null)
    {
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent, Keccak.Zero, finalizedHash ?? parent), attributes);
        Assert.That(fcu.Data?.PayloadId, Is.Not.Null, fcu.Result.Error);
        return await rpc.engine_getPayloadV7(Bytes.FromHexString(fcu.Data!.PayloadId!));
    }

    /// <summary>Sends <paramref name="payload"/> with <paramref name="inclusionList"/> packed into committee positions.</summary>
    private static Task<ResultWrapper<PayloadStatusV2>> NewPayloadV6(IEngineRpcModule rpc, ExecutionPayloadV4 payload, byte[][]? executionRequests,
        byte[][] inclusionList, OmissionClaim[]? claims = null) =>
        rpc.engine_newPayloadV6(payload, [], Keccak.Zero, executionRequests, Pack(inclusionList), claims ?? []);

    /// <summary>Runs the deferred inclusion check on <paramref name="payload"/> directly, its access list read from the
    /// store unless <paramref name="carried"/> is given.</summary>
    private static Task<bool?> Recheck(MergeTestBlockchain chain, ExecutionPayloadV4 payload, byte[][] inclusionList, ReadOnlyBlockAccessList? carried = null)
    {
        Block block = payload.TryGetBlock().Data!;
        block.BlockAccessList = carried;
        return chain.Container.Resolve<ISeparateInclusionListsEvaluator>()
            .EvaluateAsync(block, InclusionListDecoder.DecodeLists(Pack(inclusionList)), [], CancellationToken.None);
    }

    private PayloadAttributes BuildBogotaPayloadAttributesWithSeparateLists(byte[][] inclusionList, ulong targetGasLimit = 30_000_000UL, ulong? timestamp = null, ulong slotNumber = 1) =>
        BuildBogotaPayloadAttributesWithSeparateLists(Pack(inclusionList), targetGasLimit, timestamp, slotNumber);

    private PayloadAttributes BuildBogotaPayloadAttributesWithSeparateLists(byte[][][]? inclusionLists, ulong targetGasLimit = 30_000_000UL, ulong? timestamp = null, ulong slotNumber = 1) => new()
    {
        Timestamp = timestamp ?? Timestamper.UnixTime.Seconds,
        PrevRandao = Keccak.Zero,
        SuggestedFeeRecipient = TestItem.AddressC,
        Withdrawals = [],
        ParentBeaconBlockRoot = Keccak.Zero,
        SlotNumber = slotNumber,
        // V4 attributes require TargetGasLimit.
        TargetGasLimit = targetGasLimit,
        InclusionLists = inclusionLists,
    };

    /// <summary>One list per committee position: <paramref name="inclusionList"/> packed in order, each position filled
    /// up to <c>MAX_TRANSACTIONS_BYTES_PER_INCLUSION_LIST</c> before the next.</summary>
    [return: NotNullIfNotNull(nameof(inclusionList))]
    private static byte[][][]? Pack(byte[][]? inclusionList)
    {
        if (inclusionList is null) return null;

        List<byte[]>[] positions = [.. Enumerable.Range(0, Eip7805Constants.InclusionListCommitteeSize).Select(static _ => new List<byte[]>())];
        int position = 0;
        long bytes = 0;
        foreach (byte[] transaction in inclusionList)
        {
            if (bytes + transaction.Length > Eip7805Constants.MaxBytesPerInclusionList && position < positions.Length - 1)
            {
                position++;
                bytes = 0;
            }
            bytes += transaction.Length;
            positions[position].Add(transaction);
        }
        return [.. positions.Select(static list => list.ToArray())];
    }

    /// <summary>One list per committee position: <paramref name="inclusionLists"/> from position 0, the rest empty.</summary>
    private static byte[][][] AtPositions(params byte[][][] inclusionLists) =>
        [.. inclusionLists, .. Enumerable.Repeat<byte[][]>([], Eip7805Constants.InclusionListCommitteeSize - inclusionLists.Length)];
}
