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
        ITransactionProcessor evm = Substitute.For<ITransactionProcessor>();
        ArkivTransactionProcessor processor = new(evm, new ArkivBlockContext(), _chain);
        Transaction system = new SystemTransaction { SenderAddress = Address.SystemUser, To = TestItem.AddressA };

        processor.Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);

        evm.Received().Process(system, NullTxTracer.Instance, ExecutionOptions.Commit);
    }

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
    public void A_call_runs_natively_at_the_head(
        [Values] bool overrideNumber,
        [Values(ExecutionOptions.BuildUp | ExecutionOptions.SkipValidation | ExecutionOptions.SkipRollupFees | ExecutionOptions.SkipTxGasCaps, ExecutionOptions.CommitAndRestore)] ExecutionOptions options)
    {
        // eth_call uses BuildUp. eth_estimateGas uses CommitAndRestore.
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
        UseHoldingChain(live);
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
        UseHoldingChain(live);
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
        UseHoldingChain(live);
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
        UseHoldingChain(live);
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

    private static Transaction EntityNonceCall()
    {
        Address owner = TestItem.AddressA;
        return Build.A.Transaction.To(RabdiFixture.ArkivAddress).WithSenderAddress(owner).WithValue(0).WithGasLimit(1_000_000)
            .WithData(Bytes.FromHexString("0x36917bfd000000000000000000000000" + owner.ToString(false, false))).TestObject;
    }

    private static BlockHeader WithCallEnvironmentNumber(BlockHeader header)
    {
        BlockHeader overridden = header.Clone();
        overridden.Number += CallEnvironmentNumberOffset;
        return overridden;
    }

    private static BlockHeader CallHeader(BlockHeader header, bool overrideNumber) => overrideNumber ? WithCallEnvironmentNumber(header) : header;

    private void UseHoldingChain(Block canonicalHead)
    {
        _chain.Dispose();
        Dictionary<Hash256, Block> blocks = [];
        foreach (Block block in RabdiFixture.Blocks.Take(2)) blocks[block.Hash!] = block;
        IBlockTree tree = RabdiFixture.BlockTreeOver(blocks);
        tree.Head.Returns(canonicalHead);
        _chain = RabdiFixture.OpenChain(_directory, new MemDb(), tree, holdHeadBlock: true);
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
}
