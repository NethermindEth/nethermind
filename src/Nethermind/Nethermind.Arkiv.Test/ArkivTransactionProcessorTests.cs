// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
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
public class ArkivTransactionProcessorTests : RabdiTestBase
{
    private const string HeadOnly = "Arkiv serves state at the chain head only";

    /// <summary>What an <c>eth_call</c> and an <c>eth_estimateGas</c> run with.</summary>
    private static readonly ExecutionOptions[] CallOptions =
        [ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps, ExecutionOptions.CommitAndRestore];

    private ArkivChain _chain = null!;

    [SetUp]
    public void SetUp() => _chain = OpenNode(new MemDb());

    [TearDown]
    public void TearDown() => _chain?.Dispose(); // null when the test was ignored (RabdiFixture.IgnoreOnWindows)

    [Test]
    public void System_calls_go_to_the_evm()
    {
        // EIP-4788 and friends: a system transaction or, before EIP-8037, a plain transaction from SystemUser.
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivBlockContext context = new();
        ArkivTransactionProcessor processor = new(evm, context, _chain);
        Transaction system = new SystemTransaction { SenderAddress = Address.SystemUser, To = TestItem.AddressA };
        Transaction plain = Build.A.Transaction.WithSenderAddress(Address.SystemUser).To(TestItem.AddressA).TestObject;

        context.Begin(new ArkivBlockResult { StateRoot = Keccak.Zero, GasUsed = 0, RequestsEmpty = true, Receipts = [], Accounts = [], Entities = [] });
        processor.Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
        processor.Process(plain, NullTxTracer.Instance, ExecutionOptions.Commit);
        context.End();
        context.BeginBuild(new ArkivBuild(_chain.OpenBuildSession(RabdiFixture.Blocks[0].Header)));
        processor.Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
        context.End();

        using (Assert.EnterMultipleScope())
        {
            evm.Received(2).Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
            evm.Received(1).Process(plain, NullTxTracer.Instance, ExecutionOptions.Commit);
        }
    }

    /// <summary>Also from SystemUser, whose call the EVM would answer from a state Arkiv does not keep. The parent of a held head is no past block.</summary>
    [Test]
    public void A_call_off_the_head_is_refused(
        [Values("a past block", "a sibling of the head", "the head under another parent", "the head's parent under another parent")] string at,
        [Values] bool held,
        [ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        UseChainAt(B(3), held);
        _chain.ExecuteBlocks(1, 3);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(at switch
        {
            "a past block" => B(held ? 1 : 2).Header,
            "a sibling of the head" => RabdiFixture.Sibling(B(3)).Header,
            "the head under another parent" => Reparented(B(3)),
            _ => Reparented(B(2)),
        });

        TransactionResult[] results = [.. ((Address[])[TestItem.AddressA, Address.SystemUser]).Select(sender => processor.Process(EntityNonceCall(sender), NullTxTracer.Instance, options))];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(static r => r.TransactionExecuted), Has.All.False);
            Assert.That(results.Select(static r => r.ErrorDescription), Has.All.Contains(HeadOnly));
            evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
        }

