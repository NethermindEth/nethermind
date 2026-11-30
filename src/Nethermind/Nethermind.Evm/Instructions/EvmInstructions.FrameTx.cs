// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

/// <summary>EIP-8141 frame introspection and approval opcodes.
/// Each exceptional-halts outside a frame transaction, where <see cref="FrameTxContext"/> is absent.</summary>
public static unsafe partial class EvmInstructions
{
    /// <summary>APPROVE (0xaa): apply the approval scope to the transaction context and exit the call frame successfully.</summary>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionApprove<TGasPolicy>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        // Spec stack order (top to bottom): offset, length, scope.
        if (!stack.PopUInt256(out UInt256 offset, out UInt256 length, out UInt256 scope))
            return EvmExceptionType.StackUnderflow;

        if (!ChargeApproveReturnDataBeforeRefusal(ref gas, in offset, in length, vm))
        {
            return EvmExceptionType.OutOfGas;
        }

        TxFrame frame = ctx.CurrentFrame;

        // EIP-7906 forbids the call, not the permission bits: an ASSERT frame may carry an approval
        // scope it never exercises, so the ban belongs here rather than in envelope validation.
        if (frame.Mode == FrameMode.Assert) return EvmExceptionType.BadInstruction;

        Address resolvedTarget = ctx.ResolvedTarget(ctx.CurrentFrameIndex);

        // Only the resolved target (or a DELEGATECALL from it, which preserves ADDRESS) may approve.
        if (!vm.VmState.Env.ExecutingAccount.Equals(resolvedTarget))
            goto Reject;

        if (scope > (byte)TxFrame.ApproveScopeMask) goto Reject;

        FrameApprovalOutcome outcome = ctx.PlanApproval((FrameFlags)scope.u0, resolvedTarget, vm.WorldState, out FrameApprovalPlan plan);
        if (outcome != FrameApprovalOutcome.Approved)
        {
            if (outcome == FrameApprovalOutcome.Rejected) goto Reject;
            return EvmExceptionType.OutOfGas;
        }

        Span<byte> returnData = vm.VmState.Memory.LoadSpanAfterGas(in offset, in length);

        // Charged immediately before the consumption that writes the new state, after every execution charge.
        long nonceStateGas = ctx.NonceStateGas<TGasPolicy>(in plan, vm.WorldState);
        if (nonceStateGas != 0 && !TGasPolicy.TryConsumeStateGas(ref gas, nonceStateGas))
        {
            return EvmExceptionType.OutOfGas;
        }

        // EIP-8141: the approval takes effect here, journaled with the world-state writes it makes, so a
        // nested revert between this and the end of the frame discards both together.
        ctx.ApplyApproval(in plan, resolvedTarget, vm.WorldState, vm.Spec, in vm.VmState.AccessTracker);

        vm.ReturnData = returnData.ToArray();
        // Stop (not None): APPROVE exits the current call frame successfully, and dispatch requires
        // a non-None status from any handler that stages ReturnData.
        return EvmExceptionType.Stop;

