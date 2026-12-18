// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Nethermind.Arkiv.Execution;
using Nethermind.Arkiv.Native;
using Nethermind.Arkiv.State;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Blockchain.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

[TestFixture]
[NonParallelizable]
public class ArkivTransactionProcessorTests
{
    private const ulong CallEnvironmentNumberOffset = 1;
    private string _directory = null!;
    private ArkivChain _chain = null!;

    [SetUp]
    public void SetUp()
    {
        _directory = Path.Combine(Path.GetTempPath(), "arkiv-tp-tests-" + Guid.NewGuid().ToString("N"));
        _chain = RabdiFixture.OpenChain(_directory, new MemDb(), Substitute.For<IBlockTree>());
    }

    [TearDown]
    public void TearDown()
    {
        // Null when the native library is missing and the test was skipped.
        _chain?.Dispose();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Test]
    public void System_calls_go_to_the_evm()
    {
        // Inside a block being processed and one being built: EIP-4788 and friends, as a system transaction or, before
        // EIP-8037, as a plain transaction from SystemUser.
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivBlockContext context = new();
        ArkivTransactionProcessor processor = new(evm, context, _chain);
        Transaction system = new SystemTransaction { SenderAddress = Address.SystemUser, To = TestItem.AddressA };
        Transaction plain = Build.A.Transaction.WithSenderAddress(Address.SystemUser).To(TestItem.AddressA).TestObject;

        context.Begin(new ArkivBlockResult { StateRoot = Keccak.Zero, GasUsed = 0, RequestsEmpty = true, Receipts = [], Accounts = [], Entities = [] });
        processor.Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
        processor.Process(plain, NullTxTracer.Instance, ExecutionOptions.Commit);
        context.End();
        context.BeginBuild(_chain.BeginBuild(RabdiFixture.Blocks[0].Header));
        processor.Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
        context.End();

        using (Assert.EnterMultipleScope())
        {
            evm.Received(2).Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
            evm.Received(1).Process(plain, NullTxTracer.Instance, ExecutionOptions.Commit);
        }
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_from_the_system_sender_outside_a_block_is_held_to_the_head(ExecutionOptions options)
    {
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        _chain.Execute(RabdiFixture.Blocks[1], commit: true);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        Transaction call = Build.A.Transaction.WithSenderAddress(Address.SystemUser).To(RabdiFixture.ArkivAddress).WithGasLimit(1_000_000).TestObject;

        processor.SetBlockExecutionContext(RabdiFixture.Blocks[0].Header);
        TransactionResult past = processor.Process(call, NullTxTracer.Instance, options);
        processor.SetBlockExecutionContext(RabdiFixture.Sibling(RabdiFixture.Blocks[1]).Header);
        TransactionResult sibling = processor.Process(call, NullTxTracer.Instance, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(past.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
            Assert.That(sibling.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
            evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
        }
    }

    [Test]
    [TestCase(false, ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(false, ExecutionOptions.CommitAndRestore)]
    [TestCase(true, ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(true, ExecutionOptions.CommitAndRestore)]
    public void A_call_at_the_head_runs_under_an_overridden_block_number(bool held, ExecutionOptions options)
    {
        // An entity create resolves its expiry from the block number, max(expiresAt, number + minLifetime), and buys
        // storage from that number on: under the highest number the expiry overflows or has passed, and the create
        // fails. The fixture's first create, re-sent by a fresh caller, under the number it was mined at and under the
        // highest, both far above the head the call reads.
        Block live = RabdiFixture.Blocks[0];
        UseChainAt(live, hold: held);
        _chain.Execute(live, commit: true);
        Block mined = RabdiFixture.Blocks[RabdiFixture.EntityBlockIndexes.First()];
        Transaction create = mined.Transactions.First(IsEntityExecute);

        (TransactionResult Result, CallOutputTracer Tracer) CallUnder(ulong number)
        {
            BlockHeader overridden = new BlockOverride { Number = number }.ApplyTo(live.Header);
            Assert.That(overridden.Hash, Is.EqualTo(live.Hash), "an override keeps the block's identity");
            ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
            processor.SetBlockExecutionContext(overridden);
            CallOutputTracer tracer = new();
            Transaction call = Build.A.Transaction.WithSenderAddress(TestItem.AddressA).To(RabdiFixture.ArkivAddress).WithValue(0)
                .WithGasLimit(live.GasLimit).WithData(create.Data.ToArray()).TestObject;
            return (processor.Process(call, tracer, options), tracer);
        }

        (TransactionResult atMined, CallOutputTracer minedTracer) = CallUnder(mined.Number);
        (TransactionResult atHighest, CallOutputTracer highestTracer) = CallUnder(ulong.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(atMined.TransactionExecuted, Is.True, atMined.ErrorDescription);
            Assert.That(minedTracer.StatusCode, Is.EqualTo(StatusCode.Success), minedTracer.Error);
            Assert.That(atHighest.TransactionExecuted, Is.True, atHighest.ErrorDescription);
            Assert.That(highestTracer.StatusCode, Is.EqualTo(StatusCode.Failure));
            Assert.That(highestTracer.Error, Does.StartWith($"expiry overflow ({ulong.MaxValue} + "), "the call ran under the number it carried");
            Assert.That(_chain.Head.Number, Is.EqualTo(held ? 0UL : 1UL), "no call moved the store");
        }
    }

    private static bool IsEntityExecute(Transaction tx) =>
        tx.To == RabdiFixture.ArkivAddress && tx.Data.Span.StartsWith((ReadOnlySpan<byte>)[0x49, 0x65, 0x00, 0x44]);

    [Test]
    public void Inside_a_block_each_transaction_takes_its_native_receipt()
    {
        ArkivBlockContext context = new();
        context.Begin(new ArkivBlockResult
        {
            StateRoot = Keccak.Zero,
            GasUsed = 50_000,
            RequestsEmpty = true,
            Receipts = [new ArkivReceipt(true, 21_000, []), new ArkivReceipt(false, 50_000, [])],
            Accounts = [],
            Entities = [],
        });
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), context, _chain);
        BlockHeader header = Build.A.BlockHeader.TestObject;
        header.GasUsed = 0;
        processor.SetBlockExecutionContext(header);
        Transaction first = Build.A.Transaction.TestObject, second = Build.A.Transaction.TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(processor.Process(first, NullTxTracer.Instance, ExecutionOptions.Commit).TransactionExecuted, Is.True);
            Assert.That(processor.Process(second, NullTxTracer.Instance, ExecutionOptions.Commit).TransactionExecuted, Is.True);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.SpentGas, Is.EqualTo(21_000));
            Assert.That(second.SpentGas, Is.EqualTo(29_000));
            Assert.That(header.GasUsed, Is.EqualTo(50_000));
        }
    }

    [Test]
    public void Tracing_outside_a_block_is_refused()
    {
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(Build.A.BlockHeader.TestObject);

        TransactionResult result = processor.Process(Build.A.Transaction.TestObject, NullTxTracer.Instance, ExecutionOptions.SkipValidationAndCommit);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Is.EqualTo(ArkivTransactionProcessor.NotTraceable));
        }
    }

    [Test]
    public void A_block_replayed_outside_a_block_is_refused_at_the_head()
    {
        // A replay on a block processor other than Arkiv's runs each transaction with Commit alone, and the block's system
        // calls with it, with no Arkiv block around them (the debug_* and trace_* modules refuse theirs before it starts,
        // ArkivTraceBlockProcessor). At the head a call would run them natively and answer with outcomes the block never
        // gave them.
        Block head = RabdiFixture.Blocks[0];
        UseChainAt(head, hold: false);
        _chain.Execute(head, commit: true);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(head.Header);
        Transaction system = new SystemTransaction { SenderAddress = Address.SystemUser, To = TestItem.AddressA, GasLimit = 30_000_000 };

        TransactionResult[] results = [.. head.Transactions.Append(system).Select(tx => processor.Process(tx, NullTxTracer.Instance, ExecutionOptions.Commit))];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(static r => r.ErrorDescription), Has.All.EqualTo(ArkivTransactionProcessor.NotTraceable));
            Assert.That(results.Select(static r => r.TransactionExecuted), Has.All.False);
            evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
        }
    }

    [Test]
    public void A_traced_call_from_the_system_sender_outside_a_block_never_reaches_the_evm()
    {
        // A traced call runs Commit | SkipValidation, not a call's Restore or BuildUp: a SystemUser sender written by the
        // caller is no protocol system call there, and the EVM would answer from a state Arkiv does not keep.
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(RabdiFixture.Blocks[0].Header);
        Transaction call = Build.A.Transaction.WithSenderAddress(Address.SystemUser).To(RabdiFixture.ArkivAddress).WithGasLimit(1_000_000).TestObject;

        TransactionResult result = processor.Process(call, NullTxTracer.Instance,
            ExecutionOptions.SkipValidationAndCommit | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Is.EqualTo(ArkivTransactionProcessor.NotTraceable));
            evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
        }
    }

    [Test]
    public void A_call_runs_natively_at_the_head(
        [Values] bool overrideNumber,
        [Values(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps, ExecutionOptions.CommitAndRestore)] ExecutionOptions options)
    {
        // eth_call uses BuildUp. eth_estimateGas uses CommitAndRestore.
        UseChainAt(RabdiFixture.Blocks[0], hold: false);
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(CallHeader(RabdiFixture.Blocks[0].Header, overrideNumber));
        CallOutputTracer tracer = new();

        TransactionResult result = processor.Process(EntityNonceCall(), tracer, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.ReturnValue, Is.EqualTo(new byte[32]), "a fresh owner has minted no entity");
        }
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_with_a_mismatching_parent_is_refused_even_under_an_overridden_block_number(ExecutionOptions options)
    {
        Block live = RabdiFixture.Blocks[0];
        UseChainAt(live, hold: false);
        _chain.Execute(live, commit: true);
        BlockHeader overridden = new BlockOverride { Number = live.Number + CallEnvironmentNumberOffset }.ApplyTo(live.Header);
        overridden.ParentHash = Hash256.Zero;

        TransactionResult result = CallAt(overridden, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
        }
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_at_a_past_block_is_refused(ExecutionOptions options)
    {
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        _chain.Execute(RabdiFixture.Blocks[1], commit: true);

        TransactionResult result = CallAt(RabdiFixture.Blocks[0].Header, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
        }
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_at_a_different_hash_at_the_head_height_is_refused(ExecutionOptions options)
    {
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        Block sibling = RabdiFixture.Sibling(RabdiFixture.Blocks[0]);

        TransactionResult result = CallAt(sibling.Header, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
        }
    }

    [Test]
    public void A_call_runs_at_the_live_held_head_without_moving_the_store(
        [Values] bool overrideNumber,
        [Values(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps, ExecutionOptions.CommitAndRestore)] ExecutionOptions options)
    {
        Block live = RabdiFixture.Blocks[0];
        UseChainAt(live);
        _chain.Execute(live, commit: true);

        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(CallHeader(live.Header, overrideNumber));
        CallOutputTracer tracer = new();
        TransactionResult result = processor.Process(EntityNonceCall(), tracer, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.ReturnValue, Is.EqualTo(new byte[32]), "the held-tip call reads the preserved committed parent");
            Assert.That(_chain.Head, Is.EqualTo((0UL, RabdiFixture.GenesisHash)));
        }
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void An_RPC_call_does_not_fall_back_to_the_EVM_for_a_system_address_transaction_off_head(ExecutionOptions options)
    {
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        _chain.Execute(RabdiFixture.Blocks[1], commit: true);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(RabdiFixture.Blocks[0].Header);
        Transaction transaction = Build.A.Transaction.To(RabdiFixture.ArkivAddress).WithSenderAddress(Address.SystemUser).TestObject;

        TransactionResult result = processor.Process(transaction, NullTxTracer.Instance, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.False);
            Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
        }
        evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_at_a_true_historical_block_is_refused_when_the_tip_is_held(ExecutionOptions options)
    {
        Block live = RabdiFixture.Blocks[1];
        UseChainAt(live);
        _chain.Execute(RabdiFixture.Blocks[0], commit: true);
        _chain.Execute(live, commit: true);

        TransactionResult result = CallAt(RabdiFixture.Blocks[0].Header, options);

        Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_call_at_a_same_height_sibling_is_refused_when_the_tip_is_held(ExecutionOptions options)
    {
        Block live = RabdiFixture.Blocks[0];
        UseChainAt(live);
        _chain.Execute(live, commit: true);

        TransactionResult result = CallAt(RabdiFixture.Sibling(live).Header, options);

        Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_stale_held_result_is_not_used_after_native_adoption(ExecutionOptions options)
    {
        Block live = RabdiFixture.Blocks[0];
        UseChainAt(live);
        _chain.Execute(live, commit: true);
        ArkivNative.Adopt(_chain.Handle, live.Hash!.Bytes);

        TransactionResult result = CallAt(live.Header, options);

        Assert.That(result.ErrorDescription, Does.Contain("Arkiv serves state at the chain head only"));
    }

    private TransactionResult CallAt(BlockHeader header, ExecutionOptions options)
    {
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(header);
        return processor.Process(EntityNonceCall(), NullTxTracer.Instance, options);
    }

    private static Transaction EntityNonceCall() => EntityNonceCall(TestItem.AddressA);

    private static Transaction EntityNonceCall(Address owner) =>
        Build.A.Transaction.To(RabdiFixture.ArkivAddress).WithSenderAddress(owner).WithValue(0).WithGasLimit(1_000_000)
            .WithData(Bytes.FromHexString("0x36917bfd000000000000000000000000" + owner.ToString(false, false))).TestObject;

    private static BlockHeader WithCallEnvironmentNumber(BlockHeader header)
    {
        BlockHeader overridden = header.Clone();
        overridden.Number += CallEnvironmentNumberOffset;
        return overridden;
    }

    private static BlockHeader CallHeader(BlockHeader header, bool overrideNumber) => overrideNumber ? WithCallEnvironmentNumber(header) : header;

    /// <summary>
    /// Reopens the chain over a block tree whose canonical head is <paramref name="canonicalHead"/>, holding each head
    /// block until its child arrives unless <paramref name="hold"/> is false.
    /// </summary>
    private IBlockTree UseChainAt(Block canonicalHead, bool hold = true, int blockCount = 2)
    {
        _chain.Dispose();
        Dictionary<Hash256, Block> blocks = [];
        foreach (Block block in RabdiFixture.Blocks.Take(blockCount)) blocks[block.Hash!] = block;
        IBlockTree tree = RabdiFixture.BlockTreeOver(blocks);
        tree.Head.Returns(canonicalHead);
        _chain = RabdiFixture.OpenChain(_directory, new MemDb(), tree, holdHeadBlock: hold);
        return tree;
    }

    [Test]
    [TestCase(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    [TestCase(ExecutionOptions.CommitAndRestore)]
    public void A_held_child_is_called_at_its_parent_state_and_at_its_own_once_adopted(ExecutionOptions options)
    {
        // An owner who minted entities before the child and mints more in it: its nonce tells the parent's state from
        // the child's own and from a fresh account.
        (int child, Address owner) = RepeatedOwnerBlock();
        Block held = RabdiFixture.Blocks[child], next = RabdiFixture.Blocks[child + 1];
        IBlockTree tree = UseChainAt(held, blockCount: child + 2);
        for (int i = 0; i <= child; i++) _chain.Execute(RabdiFixture.Blocks[i], commit: true);

        ulong? parentNonce = EntityNonceAt(held.Header, owner, options);
        Hash256 headWhileHeld = _chain.Head.Hash;
        tree.Head.Returns(next);
        _chain.Execute(next, commit: true);
        ulong? childNonce = EntityNonceAt(next.Header, owner, options);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(held.Number, Is.EqualTo(541UL), "the fixture's first entity sender to mint again does so in block 541");
            Assert.That(headWhileHeld, Is.EqualTo(held.ParentHash), "the child was held over its parent");
            Assert.That(_chain.Head.Hash, Is.EqualTo(held.Hash), "the child is adopted once the next block builds on it");
            Assert.That(parentNonce, Is.EqualTo(1UL), "the parent's state: one entity minted before the child");
            Assert.That(childNonce, Is.EqualTo(2UL), "the child's own state once it is adopted");
            Assert.That(EntityNonceAt(held.Header, owner, options), Is.Null, "the adopted child is no longer the head to call at");
        }
    }

    /// <summary>The first entity block whose <c>execute</c> sender already ran one in an earlier block, and that sender.</summary>
    private static (int Index, Address Owner) RepeatedOwnerBlock()
    {
        HashSet<Address> seen = [];
        foreach (int i in RabdiFixture.EntityBlockIndexes)
        {
            Address[] senders = [.. RabdiFixture.Blocks[i].Transactions.Where(IsEntityExecute).Select(tx => tx.SenderAddress!)];
            if (senders.FirstOrDefault(seen.Contains) is { } owner && i + 1 < RabdiFixture.Blocks.Count) return (i, owner);
            seen.UnionWith(senders);
        }
        throw new InvalidOperationException("the fixture has no owner minting in two blocks");
    }

    /// <summary>The owner's entity nonce from a call at <paramref name="header"/>, or null when the call is refused.</summary>
    private ulong? EntityNonceAt(BlockHeader header, Address owner, ExecutionOptions options)
    {
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(header);
        CallOutputTracer tracer = new();
        TransactionResult result = processor.Process(EntityNonceCall(owner), tracer, options);
        if (!result.TransactionExecuted) return null;
        Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success), tracer.Error);
        return (ulong)new UInt256(tracer.ReturnValue, isBigEndian: true);
    }

    [Test]
    public void Prewarming_does_nothing()
    {
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);

        TransactionResult result = processor.Process(Build.A.Transaction.TestObject, NullTxTracer.Instance, ExecutionOptions.Warmup | ExecutionOptions.SkipValidation);

        Assert.That(result.TransactionExecuted, Is.True);
        evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
    }

    [Test]
    public void Roots_translate_to_the_local_trie_and_unknown_roots_pass()
    {
        ArkivRoots roots = new(_chain);
        Hash256 arkivRoot = TestItem.KeccakA, trieRoot = TestItem.KeccakB;
        BlockHeader header = Build.A.BlockHeader.WithStateRoot(arkivRoot).TestObject;
        _chain.MapRoot(header.Hash!, trieRoot);
        BlockHeader repeated = Build.A.BlockHeader.WithStateRoot(arkivRoot).WithNumber(2).TestObject;
        _chain.MapRoot(repeated.Hash!, TestItem.KeccakC);

        BlockHeader translated = roots.Translate(header);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(translated.StateRoot, Is.EqualTo(trieRoot));
            Assert.That(roots.Translate(repeated).StateRoot, Is.EqualTo(TestItem.KeccakC), "a repeated GolemDB root does not overwrite another block's local state");
            Assert.That(translated.Hash, Is.EqualTo(header.Hash));
            Assert.That(header.StateRoot, Is.EqualTo(arkivRoot), "the header itself is left alone");
        }
        BlockHeader unknown = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakC).TestObject;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(roots.Translate(unknown), Is.SameAs(unknown));
            Assert.That(roots.Translate(null), Is.Null);
        }
    }

    [Test]
    public void The_state_header_provider_passes_on_the_forkchoice_head_with_its_local_root()
    {
        // State retention anchors on the forkchoice head, by its state root: like every header the provider hands out,
        // it carries the local trie's root when this node processed the block, and comes as it is otherwise.
        ArkivRoots roots = new(_chain);
        BlockHeader processed = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakA).TestObject;
        _chain.MapRoot(processed.Hash!, TestItem.KeccakB);
        BlockHeader unknown = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakC).WithNumber(2).TestObject;
        ForkchoiceHeadProvider inner = new();

        BlockHeader? Head(BlockHeader? head)
        {
            inner.Head = head;
            // Read as its consumers read it, through the interface.
            IStateHeaderProvider provider = new ArkivStateHeaderProvider(inner, roots);
            return provider.ForkchoiceHead;
        }

        BlockHeader? translated = Head(processed);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(translated?.Hash, Is.EqualTo(processed.Hash));
            Assert.That(translated?.StateRoot, Is.EqualTo(TestItem.KeccakB));
            Assert.That(Head(unknown), Is.SameAs(unknown));
            Assert.That(Head(null), Is.Null);
        }
    }

    private sealed class ForkchoiceHeadProvider : IStateHeaderProvider
    {
        public BlockHeader? Head { get; set; }
        public BlockHeader? FindParentHeader(BlockHeader target) => null;
        public ulong FinalizedBlockNumber => 0;
        public BlockHeader? GetFinalizedHeader(ulong blockNumber) => null;
        public BlockHeader? ForkchoiceHead => Head;
    }
}
