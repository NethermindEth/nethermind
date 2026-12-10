// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.BlockAccessLists;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Decoders;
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
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Threading;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Test.Threading;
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
    public void Inclusion_list_bal_view_skips_state_for_full_or_included_blocks([Values] bool fullBlock)
    {
        Transaction entry = BuildInclusionListTransfer();
        Block block = Build.A.Block.WithGasLimit(30_000_000).WithGasUsed(fullBlock ? 30_000_000UL : 0)
            .WithTransactions(fullBlock ? [] : [entry]).WithInclusionListTransactions([entry]).TestObject;
        IReadOnlyStateProvider committed = Substitute.For<IReadOnlyStateProvider>();
        IReadOnlyStateProvider parent = Substitute.For<IReadOnlyStateProvider>();
        InclusionListCommittedState state = new(committed, (uint)block.Transactions.Length + 1,
            () => throw new AssertionException("The validator must not decode an unused BAL."), () => parent);

        bool satisfied = InclusionListValidator.IsSatisfied(block, state, Bogota.Instance, Substitute.For<ITxValidator>());

        Assert.That(satisfied, Is.True);
        committed.DidNotReceive().TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>());
        parent.DidNotReceive().TryGetAccount(Arg.Any<Address>(), out Arg.Any<AccountStruct>());
    }

    [Test]
    public void Inclusion_list_preserves_wire_alignment_after_skipping_entries([Values(2, 40)] int count, [Values] bool dropEntry)
    {
        Transaction[] entries = Enumerable.Range(0, count)
            .Select(i => Build.A.Transaction.WithNonce((ulong)i).WithGasLimit(50_000)
                .SignedAndResolved(i % 2 == 0 ? TestItem.PrivateKeyA : TestItem.PrivateKeyB).TestObject).ToArray();
        byte[][] valid = InclusionListDecoder.Encode(entries);
        byte[][] wire = dropEntry ? [valid[0], [0xff], .. valid[1..]] : valid;
        ExecutionPayloadV3 payload = ExecutionPayloadV3.Create(Build.A.Block.WithGasLimit(30_000_000).TestObject);
        payload.InclusionListTransactions = wire;
        Block block = payload.TryGetBlock().Data!;
        RecoverSignatures recovery = new(new EthereumEcdsa(TestBlockchainIds.ChainId), Substitute.For<ISpecProvider>(), LimboLogs.Instance);
        recovery.RecoverInclusionList(block, Bogota.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.EncodedInclusionListTransactions, Is.EqualTo(valid));
            if (!dropEntry) Assert.That(block.EncodedInclusionListTransactions, Is.SameAs(wire));
            Assert.That(block.InclusionListTransactions!.Select(tx => tx.SenderAddress), Is.EqualTo(entries.Select(tx => tx.SenderAddress)));
        }
    }

    [Test]
    public void Inclusion_list_committed_state_uses_latest_bal_values([Values(0U, 1U)] uint priorIndex, [Values] bool generated)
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
    public void Inclusion_list_committed_state_restores_storage([Values] bool priorChange, [Values] bool finalizationChanged)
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
    public void Inclusion_list_committed_state_reads_addresses_outside_the_bal()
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
    public void Inclusion_list_committed_state_preserves_empty_account_existence([Values] bool existed, [Values] bool finalizationCreatedBalance)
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
    public void Inclusion_list_committed_state_serves_empty_code_without_reading_state()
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
    public void Inclusion_list_committed_state_marks_missing_code_unavailable([Values] bool codeAvailable)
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
    public void Inclusion_list_committed_state_keeps_accounts_deleted_before_finalization_absent()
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
    public void Inclusion_list_committed_state_requires_parent_only_for_missing_prefix([Values] bool parentAvailable, [Values] bool finalizationChanged)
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
    public async Task Inclusion_list_recheck_needs_a_valid_bal_only_for_account_checks([Values] UnavailableBal reason, [Values] bool omittedEntry)
    {
        IBlockAccessListStore unavailable = Substitute.For<IBlockAccessListStore>();
        if (reason == UnavailableBal.Corrupt) unavailable.Get(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(_ => throw new RlpReaderException("Malformed BAL"));
        if (reason == UnavailableBal.Mismatched) unavailable.Get(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(new ReadOnlyBlockAccessList([], 0, Keccak.Zero));
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton(unavailable)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, 2);
        chain.BlockTree.FindBlock(payload.BlockHash, BlockTreeLookupOptions.None)!.BlockAccessList = reason == UnavailableBal.CarriedMismatch
            ? new ReadOnlyBlockAccessList([], 0, Keccak.Zero) : null;
        byte[][] list = omittedEntry ? [Rlp.Encode(BuildInclusionListTransfer())] : [];

        bool? result = chain.Container.Resolve<IInclusionListComplianceEvaluator>().TryEvaluate(payload.BlockHash, list);

        Assert.That(result, Is.EqualTo(omittedEntry ? (bool?)null : true));
    }

    public enum UnavailableBal { Missing, Corrupt, Mismatched, CarriedMismatch }

    [Test]
    public async Task NewPayloadV6_ignores_blob_entries_without_hiding_ordinary_omissions([Values] bool ordinaryOmitted)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent, Keccak.Zero, parent), BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> built = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        Assert.That(payload.Transactions, Is.Empty);
        Transaction blob = Build.A.Transaction.WithType(TxType.Blob).WithNonce(0).WithGasLimit(100_000)
            .WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithMaxFeePerBlobGas(1.GWei)
            .WithBlobVersionedHashes(1).WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] list = ordinaryOmitted
            ? [Rlp.Encode(blob), Rlp.Encode(BuildInclusionListTransfer())] : [Rlp.Encode(blob)];

        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(payload, [], Keccak.Zero, built.Data.ExecutionRequests, list);
        Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), payloadAttributes: null);
        bool? rechecked = chain.Container.Resolve<IInclusionListComplianceEvaluator>().TryEvaluate(payload.BlockHash, list);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.InclusionListSatisfied, Is.EqualTo(!ordinaryOmitted));
            Assert.That(rechecked, Is.EqualTo(!ordinaryOmitted));
        }
    }

    [Test]
    public async Task Inclusion_list_recheck_requires_executed_block([Values] bool executed)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, 2);
        chain.BlockTree.GetInfo(payload.BlockNumber, payload.BlockHash).Info!.WasProcessed = executed;

        bool? answer = chain.Container.Resolve<IInclusionListComplianceEvaluator>().TryEvaluate(payload.BlockHash,
            [Rlp.Encode(BuildInclusionListTransfer())]);

        Assert.That(answer, Is.EqualTo(executed ? false : (bool?)null));
    }

    [Test]
    public async Task NewPayloadV6_rechecks_changed_list_before_finalization([Values] FinalizationChange change)
    {
        Address sender = TestItem.PrivateKeyD.Address;
        byte[] ordinaryCode = [0x00];
        byte[] delegation = [.. Eip7702Constants.DelegationHeader, .. TestItem.AddressA.Bytes];
        bool funded = change is not (FinalizationChange.Funding or FinalizationChange.Withdrawal);
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" }, configurer: builder => builder
                .WithGenesisPostProcessor((_, state) =>
                {
                    state.CreateAccount(sender, funded ? 1.Ether : 0);
                    byte[] code = change == FinalizationChange.Code ? ordinaryCode
                        : change == FinalizationChange.Delegation ? delegation : [];
                    if (code.Length > 0) state.InsertCode(sender, ValueKeccak.Compute(code), code, Bogota.Instance);
                })
                .AddDecorator<IExecutionRequestsProcessor>((context, inner) => new FinalizationAccountChange(inner, (state, spec) =>
                {
                    switch (change)
                    {
                        case FinalizationChange.Funding:
                            state.AddToBalanceAndCreateIfNotExists(sender, 1.Ether, spec);
                            break;
                        case FinalizationChange.Debit:
                            state.SubtractFromBalance(sender, state.GetBalance(sender), spec, out _);
                            break;
                        case FinalizationChange.Nonce:
                            state.SetNonce(sender, 1);
                            break;
                        case FinalizationChange.Code:
                        case FinalizationChange.Delegation:
                            byte[] code = change == FinalizationChange.Code ? [] : ordinaryCode;
                            state.InsertCode(sender, ValueKeccak.Compute(code), code, spec);
                            break;
                    }
                })));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parent = chain.BlockTree.HeadHash;
        PayloadAttributes attributes = BuildBogotaPayloadAttributes([]);
        if (change == FinalizationChange.Withdrawal)
            attributes.Withdrawals = [Build.A.Withdrawal.WithRecipient(sender).WithAmount(1_000_000_000).TestObject];
        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(new(parent, Keccak.Zero, parent), attributes);
        ResultWrapper<GetPayloadV6Result?> built = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        ResultWrapper<PayloadStatusV2> initial = await rpc.engine_newPayloadV6(payload, [], Keccak.Zero, built.Data.ExecutionRequests, []);
        Assert.That(initial.Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(new(payload.BlockHash, payload.BlockHash, payload.BlockHash), null);
        Transaction omitted = Build.A.Transaction.WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithGasLimit(100_000).WithValue(0).WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyD).TestObject;
        byte[][] inclusionList = [Rlp.Encode(omitted)];

        ResultWrapper<PayloadStatusV2> resend = await rpc.engine_newPayloadV6(payload, [], Keccak.Zero, built.Data.ExecutionRequests, inclusionList);
        ResultWrapper<ForkchoiceUpdatedV2Result> forkchoice = await rpc.engine_forkchoiceUpdatedV5(new(payload.BlockHash, payload.BlockHash, payload.BlockHash), null);
        chain.BlockTree.FindBlock(payload.BlockHash, BlockTreeLookupOptions.None)!.BlockAccessList = null;
        bool? storedAnswer = chain.Container.Resolve<IInclusionListComplianceEvaluator>().TryEvaluate(payload.BlockHash, inclusionList);
        bool expected = change is FinalizationChange.Funding or FinalizationChange.Withdrawal or FinalizationChange.Code;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(resend.Data.InclusionListSatisfied, Is.EqualTo(expected));
            Assert.That(forkchoice.Data.PayloadStatus.InclusionListSatisfied, Is.EqualTo(expected));
            Assert.That(storedAnswer, Is.EqualTo(expected));
        }
    }

    public enum FinalizationChange { Funding, Debit, Nonce, Code, Delegation, Withdrawal }

    private sealed class FinalizationAccountChange(IExecutionRequestsProcessor inner, Action<IWorldState, IReleaseSpec> change) : IExecutionRequestsProcessor
    {
        public void ProcessExecutionRequests(Block block, IWorldState state, TxReceipt[] receipts, IReleaseSpec spec)
        {
            inner.ProcessExecutionRequests(block, state, receipts, spec);
            if (block.Number > 0) change(state, spec);
        }
    }

    [Test]
    public async Task Eip8141_payload_round_trips_its_dependency_proof_through_getPayloadV8_and_newPayloadV7()
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Amsterdam.Instance) { IsDependencyProofEnabled = true };
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 head = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await rpc.engine_forkchoiceUpdatedV4(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildAmsterdamPayloadAttributes());
        byte[] payloadId = Bytes.FromHexString(fcu.Data.PayloadId!);
        ResultWrapper<GetPayloadV6Result?> v6 = await rpc.engine_getPayloadV6(payloadId);
        ResultWrapper<GetPayloadV8Result?> v8 = await rpc.engine_getPayloadV8(payloadId);
        ExecutionPayloadV5 executionPayload = v8.Data!.ExecutionPayload;
        ResultWrapper<PayloadStatusV1> newPayload = await rpc.engine_newPayloadV7(
            executionPayload, [], Keccak.Zero, v8.Data.ExecutionRequests);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(v6.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
            Assert.That(executionPayload.DependencyProof, Is.EqualTo(Array.Empty<byte>()));
            Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid), newPayload.Data.ValidationError);
        }
    }

    /// <summary>execution-apis#1028: an oversized proof is INVALID on the bound of the handler active for the payload's fork,
    /// before it is hashed; an inactive handler's bound does not apply.</summary>
    [Test]
    public async Task NewPayloadV7_refuses_a_proof_past_the_active_handler_bound_before_hashing([Values] bool active)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Amsterdam.Instance) { IsDependencyProofEnabled = true };
        BoundedProofHandler handler = new(active);
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddSingleton<IDependencyProofHandler>(handler));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 head = chain.BlockTree.HeadHash;
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await rpc.engine_forkchoiceUpdatedV4(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildAmsterdamPayloadAttributes());
        ResultWrapper<GetPayloadV8Result?> built = await rpc.engine_getPayloadV8(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV5 payload = built.Data!.ExecutionPayload;
        payload.DependencyProof = new byte[handler.MaxBytes + 1];

        ResultWrapper<PayloadStatusV1> result = await rpc.engine_newPayloadV7(payload, [], Keccak.Zero, built.Data.ExecutionRequests);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Invalid));
            Assert.That(result.Data.ValidationError, active
                ? Does.Contain(BlockDependencyProof.TooLarge)
                : Does.Contain("Invalid block hash"));
        }
    }

    private sealed class BoundedProofHandler(bool active) : IDependencyProofHandler
    {
        public bool IsActive(IReleaseSpec spec) => active;
        public int MaxBytes => 64;
        public IDisposable? Attach(Block block, byte[]? proof, bool trusted) => null;
        public byte[] Build(Block block) => [];
    }

    [Test]
    public async Task GetPayloadBodiesV3_returns_the_dependency_proof_of_each_body([Values] bool byHash)
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Amsterdam.Instance) { IsDependencyProofEnabled = true };
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 head = chain.BlockTree.HeadHash;
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await rpc.engine_forkchoiceUpdatedV4(
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildAmsterdamPayloadAttributes());
        ResultWrapper<GetPayloadV8Result?> built = await rpc.engine_getPayloadV8(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV5 payload = built.Data!.ExecutionPayload;
        await rpc.engine_newPayloadV7(payload, [], Keccak.Zero, built.Data.ExecutionRequests);
        await rpc.engine_forkchoiceUpdatedV4(new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), null);
        IDependencyProofStore proofStore = chain.Container.Resolve<IDependencyProofStore>();
        // The block's own empty proof is a deferred write, which would shadow the direct insert below until it lands.
        chain.Container.Resolve<IDeferredBlockDataWriter>().Drain();

        proofStore.Insert(payload.BlockNumber, payload.BlockHash, [0x01, 0xab]);
        string[] stored = await StreamedDependencyProofs(rpc, byHash, [payload.BlockHash]);
        proofStore.Delete(payload.BlockNumber, payload.BlockHash);
        string[] derived = await StreamedDependencyProofs(rpc, byHash, [payload.BlockHash]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored, Is.EqualTo(new[] { "\"0x01ab\"" }));
            Assert.That(derived, Is.EqualTo(new[] { "\"0x\"" }), "the empty proof the header commits to needs no storing");
        }
    }

    [Test]
    public async Task GetPayloadBodiesV3_returns_null_dependency_proof_for_blocks_before_the_fork([Values] bool byHash)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance);
        ExecutionPayloadV4 payload = await AddNewBlockV6(chain.EngineRpcModule, chain, 1);

        Assert.That(await StreamedDependencyProofs(chain.EngineRpcModule, byHash, [payload.BlockHash]), Is.EqualTo(new[] { "null" }));
    }

    /// <summary>Returns the JSON text of each body's <c>dependencyProof</c> for blocks 1 onwards, or for <paramref name="hashes"/>.</summary>
    private static async Task<string[]> StreamedDependencyProofs(IEngineRpcModule rpc, bool byHash, Hash256[] hashes)
    {
        ResultWrapper<IReadOnlyList<ExecutionPayloadBodyV3Result?>> response = byHash
            ? await rpc.engine_getPayloadBodiesByHashV3(hashes)
            : await rpc.engine_getPayloadBodiesByRangeV3(1, (ulong)hashes.Length);
        return JsonNode.Parse(await AssertStreamedJsonMatchesSerializer((PayloadBodiesV3DirectResponse)response.Data))!.AsArray()
            .Select(static b => b!.AsObject().TryGetPropertyValue("dependencyProof", out JsonNode? proof) ? proof?.ToJsonString() ?? "null" : "missing")
            .ToArray();
    }

    [Test]
    public async Task Should_process_block_as_expected_V7()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        PayloadAttributes payloadAttrs = BuildBogotaPayloadAttributes(inclusionList: []);
        ForkchoiceStateV1 fcuState = new(startingHead, Keccak.Zero, startingHead);

        ResultWrapper<ForkchoiceUpdatedV2Result> fcuResult = await rpc.engine_forkchoiceUpdatedV5(fcuState, payloadAttrs);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcuResult.Result.ResultType, Is.EqualTo(ResultType.Success), fcuResult.Result.Error);
            Assert.That(fcuResult.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcuResult.Data.PayloadId, Is.Not.Null);
        }

        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcuResult.Data.PayloadId!));
        Assert.That(payloadResult.Data, Is.Not.Null);
        ExecutionPayloadV4 executionPayload = payloadResult.Data!.ExecutionPayload;
        Assert.That(executionPayload.Transactions, Is.Empty);

        ResultWrapper<PayloadStatusV2> newPayload = await rpc.engine_newPayloadV6(
            executionPayload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: payloadResult.Data!.ExecutionRequests,
            inclusionListTransactions: []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newPayload.Result.ResultType, Is.EqualTo(ResultType.Success), newPayload.Result.Error);
            Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(newPayload.Data.InclusionListSatisfied, Is.True);
            Assert.That(newPayload.Data.LatestValidHash, Is.EqualTo(executionPayload.BlockHash));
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
            // execution-apis#609: FCU V5 reports the head's inclusion-list compliance retained from newPayloadV6.
            Assert.That(finalFcu.Data.PayloadStatus.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task NewPayloadV6_accepts_empty_hex_logs_bloom_of_log_less_block([Values] bool eip7668)
    {
        IReleaseSpec spec = eip7668 ? new OverridableReleaseSpec(Bogota.Instance) { IsEip7668Enabled = true } : Bogota.Instance;
        using MergeTestBlockchain chain = await CreateBlockchain(spec, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;
        ResultWrapper<ForkchoiceUpdatedV2Result> fcuResult = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcuResult.Data.PayloadId!));

        // Before EIP-7668 "0x" reads as the zero bloom, so the hash computed over 256 zero bytes still matches.
        JsonNode payloadJson = JsonNode.Parse(chain.JsonSerializer.Serialize(payloadResult.Data!.ExecutionPayload))!;
        payloadJson["logsBloom"] = "0x";
        ExecutionPayloadV4 executionPayload = chain.JsonSerializer.Deserialize<ExecutionPayloadV4>(payloadJson.ToJsonString())!;

        ResultWrapper<PayloadStatusV2> newPayload = await rpc.engine_newPayloadV6(
            executionPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, []);

        Assert.That(newPayload.Data.Status, Is.EqualTo(PayloadStatus.Valid), newPayload.Data.ValidationError);
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_reports_head_inclusion_list_unsatisfied()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 emptyPayload = payloadResult.Data!.ExecutionPayload;

        // Deliver the empty block with a censoring IL → newPayloadV6 retains inclusionListSatisfied=false.
        Transaction censoredTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithGasLimit(100_000)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        ResultWrapper<PayloadStatusV2> np = await rpc.engine_newPayloadV6(
            emptyPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, [Rlp.Encode(censoredTx)]);
        Assert.That(np.Data.InclusionListSatisfied, Is.False);

        // FCU V5 to that VALID head reports the retained compliance.
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(emptyPayload.BlockHash, startingHead, startingHead),
            payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.False);
        }
    }

    [Test]
    public async Task NewPayloadV6_should_report_unsatisfied_inclusion_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        // Let the engine compute the hashes so the test stays stable across unrelated changes.
        ResultWrapper<ForkchoiceUpdatedV2Result> baselineFcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> baselinePayload = await rpc.engine_getPayloadV6(Bytes.FromHexString(baselineFcu.Data.PayloadId!));
        ExecutionPayloadV4 emptyPayload = baselinePayload.Data!.ExecutionPayload;

        // Censored tx: a normal transfer that fits in the empty payload → IL unsatisfied.
        Transaction censoredTx = Build.A.Transaction
            .WithNonce(0)
            .WithMaxFeePerGas(10.GWei)
            .WithMaxPriorityFeePerGas(2.GWei)
            .WithGasLimit(100_000)
            .WithTo(TestItem.AddressA)
            .SignedAndResolved(TestItem.PrivateKeyB)
            .TestObject;
        byte[][] inclusionList = [Rlp.Encode(censoredTx)];

        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(
            emptyPayload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: baselinePayload.Data!.ExecutionRequests,
            inclusionListTransactions: inclusionList);

        // execution-apis#609: a censoring payload stays VALID and reports inclusionListSatisfied=false.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.InclusionListSatisfied, Is.False);
            Assert.That(result.Data.LatestValidHash, Is.EqualTo(emptyPayload.BlockHash));
        }
    }

    // Also pins that forkchoiceUpdatedV5 reports the answer for the latest list, whichever order they arrive in.
    [Test]
    public async Task NewPayloadV6_should_revalidate_same_block_against_new_inclusion_list([Values] bool censoringListLast)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 emptyPayload = payloadResult.Data!.ExecutionPayload;
        byte[][] censoringList = [Rlp.Encode(BuildInclusionListTransfer())];

        ResultWrapper<PayloadStatusV2> first = await rpc.engine_newPayloadV6(
            emptyPayload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: payloadResult.Data!.ExecutionRequests,
            inclusionListTransactions: censoringListLast ? [] : censoringList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(first.Data.InclusionListSatisfied, Is.EqualTo(censoringListLast));
        }

        // Same block hash, different IL: the cached VALID must not short-circuit the IL check.
        ResultWrapper<PayloadStatusV2> second = await rpc.engine_newPayloadV6(
            emptyPayload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: payloadResult.Data!.ExecutionRequests,
            inclusionListTransactions: censoringListLast ? censoringList : []);
        ResultWrapper<ForkchoiceUpdatedV2Result> toBlock = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(emptyPayload.BlockHash, startingHead, startingHead), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(second.Data.InclusionListSatisfied, Is.EqualTo(!censoringListLast));
            Assert.That(toBlock.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(toBlock.Data.PayloadStatus.InclusionListSatisfied, Is.EqualTo(!censoringListLast));
        }
    }

    [Test]
    public async Task NewPayloadV6_accepts_aggregate_inclusion_list_exceeding_single_member_cap()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        // The flattened aggregate can exceed the per-member cap; newPayloadV6 must not reject it.
        byte[] member = new byte[Eip7805Constants.MaxBytesPerInclusionList * 3 / 4];
        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(
            payloadResult.Data!.ExecutionPayload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: payloadResult.Data!.ExecutionRequests,
            inclusionListTransactions: [member, member]);

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success));
    }

    [Test]
    public async Task NewPayloadV6_accepts_an_aggregate_of_entry_dense_conforming_members()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        byte[][] aggregate = new byte[Eip7805Constants.MaxAggregateInclusionListBytes / 2][];
        for (int i = 0; i < aggregate.Length; i++) aggregate[i] = [(byte)(i >> 8), (byte)i];

        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(
            payloadResult.Data!.ExecutionPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, aggregate);

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
    }

    [Test]
    public async Task NewPayloadV6_bounds_aggregate_inclusion_list_bytes()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 emptyPayload = payloadResult.Data!.ExecutionPayload;

        // At the aggregate limit (IL_COMMITTEE_SIZE * MAX_BYTES_PER_INCLUSION_LIST): accepted.
        ResultWrapper<PayloadStatusV2> atLimit = await rpc.engine_newPayloadV6(
            emptyPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests,
            [new byte[Eip7805Constants.MaxAggregateInclusionListBytes]]);
        Assert.That(atLimit.Result.ResultType, Is.EqualTo(ResultType.Success), atLimit.Result.Error);

        // One byte over the limit: rejected before decode.
        ResultWrapper<PayloadStatusV2> overLimit = await rpc.engine_newPayloadV6(
            emptyPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests,
            [new byte[Eip7805Constants.MaxAggregateInclusionListBytes + 1]]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(overLimit.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(overLimit.Result.Error, Does.Contain("exceeds the maximum aggregate size"));
        }

        // Entry count is bounded independently of bytes — empty entries cost no bytes but still allocate.
        byte[][] tooManyEmpty = new byte[Eip7805Constants.MaxAggregateInclusionListTransactions + 1][];
        for (int i = 0; i < tooManyEmpty.Length; i++) tooManyEmpty[i] = [];
        ResultWrapper<PayloadStatusV2> tooManyEntries = await rpc.engine_newPayloadV6(
            emptyPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, tooManyEmpty);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tooManyEntries.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(tooManyEntries.Result.Error, Does.Contain("maximum number of transactions"));
        }
    }

    [Test]
    public async Task NewPayloadV5_is_unsupported_at_Bogota()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        // execution-apis#609: at/after Bogota, engine_newPayloadV5 must be rejected with -38005.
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
    public async Task NewPayloadWithWitnessV6_supersedes_V5_at_Bogota()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 executionPayload = payloadResult.Data!.ExecutionPayload;
        byte[][]? executionRequests = payloadResult.Data!.ExecutionRequests;

        using ResultWrapper<NewPayloadWithWitnessV1Result> v5 = await rpc.engine_newPayloadWithWitnessV5(
            executionPayload, [], Keccak.Zero, executionRequests);
        using ResultWrapper<NewPayloadWithWitnessV1Result> v6 = await rpc.engine_newPayloadWithWitnessV6(
            executionPayload, [], Keccak.Zero, executionRequests, []);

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
    public async Task NewPayloadV6_is_unsupported_before_Bogota()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Amsterdam.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block genesis = chain.BlockFinder.FindGenesisBlock()!;

        PayloadAttributes attrs = CreateAmsterdamPayloadAttributes(genesis.Header);
        ForkchoiceStateV1 fcuState = new(genesis.Hash!, genesis.Hash!, genesis.Hash!);
        ResultWrapper<ForkchoiceUpdatedV1Result> fcu = await rpc.engine_forkchoiceUpdatedV4(fcuState, attrs);
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));

        // execution-apis#609: before Bogota, engine_newPayloadV6 must be rejected with -38005.
        ResultWrapper<PayloadStatusV2> result = await rpc.engine_newPayloadV6(
            payloadResult.Data!.ExecutionPayload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, []);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(MergeErrorCodes.UnsupportedFork));
        }
    }

    // bogota.md: PayloadAttributesV5 appends inclusionListTransactions unconditionally, so an empty list is
    // how a proposer says it has none — omitting the field leaves the attributes V4-shaped.
    [Test]
    public async Task ForkchoiceUpdatedV5_rejects_attributes_without_an_inclusion_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        ResultWrapper<ForkchoiceUpdatedV2Result> missing = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: null!));
        ResultWrapper<ForkchoiceUpdatedV2Result> empty = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: []));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(missing.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(missing.ErrorCode, Is.EqualTo(MergeErrorCodes.InvalidPayloadAttributes));
            Assert.That(empty.Result.ResultType, Is.EqualTo(ResultType.Success), empty.Result.Error);
            Assert.That(empty.Data.PayloadId, Is.Not.Null);
        }
    }

    [Test]
    public async Task Should_build_block_with_inclusion_list_transactions()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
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
            BuildBogotaPayloadAttributes(inclusionList: [txBytes]));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadId, Is.Not.Null);
        }

        // Even the producer's EmptyBlock fast path carries the IL, so the first getPayload is populated.
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        Assert.That(payloadResult.Data, Is.Not.Null);
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(payload.Transactions, Has.Length.EqualTo(1));
            Assert.That(payload.Transactions[0], Is.EqualTo(txBytes));
        }

        // The block-as-built must round-trip through newPayloadV6 with the same IL.
        ResultWrapper<PayloadStatusV2> verify = await rpc.engine_newPayloadV6(
            payload,
            blobVersionedHashes: [],
            parentBeaconBlockRoot: Keccak.Zero,
            executionRequests: [],
            inclusionListTransactions: [txBytes]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify.Result.ResultType, Is.EqualTo(ResultType.Success), verify.Result.Error);
            Assert.That(verify.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(verify.Data.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task NewPayloadV6_resubmitting_canonical_block_with_same_inclusion_list_requires_state([Values] bool statePruned)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, releaseSpec: Bogota.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction tx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] inclusionList = [Rlp.Encode(tx)];

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: inclusionList));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        ResultWrapper<PayloadStatusV2> first = await rpc.engine_newPayloadV6(
            payload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(first.Data.InclusionListSatisfied, Is.True);
        }

        // Promote to canonical head, then re-submit the same (block, IL).
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), payloadAttributes: null);
        if (statePruned) pruned[payload.BlockHash] = 0;

        // A cached result can only be reused while the state that established compliance is available.
        ResultWrapper<PayloadStatusV2> resend = await rpc.engine_newPayloadV6(
            payload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(statePruned ? PayloadStatus.Syncing : PayloadStatus.Valid));
            if (!statePruned) Assert.That(resend.Data.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task Should_build_block_including_reversed_nonce_inclusion_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction tx0 = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction tx1 = Build.A.Transaction
            .WithNonce(1).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        // Reversed order (nonce 1 before nonce 0): a one-pass producer would skip nonce 1 forever.
        byte[][] inclusionList = [Rlp.Encode(tx1), Rlp.Encode(tx0)];

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: inclusionList));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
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
    public async Task Should_build_block_including_inclusion_list_transaction_funded_by_later_entry()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        (Transaction spend, Transaction fund) = BuildSpendFundedByLaterTransaction();
        byte[] spendBytes = Rlp.Encode(spend);
        byte[] fundBytes = Rlp.Encode(fund);
        byte[][] inclusionList = [spendBytes, fundBytes];

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead),
            BuildBogotaPayloadAttributes(inclusionList: inclusionList));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        Assert.That(payload.Transactions, Is.EqualTo(new[] { fundBytes, spendBytes }));

        ResultWrapper<PayloadStatusV2> verify = await rpc.engine_newPayloadV6(
            payload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, inclusionList);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verify.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(verify.Data.InclusionListSatisfied, Is.True);
        }
    }

    [Test]
    public async Task Affordable_blob_follows_an_underpriced_nonce_only_when_the_inclusion_list_consumes_it([Values] bool withInclusionList)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddSingleton<ITxPoolConfig>(new TxPoolConfig { CurrentBlobBaseFeeRequired = false }));
        MempoolTransaction Blob(ulong nonce, ulong maxBlobFee) => Build.A.Transaction
            .WithShardBlobTxTypeAndFields(1, spec: Bogota.Instance)
            .WithNonce(nonce).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithMaxFeePerBlobGas(maxBlobFee)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyB).MempoolTestObject;

        MempoolTransaction underpriced = Blob(0, 0);
        MempoolTransaction affordable = Blob(1, 1000);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(chain.TxPool.SubmitTx(underpriced, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
            Assert.That(chain.TxPool.SubmitTx(affordable, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));
        }
        Transaction listed = BuildInclusionListTransfer();
        PayloadAttributes attributes = BuildBogotaPayloadAttributes(inclusionList: withInclusionList ? [Rlp.Encode(listed)] : []);
        chain.InclusionListTxSource!.Set(attributes.InclusionListTransactions!, Bogota.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: attributes);

        Assert.That(block!.Transactions.Select(static tx => tx.Hash), Is.EqualTo(withInclusionList ? new[] { listed.Hash, affordable.Hash } : Array.Empty<Hash256>()));
    }

    [Test]
    public async Task Should_build_block_including_inclusion_list_transaction_after_pool_fills_nonce_gap()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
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

        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(tx1)]);
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { tx0.Hash, tx1.Hash }));
    }

    [Test]
    public async Task Should_not_offer_inclusion_list_transaction_again_while_its_sender_is_unchanged()
    {
        CountingTransactionPicker.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPicker(inner, counter)));

        Transaction unfunded = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(Build.A.PrivateKey.TestObject).TestObject;
        (Transaction spend, Transaction fund) = BuildSpendFundedByLaterTransaction();
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(unfunded), Rlp.Encode(spend), Rlp.Encode(fund)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionListTransactions!, Bogota.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { fund.Hash, spend.Hash }));
            Assert.That(counter.OffersPerBlock(unfunded.Hash!), Is.EqualTo(counter.OffersPerBlock(spend.Hash!)));
        }
    }

    [Test]
    public async Task Should_offer_inclusion_list_transaction_again_after_its_sender_changes_in_a_later_pass()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });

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
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(spend), Rlp.Encode(relay), Rlp.Encode(fund)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionListTransactions!, Bogota.Instance);

        Block? block = await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes);

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { fund.Hash, relay.Hash, spend.Hash }));
    }

    [Test]
    public async Task Should_offer_inclusion_list_transactions_again_when_the_improvement_timeout_stops_the_build()
    {
        CountingTransactionPicker.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPicker(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionList(chain);
        TimeSpan timeout = TimeSpan.FromMilliseconds(500);
        counter.OnNextOffer(() => Thread.Sleep(timeout * 4));

        using BlockImprovementContext context = new(null, chain.BlockProducer!, timeout, chain.BlockTree.Head!.Header, payloadAttributes,
            DateTimeOffset.UtcNow, UInt256.Zero, new SharedCancellationTokenSource(new CancellationTokenSource()));
        Block? block = await context.ImprovementTask;

        Assert.That(block!.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { first.Hash, second.Hash }));
    }

    [Test]
    public async Task Should_not_offer_inclusion_list_transactions_again_when_the_build_is_abandoned()
    {
        CountingTransactionPicker.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPicker(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionList(chain);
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
    public async Task Should_not_offer_inclusion_list_transactions_again_when_a_build_without_an_abandon_token_is_cancelled()
    {
        CountingTransactionPicker.Counter counter = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<BlockProcessor.IBlockProductionTransactionPicker>((_, inner) => new CountingTransactionPicker(inner, counter)));
        (Transaction first, Transaction second, PayloadAttributes payloadAttributes) = SetTwoSenderInclusionList(chain);
        using CancellationTokenSource cts = new();
        counter.OnNextOffer(cts.Cancel);

        await chain.BlockProducer!.BuildBlock(chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes, cancellationToken: cts.Token);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(counter.OffersPerBlock(first.Hash!), Is.Not.Empty);
            Assert.That(counter.OffersPerBlock(second.Hash!), Is.Empty);
        }
    }

    private (Transaction First, Transaction Second, PayloadAttributes PayloadAttributes) SetTwoSenderInclusionList(MergeTestBlockchain chain)
    {
        Transaction first = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction second = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(first), Rlp.Encode(second)]);
        chain.InclusionListTxSource!.Set(payloadAttributes.InclusionListTransactions!, Bogota.Instance);
        return (first, second, payloadAttributes);
    }

    private static (Transaction Spend, Transaction Fund) BuildSpendFundedByLaterTransaction()
    {
        Transaction spend = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyE).TestObject;
        Transaction fund = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithValue(1.Ether).WithGasLimit(1_000_000)
            .WithTo(TestItem.AddressE).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        return (spend, fund);
    }

    private sealed class CountingTransactionPicker(BlockProcessor.IBlockProductionTransactionPicker inner, CountingTransactionPicker.Counter counter)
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

    [Test]
    public async Task Can_get_inclusion_list()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance);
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
    public async Task GetInclusionListV1_serves_both_request_shapes(bool withParentBlockHash)
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance);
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
    public async Task GetInclusionListV1_treats_the_zero_parent_block_hash_as_unspecified()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance);

        ResultWrapper<InclusionListBytes> result =
            await chain.EngineRpcModule.engine_getInclusionListV1(Hash256.Zero);
        result.Data?.Dispose();

        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
    }

    // A list built on a block this node does not have could not be appended to it.
    [Test]
    public async Task GetInclusionListV1_rejects_an_unknown_parent_block_hash()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance);

        ResultWrapper<InclusionListBytes> result =
            await chain.EngineRpcModule.engine_getInclusionListV1(TestItem.KeccakA);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Failure));
            Assert.That(result.ErrorCode, Is.EqualTo(ErrorCodes.InvalidParams));
        }
    }

    [Test]
    public async Task GetInclusionListV1_before_Bogota_is_unsupported_fork()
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
    public async Task Empty_block_fallback_carries_the_inclusion_list_without_the_mempool()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" });
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;

        Transaction inclusionListTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction mempoolTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        Assert.That(chain.TxPool.SubmitTx(mempoolTx, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.Accepted));

        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(inclusionListTx)]);
        await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes);

        Block? emptyBlock = await chain.BlockProducer!.BuildBlock(
            chain.BlockTree.Head!.Header, payloadAttributes: payloadAttributes, flags: IBlockProducer.Flags.PrepareEmptyBlock);

        Assert.That(emptyBlock!.Transactions.Select(t => t.Hash), Is.EqualTo(new[] { inclusionListTx.Hash }));
    }

    // A late payload id makes the consensus client propose the payload of its previous update, built for an older list.
    [Test]
    [CancelAfter(30000)]
    public async Task ForkchoiceUpdatedV5_returns_the_payload_id_before_the_inclusion_list_is_executed()
    {
        using ManualResetEventSlim inclusionListRelease = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder => builder.AddDecorator<IInclusionListTxSource>((_, source) => new GatedInclusionListTxSource(source, inclusionListRelease)));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 startingHead = chain.BlockTree.HeadHash;
        Transaction inclusionListTx = BuildInclusionListTransfer();
        PayloadAttributes payloadAttributes = BuildBogotaPayloadAttributes(inclusionList: [Rlp.Encode(inclusionListTx)]);

        try
        {
            ResultWrapper<ForkchoiceUpdatedV2Result> forkchoiceUpdated = await Task.Run(() => rpc.engine_forkchoiceUpdatedV5(
                new ForkchoiceStateV1(startingHead, Keccak.Zero, startingHead), payloadAttributes)).WaitAsync(TimeSpan.FromSeconds(5));

            Task<ResultWrapper<GetPayloadV6Result?>> getPayload = rpc.engine_getPayloadV6(Bytes.FromHexString(forkchoiceUpdated.Data.PayloadId!));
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

    private sealed class GatedInclusionListTxSource(IInclusionListTxSource inner, ManualResetEventSlim release) : IInclusionListTxSource
    {
        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
        {
            release.Wait();
            return inner.GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource);
        }

        public bool SupportsBlobs => inner.SupportsBlobs;

        public void Set(byte[][] inclusionListTransactions, IReleaseSpec spec) => inner.Set(inclusionListTransactions, spec);
    }

    // bogota.md newPayloadV6 (2.1): a VALID response must carry a compliance answer. A canonical block this node ran
    // is answered from its own state; otherwise it is answered SYNCING rather than re-executed.
    [TestCase(true, false, PayloadStatus.Valid)]
    [TestCase(true, true, PayloadStatus.Syncing)]
    [TestCase(false, false, PayloadStatus.Syncing)]
    public async Task NewPayloadV6_answers_an_inclusion_list_behind_head_from_its_state_only_when_run_here(
        bool runHere, bool statePruned, string expected)
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned, releaseSpec: Bogota.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayloadV4 first = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, slot: 2);
        ExecutionPayloadV4 second = await BuildAndInsertEmptyBlock(chain, first.BlockHash, slot: 3);
        ulong bestKnown = chain.BlockTree.BestKnownNumber;
        // What the pre-pivot header backfill leaves behind: on the main chain, never run by this node.
        if (!runHere) chain.BlockTree.GetInfo(first.BlockNumber, first.BlockHash).Info!.WasProcessed = false;
        if (statePruned) pruned[first.BlockHash] = 0;

        // A different IL misses the (block, IL) cache, and the first block is now behind head.
        Transaction censoredTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        int processed = 0;
        chain.BranchProcessor.BlockProcessing += (_, _) => Interlocked.Increment(ref processed);
        ResultWrapper<PayloadStatusV2> resend = await rpc.engine_newPayloadV6(
            first, [], Keccak.Zero, [], [Rlp.Encode(censoredTx)]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(expected),
                runHere && !statePruned ? "a block this node ran is answered from its state" : "a block without its own state is not answered from a state root");
            if (expected == PayloadStatus.Valid) Assert.That(resend.Data.InclusionListSatisfied, Is.False);
            Assert.That(processed, Is.Zero, "a block on the node's own chain is not re-executed");
            Assert.That(chain.BlockTree.BestKnownNumber, Is.EqualTo(bestKnown));
            foreach (ExecutionPayloadV4 block in new[] { first, second })
            {
                Assert.That(chain.BlockTree.FindBlock(block.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded), Is.Not.Null, $"block {block.BlockNumber}");
            }
        }
    }

    /// <summary>
    /// The inclusion-list counterpart of <c>newPayloadV1_answers_valid_for_a_head_resent_while_its_re_execution_commits</c>:
    /// the resent head waits for its commit and has the new list judged against the restored state.
    /// </summary>
    [Test]
    public async Task NewPayloadV6_judges_an_inclusion_list_for_a_head_resent_while_its_re_execution_commits()
    {
        ConcurrentDictionary<Hash256, byte> pruned = new();
        CommitWaitProbe probe = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithPrunableState(pruned,
            builder => builder.AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(NewPayloadHandler))),
            Bogota.Instance);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesisHash = chain.BlockTree.HeadHash!;

        // Built and made head without finalizing it, so the head can move back below it.
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(genesisHash, Keccak.Zero, Keccak.Zero),
            BuildBogotaPayloadAttributes(inclusionList: [], timestamp: Timestamper.UnixTime.Seconds + 2, slotNumber: 2));
        ResultWrapper<GetPayloadV6Result?> built = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 block = built.Data!.ExecutionPayload;
        byte[][] requests = built.Data!.ExecutionRequests!;
        Assert.That((await rpc.engine_newPayloadV6(block, [], Keccak.Zero, requests, [])).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(block.BlockHash, Keccak.Zero, Keccak.Zero), payloadAttributes: null);

        // The Hive shape: the head moves back, the block's state is pruned, and the block is sent again and re-executed.
        await rpc.engine_forkchoiceUpdatedV5(new ForkchoiceStateV1(genesisHash, Keccak.Zero, Keccak.Zero), payloadAttributes: null);
        pruned[block.BlockHash] = 0;

        TaskCompletionSource commit = HoldCommit(chain, block.BlockHash);

        Assert.That((await rpc.engine_newPayloadV6(block, [], Keccak.Zero, requests, [])).Data.Status, Is.EqualTo(PayloadStatus.Valid));
        MoveHeadBeforeCommit(chain, block.BlockHash);

        // A different list misses the (block, IL) cache; release the commit once the re-send waits on it or answers.
        Transaction censoredTx = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        probe.Watch(block.BlockHash);
        Task<ResultWrapper<PayloadStatusV2>> resent = rpc.engine_newPayloadV6(block, [], Keccak.Zero, requests, [Rlp.Encode(censoredTx)]);
        await Task.WhenAny(probe.WaitEntered.Task, resent, Task.Delay(TimeSpan.FromSeconds(20)));
        bool waitedForCommit = probe.WaitEntered.Task.IsCompleted;
        commit.SetResult();
        ResultWrapper<PayloadStatusV2> result = await resent;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waitedForCommit, Is.True, "the re-send must wait for the head's committing re-execution");
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid),
                "the head's own re-execution is committing, so its list can be judged against the state it restores");
            Assert.That(result.Data.InclusionListSatisfied, Is.False);
        }
    }

    // bogota.md engine_forkchoiceUpdatedV5 (2.2): a VALID head is answered from the list retained when newPayloadV6
    // could not answer. stateReadThrows: a missing trie node while evaluating must not fail the update.
    [TestCase(PayloadStatus.Syncing, true, false, TestName = "ForkchoiceUpdatedV5_answers_a_satisfied_head_left_syncing_by_newPayloadV6")]
    [TestCase(PayloadStatus.Syncing, false, false, TestName = "ForkchoiceUpdatedV5_answers_an_unsatisfied_head_left_syncing_by_newPayloadV6")]
    [TestCase(PayloadStatus.Syncing, false, true, TestName = "ForkchoiceUpdatedV5_reports_null_when_the_retained_list_evaluation_throws")]
    [TestCase(PayloadStatus.Accepted, true, false, TestName = "ForkchoiceUpdatedV5_answers_a_satisfied_head_left_accepted_by_newPayloadV6")]
    [TestCase(PayloadStatus.Accepted, false, false, TestName = "ForkchoiceUpdatedV5_answers_an_unsatisfied_head_left_accepted_by_newPayloadV6")]
    [NonParallelizable]
    public async Task ForkchoiceUpdatedV5_answers_compliance_for_a_head_left_unanswered(
        string newPayloadStatus, bool satisfied, bool stateReadThrows)
    {
        HeadStateInterceptor headState = new();
        StatusOverridingNewPayloadHandler newPayloadHandler = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadState(headState,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = 100 },
            builder => builder.AddDecorator<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>((_, inner) =>
            {
                newPayloadHandler.Inner = inner;
                return newPayloadHandler;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block parent = chain.BlockTree.Head!;
        byte[][] inclusionList = [Rlp.Encode(BuildInclusionListTransfer())];

        // Build with the list only in the satisfied case; the other build censors it.
        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent.Hash!, Keccak.Zero, parent.Hash!),
            BuildBogotaPayloadAttributes(inclusionList: satisfied ? inclusionList : []));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;
        Assert.That(payload.Transactions, Has.Length.EqualTo(satisfied ? 1 : 0));

        // This node never answers ACCEPTED itself, so that status is forced on an otherwise processed payload.
        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestBranchProcessorInterceptor branchProcessor = (TestBranchProcessorInterceptor)chain.BranchProcessor;
        try
        {
            if (newPayloadStatus == PayloadStatus.Syncing)
            {
                OccupyBlockProcessor(chain, parent, releaseProcessing.Task);
            }
            else newPayloadHandler.Status = newPayloadStatus;

            ResultWrapper<PayloadStatusV2> newPayload = await rpc.engine_newPayloadV6(
                payload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, inclusionList);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(newPayload.Data.Status, Is.EqualTo(newPayloadStatus));
                Assert.That(newPayload.Data.InclusionListSatisfied, Is.Null);
            }
        }
        finally
        {
            releaseProcessing.TrySetResult();
            branchProcessor.ProcessingRelease = null;
            newPayloadHandler.Status = null;
        }
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(20));
        while (!chain.BlockTree.WasProcessed(payload.BlockNumber, payload.BlockHash))
        {
            await Task.Delay(20, cts.Token);
        }

        if (stateReadThrows) headState.MissingNodeBlock = payload.BlockHash;

        // Attributes are attached so a failed evaluation is seen to cost no block proposal.
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, parent.Hash!, parent.Hash!),
            BuildBogotaPayloadAttributes(inclusionList: [], timestamp: payload.Timestamp + 12, slotNumber: 2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Result.ResultType, Is.EqualTo(ResultType.Success), fcu.Result.Error);
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.EqualTo(stateReadThrows ? null : satisfied));
            Assert.That(fcu.Data.PayloadId, Is.Not.Null);
        }
    }

    // The inclusion list is a per-call parameter, not a property of the block, so the answer newPayloadV6
    // cached for one call must never stand in for a later call that supplied a different list.
    [TestCase(true, false, false, TestName = "ForkchoiceUpdatedV5_recomputes_a_resent_inclusion_list_once_the_head_state_is_readable")]
    [TestCase(false, false, null, TestName = "ForkchoiceUpdatedV5_reports_null_for_a_resent_inclusion_list_it_cannot_evaluate")]
    [TestCase(true, true, false, TestName = "ForkchoiceUpdatedV5_reports_censorship_proven_without_gas_dimensions")]
    public async Task ForkchoiceUpdatedV5_does_not_answer_a_resent_inclusion_list_from_the_previous_answer(
        bool stateHealed, bool dimensionsLost, bool? expected)
    {
        HeadStateInterceptor headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadState(headState,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadCacheSize = 0 });
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // An empty list is trivially satisfied, so this leaves inclusionListSatisfied=true cached for the head.
        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, slot: 2);

        await RetainInclusionListByPrunedResend(rpc, headState, payload, [Rlp.Encode(BuildInclusionListTransfer())]);
        if (!stateHealed) headState.PrunedBlock = payload.BlockHash;
        if (dimensionsLost)
        {
            Block executed = chain.BlockTree.FindBlock(payload.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!;
            Assert.That(executed.Header.GasUsedPerDimension, Is.Not.Null);
            executed.Header.GasUsedPerDimension = null;
            chain.BlockTree.FindHeader(payload.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!.GasUsedPerDimension = null;
            Assert.That(chain.StateReader.HasStateForBlock(executed.Header), Is.True,
                "readable state alone cannot recover EIP-8037 gas dimensions");
        }

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, payload.BlockHash, payload.BlockHash), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.EqualTo(expected));
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_retains_an_unresolved_branch_tip_across_unrelated_payloads()
    {
        HeadStateInterceptor headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadState(headState);
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 parentHash = chain.BlockTree.HeadHash;

        ExecutionPayloadV4 first = await BuildAndInsertEmptyBlock(chain, parentHash, slot: 2, finalize: false);
        await RetainInclusionListByPrunedResend(rpc, headState, first, [Rlp.Encode(BuildInclusionListTransfer())]);

        for (ulong slot = 3; slot < 21; slot++)
        {
            await BuildAndInsertEmptyBlock(chain, parentHash, slot, finalize: false);
        }

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(first.BlockHash, parentHash, parentHash), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.False);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_answers_a_parent_head_whose_child_was_validated(
        [Values] bool parentAnswered, [Values(PayloadStatus.Valid, PayloadStatus.Accepted, PayloadStatus.Syncing)] string childStatus)
    {
        HeadStateInterceptor headState = new();
        StatusOverridingNewPayloadHandler newPayloadHandler = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadState(headState, configure: builder => builder
            .AddDecorator<IAsyncHandler<ExecutionPayload, PayloadStatusV1>>((_, inner) =>
            {
                newPayloadHandler.Inner = inner;
                return newPayloadHandler;
            }));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Hash256 genesis = chain.BlockTree.HeadHash;

        ExecutionPayloadV4 parent = await BuildAndInsertEmptyBlock(chain, genesis, slot: 2, finalize: false, finalizedHash: genesis);
        ExecutionPayloadV4 child = await BuildAndInsertEmptyBlock(chain, parent.BlockHash, slot: 3, finalize: false, finalizedHash: genesis);
        byte[][] inclusionList = [Rlp.Encode(BuildInclusionListTransfer())];

        if (parentAnswered)
        {
            ResultWrapper<PayloadStatusV2> censored = await rpc.engine_newPayloadV6(parent, [], Keccak.Zero, [], inclusionList);
            Assert.That(censored.Data.InclusionListSatisfied, Is.False);
        }
        else
        {
            await RetainInclusionListByPrunedResend(rpc, headState, parent, inclusionList);
        }

        if (childStatus == PayloadStatus.Syncing)
        {
            await RetainInclusionListByPrunedResend(rpc, headState, child, inclusionList);
            ResultWrapper<ForkchoiceUpdatedV2Result> childFcu = await rpc.engine_forkchoiceUpdatedV5(
                new ForkchoiceStateV1(child.BlockHash, genesis, genesis), payloadAttributes: null);
            Assert.That(childFcu.Data.PayloadStatus.InclusionListSatisfied, Is.False);
        }
        else
        {
            newPayloadHandler.Status = childStatus == PayloadStatus.Accepted ? childStatus : null;
            ResultWrapper<PayloadStatusV2> childResend = await rpc.engine_newPayloadV6(child, [], Keccak.Zero, [], inclusionList);
            newPayloadHandler.Status = null;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(childResend.Data.Status, Is.EqualTo(childStatus));
                Assert.That(childResend.Data.InclusionListSatisfied, Is.EqualTo(childStatus == PayloadStatus.Valid ? false : null));
            }
        }

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent.BlockHash, genesis, genesis), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(fcu.Data.PayloadStatus.InclusionListSatisfied, Is.False);
        }
    }

    [Test]
    public async Task ForkchoiceUpdatedV5_prunes_earlier_syncing_lists_when_a_descendant_is_finalized()
    {
        HeadStateInterceptor headState = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithHeadState(headState);
        EngineRpcModule rpc = (EngineRpcModule)chain.EngineRpcModule;
        Hash256 genesis = chain.BlockTree.HeadHash;

        ExecutionPayloadV4 first = await BuildAndInsertEmptyBlock(chain, genesis, slot: 2, finalize: false, finalizedHash: genesis);
        ExecutionPayloadV4 second = await BuildAndInsertEmptyBlock(chain, first.BlockHash, slot: 3, finalize: false, finalizedHash: genesis);
        ExecutionPayloadV4 third = await BuildAndInsertEmptyBlock(chain, second.BlockHash, slot: 4, finalize: false, finalizedHash: genesis);
        ExecutionPayloadV4 sibling = await BuildAndInsertEmptyBlock(chain, second.BlockHash, slot: 5, finalize: false, finalizedHash: genesis);

        byte[][] inclusionList = [Rlp.Encode(BuildInclusionListTransfer())];
        await RetainInclusionListByPrunedResend(rpc, headState, first, inclusionList);
        await RetainInclusionListByPrunedResend(rpc, headState, second, inclusionList);
        ResultWrapper<PayloadStatusV2> thirdResend = await rpc.engine_newPayloadV6(third, [], Keccak.Zero, [], []);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(thirdResend.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(rpc.HasRetainedInclusionList(first.BlockHash), Is.True,
                "a VALID grandchild alone does not make the earlier SYNCING list disappear");
        }

        ResultWrapper<ForkchoiceUpdatedV2Result> syncingFcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(Keccak.Compute("unknown-head"), third.BlockHash, third.BlockHash), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncingFcu.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Syncing));
            Assert.That(rpc.HasRetainedInclusionList(first.BlockHash), Is.False,
                "a SYNCING forkchoice update must still prune blocks behind its finalized marker");
        }

        ResultWrapper<ForkchoiceUpdatedV2Result> finalizing = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(third.BlockHash, third.BlockHash, third.BlockHash), payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(finalizing.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(rpc.HasRetainedInclusionList(first.BlockHash), Is.False);
            Assert.That(rpc.HasRetainedInclusionList(second.BlockHash), Is.False);
            Assert.That(rpc.HasInclusionListAnswer(third.BlockHash), Is.True);
            Assert.That(rpc.HasInclusionListAnswer(sibling.BlockHash), Is.False);
        }
    }

    [Test]
    public async Task Inclusion_list_cache_keeps_accepted_tips_without_finality()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" });
        EngineRpcModule rpc = (EngineRpcModule)chain.EngineRpcModule;
        Hash256 first = Keccak.Compute(BitConverter.GetBytes(0));
        Hash256 newest = first;

        for (int i = 0; i < 300; i++)
        {
            newest = Keccak.Compute(BitConverter.GetBytes(i));
            rpc.SetRetainedInclusionList(newest, (ulong)i + 1, [new byte[1]], accepted: true);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.RetainedInclusionListCount, Is.EqualTo(300));
            Assert.That(rpc.HasRetainedInclusionList(first), Is.True);
            Assert.That(rpc.HasRetainedInclusionList(newest), Is.True);
        }
    }

    [Test]
    public async Task Inclusion_list_cache_limits_syncing_entries_without_evicting_accepted_tips()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" });
        EngineRpcModule rpc = (EngineRpcModule)chain.EngineRpcModule;
        Hash256 accepted = Keccak.Compute("accepted-tip");
        Hash256 oldestSyncing = Keccak.Compute(BitConverter.GetBytes(0));
        Hash256 newestSyncing = oldestSyncing;

        rpc.SetRetainedInclusionList(accepted, 1, [new byte[1]], accepted: true);
        for (int i = 0; i < 65; i++)
        {
            newestSyncing = Keccak.Compute(BitConverter.GetBytes(i));
            rpc.SetRetainedInclusionList(newestSyncing, 1, [new byte[1]], accepted: false);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.RetainedInclusionListCount, Is.EqualTo(65));
            Assert.That(rpc.HasRetainedInclusionList(accepted), Is.True);
            Assert.That(rpc.HasRetainedInclusionList(oldestSyncing), Is.False);
            Assert.That(rpc.HasRetainedInclusionList(newestSyncing), Is.True);
        }
    }

    [Test]
    public async Task Inclusion_list_cache_limits_answers_without_finality()
    {
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0" });
        EngineRpcModule rpc = (EngineRpcModule)chain.EngineRpcModule;
        Hash256 oldest = Keccak.Compute(BitConverter.GetBytes(0));
        Hash256 newest = oldest;

        for (int i = 0; i < 257; i++)
        {
            newest = Keccak.Compute(BitConverter.GetBytes(i));
            rpc.SetInclusionListAnswer(newest, (ulong)i + 1, answer: true);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rpc.HasInclusionListAnswer(oldest), Is.False);
            Assert.That(rpc.HasInclusionListAnswer(newest), Is.True);
        }
    }

    // A newPayloadV6 landing while forkchoiceUpdatedV5 evaluates the retained list wins: the answer being
    // computed is already stale, so publishing it would shadow the newer list on every later update.
    [Test]
    public async Task ForkchoiceUpdatedV5_does_not_publish_an_answer_for_a_list_superseded_while_it_was_evaluated()
    {
        HeadStateInterceptor headState = new();
        InterleavingEvaluator evaluator = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithInterleavingEvaluator(headState, evaluator);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, slot: 2);
        await RetainInclusionListByPrunedResend(rpc, headState, payload, [Rlp.Encode(BuildInclusionListTransfer())]);

        // A nonce the sender is past cannot be appended, so this list is satisfied where the censoring one is not.
        Transaction unappendableTx = Build.A.Transaction
            .WithNonce(99).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithGasLimit(100_000)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

        // Stand in for the concurrent call: retain the satisfied list after the forkchoice update has read the
        // censoring one but before it can publish an answer for it.
        evaluator.BeforeEvaluate = () =>
        {
            evaluator.BeforeEvaluate = null;
            RetainInclusionListByPrunedResend(rpc, headState, payload, [Rlp.Encode(unappendableTx)]).GetAwaiter().GetResult();
        };

        ForkchoiceStateV1 forkchoiceState = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV2Result> superseded = await rpc.engine_forkchoiceUpdatedV5(forkchoiceState, payloadAttributes: null);
        ResultWrapper<ForkchoiceUpdatedV2Result> next = await rpc.engine_forkchoiceUpdatedV5(forkchoiceState, payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(superseded.Data.PayloadStatus.InclusionListSatisfied, Is.False, "answer for the list that update read");
            Assert.That(next.Data.PayloadStatus.InclusionListSatisfied, Is.True, "answer for the list that superseded it");
        }
    }

    // bogota.md lets a retained list go only once its payload is no longer a tip, so an evaluation that
    // threw answers null for that call alone and a later update still gets to answer.
    [Test]
    public async Task ForkchoiceUpdatedV5_re_evaluates_a_retained_list_after_an_evaluation_threw()
    {
        HeadStateInterceptor headState = new();
        InterleavingEvaluator evaluator = new();
        using MergeTestBlockchain chain = await CreateBlockchainWithInterleavingEvaluator(headState, evaluator);
        IEngineRpcModule rpc = chain.EngineRpcModule;

        ExecutionPayloadV4 payload = await BuildAndInsertEmptyBlock(chain, chain.BlockTree.HeadHash, slot: 2);
        await RetainInclusionListByPrunedResend(rpc, headState, payload, [Rlp.Encode(BuildInclusionListTransfer())]);

        int evaluations = 0;
        evaluator.BeforeEvaluate = () =>
        {
            if (++evaluations == 1) throw new InvalidOperationException("evaluation failed");
        };

        ForkchoiceStateV1 forkchoiceState = new(payload.BlockHash, payload.BlockHash, payload.BlockHash);
        ResultWrapper<ForkchoiceUpdatedV2Result> first = await rpc.engine_forkchoiceUpdatedV5(forkchoiceState, payloadAttributes: null);
        ResultWrapper<ForkchoiceUpdatedV2Result> second = await rpc.engine_forkchoiceUpdatedV5(forkchoiceState, payloadAttributes: null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(first.Data.PayloadStatus.InclusionListSatisfied, Is.Null, "the failed evaluation cannot answer");
            Assert.That(second.Data.PayloadStatus.InclusionListSatisfied, Is.False);
            Assert.That(evaluations, Is.EqualTo(2), "the retained list must survive an evaluation that threw");
        }
    }

    /// <summary>
    /// A payload resent with another inclusion list while the copy a timed-out request left behind is still queued.
    /// That copy's verdict judged the list it carried, so it must not answer the resend.
    /// </summary>
    [Test, NonParallelizable]
    public async Task NewPayloadV6_validates_resent_inclusion_list_independently_of_queued_copy()
    {
        CommitWaitProbe probe = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = 30_000 },
            configurer: builder => builder.AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(NewPayloadHandler))));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block parent = chain.BlockTree.Head!;

        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent.Hash!, Keccak.Zero, parent.Hash!), BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> built = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        byte[][] requests = built.Data!.ExecutionRequests!;
        Assert.That(payload.Transactions, Is.Empty);

        payload.ParentBeaconBlockRoot = Keccak.Zero;
        payload.ExecutionRequests = requests;
        Block queuedCopy = payload.TryGetBlock(parent.TotalDifficulty).Data!;
        queuedCopy.Header.IsPostMerge = true;
        Assert.That(queuedCopy.CalculateHash(), Is.EqualTo(payload.BlockHash));

        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestBranchProcessorInterceptor branchProcessor = (TestBranchProcessorInterceptor)chain.BranchProcessor;
        TaskCompletionSource firstCopyQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondCopyQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockAdded += (_, e) =>
        {
            if (e.Block.Hash != payload.BlockHash) return;
            if (ReferenceEquals(e.Block, queuedCopy)) firstCopyQueued.TrySetResult();
            else secondCopyQueued.TrySetResult();
        };

        Task<ResultWrapper<PayloadStatusV2>> resend;
        try
        {
            OccupyBlockProcessor(chain, parent, releaseProcessing.Task);
            Assert.That(await chain.BlockTree.SuggestBlockAsync(queuedCopy, BlockTreeSuggestOptions.ForceDontSetAsMain), Is.EqualTo(AddBlockResult.Added));
            _ = Task.Run(async () => await chain.BlockProcessingQueue.Enqueue(queuedCopy, ProcessingOptions.EthereumMerge));
            await firstCopyQueued.Task.WaitAsync(TimeSpan.FromSeconds(10));

            probe.Watch(payload.BlockHash);
            resend = rpc.engine_newPayloadV6(payload, [], Keccak.Zero, requests, [Rlp.Encode(BuildInclusionListTransfer())]);
            await Task.WhenAny(secondCopyQueued.Task, probe.RemovalWaitPending.Task).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseProcessing.TrySetResult();
            branchProcessor.ProcessingRelease = null;
        }

        ResultWrapper<PayloadStatusV2> result = await resend;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.InclusionListSatisfied, Is.False);
        }
    }

    /// <summary>
    /// A payload resent after its newPayload timed out, while the copy that request queued is still waiting.
    /// A resend without that copy's list must not take its verdict; one with the same list takes it on that copy's
    /// verdict, before the copy commits.
    /// </summary>
    [TestCase(false, true, TestName = "NewPayloadV6_does_not_answer_an_empty_list_resend_from_a_queued_copy_with_a_list")]
    [TestCase(true, false, TestName = "NewPayloadV6_answers_a_same_list_resend_from_the_queued_copy")]
    [NonParallelizable]
    public async Task NewPayloadV6_answers_a_resend_after_a_timeout_against_its_own_list(bool resendSameList, bool satisfied)
    {
        const int budgetMs = 3_000;
        CommitWaitProbe probe = new();
        ReceivedLineLogger received = new();
        // The handler's budget runs on this clock, so only the first request times out, and only when the test says so.
        ManualTimeProvider clock = new();
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = budgetMs },
            configurer: builder => builder
                .AddDecorator<IBlockProcessingQueue>((_, inner) => new CommitWaitObservingQueue(inner, probe, typeof(NewPayloadHandler)))
                .UpdateSingleton<NewPayloadHandler>(inner => inner
                    .AddSingleton<TimeProvider>(clock)
                    .AddSingleton<ILogManager>(new OneLoggerLogManager(new ILogger(received)))));
        IEngineRpcModule rpc = chain.EngineRpcModule;
        Block parent = chain.BlockTree.Head!;
        byte[][] inclusionList = [Rlp.Encode(BuildInclusionListTransfer())];

        ResultWrapper<ForkchoiceUpdatedV2Result> build = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent.Hash!, Keccak.Zero, parent.Hash!), BuildBogotaPayloadAttributes(inclusionList: []));
        ResultWrapper<GetPayloadV6Result?> built = await rpc.engine_getPayloadV6(Bytes.FromHexString(build.Data.PayloadId!));
        ExecutionPayloadV4 payload = built.Data!.ExecutionPayload;
        byte[][] requests = built.Data!.ExecutionRequests!;
        Assert.That(payload.Transactions, Is.Empty);

        int copiesQueued = 0;
        int executed = 0;
        TaskCompletionSource resendAnswered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource firstCopyQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource secondCopyQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockAdded += (_, e) =>
        {
            if (e.Block.Hash != payload.BlockHash) return;
            int copy = Interlocked.Increment(ref copiesQueued);
            if (copy == 1) firstCopyQueued.TrySetResult();
            else if (copy == 2) secondCopyQueued.TrySetResult();
        };
        chain.BranchProcessor.BlockExecuted += (_, e) =>
        {
            if (e.Block.Hash != payload.BlockHash) return;
            if (Interlocked.Increment(ref executed) == 1 && resendSameList) resendAnswered.Task.Wait(TimeSpan.FromSeconds(10));
        };

        TaskCompletionSource releaseProcessing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TestBranchProcessorInterceptor branchProcessor = (TestBranchProcessorInterceptor)chain.BranchProcessor;
        Task<ResultWrapper<PayloadStatusV2>> resend;
        try
        {
            OccupyBlockProcessor(chain, parent, releaseProcessing.Task);
            Task<ResultWrapper<PayloadStatusV2>> timingOut = rpc.engine_newPayloadV6(payload, [], Keccak.Zero, requests, inclusionList);
            // Out of budget only once its copy is queued, so the request leaves that copy behind with its list. The
            // clock fires only the last timer it created, which here is this request's timeout.
            await firstCopyQueued.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.AdvanceAndFireTimer(TimeSpan.FromMilliseconds(budgetMs));
            ResultWrapper<PayloadStatusV2> timedOut = await timingOut.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(timedOut.Data.Status, Is.EqualTo(PayloadStatus.Syncing));

            probe.Watch(payload.BlockHash);
            resend = rpc.engine_newPayloadV6(payload, [], Keccak.Zero, requests, resendSameList ? inclusionList : []);
            // A same-list resend takes the queued copy's verdict without a queue call; its Received line is written as
            // it starts to wait for that verdict.
            await Task.WhenAny(secondCopyQueued.Task, probe.RemovalWaitPending.Task, received.Received(2)).WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseProcessing.TrySetResult();
            branchProcessor.ProcessingRelease = null;
        }

        ResultWrapper<PayloadStatusV2> result = await resend.WaitAsync(TimeSpan.FromSeconds(10));
        resendAnswered.TrySetResult();
        await WaitForCommit(chain, payload.BlockHash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data.Status, Is.EqualTo(PayloadStatus.Valid));
            Assert.That(result.Data.InclusionListSatisfied, Is.EqualTo(satisfied));
            Assert.That(copiesQueued, Is.EqualTo(1), "the resend is answered by the copy already queued, or once it is gone");
        }
    }

    /// <summary>Builds a Bogota chain whose <see cref="NewPayloadHandler"/> reads state through <paramref name="headState"/>.</summary>
    private async Task<MergeTestBlockchain> CreateBlockchainWithHeadState(HeadStateInterceptor headState,
        MergeConfig? mergeConfig = null, Action<ContainerBuilder>? configure = null)
    {
        MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance, mergeConfig ?? new MergeConfig { TerminalTotalDifficulty = "0" },
            configurer: builder =>
            {
                builder.UpdateSingleton<NewPayloadHandler>(inner => inner.AddSingleton<IStateReader>(headState));
                configure?.Invoke(builder);
            });
        headState.Inner = chain.StateReader;
        return chain;
    }

    private Task<MergeTestBlockchain> CreateBlockchainWithInterleavingEvaluator(HeadStateInterceptor headState, InterleavingEvaluator evaluator) =>
        CreateBlockchainWithHeadState(headState, configure: builder => builder
            .AddDecorator<IInclusionListComplianceEvaluator>((_, inner) =>
            {
                evaluator.Inner = inner;
                return evaluator;
            }));

    /// <summary>Resends <paramref name="payload"/> with its state hidden, so newPayloadV6 answers <c>SYNCING</c>
    /// and <paramref name="inclusionList"/> is left retained for the forkchoice update.</summary>
    private static async Task RetainInclusionListByPrunedResend(IEngineRpcModule rpc, HeadStateInterceptor headState,
        ExecutionPayloadV4 payload, byte[][] inclusionList)
    {
        headState.PrunedBlock = payload.BlockHash;
        ResultWrapper<PayloadStatusV2> resend = await rpc.engine_newPayloadV6(payload, [], Keccak.Zero, [], inclusionList);
        headState.PrunedBlock = null;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resend.Data.Status, Is.EqualTo(PayloadStatus.Syncing), "the resend must leave its list retained");
            Assert.That(resend.Data.InclusionListSatisfied, Is.Null);
        }
    }

    /// <summary>Occupies the block processor so the payload sent next has to queue and its newPayload times out.</summary>
    /// <returns>The block that holds the processor until <paramref name="processingRelease"/> completes.</returns>
    internal static Block OccupyBlockProcessor(MergeTestBlockchain chain, Block parent, Task processingRelease)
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
    private static Transaction BuildInclusionListTransfer() => Build.A.Transaction
        .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei).WithGasLimit(100_000)
        .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;

    /// <summary>Forces a chosen status onto <c>newPayload</c> results after the wrapped handler has run.</summary>
    private sealed class StatusOverridingNewPayloadHandler : IAsyncHandler<ExecutionPayload, PayloadStatusV1>
    {
        public IAsyncHandler<ExecutionPayload, PayloadStatusV1> Inner { get; set; } = null!;

        /// <summary>Status to answer with, or <c>null</c> to pass the wrapped handler's result through.</summary>
        public string? Status { get; set; }

        public async Task<ResultWrapper<PayloadStatusV1>> HandleAsync(ExecutionPayload request)
        {
            ResultWrapper<PayloadStatusV1> result = await Inner.HandleAsync(request);
            return Status is { } status ? ResultWrapper<PayloadStatusV1>.Success(new PayloadStatusV1 { Status = status }) : result;
        }
    }

    /// <summary>Wraps the chain's <see cref="IInclusionListComplianceEvaluator"/> so a test can act inside the
    /// window between <c>engine_forkchoiceUpdatedV5</c> reading the retained list and publishing an answer.</summary>
    private sealed class InterleavingEvaluator : IInclusionListComplianceEvaluator
    {
        public IInclusionListComplianceEvaluator Inner { get; set; } = null!;

        public Action? BeforeEvaluate { get; set; }

        public bool? TryEvaluate(Hash256 blockHash, byte[][] inclusionListTransactions)
        {
            BeforeEvaluate?.Invoke();
            return Inner.TryEvaluate(blockHash, inclusionListTransactions);
        }
    }

    /// <summary>Wraps the chain's <see cref="IStateReader"/> so one block's state can be made unreadable.</summary>
    /// <remarks>
    /// <see cref="Inner"/> is assigned once the chain is built, because the reader being wrapped is itself one
    /// of the chain's components; nothing reads state during the build.
    /// </remarks>
    private sealed class HeadStateInterceptor : IStateReader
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

    // The re-check must judge the resent list on the dimensions execution recorded, not on the max(execution,
    // state) the header reduces them to. The two differ only above the EIP-7825 execution cap: past it a
    // transaction reserves the cap on the execution dimension but its whole gas on the state one, so an entry
    // that fits both dimensions reads as unappendable against the max, and real censorship goes unreported.
    // After cache loss, bounds still prove some verdicts. Only ambiguous cases answer SYNCING with null
    // compliance (bogota.md newPayloadV6 (2.2)); recovering their exact answer needs safe re-execution.
    [TestCase(50, false, InclusionListEntry.Boundary, false, TestName = "NewPayloadV6_re_judges_a_resent_block_on_the_recorded_gas_dimensions")]
    [TestCase(1, false, InclusionListEntry.Boundary, false, TestName = "NewPayloadV6_re_judges_a_resent_block_on_the_recorded_gas_dimensions_after_the_payload_cache_evicts_it")]
    [TestCase(1, true, InclusionListEntry.Boundary, false, TestName = "NewPayloadV6_declines_to_judge_a_resent_block_once_both_caches_lose_the_gas_dimensions")]
    [TestCase(1, true, InclusionListEntry.Included, false, TestName = "NewPayloadV6_answers_an_included_list_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntry.Boundary, true, TestName = "NewPayloadV6_declines_an_omitted_list_for_the_head_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntry.Included, true, TestName = "NewPayloadV6_answers_an_included_list_for_the_head_after_both_dimension_caches_are_lost")]
    [TestCase(1, true, InclusionListEntry.Small, false, TestName = "NewPayloadV6_reports_censorship_proven_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntry.Small, true, TestName = "NewPayloadV6_reports_censorship_for_the_head_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntry.WrongNonce, false, TestName = "NewPayloadV6_answers_an_unappendable_list_without_gas_dimensions")]
    [TestCase(1, true, InclusionListEntry.WrongNonce, true, TestName = "NewPayloadV6_answers_an_unappendable_list_for_the_head_without_gas_dimensions")]
    public async Task NewPayloadV6_re_judges_a_resent_block_on_the_recorded_gas_dimensions(
        int newPayloadCacheSize, bool dimensionsLost, InclusionListEntry entry, bool resendHead)
    {
        // Genesis is raised to the production target so the block's remaining gas exceeds the execution cap;
        // the 4M default leaves no room for a transaction big enough to tell the two rules apart.
        const ulong gasLimit = 30_000_000UL;
        AccountReadCountingStateReader accountReader = null!;
        using MergeTestBlockchain chain = await CreateBlockchain(Bogota.Instance,
            new MergeConfig { TerminalTotalDifficulty = "0", NewPayloadCacheSize = newPayloadCacheSize },
            configurer: builder => builder
                .WithGenesisPostProcessor((genesis, _) => genesis.Header.GasLimit = gasLimit)
                // Every handler resolves its own decorated reader, so all share the first one's count.
                .AddDecorator<IStateReader>((_, reader) =>
                    accountReader ??= new AccountReadCountingStateReader(reader, TestItem.AddressC)));
        IEngineRpcModule rpc = chain.EngineRpcModule;

        // A transaction of its own, so the block's execution dimension outgrows its state dimension.
        Transaction included = Build.A.Transaction
            .WithNonce(0).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        byte[][] firstList = [Rlp.Encode(included)];

        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(chain.BlockTree.HeadHash, Keccak.Zero, chain.BlockTree.HeadHash),
            BuildBogotaPayloadAttributes(firstList, targetGasLimit: gasLimit, timestamp: Timestamper.UnixTime.Seconds + 2, slotNumber: 2));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 first = payloadResult.Data!.ExecutionPayload;

        await rpc.engine_newPayloadV6(first, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, firstList);
        await chain.WaitForCommitted(first.BlockHash);
        await BuildAndInsertEmptyBlock(chain, first.BlockHash, slot: 3, finalize: !resendHead);

        Block executed = chain.BlockTree.FindBlock(first.BlockHash, BlockTreeLookupOptions.TotalDifficultyNotNeeded)!;
        Assert.That(executed.Header.GasUsedPerDimension, Is.Not.Null, "the dimensions must reach the block a re-check is handed");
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
            .WithNonce(entry == InclusionListEntry.WrongNonce ? 99UL : 0UL)
            .WithGasLimit(entry is InclusionListEntry.Small or InclusionListEntry.WrongNonce ? 100_000UL : gasLimit - state).WithMaxFeePerGas(10.GWei).WithMaxPriorityFeePerGas(2.GWei)
            .WithTo(TestItem.AddressA).SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        if (entry == InclusionListEntry.Boundary)
            Assert.That(censored.GasLimit, Is.GreaterThan(gasLimit - execution), "the entry must not fit the max");

        // What a restart leaves behind: the payload cache is already past this block at size 1, and a header
        // read back from disk carries no dimensions. Neither an ancestor nor the head itself can be
        // re-executed to recover them here.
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

        ResultWrapper<PayloadStatusV2> resend = await rpc.engine_newPayloadV6(
            first, [], Keccak.Zero, [], entry == InclusionListEntry.Included ? firstList : [Rlp.Encode(censored)]);

        if (dimensionsLost && resendHead && entry == InclusionListEntry.Boundary)
        {
            EngineRpcModule engineRpc = (EngineRpcModule)rpc;
            Assert.That(engineRpc.HasRetainedInclusionList(first.BlockHash), Is.True);
            Transaction[]? sharedList = executed.InclusionListTransactions;
            ResultWrapper<ForkchoiceUpdatedV2Result> retained = await rpc.engine_forkchoiceUpdatedV5(
                new ForkchoiceStateV1(first.BlockHash, first.BlockHash, first.BlockHash), payloadAttributes: null);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(retained.Data.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid));
                Assert.That(retained.Data.PayloadStatus.InclusionListSatisfied, Is.Null,
                    "the retained list remains ambiguous across gas-dimension bounds");
                Assert.That(executed.Header.GasUsedPerDimension, Is.Null, "bounds must not alter the tree's header");
                Assert.That(executed.InclusionListTransactions, Is.SameAs(sharedList), "the retained list must not replace the tree's list");
            }
        }

        bool answerUnavailable = dimensionsLost && entry == InclusionListEntry.Boundary;
        bool expectedSatisfied = entry is InclusionListEntry.Included or InclusionListEntry.WrongNonce;
        using (Assert.EnterMultipleScope())
        {
            if (dimensionsLost && entry is InclusionListEntry.WrongNonce)
                Assert.That(accountReader.AccountReads, Is.EqualTo(1), "all gas-bound passes must share the sender account read");
            Assert.That(resend.Data.Status, Is.EqualTo(answerUnavailable ? PayloadStatus.Syncing : PayloadStatus.Valid));
            Assert.That(resend.Data.InclusionListSatisfied, answerUnavailable ? Is.Null : Is.EqualTo(expectedSatisfied),
                answerUnavailable ? "without the dimensions the answer must be withheld, not guessed"
                    : expectedSatisfied ? "the entry is included or cannot be appended"
                    : "the omitted entry fits the remaining gas dimensions");
        }
    }

    [Test]
    public async Task Account_read_count_tracks_only_the_resend_execution_context()
    {
        using MergeTestBlockchain chain = await CreateBlockchain();
        BlockHeader header = chain.BlockTree.Head!.Header;
        AccountReadCountingStateReader reader = new(chain.StateReader, TestItem.AddressC)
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
    public enum InclusionListEntry { Boundary, Included, Small, WrongNonce }

    /// <summary>Counts a selected sender's account reads during one payload resend.</summary>
    private sealed class AccountReadCountingStateReader(IStateReader inner, Address sender) : IStateReader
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
    private async Task<ExecutionPayloadV4> BuildAndInsertEmptyBlock(MergeTestBlockchain chain, Hash256 parent, ulong slot,
        bool finalize = true, Hash256? finalizedHash = null)
    {
        IEngineRpcModule rpc = chain.EngineRpcModule;
        await chain.WaitForCommitted(parent);
        ResultWrapper<ForkchoiceUpdatedV2Result> fcu = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(parent, Keccak.Zero, finalizedHash ?? parent),
            BuildBogotaPayloadAttributes(inclusionList: [], timestamp: Timestamper.UnixTime.Seconds + slot, slotNumber: slot));
        ResultWrapper<GetPayloadV6Result?> payloadResult = await rpc.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 payload = payloadResult.Data!.ExecutionPayload;

        await rpc.engine_newPayloadV6(payload, [], Keccak.Zero, payloadResult.Data!.ExecutionRequests, []);
        await chain.WaitForCommitted(payload.BlockHash);
        Hash256 checkpoint = finalize ? payload.BlockHash : finalizedHash ?? parent;
        ResultWrapper<ForkchoiceUpdatedV2Result> head = await rpc.engine_forkchoiceUpdatedV5(
            new ForkchoiceStateV1(payload.BlockHash, checkpoint, checkpoint), payloadAttributes: null);
        Assert.That(head.Data?.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid),
            $"block {payload.BlockHash} must become the head (error: {head.Result.Error ?? "none"})");
        return payload;
    }

    /// <summary>
    /// <see cref="BuildAndInsertEmptyBlock"/> makes its block the head and the finalized block when the block's commit
    /// lags behind its verdict for longer than a forkchoice update waits for it, and fails rather than returning with
    /// the head on the parent when its wait ends before that commit.
    /// </summary>
    /// <remarks>
    /// The forkchoice update's commit budget is cut to <see cref="CommitGatedBlockchain.CommitBudgetMs"/>, and the
    /// commit of the helper's block is held after its verdict. With <paramref name="waitReachesCommit"/> the hold ends
    /// when the helper awaits the block with <see cref="MergeTestBlockchain.WaitForCommitted"/>; without it that wait
    /// returns on the verdict while the hold outlasts the head update.
    /// A head update sent while the commit is held gets SYNCING once the budget runs out and leaves the head on the
    /// parent. Queuing the payload before its verdict also checks that the helper calls the gated wait when newPayload
    /// exhausts its processing budget before execution starts.
    /// </remarks>
    [Test]
    public async Task BuildAndInsertEmptyBlock_makes_its_block_the_head_when_its_commit_lags_its_verdict(
        [Values] bool waitReachesCommit, [Values] bool queueBeforeVerdict)
    {
        using CommitGatedBlockchain chain = (CommitGatedBlockchain)await new CommitGatedBlockchain(waitReachesCommit) { ParallelExecutionOverride = Parallel }
            .Build(new Nethermind.Specs.TestSingleReleaseSpecProvider(Bogota.Instance));
        Block parent = chain.BlockTree.Head!;
        TaskCompletionSource processingRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Hash256? helperBlock = null;
        bool? verdictWaitPending = null;
        try
        {
            if (queueBeforeVerdict) OccupyBlockProcessor(chain, parent, processingRelease.Task);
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
            Task<ExecutionPayloadV4> helper = BuildAndInsertEmptyBlock(chain, parent.Hash!, slot: 2);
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
    private sealed class CommitGatedBlockchain(bool waitReleasesCommit)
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
    public virtual async Task Eip8360_tcreate_block_validates_on_another_node_and_from_its_witness()
    {
        IReleaseSpec spec = new OverridableReleaseSpec(Bogota.Instance) { IsEip8360Enabled = true };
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
            new ForkchoiceStateV1(head, Keccak.Zero, head), BuildBogotaPayloadAttributes(inclusionList: []));
        Assert.That(fcu.Result.ResultType, Is.EqualTo(ResultType.Success), fcu.Result.Error);
        await improved;
        ResultWrapper<GetPayloadV6Result?> payload = await producer.EngineRpcModule.engine_getPayloadV6(Bytes.FromHexString(fcu.Data.PayloadId!));
        ExecutionPayloadV4 executionPayload = payload.Data!.ExecutionPayload;
        Assert.That(executionPayload.Transactions, Has.Length.EqualTo(txs.Length));

        BlockHeader parent = validator.BlockTree.Head!.Header;
        ResultWrapper<NewPayloadWithWitnessV1Result> result = await validator.EngineRpcModule.engine_newPayloadWithWitnessV6(
            executionPayload, [], Keccak.Zero, payload.Data.ExecutionRequests, []);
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

    private PayloadAttributes BuildAmsterdamPayloadAttributes() => new()
    {
        Timestamp = Timestamper.UnixTime.Seconds,
        PrevRandao = Keccak.Zero,
        SuggestedFeeRecipient = TestItem.AddressC,
        Withdrawals = [],
        ParentBeaconBlockRoot = Keccak.Zero,
        SlotNumber = 1,
        TargetGasLimit = 30_000_000UL,
    };

    private PayloadAttributes BuildBogotaPayloadAttributes(byte[][] inclusionList, ulong targetGasLimit = 30_000_000UL, ulong? timestamp = null, ulong slotNumber = 1) => new()
    {
        Timestamp = timestamp ?? Timestamper.UnixTime.Seconds,
        PrevRandao = Keccak.Zero,
        SuggestedFeeRecipient = TestItem.AddressC,
        Withdrawals = [],
        ParentBeaconBlockRoot = Keccak.Zero,
        SlotNumber = slotNumber,
        // V4 attributes require TargetGasLimit.
        TargetGasLimit = targetGasLimit,
        InclusionListTransactions = inclusionList,
    };
}
