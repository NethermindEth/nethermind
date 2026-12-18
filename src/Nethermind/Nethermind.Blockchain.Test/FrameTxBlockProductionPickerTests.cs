// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;
using System;
using System.Collections.Generic;

namespace Nethermind.Blockchain.Test;

[TestFixture]
public class FrameTxBlockProductionPickerTests
{
    private const ulong AccountNonce = 5;

    // Eip8141Prototype leaves EIP-8250 off, and both the validator and the processor reject nonce_keys there.
    private static readonly IReleaseSpec KeyedNonceSpec = new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsEip8250Enabled = true };

    private static BlockProcessor.BlockProductionTransactionPicker CreatePicker(IReleaseSpec? spec = null)
    {
        ISpecProvider specProvider = new TestSingleReleaseSpecProvider(spec ?? Eip8141Prototype.Instance);
        return new BlockProcessor.BlockProductionTransactionPicker(specProvider, BlocksConfig.DefaultMaxTxKilobytes);
    }

    private static IReadOnlyStateProvider StateWithAccountNonce()
    {
        IReadOnlyStateProvider state = Substitute.For<IReadOnlyStateProvider>();
        state.GetNonce(TestItem.AddressA).Returns(AccountNonce);
        return state;
    }

    private static Transaction FrameTx(ulong nonce, UInt256[]? nonceKeys, ulong executionGasLimit, ulong stateGasLimit) => new()
    {
        Type = TxType.FrameTx,
        ChainId = 1,
        Nonce = nonce,
        NonceKeys = nonceKeys,
        SenderAddress = TestItem.AddressA,
        Frames =
        [
            new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null,
                executionGasLimit, stateGasLimit, UInt256.Zero, default),
        ],
        FrameSignatures = [],
        GasPrice = 1,
        DecodedMaxFeePerGas = 1,
    };

    [TestCase(TxType.EIP1559, AccountNonce, BlockProcessor.TxAction.Skip, "Sender is contract",
        TestName = "Contract sender and no funds skip an ordinary transaction")]
    [TestCase(TxType.FrameTx, AccountNonce, BlockProcessor.TxAction.Add, null,
        TestName = "Contract sender and no funds admit a frame transaction")]
    [TestCase(TxType.FrameTx, AccountNonce + 1, BlockProcessor.TxAction.Skip, "Invalid nonce - expected 5",
        TestName = "The account nonce still gates a frame transaction")]
    public void Sender_account_checks(TxType txType, ulong nonce, BlockProcessor.TxAction expectedAction, string? expectedReason)
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker();

        IReadOnlyStateProvider state = StateWithAccountNonce();
        state.HasCode(TestItem.AddressA).Returns(true);
        state.GetCode(TestItem.AddressA).Returns(new byte[] { 0x60, 0x00 });
        state.GetBalance(TestItem.AddressA).Returns(UInt256.Zero);

        Transaction tx = Build.A.Transaction
            .WithType(txType)
            .WithSenderAddress(TestItem.AddressA)
            .WithNonce(nonce)
            .WithGasLimit(100_000)
            .TestObject;

        if (txType == TxType.FrameTx)
        {
            // A frame transaction the picker cannot price is skipped on its gas budget before it ever
            // reaches the sender-account checks under test.
            tx.Frames = [new TxFrame(FrameMode.Verify, FrameFlags.ApproveExecutionAndPayment, target: null, gasLimit: 100_000, UInt256.Zero, default)];
            tx.FrameSignatures = [];
        }

        Block block = Build.A.Block.WithGasLimit(30_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(block, tx, new HashSet<Transaction>(), state, block.GasUsed, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Action, Is.EqualTo(expectedAction));
            Assert.That(args.Reason, expectedReason is null ? Is.Empty.Or.Null : Is.EqualTo(expectedReason));
        }
    }

    [TestCase(0UL, BlockProcessor.TxAction.Add)]
    [TestCase(600_000UL, BlockProcessor.TxAction.Skip)]
    public void Frame_transaction_is_checked_against_each_remaining_block_dimension(
        ulong cumulativeStateGas,
        BlockProcessor.TxAction expectedAction)
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker();
        IReadOnlyStateProvider state = StateWithAccountNonce();

        Transaction tx = FrameTx(AccountNonce, nonceKeys: null, executionGasLimit: 500_000, stateGasLimit: 500_000);
        Block block = Build.A.Block.WithGasLimit(1_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
            block,
            tx,
            new HashSet<Transaction>(),
            state,
            cumulativeBlockExecutionGas: 0,
            cumulativeStateGas);

        Assert.That(args.Action, Is.EqualTo(expectedAction));
    }

    /// <remarks>21,000 is the smallest an ordinary transaction can be, not the smallest a block can still fit:
    /// an EIP-8141 frame transaction reserves from its own 12,000 intrinsic cost.</remarks>
    [TestCase(20_000UL, BlockProcessor.TxAction.Add, null,
        TestName = "A frame transaction reserving below the legacy floor is still selected")]
    [TestCase(10_000UL, BlockProcessor.TxAction.Stop, "Block full",
        TestName = "Below the smallest frame transaction the enumeration stops")]
    public void Selection_does_not_stop_at_the_legacy_intrinsic_floor(
        ulong gasRemaining,
        BlockProcessor.TxAction expectedAction,
        string? expectedReason)
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker();

        // A funded contract sender, which only a frame transaction can pay for.
        IReadOnlyStateProvider state = StateWithAccountNonce();
        state.HasCode(TestItem.AddressA).Returns(true);
        state.GetCode(TestItem.AddressA).Returns(new byte[] { 0x60, 0x00 });

        Transaction tx = FrameTx(AccountNonce, nonceKeys: null, executionGasLimit: 1_000, stateGasLimit: 0);
        Block block = Build.A.Block.WithGasLimit(30_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
            block,
            tx,
            new HashSet<Transaction>(),
            state,
            cumulativeBlockExecutionGas: (ulong)block.Header.GasLimit - gasRemaining,
            cumulativeBlockStateGas: 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(tx, Eip8141Prototype.Instance, out ulong reservation, out _), Is.True);
            Assert.That(reservation, Is.LessThan(GasCostOf.Transaction), "the fixture must reserve below the legacy floor, or this pins nothing");
            Assert.That(args.Action, Is.EqualTo(expectedAction));
            Assert.That(args.Reason, expectedReason is null ? Is.Empty.Or.Null : Is.EqualTo(expectedReason));
        }
    }

    [Test]
    public void Execution_headroom_is_measured_from_cumulative_execution_not_the_block_maximum()
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker();
        IReadOnlyStateProvider state = StateWithAccountNonce();

        Transaction tx = FrameTx(AccountNonce, nonceKeys: null, executionGasLimit: 500_000, stateGasLimit: 0);
        Block block = Build.A.Block.WithGasLimit(1_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
            block,
            tx,
            new HashSet<Transaction>(),
            state,
            cumulativeBlockExecutionGas: 100_000,
            cumulativeBlockStateGas: 600_000);

        Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Add));
    }

    // EIP-8250 moves a keyed transaction's replay protection into NONCE_MANAGER, so nonce_seq is
    // unrelated to the sender's account nonce; only the empty set still means the account nonce.
    [TestCase(false, BlockProcessor.TxAction.Skip, TestName = "The account-nonce domain still gates on the account nonce")]
    [TestCase(true, BlockProcessor.TxAction.Add, TestName = "A keyed nonce domain is not gated on the account nonce")]
    public void Keyed_nonce_frame_transaction_is_not_gated_on_the_account_nonce(bool keyedDomain, BlockProcessor.TxAction expectedAction)
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker(KeyedNonceSpec);
        using KeyedNonceStateScope scope = KeyedNonceState();

        // A fresh sequence, which the account nonce of 5 cannot coincide with.
        Transaction tx = FrameTx(nonce: 0, keyedDomain ? [UInt256.One] : [], executionGasLimit: 100_000, stateGasLimit: 0);
        Block block = Build.A.Block.WithGasLimit(30_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
            block, tx, new HashSet<Transaction>(), scope.State, block.GasUsed, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Action, Is.EqualTo(expectedAction));
            // Pins the negative control to the nonce gate: the earlier Skip exits would report otherwise.
            Assert.That(args.Reason, expectedAction == BlockProcessor.TxAction.Skip
                ? Is.EqualTo($"Invalid nonce - expected {AccountNonce}")
                : Is.Empty.Or.Null);
        }
    }

    /// <summary>Overlapping key sets do not compete in the pool, so both are current at head and both are offered;
    /// only the picker reading the block's evolving state stops the second.</summary>
    [TestCase(1ul, TestName = "A keyed candidate is skipped once this block consumed the first key of its set")]
    [TestCase(2ul, TestName = "A keyed candidate is skipped once this block consumed a later key of its set")]
    public void A_keyed_candidate_is_skipped_once_this_block_consumed_one_of_its_keys(ulong consumedKey)
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker(KeyedNonceSpec);
        using KeyedNonceStateScope scope = KeyedNonceState();
        Block block = Build.A.Block.WithGasLimit(30_000_000).TestObject;
        HashSet<Transaction> inBlock = [];

        Transaction first = FrameTx(nonce: 0, [(UInt256)consumedKey], executionGasLimit: 100_000, stateGasLimit: 0);
        BlockProcessor.AddingTxEventArgs firstArgs = picker.CanAddTransaction(
            block, first, inBlock, scope.State, block.GasUsed, 0);
        Assert.That(firstArgs.Action, Is.EqualTo(BlockProcessor.TxAction.Add));

        inBlock.Add(first);
        KeyedNonceManager.ConsumeNonceSet(scope.State, TestItem.AddressA, [(UInt256)consumedKey], nonceSeq: 0);

        // Shares a key with the transaction already in the block, so its set can no longer be consumed.
        Transaction second = FrameTx(nonce: 0, [UInt256.One, (UInt256)2], executionGasLimit: 100_000, stateGasLimit: 0);
        BlockProcessor.AddingTxEventArgs secondArgs = picker.CanAddTransaction(
            block, second, inBlock, scope.State, block.GasUsed, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secondArgs.Action, Is.EqualTo(BlockProcessor.TxAction.Skip));
            // Names the key that actually disagrees: when it is the later one, the set's first key is still current.
            Assert.That(secondArgs.Reason, Is.EqualTo($"Invalid nonce sequence - key {consumedKey} expected 1"));
        }
    }

    [Test]
    public void A_keyed_candidate_is_skipped_while_the_nonce_manager_lacks_its_code()
    {
        BlockProcessor.BlockProductionTransactionPicker picker = CreatePicker(KeyedNonceSpec);
        using KeyedNonceStateScope scope = KeyedNonceState(nonceManagerCode: false);

        // Key 1 at sequence 0 reads as unused, so only the manager's code can skip it.
        Transaction tx = FrameTx(nonce: 0, [UInt256.One], executionGasLimit: 100_000, stateGasLimit: 0);
        Block block = Build.A.Block.WithGasLimit(30_000_000).TestObject;

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(
            block, tx, new HashSet<Transaction>(), scope.State, block.GasUsed, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.Action, Is.EqualTo(BlockProcessor.TxAction.Skip));
            Assert.That(args.Reason, Is.EqualTo($"Invalid nonce sequence - {FrameTxValidation.NonceManagerCodeMismatch}"));
        }
    }

    private static KeyedNonceStateScope KeyedNonceState(bool nonceManagerCode = true)
    {
        IWorldState state = TestWorldStateFactory.CreateForTest();
        IDisposable scope = state.BeginScope(IWorldState.PreGenesis);
        state.CreateAccount(TestItem.AddressA, UInt256.Zero, AccountNonce);
        state.CreateAccount(Eip8250Constants.NonceManagerAddress, UInt256.Zero, 1);
        if (nonceManagerCode)
        {
            state.InsertCode(Eip8250Constants.NonceManagerAddress, Eip8250Constants.NonceManagerCode, KeyedNonceSpec);
        }

        state.Commit(KeyedNonceSpec);
        state.CommitTree(0);
        return new KeyedNonceStateScope(state, scope);
    }

    private readonly record struct KeyedNonceStateScope(IWorldState State, IDisposable Scope) : IDisposable
    {
        public void Dispose() => Scope.Dispose();
    }
}
