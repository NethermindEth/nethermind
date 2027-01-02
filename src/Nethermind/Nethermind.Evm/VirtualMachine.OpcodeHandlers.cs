// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <summary>One opcode's semantics, shared by every dispatch table that contains it.</summary>
    /// <remarks>
    /// The leading parameters match the dispatch signature, so a handler's arguments already sit in the
    /// registers its body wants and only the virtual machine has to be loaded out of the dispatch state.
    /// The counter stays by reference at this layer because these forwarders always inline, so it never
    /// becomes address-taken. A body that never moves it does not receive it at all, and the jump bodies,
    /// which do not inline, return it in an <see cref="OpcodeResult"/> rather than writing it back.
    /// </remarks>
    private interface IOpcodeBody
    {
        /// <summary>Whether dispatch owns the gas/depth guards and Execute cannot fail.</summary>
        static virtual bool HasCheckedBody => false;
        /// <summary>Whether a checked Execute, or in the guest a fixed-gas one, reads the virtual machine; dispatch may pass null to one that does not.</summary>
        static virtual bool UsesVm => false;
        /// <summary>Whether every charge an unchecked Execute makes is a fixed execution-gas cost.</summary>
        /// <remarks>Guest dispatch runs such a body on a local policy that holds only the remaining gas.</remarks>
        static virtual bool ChargesFixedGas => false;
        /// <summary>Whether a checked Execute calls out of line; guest dispatch assumes every unchecked one may.</summary>
        static virtual bool CallsOutOfLine => false;
        /// <summary>Whether an unchecked Execute makes no out-of-line call, so guest dispatch can hold its own arguments across it.</summary>
        static virtual bool StaysInline => false;
        static virtual ulong? TraceGasCost => null;
        static virtual ulong? GetSpecTraceGasCost(IReleaseSpec spec) => null;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static virtual bool TryConsumeGas(ref TGasPolicy gas) => false;
        /// <summary>
        /// The fixed gas <see cref="TryConsumeGas"/> charges for a checked body, or <see cref="ulong.MaxValue"/> when
        /// dispatch needs <see cref="TryConsumeGas"/> to determine the charge.
        /// </summary>
        /// <remarks>
        /// For a known cost, dispatch compares it against available gas and deducts it only after the gas and stack
        /// checks pass.
        /// </remarks>
        static virtual ulong FixedGasCost => ulong.MaxValue;
        static virtual int StackInputs => 0;
        /// <summary>The words a tracer's pre-execution check expects on the stack; null to use <see cref="StackInputs"/>.</summary>
        /// <remarks>
        /// Traced and action-tracing dispatch read it. An unchecked body sets it instead of <see cref="StackInputs"/>
        /// so its action-tracing handler reads the depth on failure instead of capturing it before every run.
        /// </remarks>
        static virtual int? TraceStackInputs => null;
        /// <summary>Whether Execute reports stack-underflow action-trace details itself, so dispatch skips its own underflow reporter.</summary>
        static virtual bool ReportsOwnUnderflow => false;
        /// <summary>The net change in stack height a checked Execute makes; dispatch tests a positive one against the limit.</summary>
        static virtual int StackGrowth => 0;
        /// <summary>Whether a checked Execute does nothing but move the head by <see cref="StackGrowth"/>, so guest dispatch skips it.</summary>
        static virtual bool MovesHeadOnly => false;
        /// <summary>Whether Execute can move the program counter to a jump target.</summary>
        static virtual bool MayJump => false;
        /// <summary>Whether untraced dispatch tries <see cref="TryExecuteFast"/> before it hands the opcode to the plain handler.</summary>
        static virtual bool HasUntracedFastPath => false;

        /// <summary>Runs the opcode's common case without entering the plain handler.</summary>
        /// <returns>
        /// <see langword="true"/> once the whole opcode has run; <see langword="false"/>, having changed nothing, when
        /// the case is not a common one, including every case that faults.
        /// </returns>
        /// <remarks>
        /// RyuJIT saves the callee-saved registers on every path of a method that calls anywhere, so the case this
        /// covers stays frameless only while every other case leaves the handler through a tail call. It takes the
        /// dispatch state rather than the virtual machine so it can read the machine again where holding it would take
        /// a register the handler's arguments leave it short of.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static virtual bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) => false;

        static abstract EvmExceptionType Execute(
            ref EvmStack stack,
            ref TGasPolicy gas,
            VirtualMachine<TGasPolicy> vm,
            ref nint programCounter);
    }

    /// <summary>Whether <paramref name="spec"/> assigns <paramref name="opcode"/> an operation.</summary>
    /// <remarks>Builds a dispatch table, so it is for diagnostics after a failure, not for execution.</remarks>
    public static bool IsDefined(Instruction opcode, IReleaseSpec spec)
    {
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup = GenerateOpcodeHandlers<OffFlag, OffFlag>(spec);
        // Every undefined opcode holds the one bad-instruction entry the table was filled with; 0x0c is never assigned.
        const byte NeverAssigned = 0x0c;
        return (nint)lookup[(byte)opcode] != (nint)lookup[NeverAssigned];
    }

    /// <summary>Number of entries in a dispatch table, one per opcode byte.</summary>
    internal const int OpcodeTableSize = byte.MaxValue + 1;

    /// <summary>
    /// Whether the dispatch tables for <typeparamref name="TTracingInst"/> install untraced fast-path handlers:
    /// untraced tables under <see cref="GasPolicy.EthereumGasPolicy"/>, where <see cref="IOpcodeBody.HasUntracedFastPath"/> can be true.
    /// </summary>
    private static bool TablesHaveFastPaths<TTracingInst>() where TTracingInst : struct, IFlag =>
        !TTracingInst.IsActive && DispatchFlags.UntracedFastPaths && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);

    internal static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
        GenerateOpcodeHandlers<TTracingInst, TCancelable>(IReleaseSpec spec, bool opcodeHooks = false)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag =>
        TTracingInst.IsActive
            ? GenerateOpcodeHandlersCore<TTracingInst, OnFlag, TCancelable>(spec, opcodeHooks, useFastPaths: true)
            : GenerateOpcodeHandlersCore<TTracingInst, OffFlag, TCancelable>(spec, opcodeHooks, useFastPaths: true);

    /// <summary>Builds the untraced dispatch table without fast paths, for differential tests comparing fast and plain handlers.</summary>
    internal static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
        GeneratePlainOpcodeHandlers<TCancelable>(IReleaseSpec spec)
        where TCancelable : struct, IFlag =>
        GenerateOpcodeHandlersCore<OffFlag, OffFlag, TCancelable>(spec, opcodeHooks: false, useFastPaths: false);

    /// <typeparam name="TBodyTracing">
    /// Normalized instruction-tracing flag (<see cref="OffFlag"/> or <see cref="OnFlag"/>) passed to opcode bodies so
    /// <see cref="ActionTracingFlag"/> shares body and handler instantiations with <see cref="OffFlag"/> (and
    /// <see cref="SilentInstructionFlag"/> shares body instantiations with <see cref="OnFlag"/>).
    /// </typeparam>
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[]
        GenerateOpcodeHandlersCore<TTracingInst, TBodyTracing, TCancelable>(IReleaseSpec spec, bool opcodeHooks, bool useFastPaths)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
    {
        bool fastPaths = useFastPaths && TablesHaveFastPaths<TTracingInst>();
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup =
            new delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[OpcodeTableSize];
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType> badInstruction =
            TerminatingOpcodeHandler<BadInstructionOpcode, TTracingInst, TCancelable>();

        for (int i = 0; i < lookup.Length; i++)
            lookup[i] = badInstruction;

        lookup[(int)Instruction.STOP] = TerminatingOpcodeHandler<StopOpcode, TTracingInst, TCancelable>();
        if (SpecFlags.Eip2929(spec))
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, OnFlag>(lookup, spec, opcodeHooks);
        else
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, OffFlag>(lookup, spec, opcodeHooks);

        lookup[(int)Instruction.ADD] = OpcodeHandler<Math2Opcode<EvmInstructions.OpAdd, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MUL] = OpcodeHandler<Math2Opcode<EvmInstructions.OpMul, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SUB] = OpcodeHandler<Math2Opcode<EvmInstructions.OpSub, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DIV] = OpcodeHandler<Math2Opcode<EvmInstructions.OpDiv, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SDIV] = OpcodeHandler<Math2Opcode<EvmInstructions.OpSDiv, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MOD] = OpcodeHandler<Math2Opcode<EvmInstructions.OpMod, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SMOD] = OpcodeHandler<Math2Opcode<EvmInstructions.OpSMod, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.ADDMOD] = OpcodeHandler<Math3Opcode<EvmInstructions.OpAddMod, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MULMOD] = OpcodeHandler<Math3Opcode<EvmInstructions.OpMulMod, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.EXP] = SpecFlags.Eip160(spec)
            ? OpcodeHandler<ExpOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<ExpOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SIGNEXTEND] = OpcodeHandler<SignExtendOpcode<TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.LT] = OpcodeHandler<Math2Opcode<EvmInstructions.OpLt, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.GT] = OpcodeHandler<Math2Opcode<EvmInstructions.OpGt, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SLT] = OpcodeHandler<Math2Opcode<EvmInstructions.OpSLt, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SGT] = OpcodeHandler<Math2Opcode<EvmInstructions.OpSGt, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.EQ] = OpcodeHandler<BitwiseOpcode<EvmInstructions.OpBitwiseEq, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.ISZERO] = OpcodeHandler<Math1Opcode<EvmInstructions.OpIsZero, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.AND] = OpcodeHandler<BitwiseOpcode<EvmInstructions.OpBitwiseAnd, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.OR] = OpcodeHandler<BitwiseOpcode<EvmInstructions.OpBitwiseOr, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.XOR] = OpcodeHandler<BitwiseOpcode<EvmInstructions.OpBitwiseXor, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.NOT] = OpcodeHandler<Math1Opcode<EvmInstructions.OpNot, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.BYTE] = OpcodeHandler<ByteOpcode<TBodyTracing>, TTracingInst, TCancelable>();

        if (spec.ShiftOpcodesEnabled)
        {
            lookup[(int)Instruction.SHL] = OpcodeHandler<ShiftOpcode<EvmInstructions.OpShl, TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.SHR] = OpcodeHandler<ShiftOpcode<EvmInstructions.OpShr, TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.SAR] = OpcodeHandler<SarOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        }

        if (spec.CLZEnabled)
            lookup[(int)Instruction.CLZ] = OpcodeHandler<CountLeadingZerosOpcode<TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.KECCAK256] = fastPaths && typeof(TTracingInst) == typeof(OffFlag)
            ? OpcodeHandler<KeccakOpcode, TTracingInst, TCancelable>()
            : OpcodeHandler<KeccakOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.IsEip8563Enabled)
            lookup[(int)Instruction.KECCAKF1600] = OpcodeHandler<KeccakF1600Opcode<TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.ADDRESS] = OpcodeHandler<EnvAddressOpcode<EvmInstructions.OpAddress<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.ORIGIN] = OpcodeHandler<Env32BytesOpcode<EvmInstructions.OpOrigin<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CALLER] = OpcodeHandler<EnvAddressOpcode<EvmInstructions.OpCaller<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CALLVALUE] = OpcodeHandler<EnvUInt256Opcode<EvmInstructions.OpCallValue<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CALLDATALOAD] = fastPaths
            ? OpcodeHandler<CallDataLoadOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<CallDataLoadOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CALLDATASIZE] = OpcodeHandler<EnvUInt32Opcode<EvmInstructions.OpCallDataSize<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CALLDATACOPY] = fastPaths && typeof(TTracingInst) == typeof(OffFlag)
            ? OpcodeHandler<CallDataCopyOpcode, TTracingInst, TCancelable>()
            : OpcodeHandler<CallDataCopyOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CODESIZE] = OpcodeHandler<CodeSizeOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.CODECOPY] = fastPaths && typeof(TTracingInst) == typeof(OffFlag)
            ? OpcodeHandler<CodeCopyOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<CodeCopyOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.GASPRICE] = OpcodeHandler<BlkUInt256Opcode<EvmInstructions.OpGasPrice<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();

        if (spec.ReturnDataOpcodesEnabled)
        {
            lookup[(int)Instruction.RETURNDATASIZE] = OpcodeHandler<ReturnDataSizeOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.RETURNDATACOPY] = fastPaths && typeof(TTracingInst) == typeof(OffFlag)
                ? OpcodeHandler<ReturnDataCopyOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
                : OpcodeHandler<ReturnDataCopyOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        }

        lookup[(int)Instruction.BLOCKHASH] = spec.IsEip7709Enabled
            ? OpcodeHandler<BlockHashFromStateOpcode<TBodyTracing>, TTracingInst, TCancelable>()
            : OpcodeHandler<BlockHashOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.COINBASE] = OpcodeHandler<BlkAddressOpcode<EvmInstructions.OpCoinbase<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.TIMESTAMP] = OpcodeHandler<BlkUInt64Opcode<EvmInstructions.OpTimestamp<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.NUMBER] = OpcodeHandler<BlkUInt64Opcode<EvmInstructions.OpNumber<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PREVRANDAO] = OpcodeHandler<PrevRandaoOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.GASLIMIT] = OpcodeHandler<BlkUInt64Opcode<EvmInstructions.OpGasLimit<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();

        if (spec.ChainIdOpcodeEnabled)
            lookup[(int)Instruction.CHAINID] = OpcodeHandler<BlkUInt256Opcode<EvmInstructions.OpChainId<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.SelfBalanceOpcodeEnabled)
            lookup[(int)Instruction.SELFBALANCE] = OpcodeHandler<SelfBalanceOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.BaseFeeEnabled)
            lookup[(int)Instruction.BASEFEE] = OpcodeHandler<BlkUInt256Opcode<EvmInstructions.OpBaseFee<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.IsEip4844Enabled)
            lookup[(int)Instruction.BLOBHASH] = OpcodeHandler<BlobHashOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (SpecFlags.Eip8141(spec))
        {
            // APPROVE ends the frame on every path, so it never continues the dispatch chain.
            lookup[(int)Instruction.APPROVE] = TerminatingOpcodeHandler<ApproveOpcode, TTracingInst, TCancelable>();
            lookup[(int)Instruction.TXPARAM] = spec.IsEip8250Enabled
                ? OpcodeHandler<TxParamOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
                : OpcodeHandler<TxParamOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.FRAMEDATALOAD] = OpcodeHandler<FrameDataLoadOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.FRAMEDATACOPY] = OpcodeHandler<FrameDataCopyOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.FRAMEPARAM] = OpcodeHandler<FrameParamOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.HASCLAIM] = OpcodeHandler<HasClaimOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        }
        if (SpecFlags.Eip7906(spec))
        {
            lookup[(int)Instruction.TXTRACE] = OpcodeHandler<TxTraceOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.EVENTDATACOPY] = OpcodeHandler<EventDataCopyOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        }
        if (spec.BlobBaseFeeEnabled)
            lookup[(int)Instruction.BLOBBASEFEE] = OpcodeHandler<BlobBaseFeeOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.IsEip7843Enabled)
            lookup[(int)Instruction.SLOTNUM] = OpcodeHandler<SlotNumOpcode<TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.POP] = OpcodeHandler<PopOpcode, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MLOAD] = fastPaths
            ? OpcodeHandler<MLoadOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<MLoadOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MSTORE] = fastPaths
            ? OpcodeHandler<MStoreOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<MStoreOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MSTORE8] = fastPaths
            ? OpcodeHandler<MStore8Opcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<MStore8Opcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.JUMP] = OpcodeHandler<JumpOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.JUMPI] = JumpIfOpcodeHandler<TTracingInst, TCancelable>();
        lookup[(int)Instruction.PC] = OpcodeHandler<ProgramCounterOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.MSIZE] = OpcodeHandler<EnvUInt64Opcode<EvmInstructions.OpMSize<TGasPolicy>, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.GAS] = OpcodeHandler<GasOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.JUMPDEST] = OpcodeHandler<JumpDestOpcode, TTracingInst, TCancelable>();
        if (SpecFlags.Eip7979(spec))
        {
            lookup[(int)Instruction.CALLSUB] = OpcodeHandler<CallSubOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.CALLDEST] = OpcodeHandler<CallDestOpcode, TTracingInst, TCancelable>();
            lookup[(int)Instruction.RETURNSUB] = OpcodeHandler<ReturnSubOpcode, TTracingInst, TCancelable>();
        }

        if (spec.TransientStorageEnabled)
        {
            lookup[(int)Instruction.TLOAD] = OpcodeHandler<TLoadOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.TSTORE] = OpcodeHandler<TStoreOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        }
        if (spec.IsEip8565Enabled)
            lookup[(int)Instruction.VOUCH] = OpcodeHandler<VouchOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.MCopyIncluded)
            lookup[(int)Instruction.MCOPY] = fastPaths
                ? OpcodeHandler<MCopyOpcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
                : OpcodeHandler<MCopyOpcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        if (spec.IncludePush0Instruction)
            lookup[(int)Instruction.PUSH0] = OpcodeHandler<Push0Opcode<TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.PUSH1] = OpcodeHandler<PushOpcode<EvmInstructions.Op1, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH2] = !TTracingInst.IsActive && SpecFlags.Eip7979(spec)
            ? OpcodeHandler<Push2Opcode<TBodyTracing, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<Push2Opcode<TBodyTracing, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH3] = OpcodeHandler<PushOpcode<EvmInstructions.Op3, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH4] = OpcodeHandler<PushOpcode<EvmInstructions.Op4, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH5] = OpcodeHandler<PushOpcode<EvmInstructions.Op5, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH6] = OpcodeHandler<PushOpcode<EvmInstructions.Op6, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH7] = OpcodeHandler<PushOpcode<EvmInstructions.Op7, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH8] = OpcodeHandler<PushOpcode<EvmInstructions.Op8, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH9] = OpcodeHandler<PushOpcode<EvmInstructions.Op9, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH10] = OpcodeHandler<PushOpcode<EvmInstructions.Op10, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH11] = OpcodeHandler<PushOpcode<EvmInstructions.Op11, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH12] = OpcodeHandler<PushOpcode<EvmInstructions.Op12, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH13] = OpcodeHandler<PushOpcode<EvmInstructions.Op13, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH14] = OpcodeHandler<PushOpcode<EvmInstructions.Op14, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH15] = OpcodeHandler<PushOpcode<EvmInstructions.Op15, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH16] = OpcodeHandler<PushOpcode<EvmInstructions.Op16, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH17] = OpcodeHandler<PushOpcode<EvmInstructions.Op17, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH18] = OpcodeHandler<PushOpcode<EvmInstructions.Op18, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH19] = OpcodeHandler<PushOpcode<EvmInstructions.Op19, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH20] = OpcodeHandler<PushOpcode<EvmInstructions.Op20, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH21] = OpcodeHandler<PushOpcode<EvmInstructions.Op21, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH22] = OpcodeHandler<PushOpcode<EvmInstructions.Op22, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH23] = OpcodeHandler<PushOpcode<EvmInstructions.Op23, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH24] = OpcodeHandler<PushOpcode<EvmInstructions.Op24, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH25] = OpcodeHandler<PushOpcode<EvmInstructions.Op25, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH26] = OpcodeHandler<PushOpcode<EvmInstructions.Op26, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH27] = OpcodeHandler<PushOpcode<EvmInstructions.Op27, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH28] = OpcodeHandler<PushOpcode<EvmInstructions.Op28, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH29] = OpcodeHandler<PushOpcode<EvmInstructions.Op29, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH30] = OpcodeHandler<PushOpcode<EvmInstructions.Op30, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH31] = OpcodeHandler<PushOpcode<EvmInstructions.Op31, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.PUSH32] = OpcodeHandler<PushOpcode<EvmInstructions.Op32, TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.DUP1] = OpcodeHandler<DupOpcode<EvmInstructions.Op1, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP2] = OpcodeHandler<DupOpcode<EvmInstructions.Op2, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP3] = OpcodeHandler<DupOpcode<EvmInstructions.Op3, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP4] = OpcodeHandler<DupOpcode<EvmInstructions.Op4, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP5] = OpcodeHandler<DupOpcode<EvmInstructions.Op5, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP6] = OpcodeHandler<DupOpcode<EvmInstructions.Op6, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP7] = OpcodeHandler<DupOpcode<EvmInstructions.Op7, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP8] = OpcodeHandler<DupOpcode<EvmInstructions.Op8, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP9] = OpcodeHandler<DupOpcode<EvmInstructions.Op9, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP10] = OpcodeHandler<DupOpcode<EvmInstructions.Op10, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP11] = OpcodeHandler<DupOpcode<EvmInstructions.Op11, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP12] = OpcodeHandler<DupOpcode<EvmInstructions.Op12, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP13] = OpcodeHandler<DupOpcode<EvmInstructions.Op13, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP14] = OpcodeHandler<DupOpcode<EvmInstructions.Op14, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP15] = OpcodeHandler<DupOpcode<EvmInstructions.Op15, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.DUP16] = OpcodeHandler<DupOpcode<EvmInstructions.Op16, TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.SWAP1] = OpcodeHandler<SwapOpcode<EvmInstructions.Op1, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP2] = OpcodeHandler<SwapOpcode<EvmInstructions.Op2, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP3] = OpcodeHandler<SwapOpcode<EvmInstructions.Op3, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP4] = OpcodeHandler<SwapOpcode<EvmInstructions.Op4, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP5] = OpcodeHandler<SwapOpcode<EvmInstructions.Op5, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP6] = OpcodeHandler<SwapOpcode<EvmInstructions.Op6, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP7] = OpcodeHandler<SwapOpcode<EvmInstructions.Op7, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP8] = OpcodeHandler<SwapOpcode<EvmInstructions.Op8, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP9] = OpcodeHandler<SwapOpcode<EvmInstructions.Op9, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP10] = OpcodeHandler<SwapOpcode<EvmInstructions.Op10, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP11] = OpcodeHandler<SwapOpcode<EvmInstructions.Op11, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP12] = OpcodeHandler<SwapOpcode<EvmInstructions.Op12, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP13] = OpcodeHandler<SwapOpcode<EvmInstructions.Op13, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP14] = OpcodeHandler<SwapOpcode<EvmInstructions.Op14, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP15] = OpcodeHandler<SwapOpcode<EvmInstructions.Op15, TBodyTracing>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SWAP16] = OpcodeHandler<SwapOpcode<EvmInstructions.Op16, TBodyTracing>, TTracingInst, TCancelable>();

        lookup[(int)Instruction.LOG0] = OpcodeHandler<LogOpcode<EvmInstructions.Op0>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.LOG1] = OpcodeHandler<LogOpcode<EvmInstructions.Op1>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.LOG2] = OpcodeHandler<LogOpcode<EvmInstructions.Op2>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.LOG3] = OpcodeHandler<LogOpcode<EvmInstructions.Op3>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.LOG4] = OpcodeHandler<LogOpcode<EvmInstructions.Op4>, TTracingInst, TCancelable>();

        if (spec.IsEip8024Enabled)
        {
            lookup[(int)Instruction.DUPN] = OpcodeHandler<DupNOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.SWAPN] = OpcodeHandler<SwapNOpcode<TBodyTracing>, TTracingInst, TCancelable>();
            lookup[(int)Instruction.EXCHANGE] = OpcodeHandler<ExchangeOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        }

