// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>A call into a cross-chain proxy, as the <see cref="ProxyDispatch"/> saw it.</summary>
/// <param name="Rejected">Whether the EVM refused the call before it ran, such as for a depth or balance limit.</param>
/// <param name="Original">The address the proxy stands for on its own chain.</param>
/// <param name="RollupId">The rollup the proxy belongs to.</param>
internal readonly record struct ProxyCall(Address From, Address? To, UInt256 Value, ReadOnlyMemory<byte> Input, ExecutionType Type, bool Rejected,
    Address Proxy, Address Original, ulong RollupId);

/// <summary>Decides what a call into a cross-chain proxy returns.</summary>
internal interface IProxyCallHandler
{
    /// <returns>The call's outcome; throws when the call is refused.</returns>
    ObservationOutcome Answer(in ProxyCall call);

    /// <summary>Refuses the run: a proxy call ran without an answer.</summary>
    [DoesNotReturn]
    void Refuse();

    /// <summary>The run finished; throws when it left an expected call unmade.</summary>
    void Complete();
}

/// <summary>
/// Turns a <c>CALL</c> or <c>STATICCALL</c> into an address the manager registered as a cross-chain proxy into a call the
/// <see cref="IProxyCallHandler"/> answers, and keeps every other code lookup as it was.
/// </summary>
/// <remarks>The manager maps a proxy to a packed word: a set flag in the low byte, the original address and the rollup id above it.</remarks>
internal sealed class ProxyDispatch(ICodeInfoRepository inner, IWorldState state, Address manager, IProxyCallHandler handler) : ICodeInfoRepository
{
    private Instruction _opcode = Instruction.CALL;
    private CallbackPrecompile? _pending;
    private StackAccessTracker _access;
    private bool _hasAccess;
    private StorageCell? _rootRead;

    /// <summary>The opcodes a tracer must report through <see cref="StartOperation"/>.</summary>
    internal static readonly UInt256 InstructionMask =
        (UInt256.One << (int)Instruction.CALL) | (UInt256.One << (int)Instruction.STATICCALL) |
        (UInt256.One << (int)Instruction.DELEGATECALL) | (UInt256.One << (int)Instruction.CALLCODE) |
        (UInt256.One << (int)Instruction.EXTCODESIZE) | (UInt256.One << (int)Instruction.EXTCODECOPY) |
        (UInt256.One << (int)Instruction.EXTCODEHASH) | (UInt256.One << (int)Instruction.SETCODEFROM);

    public bool IsCodeOverridable => true;

    internal void StartOperation(Instruction opcode) => _opcode = opcode;

    internal void Begin(in StackAccessTracker access)
    {
        _access = access;
        _hasAccess = true;
        if (_rootRead is { } cell) Warm(in cell);
        _rootRead = null;
    }

    internal void End()
    {
        _hasAccess = false;
        _access = default;
        _rootRead = null;
    }

    internal void Complete() => handler.Complete();

    private void Warm(in StorageCell cell)
    {
        if (!_hasAccess) _rootRead = cell;
        else
        {
            _access.WarmUp(manager);
            _access.WarmUp(in cell);
        }
    }

    public CodeInfo GetCachedCodeInfo(Address source, bool followDelegation, IReleaseSpec spec, out Address? delegationAddress)
    {
        _pending = null;
        if (_opcode is Instruction.CALL or Instruction.STATICCALL)
        {
            Span<byte> key = stackalloc byte[64];
            key.Clear();
            source.Bytes.CopyTo(key[12..32]);
            StorageCell cell = new(manager, new UInt256(ValueKeccak.Compute(key).Bytes, isBigEndian: true));
            state.Get(in cell, out UInt256 value);
            Warm(in cell);
            Span<byte> packed = stackalloc byte[32];
            value.ToBigEndian(packed);
            if (packed[31] == 1)
            {
                _pending = new CallbackPrecompile(handler, source, new Address(packed[11..31]),
                    BinaryPrimitives.ReadUInt64BigEndian(packed[3..11]));
                delegationAddress = null;
                return new CodeInfo(_pending);
            }
        }
        return inner.GetCachedCodeInfo(source, followDelegation, spec, out delegationAddress);
    }

