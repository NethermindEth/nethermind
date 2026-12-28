// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <summary>
    /// Applies EIP-8360 on entry to a frame under a spec that enables it, before the frame's credit.
    /// </summary>
    /// <remarks>
    /// Records a <c>TCREATE</c> frame's account, sets <see cref="VmState{TGasPolicy}.IsTransientCreateContext"/>,
    /// and prices the frame's value transfer with the balance-change tables.
    /// </remarks>
    /// <returns><see langword="false"/> when the frame cannot pay the charges.</returns>
    private bool TryEnterTransientCreateFrame(VmState<TGasPolicy> frame)
    {
        ref readonly StackAccessTracker tracker = ref frame.AccessTracker;
        Address account = frame.Env.ExecutingAccount;
        if (frame.ExecutionType == ExecutionType.TCREATE)
        {
            // EIP-8360's original balance is the one at the start of the transaction, before any earlier funding in it.
            tracker.WasTransientlyCreated(account, _worldState.GetOriginalBalance(account));
            frame.IsTransientCreateContext = true;
            return TryChargeTransientCreateTransfer(frame, isNewTransientCreate: true);
        }

        if (tracker.TransientCreates is null)
        {
            frame.IsTransientCreateContext = false;
            return true;
        }

        frame.IsTransientCreateContext = tracker.IsTransientCreate(_worldState, account, out _);
        return TryChargeTransientCreateTransfer(frame, isNewTransientCreate: false);
    }

    /// <summary>
    /// Applies the EIP-8360 balance-change gas tables to the value a frame moves on entry.
    /// </summary>
    /// <remarks>
    /// Runs in the entered frame, before its credit, so a revert or halt of the frame undoes the charges' state
    /// effects together with the transfer. The caller's debit has already been applied by the parent or the processor.
    /// </remarks>
    /// <param name="frame">The frame being entered.</param>
    /// <param name="isNewTransientCreate">The frame is the <c>TCREATE</c> creating its account, whose nonce is not yet set.</param>
    /// <returns><see langword="false"/> when the frame cannot pay the charges.</returns>
    private bool TryChargeTransientCreateTransfer(VmState<TGasPolicy> frame, bool isNewTransientCreate)
    {
        ExecutionEnvironment env = frame.Env;
        ref readonly UInt256 value = ref env.Value;
        // TRANSACTION frames count too: an EIP-8141 frame can fund a TCREATE account created by an earlier frame.
        if (value.IsZero || !frame.ExecutionType.CreditsBalance())
            return true;

        return TryChargeTransientCreateTransfer(frame, ref frame.Gas, env.Caller, env.ExecutingAccount, in value, isNewTransientCreate);
    }

    internal bool TryChargeTransientCreateTransfer(VmState<TGasPolicy> frame, ref TGasPolicy gas, Address from, Address to, in UInt256 value, bool isNewTransientCreate)
    {
        TransientCreateRefunds refunds = new(frame.InitialStateGasUsed, IsTracingRefunds ? _txTracer : null);
        bool paid = TryChargeTransientCreateTransfer(_worldState, Spec, in frame.AccessTracker, ref gas, ref refunds, from, to, in value, isNewTransientCreate);
        refunds.ApplyTo(frame);
        return paid;
    }

    internal struct TransientCreateRefunds(long stateGasFloor, ITxTracer? tracer)
    {
        public long Refund { get; private set; }
        private long _advanced;

        public void RefundWrite()
        {
            Refund += (long)Eip8038Constants.AccountWrite;
            tracer?.ReportRefund((long)Eip8038Constants.AccountWrite);
        }

        public void RefundState(ref TGasPolicy gas) =>
            _advanced += CreditStateGasRefund(ref gas, TGasPolicy.GetNewAccountStateCost(), stateGasFloor, trackSpillRefund: true);

        public readonly void ApplyTo(VmState<TGasPolicy> frame)
        {
            frame.Refund += Refund;
            frame.StateGasRefundAdvanced += _advanced;
        }
    }

    internal static bool TryChargeTransientCreateTransfer(IWorldState worldState, IReleaseSpec spec, in StackAccessTracker tracker,
        ref TGasPolicy gas, ref TransientCreateRefunds refunds, Address from, Address to, in UInt256 value, bool isNewTransientCreate)
    {
        if (from.Equals(to))
            return true;

        if (tracker.IsTransientCreate(worldState, from, out UInt256 original))
        {
            UInt256 fromBalance = worldState.GetBalance(from);
            if (!TryChargeTransientCreateBalanceChange(spec, ref gas, ref refunds, in original, fromBalance + value, in fromBalance))
                return false;
        }

        // The new account's nonce is not yet set, so IsTransientCreate cannot see it yet.
        if (isNewTransientCreate ? tracker.TransientCreates!.TryGetValue(to, out original) : tracker.IsTransientCreate(worldState, to, out original))
        {
            UInt256 toBalance = worldState.GetBalance(to);
            if (!TryChargeTransientCreateBalanceChange(spec, ref gas, ref refunds, in original, in toBalance, toBalance + value))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Charges or refunds gas for a balance change of an EIP-8360 <c>TCREATE</c> account.
    /// </summary>
    /// <remarks>
    /// State gas: <c>STATE_BYTES_PER_NEW_ACCOUNT × CPSB</c> is charged when a zero original balance first becomes
    /// non-zero and refilled when it returns to zero. Regular gas: <c>ACCOUNT_WRITE</c> is charged on the first move
    /// away from the original balance and refunded when it is restored.
    /// </remarks>
    /// <returns><see langword="false"/> when <paramref name="gas"/> cannot pay the charge.</returns>
    internal bool TryChargeTransientCreateBalanceChange(VmState<TGasPolicy> frame, ref TGasPolicy gas, in UInt256 original, in UInt256 current, in UInt256 next)
    {
        TransientCreateRefunds refunds = new(frame.InitialStateGasUsed, IsTracingRefunds ? _txTracer : null);
        bool paid = TryChargeTransientCreateBalanceChange(Spec, ref gas, ref refunds, in original, in current, in next);
        refunds.ApplyTo(frame);
        return paid;
    }

    private static bool TryChargeTransientCreateBalanceChange(IReleaseSpec spec, ref TGasPolicy gas, ref TransientCreateRefunds refunds,
        in UInt256 original, in UInt256 current, in UInt256 next)
    {
        if (current == next)
            return true;

        // Execution gas first so an execution-gas OOG does not spill state gas.
        if (spec.IsEip8038Enabled)
        {
            if (current == original)
            {
                if (!TGasPolicy.UpdateGas(ref gas, Eip8038Constants.AccountWrite))
                    return false;
            }
            else if (next == original)
            {
                refunds.RefundWrite();
            }
        }

        if (spec.IsEip8037Enabled && original.IsZero)
        {
            if (current.IsZero)
            {
                if (!TGasPolicy.TryConsumeStateGas(ref gas, TGasPolicy.GetNewAccountStateCost()))
                    return false;
            }
            else if (next.IsZero)
            {
                refunds.RefundState(ref gas);
            }
        }

        return true;
    }
}