#if !ZK_EVM
        if (opcodeHooks)
            ConfigureCallAndCreateOpcodes<TTracingInst, TBodyTracing, TCancelable, OnFlag>(lookup, spec);
        else
#endif
            ConfigureCallAndCreateOpcodes<TTracingInst, TBodyTracing, TCancelable, OffFlag>(lookup, spec);
        lookup[(int)Instruction.RETURN] = TerminatingOpcodeHandler<ReturnOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (spec.RevertOpcodeEnabled)
            lookup[(int)Instruction.REVERT] = TerminatingOpcodeHandler<RevertOpcode<TBodyTracing>, TTracingInst, TCancelable>();
        if (SpecFlags.Eip5920(spec))
            lookup[(int)Instruction.PAY] = GetPayHandler<TTracingInst, TBodyTracing, TCancelable>(spec);

        lookup[(int)Instruction.INVALID] = TerminatingOpcodeHandler<InvalidOpcode, TTracingInst, TCancelable>();

        if (fastPaths && !opcodeHooks && !SpecFlags.Eip7979(spec))
            ConfigureFastHandlers<TTracingInst, TCancelable>(lookup);

        ConfigureBuildHandlers<TTracingInst, TCancelable>(lookup, spec);

        // Only NativeAOT has fat function pointers.
        if (!RuntimeFeature.IsDynamicCodeSupported)
        {
            for (int i = 0; i < lookup.Length; i++)
                EnsureThinHandler((nint)lookup[i]);
        }

        return lookup;
    }

    static partial void ConfigureFastHandlers<TTracingInst, TCancelable>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag;

    /// <summary>Replaces entries of a freshly built table with handlers that only this build carries.</summary>
    static partial void ConfigureBuildHandlers<TTracingInst, TCancelable>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup,
        IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag;

    /// <summary>NativeAOT's tag on a fat function pointer (its <c>FatFunctionPointerConstants.Offset</c>).</summary>
    private const nint FatFunctionPointerTag = 2;

    /// <summary>Rejects a handler that <see cref="RawCalliHelper"/> could not call.</summary>
    /// <exception cref="NotSupportedException">
    /// <paramref name="handler"/> is a fat pointer: <typeparamref name="TGasPolicy"/> has a reference-type
    /// generic argument, so NativeAOT shares the handlers' code and they need a generic context the raw
    /// tail calls do not pass.
    /// </exception>
    internal static void EnsureThinHandler(nint handler)
    {
        if ((handler & FatFunctionPointerTag) != 0)
            ThrowSharedGasPolicy();

        [DoesNotReturn, StackTraceHidden]
        static void ThrowSharedGasPolicy() => throw new NotSupportedException(
            $"{typeof(TGasPolicy)} compiles to shared generic code under NativeAOT, which the opcode dispatch cannot call. Use a gas policy without reference-type generic arguments.");
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag =>
        SpecFlags.Eip2929(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag =>
        SpecFlags.Eip150(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag =>
        SpecFlags.Eip158(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag =>
        SpecFlags.Eip8038(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038On>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038Off>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag =>
        SpecFlags.Eip2780<Eip8038>(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag =>
        SpecFlags.Eip8279(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, Eip8279>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag
        where Eip8279 : struct, IFlag =>
        SpecFlags.Eip8360(spec)
            ? GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, Eip8279, OnFlag>(spec)
            : GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, Eip8279, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCallHandler<TOpCall, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip158, Eip8038, Eip2780, Eip8279, Eip8360>(IReleaseSpec spec)
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag =>
        (SpecFlags.Eip8037<Eip8038>(spec), SpecFlags.Eip7708<Eip8038>(spec)) switch
        {
            (true, true) => OpcodeHandler<CallOpcode<TOpCall, TBodyTracing, OnFlag, OnFlag, EvmInstructions.CallSpec<Eip2929, Eip150, Eip158, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (true, false) => OpcodeHandler<CallOpcode<TOpCall, TBodyTracing, OnFlag, OffFlag, EvmInstructions.CallSpec<Eip2929, Eip150, Eip158, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (false, true) => OpcodeHandler<CallOpcode<TOpCall, TBodyTracing, OffFlag, OnFlag, EvmInstructions.CallSpec<Eip2929, Eip150, Eip158, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (false, false) => OpcodeHandler<CallOpcode<TOpCall, TBodyTracing, OffFlag, OffFlag, EvmInstructions.CallSpec<Eip2929, Eip150, Eip158, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
        };

    // EIP-5920 requires EIP-2929 and EIP-7523, so the access and empty-account rules are fixed on; the
    // value and new-account surcharges follow the same fork rules as CALL's.
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetPayHandler<TTracingInst, TBodyTracing, TCancelable>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag =>
        SpecFlags.Eip8038(spec)
            ? GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038On>(spec)
            : GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038Off>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip8038 : struct, IEip8038Flag =>
        SpecFlags.Eip2780<Eip8038>(spec)
            ? GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, OnFlag>(spec)
            : GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag =>
        SpecFlags.Eip8279(spec)
            ? GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, OnFlag>(spec)
            : GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, Eip8279>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag
        where Eip8279 : struct, IFlag =>
        SpecFlags.Eip8360(spec)
            ? GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, Eip8279, OnFlag>(spec)
            : GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, Eip8279, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetPayHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2780, Eip8279, Eip8360>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2780 : struct, IFlag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag =>
        (SpecFlags.Eip8037<Eip8038>(spec), SpecFlags.Eip7708<Eip8038>(spec)) switch
        {
            (true, true) => OpcodeHandler<PayOpcode<TBodyTracing, OnFlag, OnFlag, EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (true, false) => OpcodeHandler<PayOpcode<TBodyTracing, OnFlag, OffFlag, EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (false, true) => OpcodeHandler<PayOpcode<TBodyTracing, OffFlag, OnFlag, EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
            (false, false) => OpcodeHandler<PayOpcode<TBodyTracing, OffFlag, OffFlag, EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, Eip2780, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>(),
        };

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag =>
        SpecFlags.Eip2929(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, OnFlag>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag =>
        SpecFlags.Eip150(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, OnFlag>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag =>
        SpecFlags.Eip3860(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, OnFlag>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip3860 : struct, IFlag =>
        SpecFlags.Eip8038(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038On>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038Off>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip3860 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag =>
        SpecFlags.Eip8279(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, OnFlag>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, Eip8279>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip3860 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip8279 : struct, IFlag =>
        SpecFlags.Eip8360(spec)
            ? GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, Eip8279, OnFlag>(spec)
            : GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, Eip8279, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetCreateHandler<TOpCreate, TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip150, Eip3860, Eip8038, Eip8279, Eip8360>(IReleaseSpec spec)
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip150 : struct, IFlag
        where Eip3860 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag =>
        SpecFlags.Eip8037<Eip8038>(spec)
            ? OpcodeHandler<CreateOpcode<TOpCreate, TBodyTracing, OnFlag, EvmInstructions.CreateSpec<Eip2929, Eip150, Eip3860, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>()
            : OpcodeHandler<CreateOpcode<TOpCreate, TBodyTracing, OffFlag, EvmInstructions.CreateSpec<Eip2929, Eip150, Eip3860, Eip8038, Eip8279, Eip8360>>, TTracingInst, TCancelable>();

    /// <summary>Sets the CALL and creation handlers, consulting the machine's opcode hooks when <typeparamref name="TOpcodeHooks"/> is on.</summary>
    private static void ConfigureCallAndCreateOpcodes<TTracingInst, TBodyTracing, TCancelable, TOpcodeHooks>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup, IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where TOpcodeHooks : struct, IFlag
    {
        lookup[(int)Instruction.CREATE] = TOpcodeHooks.IsActive
            ? GetCreateHandler<EvmInstructions.CreateWithOpcodeHooks<EvmInstructions.OpCreate>, TTracingInst, TBodyTracing, TCancelable>(spec)
            : GetCreateHandler<EvmInstructions.OpCreate, TTracingInst, TBodyTracing, TCancelable>(spec);
        lookup[(int)Instruction.CALL] = TOpcodeHooks.IsActive
            ? GetCallHandler<EvmInstructions.CallWithOpcodeHooks<EvmInstructions.OpCall>, TTracingInst, TBodyTracing, TCancelable>(spec)
            : GetCallHandler<EvmInstructions.OpCall, TTracingInst, TBodyTracing, TCancelable>(spec);
        lookup[(int)Instruction.CALLCODE] = TOpcodeHooks.IsActive
            ? GetCallHandler<EvmInstructions.CallWithOpcodeHooks<EvmInstructions.OpCallCode>, TTracingInst, TBodyTracing, TCancelable>(spec)
            : GetCallHandler<EvmInstructions.OpCallCode, TTracingInst, TBodyTracing, TCancelable>(spec);
        if (spec.DelegateCallEnabled)
        {
            lookup[(int)Instruction.DELEGATECALL] = TOpcodeHooks.IsActive
                ? GetCallHandler<EvmInstructions.CallWithOpcodeHooks<EvmInstructions.OpDelegateCall>, TTracingInst, TBodyTracing, TCancelable>(spec)
                : GetCallHandler<EvmInstructions.OpDelegateCall, TTracingInst, TBodyTracing, TCancelable>(spec);
        }
        if (spec.Create2OpcodeEnabled)
        {
            lookup[(int)Instruction.CREATE2] = TOpcodeHooks.IsActive
                ? GetCreateHandler<EvmInstructions.CreateWithOpcodeHooks<EvmInstructions.OpCreate2>, TTracingInst, TBodyTracing, TCancelable>(spec)
                : GetCreateHandler<EvmInstructions.OpCreate2, TTracingInst, TBodyTracing, TCancelable>(spec);
        }
        if (SpecFlags.Eip8360(spec))
        {
            lookup[(int)Instruction.TCREATE] = TOpcodeHooks.IsActive
                ? GetCreateHandler<EvmInstructions.CreateWithOpcodeHooks<EvmInstructions.OpTCreate>, TTracingInst, TBodyTracing, TCancelable>(spec)
                : GetCreateHandler<EvmInstructions.OpTCreate, TTracingInst, TBodyTracing, TCancelable>(spec);
        }
        if (spec.StaticCallEnabled)
        {
            lookup[(int)Instruction.STATICCALL] = TOpcodeHooks.IsActive
                ? GetCallHandler<EvmInstructions.CallWithOpcodeHooks<EvmInstructions.OpStaticCall>, TTracingInst, TBodyTracing, TCancelable>(spec)
                : GetCallHandler<EvmInstructions.OpStaticCall, TTracingInst, TBodyTracing, TCancelable>(spec);
        }
    }

    private static void ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup, IReleaseSpec spec, bool opcodeHooks)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
    {
        if (SpecFlags.Eip8038(spec))
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038On>(lookup, spec, opcodeHooks);
        else
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038Off>(lookup, spec, opcodeHooks);
    }

    private static void ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup, IReleaseSpec spec, bool opcodeHooks)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
    {
        if (SpecFlags.Eip8279(spec))
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038, OnFlag>(lookup, spec, opcodeHooks);
        else
            ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038, OffFlag>(lookup, spec, opcodeHooks);
    }

    private static void ConfigureAccessOpcodes<TTracingInst, TBodyTracing, TCancelable, Eip2929, Eip8038, Eip8279>(delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup, IReleaseSpec spec, bool opcodeHooks)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip8279 : struct, IFlag
    {
        lookup[(int)Instruction.BALANCE] = OpcodeHandler<BalanceOpcode<TBodyTracing, EvmInstructions.AccessSpec<Eip2929, Eip8038, Eip8279>>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.EXTCODESIZE] = OpcodeHandler<ExtCodeSizeOpcode<TBodyTracing, Eip8038, Eip2929, Eip8279>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.EXTCODECOPY] = OpcodeHandler<ExtCodeCopyOpcode<TBodyTracing, Eip8038, Eip2929, Eip8279>, TTracingInst, TCancelable>();
        if (spec.ExtCodeHashOpcodeEnabled)
            lookup[(int)Instruction.EXTCODEHASH] = OpcodeHandler<ExtCodeHashOpcode<TBodyTracing, EvmInstructions.AccessSpec<Eip2929, Eip8038, Eip8279>>, TTracingInst, TCancelable>();
        // EIP-8360 storage redirection is compiled only into tables for specs that enable it.
        lookup[(int)Instruction.SLOAD] = SpecFlags.Eip8360(spec)
            ? OpcodeHandler<SLoadOpcode<TBodyTracing, Eip8038, Eip2929, Eip8279, OnFlag>, TTracingInst, TCancelable>()
            : OpcodeHandler<SLoadOpcode<TBodyTracing, Eip8038, Eip2929, Eip8279, OffFlag>, TTracingInst, TCancelable>();
        lookup[(int)Instruction.SSTORE] = SpecFlags.Eip8360(spec)
            ? SStoreOpcodeHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2929, Eip8279, OnFlag>(spec)
            : SStoreOpcodeHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2929, Eip8279, OffFlag>(spec);
        lookup[(int)Instruction.SELFDESTRUCT] =
#if !ZK_EVM
            opcodeHooks
                ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, OnFlag, EvmInstructions.AccessSpec<Eip2929, Eip8038, Eip8279>, Eip8038>(spec)
                :
#endif
            GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, OffFlag, EvmInstructions.AccessSpec<Eip2929, Eip8038, Eip8279>, Eip8038>(spec);
        // EIP-8298 SETCODEFROM disabled: 0xA7 reassigned to EIP-7851 SETSELFDELEGATE
        // if (SpecFlags.Eip8298(spec))
        //     lookup[(int)Instruction.SETCODEFROM] = OpcodeHandler<SetCodeFromOpcode<TBodyTracing, EvmInstructions.AccessSpec<Eip2929, Eip8038, Eip8279>>, TTracingInst, TCancelable>();
        if (SpecFlags.Eip7851(spec))
            lookup[(int)Instruction.SETSELFDELEGATE] = OpcodeHandler<SetSelfDelegateOpcode, TTracingInst, TCancelable>();
    }

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag =>
        SpecFlags.Eip150(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag =>
        SpecFlags.Eip158(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag =>
        SpecFlags.Eip6780(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip6780 : struct, IFlag =>
        SpecFlags.Eip8246<Eip8038>(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip6780 : struct, IFlag
        where Eip8246 : struct, IFlag =>
        SpecFlags.Eip4758(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, Eip4758>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip6780 : struct, IFlag
        where Eip8246 : struct, IFlag
        where Eip4758 : struct, IFlag =>
        SpecFlags.Eip8360(spec)
            ? GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, Eip4758, OnFlag>(spec)
            : GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, Eip4758, OffFlag>(spec);

    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        GetSelfDestructHandler<TTracingInst, TBodyTracing, TCancelable, THooks, TAccess, Eip8038, Eip150, Eip158, Eip6780, Eip8246, Eip4758, Eip8360>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where THooks : struct, IFlag
        where TAccess : struct, EvmInstructions.IAccessSpec
        where Eip8038 : struct, IEip8038Flag
        where Eip150 : struct, IFlag
        where Eip158 : struct, IFlag
        where Eip6780 : struct, IFlag
        where Eip8246 : struct, IFlag
        where Eip4758 : struct, IFlag
        where Eip8360 : struct, IFlag =>
        (SpecFlags.Eip8037<Eip8038>(spec), SpecFlags.Eip7708<Eip8038>(spec)) switch
        {
            (true, true) => TerminatingOpcodeHandler<SelfDestructOpcode<TBodyTracing, OnFlag, OnFlag, EvmInstructions.SelfDestructSpec<TAccess, Eip150, Eip158, Eip6780, Eip8246, Eip4758, Eip8038, Eip8360>, THooks>, TTracingInst, TCancelable>(),
            (true, false) => TerminatingOpcodeHandler<SelfDestructOpcode<TBodyTracing, OnFlag, OffFlag, EvmInstructions.SelfDestructSpec<TAccess, Eip150, Eip158, Eip6780, Eip8246, Eip4758, Eip8038, Eip8360>, THooks>, TTracingInst, TCancelable>(),
            (false, true) => TerminatingOpcodeHandler<SelfDestructOpcode<TBodyTracing, OffFlag, OnFlag, EvmInstructions.SelfDestructSpec<TAccess, Eip150, Eip158, Eip6780, Eip8246, Eip4758, Eip8038, Eip8360>, THooks>, TTracingInst, TCancelable>(),
            (false, false) => TerminatingOpcodeHandler<SelfDestructOpcode<TBodyTracing, OffFlag, OffFlag, EvmInstructions.SelfDestructSpec<TAccess, Eip150, Eip158, Eip6780, Eip8246, Eip4758, Eip8038, Eip8360>, THooks>, TTracingInst, TCancelable>(),
        };

    private readonly struct BadInstructionOpcode : IOpcodeBody
    {
        public static bool UsesVm => true;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            EvmExceptionType result = EvmInstructions.InstructionBadInstruction(ref stack, ref gas, vm);
            // Dispatch consumed the opcode byte; this handler never consumes an immediate operand.
            if (result == EvmExceptionType.BadInstruction && vm.IsTracingActions)
                vm.TraceInvalidOpcode((Instruction)Unsafe.Add(ref stack.Code, programCounter - 1));
            return result;
        }
    }

    private readonly struct StopOpcode : IOpcodeBody
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionStop(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct Math2Opcode<TOpMath, TTracingInst> : IOpcodeBody
        where TOpMath : struct, EvmInstructions.IOpMath2Param
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        public static bool CallsOutOfLine
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => typeof(TOpMath) == typeof(EvmInstructions.OpDiv) || typeof(TOpMath) == typeof(EvmInstructions.OpSDiv) ||
                typeof(TOpMath) == typeof(EvmInstructions.OpMod) || typeof(TOpMath) == typeof(EvmInstructions.OpSMod);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpMath>(ref gas);
        public static ulong FixedGasCost => TOpMath.GasCost;
        public static ulong? TraceGasCost => TOpMath.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            if (!HasCheckedBody)
            {
                EvmExceptionType result = EvmInstructions.InstructionMath2Param<TGasPolicy, TOpMath, TTracingInst>(ref stack, ref gas);
                if (TTracingInst.IsActive && result == EvmExceptionType.OutOfGas)
                    vm.TraceOperationGasCost(TOpMath.GasCost);
                return result;
            }

            return EvmInstructions.Math2ParamCore<TOpMath, TTracingInst, OffFlag>(ref stack);
        }
    }

    [SkipLocalsInit]
    private readonly struct Math3Opcode<TOpMath, TTracingInst> : IOpcodeBody
        where TOpMath : struct, EvmInstructions.IOpMath3Param
        where TTracingInst : struct, IFlag
    {
        public static bool CallsOutOfLine => true;
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpMath>(ref gas);
        public static ulong FixedGasCost => TOpMath.GasCost;
        public static ulong? TraceGasCost => TOpMath.GasCost;
        public static int StackInputs => 3;
        public static int StackGrowth => -2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody
                ? EvmInstructions.Math3ParamCore<TOpMath, TTracingInst>(ref stack)
                : EvmInstructions.InstructionMath3Param<TGasPolicy, TOpMath, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct Math1Opcode<TOpMath, TTracingInst> : IOpcodeBody
        where TOpMath : struct, EvmInstructions.IOpMath1Param
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpMath>(ref gas);
        public static ulong FixedGasCost => TOpMath.GasCost;
        public static ulong? TraceGasCost => TOpMath.GasCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            if (!HasCheckedBody)
                return EvmInstructions.InstructionMath1Param<TGasPolicy, TOpMath, TTracingInst>(ref stack, ref gas, vm);

            return EvmInstructions.Math1ParamCore<TOpMath, TTracingInst, OffFlag>(ref stack);
        }
    }

    [SkipLocalsInit]
    private readonly struct BitwiseOpcode<TOpBitwise, TTracingInst> : IOpcodeBody
        where TOpBitwise : struct, EvmInstructions.IOpBitwise
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpBitwise>(ref gas);
        public static ulong FixedGasCost => TOpBitwise.GasCost;
        public static ulong? TraceGasCost => TOpBitwise.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            if (!HasCheckedBody)
                return EvmInstructions.InstructionBitwise<TGasPolicy, TOpBitwise, TTracingInst>(ref stack, ref gas, vm);

            return EvmInstructions.BitwiseCore<TOpBitwise, TTracingInst, OffFlag>(ref stack);
        }
    }

    [SkipLocalsInit]
    private readonly struct ExpOpcode<TTracingInst, Eip160> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where Eip160 : struct, IFlag
    {
        public static ulong? TraceGasCost => 0;
        public static int? TraceStackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionExp<TGasPolicy, TTracingInst, Eip160>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SignExtendOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.LowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.LowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.LowGasCost.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? EvmInstructions.SignExtendCore<TTracingInst, OffFlag>(ref stack)
                : EvmInstructions.InstructionSignExtend<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct CountLeadingZerosOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody => true;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.LowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.LowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.LowGasCost.GasCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.CountLeadingZerosCore<TTracingInst, OffFlag>(ref stack);
    }

    [SkipLocalsInit]
    private readonly struct ByteOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? EvmInstructions.ByteCore<TTracingInst, OffFlag>(ref stack)
                : EvmInstructions.InstructionByte<TGasPolicy, TTracingInst>(ref stack, ref gas);
    }

    [SkipLocalsInit]
    private readonly struct ShiftOpcode<TOpShift, TTracingInst> : IOpcodeBody
        where TOpShift : struct, EvmInstructions.IOpShift
        where TTracingInst : struct, IFlag
    {
        public static bool CallsOutOfLine => true;
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpShift>(ref gas);
        public static ulong FixedGasCost => TOpShift.GasCost;
        public static ulong? TraceGasCost => TOpShift.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? EvmInstructions.ShiftCore<TOpShift, TTracingInst, OffFlag>(ref stack)
                : EvmInstructions.InstructionShift<TGasPolicy, TOpShift, TTracingInst>(ref stack, ref gas);
    }

    [SkipLocalsInit]
    private readonly struct SarOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool CallsOutOfLine => true;
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 2;
        public static int StackGrowth => -1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? EvmInstructions.SarCore<TTracingInst, OffFlag>(ref stack)
                : EvmInstructions.InstructionSar<TGasPolicy, TTracingInst>(ref stack, ref gas);
    }

    [SkipLocalsInit]
    private readonly struct KeccakOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasCostOf.Sha3;
        public static int? TraceStackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionKeccak256<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct KeccakF1600Opcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasCostOf.KeccakF1600;
        public static int? TraceStackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionKeccakF1600<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct KeccakOpcode : IOpcodeBody
    {
        public static ulong? TraceGasCost => KeccakOpcode<OffFlag>.TraceGasCost;
        public static int? TraceStackInputs => KeccakOpcode<OffFlag>.TraceStackInputs;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            if (stack.Head < 2) return false;

            ref UInt256 offset = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            ref UInt256 length = ref Unsafe.Subtract(ref offset, 1);
            ulong count = length.u0;
            // Subtract one word so 32 and 64 become 0 and 32. Mask out their only differing bit.
            ulong invalid = unchecked(count - EvmStack.WordSize) & ~(ulong)EvmStack.WordSize;
            invalid |= offset.u1 | offset.u2 | offset.u3 | (offset.u0 >> 32) | length.u1 | length.u2 | length.u3;
            if (invalid != 0) return false;

            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            ulong cost = GasCostOf.Sha3 + GasCostOf.Sha3Word * (count / EvmStack.WordSize);
            if (gasLeft < cost) return false;

            ref byte source = ref state.Memory.GetActiveInitializedRange(offset.u0, count);
            if (Unsafe.IsNullRef(ref source)) return false;

            gasLeft -= cost;
            KeccakCache.ComputeTo(MemoryMarshal.CreateReadOnlySpan(ref source, (int)count), out ValueHash256 hash);
            Unsafe.WriteUnaligned(ref Unsafe.As<UInt256, byte>(ref length), Unsafe.As<ValueHash256, EvmWord>(ref hash).ByteSwap());
            stack.Head--;
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            KeccakOpcode<OffFlag>.Execute(ref stack, ref gas, vm, ref programCounter);
    }

    [SkipLocalsInit]
    private readonly struct EnvAddressOpcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpEnvAddress<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.Push20Bytes<TTracingInst, OffFlag>(ref MemoryMarshal.GetReference(TOpEnv.Operation(vm.VmState).Bytes))
                : EvmInstructions.InstructionEnvAddress<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct Env32BytesOpcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpEnv32Bytes<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.Push32Bytes<TTracingInst, OffFlag>(in TOpEnv.Operation(vm))
                : EvmInstructions.InstructionEnv32Bytes<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct EnvUInt256Opcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpEnvUInt256<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt256<TTracingInst, OffFlag>(TOpEnv.Operation(vm.VmState))
                : EvmInstructions.InstructionEnvUInt256<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct EnvUInt32Opcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpEnvUInt32<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt32<TTracingInst, OffFlag>(TOpEnv.Operation(vm.VmState))
                : EvmInstructions.InstructionEnvUInt32<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct EnvUInt64Opcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpEnvUInt64<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt64<TTracingInst, OffFlag>(TOpEnv.Operation(vm.VmState))
                : EvmInstructions.InstructionEnvUInt64<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlkAddressOpcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpBlkAddress<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.Push20Bytes<TTracingInst, OffFlag>(ref MemoryMarshal.GetReference(TOpEnv.Operation(vm).Bytes))
                : EvmInstructions.InstructionBlkAddress<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlkUInt256Opcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpBlkUInt256<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt256<TTracingInst, OffFlag>(TOpEnv.Operation(vm))
                : EvmInstructions.InstructionBlkUInt256<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlkUInt64Opcode<TOpEnv, TTracingInst> : IOpcodeBody
        where TOpEnv : struct, EvmInstructions.IOpBlkUInt64<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<TOpEnv>(ref gas);
        public static ulong FixedGasCost => TOpEnv.GasCost;
        public static ulong? TraceGasCost => TOpEnv.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt64<TTracingInst, OffFlag>(TOpEnv.Operation(vm))
                : EvmInstructions.InstructionBlkUInt64<TGasPolicy, TOpEnv, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BalanceOpcode<TTracingInst, TSpec> : IOpcodeBody where TTracingInst : struct, IFlag
        where TSpec : struct, EvmInstructions.IAccessSpec
    {
        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.BalanceCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionBalance<TGasPolicy, TTracingInst, TSpec>(ref stack, ref gas, vm);
    }

    /// <summary>CALLDATALOAD; with <typeparamref name="TFast"/>, untraced non-swizzled dispatch handles whole-word and out-of-bounds reads inline without a frame.</summary>
    /// <remarks>
    /// Partial-word reads (and stack underflow / out-of-gas) fall back via a direct tail call to the plain handler,
    /// keeping the out-of-line zero-padding call off the common path so RyuJIT compiles a frameless leaf handler with
    /// fewer callee-saved registers and no stack frame or security cookie on every load.
    /// </remarks>
    [SkipLocalsInit]
    private readonly struct CallDataLoadOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static bool CallsOutOfLine => true;
        public static bool HasCheckedBody => true;
        public static bool UsesVm => TTracingInst.IsActive;
        public static int StackInputs => 1;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (stack.Head < 1 || gasLeft < GasPolicy.VeryLowGasCost.GasCost || !TryLoad(ref stack))
                return false;

            gasLeft -= GasPolicy.VeryLowGasCost.GasCost;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryLoad(ref EvmStack stack)
        {
            ref byte slot = ref stack.PeekBytesByRefUnchecked();
            ref readonly UInt256 address = ref Unsafe.As<byte, UInt256>(ref slot);
            ulong offset = address.u0;
            nuint inputLength = (nuint)stack.InputDataLength;
            if (offset >= inputLength || (Vector256.IsHardwareAccelerated
                ? (Unsafe.ReadUnaligned<Vector256<ulong>>(ref slot) & ~Vector256.CreateScalar(ulong.MaxValue)) != Vector256<ulong>.Zero
                : !address.IsUint64))
            {
                Unsafe.InitBlockUnaligned(ref slot, 0, EvmStack.WordSize);
                return true;
            }

            if (inputLength - (nuint)offset < EvmStack.WordSize)
                return false;

            EvmStack.WriteWordFromBigEndianBytes(
                ref Unsafe.As<byte, EvmWord>(ref slot),
                ref Unsafe.Add(ref Unsafe.AsRef(in stack.InputData), (nuint)offset),
                EvmStack.WordSize);
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.CallDataLoadCore<TGasPolicy, TTracingInst>(ref stack, vm);
    }

    [SkipLocalsInit]
    private readonly struct CallDataCopyOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 3;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionCallDataCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    /// <summary>Copies a complete input range into the current backing store without leaving a gap.</summary>
    /// <remarks>Keep the plain body separate so the JIT can inline its gas and padding paths on a miss.</remarks>
    [SkipLocalsInit]
    private readonly struct CallDataCopyOpcode : IOpcodeBody
    {
        public static ulong? TraceGasCost => CallDataCopyOpcode<OffFlag>.TraceGasCost;
        public static int StackInputs => CallDataCopyOpcode<OffFlag>.StackInputs;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) =>
            TryCopyRange(ref stack, ref gas, ref state, returnData: false);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static bool TryCopyRange(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state, bool returnData)
        {
            if (stack.Head < 3) return false;

            ref UInt256 destination = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            ref UInt256 source = ref Unsafe.Subtract(ref destination, 1);
            ref UInt256 length = ref Unsafe.Subtract(ref destination, 2);
            ulong count = length.u0;
            ulong inputLength = returnData ? (uint)state.Vm.ReturnDataBuffer.Length : (ulong)stack.InputDataLength;
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (returnData && count == 0)
            {
                // EIP-211 still checks the source offset for an empty copy. The destination is ignored.
                if (gasLeft < GasCostOf.VeryLow || !length.IsZero || !source.IsUint64 || source.u0 > inputLength) return false;
                gasLeft -= GasCostOf.VeryLow;
                stack.Head -= 3;
                return true;
            }

            if (unchecked(count - 1) >= inputLength) return false;
            if (!CopyOperandsFitInt32(in destination, in source, in length) || source.u0 + count > inputLength) return false;

            ulong cost = GasCostOf.VeryLow + GasCostOf.Memory * ((count + 31) / EvmStack.WordSize);
            if (gasLeft < cost) return false;
            ulong remaining = gasLeft - cost;
            ulong expansion = state.Memory.GetRangeOverwriteCost(destination.u0, count);
            if (remaining < expansion) return false;

            ref byte input = ref returnData
                ? ref MemoryMarshal.GetReference(state.Vm.ReturnDataBuffer.Span)
                : ref Unsafe.AsRef(in stack.InputData);
            gasLeft = remaining - expansion;
            ref byte to = ref state.Memory.CommitRangeOverwrite(destination.u0, count);
            ref byte from = ref Unsafe.Add(ref input, (nint)source.u0);
            stack.Head -= 3;
            MemoryMarshal.CreateReadOnlySpan(ref from, (int)count).CopyTo(MemoryMarshal.CreateSpan(ref to, (int)count));
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            CallDataCopyOpcode<OffFlag>.Execute(ref stack, ref gas, vm, ref programCounter);
    }

    /// <summary>Pushes a non-negative native-width value.</summary>
    /// <remarks>
    /// A 64-bit target pushes the full limb: narrowing to <see cref="uint"/> costs a sign extension and a zero
    /// extension on RISC-V. A 32-bit target pushes a <see cref="uint"/>, whose upper limb half is stored from the
    /// zero register; any 64-bit conversion there spends an instruction building that half.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static EvmExceptionType PushNativeUInt<TTracingInst>(ref EvmStack stack, nint value)
        where TTracingInst : struct, IFlag =>
        IntPtr.Size == sizeof(ulong)
            ? stack.PushUInt64<TTracingInst, OffFlag>((ulong)value)
            : stack.PushUInt32<TTracingInst, OffFlag>((uint)value);

    [SkipLocalsInit]
    private readonly struct CodeSizeOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;
        public static int StackGrowth => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? PushNativeUInt<TTracingInst>(ref stack, stack.CodeLength)
                : EvmInstructions.InstructionCodeSize<TGasPolicy, TTracingInst>(ref stack, ref gas);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CopyOperandsFitInt32(in UInt256 destination, in UInt256 source, in UInt256 length)
    {
        Debug.Assert(length.u0 <= int.MaxValue);
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> combined = Vector256.LoadUnsafe(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in destination)))
                | Vector256.LoadUnsafe(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in source)))
                | Vector256.LoadUnsafe(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in length)));
            return (combined & ~Vector256.CreateScalar((ulong)int.MaxValue)) == Vector256<ulong>.Zero;
        }

        return (length.u1 | length.u2 | length.u3 | source.u1 | source.u2 | source.u3
            | destination.u1 | destination.u2 | destination.u3 | ((source.u0 | destination.u0) >> 31)) == 0;
    }

    /// <summary>Copies one word into active, initialized memory. Code reads are zero-padded and return data must contain the whole word.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCopyWord(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state, bool returnData)
    {
        const ulong Cost = GasCostOf.VeryLow + GasCostOf.Memory;
        ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
        if (stack.Head < 3 || gasLeft < Cost) return false;

        ref UInt256 destination = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
        ref UInt256 length = ref Unsafe.Subtract(ref destination, 2);
        if (length.u0 != EvmStack.WordSize) return false;

        ref UInt256 source = ref Unsafe.Subtract(ref destination, 1);
        if (!CopyOperandsFitInt32(in destination, in source, in length)) return false;

        if (returnData && source.u0 + EvmStack.WordSize > (ulong)state.Vm.ReturnDataBuffer.Length) return false;
        ref byte to = ref state.Memory.GetActiveInitializedWord(destination.u0);
        if (Unsafe.IsNullRef(ref to)) return false;

        ref byte start = ref stack.Code;
        if (returnData)
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            if (vm._returnDataScratch.GetRetainedSource(vm.ReturnDataBuffer) is not { } array) return false;
            start = ref MemoryMarshal.GetArrayDataReference(array);
        }

        // The execution buffer includes a zero word after the last code byte.
        ulong offset = returnData ? source.u0 : Math.Min(source.u0, (ulong)stack.CodeLength);
        ref byte from = ref Unsafe.Add(ref start, (nint)offset);
        MemoryMarshal.CreateReadOnlySpan(ref from, EvmStack.WordSize).CopyTo(MemoryMarshal.CreateSpan(ref to, EvmStack.WordSize));
        gasLeft -= Cost;
        stack.Head -= 3;
        return true;
    }

    [SkipLocalsInit]
    private readonly struct CodeCopyOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 3;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) =>
            TryCopyWord(ref stack, ref gas, ref state, returnData: false);

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionCodeCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct ExtCodeSizeOpcode<TTracingInst, Eip8038, Eip2929, Eip8279> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
    {
        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.ExtCodeCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            OpcodeResult result = EvmInstructions.InstructionExtCodeSize<TGasPolicy, TTracingInst, Eip8038, Eip2929, Eip8279>(ref stack, ref gas, vm, programCounter);
            programCounter = result.ProgramCounter;
            return result.Exception;
        }
    }

    [SkipLocalsInit]
    private readonly struct ExtCodeCopyOpcode<TTracingInst, Eip8038, Eip2929, Eip8279> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionExtCodeCopy<TGasPolicy, TTracingInst, Eip8038, Eip2929, Eip8279>(ref stack, ref gas, vm);

        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.ExtCodeCost;
        public static int StackInputs => 4;
    }

    [SkipLocalsInit]
    private readonly struct ReturnDataSizeOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? PushNativeUInt<TTracingInst>(ref stack, vm.ReturnDataBuffer.Length)
                : EvmInstructions.InstructionReturnDataSize<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct ReturnDataCopyOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 3;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) =>
            TryCopyWord(ref stack, ref gas, ref state, returnData: true);

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionReturnDataCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct ExtCodeHashOpcode<TTracingInst, TSpec> : IOpcodeBody where TTracingInst : struct, IFlag
        where TSpec : struct, EvmInstructions.IAccessSpec
    {
        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.ExtCodeHashCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionExtCodeHash<TGasPolicy, TTracingInst, TSpec>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SetCodeFromOpcode<TTracingInst, TSpec> : IOpcodeBody where TTracingInst : struct, IFlag
        where TSpec : struct, EvmInstructions.IAccessSpec
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionSetCodeFrom<TGasPolicy, TTracingInst, TSpec>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SetSelfDelegateOpcode : IOpcodeBody
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionSetSelfDelegate(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlockHashOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.BlockHashGasCost.GasCost;
        public static int? TraceStackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionBlockHash<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlockHashFromStateOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.BlockHashGasCost.GasCost;
        public static int? TraceStackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionBlockHashFromState<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct PrevRandaoOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            if (!HasCheckedBody) return EvmInstructions.InstructionPrevRandao<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
            vm.BlockContextReads |= BlockContextReads.PrevRandao;
            return stack.Push32Bytes<TTracingInst, OffFlag>(in vm.BlockExecutionContext.PrevRandao);
        }
    }

    [SkipLocalsInit]
    private readonly struct SelfBalanceOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool CallsOutOfLine => true;
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        public static bool UsesVm => true;
        public static int StackGrowth => 1;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.SelfBalanceGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.SelfBalanceGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.SelfBalanceGasCost.GasCost;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? EvmInstructions.InstructionSelfBalance<TGasPolicy, TTracingInst, OffFlag>(ref stack, ref gas, vm)
                : EvmInstructions.InstructionSelfBalance<TGasPolicy, TTracingInst, OnFlag>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlobHashOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.BlobHashGasCost.GasCost;
        public static int? TraceStackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionBlobHash<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct BlobBaseFeeOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionBlobBaseFee<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SlotNumOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionSlotNum<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct ApproveOpcode : IOpcodeBody
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionApprove(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct TxParamOpcode<TTracingInst, TEip8250> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TEip8250 : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionTxParam<TGasPolicy, TTracingInst, TEip8250>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct FrameDataLoadOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionFrameDataLoad<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct FrameDataCopyOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionFrameDataCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct FrameParamOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionFrameParam<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct HasClaimOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionHasClaim<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct TxTraceOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionTxTrace<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct EventDataCopyOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionEventDataCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct PopOpcode : IOpcodeBody
    {
        public static bool HasCheckedBody => true;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;
        public static int StackInputs => 1;
        public static int StackGrowth => -1;
        public static bool MovesHeadOnly => true;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            stack.Head--;
            return EvmExceptionType.None;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FitsMemoryOffset(ref ulong offset)
    {
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<ulong> word = Vector256.LoadUnsafe(ref offset);
            return (word & ~Vector256.CreateScalar((ulong)uint.MaxValue)) == Vector256<ulong>.Zero;
        }

        return (Unsafe.Add(ref offset, 1) | Unsafe.Add(ref offset, 2) | Unsafe.Add(ref offset, 3) | (offset >> 32)) == 0;
    }

    /// <summary>Untraced MLOAD first tries a word inside active, initialized memory.</summary>
    /// <remarks>
    /// The host handles expansion separately to keep its gas calculation off the common path.
    /// Only <see cref="GasPolicy.EthereumGasPolicy"/> supports charging the constant directly.
    /// </remarks>
    [SkipLocalsInit]
    private readonly struct MLoadOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 1;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (stack.Head < 1 || gasLeft < GasPolicy.VeryLowGasCost.GasCost)
                return false;

            ref byte slot = ref stack.PeekBytesByRefUnchecked();
            ref ulong offset = ref Unsafe.As<byte, ulong>(ref slot);
            if (!FitsMemoryOffset(ref offset))
                return false;

            ref byte source = ref state.Memory.GetActiveInitializedWord(offset);
            if (Unsafe.IsNullRef(ref source))
                return false;

            // Memory holds the word big-endian, or swizzled; the slot takes it in limb layout, over the offset it held.
            if (EvmPooledMemory.IsSwizzled)
                SwizzledMemory.LoadWord(ref Unsafe.As<byte, ulong>(ref slot), ref source);
            else
                EvmStack.WriteReversedWord(ref slot, ref source);
            gasLeft -= GasPolicy.VeryLowGasCost.GasCost;
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionMLoad<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    /// <summary>With <typeparamref name="TFast"/>, untraced MSTORE first tries a word in the current backing.</summary>
    /// <remarks>
    /// This includes appending a word. The host also clears gaps of up to eight words below the store.
    /// Other gaps, short gas or stack, a word that outgrows the backing or an offset of 2^32 or more run the plain
    /// handler. The fast path charges <see cref="GasPolicy.EthereumGasPolicy"/>'s constant and memory expansion
    /// directly, so no other policy gets it.
    /// </remarks>
    [SkipLocalsInit]
    private readonly struct MStoreOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 2;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (stack.Head < 2 || gasLeft < GasPolicy.VeryLowGasCost.GasCost)
                return false;

            ref ulong offset = ref Unsafe.As<byte, ulong>(ref stack.PeekBytesByRefUnchecked());
            if (!FitsMemoryOffset(ref offset))
                return false;

            ref byte destination = ref state.Memory.TryReserveStoreWord(offset, ref gasLeft);
            if (Unsafe.IsNullRef(ref destination)) return false;

            ref byte top = ref Unsafe.As<ulong, byte>(ref offset);
            // The value sits below the offset in limb layout; memory holds it big-endian, or swizzled.
            if (EvmPooledMemory.IsSwizzled)
                SwizzledMemory.StoreWord(ref destination, ref Unsafe.As<byte, ulong>(ref top));
            else
                EvmStack.WriteReversedWord(ref destination, ref Unsafe.Subtract(ref top, EvmStack.WordSize));
            stack.Head -= 2;
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionMStore<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    /// <summary>MSTORE8; with <typeparamref name="TFast"/>, untraced dispatch first tries a byte inside the active, initialized memory.</summary>
    /// <remarks>
    /// Every other case - short gas or stack, a byte that grows memory or lies past the initialized memory, an offset
    /// of 2^32 or more - runs the plain handler. The fast path charges <see cref="GasPolicy.EthereumGasPolicy"/>'s
    /// constant directly, so no other policy gets it.
    /// </remarks>
    [SkipLocalsInit]
    private readonly struct MStore8Opcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => 2;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state)
        {
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (stack.Head < 2 || gasLeft < GasPolicy.VeryLowGasCost.GasCost)
                return false;

            ref ulong offset = ref Unsafe.As<byte, ulong>(ref stack.PeekBytesByRefUnchecked());
            if (!FitsMemoryOffset(ref offset))
                return false;

            ref byte target = ref state.Memory.GetActiveInitializedByte(offset);
            if (Unsafe.IsNullRef(ref target))
                return false;

            ref byte top = ref stack.PeekBytesByRefUnchecked();
            byte value = Unsafe.Subtract(ref top, EvmStack.WordSize);
            (EvmPooledMemory.IsSwizzled ? ref SwizzledMemory.ByteAt(ref target) : ref target) = value;
            gasLeft -= GasPolicy.VeryLowGasCost.GasCost;
            stack.Head -= 2;
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionMStore8<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private static delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>
        SStoreOpcodeHandler<TTracingInst, TBodyTracing, TCancelable, Eip8038, Eip2929, Eip8279, Eip8360>(IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TBodyTracing : struct, IFlag
        where TCancelable : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag =>
        SpecFlags.NetGasMetering(spec)
            ? SpecFlags.Eip2200(spec)
                ? SpecFlags.Eip8037<Eip8038>(spec)
                    ? OpcodeHandler<SStoreMeteredOpcode<TBodyTracing, OnFlag, OnFlag, Eip8038, Eip2929, Eip8279, Eip8360>, TTracingInst, TCancelable>()
                    : OpcodeHandler<SStoreMeteredOpcode<TBodyTracing, OnFlag, OffFlag, Eip8038, Eip2929, Eip8279, Eip8360>, TTracingInst, TCancelable>()
                : SpecFlags.Eip8037<Eip8038>(spec)
                    ? OpcodeHandler<SStoreMeteredOpcode<TBodyTracing, OffFlag, OnFlag, Eip8038, Eip2929, Eip8279, Eip8360>, TTracingInst, TCancelable>()
                    : OpcodeHandler<SStoreMeteredOpcode<TBodyTracing, OffFlag, OffFlag, Eip8038, Eip2929, Eip8279, Eip8360>, TTracingInst, TCancelable>()
            : OpcodeHandler<SStoreUnmeteredOpcode<TBodyTracing, Eip8038, Eip2929, Eip8360>, TTracingInst, TCancelable>();

    // EIP-8360: in the context of a TCREATE account, SLOAD and SSTORE behave as TLOAD and TSTORE.
    [SkipLocalsInit]
    private readonly struct SLoadOpcode<TTracingInst, Eip8038, Eip2929, Eip8279, Eip8360> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag
    {
        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? 0 : spec.GasCosts.SLoadCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            Eip8360.IsActive && vm.VmState.IsTransientCreateContext
                ? EvmInstructions.InstructionTLoad<TGasPolicy, TTracingInst>(ref stack, ref gas, vm)
                : EvmInstructions.InstructionSLoad<TGasPolicy, TTracingInst, Eip8038, Eip2929, Eip8279>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SStoreMeteredOpcode<TTracingInst, TStipendFix, TEip8037, Eip8038, Eip2929, Eip8279, Eip8360> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TStipendFix : struct, IFlag
        where TEip8037 : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
        where Eip8360 : struct, IFlag
    {
        public static ulong? TraceGasCost => 0;
        public static int StackInputs => 2;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            Eip8360.IsActive && vm.VmState.IsTransientCreateContext
                ? EvmInstructions.InstructionTStore<TGasPolicy, TTracingInst>(ref stack, ref gas, vm)
                : EvmInstructions.InstructionSStoreMetered<TGasPolicy, TTracingInst, TStipendFix, TEip8037, Eip8038, Eip2929, Eip8279>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SStoreUnmeteredOpcode<TTracingInst, Eip8038, Eip2929, Eip8360> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
        where Eip2929 : struct, IFlag
        where Eip8360 : struct, IFlag
    {
        public static ulong? TraceGasCost => 0;
        public static int StackInputs => 2;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            Eip8360.IsActive && vm.VmState.IsTransientCreateContext
                ? EvmInstructions.InstructionTStore<TGasPolicy, TTracingInst>(ref stack, ref gas, vm)
                : EvmInstructions.InstructionSStoreUnmetered<TGasPolicy, TTracingInst, Eip8038, Eip2929>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct JumpOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool ChargesFixedGas => true;
        // Only counting the skipped JUMPDEST reads the virtual machine.
        public static bool UsesVm => DispatchFlags.CountOpcodes;
        public static bool MayJump => true;
        public static ulong? TraceGasCost => GasPolicy.JumpGasCost.GasCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            OpcodeResult result = TTracingInst.IsActive
                ? EvmInstructions.InstructionJump(ref stack, ref gas, vm, programCounter)
                : EvmInstructions.InstructionJumpAndSkipJumpDest(ref stack, ref gas, vm, programCounter);
            programCounter = result.ProgramCounter;
            return result.Exception;
        }
    }

    [SkipLocalsInit]
    private readonly struct ProgramCounterOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;
        public static int StackGrowth => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? PushNativeUInt<TTracingInst>(ref stack, programCounter - 1)
                : EvmInstructions.InstructionProgramCounter<TGasPolicy, TTracingInst>(ref stack, ref gas, vm, programCounter);
    }

    [SkipLocalsInit]
    private readonly struct GasOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;
        public static int StackGrowth => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody ? stack.PushUInt64<TTracingInst, OffFlag>(TGasPolicy.GetRemainingGas(in gas))
                : EvmInstructions.InstructionGas<TGasPolicy, TTracingInst>(ref stack, ref gas);
    }

    [SkipLocalsInit]
    private readonly struct JumpDestOpcode : IOpcodeBody
    {
        public static bool HasCheckedBody => true;
        public static ulong? TraceGasCost => GasPolicy.JumpDestGasCost.GasCost;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.JumpDestGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.JumpDestGasCost.GasCost;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmExceptionType.None;
    }

    [SkipLocalsInit]
    private readonly struct CallSubOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool MayJump => true;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            OpcodeResult result = TTracingInst.IsActive
                ? EvmInstructions.InstructionCallSub(ref stack, ref gas, vm, programCounter)
                : EvmInstructions.InstructionCallSubAndSkipCallDest(ref stack, ref gas, vm, programCounter);
            programCounter = result.ProgramCounter;
            return result.Exception;
        }
    }

    /// <summary>EIP-7979 <c>CALLDEST</c>: a no-op marker priced as a <c>JUMPDEST</c>.</summary>
    [SkipLocalsInit]
    private readonly struct CallDestOpcode : IOpcodeBody
    {
        public static ulong? TraceGasCost => GasPolicy.JumpDestGasCost.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            TGasPolicy.UpdateGas<GasPolicy.JumpDestGasCost>(ref gas) ? EvmExceptionType.None : EvmExceptionType.OutOfGas;
    }

    [SkipLocalsInit]
    private readonly struct ReturnSubOpcode : IOpcodeBody
    {
        public static bool MayJump => true;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionReturnSub(ref gas, vm, ref programCounter);
    }

    [SkipLocalsInit]
    private readonly struct TLoadOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.TLoadGasCost.GasCost;
        public static int StackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionTLoad<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct VouchOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => Eip8565Constants.VouchGasCost;
        public static int StackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionVouch<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct TStoreOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.TStoreGasCost.GasCost;
        public static int StackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionTStore<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct MCopyOpcode<TTracingInst, TFast> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TFast : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int? TraceStackInputs => 3;
        public static bool HasUntracedFastPath
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => TFast.IsActive && !TTracingInst.IsActive && !EvmPooledMemory.IsSwizzled && typeof(TGasPolicy) == typeof(GasPolicy.EthereumGasPolicy);
        }

        private const ulong MaxFastLength = 1024;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryExecuteFast(ref EvmStack stack, ref TGasPolicy gas, ref DispatchState state) =>
            TryCopyInPlace(ref stack, ref gas, ref state.Memory);

        /// <summary>A copy of <see cref="MaxFastLength"/> bytes at most, within memory already active and initialized, so it needs no expansion.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryCopyInPlace(ref EvmStack stack, ref TGasPolicy gas, ref EvmPooledMemory memory)
        {
            ref ulong gasLeft = ref Unsafe.As<TGasPolicy, GasPolicy.EthereumGasPolicy>(ref gas).Value;
            if (stack.Head < 3)
                return false;

            ref UInt256 destination = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            ref UInt256 source = ref Unsafe.Subtract(ref destination, 1);
            ref UInt256 length = ref Unsafe.Subtract(ref destination, 2);
            ulong count = length.u0;
            if (count > MaxFastLength) return false;

            ulong cost = GasCostOf.VeryLow + GasCostOf.VeryLow * ((count + 31) / 32);
            if (gasLeft < cost) return false;

            // A zero length ignores both offsets, even when they do not fit a native word.
            bool empty = Vector256.IsHardwareAccelerated ? length.IsZero : (length.u1 | length.u2 | length.u3 | count) == 0;
            if (!empty)
            {
                // Array offsets fit in 31 bits, so the end of either range fits in 32.
                if (!CopyOperandsFitInt32(in destination, in source, in length)) return false;
                ulong src = source.u0;
                ulong dst = destination.u0;

                // Active and initialized memory are both prefixes. Checking the later range covers both.
                ref byte start = ref memory.GetActiveInitializedRange(0, Math.Max(src, dst) + count);
                if (Unsafe.IsNullRef(ref start)) return false;

                gasLeft -= cost;
                ref byte from = ref Unsafe.Add(ref start, (nint)src);
                ref byte to = ref Unsafe.Add(ref start, (nint)dst);
                // Overlapping ranges copy as MCOPY specifies: as if through an intermediate buffer.
                MemoryMarshal.CreateReadOnlySpan(ref from, (int)count).CopyTo(MemoryMarshal.CreateSpan(ref to, (int)count));
            }
            else
            {
                gasLeft -= GasCostOf.VeryLow;
            }

            stack.Head -= 3;
            return true;
        }

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionMCopy<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct Push0Opcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.BaseGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.BaseGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.BaseGasCost.GasCost;
        public static int StackGrowth => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody
                ? stack.PushZero<TTracingInst, OffFlag>()
                : EvmInstructions.InstructionPush0<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    /// <typeparam name="TCallSub">Whether an untraced EIP-7979 <c>CALLSUB</c> after the push runs fused with it.</typeparam>
    [SkipLocalsInit]
    private readonly struct Push2Opcode<TTracingInst, TCallSub> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TCallSub : struct, IFlag
    {
        public static ulong? TraceGasCost => GasCostOf.VeryLow;
        public static int StackGrowth => 1;
        public static bool ChargesFixedGas => true;
        // Only counting the fused opcodes or a fused CALLSUB reads the virtual machine.
        public static bool UsesVm => DispatchFlags.CountOpcodes || TCallSub.IsActive;
        public static bool StaysInline
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }
        // Untraced PUSH2 runs a following JUMP, JUMPI or fused CALLSUB itself.
        public static bool MayJump => !TTracingInst.IsActive;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            nint fusedOpCodeCount = 0;
            return EvmInstructions.InstructionPush2Core<TGasPolicy, TTracingInst, OnFlag, TCallSub, OffFlag>(ref stack, ref gas, ref vm, ref programCounter, ref fusedOpCodeCount);
        }
    }

    [SkipLocalsInit]
    private readonly struct PushOpcode<TOpCount, TTracingInst> : IOpcodeBody
        where TOpCount : struct, EvmInstructions.IOpCount
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackGrowth => 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            if (!HasCheckedBody)
                return EvmInstructions.InstructionPush<TGasPolicy, TOpCount, TTracingInst>(ref stack, ref gas, ref programCounter);

            if (DispatchFlags.UntracedFastPaths && TOpCount.Count is 3 or 5 or 6 or 7)
            {
                // Execution padding makes the full load safe even for a truncated PUSH. Discard any following code.
                ulong word = Bytes.Bswap64(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref stack.Code, programCounter)));
                _ = stack.PushUInt64<OffFlag, OffFlag>(word >> ((sizeof(ulong) - TOpCount.Count) * 8));
            }
            else
            {
                _ = TOpCount.Push<TTracingInst, OffFlag, OffFlag>(ref stack, programCounter);
            }
            programCounter += TOpCount.Count;
            return EvmExceptionType.None;
        }
    }

    [SkipLocalsInit]
    private readonly struct DupOpcode<TOpCount, TTracingInst> : IOpcodeBody
        where TOpCount : struct, EvmInstructions.IOpCount
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => TOpCount.Count;
        public static int StackGrowth => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody
                ? stack.Dup<TTracingInst, OffFlag>(TOpCount.Count)
                : EvmInstructions.InstructionDup<TGasPolicy, TOpCount, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct SwapOpcode<TOpCount, TTracingInst> : IOpcodeBody
        where TOpCount : struct, EvmInstructions.IOpCount
        where TTracingInst : struct, IFlag
    {
        public static bool HasCheckedBody
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => !TTracingInst.IsActive;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryConsumeGas(ref TGasPolicy gas) => TGasPolicy.UpdateGas<GasPolicy.VeryLowGasCost>(ref gas);
        public static ulong FixedGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static int StackInputs => TOpCount.Count + 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            HasCheckedBody
                ? stack.Swap<TTracingInst, OffFlag>(TOpCount.Count + 1)
                : EvmInstructions.InstructionSwap<TGasPolicy, TOpCount, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct LogOpcode<TOpCount> : IOpcodeBody where TOpCount : struct, EvmInstructions.IOpCount
    {
        public static ulong? TraceGasCost => 0;
        public static int? TraceStackInputs => TOpCount.Count + 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionLog<TGasPolicy, TOpCount>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct DupNOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionDupN<TGasPolicy, TTracingInst>(ref stack, ref gas, ref programCounter);
    }

    [SkipLocalsInit]
    private readonly struct SwapNOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionSwapN<TGasPolicy, TTracingInst>(ref stack, ref gas, ref programCounter);
    }

    [SkipLocalsInit]
    private readonly struct ExchangeOpcode<TTracingInst> : IOpcodeBody where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => GasPolicy.VeryLowGasCost.GasCost;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionExchange<TGasPolicy, TTracingInst>(ref stack, ref gas, ref programCounter);
    }

    [SkipLocalsInit]
    private readonly struct CreateOpcode<TOpCreate, TTracingInst, TEip8037, TSpec> : IOpcodeBody
        where TOpCreate : struct, EvmInstructions.IOpCreate
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TSpec : struct, EvmInstructions.ICreateSpec
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionCreate<TGasPolicy, TOpCreate, TTracingInst, TEip8037, TSpec>(ref stack, ref gas, vm);

        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => GasPolicy.CreateGasCost.Base<TOpCreate>(spec.IsEip8038Enabled, TEip8037.IsActive);
        public static int StackInputs => TOpCreate.IsSalted ? 4 : 3;
    }

    [SkipLocalsInit]
    private readonly struct CallOpcode<TOpCall, TTracingInst, TEip8037, TEip7708, TSpec> : IOpcodeBody
        where TOpCall : struct, EvmInstructions.IOpCall
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
        where TSpec : struct, EvmInstructions.ICallSpec
    {
        public static ulong? GetSpecTraceGasCost(IReleaseSpec spec) => spec.UseHotAndColdStorage ? GasCostOf.WarmStateRead : spec.GasCosts.CallCost;
        public static int StackInputs => TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.CALLCODE ? 7 : 6;
        public static bool ReportsOwnUnderflow => true;
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionCall<TGasPolicy, TOpCall, TTracingInst, TEip8037, TEip7708, TSpec>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct PayOpcode<TTracingInst, TEip8037, TEip7708, TSpec> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
        where TSpec : struct, EvmInstructions.ICallSpec
    {
        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionPay<TGasPolicy, TTracingInst, TEip8037, TEip7708, TSpec>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct ReturnOpcode<TTracingInst> : IOpcodeBody
        where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => 0;
        public static int StackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionReturn<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct RevertOpcode<TTracingInst> : IOpcodeBody
        where TTracingInst : struct, IFlag
    {
        public static ulong? TraceGasCost => 0;
        public static int StackInputs => 2;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionRevert<TGasPolicy, TTracingInst>(ref stack, ref gas, vm);
    }

    [SkipLocalsInit]
    private readonly struct InvalidOpcode : IOpcodeBody
    {
        public static bool UsesVm => true;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter)
        {
            EvmExceptionType result = EvmInstructions.InstructionInvalid(ref stack, ref gas, vm);
            if (result == EvmExceptionType.BadInstruction && vm.IsTracingActions)
                vm.TraceInvalidOpcode(Instruction.INVALID);
            return result;
        }
    }

    [SkipLocalsInit]
    private readonly struct SelfDestructOpcode<TTracingInst, TEip8037, TEip7708, TSpec, TOpcodeHooks> : IOpcodeBody
        where TTracingInst : struct, IFlag
        where TEip8037 : struct, IFlag
        where TEip7708 : struct, IFlag
        where TSpec : struct, EvmInstructions.ISelfDestructSpec
        where TOpcodeHooks : struct, IFlag
    {
        public static ulong? TraceGasCost => EvmInstructions.SelfDestructConstantGas<TSpec>();
        public static int? TraceStackInputs => 1;

        public static EvmExceptionType Execute(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm, ref nint programCounter) =>
            EvmInstructions.InstructionSelfDestruct<TGasPolicy, TTracingInst, TEip8037, TEip7708, TSpec, TOpcodeHooks>(ref stack, ref gas, vm);
    }
}
