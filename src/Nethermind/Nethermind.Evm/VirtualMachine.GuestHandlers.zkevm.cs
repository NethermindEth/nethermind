// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Zkvm.Abstractions;
using static Nethermind.Evm.GuestWord;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// The untraced, uncancelable table gets handlers that finish their common case without a call and leave
    /// for every other case through a tail call into the shared handler of the same opcode, which starts it
    /// over from the unchanged arguments. RyuJIT saves the callee-saved registers on every path of a method
    /// that calls anywhere, so keeping the rare cases out of line keeps the common one frameless.
    /// </para>
    /// <para>
    /// The handlers follow the guest's dispatch conventions (see <see cref="RawCalliHelper"/>): they take the stack head
    /// from its argument and hand it on, count no opcodes, and read up to <see cref="CodeInfo.DispatchPadding"/> bytes
    /// past the end of the code, where a fused shape fails to match on a STOP and a push reads zero immediates, as the
    /// EVM pads them. They charge <see cref="EthereumGasPolicy"/>'s constants directly rather than through the policy's
    /// hooks, so no other policy gets them.
    /// </para>
    /// <para>
    /// A fallback names the shared handler by its generic instantiation, which the opcode-naming weaver does not
    /// rename, so the guest carries a second, anonymous copy of each fallback target, and profiles show the time spent
    /// in it under <c>ExecuteOpcode</c>.
    /// </para>
    /// </remarks>
    static partial void ConfigureBuildHandlers<TTracingInst, TCancelable>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup,
        IReleaseSpec spec)
        where TTracingInst : struct, IFlag
        where TCancelable : struct, IFlag
    {
        if (TTracingInst.IsActive || TCancelable.IsActive || typeof(TGasPolicy) != typeof(EthereumGasPolicy)) return;

        // The build of the untraced table is the last one before the table is set, so its entries are the ones kept.
        if (_opcodeTable is { NoTrace: null })
            _sharedHandlers = (delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[])lookup.Clone();

        if (AirbenderFlag.IsActive)
            AirbenderArithmetic.Initialize();

        lookup[(int)Instruction.PUSH1] = AsTableEntry(&RawCalliHelper.ExecutePush1);
        lookup[(int)Instruction.DUP1] = AsTableEntry(&RawCalliHelper.ExecuteDup1<RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.POP] = AsTableEntry(&RawCalliHelper.ExecutePop<RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.ISZERO] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.IsZeroCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.EQ] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.EqualCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.LT] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.LessThanCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.GT] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.GreaterThanCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.SLT] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.SignedLessThanCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.SGT] = AsTableEntry(&RawCalliHelper.ExecuteCondition<RawCalliHelper.SignedGreaterThanCondition, RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.PUSH2] = AsTableEntry(&RawCalliHelper.ExecutePush2<RawCalliHelper.TestedShape>);
        lookup[(int)Instruction.PUSH3] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op3>);
        lookup[(int)Instruction.PUSH4] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op4>);
        lookup[(int)Instruction.PUSH5] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op5>);
        lookup[(int)Instruction.PUSH6] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op6>);
        lookup[(int)Instruction.PUSH7] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op7>);
        lookup[(int)Instruction.PUSH8] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op8>);
        lookup[(int)Instruction.PUSH9] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op9>);
        lookup[(int)Instruction.PUSH10] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op10>);
        lookup[(int)Instruction.PUSH11] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op11>);
        lookup[(int)Instruction.PUSH12] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op12>);
        lookup[(int)Instruction.PUSH13] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op13>);
        lookup[(int)Instruction.PUSH14] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op14>);
        lookup[(int)Instruction.PUSH15] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op15>);
        lookup[(int)Instruction.PUSH16] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op16>);
        lookup[(int)Instruction.PUSH17] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op17>);
        lookup[(int)Instruction.PUSH18] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op18>);
        lookup[(int)Instruction.PUSH19] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op19>);
        lookup[(int)Instruction.PUSH20] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op20>);
        lookup[(int)Instruction.PUSH21] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op21>);
        lookup[(int)Instruction.PUSH22] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op22>);
        lookup[(int)Instruction.PUSH23] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op23>);
        lookup[(int)Instruction.PUSH24] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op24>);
        lookup[(int)Instruction.PUSH25] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op25>);
        lookup[(int)Instruction.PUSH26] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op26>);
        lookup[(int)Instruction.PUSH27] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op27>);
        lookup[(int)Instruction.PUSH28] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op28>);
        lookup[(int)Instruction.PUSH29] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op29>);
        lookup[(int)Instruction.PUSH30] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op30>);
        lookup[(int)Instruction.PUSH31] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op31>);
        lookup[(int)Instruction.PUSH32] = AsTableEntry(&RawCalliHelper.ExecutePush<EvmInstructions.Op32>);
        lookup[(int)Instruction.JUMP] = AsTableEntry(&RawCalliHelper.ExecuteJumpToAnalyzedDestination);
        lookup[(int)Instruction.JUMPI] = AsTableEntry(&RawCalliHelper.ExecuteJumpIfToAnalyzedDestination);
        lookup[(int)Instruction.MLOAD] = AsTableEntry(&RawCalliHelper.ExecuteMLoadFromActiveMemory);
        lookup[(int)Instruction.MSTORE] = AsTableEntry(&RawCalliHelper.ExecuteMStoreInsideBacking);
        lookup[(int)Instruction.MSTORE8] = AsTableEntry(&RawCalliHelper.ExecuteMStore8InsideActiveMemory);
        lookup[(int)Instruction.CALLDATACOPY] = AsTableEntry(&RawCalliHelper.ExecuteDataCopyIntoWritten<RawCalliHelper.CallDataSource>);
        lookup[(int)Instruction.CODECOPY] = AsTableEntry(&RawCalliHelper.ExecuteDataCopyIntoWritten<RawCalliHelper.CodeSource>);
        if (SpecFlags.Eip2929(spec))
        {
            // The EIP-8038 storage handlers do not fit Airbender's 4 MiB ROM, so there the shared handlers run them.
            if (!SpecFlags.Eip8038(spec))
                SetStorageHandlers<Eip8038Off>(lookup, spec);
            else if (!AirbenderFlag.IsActive)
                SetStorageHandlers<Eip8038On>(lookup, spec);
        }
        if (SpecFlags.Eip2929(spec) && SpecFlags.Eip150(spec) && SpecFlags.Eip158(spec) && !SpecFlags.Eip8279(spec) && !SpecFlags.Eip8360(spec))
        {
            if (SpecFlags.Eip8038(spec))
                SetCallHandlers<OnFlag, Eip8038On>(lookup);
            else
                SetCallHandlers<OffFlag, Eip8038Off>(lookup);
        }
        if (spec.TransientStorageEnabled)
        {
            lookup[(int)Instruction.TLOAD] = AsTableEntry(&RawCalliHelper.ExecuteTLoad);
            lookup[(int)Instruction.TSTORE] = AsTableEntry(&RawCalliHelper.ExecuteTStore);
        }
        lookup[(int)Instruction.CALLDATALOAD] = AsTableEntry(&RawCalliHelper.ExecuteCallDataLoadOfWholeWord);
        lookup[(int)Instruction.CALLDATASIZE] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.CallDataSizeValue>);
        lookup[(int)Instruction.GAS] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.GasValue>);
        lookup[(int)Instruction.MSIZE] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.MemorySizeValue>);
        lookup[(int)Instruction.CODESIZE] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.CodeSizeValue>);
        lookup[(int)Instruction.JUMPDEST] = AsTableEntry(&RawCalliHelper.ExecuteJumpDest);
        if (spec.ReturnDataOpcodesEnabled)
        {
            lookup[(int)Instruction.RETURNDATASIZE] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.ReturnDataSizeValue>);
            lookup[(int)Instruction.RETURNDATACOPY] = AsTableEntry(&RawCalliHelper.ExecuteDataCopyIntoWritten<RawCalliHelper.ReturnDataSource>);
        }
        if (spec.IncludePush0Instruction)
            lookup[(int)Instruction.PUSH0] = AsTableEntry(&RawCalliHelper.ExecutePushValue<RawCalliHelper.ZeroValue>);
        if (!spec.IsEip7709Enabled)
            lookup[(int)Instruction.BLOCKHASH] = AsTableEntry(&RawCalliHelper.ExecuteBlockHash);
        if (spec.SelfBalanceOpcodeEnabled)
            lookup[(int)Instruction.SELFBALANCE] = AsTableEntry(&RawCalliHelper.ExecuteSelfBalance);
        lookup[(int)Instruction.COINBASE] = AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.CoinbaseWord>);
        lookup[(int)Instruction.TIMESTAMP] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.TimestampWord>);
        lookup[(int)Instruction.NUMBER] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.NumberWord>);
        lookup[(int)Instruction.PREVRANDAO] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.PrevRandaoWord>);
        lookup[(int)Instruction.GASLIMIT] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.GasLimitWord>);
        if (spec.ChainIdOpcodeEnabled)
            lookup[(int)Instruction.CHAINID] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.ChainIdWord>);
        if (spec.BaseFeeEnabled)
            lookup[(int)Instruction.BASEFEE] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.BaseFeeWord>);
        if (spec.BlobBaseFeeEnabled)
            lookup[(int)Instruction.BLOBBASEFEE] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.BlobBaseFeeWord>);
        if (spec.IsEip7843Enabled)
            lookup[(int)Instruction.SLOTNUM] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.SlotNumWord>);
        lookup[(int)Instruction.ADDRESS] = AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.AddressWord>);
        lookup[(int)Instruction.CALLER] = AsTableEntry(&RawCalliHelper.ExecutePushAddressWord<RawCalliHelper.CallerWord>);
        lookup[(int)Instruction.ORIGIN] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.OriginWord>);
        lookup[(int)Instruction.CALLVALUE] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.CallValueWord>);
        lookup[(int)Instruction.GASPRICE] = AsTableEntry(&RawCalliHelper.ExecutePushContextWord<RawCalliHelper.GasPriceWord>);
        lookup[(int)Instruction.KECCAK256] = AsTableEntry(&RawCalliHelper.ExecuteKeccak256OfActiveMemory);
        if (spec.MCopyIncluded)
            lookup[(int)Instruction.MCOPY] = AsTableEntry(&RawCalliHelper.ExecuteMCopyInsideMemory);
        if (spec.IsEip8024Enabled)
        {
            lookup[(int)Instruction.DUPN] = AsTableEntry(&RawCalliHelper.ExecuteDupN);
            lookup[(int)Instruction.SWAPN] = AsTableEntry(&RawCalliHelper.ExecuteSwapN);
            lookup[(int)Instruction.EXCHANGE] = AsTableEntry(&RawCalliHelper.ExecuteExchange);
        }
        if (spec.IsEip4844Enabled)
            lookup[(int)Instruction.BLOBHASH] = AsTableEntry(&RawCalliHelper.ExecuteBlobHash);
        lookup[(int)Instruction.ADD] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.AddOperation>);
        lookup[(int)Instruction.SUB] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.SubtractOperation>);
        lookup[(int)Instruction.AND] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.AndOperation>);
        lookup[(int)Instruction.OR] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.OrOperation>);
        lookup[(int)Instruction.XOR] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.XorOperation>);
        lookup[(int)Instruction.MUL] = AsTableEntry(&RawCalliHelper.ExecuteMul);
        lookup[(int)Instruction.DIV] = AsTableEntry(&RawCalliHelper.ExecuteDiv);
        if (ZiskFlag.IsActive)
            lookup[(int)Instruction.SDIV] = AsTableEntry(&RawCalliHelper.ExecuteSDiv);
        lookup[(int)Instruction.ADDMOD] = AsTableEntry(&RawCalliHelper.ExecuteModular<EvmInstructions.OpAddMod>);
        lookup[(int)Instruction.MULMOD] = AsTableEntry(&RawCalliHelper.ExecuteModular<EvmInstructions.OpMulMod>);
        lookup[(int)Instruction.SIGNEXTEND] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.SignExtendOperation>);
        lookup[(int)Instruction.NOT] = AsTableEntry(&RawCalliHelper.ExecuteNot);
        if (spec.CLZEnabled)
            lookup[(int)Instruction.CLZ] = AsTableEntry(&RawCalliHelper.ExecuteClz);
        lookup[(int)Instruction.BYTE] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.ByteOperation>);
        lookup[(int)Instruction.DUP2] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op2>);
        lookup[(int)Instruction.DUP3] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op3>);
        lookup[(int)Instruction.DUP4] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op4>);
        lookup[(int)Instruction.DUP5] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op5>);
        lookup[(int)Instruction.DUP6] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op6>);
        lookup[(int)Instruction.DUP7] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op7>);
        lookup[(int)Instruction.DUP8] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op8>);
        lookup[(int)Instruction.DUP9] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op9>);
        lookup[(int)Instruction.DUP10] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op10>);
        lookup[(int)Instruction.DUP11] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op11>);
        lookup[(int)Instruction.DUP12] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op12>);
        lookup[(int)Instruction.DUP13] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op13>);
        lookup[(int)Instruction.DUP14] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op14>);
        lookup[(int)Instruction.DUP15] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op15>);
        lookup[(int)Instruction.DUP16] = AsTableEntry(&RawCalliHelper.ExecuteDup<EvmInstructions.Op16>);
        lookup[(int)Instruction.SWAP1] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op1>);
        lookup[(int)Instruction.SWAP2] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op2>);
        lookup[(int)Instruction.SWAP3] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op3>);
        lookup[(int)Instruction.SWAP4] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op4>);
        lookup[(int)Instruction.SWAP5] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op5>);
        lookup[(int)Instruction.SWAP6] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op6>);
        lookup[(int)Instruction.SWAP7] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op7>);
        lookup[(int)Instruction.SWAP8] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op8>);
        lookup[(int)Instruction.SWAP9] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op9>);
        lookup[(int)Instruction.SWAP10] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op10>);
        lookup[(int)Instruction.SWAP11] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op11>);
        lookup[(int)Instruction.SWAP12] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op12>);
        lookup[(int)Instruction.SWAP13] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op13>);
        lookup[(int)Instruction.SWAP14] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op14>);
        lookup[(int)Instruction.SWAP15] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op15>);
        lookup[(int)Instruction.SWAP16] = AsTableEntry(&RawCalliHelper.ExecuteSwap<EvmInstructions.Op16>);
        if (spec.ShiftOpcodesEnabled)
        {
            lookup[(int)Instruction.SHL] = AsTableEntry(&RawCalliHelper.ExecuteShl);
            lookup[(int)Instruction.SHR] = AsTableEntry(&RawCalliHelper.ExecuteShr);
            lookup[(int)Instruction.SAR] = AsTableEntry(&RawCalliHelper.ExecuteBinary<RawCalliHelper.ArithmeticShiftRightOperation>);
        }
    }

    /// <summary>Sets the guest's SLOAD and SSTORE handlers for the EIP-8038 setting the shared table picks.</summary>
    private static void SetStorageHandlers<TEip8038>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup, IReleaseSpec spec)
        where TEip8038 : struct, IEip8038Flag
    {
        lookup[(int)Instruction.SLOAD] = SpecFlags.Eip8360(spec)
            ? AsTableEntry(&RawCalliHelper.ExecuteSLoad<TEip8038, OnFlag>)
            : AsTableEntry(&RawCalliHelper.ExecuteSLoad<TEip8038, OffFlag>);
        if (SpecFlags.NetGasMetering(spec) && SpecFlags.Eip2200(spec) && !SpecFlags.Eip8279(spec) && !SpecFlags.Eip8360(spec))
            lookup[(int)Instruction.SSTORE] = AsTableEntry(&RawCalliHelper.ExecuteSStore<TEip8038>);
    }

    /// <summary>Sets the guest's CALL, CALLCODE, STATICCALL and DELEGATECALL handlers for the fork rules the shared table picks.</summary>
    /// <typeparam name="TAmsterdam">EIP-2780, EIP-7708 and EIP-8037, which activate with EIP-8038 in the guest's fork range.</typeparam>
    private static void SetCallHandlers<TAmsterdam, Eip8038>(
        delegate*<ref EvmStack, ref TGasPolicy, ref DispatchState, nint, nint, EvmExceptionType>[] lookup)
        where TAmsterdam : struct, IFlag
        where Eip8038 : struct, IEip8038Flag
    {
        lookup[(int)Instruction.CALL] = AsTableEntry(&RawCalliHelper.ExecuteCall<EvmInstructions.OpCall, TAmsterdam, TAmsterdam,
            EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, TAmsterdam, Eip8038, OffFlag, OffFlag>>);
        lookup[(int)Instruction.CALLCODE] = AsTableEntry(&RawCalliHelper.ExecuteCall<EvmInstructions.OpCallCode, TAmsterdam, TAmsterdam,
            EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, TAmsterdam, Eip8038, OffFlag, OffFlag>>);
        lookup[(int)Instruction.STATICCALL] = AsTableEntry(&RawCalliHelper.ExecuteCall<EvmInstructions.OpStaticCall, TAmsterdam, TAmsterdam,
            EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, TAmsterdam, Eip8038, OffFlag, OffFlag>>);
        lookup[(int)Instruction.DELEGATECALL] = AsTableEntry(&RawCalliHelper.ExecuteCall<EvmInstructions.OpDelegateCall, TAmsterdam, TAmsterdam,
            EvmInstructions.CallSpec<OnFlag, OnFlag, OnFlag, TAmsterdam, Eip8038, OffFlag, OffFlag>>);
    }

    private static partial class RawCalliHelper
    {
        private const int LimbsPerWord = EvmStack.WordSize / sizeof(ulong);

        /// <summary>The table entry for <paramref name="handler"/>, a handler with the guest's dispatch signature.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint Entry(
            delegate*<ref EvmStack, nuint, ref DispatchState, ref byte, nint, nint*, ref byte, ref byte, EvmExceptionType> handler) =>
            (nint)handler;

        /// <summary>Charges <paramref name="cost"/> to <paramref name="gas"/>, or reports that it does not cover it and leaves it unchanged.</summary>
        /// <remarks>
        /// Tests the sign of the charged gas, which is exact for carried gas of at most <see cref="nint.MaxValue"/> (see
        /// <see cref="ChainGas"/>): the charge doubles as the test, one instruction fewer than comparing first, and only
        /// the miss pays it back. On a 32-bit guest a cost past <see cref="int.MaxValue"/> exceeds any carried gas. Gas
        /// that <see cref="ChargeUntested"/> left negative fails the test as well.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryCharge(ref nuint gas, ulong cost)
        {
            if (IntPtr.Size == sizeof(uint) && cost > int.MaxValue) return false;
            gas -= (nuint)cost;
            if ((nint)gas >= 0) return true;
            gas += (nuint)cost;
            return false;
        }

        /// <summary>Charges the fixed <paramref name="cost"/> of an opcode to <paramref name="gas"/> without testing that it covers it.</summary>
        /// <returns>Always <see langword="true"/>, so it takes the place of <see cref="TryCharge"/> in a handler's guard.</returns>
        /// <remarks>
        /// Only for a handler that has no other use of the gas and whose effects stay in the frame. A shortfall leaves the
        /// gas negative, and the next sign test halts the frame out of gas: <see cref="TryCharge"/>, <see cref="Covers"/>,
        /// and the entry of the shared handlers. Every jump tests, so a loop cannot run on a shortfall, and straight-line
        /// code ends at a shared handler: at the latest the STOP that pads the code. A frame that halts on an exception
        /// consumes all its gas and drops its effects whichever opcode raised it, so halting a few opcodes later gives
        /// the same result. The shortfall stays far below 2^31: a code holds fewer than 2^20 opcodes, and every fixed
        /// cost charged this way is below 2^6. A frame runs on these handlers only with at least as much gas as its code
        /// has bytes (see <see cref="RunDispatchLoop{TTracingInst, TCancelable}"/>), so the opcodes a shortfall runs past
        /// never outnumber the gas that the frame consumes.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ChargeUntested(ref nuint gas, ulong cost)
        {
            gas -= (nuint)cost;
            return true;
        }

        /// <summary>Whether <paramref name="gas"/> covers <paramref name="cost"/>; negative gas, a shortfall <see cref="ChargeUntested"/> left, covers nothing.</summary>
        /// <remarks>The comparison is signed, so <paramref name="cost"/> must be below 2^31.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool Covers(nuint gas, ulong cost)
        {
            Debug.Assert(cost <= int.MaxValue);
            return (nint)gas >= (nint)cost;
        }

        /// <summary>Whether the word at <paramref name="word"/>, in limb layout, is zero.</summary>
        /// <remarks>
        /// A 32-bit guest ORs its eight words in turn, two registers live, where the limb expression keeps four: a branch
        /// handler holding all its arguments has no more temporaries than that.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsZeroWord(ref ulong word)
        {
            if (IntPtr.Size == sizeof(uint))
            {
                ref uint w = ref Unsafe.As<ulong, uint>(ref word);
                uint any = w;
                any |= Unsafe.Add(ref w, 1);
                any |= Unsafe.Add(ref w, 2);
                any |= Unsafe.Add(ref w, 3);
                any |= Unsafe.Add(ref w, 4);
                any |= Unsafe.Add(ref w, 5);
                any |= Unsafe.Add(ref w, 6);
                any |= Unsafe.Add(ref w, 7);
                return any == 0;
            }

            return (word | Unsafe.Add(ref word, 1) | Unsafe.Add(ref word, 2) | Unsafe.Add(ref word, 3)) == 0;
        }

        /// <summary>Whether the word at <paramref name="word"/>, in limb layout, fits a native word, so <c>(nuint)word</c> is all of it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool FitsNativeWord(ref ulong word)
        {
            ulong above = Unsafe.Add(ref word, 1) | Unsafe.Add(ref word, 2) | Unsafe.Add(ref word, 3);
            if (IntPtr.Size == sizeof(uint)) above |= word >> 32;
            return above == 0;
        }

        /// <summary>The slot at <paramref name="index"/>, counted up from <paramref name="bottom"/>, for callers that have bounded the index.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte SlotAt(ref byte bottom, nint index) => ref Unsafe.Add(ref AlignedSlot(ref bottom), index * EvmStack.WordSize);

        /// <summary>The slot <paramref name="depth"/> words below <paramref name="sp"/>, the slot above the top word, for callers that have bounded the depth.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte SlotBelow(ref byte sp, nint depth) => ref Unsafe.Subtract(ref AlignedSlot(ref sp), depth * EvmStack.WordSize);

        /// <summary><paramref name="sp"/> moved by <paramref name="words"/> words, as the head moves by them.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ref byte Moved(ref byte sp, nint words) => ref Unsafe.Add(ref sp, words * EvmStack.WordSize);

        /// <summary><paramref name="slot"/>, rounded down to the word boundary it is already on where <see cref="StrictAlignmentFlag"/> is on.</summary>
        /// <remarks>
        /// The rounding is a no-op the JIT sees through (dotnet-riscv perf-67), so it proves every slot access word aligned and drops its alignment test.
        /// It masks the byte offset from null rather than a pointer: casting the byref to one would copy the head, which stays live, to another register first.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ref byte AlignedSlot(ref byte slot)
        {
            Debug.Assert(((nuint)Unsafe.AsPointer(ref slot) & (EvmStack.WordSize - 1)) == 0);
            return ref StrictAlignmentFlag.IsActive
                ? ref Unsafe.AddByteOffset(ref Unsafe.NullRef<byte>(), Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref slot) & ~(nint)(EvmStack.WordSize - 1))
                : ref slot;
        }

        /// <summary><paramref name="table"/> in the form the dispatch chain carries it.</summary>
        /// <remarks>
        /// Where <see cref="StrictAlignmentFlag"/> is on, the chain carries the table's address in entries. The address formed back from it
        /// is a shift by <see cref="TableWordShift"/>, which the JIT proves aligned, so each handler load needs neither an alignment test nor an <c>andi</c> to
        /// prove it, as a table pointer would. Read the table only through <see cref="HandlerAt"/> and <see cref="FollowerHandlerAt"/>,
        /// or as SP1's <c>mul.S</c> does.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static nint* DispatchTable(nint* table)
        {
            Debug.Assert(((nuint)table & (nuint)((1 << TableWordShift) - 1)) == 0);
            return StrictAlignmentFlag.IsActive ? (nint*)((nuint)table >> TableWordShift) : table;
        }

        /// <summary>The log2 of the size of a table entry, which converts between its address in bytes and in entries.</summary>
        private static int TableWordShift
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => sizeof(nint) == sizeof(ulong) && !CompactsHandlers ? 3 : 2;
        }

        /// <summary>The handler at <paramref name="index"/> in <paramref name="handlers"/>, a table in the form <see cref="DispatchTable"/> gives.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint HandlerAt(nint* handlers, nint index) =>
            CompactsHandlers ? (nint)(*(uint*)(((nuint)handlers + (nuint)index) << TableWordShift))
            : StrictAlignmentFlag.IsActive ? *(nint*)(((nuint)handlers + (nuint)index) << TableWordShift) : handlers[index];

        /// <summary>The follower handler for the opcode <paramref name="opcode"/>, which the paired table holds before <paramref name="handlers"/>.</summary>
        /// <remarks>Indexed first and offset after, so the offset folds into the load.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint FollowerHandlerAt(nint* handlers, nint opcode) =>
            CompactsHandlers ? (nint)(*((uint*)(((nuint)handlers + (nuint)opcode) << TableWordShift) - FollowerHandlersLength))
            : StrictAlignmentFlag.IsActive
            ? *((nint*)(((nuint)handlers + (nuint)opcode) << TableWordShift) - FollowerHandlersLength)
            : Unsafe.Add(ref handlers[opcode], -FollowerHandlersLength);

        /// <summary>Whether the chain carries the handler cache of the running code in place of the table.</summary>
        /// <remarks>
        /// The cache holds, for each position of the code, the handler the table gives for the bytes there, so a
        /// dispatch is one load where the table takes two byte reads to form its index. The chain carries the cache's
        /// address less four times the code's (see <see cref="HandlerCacheBias"/>), so a slot is the instruction's
        /// address scaled and added to it. The cache also goes past the handlers that only pick the next one from the
        /// bytes after a PUSH1 (see <see cref="ResolveHandler"/>). Only where references never move: neither Airbender's
        /// collector nor ZisK's runs. On ZisK a narrow load costs its proof several times an aligned word, so the cached
        /// word also spares each dispatch its unaligned two-byte read.
        /// </remarks>
        internal static bool CachesHandlers => AirbenderFlag.IsActive || ZiskFlag.IsActive;

        /// <summary>Whether a jump to address 0 reaches <see cref="AirbenderZeroJump"/>'s target, so that a dispatch through an empty slot of the cache needs no test.</summary>
        private static bool JumpsThroughZero => AirbenderFlag.IsActive;

        /// <summary>The handler for the opcode at <paramref name="ip"/>, out of <paramref name="handlers"/> as the chain carries it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint NextHandler(nint* handlers, ref byte ip) =>
            CachesHandlers ? CachedHandlerAt(handlers, ref ip) : HandlerAt(handlers, PairAt(ref ip));

        /// <summary>
        /// <see cref="NextHandler(nint*, ref byte)"/> for a handler that has read the bytes at <paramref name="ip"/>
        /// already: without the cache, <paramref name="index"/> indexes the table.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint NextHandler(nint* handlers, ref byte ip, nint index) =>
            CachesHandlers ? CachedHandlerAt(handlers, ref ip) : HandlerAt(handlers, index);

        /// <summary>The handler cached for <paramref name="ip"/>, or where none is yet, the handler that resolves it.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint CachedHandlerAt(nint* bias, ref byte ip) => *HandlerSlot(bias, ref ip);

        /// <summary>Where an unresolved slot dispatches. Airbender installs its resolver at address zero.</summary>
        internal static nint InitialSlot(bool readOnly)
        {
            if (!ZiskFlag.IsActive) return 0;
            return readOnly ? Entry(&ExecuteUncachedReadOnly) : Entry(&ExecuteUncached);
        }

        /// <summary>The handler the chain starts with at <paramref name="ip"/>, where it carries the handler cache.</summary>
        /// <param name="bias">The cache as the chain carries it.</param>
        /// <param name="ip">The first instruction.</param>
        /// <param name="uncached">What an empty slot resolves through, as <see cref="ResolveEmptySlots"/> returns it.</param>
        internal static nint FirstHandler(nint* bias, ref byte ip, nint uncached)
        {
            nint handler = CachedHandlerAt(bias, ref ip);
            return JumpsThroughZero && handler == 0 ? uncached : handler;
        }

        /// <summary>
        /// Points Airbender's jump to address 0 at the handler that resolves an empty slot of the cache the chain is about
        /// to carry: <see cref="ExecuteUncached"/>, or <see cref="ExecuteUncachedReadOnly"/> for the shared cache that
        /// dispatch must not write.
        /// </summary>
        /// <returns>The target it replaces, which <see cref="RestoreEmptySlots"/> puts back once the chain ends.</returns>
        /// <remarks>A chain that runs nested in another's ends before the outer one dispatches again, so restoring keeps each chain's target.</remarks>
        internal static nint ResolveEmptySlots(bool readOnly, out nint uncached)
        {
            uncached = readOnly ? Entry(&ExecuteUncachedReadOnly) : Entry(&ExecuteUncached);
            return JumpsThroughZero ? AirbenderZeroJump.Set(uncached) : 0;
        }

        /// <summary>Puts back the target <see cref="ResolveEmptySlots"/> replaced, unless no chain had set one.</summary>
        internal static void RestoreEmptySlots(nint previous)
        {
            if (previous != 0)
                AirbenderZeroJump.Set(previous);
        }

        /// <summary>The cache slot for the instruction at <paramref name="ip"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint* HandlerSlot(nint* bias, ref byte ip) =>
            (nint*)((nint)bias + Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref ip) * sizeof(nint));

        /// <summary>What the chain carries for <paramref name="cache"/>, the handler cache of the code at <paramref name="code"/>.</summary>
        /// <remarks>The cache is pinned and the code never moves, so the bias holds as long as the chain runs.</remarks>
        internal static nint* HandlerCacheBias(nint[] cache, ref byte code) =>
            (nint*)((nint)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(cache)) -
                Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref code) * sizeof(nint));

        /// <summary>The table to read follower handlers from: <paramref name="handlers"/>, unless the chain carries the cache.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint* FollowerTable(nint* handlers, ref DispatchState state) =>
            CachesHandlers ? state.PairedHandlers : handlers;

        /// <summary><paramref name="stack"/>, rounded down to the word boundary it is already on where <see cref="StrictAlignmentFlag"/> is on.</summary>
        /// <remarks>
        /// As in <see cref="AlignedSlot"/>, one <c>andi</c> lets the JIT prove the loads of the stack's fields aligned and drop their tests.
        /// It masks the byte offset from null, as <see cref="AlignedSlot"/> does: the stack stays live for the tail dispatch, so masking
        /// <c>Unsafe.AsPointer</c> made the JIT copy it to another register first.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ref EvmStack AlignedStack(ref EvmStack stack)
        {
            Debug.Assert(((nuint)Unsafe.AsPointer(ref stack) & (nuint)(sizeof(nint) - 1)) == 0);
            return ref StrictAlignmentFlag.IsActive
                ? ref Unsafe.As<byte, EvmStack>(ref Unsafe.AddByteOffset(ref Unsafe.NullRef<byte>(),
                    Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref Unsafe.As<EvmStack, byte>(ref stack)) & ~(nint)(sizeof(nint) - 1)))
                : ref stack;
        }

        /// <summary>The running frame's memory, reached through references rounded down to the word boundaries they are already on where <see cref="StrictAlignmentFlag"/> is on.</summary>
        /// <remarks>
        /// As <see cref="AlignedSlot"/>: the state is a byref parameter and its memory a byref loaded from it, so the JIT tests each one's
        /// alignment again in every block that reads a field through it. One <c>andi</c> each proves them; both are naturally word-aligned.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe ref EvmPooledMemory AlignedMemory(ref DispatchState state)
        {
            Debug.Assert(((nuint)Unsafe.AsPointer(ref state) & (nuint)(sizeof(nint) - 1)) == 0);
            Debug.Assert(((nuint)Unsafe.AsPointer(ref state.Memory) & (nuint)(sizeof(nint) - 1)) == 0);
            if (!StrictAlignmentFlag.IsActive) return ref state.Memory;
            ref DispatchState aligned = ref Unsafe.As<byte, DispatchState>(ref Unsafe.AddByteOffset(ref Unsafe.NullRef<byte>(),
                Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref Unsafe.As<DispatchState, byte>(ref state)) & ~(nint)(sizeof(nint) - 1)));
            return ref Unsafe.As<byte, EvmPooledMemory>(ref Unsafe.AddByteOffset(ref Unsafe.NullRef<byte>(),
                Unsafe.ByteOffset(ref Unsafe.NullRef<byte>(), ref Unsafe.As<EvmPooledMemory, byte>(ref aligned.Memory)) & ~(nint)(sizeof(nint) - 1)));
        }

        /// <summary>The big-endian 16-bit value in the two lowest bytes of <paramref name="bytes"/>; the bytes above them are ignored.</summary>
        /// <remarks>
        /// The full-width byte reversal leaves it zero-extended by its shift, where a 16-bit one needs one more instruction
        /// to clear the bits above it. Without Zbb a reversal is a long software sequence, so the two bytes swap directly.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint ReadBigEndianUInt16(ulong bytes) => ZkEvmBitOperations.HasByteReverse
            ? (nuint)(BinaryPrimitives.ReverseEndianness(bytes) >> 48)
            : (nuint)(((bytes & 0xFF) << 8) | ((bytes >> 8) & 0xFF));

        /// <summary>The big-endian 16-bit value in the two bytes at <paramref name="bytes"/>, which need not be aligned.</summary>
        /// <remarks>Where <see cref="StrictAlignmentFlag"/> is on, or on Airbender, which also rejects misaligned accesses, the bytes are read one at a time, already in big-endian order: half the time they are misaligned, and there the alignment-tested load would assemble them from bytes anyway.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint ReadBigEndianUInt16(ref byte bytes) => StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive
            ? ((nuint)bytes << 8) | Unsafe.Add(ref bytes, 1)
            : ReadBigEndianUInt16(Unsafe.ReadUnaligned<ushort>(ref bytes));

        /// <summary>The four code bytes from <paramref name="start"/> past <paramref name="opcode"/>, read as one word, or <c>0</c> where <see cref="StrictAlignmentFlag"/> or <see cref="AirbenderFlag"/> is on, which <see cref="CodeByte"/> and <see cref="CodeUInt16"/> then ignore.</summary>
        /// <remarks>
        /// A fused handler tests a few bytes past its opcode. Where the JIT tests alignment, a misaligned word read assembles all
        /// four bytes behind a guard, so <see cref="CodeByte"/> reads only the bytes a test needs.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint CodeWord(ref byte opcode, int start) =>
            StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive ? 0 : Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref opcode, start));

        /// <summary>The code byte <paramref name="offset"/> past <paramref name="opcode"/>, out of <paramref name="word"/>, its <see cref="CodeWord"/> from <paramref name="start"/>.</summary>
        /// <remarks>The word's top byte is its shift alone: narrowing it too costs a mask the comparison does not need.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint CodeByte(ref byte opcode, uint word, int start, int offset) =>
            StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive ? Unsafe.Add(ref opcode, offset)
            : offset == start + 3 ? word >> 24
            : (byte)(word >> (8 * (offset - start)));

        /// <summary>The big-endian 16-bit value at <paramref name="offset"/> past <paramref name="opcode"/>, out of <paramref name="word"/>, its <see cref="CodeWord"/> from <paramref name="start"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nuint CodeUInt16(ref byte opcode, uint word, int start, int offset) => StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive
            ? ReadBigEndianUInt16(ref Unsafe.Add(ref opcode, offset))
            : ReadBigEndianUInt16(word >> (8 * (offset - start)));

        /// <summary>Marks a direct tail transfer that the opcode weaver emits into the calling handler.</summary>
        /// <remarks>The target is last to match the calli evaluation stack; this method must never survive weaving.</remarks>
        private static EvmExceptionType TailDispatch(
            ref EvmStack stack, nuint gas, ref DispatchState state, ref byte ip, nint head,
            nint* handlers, ref byte code, ref byte sp, nint target) =>
            throw new InvalidOperationException("Guest tail dispatch was not woven.");

        /// <summary>
        /// A comparison, fused with the branch after it - <c>PUSH2</c> <c>JUMPI</c>, <c>ISZERO</c> <c>PUSH2</c> <c>JUMPI</c>, or <c>PUSH1</c> <c>JUMPI</c> -
        /// whenever that branch falls through or lands on a destination the incremental bitmap already holds, or with a
        /// lone <c>ISZERO</c> after it that only inverts the result.
        /// </summary>
        /// <remarks>
        /// Compilers branch on nearly every comparison they emit, so fusing saves the comparison its result slot and
        /// the push its dispatch. The fused step charges every opcode it covers; with too little gas for all of them,
        /// or a branch it cannot take in line, the comparison runs alone and the opcodes after it run as they would. A
        /// taken branch into the code that the bitmap does not hold yet runs the opcodes before the JUMPI and goes to
        /// <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>.
        /// A short stack runs the shared handler of the comparison instead, which faults on it. A short gas takes the
        /// unfused path and leaves the gas negative, and the next test halts the frame (see <see cref="ChargeUntested"/>).
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteCondition<TCondition, TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TCondition : struct, IStackCondition
            where TShape : struct, ICodeShape
        {
            nuint analyzed;
            nint skipped;
            if (head >= TCondition.Inputs)
            {
                // Addressed off the head: keeps the handler frameless.
                ref ulong end = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                ulong condition = TCondition.Evaluate(ref end) ? 1UL : 0UL;
                // PUSH2, its two immediates and JUMPI; the first is the opcode an unfused comparison dispatches on.
                ref byte opcode = ref ip;
                uint branch = CodeWord(ref opcode, 1);
                // The branch's PUSH2 overflows a stack the comparison leaves full, which only ISZERO can.
                if (TCondition.Inputs > 1 || head < EvmStack.MaxStackSize - 1)
                {
                    if (TShape.Kind == TestedShape.Kind
                        ? CodeByte(ref opcode, branch, 1, 1) == (byte)Instruction.PUSH2 && CodeByte(ref opcode, branch, 1, 4) == (byte)Instruction.JUMPI
                        : TShape.Kind == Push2JumpIShape.Kind || TShape.Kind == VerifiedPush2JumpIShape.Kind)
                    {
                        // The fused step charges the comparison with every opcode after it in one test.
                        if (condition == 0)
                        {
                            if (TryCharge(ref gas, 2 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost))
                            {
                                head -= TCondition.Inputs;
                                sp = ref Moved(ref sp, -TCondition.Inputs);
                                ip = ref Unsafe.Add(ref ip, 5);
                                goto Dispatch;
                            }
                        }
                        else
                        {
                            ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                            nuint destination = CodeUInt16(ref opcode, branch, 1, 2);
                            bool verified = TShape.Kind == VerifiedPush2JumpIShape.Kind;
                            if ((verified || destination < (nuint)AlignedStack(ref stack).CodeLength) &&
                                TryCharge(ref gas, 2 * VeryLowGasCost.GasCost + jumpGas))
                            {
                                if (!verified && !AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                                {
                                    analyzed = destination;
                                    skipped = 1 + 3;
                                    // The analysis charges the jump itself.
                                    gas += (nuint)jumpGas;
                                    goto AnalyzeBranch;
                                }

                                if (TShape.Kind == Push2JumpIShape.Kind)
                                    CacheVerified(handlers, ref opcode, ref state, Entry(&ExecuteCondition<TCondition, Push2JumpIShape>),
                                        Entry(&ExecuteCondition<TCondition, VerifiedPush2JumpIShape>));
                                head -= TCondition.Inputs;
                                sp = ref Moved(ref sp, -TCondition.Inputs);
                                ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                                goto Dispatch;
                            }
                        }
                    }
                    // An ISZERO between the comparison and the branch only inverts what the branch tests.
                    else if (TShape.Kind == TestedShape.Kind
                        ? CodeByte(ref opcode, branch, 1, 1) == (byte)Instruction.ISZERO
                        : TShape.Kind == IsZeroPush2JumpIShape.Kind || TShape.Kind == VerifiedIsZeroPush2JumpIShape.Kind)
                    {
                        uint inverted = CodeWord(ref opcode, 2);
                        if (TShape.Kind != TestedShape.Kind ||
                            (CodeByte(ref opcode, inverted, 2, 2) == (byte)Instruction.PUSH2 && CodeByte(ref opcode, inverted, 2, 5) == (byte)Instruction.JUMPI))
                        {
                            if (condition != 0)
                            {
                                if (TryCharge(ref gas, 3 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost))
                                {
                                    head -= TCondition.Inputs;
                                    sp = ref Moved(ref sp, -TCondition.Inputs);
                                    ip = ref Unsafe.Add(ref ip, 6);
                                    goto Dispatch;
                                }
                            }
                            else
                            {
                                ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                                nuint destination = CodeUInt16(ref opcode, inverted, 2, 3);
                                bool verified = TShape.Kind == VerifiedIsZeroPush2JumpIShape.Kind;
                                if ((verified || destination < (nuint)AlignedStack(ref stack).CodeLength) &&
                                    TryCharge(ref gas, 3 * VeryLowGasCost.GasCost + jumpGas))
                                {
                                    if (!verified && !AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                                    {
                                        analyzed = destination;
                                        skipped = 1 + 1 + 3;
                                        // The analysis charges the jump itself.
                                        gas += (nuint)jumpGas;
                                        goto AnalyzeBranch;
                                    }

                                    if (TShape.Kind == IsZeroPush2JumpIShape.Kind)
                                        CacheVerified(handlers, ref opcode, ref state, Entry(&ExecuteCondition<TCondition, IsZeroPush2JumpIShape>),
                                            Entry(&ExecuteCondition<TCondition, VerifiedIsZeroPush2JumpIShape>));
                                    head -= TCondition.Inputs;
                                    sp = ref Moved(ref sp, -TCondition.Inputs);
                                    ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                                    goto Dispatch;
                                }
                            }
                        }
                        // No branch follows: the ISZERO only inverts the result, so both run in one step. A PUSH1 JUMPI
                        // after the ISZERO is left to the ISZERO's own branch fusion.
                        else if (!(CodeByte(ref opcode, inverted, 2, 2) == (byte)Instruction.PUSH1 && CodeByte(ref opcode, inverted, 2, 4) == (byte)Instruction.JUMPI) &&
                            TryCharge(ref gas, 2 * VeryLowGasCost.GasCost))
                        {
                            nint inverse = -TCondition.Inputs * LimbsPerWord;
                            Unsafe.Add(ref end, inverse) = condition ^ 1;
                            Unsafe.Add(ref end, inverse + 1) = 0;
                            Unsafe.Add(ref end, inverse + 2) = 0;
                            Unsafe.Add(ref end, inverse + 3) = 0;
                            head -= TCondition.Inputs - 1;
                            sp = ref Moved(ref sp, -(TCondition.Inputs - 1));
                            ip = ref Unsafe.Add(ref ip, 2);
                            goto Dispatch;
                        }
                    }
                    // Code shorter than 256 bytes pushes its destinations with PUSH1.
                    else if (TShape.Kind == TestedShape.Kind
                        ? CodeByte(ref opcode, branch, 1, 1) == (byte)Instruction.PUSH1 && CodeByte(ref opcode, branch, 1, 3) == (byte)Instruction.JUMPI
                        : TShape.Kind == Push1JumpIShape.Kind)
                    {
                        if (condition == 0)
                        {
                            if (TryCharge(ref gas, 2 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost))
                            {
                                head -= TCondition.Inputs;
                                sp = ref Moved(ref sp, -TCondition.Inputs);
                                ip = ref Unsafe.Add(ref ip, 4);
                                goto Dispatch;
                            }
                        }
                        else
                        {
                            ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                            nuint destination = CodeByte(ref opcode, branch, 1, 2);
                            if (destination < (nuint)AlignedStack(ref stack).CodeLength && TryCharge(ref gas, 2 * VeryLowGasCost.GasCost + jumpGas))
                            {
                                if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                                {
                                    analyzed = destination;
                                    skipped = 1 + 2;
                                    // The analysis charges the jump itself.
                                    gas += (nuint)jumpGas;
                                    goto AnalyzeBranch;
                                }

                                head -= TCondition.Inputs;
                                sp = ref Moved(ref sp, -TCondition.Inputs);
                                ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                                goto Dispatch;
                            }
                        }
                    }
                }

                // Unfused: the result replaces the deepest input, in limb layout.
                if (ChargeUntested(ref gas, VeryLowGasCost.GasCost))
                {
                    nint result = -TCondition.Inputs * LimbsPerWord;
                    Unsafe.Add(ref end, result) = condition;
                    Unsafe.Add(ref end, result + 1) = 0;
                    Unsafe.Add(ref end, result + 2) = 0;
                    Unsafe.Add(ref end, result + 3) = 0;
                    head -= TCondition.Inputs - 1;
                    sp = ref Moved(ref sp, -(TCondition.Inputs - 1));
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint unfused = NextHandler(handlers, ref ip, StrictAlignmentFlag.IsActive || AirbenderFlag.IsActive ? PairAt(ref ip) : (ushort)branch);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, unfused);
                }
            }

            nint shared = TCondition.SharedHandler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);

        Dispatch:
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);

        AnalyzeBranch:
            // A taken branch to a destination not analyzed yet: the opcodes before the JUMPI run here, leaving it a condition
            // of 1 and its destination, and the JUMPI goes straight to the analysis.
            ref ulong taken = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, TCondition.Inputs));
            SetWord(ref taken, 1);
            SetWord(ref Unsafe.Add(ref taken, LimbsPerWord), analyzed);
            head += 2 - TCondition.Inputs;
            sp = ref Moved(ref sp, 2 - TCondition.Inputs);
            ip = ref Unsafe.Add(ref ip, skipped);
            nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
        }

        /// <summary>The variant of <see cref="ExecuteCondition{TCondition, TShape}"/> for the branch that follows the comparison at <paramref name="opcode"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static nint ConditionHandler<TCondition>(ref byte opcode) where TCondition : struct, IStackCondition
        {
            byte following = Unsafe.Add(ref opcode, 1);
            if (following == (byte)Instruction.PUSH2 && Unsafe.Add(ref opcode, 4) == (byte)Instruction.JUMPI)
                return Entry(&ExecuteCondition<TCondition, Push2JumpIShape>);
            if (following == (byte)Instruction.ISZERO && Unsafe.Add(ref opcode, 2) == (byte)Instruction.PUSH2 && Unsafe.Add(ref opcode, 5) == (byte)Instruction.JUMPI)
                return Entry(&ExecuteCondition<TCondition, IsZeroPush2JumpIShape>);
            if (following == (byte)Instruction.PUSH1 && Unsafe.Add(ref opcode, 3) == (byte)Instruction.JUMPI)
                return Entry(&ExecuteCondition<TCondition, Push1JumpIShape>);
            return Entry(&ExecuteCondition<TCondition, NoFusionShape>);
        }

        /// <summary>What a handler knows of the code bytes after its opcode, which decide what it fuses.</summary>
        /// <remarks>
        /// <see cref="TestedShape"/> tests the bytes each time it runs; any other shape is the outcome of those tests.
        /// Where the chain carries the handler cache, <see cref="ResolveHandler"/> tests them once for each position of
        /// the code and caches the variant for the shape it finds. A variant for another shape is entered only from the cache.
        /// </remarks>
        internal interface ICodeShape
        {
            static abstract int Kind { get; }
        }

        internal readonly struct TestedShape : ICodeShape { public static int Kind => 0; }

        /// <summary>None of the sequences the handler fuses follows.</summary>
        internal readonly struct NoFusionShape : ICodeShape { public static int Kind => 1; }

        /// <summary>PUSH2 and JUMPI follow.</summary>
        internal readonly struct Push2JumpIShape : ICodeShape { public static int Kind => 2; }

        /// <summary>ISZERO, PUSH2 and JUMPI follow.</summary>
        internal readonly struct IsZeroPush2JumpIShape : ICodeShape { public static int Kind => 3; }

        /// <summary>PUSH1 and JUMPI follow.</summary>
        internal readonly struct Push1JumpIShape : ICodeShape { public static int Kind => 4; }

        /// <summary>JUMP follows the opcode and its immediates.</summary>
        internal readonly struct JumpShape : ICodeShape { public static int Kind => 5; }

        /// <summary>JUMPI follows the opcode and its immediates.</summary>
        internal readonly struct JumpIShape : ICodeShape { public static int Kind => 6; }

        /// <summary>POP follows.</summary>
        internal readonly struct PopShape : ICodeShape { public static int Kind => 7; }

        /// <summary>JUMP follows, onto a destination the handler already proved valid.</summary>
        internal readonly struct VerifiedJumpShape : ICodeShape { public static int Kind => 9; }

        /// <summary>JUMPI follows, onto a destination the handler already proved valid.</summary>
        internal readonly struct VerifiedJumpIShape : ICodeShape { public static int Kind => 10; }

        /// <summary><see cref="Push2JumpIShape"/>, onto a destination the handler already proved valid.</summary>
        internal readonly struct VerifiedPush2JumpIShape : ICodeShape { public static int Kind => 11; }

        /// <summary><see cref="IsZeroPush2JumpIShape"/>, onto a destination the handler already proved valid.</summary>
        internal readonly struct VerifiedIsZeroPush2JumpIShape : ICodeShape { public static int Kind => 12; }

        /// <summary>
        /// Puts <paramref name="verified"/> in the cache slot of <paramref name="ip"/>, a variant of <paramref name="running"/>
        /// that skips the tests a constant jump destination has just passed, where the chain may write its cache and the
        /// slot still holds <paramref name="running"/>.
        /// </summary>
        /// <remarks>The slot can hold another handler while <paramref name="running"/> runs: a compiled segment that leaves
        /// at its first instruction runs it through <see cref="AotFallback"/>, and the segment must stay in the slot. Once
        /// the slot holds <paramref name="verified"/>, which never calls this, the test is not run again.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CacheVerified(nint* handlers, ref byte ip, ref DispatchState state, nint running, nint verified)
        {
            if (!state.HandlerCacheWritable) return;
            nint* slot = HandlerSlot(handlers, ref ip);
            if (*slot == running) *slot = verified;
        }

        /// <summary>AND follows the sequence.</summary>
        internal readonly struct AndShape : ICodeShape { public static int Kind => 8; }

        /// <summary>GAS, LT, PUSH1 and JUMPI follow.</summary>
        internal readonly struct GasTestShape : ICodeShape { public static int Kind => 13; }

        /// <summary>A comparison of the words on top of the stack, as <see cref="ExecuteCondition{TCondition, TShape}"/> runs it.</summary>
        internal interface IStackCondition
        {
            /// <summary>How many words the comparison consumes.</summary>
            static abstract int Inputs { get; }

            /// <summary>The shared handler of the comparison, which handles every case that faults.</summary>
            static abstract nint SharedHandler { get; }

            /// <summary>Evaluates the comparison on the words below <paramref name="end"/>, the limb above the top word.</summary>
            /// <remarks>Every limb is addressed off <paramref name="end"/> itself, so each access folds its constant into its own offset.
            /// The inputs may be left changed: every caller pops them or overwrites them with the result, and the shared handler
            /// it falls back to on too little gas faults before it reads them.</remarks>
            static abstract bool Evaluate(ref ulong end);
        }

        /// <summary>ISZERO: whether the top word is zero.</summary>
        internal readonly struct IsZeroCondition : IStackCondition
        {
            public static int Inputs => 1;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math1Opcode<EvmInstructions.OpIsZero, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.IsZero(Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)))
                : (Unsafe.Add(ref end, -4) | Unsafe.Add(ref end, -3) | Unsafe.Add(ref end, -2) | Unsafe.Add(ref end, -1)) == 0;
        }

        /// <summary>EQ: whether the top two words are equal.</summary>
        internal readonly struct EqualCondition : IStackCondition
        {
            public static int Inputs => 2;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BitwiseOpcode<EvmInstructions.OpBitwiseEq, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.Equal(Unsafe.AsPointer(ref Unsafe.Add(ref end, -8)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)))
                : ((Unsafe.Add(ref end, -4) ^ Unsafe.Add(ref end, -8)) | (Unsafe.Add(ref end, -3) ^ Unsafe.Add(ref end, -7)) |
                    (Unsafe.Add(ref end, -2) ^ Unsafe.Add(ref end, -6)) | (Unsafe.Add(ref end, -1) ^ Unsafe.Add(ref end, -5))) == 0;
        }

        /// <summary>LT: whether the top word is below the one under it, unsigned.</summary>
        internal readonly struct LessThanCondition : IStackCondition
        {
            public static int Inputs => 2;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpLt, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.IsBelowConsuming(Unsafe.AsPointer(ref Unsafe.Add(ref end, -LimbsPerWord)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -2 * LimbsPerWord)), signed: false)
                : IsBelow(ref end, -LimbsPerWord, -2 * LimbsPerWord);
        }

        /// <summary>GT: whether the top word is above the one under it, unsigned.</summary>
        internal readonly struct GreaterThanCondition : IStackCondition
        {
            public static int Inputs => 2;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpGt, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.IsBelowConsuming(Unsafe.AsPointer(ref Unsafe.Add(ref end, -2 * LimbsPerWord)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -LimbsPerWord)), signed: false)
                : IsBelow(ref end, -2 * LimbsPerWord, -LimbsPerWord);
        }

        /// <summary>SLT: whether the top word is below the one under it, both as two's complement.</summary>
        internal readonly struct SignedLessThanCondition : IStackCondition
        {
            public static int Inputs => 2;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpSLt, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.IsBelowConsuming(Unsafe.AsPointer(ref Unsafe.Add(ref end, -LimbsPerWord)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -2 * LimbsPerWord)), signed: true)
                : IsSignedBelow(ref end, -LimbsPerWord, -2 * LimbsPerWord);
        }

        /// <summary>SGT: whether the top word is above the one under it, both as two's complement.</summary>
        internal readonly struct SignedGreaterThanCondition : IStackCondition
        {
            public static int Inputs => 2;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpSGt, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool Evaluate(ref ulong end) => AirbenderFlag.IsActive
                ? AirbenderArithmetic.IsBelowConsuming(Unsafe.AsPointer(ref Unsafe.Add(ref end, -2 * LimbsPerWord)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -LimbsPerWord)), signed: true)
                : IsSignedBelow(ref end, -2 * LimbsPerWord, -LimbsPerWord);
        }

        /// <summary>A fixed-cost operation on the top two words, with both addressed off the head.</summary>
        /// <remarks>A short stack or gas runs the shared handler of the operation instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteBinary<TOperation>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOperation : struct, IStackBinaryOperation
        {
            if (head > 1 && ChargeUntested(ref gas, TOperation.GasCost))
            {
                TOperation.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)));
                head--;
                sp = ref Moved(ref sp, -1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = TOperation.SharedHandler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>An operation on the top two words, as <see cref="ExecuteBinary{TOperation}"/> runs it.</summary>
        internal interface IStackBinaryOperation
        {
            /// <summary>The operation's fixed gas cost.</summary>
            static virtual ulong GasCost => VeryLowGasCost.GasCost;

            /// <summary>The shared handler of the operation, which handles every case that faults.</summary>
            static abstract nint SharedHandler { get; }

            /// <summary>Replaces the second word with the result.</summary>
            /// <param name="end">The limb above the top word: the top word's limbs are at -4 to -1 from it, the second's at -8 to -5.</param>
            /// <remarks>
            /// Every limb is addressed off <paramref name="end"/> itself, so each access folds its constant into its own
            /// offset; a compound assignment would take the address into a register first.
            /// </remarks>
            static abstract void Apply(ref ulong end);
        }

        /// <summary>ADD: the top word plus the second, modulo 2^256.</summary>
        internal readonly struct AddOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpAdd, OffFlag>, OffFlag, OffFlag, OnFlag>);

            /// <remarks>
            /// Nearly every addition adds a word below 2^64 - an offset, a length, a count - whose upper limbs add nothing,
            /// so only a carry out of the low limb, which is rare, reaches the limbs above it.
            /// </remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.Add(Unsafe.AsPointer(ref Unsafe.Add(ref end, -8)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)));
                    return;
                }

                if (ZiskFlag.IsActive)
                {
                    // The inline add256 costs less than the test for a narrow operand and the limb addition it saves.
                    ulong* second = (ulong*)Unsafe.AsPointer(ref Unsafe.Add(ref end, -8));
                    ZiskArithmetic.Add(second, (ulong*)Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)), second);
                    return;
                }

                ulong left = Unsafe.Add(ref end, -8);
                ulong sum = left + Unsafe.Add(ref end, -4);
                if ((Unsafe.Add(ref end, -3) | Unsafe.Add(ref end, -2) | Unsafe.Add(ref end, -1)) == 0)
                {
                    Unsafe.Add(ref end, -8) = sum;
                    if (sum < left) IncrementUpperLimbs(ref end);
                    return;
                }

                Unsafe.Add(ref end, -8) = sum;
                ulong carry = sum < left ? 1UL : 0UL;
                carry = AddLimb(ref end, -7, carry);
                carry = AddLimb(ref end, -6, carry);
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -5) + Unsafe.Add(ref end, -1) + carry;
            }

            /// <summary>Adds a carry into the second word's limbs above its low one.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static void IncrementUpperLimbs(ref ulong end)
            {
                ulong limb = Unsafe.Add(ref end, -7) + 1;
                Unsafe.Add(ref end, -7) = limb;
                if (limb != 0) return;
                limb = Unsafe.Add(ref end, -6) + 1;
                Unsafe.Add(ref end, -6) = limb;
                if (limb != 0) return;
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -5) + 1;
            }

            /// <summary>Adds the top word's limb and <paramref name="carry"/> into the second word's limb at <paramref name="limb"/>, and returns the carry out.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong AddLimb(ref ulong end, nint limb, ulong carry)
            {
                ulong left = Unsafe.Add(ref end, limb);
                ulong sum = left + Unsafe.Add(ref end, limb + 4);
                ulong carryOut = sum < left ? 1UL : 0UL;
                sum += carry;
                carryOut += sum < carry ? 1UL : 0UL;
                Unsafe.Add(ref end, limb) = sum;
                return carryOut;
            }
        }

        /// <summary>SUB: the top word minus the second, modulo 2^256.</summary>
        internal readonly struct SubtractOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpSub, OffFlag>, OffFlag, OffFlag, OnFlag>);

            /// <remarks>
            /// Most subtractions take a word below 2^64 away, whose upper limbs take nothing: the minuend's carry over,
            /// less a borrow out of the low limb, which only rarely reaches past the next one.
            /// </remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.SubtractFrom(Unsafe.AsPointer(ref Unsafe.Add(ref end, -8)), Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)));
                    return;
                }

                if (ZiskFlag.IsActive)
                {
                    // As for ADD: the inline sub256 costs less than the narrow test and the limb subtraction.
                    ulong* second = (ulong*)Unsafe.AsPointer(ref Unsafe.Add(ref end, -8));
                    ZiskArithmetic.Subtract((ulong*)Unsafe.AsPointer(ref Unsafe.Add(ref end, -4)), second, second);
                    return;
                }

                ulong minuend = Unsafe.Add(ref end, -4);
                ulong subtrahend = Unsafe.Add(ref end, -8);
                ulong borrow = minuend < subtrahend ? 1UL : 0UL;
                if ((Unsafe.Add(ref end, -7) | Unsafe.Add(ref end, -6) | Unsafe.Add(ref end, -5)) == 0)
                {
                    Unsafe.Add(ref end, -8) = minuend - subtrahend;
                    ulong upper = Unsafe.Add(ref end, -3);
                    Unsafe.Add(ref end, -7) = upper - borrow;
                    if (upper >= borrow)
                    {
                        Unsafe.Add(ref end, -6) = Unsafe.Add(ref end, -2);
                        Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -1);
                        return;
                    }

                    // The borrow went through a zero limb, which leaves it for the limbs above.
                    upper = Unsafe.Add(ref end, -2);
                    Unsafe.Add(ref end, -6) = upper - 1;
                    Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -1) - (upper == 0 ? 1UL : 0UL);
                    return;
                }

                Unsafe.Add(ref end, -8) = minuend - subtrahend;
                borrow = SubtractLimb(ref end, -7, borrow);
                borrow = SubtractLimb(ref end, -6, borrow);
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -1) - Unsafe.Add(ref end, -5) - borrow;
            }

            /// <summary>Writes the top word's limb less the second word's limb at <paramref name="limb"/> and <paramref name="borrow"/> over the latter, and returns the borrow out.</summary>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static ulong SubtractLimb(ref ulong end, nint limb, ulong borrow)
            {
                ulong minuend = Unsafe.Add(ref end, limb + 4);
                ulong subtrahend = Unsafe.Add(ref end, limb);
                ulong difference = minuend - subtrahend;
                ulong borrowOut = minuend < subtrahend ? 1UL : 0UL;
                borrowOut += difference < borrow ? 1UL : 0UL;
                Unsafe.Add(ref end, limb) = difference - borrow;
                return borrowOut;
            }
        }

        /// <summary>AND: the bitwise and of the top two words.</summary>
        internal readonly struct AndOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BitwiseOpcode<EvmInstructions.OpBitwiseAnd, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                Unsafe.Add(ref end, -8) = Unsafe.Add(ref end, -8) & Unsafe.Add(ref end, -4);
                Unsafe.Add(ref end, -7) = Unsafe.Add(ref end, -7) & Unsafe.Add(ref end, -3);
                Unsafe.Add(ref end, -6) = Unsafe.Add(ref end, -6) & Unsafe.Add(ref end, -2);
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -5) & Unsafe.Add(ref end, -1);
            }
        }

        /// <summary>OR: the bitwise or of the top two words.</summary>
        internal readonly struct OrOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BitwiseOpcode<EvmInstructions.OpBitwiseOr, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                Unsafe.Add(ref end, -8) = Unsafe.Add(ref end, -8) | Unsafe.Add(ref end, -4);
                Unsafe.Add(ref end, -7) = Unsafe.Add(ref end, -7) | Unsafe.Add(ref end, -3);
                Unsafe.Add(ref end, -6) = Unsafe.Add(ref end, -6) | Unsafe.Add(ref end, -2);
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -5) | Unsafe.Add(ref end, -1);
            }
        }

        /// <summary>XOR: the bitwise exclusive or of the top two words.</summary>
        internal readonly struct XorOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BitwiseOpcode<EvmInstructions.OpBitwiseXor, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                Unsafe.Add(ref end, -8) = Unsafe.Add(ref end, -8) ^ Unsafe.Add(ref end, -4);
                Unsafe.Add(ref end, -7) = Unsafe.Add(ref end, -7) ^ Unsafe.Add(ref end, -3);
                Unsafe.Add(ref end, -6) = Unsafe.Add(ref end, -6) ^ Unsafe.Add(ref end, -2);
                Unsafe.Add(ref end, -5) = Unsafe.Add(ref end, -5) ^ Unsafe.Add(ref end, -1);
            }
        }

        /// <summary>SAR: the second word shifted right by the top word, filling with its sign; a shift of 256 or more leaves only the sign.</summary>
        internal readonly struct ArithmeticShiftRightOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<SarOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                ulong bits = Unsafe.Add(ref end, -4);
                if ((Unsafe.Add(ref end, -3) | Unsafe.Add(ref end, -2) | Unsafe.Add(ref end, -1) | (bits >> 8)) == 0)
                {
                    if (AirbenderFlag.IsActive)
                        AirbenderArithmetic.ShiftRightArithmetic(Unsafe.AsPointer(ref Unsafe.Add(ref end, -8)), (int)bits);
                    else
                        ShiftRight(ref Unsafe.Add(ref end, -8), (int)bits, arithmetic: true);
                    return;
                }

                ulong fill = (ulong)((long)Unsafe.Add(ref end, -5) >> 63);
                Unsafe.Add(ref end, -8) = fill;
                Unsafe.Add(ref end, -7) = fill;
                Unsafe.Add(ref end, -6) = fill;
                Unsafe.Add(ref end, -5) = fill;
            }
        }

        /// <summary>BYTE: the byte of the second word the top word indexes, counted from its most significant; zero past the word.</summary>
        internal readonly struct ByteOperation : IStackBinaryOperation
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<ByteOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            /// <remarks>The byte is shifted out of its limb, where loading it alone would be a narrow access.</remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                ulong index = Unsafe.Add(ref end, -4);
                ulong selected = 0;
                if ((Unsafe.Add(ref end, -3) | Unsafe.Add(ref end, -2) | Unsafe.Add(ref end, -1)) == 0 && index < EvmStack.WordSize)
                {
                    // Big-endian byte `index` is byte `31 - index` of the word's limb layout.
                    int fromLow = EvmStack.WordSize - 1 - (int)index;
                    selected = (byte)(Unsafe.Add(ref end, -8 + (fromLow >> 3)) >> ((fromLow & 7) * 8));
                }

                SetWord(ref Unsafe.Add(ref end, -8), selected);
            }
        }

        /// <summary>SIGNEXTEND: the second word extended from the sign of its byte the top word indexes, counted from its least significant.</summary>
        internal readonly struct SignExtendOperation : IStackBinaryOperation
        {
            public static ulong GasCost => LowGasCost.GasCost;

            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<SignExtendOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            /// <remarks>
            /// An index of 31 or more leaves the word as it is. The limb holding the sign byte is extended in place by an
            /// arithmetic shift down and up, and the limbs above it take the fill.
            /// </remarks>
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Apply(ref ulong end)
            {
                ulong position = Unsafe.Add(ref end, -4);
                if ((Unsafe.Add(ref end, -3) | Unsafe.Add(ref end, -2) | Unsafe.Add(ref end, -1)) != 0 || position >= EvmStack.WordSize - 1)
                    return;

                nint limb = (nint)(position >> 3);
                int unused = 56 - (int)(position & 7) * 8;
                ref ulong partial = ref Unsafe.Add(ref end, -8 + limb);
                long extended = ((long)partial << unused) >> unused;
                partial = (ulong)extended;
                ulong fill = (ulong)(extended >> 63);
                if (limb < 1) Unsafe.Add(ref end, -7) = fill;
                if (limb < 2) Unsafe.Add(ref end, -6) = fill;
                if (limb < 3) Unsafe.Add(ref end, -5) = fill;
            }
        }

        /// <summary>CLZ (EIP-7939) of the top word, in place.</summary>
        /// <remarks>
        /// An empty stack runs the shared CLZ handler instead, which faults on it. A short gas takes the fast path and leaves
        /// the gas negative, and the next test halts the frame (see <see cref="ChargeUntested"/>).
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteClz(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && ChargeUntested(ref gas, LowGasCost.GasCost))
            {
                ref byte top = ref SlotBelow(ref sp, 1);
                SetWord(ref Unsafe.As<byte, ulong>(ref top), (ulong)EvmInstructions.CountLeadingZeroBitsOfLimbs(ref top));
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<CountLeadingZerosOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>NOT of the top word, in place.</summary>
        /// <remarks>A short stack or gas runs the shared NOT handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteNot(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                NotStep.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<Math1Opcode<EvmInstructions.OpNot, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>ADDMOD or MULMOD, as <typeparamref name="TOperation"/> computes it, with its operands and result in their stack slots.</summary>
        /// <remarks>
        /// The shared handler copies the three operands out and the result back. A zero modulus leaves the zero its
        /// slot holds, except for ADDMOD outside ZisK, which the shared handler then computes. A short stack or gas runs
        /// the shared handler instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteModular<TOperation>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOperation : struct, EvmInstructions.IOpMath3Param
        {
            if (head > 2 && ChargeUntested(ref gas, MidGasCost.GasCost))
            {
                // The result replaces the modulus, the deepest of the three.
                ref ulong modulus = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 3));
                if (!ZiskFlag.IsActive && typeof(TOperation) == typeof(EvmInstructions.OpAddMod))
                {
                    if (TryAddModInSlots(ref modulus))
                    {
                        // No call is made, so the carried state is still in its registers.
                        head -= 2;
                        sp = ref Moved(ref sp, -2);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint following = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, following);
                    }

                    // The full compare takes the other operands, so this handler makes no call.
                    gas += (nuint)MidGasCost.GasCost;
                    nint general = Entry(&ExecuteAddModOfAddendsBelowModulus);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, general);
                }

                if ((modulus | Unsafe.Add(ref modulus, 1) | Unsafe.Add(ref modulus, 2) | Unsafe.Add(ref modulus, 3)) != 0)
                {
                    if (ZiskFlag.IsActive)
                    {
                        // The stack is pinned. The result must not alias an operand.
                        ulong* m = (ulong*)Unsafe.AsPointer(ref modulus);
                        UInt256 result;
                        if (typeof(TOperation) == typeof(EvmInstructions.OpAddMod))
                            ZiskArithmetic.AddMod(m + 2 * LimbsPerWord, m + LimbsPerWord, m, (ulong*)&result);
                        else
                            ZiskArithmetic.MulMod(m + 2 * LimbsPerWord, m + LimbsPerWord, m, (ulong*)&result);
                        *(UInt256*)m = result;
                    }
                    else if (Sp1Flag.IsActive && typeof(TOperation) == typeof(EvmInstructions.OpMulMod))
                    {
                        Sp1MulModInSlots(ref modulus);
                    }
                    else
                    {
                        ref UInt256 m = ref Unsafe.As<ulong, UInt256>(ref modulus);
                        TOperation.Operation(in Unsafe.Add(ref m, 2), in Unsafe.Add(ref m, 1), in m, out UInt256 result);
                        m = result;
                    }
                }

                head -= 2;
                if (ZiskFlag.IsActive)
                {
                    // The precompile is a CSR write, not a call, so the carried state is still in its registers.
                    sp = ref Moved(ref sp, -2);
                }
                else
                {
                    // Reloaded rather than held across the call, where each would take a callee-saved register.
                    handlers = state.OpcodeHandlers;
                    code = ref stack.Code;
                    sp = ref SlotAt(ref stack.Bottom, head);
                }

                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<Math3Opcode<TOperation, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>ADDMOD of the slots above <paramref name="modulus"/>, whose result replaces the modulus, when both addends are below it.</summary>
        /// <param name="modulus">The modulus, with the second addend in the slot above and the first in the slot above that.</param>
        /// <returns><see langword="false"/>, with the slots unchanged, when an addend is not below the modulus; a zero modulus is one such case.</returns>
        /// <remarks>
        /// Two addends below the modulus, as field arithmetic gives, have a sum below twice the modulus: one add and one
        /// conditional subtract, with no call.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryAddModOfAddendsBelowModulus(ref ulong modulus)
        {
            ref ulong b = ref Unsafe.Add(ref modulus, LimbsPerWord);
            ref ulong a = ref Unsafe.Add(ref modulus, 2 * LimbsPerWord);
            ulong m0 = modulus, m1 = Unsafe.Add(ref modulus, 1), m2 = Unsafe.Add(ref modulus, 2), m3 = Unsafe.Add(ref modulus, 3);
            ulong a0 = a, a1 = Unsafe.Add(ref a, 1), a2 = Unsafe.Add(ref a, 2), a3 = Unsafe.Add(ref a, 3);
            ulong b0 = b, b1 = Unsafe.Add(ref b, 1), b2 = Unsafe.Add(ref b, 2), b3 = Unsafe.Add(ref b, 3);

            // Each operand is below the modulus when subtracting the modulus from it borrows.
            ulong aBelow = 0, bBelow = 0;
            SubtractWithBorrow(a0, m0, ref aBelow);
            SubtractWithBorrow(a1, m1, ref aBelow);
            SubtractWithBorrow(a2, m2, ref aBelow);
            SubtractWithBorrow(a3, m3, ref aBelow);
            SubtractWithBorrow(b0, m0, ref bBelow);
            SubtractWithBorrow(b1, m1, ref bBelow);
            SubtractWithBorrow(b2, m2, ref bBelow);
            SubtractWithBorrow(b3, m3, ref bBelow);
            if ((aBelow & bBelow) == 0) return false;

            ulong carry = 0;
            ulong s0 = AddWithCarry(a0, b0, ref carry);
            ulong s1 = AddWithCarry(a1, b1, ref carry);
            ulong s2 = AddWithCarry(a2, b2, ref carry);
            ulong s3 = AddWithCarry(a3, b3, ref carry);
            ulong borrow = 0;
            ulong d0 = SubtractWithBorrow(s0, m0, ref borrow);
            ulong d1 = SubtractWithBorrow(s1, m1, ref borrow);
            ulong d2 = SubtractWithBorrow(s2, m2, ref borrow);
            ulong d3 = SubtractWithBorrow(s3, m3, ref borrow);

            // The 257-bit sum is at least the modulus when it carried out or its difference did not borrow.
            ulong keepSum = (carry | (borrow ^ 1)) - 1;
            modulus = (s0 & keepSum) | (d0 & ~keepSum);
            Unsafe.Add(ref modulus, 1) = (s1 & keepSum) | (d1 & ~keepSum);
            Unsafe.Add(ref modulus, 2) = (s2 & keepSum) | (d2 & ~keepSum);
            Unsafe.Add(ref modulus, 3) = (s3 & keepSum) | (d3 & ~keepSum);
            return true;
        }

        /// <summary>ADDMOD of the slots above <paramref name="modulus"/>, whose result replaces the modulus, when both addends' top
        /// limbs are below the modulus's.</summary>
        /// <param name="modulus">The modulus, with the second addend in the slot above and the first in the slot above that.</param>
        /// <returns><see langword="false"/>, with the slots unchanged, when an addend's top limb is not below the
        /// modulus's; a zero modulus is one such case.</returns>
        /// <remarks>
        /// Two addends below the modulus, as field arithmetic gives, have a sum below twice the modulus: one add and one
        /// conditional subtract, with no call. For a modulus with a large top limb, testing the top limbs alone proves
        /// them below it for all but a sliver of field elements, which <see cref="ExecuteAddModOfAddendsBelowModulus"/>
        /// takes. A modulus below 2^192 has a zero top limb, so all its addends go there. The sum goes to the second
        /// addend's slot and its difference with the modulus to the modulus's, a limb at a time, so few values are live
        /// at once and the handler saves no registers.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryAddModInSlots(ref ulong modulus)
        {
            ref ulong b = ref Unsafe.Add(ref modulus, LimbsPerWord);
            ref ulong a = ref Unsafe.Add(ref modulus, 2 * LimbsPerWord);
            ulong m3 = Unsafe.Add(ref modulus, 3);
            if (!((Unsafe.Add(ref a, 3) < m3) & (Unsafe.Add(ref b, 3) < m3))) return false;

            ulong carry = 0, borrow = 0;
            AddModLimbInSlots(ref a, ref b, ref modulus, 0, ref carry, ref borrow);
            AddModLimbInSlots(ref a, ref b, ref modulus, 1, ref carry, ref borrow);
            AddModLimbInSlots(ref a, ref b, ref modulus, 2, ref carry, ref borrow);
            AddModLimbInSlots(ref a, ref b, ref modulus, 3, ref carry, ref borrow);

            // The 257-bit sum is below the modulus when it did not carry out and its difference borrowed.
            if ((carry | (borrow ^ 1)) == 0)
                Unsafe.As<ulong, UInt256>(ref modulus) = Unsafe.As<ulong, UInt256>(ref b);

            return true;
        }

        /// <summary>Adds limb <paramref name="limb"/> of the addends into <paramref name="b"/>, and subtracts the modulus's
        /// from that sum into <paramref name="modulus"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddModLimbInSlots(ref ulong a, ref ulong b, ref ulong modulus, nint limb, ref ulong carry, ref ulong borrow)
        {
            ulong sum = AddWithCarry(Unsafe.Add(ref a, limb), Unsafe.Add(ref b, limb), ref carry);
            Unsafe.Add(ref b, limb) = sum;
            Unsafe.Add(ref modulus, limb) = SubtractWithBorrow(sum, Unsafe.Add(ref modulus, limb), ref borrow);
        }

        /// <summary>ADDMOD of addends below the modulus whose top limbs <see cref="TryAddModInSlots"/> could not place below it.</summary>
        /// <remarks>
        /// A handler of its own, so the full compare's registers stay out of the common one. Every other case - a short
        /// stack or gas, an addend at or above the modulus, a zero modulus - runs the shared handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteAddModOfAddendsBelowModulus(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 2 && ChargeUntested(ref gas, MidGasCost.GasCost))
            {
                if (TryAddModOfAddendsBelowModulus(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 3))))
                {
                    head -= 2;
                    sp = ref Moved(ref sp, -2);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)MidGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<Math3Opcode<EvmInstructions.OpAddMod, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong AddWithCarry(ulong x, ulong y, ref ulong carry)
        {
            ulong sum = x + y;
            ulong result = sum + carry;
            carry = (sum < x ? 1UL : 0UL) | (result < sum ? 1UL : 0UL);
            return result;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong SubtractWithBorrow(ulong x, ulong y, ref ulong borrow)
        {
            ulong difference = x - y;
            ulong result = difference - borrow;
            borrow = (x < y ? 1UL : 0UL) | (difference < borrow ? 1UL : 0UL);
            return result;
        }

        /// <summary>MULMOD of the slots above <paramref name="modulus"/> on SP1's precompile, whose result replaces the modulus.</summary>
        /// <param name="modulus">The modulus, not zero, with the second factor in the slot above and the first in the slot above that.</param>
        /// <remarks>
        /// The precompile overwrites its multiplicand with the product and takes the multiplier and the modulus side by
        /// side. The modulus moves to the free slot above the first factor, and the second factor to the modulus's slot,
        /// where the precompile leaves the product. The stack holds at most <see cref="EvmStack.MaxStackSize"/> - 1
        /// words and its buffer has room for at least <see cref="EvmStack.MaxStackSize"/>, so the slot above its topmost
        /// word is always free. The stack is pinned and its slots are 8-byte aligned, as the precompile needs.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Sp1MulModInSlots(ref ulong modulus)
        {
            ref UInt256 m = ref Unsafe.As<ulong, UInt256>(ref modulus);
            ref UInt256 a = ref Unsafe.Add(ref m, 2);
            Unsafe.Add(ref m, 3) = m;
            m = Unsafe.Add(ref m, 1);
            Accelerators.UInt256MulMod((ulong*)Unsafe.AsPointer(ref m), (ulong*)Unsafe.AsPointer(ref a));
        }

        /// <summary>
        /// DUP1, fused with a selector dispatch after it - <c>PUSH4</c> <c>EQ</c> <c>PUSH2</c> <c>JUMPI</c> - whenever that
        /// branch falls through or lands on a destination the incremental bitmap already holds.
        /// </summary>
        /// <remarks>
        /// A contract's dispatcher compares the selector against each function's in turn, so this sequence runs once per
        /// function it passes; fused, it compares the top word with the selector in place and leaves the stack as it
        /// found it. The fused step charges every opcode it covers; with too little gas for all of them, too little room
        /// for the two pushes, or a branch it cannot take in line, DUP1 runs alone. A match whose destination the bitmap
        /// does not hold yet runs the opcodes before the JUMPI and goes to
        /// <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>. A short stack or gas, or a full one, runs the
        /// shared DUP1 handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDup1<TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TShape : struct, ICodeShape
        {
            // The selector comparison lives in its own handler, which needs a frame: a plain DUP1 keeps none. Only the
            // tested variant goes there: the cache holds the comparison's own handler where it follows.
            if (TShape.Kind == TestedShape.Kind &&
                Unsafe.Add(ref ip, 1) == (byte)Instruction.PUSH4 && Unsafe.Add(ref ip, 6) == (byte)Instruction.EQ)
            {
                nint selector = Entry(&ExecuteDup1Selector<TestedShape>);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, selector);
            }

            if ((nuint)(head - 1) < (nuint)(EvmStack.MaxStackSize - 2) && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                DupStep<EvmInstructions.Op1>.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint unfused = NextHandler(handlers, ref ip, ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, unfused);
            }

            nint shared = Entry(&ExecuteOpcode<DupOpcode<EvmInstructions.Op1, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary><see cref="ExecuteDup1{TShape}"/> followed by PUSH4 and EQ: the selector comparison, fused when PUSH2 and JUMPI follow.</summary>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteDup1Selector<TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TShape : struct, ICodeShape
        {
            Debug.Assert(TShape.Kind == TestedShape.Kind || TShape.Kind == Push2JumpIShape.Kind);
            // One unsigned test bounds the depth on both sides: on an empty stack the difference wraps past the limit.
            if ((nuint)(head - 1) < (nuint)(EvmStack.MaxStackSize - 2))
            {
                ref ulong top = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                // PUSH4, its four immediates, EQ, PUSH2, its two immediates and JUMPI.
                ref byte opcode = ref ip;
                // The variant for the full sequence knows its bytes, and the cache ignores the byte as a table index.
                byte following = TShape.Kind == TestedShape.Kind ? Unsafe.Add(ref opcode, 1) : (byte)Instruction.PUSH4;
                if ((TShape.Kind != TestedShape.Kind ||
                        (following == (byte)Instruction.PUSH4 && Unsafe.Add(ref opcode, 6) == (byte)Instruction.EQ)) &&
                    head < EvmStack.MaxStackSize - 2)
                {
                    uint branch = CodeWord(ref opcode, 7);
                    if (TShape.Kind != TestedShape.Kind ||
                        (CodeByte(ref opcode, branch, 7, 7) == (byte)Instruction.PUSH2 && CodeByte(ref opcode, branch, 7, 10) == (byte)Instruction.JUMPI))
                    {
                        // The selector's word, reversed, holds it zero-extended above bit 32, where a 32-bit read needs extending.
                        // Without Zbb a reversal is a long software sequence, so the four bytes are gathered instead, in
                        // 32-bit math on a 32-bit guest.
                        ulong selector = ZkEvmBitOperations.HasByteReverse
                            ? BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref opcode, 2))) >> 32
                            : IntPtr.Size == sizeof(uint)
                                ? ((uint)Unsafe.Add(ref opcode, 2) << 24) | ((uint)Unsafe.Add(ref opcode, 3) << 16) |
                                  ((uint)Unsafe.Add(ref opcode, 4) << 8) | Unsafe.Add(ref opcode, 5)
                                : ((ulong)Unsafe.Add(ref opcode, 2) << 24) | ((ulong)Unsafe.Add(ref opcode, 3) << 16) |
                                  ((ulong)Unsafe.Add(ref opcode, 4) << 8) | Unsafe.Add(ref opcode, 5);
                        // The fused step charges DUP1 with every opcode after it in one test.
                        if (((top ^ selector) | Unsafe.Add(ref top, 1) | Unsafe.Add(ref top, 2) | Unsafe.Add(ref top, 3)) != 0)
                        {
                            if (TryCharge(ref gas, 4 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost))
                            {
                                ip = ref Unsafe.Add(ref ip, 11);
                                goto Dispatch;
                            }
                        }
                        else
                        {
                            ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                            nuint destination = CodeUInt16(ref opcode, branch, 7, 8);
                            if (destination < (nuint)AlignedStack(ref stack).CodeLength && TryCharge(ref gas, 4 * VeryLowGasCost.GasCost + jumpGas))
                            {
                                if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                                {
                                    // Straight to the analysis: the opcodes before the JUMPI leave it a condition of 1 and its destination.
                                    ref ulong taken = ref Unsafe.Add(ref top, LimbsPerWord);
                                    SetWord(ref taken, 1);
                                    SetWord(ref Unsafe.Add(ref taken, LimbsPerWord), destination);
                                    head += 2;
                                    sp = ref Moved(ref sp, 2);
                                    // The analysis charges the jump itself.
                                    gas += (nuint)jumpGas;
                                    ip = ref Unsafe.Add(ref ip, 10);
                                    nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OnFlag>);
                                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                                }

                                ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                                goto Dispatch;
                            }
                        }
                    }
                }

                if (ChargeUntested(ref gas, VeryLowGasCost.GasCost))
                {
                    ref ulong copy = ref Unsafe.Add(ref top, EvmStack.WordSize / sizeof(ulong));
                    copy = top;
                    Unsafe.Add(ref copy, 1) = Unsafe.Add(ref top, 1);
                    Unsafe.Add(ref copy, 2) = Unsafe.Add(ref top, 2);
                    Unsafe.Add(ref copy, 3) = Unsafe.Add(ref top, 3);
                    head++;
                    sp = ref Moved(ref sp, 1);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint unfused = NextHandler(handlers, ref ip, following);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, unfused);
                }
            }

            nint shared = Entry(&ExecuteOpcode<DupOpcode<EvmInstructions.Op1, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);

        Dispatch:
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>DUPn, for every n but 1, with both words addressed off the head.</summary>
        /// <remarks>A short stack or gas, or a full one, runs the shared DUPn handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDup<TOpCount>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            // One unsigned test bounds the depth on both sides: below the source the difference wraps past the limit.
            if ((nuint)(head - TOpCount.Count) < (nuint)(EvmStack.MaxStackSize - 1 - TOpCount.Count) && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                DupStep<TOpCount>.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<DupOpcode<TOpCount, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>POP, fused with a POP after it.</summary>
        /// <remarks>
        /// Compilers drop the words a scope leaves in runs, so the fused step saves the second POP its dispatch; one
        /// short of stack or gas runs alone after the first. A short stack or gas runs the shared POP handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePop<TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TShape : struct, ICodeShape
        {
            if (head > 0 && ChargeUntested(ref gas, BaseGasCost.GasCost))
            {
                head--;
                sp = ref Moved(ref sp, -1);
                // Only the tested variant reads the byte; the others know it, and the cache ignores it as a table index.
                byte following = TShape.Kind == TestedShape.Kind ? Unsafe.Add(ref ip, 1)
                    : TShape.Kind == PopShape.Kind ? (byte)Instruction.POP
                    : (byte)Instruction.STOP;
                if (following == (byte)Instruction.POP && head > 0)
                {
                    head--;
                    sp = ref Moved(ref sp, -1);
                    gas -= (nuint)BaseGasCost.GasCost;
                    ip = ref Unsafe.Add(ref ip, 2);
                    nint fused = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, fused);
                }

                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip, following);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<PopOpcode, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>SWAPn with both words addressed off the head, one limb pair at a time.</summary>
        /// <remarks>
        /// Both words lie a constant distance below the head, so every limb access takes its offset from one address,
        /// and a pair at a time the swap needs two registers. A short stack or gas runs the shared SWAPn handler
        /// instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSwap<TOpCount>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            if (head > TOpCount.Count && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                SwapStep<TOpCount>.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<SwapOpcode<TOpCount, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>DUPN (EIP-8024), with the depth decoded from its immediate.</summary>
        /// <remarks>
        /// The immediate past the end of the code reads the padding's zero, as EIP-8024 has it. An invalid immediate, a
        /// short stack or a full one runs the shared DUPN handler instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDupN(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            byte immediate = Unsafe.Add(ref ip, 1);
            nint depth = (immediate + 145) & 0xFF;
            if (EvmInstructions.IsValidEip8024SingleImmediate(immediate) && head >= depth && head < EvmStack.MaxStackSize - 1
                && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                CopyWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, depth)), ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)));
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 2);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<DupNOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>SWAPN (EIP-8024), with the depth decoded from its immediate.</summary>
        /// <remarks>An invalid immediate or a short stack runs the shared SWAPN handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSwapN(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            byte immediate = Unsafe.Add(ref ip, 1);
            // The top word swaps with the one the decoded depth names below it.
            nint depth = ((immediate + 145) & 0xFF) + 1;
            if (EvmInstructions.IsValidEip8024SingleImmediate(immediate) && head >= depth && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                SwapWords(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), 1, depth);
                ip = ref Unsafe.Add(ref ip, 2);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<SwapNOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>EXCHANGE (EIP-8024), with the pair of depths decoded from its immediate.</summary>
        /// <remarks>An invalid immediate or a short stack runs the shared EXCHANGE handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteExchange(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            byte immediate = Unsafe.Add(ref ip, 1);
            // As EvmInstructions decodes it, both depths counted from 1 at the top.
            int k = immediate ^ 0x8F;
            int q = k >> 4;
            int r = k & 0x0F;
            nint first = q < r ? q + 2 : r + 2;
            nint second = q < r ? r + 2 : 30 - q;
            if (EvmInstructions.IsValidEip8024PairImmediate(immediate) && head >= second && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                SwapWords(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), first, second);
                ip = ref Unsafe.Add(ref ip, 2);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<ExchangeOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>Exchanges the words <paramref name="first"/> and <paramref name="second"/> below <paramref name="end"/>, the slot above the top word.</summary>
        /// <remarks>
        /// Each word is addressed once, and its limbs off that address: the JIT does not take a variable depth out of the
        /// limb offsets, so addressing every limb off <paramref name="end"/> computes the depth again for each one.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SwapWords(ref ulong end, nint first, nint second)
        {
            ref ulong top = ref Unsafe.Subtract(ref end, first * LimbsPerWord);
            ref ulong bottom = ref Unsafe.Subtract(ref end, second * LimbsPerWord);
            SwapLimbs(ref top, ref bottom, 0);
            SwapLimbs(ref top, ref bottom, 1);
            SwapLimbs(ref top, ref bottom, 2);
            SwapLimbs(ref top, ref bottom, 3);
        }

        /// <summary>Exchanges the limbs at <paramref name="top"/> and <paramref name="bottom"/> limbs from <paramref name="end"/>.</summary>
        /// <remarks>Both are addressed off <paramref name="end"/> itself, so each access folds its constant into its own offset.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SwapLimbs(ref ulong end, nint top, nint bottom)
        {
            ulong limb = Unsafe.Add(ref end, bottom);
            Unsafe.Add(ref end, bottom) = Unsafe.Add(ref end, top);
            Unsafe.Add(ref end, top) = limb;
        }

        /// <summary>Exchanges the limbs <paramref name="limb"/> of the words at <paramref name="top"/> and <paramref name="bottom"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void SwapLimbs(ref ulong top, ref ulong bottom, nint limb)
        {
            ulong value = Unsafe.Add(ref bottom, limb);
            Unsafe.Add(ref bottom, limb) = Unsafe.Add(ref top, limb);
            Unsafe.Add(ref top, limb) = value;
        }

        /// <summary>PUSH1 with its immediate and the opcode after it read from one address.</summary>
        /// <remarks>
        /// A short gas or a full stack runs the shared PUSH1 handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush1(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head < EvmStack.MaxStackSize - 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                // Both read off the opcode's address, so the immediate's needs no add of its own.
                ref byte opcode = ref ip;
                nint next = NextHandler(handlers, ref Unsafe.Add(ref opcode, 2));
                SetWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), Unsafe.Add(ref opcode, 1));
                ip = ref Unsafe.Add(ref ip, 2);
                head++;
                sp = ref Moved(ref sp, 1);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<PushOpcode<EvmInstructions.Op1, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>JUMPDEST, which only charges its gas.</summary>
        /// <remarks>A short gas runs the shared JUMPDEST handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpDest(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (TryCharge(ref gas, JumpDestGasCost.GasCost))
            {
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<JumpDestOpcode, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>An opcode that pushes a value below 2^64 it reads without a call, as <typeparamref name="TValue"/> reads it.</summary>
        /// <remarks>
        /// A full stack runs the shared handler of the opcode instead, and so does a short gas for GAS. For the other
        /// opcodes a short gas takes the fast path and leaves the gas negative, and the next test halts the frame (see
        /// <see cref="ChargeUntested"/>).
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePushValue<TValue>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TValue : struct, IStackValue
        {
            // GAS reads the gas, so it tests its charge; the others leave a shortfall to the next test.
            if (head < EvmStack.MaxStackSize - 1 && (typeof(TValue) == typeof(GasValue) ? TryCharge(ref gas, BaseGasCost.GasCost) : ChargeUntested(ref gas, BaseGasCost.GasCost)))
            {
                SetWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), TValue.Read(ref stack, ref state, gas));
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = TValue.SharedHandler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>Widens a non-negative native-width value to 64 bits.</summary>
        /// <remarks>
        /// A 64-bit target keeps the register as it is. A 32-bit target goes through <see cref="uint"/>, so the upper
        /// half is a constant zero; a signed widening there would spend an instruction sign-extending it.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ZeroExtendNative(nint value) =>
            IntPtr.Size == sizeof(ulong) ? (ulong)value : (uint)value;

        /// <summary>A value of base cost that <see cref="ExecutePushValue{TValue}"/> pushes.</summary>
        internal interface IStackValue
        {
            /// <summary>The shared handler of the opcode, which handles every case that faults.</summary>
            static abstract nint SharedHandler { get; }

            /// <summary>Reads the value out of <paramref name="stack"/> or <paramref name="state"/>.</summary>
            /// <param name="stack">The running frame's stack.</param>
            /// <param name="state">The chain's state.</param>
            /// <param name="gas">The remaining gas, the opcode's charge paid.</param>
            static abstract ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas);
        }

        /// <summary>PUSH0: zero.</summary>
        internal readonly struct ZeroValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Push0Opcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => 0;
        }

        /// <summary>CALLDATASIZE: the length of the input data the stack holds.</summary>
        internal readonly struct CallDataSizeValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<EnvUInt32Opcode<EvmInstructions.OpCallDataSize<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => ZeroExtendNative(stack.InputDataLength);
        }

        /// <summary>GAS: the gas left once its own charge is paid.</summary>
        internal readonly struct GasValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<GasOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => gas;
        }

        /// <summary>CODESIZE: the length of the running frame's code.</summary>
        internal readonly struct CodeSizeValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<CodeSizeOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => (ulong)stack.CodeLength;
        }

        /// <summary>MSIZE: the size of the running frame's memory.</summary>
        internal readonly struct MemorySizeValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<EnvUInt64Opcode<EvmInstructions.OpMSize<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => AlignedMemory(ref state).Size;
        }

        /// <summary>RETURNDATASIZE: the length of the last call's return data.</summary>
        internal readonly struct ReturnDataSizeValue : IStackValue
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<ReturnDataSizeOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ulong Read(ref EvmStack stack, ref DispatchState state, ulong gas) => (uint)state.Vm.ReturnDataBuffer.Length;
        }

        /// <summary>MCOPY (EIP-5656) from a range the memory holds initialized, with the operands read in their stack slots.</summary>
        /// <remarks>
        /// The shared handler copies the three operands off the stack and charges through 256-bit helpers. A source reaching
        /// past the initialized memory or past the larger of the memory's size and the destination's end, a destination <see cref="EvmPooledMemory.TryPrepareRangeOverwrite"/> refuses, an
        /// operand of 2^32 or more, a short stack or a short gas runs the shared handler instead, which charges and faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMCopyInsideMemory(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 2)
            {
                // The destination is the top word, the source the one below it and the length the third.
                ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                ref ulong source = ref Unsafe.Subtract(ref destination, LimbsPerWord);
                ref ulong length = ref Unsafe.Subtract(ref destination, 2 * LimbsPerWord);
                ulong size = length;
                ulong cost = GasCostOf.VeryLow + GasCostOf.Memory * ((size + (EvmStack.WordSize - 1)) >> 5);
                if ((Unsafe.Add(ref length, 1) | Unsafe.Add(ref length, 2) | Unsafe.Add(ref length, 3) | (size >> 32)) == 0 && Covers(gas, cost))
                {
                    if (size == 0)
                    {
                        gas -= (nuint)cost;
                        goto Dispatch;
                    }

                    ulong to = destination;
                    ulong from = source;
                    if ((Unsafe.Add(ref destination, 1) | Unsafe.Add(ref destination, 2) | Unsafe.Add(ref destination, 3) | (to >> 32) |
                         Unsafe.Add(ref source, 1) | Unsafe.Add(ref source, 2) | Unsafe.Add(ref source, 3) | (from >> 32)) == 0)
                    {
                        gas -= (nuint)cost;
                        if (AlignedMemory(ref state).TryCopyWithin(to, from, size, ref gas))
                        {
                            // Reloaded rather than held across the call, where each would take a callee-saved register.
                            handlers = state.OpcodeHandlers;
                            code = ref stack.Code;
                            sp = ref SlotAt(ref stack.Bottom, head);
                            goto Dispatch;
                        }

                        gas += (nuint)cost;
                    }
                }
            }

            nint shared = Entry(&ExecuteOpcode<MCopyOpcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);

        Dispatch:
            head -= 3;
            sp = ref Moved(ref sp, -3);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>BLOCKHASH, before EIP-7709: the hash of the block whose number the top word holds, or zero outside the last 256.</summary>
        /// <remarks>
        /// The hash replaces the number in its slot, read as bytes the provider already holds. An empty stack or a short
        /// gas runs the shared handler instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteBlockHash(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && TryCharge(ref gas, BlockHashGasCost.GasCost))
            {
                ref ulong number = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                VirtualMachine<TGasPolicy> vm = state.Vm;
                BlockHeader header = vm.BlockExecutionContext.Header;
                ulong at = number;
                // The current block, a later one, and a number past 64 bits have no hash.
                if ((Unsafe.Add(ref number, 1) | Unsafe.Add(ref number, 2) | Unsafe.Add(ref number, 3)) != 0 || at >= header.Number)
                {
                    SetWord(ref number, 0);
                }
                else
                {
                    bool found = vm.BlockHashProvider.TryGetBlockhash(header, at, vm.Spec, out ReadOnlySpan<byte> hash);
                    // Reloaded rather than held across the call, where each would take a callee-saved register.
                    handlers = state.OpcodeHandlers;
                    code = ref stack.Code;
                    sp = ref SlotAt(ref stack.Bottom, head);
                    number = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                    if (found)
                        LoadBigEndian(ref number, ref MemoryMarshal.GetReference(hash));
                    else
                        SetWord(ref number, 0);
                }

                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<BlockHashOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>BLOBHASH: the transaction's versioned blob hash at the index the top word holds, or zero past the last.</summary>
        /// <remarks>
        /// The hash replaces the index in its slot. An empty stack, a short gas or a missing or odd-length hash runs the shared
        /// handler instead, which faults on it or pads it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteBlobHash(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && Covers(gas, BlobHashGasCost.GasCost))
            {
                ref ulong index = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                byte[]?[]? hashes = state.Vm.TxExecutionContext.BlobVersionedHashes;
                ulong at = index;
                if (hashes is null || !FitsNativeWord(ref index) || at >= (ulong)hashes.Length)
                {
                    gas -= (nuint)BlobHashGasCost.GasCost;
                    SetWord(ref index, 0);
                    goto Dispatch;
                }

                // The shared handler left-pads a hash of another length; a versioned hash is always a whole word.
                if (hashes[(nint)at] is { Length: EvmStack.WordSize } hash)
                {
                    gas -= (nuint)BlobHashGasCost.GasCost;
                    LoadBigEndian(ref index, ref MemoryMarshal.GetArrayDataReference(hash));
                    goto Dispatch;
                }
            }

            nint shared = Entry(&ExecuteOpcode<BlobHashOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);

        Dispatch:
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>SELFBALANCE: the balance of the executing account, read off the state with no shell around the call.</summary>
        /// <remarks>
        /// A full stack runs the shared handler instead, which faults on it. A short gas takes the fast path and leaves
        /// the gas negative, and the next test halts the frame (see <see cref="ChargeUntested"/>). Its balance read then
        /// touches only the executing account, which the frame has accessed already.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSelfBalance(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head < EvmStack.MaxStackSize - 1 && ChargeUntested(ref gas, SelfBalanceGasCost.GasCost))
            {
                VirtualMachine<TGasPolicy> vm = state.Vm;
                ref readonly UInt256 balance = ref vm.WorldState.GetBalance(vm.VmState.Env.ExecutingAccount);
                // Reloaded rather than held across the call, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in balance)), ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)));
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<SelfBalanceOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>An opcode that pushes a word of the block's, the transaction's or the frame's context, as <typeparamref name="TWord"/> writes it.</summary>
        /// <remarks>
        /// The context does not change while a frame runs, so the word comes straight off <see cref="DispatchState.Vm"/>
        /// with no call. A full stack or a word the block does not have runs the shared handler of the opcode instead.
        /// A short gas takes the fast path and leaves the gas negative, and the next test halts the frame (see
        /// <see cref="ChargeUntested"/>). It does not record BlockContextReads, which only the host's mempool footprints read.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePushContextWord<TWord>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TWord : struct, IContextWord
        {
            if (head < EvmStack.MaxStackSize - 1 && TWord.IsAvailable(state.Vm) && ChargeUntested(ref gas, BaseGasCost.GasCost))
            {
                TWord.Write(state.Vm, ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)));
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = TWord.SharedHandler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>An opcode that pushes an address of the context, from the limbs last pushed for it.</summary>
        /// <remarks>
        /// The limbs are kept for the address instance they were read from. Any other instance, a short gas or a full
        /// stack runs <see cref="ExecutePushContextWord{TWord}"/>, which reads the limbs again and keeps them when it
        /// pushes the word, and hands a short gas or a full stack on to the shared handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePushAddressWord<TWord>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TWord : struct, IAddressWord
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            ref AddressWordCache cache = ref TWord.Cache(vm);
            if (TWord.IsAvailable(vm) && ReferenceEquals(cache.Key, TWord.Address(vm)) && head < EvmStack.MaxStackSize - 1 && ChargeUntested(ref gas, BaseGasCost.GasCost))
            {
                ref ulong slot = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                slot = cache.U0;
                Unsafe.Add(ref slot, 1) = cache.U1;
                Unsafe.Add(ref slot, 2) = cache.U2;
                Unsafe.Add(ref slot, 3) = 0;
                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint reading = Entry(&ExecutePushContextWord<TWord>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, reading);
        }

        /// <summary>A word of the block's, the transaction's or the frame's context, of base cost, that <see cref="ExecutePushContextWord{TWord}"/> pushes.</summary>
        internal interface IContextWord
        {
            /// <summary>The shared handler of the opcode, which handles every case that faults.</summary>
            static abstract nint SharedHandler { get; }

            /// <summary>Whether the block has the word; the opcode is invalid where it does not.</summary>
            static virtual bool IsAvailable(VirtualMachine<TGasPolicy> vm) => true;

            /// <summary>Writes the word into <paramref name="slot"/>, in limb layout.</summary>
            static abstract void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot);
        }

        /// <summary>An address of the context that <see cref="ExecutePushAddressWord{TWord}"/> pushes from the limbs kept for it.</summary>
        internal interface IAddressWord : IContextWord
        {
            /// <summary>The address the opcode pushes.</summary>
            static abstract Address Address(VirtualMachine<TGasPolicy> vm);

            /// <summary>The limbs last pushed for the address.</summary>
            static abstract ref AddressWordCache Cache(VirtualMachine<TGasPolicy> vm);
        }

        /// <summary>COINBASE: the block's beneficiary.</summary>
        internal readonly struct CoinbaseWord : IAddressWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkAddressOpcode<EvmInstructions.OpCoinbase<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Address Address(VirtualMachine<TGasPolicy> vm) => vm.BlockExecutionContext.Coinbase;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ref AddressWordCache Cache(VirtualMachine<TGasPolicy> vm) => ref vm.CoinbaseWordCache;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => KeepAddressWord<CoinbaseWord>(vm, ref slot);
        }

        /// <summary>Writes the address <typeparamref name="TWord"/> pushes into <paramref name="slot"/>, in limb layout, and keeps its limbs.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void KeepAddressWord<TWord>(VirtualMachine<TGasPolicy> vm, ref ulong slot) where TWord : struct, IAddressWord
        {
            Address address = TWord.Address(vm);
            ref byte bytes = ref MemoryMarshal.GetReference(address.Bytes);
            ulong u0 = ZkEvmBitOperations.ReadUInt64BigEndianGathered(ref Unsafe.Add(ref bytes, Address.Size - sizeof(ulong)));
            ulong u1 = ZkEvmBitOperations.ReadUInt64BigEndianGathered(ref Unsafe.Add(ref bytes, Address.Size - 2 * sizeof(ulong)));
            // The leading four bytes of the address end the third limb. Without a byte reverse they are gathered
            // alone, as the shift does not drop the gather of the four bytes after them.
            ulong u2 = ZkEvmBitOperations.HasByteReverse
                ? ZkEvmBitOperations.ReadUInt64BigEndianGathered(ref bytes) >> 32
                : ((uint)bytes << 24) | ((uint)Unsafe.Add(ref bytes, 1) << 16) | ((uint)Unsafe.Add(ref bytes, 2) << 8) | Unsafe.Add(ref bytes, 3);
            slot = u0;
            Unsafe.Add(ref slot, 1) = u1;
            Unsafe.Add(ref slot, 2) = u2;
            Unsafe.Add(ref slot, 3) = 0;
            ref AddressWordCache cache = ref TWord.Cache(vm);
            cache.U0 = u0;
            cache.U1 = u1;
            cache.U2 = u2;
            cache.Key = address;
        }

        /// <summary>TIMESTAMP: the block's timestamp.</summary>
        internal readonly struct TimestampWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt64Opcode<EvmInstructions.OpTimestamp<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => SetWord(ref slot, vm.BlockExecutionContext.Header.Timestamp);
        }

        /// <summary>NUMBER: the block's number.</summary>
        internal readonly struct NumberWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt64Opcode<EvmInstructions.OpNumber<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => SetWord(ref slot, vm.BlockExecutionContext.Number);
        }

        /// <summary>PREVRANDAO: the block's RANDAO mix, or its difficulty before the merge.</summary>
        internal readonly struct PrevRandaoWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<PrevRandaoOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref vm.PrevRandaoLimbs), ref slot);
        }

        /// <summary>GASLIMIT: the block's gas limit.</summary>
        internal readonly struct GasLimitWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt64Opcode<EvmInstructions.OpGasLimit<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => SetWord(ref slot, vm.BlockExecutionContext.GasLimit);
        }

        /// <summary>CHAINID: the chain's id.</summary>
        internal readonly struct ChainIdWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt256Opcode<EvmInstructions.OpChainId<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in vm.ChainId)), ref slot);
        }

        /// <summary>BASEFEE: the block's base fee per gas.</summary>
        internal readonly struct BaseFeeWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt256Opcode<EvmInstructions.OpBaseFee<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in EvmInstructions.OpBaseFee<TGasPolicy>.Operation(vm))), ref slot);
        }

        /// <summary>BLOBBASEFEE: the block's blob base fee, which only a block with an excess blob gas has.</summary>
        internal readonly struct BlobBaseFeeWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlobBaseFeeOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static bool IsAvailable(VirtualMachine<TGasPolicy> vm) => vm.BlockExecutionContext.Header.ExcessBlobGas.HasValue;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref vm.BlobBaseFeeLimbs), ref slot);
        }

        /// <summary>SLOTNUM: the block's slot number, zero where the header has none.</summary>
        internal readonly struct SlotNumWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<SlotNumOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                SetWord(ref slot, vm.BlockExecutionContext.Header.SlotNumber.GetValueOrDefault());
        }

        /// <summary>ADDRESS: the address of the running frame's account.</summary>
        internal readonly struct AddressWord : IAddressWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<EnvAddressOpcode<EvmInstructions.OpAddress<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Address Address(VirtualMachine<TGasPolicy> vm) => vm.VmState.Env.ExecutingAccount;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ref AddressWordCache Cache(VirtualMachine<TGasPolicy> vm) => ref vm.VmState.Env.ExecutingAccountWordCache;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => KeepAddressWord<AddressWord>(vm, ref slot);
        }

        /// <summary>CALLER: the address that called the running frame.</summary>
        internal readonly struct CallerWord : IAddressWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<EnvAddressOpcode<EvmInstructions.OpCaller<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static Address Address(VirtualMachine<TGasPolicy> vm) => vm.VmState.Env.Caller;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ref AddressWordCache Cache(VirtualMachine<TGasPolicy> vm) => ref vm.VmState.Env.CallerWordCache;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) => KeepAddressWord<CallerWord>(vm, ref slot);
        }

        /// <summary>ORIGIN: the transaction's sender.</summary>
        internal readonly struct OriginWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<Env32BytesOpcode<EvmInstructions.OpOrigin<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                LoadBigEndian(ref slot, ref Unsafe.As<ValueHash256, byte>(ref Unsafe.AsRef(in vm.TxExecutionContext.Origin)));
        }

        /// <summary>CALLVALUE: the value the running frame was called with.</summary>
        internal readonly struct CallValueWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<EnvUInt256Opcode<EvmInstructions.OpCallValue<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in vm.VmState.Env.Value)), ref slot);
        }

        /// <summary>GASPRICE: the transaction's effective gas price.</summary>
        internal readonly struct GasPriceWord : IContextWord
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<BlkUInt256Opcode<EvmInstructions.OpGasPrice<TGasPolicy>, OffFlag>, OffFlag, OffFlag, OnFlag>);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static void Write(VirtualMachine<TGasPolicy> vm, ref ulong slot) =>
                CopyWord(ref Unsafe.As<UInt256, ulong>(ref Unsafe.AsRef(in vm.TxExecutionContext.GasPrice)), ref slot);
        }

        /// <summary>PUSHn for n from 3 to 32, with the immediates read a limb at a time off the instruction's address.</summary>
        /// <remarks>
        /// Immediates that run past the end of the code read the padding's zeros, as the EVM pads them. A short gas or
        /// a full stack runs the shared PUSHn handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush<TOpCount>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCount : struct, EvmInstructions.IOpCount
        {
            if (head < EvmStack.MaxStackSize - 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ref ulong slot = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0));
                ref byte immediates = ref Unsafe.Add(ref ip, 1);
                // The leading limb takes the bytes that do not fill a whole one, or a whole one; the rest follow it whole.
                int leadingBytes = ((TOpCount.Count - 1) & 7) + 1;
                int limbs = (TOpCount.Count + 7) >> 3;
                ulong leading = ZkEvmBitOperations.ReadUInt64BigEndianGathered(ref immediates) >> (64 - 8 * leadingBytes);
                ref byte rest = ref Unsafe.Add(ref immediates, leadingBytes);
                if (limbs == 1)
                {
                    SetWord(ref slot, leading);
                }
                else
                {
                    Unsafe.Add(ref slot, limbs - 1) = leading;
                    Unsafe.Add(ref slot, limbs - 2) = ReadBigEndianLimb(ref rest, 0);
                    if (limbs > 2) Unsafe.Add(ref slot, limbs - 3) = ReadBigEndianLimb(ref rest, 1);
                    if (limbs > 3) slot = ReadBigEndianLimb(ref rest, 2);
                    if (limbs < 4) Unsafe.Add(ref slot, 3) = 0;
                    if (limbs < 3) Unsafe.Add(ref slot, 2) = 0;
                }

                head++;
                sp = ref Moved(ref sp, 1);
                ip = ref Unsafe.Add(ref ip, 1 + TOpCount.Count);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<PushOpcode<TOpCount, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>The big-endian limb <paramref name="index"/> limbs past <paramref name="bytes"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong ReadBigEndianLimb(ref byte bytes, nint index) =>
            ZkEvmBitOperations.ReadUInt64BigEndianGathered(ref Unsafe.Add(ref bytes, index * sizeof(ulong)));

        /// <summary>PUSH2, fused with a JUMP or JUMPI after it whenever <see cref="EvmInstructions.InstructionPush2{TGasPolicy, TTracingInst}"/> would fuse them, with a POP, and with the gas test GAS LT PUSH1 JUMPI.</summary>
        /// <remarks>
        /// Fuses on the same conditions: a destination the incremental bitmap already holds, or a zero JUMPI
        /// condition that never reads it. A POP after it leaves only the gas of the pair. A taken jump into the code that the bitmap does not hold yet pushes and goes
        /// to <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>. Every case that could fault - short gas, a
        /// full stack or a fused jump's condition missing - runs the shared PUSH2 handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecutePush2<TShape>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TShape : struct, ICodeShape
        {
            ulong pushGas = VeryLowGasCost.GasCost;
            if (head >= EvmStack.MaxStackSize - 1)
                goto Shared;

            // A fused step charges the push with the rest in one test, and short of all of it runs the shared handler.
            ref byte opcode = ref ip;
            // The POP drops the value unread: a read left for the JIT to drop stays as a narrow load that tests for null.
            nuint value = TShape.Kind == PopShape.Kind ? 0 : ReadBigEndianUInt16(ref Unsafe.Add(ref opcode, 1));
            // Only the tested variant reads the byte; the others know it, and the cache ignores it as a table index.
            byte following = TShape.Kind == TestedShape.Kind ? Unsafe.Add(ref opcode, 3)
                : TShape.Kind == JumpShape.Kind || TShape.Kind == VerifiedJumpShape.Kind ? (byte)Instruction.JUMP
                : TShape.Kind == JumpIShape.Kind || TShape.Kind == VerifiedJumpIShape.Kind ? (byte)Instruction.JUMPI
                : TShape.Kind == PopShape.Kind ? (byte)Instruction.POP
                : TShape.Kind == GasTestShape.Kind ? (byte)Instruction.GAS
                : (byte)Instruction.STOP;
            // A verified variant's destination passed the bound and the bitmap tests before; the bytes do not change.
            bool verified = TShape.Kind == VerifiedJumpShape.Kind || TShape.Kind == VerifiedJumpIShape.Kind;
            nint analyze;
            if (following == (byte)Instruction.JUMP)
            {
                if (verified || value < (nuint)AlignedStack(ref stack).CodeLength)
                {
                    ulong jumpGas = JumpGasCost.GasCost + JumpDestGasCost.GasCost;
                    if (!TryCharge(ref gas, pushGas + jumpGas))
                        goto Shared;

                    if (!verified && !AlignedStack(ref stack).IsAnalyzedJumpDestination(value))
                    {
                        // The analysis charges the jump itself.
                        gas += (nuint)jumpGas;
                        analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OffFlag>);
                        goto Analyze;
                    }

                    if (TShape.Kind == JumpShape.Kind)
                        CacheVerified(handlers, ref opcode, ref state, Entry(&ExecutePush2<JumpShape>), Entry(&ExecutePush2<VerifiedJumpShape>));
                    ip = ref Unsafe.Add(ref code, (nint)value + 1);
                    goto Dispatch;
                }
            }
            else if (following == (byte)Instruction.JUMPI)
            {
                // The JUMPI would find no condition; the shared handler faults on it as the unfused pair does.
                if (head == 0)
                    goto Shared;

                ref ulong condition = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if (IsZeroWord(ref condition))
                {
                    if (!TryCharge(ref gas, pushGas + JumpIGasCost.GasCost))
                        goto Shared;

                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 4);
                    goto Dispatch;
                }

                if (verified || value < (nuint)AlignedStack(ref stack).CodeLength)
                {
                    ulong jumpGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
                    if (!TryCharge(ref gas, pushGas + jumpGas))
                        goto Shared;

                    if (!verified && !AlignedStack(ref stack).IsAnalyzedJumpDestination(value))
                    {
                        // The analysis charges the jump itself.
                        gas += (nuint)jumpGas;
                        analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OnFlag>);
                        goto Analyze;
                    }

                    if (TShape.Kind == JumpIShape.Kind)
                        CacheVerified(handlers, ref opcode, ref state, Entry(&ExecutePush2<JumpIShape>), Entry(&ExecutePush2<VerifiedJumpIShape>));
                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref code, (nint)value + 1);
                    goto Dispatch;
                }
            }
            else if (following == (byte)Instruction.POP)
            {
                // The POP drops the word pushed: only the gas of both is left, and the stack has room for the push.
                if (!TryCharge(ref gas, pushGas + BaseGasCost.GasCost))
                    goto Shared;

                ip = ref Unsafe.Add(ref ip, 4);
                goto Dispatch;
            }
            else if (following == (byte)Instruction.GAS && head < EvmStack.MaxStackSize - 2 && (TShape.Kind == GasTestShape.Kind
                || (Unsafe.Add(ref opcode, 4) == (byte)Instruction.LT && Unsafe.Add(ref opcode, 5) == (byte)Instruction.PUSH1
                    && Unsafe.Add(ref opcode, 7) == (byte)Instruction.JUMPI)))
            {
                // PUSH2 c GAS LT PUSH1 d JUMPI, the test of a loop that runs while gasleft() >= c: the stack ends as it
                // began, two words deeper at most, which the test of head leaves room for. Only the comparison of c with
                // the gas GAS reads remains, and with gas for the opcodes either way the fused step needs no other test.
                ulong readGas = pushGas + BaseGasCost.GasCost;
                ulong fallGas = readGas + 2 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost;
                if (Covers(gas, fallGas + JumpDestGasCost.GasCost))
                {
                    if (gas - (nuint)readGas >= value)
                    {
                        // Only a body that opens with a PUSH or a JUMPDEST can be an additive loop; others skip the scan.
                        byte body = Unsafe.Add(ref opcode, 8);
                        if (body == (byte)Instruction.JUMPDEST || (uint)(body - (byte)Instruction.PUSH1) < 32)
                        {
                            nint loop = Entry(&ExecuteGasGuardFallThrough);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, loop);
                        }

                        gas -= (nuint)fallGas;
                        ip = ref Unsafe.Add(ref ip, 8);
                        goto Dispatch;
                    }

                    nuint destination = Unsafe.Add(ref opcode, 6);
                    if (destination < (nuint)AlignedStack(ref stack).CodeLength && AlignedStack(ref stack).IsAnalyzedJumpDestination(destination))
                    {
                        gas -= (nuint)(fallGas + JumpDestGasCost.GasCost);
                        ip = ref Unsafe.Add(ref code, (nint)destination + 1);
                        goto Dispatch;
                    }
                }
            }

            if (!ChargeUntested(ref gas, pushGas))
                goto Shared;

            SetWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), value);
            ip = ref Unsafe.Add(ref ip, 3);
            head++;
            sp = ref Moved(ref sp, 1);
            nint next = NextHandler(handlers, ref ip, following);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);

        Dispatch:
            nint target = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, target);

        Analyze:
            // Straight to the analysis, which the jump handler would only reach after repeating the tests passed here.
            SetWord(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), value);
            ip = ref Unsafe.Add(ref ip, 3);
            head++;
            sp = ref Moved(ref sp, 1);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);

        Shared:
            nint shared = Entry(&ExecuteOpcode<Push2Opcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>Executes a fall-through gas guard, including whole iterations of a constant-cost additive loop.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteGasGuardFallThrough(
            ref EvmStack stack, nuint gas, ref DispatchState state, ref byte ip, nint head, nint* handlers, ref byte code, ref byte sp)
        {
            nuint readGas = (nuint)(VeryLowGasCost.GasCost + BaseGasCost.GasCost);
            nuint guardGas = readGas + (nuint)(2 * VeryLowGasCost.GasCost + JumpIGasCost.GasCost);
            nint start = Unsafe.ByteOffset(ref code, ref ip);
            if (head != 0 && start > 0 && AlignedStack(ref stack).IsAnalyzedJumpDestination((nuint)(start - 1)))
            {
                // Bound the lookahead even for a long sequence that ultimately fails to close the loop.
                int length = (int)Math.Min(64, AlignedStack(ref stack).CodeLength - start - 8);
                ReadOnlySpan<byte> body = MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref ip, 8), length);
                if (TryReadAdditiveLoop(body, (nuint)(start - 1), guardGas, out nuint iterationGas, out UInt256 addend))
                {
                    nuint bound = ReadBigEndianUInt16(ref Unsafe.Add(ref ip, 1));
                    // The last guard may pass with too little gas to reach the back-edge. Run that iteration normally.
                    nuint iterations = Math.Min(gas / iterationGas, 1 + (gas - readGas - bound) / iterationGas);
                    if (iterations != 0)
                    {
                        ref UInt256 counter = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                        counter += addend * (ulong)iterations;
                        gas -= iterations * iterationGas;
                        nint guard = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, guard);
                    }
                }
            }

            gas -= guardGas;
            ip = ref Unsafe.Add(ref ip, 8);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        private static bool TryReadAdditiveLoop(ReadOnlySpan<byte> body, nuint destination, nuint guardGas,
            out nuint iterationGas, out UInt256 addend)
        {
            iterationGas = guardGas;
            addend = default;
            while (!body.IsEmpty)
            {
                Instruction opcode = (Instruction)body[0];
                if (opcode == Instruction.JUMPDEST)
                {
                    iterationGas += (nuint)JumpDestGasCost.GasCost;
                    body = body[1..];
                    continue;
                }

                int width = (int)opcode - (int)Instruction.PUSH1 + 1;
                if (width is < 1 or > 32 || body.Length <= width + 1)
                    return false;

                iterationGas += (nuint)VeryLowGasCost.GasCost;
                switch ((Instruction)body[width + 1])
                {
                    case Instruction.ADD:
                        addend += new UInt256(body.Slice(1, width), isBigEndian: true);
                        iterationGas += (nuint)VeryLowGasCost.GasCost;
                        break;
                    case Instruction.POP:
                        iterationGas += (nuint)BaseGasCost.GasCost;
                        break;
                    case Instruction.JUMP:
                        iterationGas += (nuint)(JumpGasCost.GasCost + JumpDestGasCost.GasCost);
                        return new UInt256(body.Slice(1, width), isBigEndian: true) == (ulong)destination;
                    default:
                        return false;
                }
                body = body[(width + 2)..];
            }
            return false;
        }

        /// <summary>MSTORE of a word that needs no new backing, growing the active memory over it when it has to.</summary>
        /// <remarks>
        /// A word inside the active, initialized memory is stored here, frameless; growing the memory, which calls out,
        /// runs <see cref="ExecuteMStoreGrowing"/>.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMStoreInsideBacking(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ref ulong offset = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if ((Unsafe.Add(ref offset, 1) | Unsafe.Add(ref offset, 2) | Unsafe.Add(ref offset, 3) | (offset >> 32)) == 0)
                {
                    ref byte destination = ref AlignedMemory(ref state).GetActiveInitializedRange(offset, EvmPooledMemory.WordSize);
                    if (!Unsafe.IsNullRef(ref destination))
                    {
                        StoreMemoryWord(ref destination, ref offset);
                        head -= 2;
                        sp = ref Moved(ref sp, -2);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }

                    if ((nint)gas >= 0)
                    {
                        nint growing = Entry(&ExecuteMStoreGrowing);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, growing);
                    }
                }

                gas += (nuint)VeryLowGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<MStoreOpcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary><see cref="ExecuteMStoreInsideBacking"/> where the word is outside the active or initialized memory.</summary>
        /// <remarks>
        /// The caller has checked the stack and offset and charged the base gas. If expansion cannot use the backing or
        /// costs more gas than remains, the shared handler receives its original gas and stack.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteMStoreGrowing(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            Debug.Assert(head > 1 && (nint)gas >= 0);
            ref ulong offset = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
            ref byte destination = ref AlignedMemory(ref state).TryPrepareWordOverwrite(offset, ref gas);
            if (!Unsafe.IsNullRef(ref destination))
            {
                StoreMemoryWord(ref destination, ref offset);
                head -= 2;
                sp = ref Moved(ref sp, -2);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            gas += (nuint)VeryLowGasCost.GasCost;
            nint shared = Entry(&ExecuteOpcode<MStoreOpcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>SLOAD under EIP-2929, with the key read from and the value written to its stack slot.</summary>
        /// <remarks>
        /// The shared handler builds the storage cell twice and saves every callee-saved register around it. Running out
        /// of gas leaves the chain here, since the cell is warm by then and the shared handler would charge it as warm.
        /// An empty stack runs the shared SLOAD handler instead, which faults on it, and so does an EIP-8360 TCREATE
        /// context, where SLOAD reads transient storage.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSLoad<TEip8038, Eip8360>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TEip8038 : struct, IEip8038Flag
            where Eip8360 : struct, IFlag
        {
            if (head > 0 && !(Eip8360.IsActive && state.Vm.VmState.IsTransientCreateContext))
            {
                VirtualMachine<TGasPolicy> vm = state.Vm;
                vm.MetricsCounters.IncrementSLoad();
                VmState<TGasPolicy> frame = vm.VmState;
                ref UInt256 slot = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                StorageCell storageCell = new(frame.Env.ExecutingAccount, in slot);
                // Warming before the charge is unobservable: running out of gas halts the frame, whose restore drops the cell again.
                ulong cost = frame.AccessTracker.WarmUp(in storageCell)
                    ? TEip8038.IsActive ? Eip8038Constants.ColdStorageAccess : GasCostOf.ColdSLoad
                    : GasCostOf.WarmStateRead;
                if (!Covers(gas, cost))
                    return ExitChain(ref state, 0, (nint)Unsafe.ByteOffset(ref code, ref ip) + 1, head - 1, EvmExceptionType.OutOfGas);

                gas -= (nuint)cost;
                vm.WorldState.Get(in storageCell, out slot);
                // Reloaded rather than held across the calls, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<SLoadOpcode<OffFlag, TEip8038, OnFlag, OffFlag, Eip8360>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>SSTORE under EIP-2200 and EIP-2929, with the key and value read in their stack slots.</summary>
        /// <remarks>
        /// The shared handler copies both words off the stack and reads the fork's costs through the spec on every write.
        /// The costs and refunds are those of <see cref="EvmInstructions.InstructionSStoreMetered{TGasPolicy, TTracingInst, TUseNetGasStipendFix, TEip8037, Eip8038, Eip2929, Eip8279}"/>
        /// for the same flags, with EIP-8037 following <typeparamref name="TEip8038"/> as the guest's fork range has it.
        /// A static frame, a short stack, gas at or below the stipend sentry and traced refunds, storage
        /// or accesses run the shared handler instead, which faults or reports as it does.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSStore<TEip8038>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TEip8038 : struct, IEip8038Flag
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            VmState<TGasPolicy> frame = vm.VmState;
            if (head >= 2 && Covers(gas, GasCostOf.CallStipend + 1) && !frame.IsStatic && !vm.IsTracingRefunds && !vm.IsTracingOpLevelStorage && !vm.IsTracingAccess)
            {
                vm.MetricsCounters.IncrementSStore();
                ref UInt256 key = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                ref UInt256 newValue = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 2));
                StorageCell storageCell = new(frame.Env.ExecutingAccount, in key);
                // Warming before the charge is unobservable: running out of gas halts the frame, whose restore drops the cell again.
                // EIP-8038 charges the warm access on SSTORE too, in place of the net-metered charge below.
                if (frame.AccessTracker.WarmUp(in storageCell)
                    ? !TryCharge(ref gas, TEip8038.IsActive ? Eip8038Constants.ColdStorageAccess : GasCostOf.ColdSLoad)
                    : TEip8038.IsActive && !TryCharge(ref gas, GasCostOf.WarmStateRead))
                    goto OutOfGas;

                IWorldState worldState = vm.WorldState;
                // The guest's own world state reads the value, the original and the write through one lookup of the slot.
                IGuestSlotStore? slots = vm.GuestSlots;
                int slot = 0;
                UInt256 currentValue, originalValue;
                if (slots is not null)
                {
                    slot = slots.ReadForStore(in storageCell, out currentValue, out originalValue);
                }
                else
                {
                    worldState.Get(in storageCell, out currentValue);
                    Unsafe.SkipInit(out originalValue);
                }

                if (currentValue == newValue)
                {
                    if (!TEip8038.IsActive && !TryCharge(ref gas, vm.Spec.GasCosts.NetMeteredSStoreCost)) goto OutOfGas;
                }
                else
                {
                    SpecGasCosts costs = vm.Spec.GasCosts;
                    long sClearRefund = (long)costs.SClearRefund;
                    if (slots is null) worldState.GetOriginal(in storageCell, out originalValue);
                    if (originalValue == currentValue)
                    {
                        if (currentValue.IsZero)
                        {
                            if (TEip8038.IsActive)
                            {
                                // EIP-8037 charges the slot's creation as state gas beside the EIP-8038 write, both through the policy.
                                ref TGasPolicy policy = ref state.Gas;
                                SetExecutionGas(ref policy, gas);
                                if (!TGasPolicy.TryConsumeStateAndExecutionGas(ref policy, TGasPolicy.GetStorageSetStateCost(), Eip8038Constants.StorageWrite))
                                {
                                    // A shortfall of state gas halts the frame with its execution gas as the policy left it.
                                    return ExitChain(ref state, GetExecutionGas(ref policy), (nint)Unsafe.ByteOffset(ref code, ref ip) + 1, head - 2, EvmExceptionType.OutOfGas);
                                }

                                gas = ChainGas(GetExecutionGas(ref policy));
                                if (vm.TxExecutionContext.FrameTxContext is { } chargeFrameCtx)
                                    chargeFrameCtx.RecordStateChargeOwner(in storageCell, chargeFrameCtx.CurrentFrameIndex);
                            }
                            else if (!TryCharge(ref gas, GasCostOf.SSet))
                            {
                                goto OutOfGas;
                            }
                        }
                        else
                        {
                            if (!TryCharge(ref gas, TEip8038.IsActive ? Eip8038Constants.StorageWrite : costs.SStoreResetCost)) goto OutOfGas;
                            if (newValue.IsZero) frame.Refund += sClearRefund;
                        }
                    }
                    else
                    {
                        if (!TEip8038.IsActive && !TryCharge(ref gas, costs.NetMeteredSStoreCost)) goto OutOfGas;
                        bool originalIsZero = originalValue.IsZero;
                        if (!originalIsZero)
                        {
                            if (currentValue.IsZero) frame.Refund -= sClearRefund;
                            if (newValue.IsZero) frame.Refund += sClearRefund;
                        }

                        if (originalValue == newValue)
                        {
                            if (TEip8038.IsActive)
                            {
                                // EIP-8038 refunds the first-change write; EIP-8037 also gives a freshly created slot its state gas back in-frame.
                                if (originalIsZero)
                                {
                                    long stateGasCost = TGasPolicy.GetStorageSetStateCost();
                                    FrameTxContext? reversalFrameCtx = vm.TxExecutionContext.FrameTxContext;
                                    if (reversalFrameCtx is not null
                                        && reversalFrameCtx.TryResolveStateChargeOwner(in storageCell, out int chargeOwner)
                                        && chargeOwner != reversalFrameCtx.CurrentFrameIndex)
                                    {
                                        reversalFrameCtx.ReduceFrameStateGas(chargeOwner, stateGasCost);
                                    }
                                    else
                                    {
                                        ref TGasPolicy policy = ref state.Gas;
                                        SetExecutionGas(ref policy, gas);
                                        vm.CreditStateGasRefund<OnFlag>(ref policy, stateGasCost);
                                        gas = ChainGas(GetExecutionGas(ref policy));
                                    }
                                }

                                frame.Refund += (long)Eip8038Constants.StorageWrite;
                            }
                            else
                            {
                                frame.Refund += (long)costs.RefundFromReversal(originalIsZero);
                            }
                        }
                    }

                    if (slots is not null) slots.WriteAt(slot, in storageCell, in currentValue, in newValue);
                    else worldState.Set(in storageCell, in newValue, in currentValue);
                    if (newValue.IsZero) vm.MetricsCounters.IncrementStorageDeleted();
                }

                head -= 2;
                // Reloaded rather than held across the calls, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);

            OutOfGas:
                return ExitChain(ref state, 0, (nint)Unsafe.ByteOffset(ref code, ref ip) + 1, head - 2, EvmExceptionType.OutOfGas);
            }

            nint shared = Entry(&ExecuteOpcode<SStoreMeteredOpcode<OffFlag, OnFlag, TEip8038, TEip8038, OnFlag, OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>TLOAD, with the key read from and the value written to its stack slot.</summary>
        /// <remarks>
        /// The shared handler builds the storage cell twice and saves every callee-saved register around the world-state
        /// call. A short stack or gas runs the shared TLOAD handler instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteTLoad(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && TryCharge(ref gas, TLoadGasCost.GasCost))
            {
                VirtualMachine<TGasPolicy> vm = state.Vm;
                ref UInt256 slot = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                IGuestSlotStore? slots = vm.GuestSlots;
                if (slots is not null)
                {
                    slots.ReadTransient(vm.VmState.Env.ExecutingAccount, in slot, out slot);
                }
                else
                {
                    StorageCell storageCell = new(vm.VmState.Env.ExecutingAccount, in slot);
                    vm.WorldState.GetTransientState(in storageCell, out slot);
                }
                // Reloaded rather than held across the call, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<TLoadOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>TSTORE outside a static call, with the key and the value read from their stack slots.</summary>
        /// <remarks>
        /// The shared handler copies both words out and saves every callee-saved register around the world-state call. A
        /// static call or a short stack or gas runs the shared TSTORE handler instead, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteTStore(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            VirtualMachine<TGasPolicy> vm = state.Vm;
            VmState<TGasPolicy> frame = vm.VmState;
            if (head > 1 && !frame.IsStatic && TryCharge(ref gas, TStoreGasCost.GasCost))
            {
                ref UInt256 key = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                StorageCell storageCell = new(frame.Env.ExecutingAccount, in key);
                vm.WorldState.SetTransientState(in storageCell, in Unsafe.Subtract(ref key, 1));
                // Reloaded rather than held across the call, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                head -= 2;
                sp = ref SlotAt(ref stack.Bottom, head);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<TStoreOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>CALL or CALLCODE without value, STATICCALL or DELEGATECALL, with the operands read in their stack slots.</summary>
        /// <remarks>
        /// The shared handler copies its six or seven operands off the stack and keeps them in stack slots across
        /// its calls. The charges, the state reads and their order are those of
        /// <see cref="EvmInstructions.InstructionCall{TGasPolicy, TOpCall, TTracingInst, TEip8037, TEip7708, TSpec}"/>
        /// without a value transfer, which charges no value or new-account cost. Running out of gas leaves the chain
        /// here, since the target is warm by then and the shared handler would charge it as warm. A CALL or CALLCODE
        /// with value, a short stack and traced actions run the shared handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteCall<TOpCall, TEip8037, TEip7708, TSpec>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TOpCall : struct, EvmInstructions.IOpCall
            where TEip8037 : struct, IFlag
            where TEip7708 : struct, IFlag
            where TSpec : struct, EvmInstructions.ICallSpec
        {
            bool hasValue = TOpCall.ExecutionType == ExecutionType.CALL || TOpCall.ExecutionType == ExecutionType.CALLCODE;
            nint inputs = hasValue ? 7 : 6;
            VirtualMachine<TGasPolicy> vm = state.Vm;
            if (head >= inputs && (nint)gas >= 0 && !vm.IsTracingActions && !TSpec.IsEip8279Enabled
                && (!hasValue || Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 3)).IsZero))
            {
                vm.MetricsCounters.IncrementCalls();
                ref UInt256 gasLimit = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 1));
                ref UInt256 dataOffset = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, inputs - 3));
                ref UInt256 dataLength = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, inputs - 2));
                ref UInt256 outputOffset = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, inputs - 1));
                ref UInt256 outputLength = ref Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, inputs));
                Address codeSource = vm.AddressCache.GetOrCreate(in Unsafe.As<byte, UInt256>(ref SlotBelow(ref sp, 2)));
                VmState<TGasPolicy> frame = vm.VmState;
                ExecutionEnvironment env = frame.Env;
                IReleaseSpec spec = vm.Spec;
                ref TGasPolicy policy = ref state.Gas;
                SetExecutionGas(ref policy, gas);
                ref EvmPooledMemory memory = ref AlignedMemory(ref state);
                if (!TGasPolicy.UpdateMemoryCost(ref policy, in dataOffset, in dataLength, ref memory) ||
                    !TGasPolicy.UpdateMemoryCost(ref policy, in outputOffset, in outputLength, ref memory) ||
                    !TSpec.TryConsumeAccountAccessGas(ref policy, spec, in frame.AccessTracker, codeSource))
                    goto OutOfGas;

                ICodeInfoRepository codeInfoRepository = vm.CodeInfoRepository;
                CodeInfo codeInfo = ProtocolVerifiers.IsActive(codeSource, spec)
                    ? ProtocolVerifiers.GetHaltingCode(codeSource, vm.WorldState, out Address? delegated)
                    : codeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation: false, spec, out delegated);
                if (delegated is not null)
                {
                    if (!TSpec.TryConsumeAccountAccessGas(ref policy, spec, in frame.AccessTracker, delegated))
                        goto OutOfGas;

                    vm.WorldState.AddAccountRead(delegated);
                    codeInfo = codeInfoRepository.GetDelegatedCodeInfo(delegated, spec);
                }

                if (!TSpec.TryReserveChildGas(ref policy, in gasLimit, spec, out ulong childGas))
                    goto OutOfGas;

                UInt256 callValue = TOpCall.ExecutionType == ExecutionType.DELEGATECALL ? env.Value : default;
                Address caller = TOpCall.ExecutionType == ExecutionType.DELEGATECALL ? env.Caller : env.ExecutingAccount;
                Address target = TOpCall.ExecutionType == ExecutionType.DELEGATECALL || TOpCall.ExecutionType == ExecutionType.CALLCODE ? env.ExecutingAccount : codeSource;
                head -= inputs;
                // The status takes the slot of the deepest operand, the output length.
                ref ulong status = ref Unsafe.As<UInt256, ulong>(ref outputLength);
                if (env.CallDepth >= VirtualMachineStatics.MaxCallDepth)
                {
                    vm.ReturnDataBuffer = default;
                    SetWord(ref status, 0);
                    TGasPolicy.UpdateGasUp(ref policy, childGas);
                    head++;
                    goto Dispatch;
                }

                if (codeInfo.IsEmpty)
                {
                    vm.ReturnDataBuffer = default;
                    SetWord(ref status, 1);
                    TGasPolicy.UpdateGasUp(ref policy, childGas);
                    if (caller != target)
                        vm.WorldState.AddToBalanceAndCreateIfNotEmpty(target, TOpCall.ExecutionType, in callValue, spec);
                    vm.MetricsCounters.IncrementEmptyCalls();
                    head++;
                    goto Dispatch;
                }

                // CALL and CALLCODE reach here without value.
                if (codeInfo.Precompile is { } precompile &&
                    (TOpCall.ExecutionType == ExecutionType.DELEGATECALL || TOpCall.ExecutionType == ExecutionType.CALLCODE
                        ? vm.TryRunPrecompileInCaller<OnFlag>(precompile, target, ref policy, childGas, in dataOffset, in dataLength, in outputOffset, in outputLength, out bool succeeded)
                        : vm.TryRunPrecompileInCaller<OffFlag>(precompile, target, ref policy, childGas, in dataOffset, in dataLength, in outputOffset, in outputLength, out succeeded)))
                {
                    SetWord(ref status, succeeded ? 1UL : 0UL);
                    head++;
                    goto Dispatch;
                }

                stack.Head = head;
                EvmExceptionType result = EvmInstructions.CreateFullCallFrame<TGasPolicy, TOpCall, OffFlag, OffFlag>(
                    vm, ref stack, ref policy, in dataOffset, dataLength, outputOffset, outputLength, codeInfo, target, caller,
                    codeSource, env, in callValue, childGas, newAccountCharged: false);
                if (result == EvmExceptionType.Suspend)
                    vm.TryRunStagedFrameNested(ref stack, out result);
                head = stack.Head;
                if (result != EvmExceptionType.None)
                    return ExitChain(ref state, GetExecutionGas(ref policy), (nint)Unsafe.ByteOffset(ref stack.Code, ref ip) + 1, head, result);

            Dispatch:
                gas = ChainGas(GetExecutionGas(ref policy));
                // Reloaded rather than held across the calls, where each would take a callee-saved register.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                sp = ref SlotAt(ref stack.Bottom, head);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);

            OutOfGas:
                return ExitChain(ref state, 0, (nint)Unsafe.ByteOffset(ref stack.Code, ref ip) + 1, head - inputs, EvmExceptionType.OutOfGas);
            }

            nint shared = Entry(&ExecuteOpcode<CallOpcode<TOpCall, OffFlag, TEip8037, TEip7708, TSpec>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>
        /// CALLDATACOPY, CODECOPY or RETURNDATACOPY, as <typeparamref name="TSource"/> sources it, into memory already written,
        /// with no call: bytes the source holds in full; an empty copy charges its base cost alone.
        /// </summary>
        /// <remarks>
        /// With no call on its path, the handler saves no return address and reloads no dispatch register. Every copy past a
        /// zero-extending source runs <see cref="ExecuteDataCopyPastSource{TSource}"/>. Every other case runs
        /// <see cref="ExecuteDataCopy{TSource}"/>, which also zero-fills, expands memory and falls back to the shared handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDataCopyIntoWritten<TSource>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TSource : struct, ICopySource
        {
            if (head > 2)
            {
                // Every limb is read off the one reference: a reference for each word would hold a register each.
                ref ulong length = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 3));
                ulong above = Unsafe.Add(ref length, 1) | Unsafe.Add(ref length, 2) | Unsafe.Add(ref length, 3) |
                    Unsafe.Add(ref length, LimbsPerWord + 1) | Unsafe.Add(ref length, LimbsPerWord + 2) | Unsafe.Add(ref length, LimbsPerWord + 3) |
                    Unsafe.Add(ref length, 2 * LimbsPerWord + 1) | Unsafe.Add(ref length, 2 * LimbsPerWord + 2) | Unsafe.Add(ref length, 2 * LimbsPerWord + 3);
                ulong size = length;
                ulong from = Unsafe.Add(ref length, LimbsPerWord);
                ulong target = Unsafe.Add(ref length, 2 * LimbsPerWord);
                if ((above | ((size | from | target) >> 32)) == 0)
                {
                    // Each value is read where it is used and not held: the source's length for the test, the range, then
                    // the cost for the charge and the source's bytes for the copy. Held together they take callee-saved
                    // registers, which every copy then saves and restores.
                    if (from + size <= (ulong)TSource.Read(ref stack, ref state).Length)
                    {
                        ref byte range = ref size == 0 ? ref Unsafe.NullRef<byte>() : ref AlignedMemory(ref state).TryGetWrittenRange(target, size);
                        if (size == 0 || !Unsafe.IsNullRef(ref range))
                        {
                            ulong cost = VeryLowGasCost.GasCost + GasCostOf.Memory * ((size + (EvmStack.WordSize - 1)) >> 5);
                            if (Covers(gas, cost))
                            {
                                gas -= (nuint)cost;
                                if (size != 0)
                                    CopyFromSource<TSource>(ref range, TSource.Read(ref stack, ref state), from, (uint)size);

                                head -= 3;
                                sp = ref Moved(ref sp, -3);
                                ip = ref Unsafe.Add(ref ip, 1);
                                nint next = NextHandler(handlers, ref ip);
                                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                            }
                        }
                    }
                    else if (TSource.ZeroExtends && !EvmPooledMemory.IsSwizzled)
                    {
                        // Past a zero-extending source: the handler of those copies takes it, with the registers it needs.
                        nint pastSource = Entry(&ExecuteDataCopyPastSource<TSource>);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, pastSource);
                    }
                }
            }

            nint general = Entry(&ExecuteDataCopy<TSource>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, general);
        }

        /// <summary>
        /// CALLDATACOPY or CODECOPY, as <typeparamref name="TSource"/> sources it, of bytes that run past the source into
        /// memory already written: the bytes the source holds, then zeros.
        /// </summary>
        /// <remarks>
        /// Entered from <see cref="ExecuteDataCopyIntoWritten{TSource}"/> alone, which has checked the stack holds the three
        /// operands, each below 2^32, and that the copy runs past the source. A copy of a word or more with at most a word of
        /// zeros clears its last word and copies the bytes the source holds over it. Kept apart from
        /// <see cref="ExecuteDataCopyIntoWritten{TSource}"/>, where its registers would cost every copy the source holds.
        /// Every other case runs <see cref="ExecuteDataCopy{TSource}"/>.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDataCopyPastSource<TSource>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TSource : struct, ICopySource
        {
            ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
            ulong size = Unsafe.Subtract(ref destination, 2 * LimbsPerWord);
            ulong from = Unsafe.Subtract(ref destination, LimbsPerWord);
            ulong target = destination;
            ReadOnlySpan<byte> source = TSource.Read(ref stack, ref state);
            ulong cost = VeryLowGasCost.GasCost + GasCostOf.Memory * ((size + (EvmStack.WordSize - 1)) >> 5);
            if (size == 0 && Covers(gas, cost))
            {
                gas -= (nuint)cost;
                goto Dispatch;
            }

            ref byte range = ref size != 0 && Covers(gas, cost) ? ref AlignedMemory(ref state).TryGetWrittenRange(target, size) : ref Unsafe.NullRef<byte>();
            if (!Unsafe.IsNullRef(ref range))
            {
                gas -= (nuint)cost;
                uint copied = from < (ulong)source.Length ? (uint)Math.Min(size, (ulong)source.Length - from) : 0;
                uint zeros = (uint)size - copied;
                if (size >= EvmStack.WordSize && zeros <= EvmStack.WordSize)
                {
                    // A copy of a word or more that ends at most a word past the source, as a moving offset reads the
                    // end of the input: its last word is cleared and the bytes the source holds go over it.
                    ClearLastWord(ref range, size);
                    if (copied != 0)
                        CopyFromSource<TSource>(ref range, source, from, copied);
                }
                else
                {
                    if (copied != 0)
                        CopyFromSource<TSource>(ref range, source, from, copied);
                    Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref range, copied), 0, zeros);
                    // Reloaded rather than held across the call, where each would take a callee-saved register.
                    handlers = state.OpcodeHandlers;
                    code = ref stack.Code;
                    sp = ref SlotAt(ref stack.Bottom, head);
                }

                goto Dispatch;
            }

            nint general = Entry(&ExecuteDataCopy<TSource>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, general);

        Dispatch:
            head -= 3;
            sp = ref Moved(ref sp, -3);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>
        /// CALLDATACOPY, CODECOPY or RETURNDATACOPY, as <typeparamref name="TSource"/> sources it, into a range that needs no new
        /// backing and leaves a gap of at most two words below it.
        /// </summary>
        /// <remarks>
        /// The shared handlers copy the three operands out of the stack and charge through 256-bit helpers. Every other
        /// case - short gas or stack, a length or destination of 2^32 or more, a range the backing cannot hold, or a
        /// return-data read past its end - runs the shared handler instead, which charges and faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDataCopy<TSource>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TSource : struct, ICopySource
        {
            if (head > 2)
            {
                // The destination is the top word, the source offset the one below it and the length the third.
                ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                ref ulong offset = ref Unsafe.Subtract(ref destination, LimbsPerWord);
                ref ulong length = ref Unsafe.Subtract(ref destination, 2 * LimbsPerWord);
                ulong size = length;
                ulong cost = VeryLowGasCost.GasCost + GasCostOf.Memory * ((size + (EvmStack.WordSize - 1)) >> 5);
                if ((Unsafe.Add(ref length, 1) | Unsafe.Add(ref length, 2) | Unsafe.Add(ref length, 3) | (size >> 32)) == 0 && Covers(gas, cost))
                {
                    ReadOnlySpan<byte> source = TSource.Read(ref stack, ref state);
                    ulong from = offset;
                    // From 2^32 the offset lies past any source, which only a zero-extending one reads.
                    bool offsetFits = (Unsafe.Add(ref offset, 1) | Unsafe.Add(ref offset, 2) | Unsafe.Add(ref offset, 3) | (from >> 32)) == 0;
                    bool inSource = offsetFits && from < (ulong)source.Length;
                    if (TSource.ZeroExtends || (offsetFits && from + size <= (ulong)source.Length))
                    {
                        if (size == 0)
                        {
                            gas -= (nuint)cost;
                            goto Dispatch;
                        }

                        ulong target = destination;
                        if ((Unsafe.Add(ref destination, 1) | Unsafe.Add(ref destination, 2) | Unsafe.Add(ref destination, 3) | (target >> 32)) == 0)
                        {
                            gas -= (nuint)cost;
                            ref EvmPooledMemory memory = ref AlignedMemory(ref state);
                            ref byte written = ref memory.TryGetWrittenRange(target, size);
                            ref byte range = ref Unsafe.IsNullRef(ref written) ? ref memory.TryPrepareRangeOverwrite(target, size, ref gas) : ref written;
                            if (!Unsafe.IsNullRef(ref range))
                            {
                                uint copied = 0;
                                if (inSource)
                                {
                                    copied = (uint)Math.Min(size, (ulong)source.Length - from);
                                    CopyFromSource<TSource>(ref range, source, from, copied);
                                }

                                if (copied < size)
                                {
                                    if (EvmPooledMemory.IsSwizzled)
                                        SwizzledMemory.Clear(ref Unsafe.Add(ref range, copied), (nint)((uint)size - copied));
                                    else
                                        Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref range, copied), 0, (uint)size - copied);
                                }
                                // Reloaded rather than held across the calls, where each would take a callee-saved register.
                                handlers = state.OpcodeHandlers;
                                code = ref stack.Code;
                                sp = ref SlotAt(ref stack.Bottom, head);
                                goto Dispatch;
                            }

                            gas += (nuint)cost;
                        }
                    }
                }
            }

            nint shared = TSource.SharedHandler;
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);

        Dispatch:
            head -= 3;
            sp = ref Moved(ref sp, -3);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>Zeroes the last 32 of the <paramref name="size"/> bytes at <paramref name="range"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ClearLastWord(ref byte range, ulong size) =>
            MemoryMarshal.CreateSpan(ref Unsafe.Add(ref range, (nint)(size - EvmStack.WordSize)), EvmStack.WordSize).Clear();

        /// <summary>
        /// Copies <paramref name="length"/> bytes of <paramref name="source"/> from <paramref name="from"/> into memory at
        /// <paramref name="range"/>, in the memory layout.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CopyFromSource<TSource>(ref byte range, ReadOnlySpan<byte> source, ulong from, uint length)
            where TSource : struct, ICopySource
        {
            if (TSource.InMemoryLayout)
                SwizzledMemory.Copy(ref range, ref Unsafe.Add(ref MemoryMarshal.GetReference(source), (nint)from), (nint)length);
            else if (EvmPooledMemory.IsSwizzled)
                SwizzledMemory.Write(ref range, source.Slice((int)from, (int)length));
            else
                // Every caller has checked that the source holds the bytes and the range takes them.
                Bytes.Memmove(Unsafe.AsPointer(ref range), Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetReference(source), (nint)from)), length);
        }

        /// <summary>The bytes a copy to memory reads, as <see cref="ExecuteDataCopy{TSource}"/> runs it.</summary>
        internal interface ICopySource
        {
            /// <summary>The shared handler of the opcode, which handles every case that faults.</summary>
            static abstract nint SharedHandler { get; }

            /// <summary>Whether a read past the end of the source reads zeros rather than faulting.</summary>
            static abstract bool ZeroExtends { get; }

            /// <summary>Whether the source's bytes are laid out as memory is rather than in natural order (see
            /// <see cref="EvmPooledMemory.LoadInputAfterGas"/>).</summary>
            static abstract bool InMemoryLayout { get; }

            /// <summary>The source's bytes.</summary>
            static abstract ReadOnlySpan<byte> Read(ref EvmStack stack, ref DispatchState state);
        }

        /// <summary>CALLDATACOPY: the input data, zero-extended.</summary>
        internal readonly struct CallDataSource : ICopySource
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<CallDataCopyOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            public static bool ZeroExtends => true;

            public static bool InMemoryLayout => EvmPooledMemory.IsSwizzled;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ReadOnlySpan<byte> Read(ref EvmStack stack, ref DispatchState state) =>
                MemoryMarshal.CreateReadOnlySpan(in stack.InputData, (int)stack.InputDataLength);
        }

        /// <summary>CODECOPY: the running code, zero-extended.</summary>
        internal readonly struct CodeSource : ICopySource
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<CodeCopyOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            public static bool ZeroExtends => true;

            public static bool InMemoryLayout => false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ReadOnlySpan<byte> Read(ref EvmStack stack, ref DispatchState state) =>
                MemoryMarshal.CreateReadOnlySpan(ref stack.Code, (int)stack.CodeLength);
        }

        /// <summary>RETURNDATACOPY: the last call's return data, which a read past its end faults on (EIP-211).</summary>
        internal readonly struct ReturnDataSource : ICopySource
        {
            public static nint SharedHandler =>
                Entry(&ExecuteOpcode<ReturnDataCopyOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);

            public static bool ZeroExtends => false;

            public static bool InMemoryLayout => false;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public static ReadOnlySpan<byte> Read(ref EvmStack stack, ref DispatchState state) => state.Vm.ReturnDataBuffer.Span;
        }

        /// <summary>MSTORE8 of a byte inside the active, initialized memory.</summary>
        /// <remarks>
        /// Every other case - short gas or stack, a byte that grows memory or lies past the initialized memory, an offset
        /// of 2^32 or more - runs the shared MSTORE8 handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMStore8InsideActiveMemory(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ref ulong offset = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if ((Unsafe.Add(ref offset, 1) | Unsafe.Add(ref offset, 2) | Unsafe.Add(ref offset, 3) | (offset >> 32)) == 0)
                {
                    ref byte destination = ref AlignedMemory(ref state).GetActiveInitializedRange(offset, 1);
                    if (!Unsafe.IsNullRef(ref destination))
                    {
                        // The value is the word below the offset, whose low byte comes first in limb layout.
                        (EvmPooledMemory.IsSwizzled ? ref SwizzledMemory.ByteAt(ref destination) : ref destination) =
                            (byte)Unsafe.Add(ref offset, -LimbsPerWord);
                        head -= 2;
                        sp = ref Moved(ref sp, -2);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }
                }

                gas += (nuint)VeryLowGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<MStore8Opcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>MLOAD of a word inside the active, initialized memory.</summary>
        /// <remarks>
        /// Every other case - short gas or stack, a word that grows memory or lies past the initialized memory, an offset
        /// of 2^32 or more - runs the shared MLOAD handler instead. Loads rarely grow memory, and charging an expansion
        /// here would keep enough values live to take callee-saved registers on every load.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMLoadFromActiveMemory(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ref ulong slot = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                if ((Unsafe.Add(ref slot, 1) | Unsafe.Add(ref slot, 2) | Unsafe.Add(ref slot, 3) | (slot >> 32)) == 0)
                {
                    ref byte source = ref AlignedMemory(ref state).GetActiveInitializedRange(slot, EvmPooledMemory.WordSize);
                    if (!Unsafe.IsNullRef(ref source))
                    {
                        // Memory holds the word big-endian; the slot takes it in limb layout, over the offset it held.
                        LoadMemoryWord(ref slot, ref source);
                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }
                }

                gas += (nuint)VeryLowGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<MLoadOpcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>CALLDATALOAD of a word that lies wholly inside the input data.</summary>
        /// <remarks>
        /// Every other case - short gas or stack, a word that runs past the end of the input data - runs the shared
        /// CALLDATALOAD handler instead, which zero-pads it. That handler calls out for the padding, and so saves the
        /// callee-saved registers on every load.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteCallDataLoadOfWholeWord(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 0 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ref ulong slot = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                ulong offset = slot;
                // Below 2^32 the offset cannot overflow when the word is added to it.
                // A 32-bit guest compares in native words, which the input's length fits; the last test keeps the end from wrapping.
                if ((Unsafe.Add(ref slot, 1) | Unsafe.Add(ref slot, 2) | Unsafe.Add(ref slot, 3) | (offset >> 32)) == 0 &&
                    (IntPtr.Size == sizeof(uint)
                        ? (nuint)offset + EvmStack.WordSize <= (nuint)AlignedStack(ref stack).InputDataLength && (nuint)offset <= uint.MaxValue - EvmStack.WordSize
                        : offset + EvmStack.WordSize <= (ulong)AlignedStack(ref stack).InputDataLength))
                {
                    // The input holds the word as memory does; the slot takes it in limb layout, over the offset it held.
                    ref byte source = ref Unsafe.Add(ref Unsafe.AsRef(in AlignedStack(ref stack).InputData), (nint)offset);
                    LoadMemoryWord(ref slot, ref source);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)VeryLowGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<CallDataLoadOpcode<OffFlag, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>KECCAK256 of an empty range or of a range inside the active, initialized memory.</summary>
        /// <remarks>
        /// Every other case - short gas or stack, a non-empty range that grows memory or lies past the initialized memory,
        /// or has an offset or length of 2^32 or more - runs the shared KECCAK256 handler instead. Hashing takes a call
        /// either way, but this handler holds only five values across it, where the shared one saves every callee-saved
        /// register.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteKeccak256OfActiveMemory(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1)
            {
                ref ulong offsetLimbs = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                ref ulong lengthLimbs = ref Unsafe.Subtract(ref offsetLimbs, EvmStack.WordSize / sizeof(ulong));
                ulong offset = offsetLimbs;
                ulong length = lengthLimbs;
                // Below 2^32 neither the word count nor the end of the range can overflow.
                if ((Unsafe.Add(ref offsetLimbs, 1) | Unsafe.Add(ref offsetLimbs, 2) | Unsafe.Add(ref offsetLimbs, 3) |
                     Unsafe.Add(ref lengthLimbs, 1) | Unsafe.Add(ref lengthLimbs, 2) | Unsafe.Add(ref lengthLimbs, 3) |
                     ((offset | length) >> 32)) == 0)
                {
                    ulong cost = GasCostOf.Sha3 + GasCostOf.Sha3Word * ((length + (EvmStack.WordSize - 1)) >> 5);
                    ref byte data = ref AlignedMemory(ref state).GetActiveInitializedRange(offset, length);
                    if (Covers(gas, cost) && !Unsafe.IsNullRef(ref data))
                    {
                        gas -= (nuint)cost;
                        head--;
                        // The memo keys on the bytes as memory holds them, which in swizzled memory name the input only
                        // from a group boundary.
                        ulong* entry = (!EvmPooledMemory.IsSwizzled || (offset & (sizeof(uint) - 1)) == 0)
                            ? WordKeccakMemoEntryFor(ref data, length)
                            : null;
                        if (entry is not null)
                        {
                            if (TryReadWordKeccakMemo(entry, ref data, length, ref lengthLimbs))
                            {
                                sp = ref Moved(ref sp, -1);
                                ip = ref Unsafe.Add(ref ip, 1);
                                nint memoized = NextHandler(handlers, ref ip);
                                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, memoized);
                            }

                            // The input goes in now, while it is at hand; the length that makes the entry valid goes in with the digest.
                            ref ulong key = ref Unsafe.As<byte, ulong>(ref data);
                            entry[12] = 0;
                            if (ZiskFlag.IsActive)
                            {
                                Unsafe.CopyBlock(entry, Unsafe.AsPointer(ref key), (uint)length);
                            }
                            else
                            {
                                entry[0] = key;
                                entry[1] = Unsafe.Add(ref key, 1);
                                entry[2] = Unsafe.Add(ref key, 2);
                                entry[3] = Unsafe.Add(ref key, 3);
                                if (length == 64)
                                {
                                    entry[4] = Unsafe.Add(ref key, 4);
                                    entry[5] = Unsafe.Add(ref key, 5);
                                    entry[6] = Unsafe.Add(ref key, 6);
                                    entry[7] = Unsafe.Add(ref key, 7);
                                }
                            }
                        }

                        // Tested past the memo, which no empty range hits, and beside the call every other range takes.
                        if (length == 0)
                        {
                            WriteEmptyKeccak(ref lengthLimbs);
                            sp = ref Moved(ref sp, -1);
                            ip = ref Unsafe.Add(ref ip, 1);
                            nint emptyInside = NextHandler(handlers, ref ip);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, emptyInside);
                        }

                        // On ZisK, a pair of words that has a memo entry skips the shared cache.
                        if (ZiskFlag.IsActive && length == 64 && entry is not null)
                            Accelerators.ZiskKeccak256((byte*)Unsafe.AsPointer(ref data), (nuint)length, (byte*)Unsafe.AsPointer(ref lengthLimbs));
                        else if (!EvmPooledMemory.IsSwizzled)
                            KeccakCache.ComputeTo(MemoryMarshal.CreateReadOnlySpan(ref data, (int)length), out Unsafe.As<ulong, ValueHash256>(ref lengthLimbs));
                        else if ((offset & (sizeof(uint) - 1)) == 0)
                            Accelerators.AirbenderKeccak256LaidOut((byte*)Unsafe.AsPointer(ref data), (nuint)length, (byte*)Unsafe.AsPointer(ref lengthLimbs));
                        else
                            SwizzledMemory.ComputeHash(ref data, (int)length, out Unsafe.As<ulong, ValueHash256>(ref lengthLimbs));
                        // Reloaded rather than held across the call, where each would take a callee-saved register.
                        handlers = state.OpcodeHandlers;
                        code = ref stack.Code;
                        sp = ref SlotAt(ref stack.Bottom, head);
                        // The hash lands big-endian over the length; the slot holds it in limb layout.
                        ref ulong hash = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                        // Loaded once: through Bswap64 the JIT reloads a mask for each word.
                        ZkEvmBitOperations.LoadSwapMasks(out ulong m8, out ulong m16);
                        ulong limb3 = ZkEvmBitOperations.Swap(hash, m8, m16);
                        ulong limb2 = ZkEvmBitOperations.Swap(Unsafe.Add(ref hash, 1), m8, m16);
                        ulong limb1 = ZkEvmBitOperations.Swap(Unsafe.Add(ref hash, 2), m8, m16);
                        ulong limb0 = ZkEvmBitOperations.Swap(Unsafe.Add(ref hash, 3), m8, m16);
                        hash = limb0;
                        Unsafe.Add(ref hash, 1) = limb1;
                        Unsafe.Add(ref hash, 2) = limb2;
                        Unsafe.Add(ref hash, 3) = limb3;
                        if (entry is not null)
                        {
                            entry[8] = limb0;
                            entry[9] = limb1;
                            entry[10] = limb2;
                            entry[11] = limb3;
                            entry[12] = length;
                        }

                        ip = ref Unsafe.Add(ref ip, 1);
                        nint next = NextHandler(handlers, ref ip);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                    }
                }

                // An empty range touches no memory, so its offset may lie past it or past 2^32. Checked only here to keep
                // the common case unchanged; an empty range inside the memory takes the digest above.
                if ((length | Unsafe.Add(ref lengthLimbs, 1) | Unsafe.Add(ref lengthLimbs, 2) | Unsafe.Add(ref lengthLimbs, 3)) == 0 &&
                    Covers(gas, GasCostOf.Sha3))
                {
                    gas -= (nuint)GasCostOf.Sha3;
                    head--;
                    WriteEmptyKeccak(ref lengthLimbs);
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint empty = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, empty);
                }
            }

            nint shared = Entry(&ExecuteOpcode<KeccakOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>The limbs of <see cref="ValueKeccak.OfAnEmptyString"/>, least significant first.</summary>
        private const ulong EmptyKeccakLimb0 = 0x7bfad8045d85a470;
        private const ulong EmptyKeccakLimb1 = 0xe500b653ca82273b;
        private const ulong EmptyKeccakLimb2 = 0x927e7db2dcc703c0;
        private const ulong EmptyKeccakLimb3 = 0xc5d2460186f7233c;

        /// <summary>Writes the digest of the empty input to the stack slot at <paramref name="limbs"/>, in limb layout.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteEmptyKeccak(ref ulong limbs)
        {
            limbs = EmptyKeccakLimb0;
            Unsafe.Add(ref limbs, 1) = EmptyKeccakLimb1;
            Unsafe.Add(ref limbs, 2) = EmptyKeccakLimb2;
            Unsafe.Add(ref limbs, 3) = EmptyKeccakLimb3;
        }

        /// <summary>The bits of the index of an entry of <see cref="s_wordKeccakMemo"/>.</summary>
        /// <remarks>
        /// A loop that hashes more distinct words than the memo holds runs a permutation for each, which in a zkVM guest
        /// costs far more than the memory a memo entry touches, so there the memo has 2^19 entries (64 MiB, touched only
        /// as entries are written); where touched memory is charged, a real block pays a little for it. A build for no
        /// zkVM, as the tests on the host are, keeps 2^12.
        /// </remarks>
        private static int WordKeccakMemoBits
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => ZiskFlag.IsActive || Sp1Flag.IsActive || AirbenderFlag.IsActive || OpenVmFlag.IsActive ? 19 : 12;
        }

        /// <summary>The longs of an entry of <see cref="s_wordKeccakMemo"/>: the input, at most 64 bytes, its digest in limb layout, and its length.</summary>
        private const int WordKeccakMemoEntryLongs = 16;

        /// <summary>
        /// The digests of 32- and 64-byte KECCAK256 inputs, keyed by the input, held in the limb layout of the stack slot they
        /// land in; a length of zero marks an empty entry.
        /// </summary>
        /// <remarks>
        /// Contracts hash the same storage keys - a mapping's key and slot, an array's slot - again and again. Finding the
        /// digest here takes a mix of four input words, a compare of the input and a copy, where the general memo also
        /// reverses the digest's bytes for the slot on every hit.
        /// </remarks>
        private static ulong* s_wordKeccakMemo;

        /// <summary>
        /// The entry of <see cref="s_wordKeccakMemo"/> that holds the digest of the <paramref name="length"/> bytes at
        /// <paramref name="data"/>, or null for an input the memo does not take.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong* WordKeccakMemoEntryFor(ref byte data, ulong length)
        {
            if ((length != 32 && length != 64) || ((nuint)Unsafe.AsPointer(ref data) & (nuint)(sizeof(ulong) - 1)) != 0)
                return null;

            ulong* memo = s_wordKeccakMemo;
            if (memo is null)
                memo = AllocateWordKeccakMemo();
            return WordKeccakMemoEntry(memo, ref Unsafe.As<byte, ulong>(ref data), length);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ulong* AllocateWordKeccakMemo() =>
            s_wordKeccakMemo = (ulong*)NativeMemory.AllocZeroed((nuint)((1 << WordKeccakMemoBits) * WordKeccakMemoEntryLongs * sizeof(ulong)));

        /// <summary>Copies the digest <paramref name="entry"/> holds for the <paramref name="length"/> bytes at <paramref name="data"/> to <paramref name="slot"/> when it holds one.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadWordKeccakMemo(ulong* entry, ref byte data, ulong length, ref ulong slot)
        {
            ref ulong key = ref Unsafe.As<byte, ulong>(ref data);
            if (entry[12] != length) return false;
            if (ZiskFlag.IsActive)
            {
                void* input = Unsafe.AsPointer(ref key);
                bool matches = length == 64
                    ? new ReadOnlySpan<byte>(entry, 64).SequenceEqual(new ReadOnlySpan<byte>(input, 64))
                    : ZiskArithmetic.AreEqualWords(entry, (ulong*)input);
                if (!matches)
                    return false;

                Unsafe.CopyBlock(Unsafe.AsPointer(ref slot), entry + 8, EvmStack.WordSize);
                return true;
            }

            ulong difference = (entry[0] ^ key) | (entry[1] ^ Unsafe.Add(ref key, 1)) | (entry[2] ^ Unsafe.Add(ref key, 2)) | (entry[3] ^ Unsafe.Add(ref key, 3));
            if (length == 64)
                difference |= (entry[4] ^ Unsafe.Add(ref key, 4)) | (entry[5] ^ Unsafe.Add(ref key, 5)) | (entry[6] ^ Unsafe.Add(ref key, 6)) | (entry[7] ^ Unsafe.Add(ref key, 7));
            if (difference != 0) return false;

            slot = entry[8];
            Unsafe.Add(ref slot, 1) = entry[9];
            Unsafe.Add(ref slot, 2) = entry[10];
            Unsafe.Add(ref slot, 3) = entry[11];
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong* WordKeccakMemoEntry(ulong* memo, ref ulong key, ulong length)
        {
            // A mapping key and its slot are big-endian words. Small integers differ in their low limbs.
            // Small integer and address keys spread; left-aligned bytesN keys share entries. A hit compares the full key.
            ulong mix = length == 64
                ? Unsafe.Add(ref key, 2) ^ Unsafe.Add(ref key, 3) ^ Unsafe.Add(ref key, 6) ^ Unsafe.Add(ref key, 7)
                : key ^ Unsafe.Add(ref key, 1) ^ Unsafe.Add(ref key, 2) ^ Unsafe.Add(ref key, 3);
            uint index = ((uint)mix ^ (uint)(mix >> 32)) * 0x9E3779B1u >> (32 - WordKeccakMemoBits);
            return memo + index * WordKeccakMemoEntryLongs;
        }

        /// <summary>SHL with the shift in line; an amount of 256 or more clears the word.</summary>
        /// <remarks>A short stack or gas runs the shared SHL handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteShl(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ShiftLeftStep.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);

                head--;
                sp = ref Moved(ref sp, -1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<ShiftOpcode<EvmInstructions.OpShl, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>SHR with the shift in line; an amount of 256 or more clears the word.</summary>
        /// <remarks>A short stack or gas runs the shared SHR handler instead, which faults on it.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteShr(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, VeryLowGasCost.GasCost))
            {
                ShiftRightStep.Apply(ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 0)), ref ip);

                head--;
                sp = ref Moved(ref sp, -1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<ShiftOpcode<EvmInstructions.OpShr, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>MUL of the top two stack words.</summary>
        /// <remarks>
        /// Factors below 2^64 multiply here. Wider factors go to <see cref="ExecuteMulOfHalfWidthFactors"/> or <see cref="ExecuteMulOfWideFactors"/>,
        /// so this handler needs no frame; the ZisK guest multiplies them here with one zkvmcall, and in the SP1 and OpenVM
        /// guests every product goes to <see cref="GuestMul.MultiplyAndDispatch"/>.
        /// A short stack or gas runs the shared MUL handler instead.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMul(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, LowGasCost.GasCost))
            {
                if (GuestMulFlag.IsActive)
                {
                    nint native = (nint)(delegate*<void>)&GuestMul.MultiplyAndDispatch;
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, native);
                }

                // The product replaces the second word.
                ref ulong product = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
                ref ulong top = ref Unsafe.Add(ref product, LimbsPerWord);
                if (AirbenderFlag.IsActive)
                {
                    AirbenderArithmetic.MultiplyLow(Unsafe.AsPointer(ref product), Unsafe.AsPointer(ref top));
                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint following = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, following);
                }

                if (ZiskFlag.IsActive)
                {
                    // One zkvmcall takes every width, written over the second word, at about the cost of the
                    // test for narrow factors alone.
                    ulong* second = (ulong*)Unsafe.AsPointer(ref product);
                    ZiskArithmetic.MultiplyLow((ulong*)Unsafe.AsPointer(ref top), second, second);
                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint afterCall = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, afterCall);
                }

                ulong upperHalves = Unsafe.Add(ref top, 2) | Unsafe.Add(ref top, 3) | Unsafe.Add(ref product, 2) | Unsafe.Add(ref product, 3);
                if ((Unsafe.Add(ref top, 1) | Unsafe.Add(ref product, 1) | upperHalves) != 0)
                {
                    nint wide = upperHalves == 0
                        ? Entry(&ExecuteMulOfHalfWidthFactors)
                        : Entry(&ExecuteMulOfWideFactors);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, wide);
                }

                ulong left = top;
                ulong right = product;
                product = left * right;
                Unsafe.Add(ref product, 1) = (left | right) >> 32 == 0 ? 0 : MultiplyHighWithoutFrame(left, right);
                head--;
                sp = ref Moved(ref sp, -1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpMul, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>The rest of <see cref="ExecuteMul"/> for factors below 2^128, at least one of which is 2^64 or more.</summary>
        /// <remarks>Entered only from there, with the stack checked and the gas charged.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteMulOfHalfWidthFactors(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ref ulong product = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
            ref ulong top = ref Unsafe.Add(ref product, LimbsPerWord);
            // Nothing is truncated, so the top limb takes no carry out.
            ulong a0 = top, a1 = Unsafe.Add(ref top, 1);
            ulong b0 = product, b1 = Unsafe.Add(ref product, 1);
            ulong low01 = a0 * b1;
            ulong low10 = a1 * b0;
            ulong r1 = MultiplyHigh(a0, b0) + low01;
            ulong carry = r1 < low01 ? 1UL : 0UL;
            r1 += low10;
            carry += r1 < low10 ? 1UL : 0UL;
            ulong high10 = MultiplyHigh(a1, b0);
            ulong low11 = a1 * b1;
            ulong r2 = MultiplyHigh(a0, b1) + high10;
            ulong carry2 = r2 < high10 ? 1UL : 0UL;
            r2 += low11;
            carry2 += r2 < low11 ? 1UL : 0UL;
            r2 += carry;
            carry2 += r2 < carry ? 1UL : 0UL;
            product = a0 * b0;
            Unsafe.Add(ref product, 1) = r1;
            Unsafe.Add(ref product, 2) = r2;
            Unsafe.Add(ref product, 3) = MultiplyHigh(a1, b1) + carry2;

            head--;
            sp = ref Moved(ref sp, -1);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>The rest of <see cref="ExecuteMul"/> for factors at least one of which is 2^128 or more.</summary>
        /// <remarks>
        /// Entered only from there, with the stack checked and the gas charged. Takes the ten 64-bit products that
        /// reach the low 256 bits of the product, row by row over the second factor's limbs.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteMulOfWideFactors(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ref ulong product = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
            ref ulong top = ref Unsafe.Add(ref product, LimbsPerWord);
            ulong a0 = top, a1 = Unsafe.Add(ref top, 1), a2 = Unsafe.Add(ref top, 2), a3 = Unsafe.Add(ref top, 3);
            ulong b0 = product, b1 = Unsafe.Add(ref product, 1), b2 = Unsafe.Add(ref product, 2), b3 = Unsafe.Add(ref product, 3);
            ulong r0, r1, r2, r3;
            r0 = a0 * b0;
            ulong carry = MultiplyHigh(a0, b0);
            r1 = MultiplyAdd(a1, b0, carry, out carry);
            r2 = MultiplyAdd(a2, b0, carry, out carry);
            r3 = a3 * b0 + carry;

            r1 = MultiplyAccumulate(a0, b1, r1, 0, out carry);
            r2 = MultiplyAccumulate(a1, b1, r2, carry, out carry);
            r3 += a2 * b1 + carry;

            r2 = MultiplyAccumulate(a0, b2, r2, 0, out carry);
            r3 += a1 * b2 + carry + a0 * b3;

            product = r0;
            Unsafe.Add(ref product, 1) = r1;
            Unsafe.Add(ref product, 2) = r2;
            Unsafe.Add(ref product, 3) = r3;
            head--;
            sp = ref Moved(ref sp, -1);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>The low limb of <paramref name="left"/> times <paramref name="right"/> plus <paramref name="addend"/>, with the high limb in <paramref name="high"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong MultiplyAdd(ulong left, ulong right, ulong addend, out ulong high)
        {
            ulong low = left * right + addend;
            high = MultiplyHigh(left, right) + (low < addend ? 1UL : 0UL);
            return low;
        }

        /// <summary>
        /// The low limb of <paramref name="left"/> times <paramref name="right"/> plus <paramref name="accumulator"/> and
        /// <paramref name="carry"/>, with the high limb in <paramref name="high"/>; the sum fits 128 bits.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong MultiplyAccumulate(ulong left, ulong right, ulong accumulator, ulong carry, out ulong high)
        {
            ulong low = left * right + carry;
            ulong carryOut = low < carry ? 1UL : 0UL;
            low += accumulator;
            carryOut += low < accumulator ? 1UL : 0UL;
            high = MultiplyHigh(left, right) + carryOut;
            return low;
        }

        /// <summary>The high 64 bits of the product of <paramref name="left"/> and <paramref name="right"/>.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong MultiplyHigh(ulong left, ulong right) => Math.BigMul(left, right, out _);

        /// <inheritdoc cref="MultiplyHigh"/>
        /// <remarks><see cref="Math.BigMul(ulong, ulong, out ulong)"/> takes one instruction, but gives the frameless MUL handler a frame.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong MultiplyHighWithoutFrame(ulong left, ulong right)
        {
            ulong leftLow = (uint)left;
            ulong leftHigh = left >> 32;
            ulong rightLow = (uint)right;
            ulong rightHigh = right >> 32;
            // Each half is last used as early as it can be, so the handler's common case fits the temporary registers.
            ulong middle = (leftLow * rightLow) >> 32;
            ulong lowHigh = leftLow * rightHigh;
            ulong highLow = leftHigh * rightLow;
            // At most three 32-bit values, so the carry into the high half stays in its own bits.
            middle = middle + (uint)lowHigh + (uint)highLow;
            return leftHigh * rightHigh + (lowHigh >> 32) + (highLow >> 32) + (middle >> 32);
        }

        /// <summary>DIV of a dividend below 2^64 by a nonzero divisor below 2^64, or by a power of two, which it shifts out.</summary>
        /// <remarks>
        /// Either takes one instruction or a shift, where the shared handler runs a full 256-bit division.
        /// Every other division goes to <see cref="ExecuteDivOfWideOperands"/>; a short stack or gas runs the shared DIV handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteDiv(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, LowGasCost.GasCost))
            {
                // The dividend is the top word; the quotient replaces the divisor below it.
                ref ulong quotient = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
                // Every limb is read off the one reference, and the dividend's high limbs first: with the divisor's
                // three held for the count below, the handler still fits the temporary registers and has no frame.
                ulong high = Unsafe.Add(ref quotient, LimbsPerWord + 1) | Unsafe.Add(ref quotient, LimbsPerWord + 2) |
                    Unsafe.Add(ref quotient, LimbsPerWord + 3);
                ulong divisor1 = Unsafe.Add(ref quotient, 1);
                ulong divisor2 = Unsafe.Add(ref quotient, 2);
                ulong divisor3 = Unsafe.Add(ref quotient, 3);
                if ((high | divisor1 | divisor2 | divisor3) == 0)
                {
                    // Tested apart, so the JIT sees the divisor is not zero and keeps no exception path, whose call
                    // would make the handler save its return address. A zero divisor leaves the zero its slot holds.
                    ulong divisor = quotient;
                    if (divisor != 0)
                        quotient = Unsafe.Add(ref quotient, LimbsPerWord) / divisor;
                }
                else if (ZiskFlag.IsActive)
                {
                    // Zero, which leaves the zero its slot holds, has no nonzero limb, and a power of two has one
                    // limb with one set bit. rv64im has no cpop, so each limb's lowest set bit is cleared instead.
                    ulong divisor0 = quotient;
                    ulong cleared = (divisor0 & (divisor0 - 1)) | (divisor1 & (divisor1 - 1)) |
                        (divisor2 & (divisor2 - 1)) | (divisor3 & (divisor3 - 1));
                    int limbs = (divisor0 != 0 ? 1 : 0) + (divisor1 != 0 ? 1 : 0) + (divisor2 != 0 ? 1 : 0) +
                        (divisor3 != 0 ? 1 : 0);
                    if (cleared == 0 && limbs < 2)
                    {
                        if (limbs != 0)
                        {
                            nint shifted = Entry(&ExecuteDivByPowerOfTwo);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shifted);
                        }
                    }
                    else
                    {
                        // The hinted division makes no call, so it runs here with no second dispatch. A hint that
                        // fails its check goes to the library's division, which halts on one.
                        ulong* divisorWord = (ulong*)Unsafe.AsPointer(ref quotient);
                        if (!ZiskArithmetic.TryDivide(divisorWord + LimbsPerWord, divisorWord, divisorWord))
                        {
                            nint wide = Entry(&ExecuteDivOfWideOperands);
                            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, wide);
                        }
                    }
                }
                else if (TryGetLog2(ref quotient, out int shift))
                {
                    CopyWord(ref Unsafe.Add(ref quotient, LimbsPerWord), ref quotient);
                    ShiftRight(ref quotient, shift);
                }
                else
                {
                    nint wide = Entry(&ExecuteDivOfWideOperands);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, wide);
                }

                head--;
                sp = ref Moved(ref sp, -1);
                ip = ref Unsafe.Add(ref ip, 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpDiv, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>The rest of <see cref="ExecuteDiv"/> in the ZisK guest for a divisor that is a power of two, which it shifts out.</summary>
        /// <remarks>Entered only from there, with the stack checked and the gas charged.</remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteDivByPowerOfTwo(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ref ulong quotient = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
            TryGetLog2(ref quotient, out int shift);
            CopyWord(ref Unsafe.Add(ref quotient, LimbsPerWord), ref quotient);
            ShiftRight(ref quotient, shift);

            head--;
            sp = ref Moved(ref sp, -1);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>The rest of <see cref="ExecuteDiv"/>, for a zero divisor, or wider operands whose divisor is not a power of two.</summary>
        /// <remarks>
        /// Entered only from there, with the stack checked and the gas charged. A zero divisor leaves the zero its slot
        /// holds. In the ZisK guest a dividend below the divisor gives a zero quotient without
        /// entering its 256-bit division; elsewhere <see cref="UInt256.Divide(in UInt256, in UInt256, out UInt256)"/>
        /// compares the operands itself.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteDivOfWideOperands(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ref ulong quotient = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
            if ((quotient | Unsafe.Add(ref quotient, 1) | Unsafe.Add(ref quotient, 2) | Unsafe.Add(ref quotient, 3)) != 0)
            {
                if (ZiskFlag.IsActive && IsBelow(ref quotient, LimbsPerWord, 0))
                {
                    SetWord(ref quotient, 0);
                }
                else
                {
                    ref UInt256 divisor = ref Unsafe.As<ulong, UInt256>(ref quotient);
                    if (ZiskFlag.IsActive)
                    {
                        // The ZisK library reads both operands before it writes, so the quotient takes the divisor's slot.
                        // Its routine changes none of the registers that hold the dispatch state past a2.
                        EvmInstructions.Divide256(in Unsafe.Add(ref divisor, 1), in divisor, out divisor);
                    }
                    else
                    {
                        // The quotient must not alias an operand.
                        EvmInstructions.Divide256(in Unsafe.Add(ref divisor, 1), in divisor, out UInt256 result);
                        divisor = result;

                        // Reloaded rather than held across the call, where each would take a callee-saved register.
                        handlers = state.OpcodeHandlers;
                        code = ref stack.Code;
                        sp = ref SlotAt(ref stack.Bottom, head);
                    }
                }
            }

            head--;
            sp = ref Moved(ref sp, -1);
            ip = ref Unsafe.Add(ref ip, 1);
            nint next = NextHandler(handlers, ref ip);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
        }

        /// <summary>SDIV in the ZisK guest: operands of either sign through the executor's checked division hint.</summary>
        /// <remarks>
        /// Two non-negative operands run <see cref="ExecuteDiv"/>, which handles one-limb operands and powers of two
        /// natively. A zero divisor leaves the zero its slot holds. A hint that fails its check, a short stack or gas
        /// runs the shared SDIV handler, whose library routine halts on such a hint.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteSDiv(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            if (head > 1 && ChargeUntested(ref gas, LowGasCost.GasCost))
            {
                // The dividend is the top word; the quotient replaces the divisor below it.
                ref ulong quotient = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 2));
                ref ulong dividend = ref Unsafe.Add(ref quotient, LimbsPerWord);
                if ((long)(Unsafe.Add(ref quotient, 3) | Unsafe.Add(ref dividend, 3)) >= 0)
                {
                    gas += (nuint)LowGasCost.GasCost;
                    nint unsigned = Entry(&ExecuteDiv);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, unsigned);
                }

                ulong* divisorWord = (ulong*)Unsafe.AsPointer(ref quotient);
                if (IsZeroWord(ref quotient) || ZiskArithmetic.TrySignedDivide(divisorWord + LimbsPerWord, divisorWord, divisorWord))
                {
                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)LowGasCost.GasCost;
            }

            nint shared = Entry(&ExecuteOpcode<Math2Opcode<EvmInstructions.OpSDiv, OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>JUMP onto a destination the incremental bitmap already holds, with the JUMPDEST it lands on.</summary>
        /// <remarks>
        /// A destination inside the code that the bitmap does not hold yet goes to
        /// <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>; every other case - a short stack or gas, or a
        /// destination outside the code - runs the shared JUMP handler, which charges and faults exactly as
        /// the traced tables do.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpToAnalyzedDestination(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ulong jumpAndJumpDestGas = JumpGasCost.GasCost + JumpDestGasCost.GasCost;
            if (head > 0 && TryCharge(ref gas, jumpAndJumpDestGas))
            {
                ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                nuint target = (nuint)destination;
                if (FitsNativeWord(ref destination) &&
                    target < (nuint)AlignedStack(ref stack).CodeLength)
                {
                    if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(target))
                    {
                        gas += (nuint)jumpAndJumpDestGas;
                        nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OffFlag>);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                    }

                    head--;
                    sp = ref Moved(ref sp, -1);
                    ip = ref Unsafe.Add(ref code, (nint)target + 1);
                    nint next = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
                }

                gas += (nuint)jumpAndJumpDestGas;
            }

            nint shared = Entry(&ExecuteOpcode<JumpOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>JUMPI that falls through, or that jumps onto a destination the incremental bitmap already holds.</summary>
        /// <remarks>
        /// A taken jump also runs the JUMPDEST it lands on. A taken jump into the code that the bitmap does not
        /// hold yet goes to <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/>; every other case runs the shared
        /// JUMPI handler.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteJumpIfToAnalyzedDestination(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
        {
            ulong jumpIAndJumpDestGas = JumpIGasCost.GasCost + JumpDestGasCost.GasCost;
            if (head > 1 && Covers(gas, JumpIGasCost.GasCost))
            {
                ref ulong destination = ref Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
                ref ulong condition = ref Unsafe.Subtract(ref destination, EvmStack.WordSize / sizeof(ulong));
                if (IsZeroWord(ref condition))
                {
                    head -= 2;
                    sp = ref Moved(ref sp, -2);
                    gas -= (nuint)JumpIGasCost.GasCost;
                    ip = ref Unsafe.Add(ref ip, 1);
                    nint notTaken = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, notTaken);
                }

                nuint target = (nuint)destination;
                if (Covers(gas, jumpIAndJumpDestGas) &&
                    FitsNativeWord(ref destination) &&
                    target < (nuint)AlignedStack(ref stack).CodeLength)
                {
                    if (!AlignedStack(ref stack).IsAnalyzedJumpDestination(target))
                    {
                        nint analyze = Entry(&ExecuteJumpToUnanalyzedDestination<OnFlag>);
                        return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, analyze);
                    }

                    head -= 2;
                    sp = ref Moved(ref sp, -2);
                    gas -= (nuint)jumpIAndJumpDestGas;
                    ip = ref Unsafe.Add(ref code, (nint)target + 1);
                    nint taken = NextHandler(handlers, ref ip);
                    return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, taken);
                }
            }

            nint shared = Entry(&ExecuteJumpIfOpcode<OffFlag, OffFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, shared);
        }

        /// <summary>
        /// The rest of <see cref="ExecuteJumpToAnalyzedDestination"/> or, with <typeparamref name="TConditional"/>,
        /// <see cref="ExecuteJumpIfToAnalyzedDestination"/>, for a taken jump whose destination the bitmap does not hold yet.
        /// </summary>
        /// <remarks>
        /// Entered only from there and from the guest handlers that fuse a jump with the opcodes before it, with the stack,
        /// gas, condition and range checks passed. Most destinations are proven by the 32 bytes before them, which takes
        /// no call, so this handler has no frame either; the rest go to
        /// <see cref="ExecuteJumpToScannedDestination{TConditional}"/>.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteJumpToUnanalyzedDestination<TConditional>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TConditional : struct, IFlag
        {
            nint target = (nint)Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
            Debug.Assert((nuint)target < (nuint)stack.CodeLength);
            if (AlignedStack(ref stack).TryMarkJumpDestination(target, ref code))
            {
                head -= TConditional.IsActive ? 2 : 1;
                sp = ref Moved(ref sp, -(TConditional.IsActive ? 2 : 1));
                gas -= (nuint)(JumpAndJumpDestGas<TConditional>());
                ip = ref Unsafe.Add(ref code, target + 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint scan = Entry(&ExecuteJumpToScannedDestination<TConditional>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, scan);
        }

        /// <summary>The rest of <see cref="ExecuteJumpToUnanalyzedDestination{TConditional}"/> for a destination a single look-back cannot decide.</summary>
        /// <remarks>
        /// The analysis is inlined here and needs callee-saved registers, so this handler has a frame and the handlers
        /// before it do not pay for it. An invalid destination runs the shared jump handler, which faults on it.
        /// </remarks>
        [SkipLocalsInit]
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ExecuteJumpToScannedDestination<TConditional>(
            ref EvmStack stack,
            nuint gas,
            ref DispatchState state,
            ref byte ip,
            nint head,
            nint* handlers,
            ref byte code,
            ref byte sp)
            where TConditional : struct, IFlag
        {
            nint target = (nint)Unsafe.As<byte, ulong>(ref SlotBelow(ref sp, 1));
            if (stack.AnalyzeJumpDestination(target, ref code))
            {
                // Reloaded rather than held across the inlined analysis, which needs the callee-saved registers.
                handlers = state.OpcodeHandlers;
                code = ref stack.Code;
                head -= TConditional.IsActive ? 2 : 1;
                sp = ref SlotAt(ref stack.Bottom, head);
                gas -= (nuint)(JumpAndJumpDestGas<TConditional>());
                ip = ref Unsafe.Add(ref code, target + 1);
                nint next = NextHandler(handlers, ref ip);
                return TailDispatch(ref stack, gas, ref state, ref ip, head, handlers, ref code, ref sp, next);
            }

            nint shared = TConditional.IsActive
                ? Entry(&ExecuteJumpIfOpcode<OffFlag, OffFlag>)
                : Entry(&ExecuteOpcode<JumpOpcode<OffFlag>, OffFlag, OffFlag, OnFlag>);
            return TailDispatch(ref stack, gas, ref state, ref ip, head, state.OpcodeHandlers, ref stack.Code, ref SlotAt(ref stack.Bottom, head), shared);
        }

        /// <summary>The charge of a taken JUMP, or with <typeparamref name="TConditional"/> a taken JUMPI, and the JUMPDEST it lands on.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong JumpAndJumpDestGas<TConditional>() where TConditional : struct, IFlag =>
            (TConditional.IsActive ? JumpIGasCost.GasCost : JumpGasCost.GasCost) + JumpDestGasCost.GasCost;
    }
}
