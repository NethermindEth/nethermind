// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Crypto;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.State;
using static Nethermind.Evm.VirtualMachineStatics;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    /// <summary>
    /// Defines an environment introspection operation that returns a byte span.
    /// Implementations should provide a static gas cost and a static Operation method.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpBlkAddress<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        /// <summary>
        /// The gas cost for the operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as address.
        /// </summary>
        /// <param name="vm">The current virtual machine instance.</param>
        abstract static Address Operation(VirtualMachine<TGasPolicy> vm);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a big endian word.
    /// Implementations should provide a static gas cost and a static Operation method.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpEnv32Bytes<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        /// <summary>
        /// The gas cost for the operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as ref to big endian word.
        /// </summary>
        /// <param name="vm">The current virtual machine instance.</param>
        abstract static ref readonly ValueHash256 Operation(VirtualMachine<TGasPolicy> vm);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns an Address.
    /// Implementations should provide a static gas cost and a static Operation method.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpEnvAddress<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        /// <summary>
        /// The gas cost for the operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as address.
        /// </summary>
        /// <param name="vmState">The current virtual machine state.</param>
        abstract static Address Operation(VmState<TGasPolicy> vmState);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a 256-bit unsigned integer.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpEnvUInt256<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as a UInt256.
        /// </summary>
        /// <param name="vmState">The current virtual machine state.</param>
        /// <param name="result">The resulting 256-bit unsigned integer.</param>
        abstract static ref readonly UInt256 Operation(VmState<TGasPolicy> vmState);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a 256-bit unsigned integer.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpBlkUInt256<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as a UInt256.
        /// </summary>
        /// <param name="vm">The current virtual machine instance.</param>
        /// <param name="result">The resulting 256-bit unsigned integer.</param>
        abstract static ref readonly UInt256 Operation(VirtualMachine<TGasPolicy> vm);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a 32-bit unsigned integer.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpEnvUInt32<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as a UInt32.
        /// </summary>
        /// <param name="vmState">The current virtual machine state.</param>
        abstract static uint Operation(VmState<TGasPolicy> vmState);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a 64-bit unsigned integer.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpEnvUInt64<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as a UInt64.
        /// </summary>
        /// <param name="vmState">The current virtual machine state.</param>
        abstract static ulong Operation(VmState<TGasPolicy> vmState);
    }

    /// <summary>
    /// Defines an environment introspection operation that returns a 64-bit unsigned integer.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy type parameter.</typeparam>
    public interface IOpBlkUInt64<TGasPolicy> : IGasCost
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        static ulong IGasCost.GasCost => GasCostOf.Base;
        /// <summary>
        /// Executes the operation and returns the result as a UInt64.
        /// </summary>
        /// <param name="vm">The current virtual machine instance.</param>
        abstract static ulong Operation(VirtualMachine<TGasPolicy> vm);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns an Address.
    /// Generic parameter TOpEnv defines the concrete operation.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionEnvAddress<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpEnvAddress<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost as defined by the operation implementation.
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        // Execute the operation and retrieve the result.
        Address result = TOpEnv.Operation(vm.VmState);

        // Push the resulting bytes onto the EVM stack.
        return stack.PushAddress<TTracingInst>(result);
    }

    /// <summary>
    /// Executes an block introspection opcode that returns an Address.
    /// Generic parameter TOpEnv defines the concrete operation.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionBlkAddress<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpBlkAddress<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost as defined by the operation implementation.
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        // Execute the operation and retrieve the result.
        Address result = TOpEnv.Operation(vm);

        // Push the resulting bytes onto the EVM stack.
        return stack.PushAddress<TTracingInst>(result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt256 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionEnvUInt256<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpEnvUInt256<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        ref readonly UInt256 result = ref TOpEnv.Operation(vm.VmState);

        return stack.PushUInt256<TTracingInst>(in result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt256 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionBlkUInt256<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpBlkUInt256<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        ref readonly UInt256 result = ref TOpEnv.Operation(vm);

        return stack.PushUInt256<TTracingInst>(in result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt32 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionEnvUInt32<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpEnvUInt32<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        uint result = TOpEnv.Operation(vm.VmState);

        return stack.PushUInt32<TTracingInst, OnFlag>(result);
    }

    [SkipLocalsInit]
    public static EvmExceptionType InstructionCodeSize<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        uint result = (uint)stack.CodeLength;

        return stack.PushUInt32<TTracingInst, OnFlag>(result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt64 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionEnvUInt64<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpEnvUInt64<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        ulong result = TOpEnv.Operation(vm.VmState);

        return stack.PushUInt64<TTracingInst, OnFlag>(result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt64 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionBlkUInt64<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpBlkUInt64<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        ulong result = TOpEnv.Operation(vm);

        return stack.PushUInt64<TTracingInst, OnFlag>(result);
    }

    /// <summary>
    /// Executes an environment introspection opcode that returns a UInt64 value.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpEnv">The specific operation implementation.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>An EVM exception type if an error occurs.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionEnv32Bytes<TGasPolicy, TOpEnv, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpEnv : struct, IOpEnv32Bytes<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<TOpEnv>(ref gas)) return EvmExceptionType.OutOfGas;

        ref readonly ValueHash256 result = ref TOpEnv.Operation(vm);

        return stack.Push32Bytes<TTracingInst, OnFlag>(in result);
    }

    /// <summary>
    /// Returns the size of the transaction call data.
    /// </summary>
    public struct OpCallDataSize<TGasPolicy> : IOpEnvUInt32<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static uint Operation(VmState<TGasPolicy> vmState)
            => (uint)vmState.Env.InputData.Length;
    }

    /// <summary>
    /// Retrieves the length of the return data buffer and pushes it onto the stack.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionReturnDataSize<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return stack.PushUInt32<TTracingInst, OnFlag>((uint)vm.ReturnDataBuffer.Length);
    }

    /// <summary>
    /// Returns the timestamp of the current block.
    /// </summary>
    public struct OpTimestamp<TGasPolicy> : IOpBlkUInt64<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ulong Operation(VirtualMachine<TGasPolicy> vm)
        {
            vm.BlockContextReads |= BlockContextReads.Timestamp;
            return vm.BlockExecutionContext.Header.Timestamp;
        }
    }

    /// <summary>
    /// Returns the block number of the current block.
    /// </summary>
    public struct OpNumber<TGasPolicy> : IOpBlkUInt64<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ulong Operation(VirtualMachine<TGasPolicy> vm)
            => vm.BlockExecutionContext.Number;
    }

    /// <summary>
    /// Returns the gas limit of the current block.
    /// </summary>
    public struct OpGasLimit<TGasPolicy> : IOpBlkUInt64<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ulong Operation(VirtualMachine<TGasPolicy> vm)
        {
            vm.BlockContextReads |= BlockContextReads.GasLimit;
            return vm.BlockExecutionContext.GasLimit;
        }
    }

    /// <summary>
    /// Returns the current size of the EVM memory.
    /// </summary>
    public struct OpMSize<TGasPolicy> : IOpEnvUInt64<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ulong Operation(VmState<TGasPolicy> vmState)
            => vmState.Memory.Size;
    }

    /// <summary>
    /// Returns the base fee per gas for the current block.
    /// </summary>
    public struct OpBaseFee<TGasPolicy> : IOpBlkUInt256<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {

        public static ref readonly UInt256 Operation(VirtualMachine<TGasPolicy> vm)
        {
            ref readonly BlockExecutionContext context = ref vm.BlockExecutionContext;
            return ref context.HasBaseFeeOverride ? ref context.BaseFeeOverride : ref context.Header.BaseFeePerGas;
        }
    }

    /// <summary>
    /// Implements the BLOBBASEFEE opcode.
    /// Returns the blob base fee from the block header.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/>, or <see cref="EvmExceptionType.BadInstruction"/> if blob base fee not set.
    /// </returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    [SkipLocalsInit]
    public static EvmExceptionType InstructionBlobBaseFee<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        ref readonly BlockExecutionContext context = ref vm.BlockExecutionContext;
        // If the blob base fee is missing (no ExcessBlobGas set), this opcode is invalid.
        if (!context.Header.ExcessBlobGas.HasValue) goto BadInstruction;

        // Charge the base gas cost for this opcode.
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return stack.Push32Bytes<TTracingInst, OnFlag>(in context.BlobBaseFee);
        // Jump forward to be unpredicted by the branch predictor.
    BadInstruction:
        return EvmExceptionType.BadInstruction;
    }

    /// <summary>
    /// Returns the gas price for the transaction.
    /// </summary>
    public struct OpGasPrice<TGasPolicy> : IOpBlkUInt256<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ref readonly UInt256 Operation(VirtualMachine<TGasPolicy> vm)
            => ref vm.TxExecutionContext.GasPrice;
    }

    /// <summary>
    /// Returns the value transferred with the current call.
    /// </summary>
    public struct OpCallValue<TGasPolicy> : IOpEnvUInt256<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ref readonly UInt256 Operation(VmState<TGasPolicy> vmState)
            => ref vmState.Env.Value;
    }

    /// <summary>
    /// Returns the address of the currently executing account.
    /// </summary>
    public struct OpAddress<TGasPolicy> : IOpEnvAddress<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static Address Operation(VmState<TGasPolicy> vmState)
            => vmState.Env.ExecutingAccount;
    }

    /// <summary>
    /// Returns the address of the caller of the current execution context.
    /// </summary>
    public struct OpCaller<TGasPolicy> : IOpEnvAddress<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static Address Operation(VmState<TGasPolicy> vmState)
            => vmState.Env.Caller;
    }

    /// <summary>
    /// Returns the origin address of the transaction.
    /// </summary>
    public struct OpOrigin<TGasPolicy> : IOpEnv32Bytes<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ref readonly ValueHash256 Operation(VirtualMachine<TGasPolicy> vm)
            => ref vm.TxExecutionContext.Origin;
    }

    /// <summary>
    /// Returns the coinbase (beneficiary) address for the current block.
    /// </summary>
    public struct OpCoinbase<TGasPolicy> : IOpBlkAddress<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static Address Operation(VirtualMachine<TGasPolicy> vm)
        {
            vm.BlockContextReads |= BlockContextReads.Coinbase;
            return vm.BlockExecutionContext.Coinbase;
        }
    }

    /// <summary>
    /// Returns the chain identifier.
    /// </summary>
    public struct OpChainId<TGasPolicy> : IOpBlkUInt256<TGasPolicy>
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        public static ref readonly UInt256 Operation(VirtualMachine<TGasPolicy> vm)
            => ref vm.ChainId;
    }

    /// <summary>
    /// Retrieves and pushes the balance of an account.
    /// The address is popped from the stack.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if gas is available,
    /// <see cref="EvmExceptionType.OutOfGas"/> if the gas becomes negative
    /// or <see cref="EvmExceptionType.StackUnderflow"/> if not enough items on stack.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionBalance<TGasPolicy, TTracingInst, TSpec>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TSpec : struct, IAccessSpec
    {
        IReleaseSpec spec = vm.Spec;
        // Deduct gas cost for balance operation as per specification.
        if (!TGasPolicy.UpdateGas<BalanceGasCost>(ref gas, spec)) return EvmExceptionType.OutOfGas;

        Address? address = stack.PopAddress(vm.AddressCache);
        if (address is null) goto StackUnderflow;

        // Charge gas for account access. If insufficient gas remains, abort.
        ulong traceGasCost = TTracingInst.IsActive && vm.IsTracingOperationStart ? vm.GetAccountAccessTraceGasCost(address, spec.GasCosts.BalanceCost) : 0;
        bool gasAvailable = TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, spec, in vm.VmState.AccessTracker, address);
        if (TTracingInst.IsActive)
            vm.TraceOperationReady(traceGasCost, gasAvailable ? null : "out of gas");
        if (!gasAvailable) goto OutOfGas;

        // EIP-8279: the account enters the block access list on the transaction's first touch, metered after its charge.
        if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(address)) goto OutOfGas;

        ref readonly UInt256 result = ref vm.WorldState.GetBalance(address);
        return PushBalance<TTracingInst, OnFlag>(ref stack, in result);
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Pushes the balance of the executing account onto the stack.
    /// </summary>
    /// <remarks>Keep the account lookup separately tierable for profile-guided inlining.</remarks>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TCheck">Whether to check gas and stack capacity; dispatch establishes both when disabled.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/>
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static EvmExceptionType InstructionSelfBalance<TGasPolicy, TTracingInst, TCheck>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TCheck : struct, IFlag
    {
        if (TCheck.IsActive && !TGasPolicy.UpdateGas<SelfBalanceGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        // Get balance for currently executing account.
        ref readonly UInt256 result = ref vm.WorldState.GetBalance(vm.VmState.Env.ExecutingAccount);
        return PushBalance<TTracingInst, TCheck>(ref stack, in result);
    }

    // Keep the 32-byte writer out of the already large state-access bodies.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvmExceptionType PushBalance<TTracingInst, TCheck>(ref EvmStack stack, in UInt256 value)
        where TTracingInst : struct, IFlag
        where TCheck : struct, IFlag
        => stack.PushUInt256<TTracingInst, TCheck>(in value);

    /// <summary>
    /// Retrieves the code hash of an external account.
    /// Returns zero if the account does not exist or is considered dead.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if gas is available,
    /// <see cref="EvmExceptionType.OutOfGas"/> if the gas becomes negative
    /// or <see cref="EvmExceptionType.StackUnderflow"/> if not enough items on stack.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionExtCodeHash<TGasPolicy, TTracingInst, TSpec>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TSpec : struct, IAccessSpec
    {
        IReleaseSpec spec = vm.Spec;
        if (!TGasPolicy.UpdateGas<ExtCodeHashGasCost>(ref gas, spec)) return EvmExceptionType.OutOfGas;

        Address? address = stack.PopAddress(vm.AddressCache);
        if (address is null) goto StackUnderflow;
        // Check if enough gas for account access and charge accordingly.
        ulong traceGasCost = TTracingInst.IsActive && vm.IsTracingOperationStart ? vm.GetAccountAccessTraceGasCost(address, spec.GasCosts.ExtCodeHashCost) : 0;
        bool gasAvailable = TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, spec, in vm.VmState.AccessTracker, address);
        if (TTracingInst.IsActive)
            vm.TraceOperationReady(traceGasCost, gasAvailable ? null : "out of gas");
        if (!gasAvailable) goto OutOfGas;
        // EIP-8279: the account enters the block access list on the transaction's first touch, metered after its charge.
        if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(address)) goto OutOfGas;

        IWorldState state = vm.WorldState;

        // An account with code cannot be dead, so reading its hash first settles both questions at once.
        // EIP-1052 needs the dead check only to tell an empty account (push zero) from a codeless live one
        // (push the empty hash), and it costs another account lookup — one cached read on the production
        // provider, three through the BAL wrappers, which read balance, nonce and the code hash separately.
        ValueHash256 hash = state.GetCodeHash(address);
        if (hash != ValueKeccak.OfAnEmptyString)
        {
            return stack.Push32Bytes<TTracingInst, OnFlag>(in hash);
        }

        return state.IsDeadAccount(address)
            ? stack.PushZero<TTracingInst, OnFlag>()
            : stack.Push32Bytes<TTracingInst, OnFlag>(in hash);
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Implements the SETCODEFROM opcode (EIP-8298): adopts the code hash of a deployed source account.
    /// </summary>
    /// <remarks>
    /// Valid source pushes 1 and records the source's code hash as the executing account's pending code hash, written
    /// when the top-level frame or, in initcode, the creation completes; invalid source pushes 0 with no state change.
    /// Static context, a system contract, and a frame entered by DELEGATECALL or CALLCODE halt exceptionally.
    /// </remarks>
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionSetCodeFrom<TGasPolicy, TTracingInst, TSpec>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TSpec : struct, IAccessSpec
    {
        VmState<TGasPolicy> vmState = vm.VmState;
        if (vmState.IsStatic) goto StaticCallViolation;

        IReleaseSpec spec = vm.Spec;
        if (IsSystemContract(spec, vmState.Env.ExecutingAccount)) goto BadInstruction;
        if (vmState.ExecutionType is ExecutionType.DELEGATECALL or ExecutionType.CALLCODE) goto BadInstruction;
        // SETCODEFROM_SOURCE_GAS: the source account access plus a fixed source code validation charge.
        if (!TGasPolicy.UpdateGas(ref gas, Eip8038Constants.WarmAccess)) goto OutOfGas;

        Address? source = stack.PopAddress(vm.AddressCache);
        if (source is null) goto StackUnderflow;
        if (!TSpec.TryConsumeAccountAccessGas<TGasPolicy>(ref gas, spec, in vmState.AccessTracker, source)) goto OutOfGas;
        // EIP-8279: the source enters the block access list on the transaction's first touch, metered after its charge.
        if (TSpec.IsEip8279Enabled && !vm.TryMeterBalAddress(source)) goto OutOfGas;

        // Valid source: not created in this transaction, exists, has code, and that code is regular deployed code
        // (not 0xEF-prefixed per EIP-3541/7702). A missing account reads as the empty code hash, so the code check
        // also covers existence. The creation set is the one EIP-6780 SELFDESTRUCT consults.
        if (vmState.AccessTracker.CreateList.Contains(source)) goto InvalidSource;
        IWorldState state = vm.WorldState;
        ValueHash256 codeHash = state.GetCodeHash(source);
        if (codeHash == ValueKeccak.OfAnEmptyString) goto InvalidSource;
        // The repository resolves a precompile address, including one moved there by an override, to the precompile
        // rather than to the code held in state.
        CodeInfo? sourceCode = spec.IsPrecompile(source) ? null : vm.CodeInfoRepository.GetCachedCodeInfoNoDelegation(source, spec);
        ReadOnlyMemory<byte> code = sourceCode is null || sourceCode.IsPrecompile
            ? CodeInfoRepository.GetCodeInfo(state, source, in codeHash).Code
            : sourceCode.Code;
        if (CodeDepositHandler.CodeIsInvalid(spec, code)) goto InvalidSource;

        // The current account access is charged before the hash comparison, ACCOUNT_WRITE before the write.
        if (!TGasPolicy.UpdateGas(ref gas, Eip8038Constants.WarmAccess)) goto OutOfGas;
        Address executingAccount = vmState.Env.ExecutingAccount;
        ValueHash256 effectiveCodeHash = vmState.AccessTracker.TryGetPendingCodeHash(executingAccount, out PendingCodeHash pending)
            ? pending.CodeHash
            : state.GetCodeHash(executingAccount);
        if (effectiveCodeHash != codeHash)
        {
            if (!TGasPolicy.UpdateGas(ref gas, Eip8038Constants.AccountWrite)) goto OutOfGas;
            // EIP-8279: the executing account's code change enters the block access list as the adopted code hash
            // (EIP-8298), never as bytecode; an adopted creation never reaches the deposit, so this is its only metering.
            if (TSpec.IsEip8279Enabled && !vm.TryMeterBalData(Eip8279Constants.AdoptedCodeHashBytes)) goto OutOfGas;
            vmState.AccessTracker.RecordPendingCodeHash(executingAccount, in codeHash, code);
        }

        return stack.PushOne<TTracingInst>();
        // Jump forward to be unpredicted by the branch predictor.
    InvalidSource:
        return stack.PushZero<TTracingInst, OnFlag>();
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    BadInstruction:
        return EvmExceptionType.BadInstruction;
    }

    /// <summary>
    /// Implements the SETSELFDELEGATE instruction (EIP-7851): records <c>0xef0101 || delegate</c> as the executing
    /// account's pending code, permanently disabling its ECDSA authority once written, then ends the frame like an
    /// empty <c>RETURN</c>.
    /// </summary>
    /// <remarks>
    /// Halts exceptionally in a static context, on a zero delegate, or when the executing account's raw code is not a
    /// 23-byte <c>0xef0100</c> or <c>0xef0101</c> delegation indicator, unless the executing account is being created by
    /// <c>CREATE</c>, <c>CREATE2</c> or a contract-creation transaction; an EIP-8360 <c>TCREATE</c> account is not, since
    /// its code never reaches the code database while a later indicator write would put it there. Charges
    /// <c>SETSELFDELEGATE_ACCESS_GAS</c> on every attempt and <c>SETSELFDELEGATE_WRITE_GAS</c> only when the indicator
    /// differs from the pending one, or from the code if none is pending, and the account is not being
    /// created: its creation deposits the indicator and charges the deposit. A creation's indicator is visible as soon
    /// as its code is deposited. A later indicator stays pending, reverts with its frame and is written when the
    /// top-level frame ends successfully, so until then every observer sees the code the account held. It replaces one
    /// indicator with another, so it charges no EIP-8037 state gas. It reads its fork flags at run time rather than
    /// being specialized on them, which a rare opcode does not need.
    /// </remarks>
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionSetSelfDelegate<TGasPolicy>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        VmState<TGasPolicy> vmState = vm.VmState;
        if (vmState.IsStatic) goto StaticCallViolation;
        if (!TGasPolicy.UpdateGas(ref gas, Eip7851Constants.SetSelfDelegateAccessGas)) goto OutOfGas;

        // The delegate is only ever handled as bytes, so it stays a view of its popped stack slot.
        if (!stack.PopWord256(out Span<byte> word)) goto StackUnderflow;
        ReadOnlySpan<byte> delegateAddress = word[^Address.Size..];

        // Raw code, not the delegate the frame runs: through the repository so a state override counts.
        Address authority = vmState.Env.ExecutingAccount;
        ReadOnlySpan<byte> code = vm.CodeInfoRepository.GetCachedCodeInfoNoDelegation(authority, vm.Spec).CodeSpan;
        bool isUnderConstruction = code.IsEmpty && vmState.AccessTracker.CreateList.Contains(authority)
            && !(vm.Spec.IsEip8360Enabled && vmState.IsTransientCreateContext);
        if (!(isUnderConstruction || Eip7851Constants.IsAnyDelegatedCode(code)) || !delegateAddress.ContainsAnyExcept((byte)0))
            goto BadInstruction;

        if (isUnderConstruction)
        {
            vmState.AccessTracker.RecordPendingDelegation(authority, Eip7851Constants.CreateEcdsaDisabledDelegation(delegateAddress));
            return EvmExceptionType.Stop;
        }

        ReadOnlySpan<byte> current = vmState.AccessTracker.PendingDelegations?.TryGetLatest(authority, out PendingDelegation? pending) == true
            ? pending.Code
            : code;
        if (!Eip7851Constants.IsEcdsaDisabledDelegationTo(current, delegateAddress))
        {
            if (!TGasPolicy.UpdateGas(ref gas, Eip7851Constants.SetSelfDelegateWriteGas)) goto OutOfGas;
            // EIP-8279: the block access list holds one code change per account, so, as for SSTORE, the indicator is
            // metered only when the pending code leaves the code the account held, and never for an account created in
            // this transaction, whose code deposit metered it; the static per-auth term covers only authorization-list
            // delegations.
            if (vm.Spec.IsEip8279Enabled && current.SequenceEqual(code) && !vmState.AccessTracker.CreateList.Contains(authority)
                && !vm.TryMeterBalData(Eip8279Constants.DelegationCodeBytes))
                goto OutOfGas;

            vmState.AccessTracker.RecordPendingDelegation(authority, Eip7851Constants.CreateEcdsaDisabledDelegation(delegateAddress));
        }

        return EvmExceptionType.Stop;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    BadInstruction:
        return EvmExceptionType.BadInstruction;
    }

    /// <summary>EIP-8298: an account the protocol calls from <c>SYSTEM_ADDRESS</c> during block processing; the EIP-6110 deposit contract is not one.</summary>
    private static bool IsSystemContract(IReleaseSpec spec, Address address)
        => address == spec.Eip4788ContractAddress
        || address == spec.Eip2935ContractAddress
        || address == spec.Eip7002ContractAddress
        || address == spec.Eip7251ContractAddress
        || address == spec.Eip8483ValidatorContractAddress
        || address == spec.Eip8483BuilderContractAddress
        || (spec.IsEip8282Enabled
            && (address == Eip8282Constants.BuilderDepositRequestPredeployAddress
                || address == Eip8282Constants.BuilderExitRequestPredeployAddress));

    /// <summary>
    /// Implements the PREVRANDAO opcode.
    /// Pushes the previous random value (post-merge) or block difficulty (pre-merge) onto the stack.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/>
    /// </returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionPrevRandao<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Charge the base gas cost for this opcode.
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        vm.BlockContextReads |= BlockContextReads.PrevRandao;
        return stack.Push32Bytes<TTracingInst, OnFlag>(in vm.BlockExecutionContext.PrevRandao);
    }

    /// <summary>
    /// Pushes the remaining gas onto the stack.
    /// The gas available is decremented by the base cost, and if negative, an OutOfGas error is returned.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="stack">The execution stack where the gas value will be pushed.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if gas is available, or <see cref="EvmExceptionType.OutOfGas"/> if the gas becomes negative.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionGas<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the base gas cost for reading gas.
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) goto OutOfGas;

        // Push the remaining gas (as unsigned 64-bit) onto the stack.
        return stack.PushUInt64<TTracingInst, OnFlag>(TGasPolicy.GetRemainingGas(in gas));
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    }

    /// <summary>
    /// Computes the blob hash from the provided blob versioned hashes.
    /// Pops an index from the stack and uses it to select a blob hash from the versioned hashes array.
    /// If the index is invalid, pushes zero.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack from which the index is popped and where the blob hash is pushed.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> on success; otherwise, <see cref="EvmExceptionType.StackUnderflow"/>
    /// if there are insufficient elements on the stack.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionBlobHash<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost for blob hash operation.
        if (!TGasPolicy.UpdateGas<BlobHashGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        // Pop the blob index from the stack.
        if (!stack.PopUInt256(out UInt256 result)) goto StackUnderflow;

        // Retrieve the array of versioned blob hashes from the execution context.
        byte[]?[]? versionedHashes = vm.TxExecutionContext.BlobVersionedHashes;

        // If versioned hashes are available and the index is within range, push the corresponding blob hash.
        uint index = (uint)result.u0;
        if (versionedHashes is not null && (result.u1 | result.u2 | result.u3 | (result.u0 >> 32)) == 0
            && index < (uint)versionedHashes.Length)
        {
            byte[] versionedHash = versionedHashes[index]
                ?? throw new InvalidOperationException("Blob versioned hashes must not contain null elements.");
            return PushHashAfterPop<TTracingInst>(ref stack, versionedHash);
        }

        return stack.PushZero<TTracingInst, OffFlag>();
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Retrieves a block hash for a given block number.
    /// Pops a block number from the stack, validates it, and then pushes the corresponding block hash.
    /// If no valid block hash exists, pushes a zero value.
    /// Additionally, reports the block hash if block hash tracing is enabled.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack from which the block number is popped and where the block hash is pushed.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if the operation completes successfully;
    /// otherwise, <see cref="EvmExceptionType.StackUnderflow"/> if there are insufficient stack elements.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionBlockHash<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost for block hash operation.
        if (!TGasPolicy.UpdateGas<BlockHashGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        // Pop the block number from the stack.
        if (!stack.PopUInt256(out UInt256 a)) goto StackUnderflow;
        if (TTracingInst.IsActive) vm.TraceOperationReady(GasCostOf.BlockHash);

        // Current block, future block, or unrepresentable block number all resolve to no hash.
        BlockHeader header = vm.BlockExecutionContext.Header;
        bool outOfRange = !a.IsUint64 || a.u0 >= header.Number;

        if (DispatchFlags.ConstTracing && vm.TxTracer.IsTracingBlockHash)
        {
            Hash256? blockHash = outOfRange ? null : vm.BlockHashProvider.GetBlockhash(header, a.u0, vm.Spec);
            if (blockHash is not null)
            {
                EvmExceptionType tracedPush = stack.Push32Bytes<TTracingInst, OffFlag>(in blockHash.ValueHash256);
                vm.TxTracer.ReportBlockHash(blockHash);
                return tracedPush;
            }
        }
        else if (!outOfRange && vm.BlockHashProvider.TryGetBlockhash(header, a.u0, vm.Spec, out ReadOnlySpan<byte> blockHashBytes))
        {
            // Push the bytes the provider already holds rather than materialising a Hash256 for a value the next
            // instruction discards. EIP-7709 is served by InstructionBlockHashFromState instead.
            return PushHashAfterPop<TTracingInst>(ref stack, blockHashBytes);
        }

        // A missing block hash is traced as a full word, including the leading zeros.
        return TTracingInst.IsActive
            ? stack.Push32Bytes<TTracingInst, OffFlag>(ref BytesZero32[0])
            : stack.PushZero<TTracingInst, OffFlag>();
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static EvmExceptionType PushHashAfterPop<TTracingInst>(ref EvmStack stack, scoped ReadOnlySpan<byte> hash)
        where TTracingInst : struct, IFlag
    {
        if (hash.Length == EvmStack.WordSize)
            return stack.Push32Bytes<TTracingInst, OffFlag>(ref MemoryMarshal.GetReference(hash));

        return PushVariableLength(ref stack, hash);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static EvmExceptionType PushVariableLength(ref EvmStack stack, scoped ReadOnlySpan<byte> bytes) =>
            stack.PushBytes<TTracingInst>(bytes);
    }

    /// <summary>
    /// Implements <c>BLOCKHASH</c> under EIP-7709, serving the hash from the EIP-2935 history contract's storage.
    /// </summary>
    /// <remarks>
    /// Selected in place of <see cref="InstructionBlockHash{TGasPolicy,TTracingInst}"/> when EIP-7709 is enabled, so the
    /// block-tree path is unchanged on forks without it. Arguments outside the last
    /// <see cref="Eip2935Constants.BlockHashServeWindow"/> blocks return zero without touching state, even though the
    /// ring buffer may still hold them. Within the window the read has the full effects of <c>SLOAD</c> on
    /// <c>arg % HISTORY_SERVE_WINDOW</c>: the cold/warm charge, warming of the slot (not of the history contract's
    /// account, as in execution-specs), EIP-8279 metering of the storage key, and state-access recording through
    /// <see cref="VirtualMachine{TGasPolicy}.WorldState"/>.
    /// </remarks>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> on success; <see cref="EvmExceptionType.OutOfGas"/> if the base cost or
    /// the storage access cannot be paid; <see cref="EvmExceptionType.StackUnderflow"/> if the stack is empty.
    /// </returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionBlockHashFromState<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<BlockHashGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        if (!stack.PopUInt256(out UInt256 a)) return EvmExceptionType.StackUnderflow;

        ulong currentNumber = vm.BlockExecutionContext.Header.Number;
        if (!a.IsUint64 || a.u0 >= currentNumber || currentNumber - a.u0 > Eip2935Constants.BlockHashServeWindow)
        {
            if (TTracingInst.IsActive) vm.TraceOperationReady(GasCostOf.BlockHash);
            return stack.PushZero<TTracingInst, OnFlag>();
        }

        IReleaseSpec spec = vm.Spec;
        StorageCell storageCell = new(
            spec.Eip2935ContractAddress ?? Eip2935Constants.BlockHashHistoryAddress,
            new UInt256(a.u0 % spec.Eip2935RingBufferSize));

        ulong traceGasCost = TTracingInst.IsActive && vm.IsTracingOperationStart ? GasCostOf.BlockHash + vm.GetStorageLoadTraceGasCost(in storageCell) : 0;
        bool gasAvailable = TGasPolicy.UpdateGas<SLoadGasCost>(ref gas, spec)
            && TGasPolicy.TryConsumeStorageAccessGas(ref gas, in vm.VmState.AccessTracker, in storageCell, StorageAccessType.SLOAD, spec);
        if (TTracingInst.IsActive)
            vm.TraceOperationReady(traceGasCost, gasAvailable ? null : "out of gas");
        if (!gasAvailable || !vm.TryMeterBalStorageKey(in storageCell))
        {
            return EvmExceptionType.OutOfGas;
        }

        vm.WorldState.Get(in storageCell, out UInt256 value);
        EvmExceptionType pushResult = stack.PushUInt256<TTracingInst>(in value);

        if (DispatchFlags.ConstTracing && vm.TxTracer.IsTracingBlockHash && !value.IsZero)
        {
            vm.TxTracer.ReportBlockHash(new Hash256(value.ToBigEndian()));
        }

        return pushResult;
    }

    /// <summary>
    /// Implements the SLOTNUM opcode.
    /// Returns the slot number from the block header.
    /// </summary>
    /// <remarks>
    /// A header without a slot number reads 0. Header validation requires the field once the opcode is active, so only
    /// a synthetic header lacks it: an RPC block override or a simulated child that moves a pre-fork block past the fork.
    /// </remarks>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The available gas which is reduced by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if successful; otherwise, an EVM exception type if an error occurs.
    /// </returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionSlotNum<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Charge the base gas cost for this opcode.
        if (!TGasPolicy.UpdateGas<BaseGasCost>(ref gas)) return EvmExceptionType.OutOfGas;
        return stack.PushUInt64<TTracingInst, OnFlag>(vm.BlockExecutionContext.Header.SlotNumber.GetValueOrDefault());
    }

}
