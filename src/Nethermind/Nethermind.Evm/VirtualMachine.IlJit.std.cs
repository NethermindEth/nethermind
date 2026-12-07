// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Evm.CodeAnalysis.IL;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    static partial void AttachIlJit(ref FrameCodeRunner<TGasPolicy>? runner)
    {
        if (runner is not null || typeof(TGasPolicy) != typeof(EthereumGasPolicy) || !RuntimeFeature.IsDynamicCodeSupported || !IlJitOptions.IsEnabled)
            return;

        runner = (FrameCodeRunner<TGasPolicy>)(object)IlJitFrameCodeRunner.Instance;
    }

    /// <summary>How the IL JIT compiles <paramref name="body"/>, an entry of an untraced dispatch table.</summary>
    /// <remarks>
    /// Opcodes the JIT emits itself are recognised by their body type, so a hooked or replaced body is never mistaken
    /// for the one the JIT reimplements; any other body is called through its entry point, or declined.
    /// </remarks>
    internal static IlJitOp ClassifyForIlJit(OpcodeBody body)
    {
        if (ReferenceEquals(body, _jumpIfBody))
            return IlJitOp.JumpI;
        if (!body.IsDefined || body.BodyType is not Type type || body.Execute == 0)
            return IlJitOp.Unsupported;
        if (type == typeof(JumpOpcode<OffFlag>))
            return IlJitOp.Jump;
        if (type == typeof(JumpDestOpcode))
            return IlJitOp.JumpDest;
        if (type == typeof(PopOpcode))
            return IlJitOp.Pop;
        if (type == typeof(Push0Opcode<OffFlag>) || type == typeof(Push2Opcode<OffFlag, OffFlag>))
            return IlJitOp.Push;
        if (type == typeof(ProgramCounterOpcode<OffFlag>))
            return IlJitOp.Pc;
        if (type == typeof(GasOpcode<OffFlag>))
            return IlJitOp.Gas;
        // The untraced bodies, with or without their fast paths, which the JIT's own code mirrors; swizzled memory has
        // a layout the JIT does not read.
        if (!EvmPooledMemory.IsSwizzled)
        {
            if (type == typeof(MLoadOpcode<OffFlag, OnFlag>) || type == typeof(MLoadOpcode<OffFlag, OffFlag>))
                return IlJitOp.MLoad;
            if (type == typeof(MStoreOpcode<OffFlag, OnFlag>) || type == typeof(MStoreOpcode<OffFlag, OffFlag>))
                return IlJitOp.MStore;
            if (type == typeof(MStore8Opcode<OffFlag, OnFlag>) || type == typeof(MStore8Opcode<OffFlag, OffFlag>))
                return IlJitOp.MStore8;
        }

        if (type == typeof(StopOpcode) || type == typeof(ReturnOpcode<OffFlag>) || type == typeof(RevertOpcode<OffFlag>))
            return body.Flow == OpcodeFlow.Terminates && !body.HasCheckedBody && !body.ChargesFixedGas ? IlJitOp.Terminator : IlJitOp.Unsupported;

        Type? definition = type.IsGenericType ? type.GetGenericTypeDefinition() : null;
        if (definition == typeof(VirtualMachine<>.PushOpcode<,>) || definition == typeof(VirtualMachine<>.DupOpcode<,>) || definition == typeof(VirtualMachine<>.SwapOpcode<,>))
        {
            if (type.GetGenericArguments()[^1] != typeof(OffFlag) || !body.HasCheckedBody)
                return IlJitOp.Unsupported;
            return definition == typeof(VirtualMachine<>.PushOpcode<,>) ? IlJitOp.Push
                : definition == typeof(VirtualMachine<>.DupOpcode<,>) ? IlJitOp.Dup
                : IlJitOp.Swap;
        }

        // EIP-8024 bodies read an immediate and move the counter past it.
        if (definition == typeof(VirtualMachine<>.DupNOpcode<>) || definition == typeof(VirtualMachine<>.SwapNOpcode<>) || definition == typeof(VirtualMachine<>.ExchangeOpcode<>))
            return IlJitOp.Unsupported;
        if (body.Flow != OpcodeFlow.Continues || body.MayJump)
            return IlJitOp.Unsupported;
        if (body.HasCheckedBody)
            return body.FixedGas == ulong.MaxValue ? IlJitOp.Unsupported : IlJitOp.Checked;
        return body.ChargesFixedGas ? IlJitOp.Unsupported : IlJitOp.Unchecked;
    }

    /// <summary>The operation the IL JIT may compute itself in place of calling <paramref name="body"/>, a checked body.</summary>
    /// <remarks>Recognised by exact body type, as in <see cref="ClassifyForIlJit"/>, so hooked or replaced bodies are always called.</remarks>
    internal static IlJitInline InlineForIlJit(OpcodeBody body)
    {
        if (!body.HasCheckedBody || body.BodyType is not Type type)
            return IlJitInline.None;

        return type == typeof(Math2Opcode<EvmInstructions.OpAdd, OffFlag>) ? IlJitInline.Add
            : type == typeof(Math2Opcode<EvmInstructions.OpSub, OffFlag>) ? IlJitInline.Sub
            : type == typeof(Math2Opcode<EvmInstructions.OpMul, OffFlag>) ? IlJitInline.Mul
            : type == typeof(Math2Opcode<EvmInstructions.OpDiv, OffFlag>) ? IlJitInline.Div
            : type == typeof(Math2Opcode<EvmInstructions.OpSDiv, OffFlag>) ? IlJitInline.SDiv
            : type == typeof(Math2Opcode<EvmInstructions.OpMod, OffFlag>) ? IlJitInline.Mod
            : type == typeof(Math2Opcode<EvmInstructions.OpSMod, OffFlag>) ? IlJitInline.SMod
            : type == typeof(Math3Opcode<EvmInstructions.OpAddMod, OffFlag>) ? IlJitInline.AddMod
            : type == typeof(Math3Opcode<EvmInstructions.OpMulMod, OffFlag>) ? IlJitInline.MulMod
            : type == typeof(Math2Opcode<EvmInstructions.OpLt, OffFlag>) ? IlJitInline.Lt
            : type == typeof(Math2Opcode<EvmInstructions.OpGt, OffFlag>) ? IlJitInline.Gt
            : type == typeof(Math2Opcode<EvmInstructions.OpSLt, OffFlag>) ? IlJitInline.SLt
            : type == typeof(Math2Opcode<EvmInstructions.OpSGt, OffFlag>) ? IlJitInline.SGt
            : type == typeof(BitwiseOpcode<EvmInstructions.OpBitwiseEq, OffFlag>) ? IlJitInline.Eq
            : type == typeof(BitwiseOpcode<EvmInstructions.OpBitwiseAnd, OffFlag>) ? IlJitInline.And
            : type == typeof(BitwiseOpcode<EvmInstructions.OpBitwiseOr, OffFlag>) ? IlJitInline.Or
            : type == typeof(BitwiseOpcode<EvmInstructions.OpBitwiseXor, OffFlag>) ? IlJitInline.Xor
            : type == typeof(Math1Opcode<EvmInstructions.OpIsZero, OffFlag>) ? IlJitInline.IsZero
            : type == typeof(Math1Opcode<EvmInstructions.OpNot, OffFlag>) ? IlJitInline.Not
            : type == typeof(ShiftOpcode<EvmInstructions.OpShl, OffFlag>) ? IlJitInline.Shl
            : type == typeof(ShiftOpcode<EvmInstructions.OpShr, OffFlag>) ? IlJitInline.Shr
            : type == typeof(SarOpcode<OffFlag>) ? IlJitInline.Sar
            : type == typeof(ByteOpcode<OffFlag>) ? IlJitInline.Byte
            : type == typeof(SignExtendOpcode<OffFlag>) ? IlJitInline.SignExtend
            : type == typeof(CallDataLoadOpcode<OffFlag>) ? IlJitInline.CallDataLoad
            : type == typeof(EnvAddressOpcode<EvmInstructions.OpAddress<TGasPolicy>, OffFlag>) ? IlJitInline.Address
            : type == typeof(EnvAddressOpcode<EvmInstructions.OpCaller<TGasPolicy>, OffFlag>) ? IlJitInline.Caller
            : type == typeof(EnvUInt256Opcode<EvmInstructions.OpCallValue<TGasPolicy>, OffFlag>) ? IlJitInline.CallValue
            : IlJitInline.None;
    }

    // The memory fast paths of MLOAD, MSTORE and MSTORE8, for the JIT's inline code; the offset is at most uint.MaxValue.

    internal static ref byte IlJitActiveWord(VirtualMachine<TGasPolicy> vm, ulong offset) =>
        ref vm.VmState.Memory.GetActiveInitializedRange(offset, EvmPooledMemory.WordSize);

    internal static ref byte IlJitActiveByte(VirtualMachine<TGasPolicy> vm, ulong offset) => ref vm.VmState.Memory.GetActiveInitializedByte(offset);

    internal static ulong IlJitWordOverwriteCost(VirtualMachine<TGasPolicy> vm, ulong offset) => vm.VmState.Memory.GetWordOverwriteCost(offset);

    internal static ref byte IlJitCommitWordOverwrite(VirtualMachine<TGasPolicy> vm, ulong offset) => ref vm.VmState.Memory.CommitWordOverwrite(offset);

    // What ADDRESS, CALLER and CALLVALUE push, for the JIT's inline code: the address's 20 bytes, big-endian, or the value.

    internal static ref byte IlJitExecutingAccount(VirtualMachine<TGasPolicy> vm) => ref MemoryMarshal.GetReference(vm.VmState.Env.ExecutingAccount.Bytes);

    internal static ref byte IlJitCaller(VirtualMachine<TGasPolicy> vm) => ref MemoryMarshal.GetReference(vm.VmState.Env.Caller.Bytes);

    internal static ref readonly UInt256 IlJitCallValue(VirtualMachine<TGasPolicy> vm) => ref vm.VmState.Env.Value;
}