        static BlockHeader Reparented(Block block)
        {
            BlockHeader header = new BlockOverride { Number = block.Number + 1 }.ApplyTo(block.Header);
            header.ParentHash = Hash256.Zero;
            return header;
        }
    }

    /// <summary>A block tree has no head until its genesis is processed.</summary>
    [Test]
    public void Without_a_canonical_head_a_call_runs_at_the_stores_head_only([ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        _chain.ExecuteBlocks(1, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CallAt(B(2).Header, options, new CallOutputTracer()).TransactionExecuted, Is.True);
            Assert.That(CallAt(B(1).Header, options, new CallOutputTracer()).ErrorDescription, Does.Contain(HeadOnly), "a past block");
            Assert.That(CallAt(RabdiFixture.Sibling(B(2)).Header, options, new CallOutputTracer()).ErrorDescription, Does.Contain(HeadOnly), "a sibling of the head");
        }
    }

    /// <summary>A block committed as it is imported takes the store past the canonical head until forkchoice follows.</summary>
    [Test]
    public void A_call_at_the_canonical_head_is_refused_while_the_store_is_past_it([ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        UseChainAt(B(1), hold: false);
        _chain.ExecuteBlocks(1, 2);

        Assert.That(CallAt(B(1).Header, options, new CallOutputTracer()).ErrorDescription, Does.Contain(HeadOnly).And.Contain($"head 2 ({B(2).Hash})"));
    }

    /// <summary>
    /// An entity create buys storage from the block number on, to max(expiresAt, number + minLifetime). The fixture's first
    /// create runs under the number it was mined at and overflows its expiry under the highest, both far above the head.
    /// </summary>
    [Test]
    public void A_call_at_the_head_runs_under_an_overridden_block_number(
        [Values("the committed head", "the held head", "the held head's parent")] string at,
        [ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        Block live = B(1);
        int head = at == "the held head's parent" ? 2 : 1;
        UseChainAt(B(head), hold: at != "the committed head");
        _chain.ExecuteBlocks(1, head);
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
            Assert.That(_chain.Head.Number, Is.EqualTo(at == "the held head" ? 0UL : 1UL), "no call moved the store");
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

    /// <summary>
    /// Off Arkiv's own block processor a replay runs a block's transactions and system calls with Commit, and a traced call
    /// adds SkipValidation: a native run would answer with outcomes the block never gave them.
    /// </summary>
    [TestCase(ExecutionOptions.Commit)]
    [TestCase(ExecutionOptions.SkipValidationAndCommit)]
    [TestCase(ExecutionOptions.SkipValidationAndCommit | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps)]
    public void A_replay_outside_a_block_is_refused_at_the_head(ExecutionOptions options)
    {
        UseChainAt(B(1), hold: false);
        _chain.Execute(B(1), commit: true);
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(B(1).Header);
        Transaction system = new SystemTransaction { SenderAddress = Address.SystemUser, To = TestItem.AddressA, GasLimit = 30_000_000 };

        TransactionResult[] results = [.. ((Transaction[])[.. B(1).Transactions, system, EntityNonceCall(Address.SystemUser)]).Select(tx => processor.Process(tx, NullTxTracer.Instance, options))];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(results.Select(static r => r.ErrorDescription), Has.All.EqualTo(ArkivTransactionProcessor.NotTraceable));
            Assert.That(results.Select(static r => r.TransactionExecuted), Has.All.False);
            evm.DidNotReceiveWithAnyArgs().Process(default!, default!, default);
        }
    }

    [Test]
    public void A_call_runs_natively_at_the_head_without_moving_the_store([Values] bool held, [ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        UseChainAt(B(1), held);
        _chain.Execute(B(1), commit: true);
        CallOutputTracer tracer = new();

        TransactionResult result = CallAt(B(1).Header, options, tracer);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.TransactionExecuted, Is.True, result.ErrorDescription);
            Assert.That(tracer.StatusCode, Is.EqualTo(StatusCode.Success));
            Assert.That(tracer.ReturnValue, Is.EqualTo(new byte[32]), "a fresh owner has minted no entity");
            Assert.That(_chain.Head, Is.EqualTo(held ? (0UL, RabdiFixture.GenesisHash) : (1UL, B(1).Hash!)));
        }
    }

    [Test]
    public void A_stale_held_result_is_not_used_after_native_adoption([ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        UseChainAt(B(1), hold: true);
        _chain.Execute(B(1), commit: true);
        ArkivNative.Adopt(_chain.Handle, B(1).Hash!.Bytes);

        Assert.That(CallAt(B(1).Header, options, new CallOutputTracer()).ErrorDescription, Does.Contain(HeadOnly));
    }

    private TransactionResult CallAt(BlockHeader header, ExecutionOptions options, CallOutputTracer tracer, Address? owner = null)
    {
        ArkivTransactionProcessor processor = new(Substitute.For<ITransactionProcessor>(), new ArkivBlockContext(), _chain);
        processor.SetBlockExecutionContext(header);
        return processor.Process(EntityNonceCall(owner ?? TestItem.AddressA), tracer, options);
    }

    private static Transaction EntityNonceCall(Address owner) =>
        Build.A.Transaction.To(RabdiFixture.ArkivAddress).WithSenderAddress(owner).WithValue(0).WithGasLimit(1_000_000)
            .WithData(Bytes.FromHexString("0x36917bfd000000000000000000000000" + owner.ToString(false, false))).TestObject;

    /// <summary>Reopens the chain over a block tree whose canonical head is <paramref name="canonicalHead"/>.</summary>
    private IBlockTree UseChainAt(Block canonicalHead, bool hold)
    {
        _chain.Dispose();
        IBlockTree tree = RabdiFixture.BlockTreeOver(_tree);
        tree.Head.Returns(canonicalHead);
        _chain = OpenNode(new MemDb(), holdHeadBlock: hold, blockTree: tree);
        return tree;
    }

    /// <summary>
    /// The nonce of an owner who minted entities before the child, and mints more in it, tells the two states and a fresh
    /// account apart. A call that a new head overtakes is still answered, from the state of its own block.
    /// </summary>
    [Test]
    public void A_held_child_is_called_at_its_parent_state_and_at_its_own_once_adopted([ValueSource(nameof(CallOptions))] ExecutionOptions options)
    {
        (int child, Address owner) = RepeatedOwnerBlock();
        Block parent = RabdiFixture.Blocks[child - 1], held = RabdiFixture.Blocks[child], next = RabdiFixture.Blocks[child + 1];
        IBlockTree tree = UseChainAt(held, hold: true);
        _chain.ExecuteBlocks(1, child + 1);

        ulong? parentNonce = EntityNonceAt(held.Header, owner, options), overtakenNonce = EntityNonceAt(parent.Header, owner, options);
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
            Assert.That(overtakenNonce, Is.EqualTo(1UL), "the parent's state at the parent, once the child is the head");
            Assert.That(EntityNonceAt(held.Header, owner, options), Is.EqualTo(2UL), "the child's own state at the child, once the next block is the head");
            Assert.That(EntityNonceAt(parent.Header, owner, options), Is.Null, "two blocks below the head");
        }
    }

    /// <summary>The first block with an entity <c>execute</c> from a sender who ran one in an earlier block.</summary>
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
        CallOutputTracer tracer = new();
        TransactionResult result = CallAt(header, options, tracer, owner);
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
        // State retention anchors on the forkchoice head, by its state root.
        ArkivRoots roots = new(_chain);
        BlockHeader processed = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakA).TestObject;
        _chain.MapRoot(processed.Hash!, TestItem.KeccakB);
        BlockHeader unknown = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakC).WithNumber(2).TestObject;
        ForkchoiceHeadProvider inner = new();

        BlockHeader? Head(BlockHeader? head)
        {
            inner.Head = head;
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