    Reject:
        // A rejected approval reverts with no data; Revert status requires staged return data.
        vm.ReturnData = Array.Empty<byte>();
        return EvmExceptionType.Revert;
    }

    /// <summary>EIP-8141: APPROVE charges the memory expansion of its return-data region like RETURN, and before
    /// any refusal check, so a refused approval still pays for the region it names.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ChargeApproveReturnDataBeforeRefusal<TGasPolicy>(ref TGasPolicy gas, in UInt256 offset, in UInt256 length, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        => TGasPolicy.UpdateMemoryCost(ref gas, in offset, in length, ref vm.VmState.Memory);

    /// <summary>TXPARAM (0xb0): read a transaction-scoped field.</summary>
    /// <typeparam name="TEip8250">Whether the fork defines the keyed-nonce indices 0x0D through 0x10.</typeparam>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static EvmExceptionType InstructionTxParam<TGasPolicy, TTracingInst, TEip8250>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TEip8250 : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        if (!stack.PopUInt256(out UInt256 param)) return EvmExceptionType.StackUnderflow;
        if (!param.IsUint64 || param.u0 > 0x10) return EvmExceptionType.BadInstruction;

        byte[]?[]? blobHashes = vm.TxExecutionContext.BlobVersionedHashes;
        return param.u0 switch
        {
            0x00 => stack.PushUInt32<TTracingInst, OnFlag>((uint)TxType.FrameTx),
            0x01 => stack.PushUInt256<TTracingInst>(ctx.Nonce),
            0x02 => stack.PushAddress<TTracingInst>(ctx.Sender),
            0x03 => stack.PushUInt256<TTracingInst>(ctx.MaxPriorityFeePerGas),
            0x04 => stack.PushUInt256<TTracingInst>(ctx.MaxFee),
            // 0x05 and 0x06 are undefined: the envelope has no per-gas fee caps, and max_cost depends on the
            // including block's base fees.
            0x07 => stack.PushUInt256<TTracingInst>((UInt256)(blobHashes?.Length ?? 0)),
            0x08 => stack.PushBytes<TTracingInst>(ctx.SigHash.BytesAsSpan),
            0x09 => stack.PushUInt256<TTracingInst>((UInt256)ctx.Frames.Length),
            0x0A => stack.PushUInt256<TTracingInst>((UInt256)ctx.CurrentFrameIndex),
            0x0B => stack.PushUInt256<TTracingInst>((UInt256)(ctx.IsProofFormat ? ctx.ProofFrameCount : ctx.Signatures.Length)),
            0x0C => stack.PushUInt256<TTracingInst>((UInt256)(ulong)Math.Max(0, TGasPolicy.GetStateReservoir(in gas))),
            0x0D when TEip8250.IsActive => stack.PushUInt256<TTracingInst>(ctx.LegacyNonce),
            0x0E when TEip8250.IsActive => stack.PushUInt256<TTracingInst>((UInt256)(ctx.NonceKeys?.Length ?? 0)),
            0x0F when TEip8250.IsActive => stack.PushBytes<TTracingInst>(ctx.NonceKeysHash.BytesAsSpan),
            0x10 when TEip8250.IsActive => stack.PushUInt256<TTracingInst>(ctx.NonceKeys is [var firstKey, ..] ? firstKey : UInt256.Zero),
            _ => EvmExceptionType.BadInstruction,
        };
    }

    /// <summary>FRAMEDATALOAD (0xb1): load a 32-byte word from another frame's data.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionFrameDataLoad<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        // Spec stack order: offset on top, frameIndex second (matching CALLDATALOAD).
        if (!stack.PopUInt256(out UInt256 offset, out UInt256 frameIndex)) return EvmExceptionType.StackUnderflow;
        if (!frameIndex.IsUint64 || frameIndex.u0 >= (ulong)ctx.Frames.Length) return EvmExceptionType.BadInstruction;
        if (!CanReadFrameData(ctx, (int)frameIndex.u0)) return EvmExceptionType.BadInstruction;

        ReadOnlySpan<byte> data = ctx.Frames[(int)frameIndex.u0].Data.Span;
        if (!offset.IsUint64 || offset.u0 >= (uint)data.Length)
        {
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        uint available = (uint)data.Length - (uint)offset.u0;
        uint copiedLength = available >= 32 ? 32u : available;
        return stack.PushRightPaddedBytes<TTracingInst>(
            ref Unsafe.Add(ref MemoryMarshal.GetReference(data), (nint)offset.u0),
            copiedLength);
    }

    /// <summary>FRAMEDATACOPY (0xb2): copy another frame's data into memory (CALLDATACOPY semantics).</summary>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionFrameDataCopy<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        // Spec stack order: memOffset, dataOffset, length, frameIndex (top to bottom, matching CALLDATACOPY).
        if (!stack.PopUInt256(out UInt256 memOffset, out UInt256 dataOffset, out UInt256 length, out UInt256 frameIndex))
            return EvmExceptionType.StackUnderflow;
        if (frameIndex >= (UInt256)ctx.Frames.Length) return EvmExceptionType.BadInstruction;
        if (!CanReadFrameData(ctx, (int)frameIndex.u0)) return EvmExceptionType.BadInstruction;

        return DataCopyCore<TGasPolicy, TTracingInst>(vm, ref gas, in memOffset, in dataOffset, in length, ctx.Frames[(int)frameIndex.u0].Data.Span);
    }

    /// <summary>FRAMEPARAM (0xb3): read a frame-scoped field.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionFrameParam<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        // Spec stack order: frameIndex on top, param second.
        if (!stack.PopUInt256(out UInt256 frameIndex, out UInt256 param)) return EvmExceptionType.StackUnderflow;
        if (!frameIndex.IsUint64 || frameIndex.u0 >= (ulong)ctx.Frames.Length) return EvmExceptionType.BadInstruction;
        if (!param.IsUint64 || param.u0 > 0x0B) return EvmExceptionType.BadInstruction;

        int index = (int)frameIndex.u0;
        TxFrame frame = ctx.Frames[index];
        return param.u0 switch
        {
            0x00 => stack.PushAddress<TTracingInst>(ctx.ResolvedTarget(index)),
            0x01 => stack.PushUInt256<TTracingInst>((UInt256)frame.ExecutionGasLimit),
            0x02 => stack.PushUInt32<TTracingInst, OnFlag>((byte)frame.Mode),
            0x03 => stack.PushUInt32<TTracingInst, OnFlag>((byte)frame.Flags),
            0x04 => stack.PushUInt256<TTracingInst>((UInt256)frame.Data.Length),
            0x05 => FrameStatus<TTracingInst>(ctx, index, ref stack),
            0x06 => stack.PushUInt32<TTracingInst, OnFlag>((byte)frame.AllowedApproveScope),
            0x07 => stack.PushUInt32<TTracingInst, OnFlag>((uint)(frame.IsAtomicBatch ? 1 : 0)),
            0x08 => stack.PushUInt256<TTracingInst>(frame.Value),
            0x09 => stack.PushUInt256<TTracingInst>((UInt256)frame.StateGasLimit),
            0x0A => FrameExecutionGasUsed<TTracingInst>(ctx, index, ref stack),
            0x0B => FrameStateGasUsed<TTracingInst>(ctx, index, ref stack),
            _ => EvmExceptionType.BadInstruction,
        };
    }

    private static EvmExceptionType FrameExecutionGasUsed<TTracingInst>(FrameTxContext ctx, int index, ref EvmStack stack)
        where TTracingInst : struct, IFlag
    {
        if (!ctx.IsFrameCompleted(index)) return EvmExceptionType.BadInstruction;
        return stack.PushUInt256<TTracingInst>((UInt256)ctx.ExecutionGasUsedFor(index));
    }

    private static EvmExceptionType FrameStateGasUsed<TTracingInst>(FrameTxContext ctx, int index, ref EvmStack stack)
        where TTracingInst : struct, IFlag
    {
        if (!ctx.IsFrameCompleted(index)) return EvmExceptionType.BadInstruction;
        return stack.PushUInt256<TTracingInst>((UInt256)ctx.StateGasUsedFor(index));
    }

    private static EvmExceptionType FrameStatus<TTracingInst>(FrameTxContext ctx, int index, ref EvmStack stack)
        where TTracingInst : struct, IFlag
    {
        if (!ctx.IsFrameCompleted(index)) return EvmExceptionType.BadInstruction;
        // 0 failure, 1 success, 2 skipped by a failed atomic batch.
        uint status = ctx.WasFrameSkipped(index) ? 2u : ctx.HasFrameSucceeded(index) ? 1u : 0u;
        return stack.PushUInt32<TTracingInst, OnFlag>(status);
    }

    /// <summary>EIP-8141 <c>frame_data</c>: a proof frame's data is readable only by a VERIFY frame, and only with the read flag.</summary>
    private static bool CanReadFrameData(FrameTxContext ctx, int targetIndex)
    {
        TxFrame current = ctx.Frames[ctx.CurrentFrameIndex];
        TxFrame target = ctx.Frames[targetIndex];
        return current.Mode != FrameMode.Proof
            && (target.Mode != FrameMode.Proof || (current.Mode == FrameMode.Verify && (target.Flags & FrameFlags.ProofRead) != 0));
    }

    /// <summary>SIGPARAM (0xb4): read a signature-scoped field; PROOFPARAM once EIP-8141 PROOF mode is enabled.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionSigParam<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (vm.Spec.IsEip8141ProofModeEnabled) return InstructionProofParam<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);

        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        // Spec stack order: signatureIndex on top, param second.
        if (!stack.PopUInt256(out UInt256 signatureIndex, out UInt256 param)) return EvmExceptionType.StackUnderflow;
        if (!signatureIndex.IsUint64 || signatureIndex.u0 >= (ulong)ctx.Signatures.Length) return EvmExceptionType.BadInstruction;
        if (!param.IsUint64 || param.u0 > 0x03) return EvmExceptionType.BadInstruction;

        int index = (int)signatureIndex.u0;
        TxFrameSignature signature = ctx.Signatures[index];

        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return param.u0 switch
        {
            0x00 => signature.Scheme == TxFrameSignature.SchemeArbitrary
                ? EvmExceptionType.BadInstruction
                : stack.PushAddress<TTracingInst>(ctx.ResolvedSigner(index)),
            0x01 => stack.PushUInt32<TTracingInst, OnFlag>(signature.Scheme),
            0x02 => signature.Msg.IsEmpty
                ? stack.PushZero<TTracingInst, OnFlag>()
                : stack.PushBytes<TTracingInst>(signature.Msg.Span),
            0x03 => signature.Scheme == TxFrameSignature.SchemeArbitrary
                ? stack.PushUInt256<TTracingInst>((UInt256)signature.Signature.Length)
                : EvmExceptionType.BadInstruction,
            _ => EvmExceptionType.BadInstruction,
        };
    }

    [SkipLocalsInit]
    public static EvmExceptionType InstructionProofParam<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        if (!stack.PopUInt256(out UInt256 frameIndex, out UInt256 param)) return EvmExceptionType.StackUnderflow;
        if (!frameIndex.IsUint64 || frameIndex.u0 >= (ulong)ctx.ProofFrameCount) return EvmExceptionType.BadInstruction;
        if (!param.IsUint64 || param.u0 > 0x02) return EvmExceptionType.BadInstruction;

        int index = (int)frameIndex.u0;
        ReadOnlySpan<byte> data = ctx.Frames[index].Data.Span;

        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return param.u0 switch
        {
            0x00 => stack.PushBytes<TTracingInst>(data[..32]),
            0x01 => stack.PushAddress<TTracingInst>(ctx.ResolvedTarget(index)),
            _ => stack.PushBytes<TTracingInst>(data.Slice(32, 32)),
        };
    }

    /// <summary>SIGDATACOPY (0xb5): copy an ARBITRARY signature's raw bytes into memory (CALLDATACOPY semantics).</summary>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionSigDataCopy<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        FrameTxContext? ctx = vm.TxExecutionContext.FrameTxContext;
        if (ctx is null) return EvmExceptionType.BadInstruction;

        // Spec stack order: memOffset, dataOffset, length, signatureIndex (top to bottom, matching CALLDATACOPY).
        if (!stack.PopUInt256(out UInt256 memOffset, out UInt256 dataOffset, out UInt256 length, out UInt256 signatureIndex))
            return EvmExceptionType.StackUnderflow;
        if (signatureIndex >= (UInt256)ctx.Signatures.Length) return EvmExceptionType.BadInstruction;

        TxFrameSignature signature = ctx.Signatures[(int)signatureIndex.u0];
        if (signature.Scheme != TxFrameSignature.SchemeArbitrary) return EvmExceptionType.BadInstruction;

        return DataCopyCore<TGasPolicy, TTracingInst>(vm, ref gas, in memOffset, in dataOffset, in length, signature.Signature.Span);
    }
}