    internal void Report(Address from, Address? to, UInt256 value, ReadOnlyMemory<byte> input, ExecutionType type, bool rejected)
    {
        if (_pending is not { } pending || type is ExecutionType.DELEGATECALL or ExecutionType.CALLCODE) return;
        _pending = null;
        pending.Result = handler.Answer(new ProxyCall(from, to, value, input, type, rejected, pending.Proxy, pending.Original, pending.RollupId));
    }

    public IPrecompile? GetPrecompile(Address source, IReleaseSpec spec) => inner.GetPrecompile(source, spec);
    public CodeInfo GetDelegatedCodeInfo(Address target, IReleaseSpec spec) => inner.GetDelegatedCodeInfo(target, spec);
    public void InsertCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address owner, IReleaseSpec spec) => inner.InsertCode(worldState, code, owner, spec);
    public void InsertTransientCode(IWorldState worldState, ReadOnlyMemory<byte> code, Address owner, IReleaseSpec spec) => inner.InsertTransientCode(worldState, code, owner, spec);
    public void SetDelegation(IWorldState worldState, Address source, Address authority, IReleaseSpec spec) => inner.SetDelegation(worldState, source, authority, spec);
    public bool TryGetDelegation(Address address, IReleaseSpec spec, [NotNullWhen(true)] out Address? delegatedAddress) =>
        inner.TryGetDelegation(address, spec, out delegatedAddress);

    internal sealed class CallbackPrecompile(IProxyCallHandler handler, Address proxy, Address original, ulong rollupId) : IPrecompile
    {
        internal Address Proxy { get; } = proxy;
        internal Address Original { get; } = original;
        internal ulong RollupId { get; } = rollupId;
        internal ObservationOutcome? Result { get; set; }
        internal ObservationOutcome Outcome()
        {
            if (Result is null) handler.Refuse();
            return Result;
        }
        public bool SupportsCaching => false;
        public ulong BaseGasCost(IReleaseSpec spec) => 0;
        public ulong DataGasCost(ReadOnlyMemory<byte> data, IReleaseSpec spec) => 0;
        public Result<byte[]> Run(ReadOnlyMemory<byte> data, IReleaseSpec spec)
        {
            ObservationOutcome outcome = Outcome();
            if (!outcome.Success) handler.Refuse();
            return Core.Result<byte[]>.Success(outcome.Output);
        }
    }
}

/// <summary>Runs a top-level frame with the <see cref="ProxyDispatch"/> bound to its access tracker, optionally as a static call.</summary>
internal sealed class ProxyDispatchMachine(IVirtualMachine inner, bool forceStatic, ProxyDispatch? dispatch) : IVirtualMachine
{
    public ref readonly BlockExecutionContext BlockExecutionContext => ref inner.BlockExecutionContext;
    public ref readonly TxExecutionContext TxExecutionContext => ref inner.TxExecutionContext;

    public void SetBlockExecutionContext(in BlockExecutionContext context) => inner.SetBlockExecutionContext(in context);
    public void SetTxExecutionContext(in TxExecutionContext context) => inner.SetTxExecutionContext(in context);

    public TransactionSubstate ExecuteTransaction<TTracingInst>(VmState<EthereumGasPolicy> state,
        IWorldState stateProvider, ITxTracer tracer) where TTracingInst : struct, IFlag
    {
        dispatch?.Begin(in state.AccessTracker);
        try
        {
            if (!forceStatic) return inner.ExecuteTransaction<TTracingInst>(state, stateProvider, tracer);
            using VmState<EthereumGasPolicy> staticState = VmState<EthereumGasPolicy>.RentTopLevel(
                state.Gas, state.ExecutionType, state.Env, in state.AccessTracker, in state.Snapshot, isStatic: true);
            TransactionSubstate result = inner.ExecuteTransaction<TTracingInst>(staticState, stateProvider, tracer);
            state.Gas = staticState.Gas;
            return result;
        }
        finally { dispatch?.End(); }
    }
}
