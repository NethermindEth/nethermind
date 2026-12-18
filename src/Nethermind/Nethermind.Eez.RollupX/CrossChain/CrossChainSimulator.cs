// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.CrossChain;

/// <summary>Why a held transaction did not simulate into a cross-chain group.</summary>
internal enum SimulationFault
{
    /// <summary>The transaction can never compose as it is; it leaves the pool.</summary>
    Poison,

    /// <summary>The transaction is valid but cannot run on this state yet, such as for a nonce gap or a balance shortfall.</summary>
    Blocked,

    AdvancedNonce,

    /// <summary>The simulation could not finish for a reason that is not the transaction's fault, such as a failed L1 read.</summary>
    Transient,
}

/// <summary>The result of simulating one held transaction across both chains.</summary>
internal abstract record SimulationOutcome
{
    /// <summary>The transaction's group as stream messages, from <c>Initiate</c> to <c>Finish</c>.</summary>
    /// <param name="Succeeded">Whether the user transaction itself succeeded on its own chain.</param>
    public sealed record Composed(StreamMessage[] Messages, ulong GasUsed, bool Succeeded) : SimulationOutcome;

    public sealed record Rejected(SimulationFault Fault, string Reason) : SimulationOutcome;
}

/// <summary>A deterministic reason a transaction cannot compose.</summary>
internal sealed class CrossChainPoisonException(string message) : Exception(message);

/// <summary>
/// Runs held transactions on their own chain and answers each call into a cross-chain proxy by running the call on the other chain,
/// recording the exchange as the native stream messages followers decode.
/// </summary>
/// <remarks>
/// Both chains keep every change in their journals, with no commit: a group that does not compose is undone by restoring
/// both journals, and a later group sees the changes of the earlier ones.
/// A call on the other chain runs as its own frame from the caller's proxy there, as the manager would make it.
/// Callbacks from that frame into the calling chain are refused: the calling chain is still inside its transaction.
/// An inbound group the attesters would replay as an L2 observation is refused too.
/// </remarks>
/// <param name="budget">Counts the L1 reads of each transaction, when L1 state is read remotely.</param>
internal sealed class CrossChainSimulator(SimulatedChain l1, SimulatedChain l2, IL1ReadBudget? budget = null)
{
    /// <summary>Runs blocking simulation work on its own thread, so slow L1 reads do not hold RPC or thread-pool threads.</summary>
    public static Task<T> OffRpcThreads<T>(Func<T> work, CancellationToken token) =>
        Task.Factory.StartNew(work, token, TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);

    public SimulatedChain L1 => l1;
    public SimulatedChain L2 => l2;

    public SimulationOutcome Simulate(Transaction transaction, CrossChainDirection direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        budget?.BeginTransaction();
        (SimulatedChain source, SimulatedChain target) = direction == CrossChainDirection.Outbound ? (l2, l1) : (l1, l2);
        Snapshot sourceStart = source.State.TakeSnapshot();
        Snapshot targetStart = target.State.TakeSnapshot();
        List<StreamMessage> messages = [new StreamMessage.Initiate(source.RollupId,
            direction == CrossChainDirection.Outbound ? TxDecoder.Instance.Encode(transaction, RlpBehaviors.SkipTypedWrapping) : default)];
        SimulationOutcome outcome;
        try
        {
            outcome = Run(transaction, source, target, messages, token);
        }
        catch (CrossChainPoisonException e) { outcome = new SimulationOutcome.Rejected(SimulationFault.Poison, e.Message); }
        catch (EezSettlementException e) { outcome = new SimulationOutcome.Rejected(SimulationFault.Poison, e.Message); }
        catch (L1SimulationException e) { outcome = new SimulationOutcome.Rejected(SimulationFault.Transient, e.Message); }
        if (outcome is SimulationOutcome.Rejected)
        {
            target.State.Restore(targetStart);
            source.State.Restore(sourceStart);
        }
        return outcome;
    }

    private static SimulationOutcome Run(Transaction transaction, SimulatedChain source, SimulatedChain target,
        List<StreamMessage> messages, CancellationToken token)
    {
        GroupTracer tracer = source.Execute(transaction, new Calls(source, target, messages), target, messages, token, out TransactionResult result);
        if (!result.TransactionExecuted)
        {
            SimulationFault fault = result.Error switch
            {
                TransactionResult.ErrorType.TransactionNonceTooLow => SimulationFault.AdvancedNonce,
                TransactionResult.ErrorType.TransactionNonceTooHigh or TransactionResult.ErrorType.InsufficientSenderBalance
                    or TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance or TransactionResult.ErrorType.MinerPremiumNegative
                    or TransactionResult.ErrorType.BlockGasLimitExceeded => SimulationFault.Blocked,
                _ => SimulationFault.Poison,
            };
            return new SimulationOutcome.Rejected(fault, $"the transaction is invalid on {source.Name}: {result.ErrorDescription}");
        }
        if (messages.Count == 1) return new SimulationOutcome.Rejected(SimulationFault.Poison, "the transaction makes no cross-chain call");

        messages.Add(new StreamMessage.Finish());
        StreamMessage[] stream = messages.ToArray();
        int index = 1;
        NativeCallTree tree = NativeCallTree.Read(stream, ref index, source.RollupId, Math.Max(source.RollupId, target.RollupId));
        if (source.RollupId == EezConstants.L1RollupId && NeedsObservation(tree))
            throw new CrossChainPoisonException("the L1 transaction makes a static, failing or reverted call into L2, which the sequencer cannot settle yet");
        return new SimulationOutcome.Composed(stream, tracer.GasSpent, tracer.StatusCode == StatusCode.Success);
    }

    /// <summary>
    /// Whether the attesters would replay a root call of an inbound group as an L2 observation: a static root call, or one that
    /// fails or is reverted. The sequencer's witness does not cover that replay yet.
    /// </summary>
    private static bool NeedsObservation(NativeCallTree tree)
    {
        int revertedUntil = 0;
        foreach (int root in tree.Roots)
        {
            NativeCallTree.Node call = tree.Calls[root];
            revertedUntil = Math.Max(revertedUntil, call.RevertEnd);
            if (call.Encoded.IsStatic || root < revertedUntil || !call.Result.Success) return true;
        }
        return false;
    }

    /// <summary>Answers the calling chain's proxy calls by running them on the other chain.</summary>
    private sealed class Calls(SimulatedChain source, SimulatedChain target, List<StreamMessage> messages) : IProxyCallHandler
    {
        public ObservationOutcome Answer(in ProxyCall call)
        {
            if (call.Rejected) return new ObservationOutcome(false, []);
            if (call.RollupId != target.RollupId)
                throw new CrossChainPoisonException($"the transaction calls a proxy of rollup {call.RollupId}, which this sequencer does not compose");
            bool isStatic = call.Type == ExecutionType.STATICCALL;
            byte[] data = call.Input.ToArray();
            messages.Add(isStatic
                ? new StreamMessage.StaticCall(target.RollupId, call.From, call.Original, 0, data)
                : new StreamMessage.Call(target.RollupId, call.From, call.Original, call.Value, 0, data));
            ObservationOutcome outcome = target.Call(source.RollupId, call.From, call.Original, call.Value, data, isStatic, new Callbacks(source));
            messages.Add(new StreamMessage.Return(outcome.Success, outcome.Output));
            return outcome;
        }

        [DoesNotReturn]
        public void Refuse() => throw new CrossChainPoisonException("a cross-chain proxy call ran without an answer");

        public void Complete() { }
    }

    /// <summary>Refuses calls from the other chain back into the calling chain.</summary>
    private sealed class Callbacks(SimulatedChain source) : IProxyCallHandler
    {
        public ObservationOutcome Answer(in ProxyCall call)
        {
            if (call.Rejected) return new ObservationOutcome(false, []);
            throw new CrossChainPoisonException(call.RollupId == source.RollupId
                ? $"the cross-chain call calls back into {source.Name}, which the sequencer does not compose yet"
                : $"the cross-chain call calls a proxy of rollup {call.RollupId}, which this sequencer does not compose");
        }

        [DoesNotReturn]
        public void Refuse() => throw new CrossChainPoisonException("a cross-chain proxy call ran without an answer");

        public void Complete() { }
    }
}

/// <summary>One chain of a cross-chain simulation: its state, the block the simulated transactions run in, and its manager.</summary>
/// <param name="rollupId">The chain's id in the native stream: <see cref="EezConstants.L1RollupId"/> for L1.</param>
internal sealed class SimulatedChain(string name, ulong rollupId, IWorldState state, BlockHeader block, Address manager,
    ISpecProvider specs, IBlockhashProvider hashes, ILogManager logs)
{
    internal const ulong CallGasLimit = RollupXObservationCall.TargetGasLimit;
    private const int Word = 32;

    private static readonly Hash256 ProxySelector = Keccak.Compute("computeCrossChainProxyAddress(address,uint64)");

    private readonly RollupXObservationMachine _machine = new(hashes, specs, logs);
    private readonly EthereumCodeInfoRepository _code = new(state);
    private readonly BlockExecutionContext _context = new(block, specs.GetSpec(block));
    private readonly Dictionary<(Address, ulong), Address> _proxies = [];

    public string Name => name;
    public ulong RollupId => rollupId;
    public IWorldState State => state;

    internal GroupTracer Execute(Transaction transaction, IProxyCallHandler handler, SimulatedChain other, List<StreamMessage> messages,
        CancellationToken token, out TransactionResult result)
    {
        ProxyDispatch dispatch = new(_code, state, manager, handler);
        EthereumTransactionProcessor processor = new(BlobBaseFeeCalculator.Instance, specs, state, new ProxyDispatchMachine(_machine, false, dispatch), dispatch, logs);
        processor.SetBlockExecutionContext(in _context);
        GroupTracer tracer = new(dispatch, other, messages);
        using CancellationTxTracer cancellation = new(tracer, token);
        result = processor.BuildUp(transaction, cancellation);
        token.ThrowIfCancellationRequested();
        return tracer;
    }

    /// <summary>Runs a call from <paramref name="from"/> on <paramref name="sourceRollupId"/> to <paramref name="to"/>, from the caller's proxy on this chain.</summary>
    internal ObservationOutcome Call(ulong sourceRollupId, Address from, Address to, in UInt256 value, byte[] data, bool isStatic, IProxyCallHandler handler)
    {
        Address caller = ProxyFor(from, sourceRollupId);
        if (!value.IsZero) state.AddToBalanceAndCreateIfNotExists(caller, value, _context.Spec, out _);
        ProxyDispatch dispatch = new(_code, state, manager, handler);
        GroupTracer tracer = new(dispatch, null, null);
        TransactionResult result = Run(new ProxyDispatchMachine(_machine, isStatic, dispatch), dispatch, tracer,
            new Transaction { SenderAddress = caller, To = to, Value = value, Data = data, GasLimit = CallGasLimit, ChainId = specs.ChainId });
        if (!result.TransactionExecuted) throw new CrossChainPoisonException($"the cross-chain call to {to} on {name} is invalid: {result.ErrorDescription}");
        dispatch.Complete();
        return new ObservationOutcome(tracer.StatusCode == StatusCode.Success, tracer.ReturnValue ?? []);
    }

    /// <summary>The address that stands for <paramref name="source"/> of <paramref name="sourceRollupId"/> on this chain, as the manager computes it.</summary>
    internal Address ProxyFor(Address source, ulong sourceRollupId)
    {
        if (_proxies.TryGetValue((source, sourceRollupId), out Address? known)) return known;
        byte[] data = new byte[4 + 2 * Word];
        ProxySelector.Bytes[..4].CopyTo(data);
        source.Bytes.CopyTo(data.AsSpan(4 + Word - Address.Size));
        BinaryPrimitives.WriteUInt64BigEndian(data.AsSpan(4 + 2 * Word - sizeof(ulong)), sourceRollupId);
        Snapshot snapshot = state.TakeSnapshot();
        CallOutputTracer tracer = new();
        try
        {
            TransactionResult result = Run(_machine, _code, tracer,
                new Transaction { SenderAddress = Address.Zero, To = manager, Data = data, GasLimit = RollupXObservationCall.ProxyGasLimit, ChainId = specs.ChainId });
            if (!result.TransactionExecuted || tracer.StatusCode != StatusCode.Success || tracer.ReturnValue is not { Length: Word } output ||
                output.AsSpan(0, 12).IndexOfAnyExcept((byte)0) >= 0)
                throw new CrossChainPoisonException($"the manager on {name} returned no proxy address for {source}");
            Address proxy = new(output.AsSpan(12));
            _proxies[(source, sourceRollupId)] = proxy;
            return proxy;
        }
        finally { state.Restore(snapshot); }
    }

    private TransactionResult Run(IVirtualMachine machine, ICodeInfoRepository code, ITxTracer tracer, Transaction transaction)
    {
        ProxyCallProcessor processor = new(specs, state, machine, code, logs);
        processor.SetBlockExecutionContext(in _context);
        return processor.Run(transaction, tracer);
    }

    /// <summary>Runs a frame the way a contract makes a call: no nonce change, no gas purchase and no fees.</summary>
    private sealed class ProxyCallProcessor(ISpecProvider specs, IWorldState state, IVirtualMachine machine, ICodeInfoRepository code, ILogManager logs)
        : EthereumTransactionProcessorBase(BlobBaseFeeCalculator.Instance, specs, state, machine, code, logs)
    {
        public TransactionResult Run(Transaction transaction, ITxTracer tracer) => Execute(transaction, tracer, ExecutionOptions.SkipValidation);

        protected override TransactionResult IncrementNonce(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts) =>
            TransactionResult.Ok;

        protected override void DecrementNonce(Transaction tx) { }

        protected override TransactionResult BuyGas(Transaction tx, IReleaseSpec spec, ITxTracer tracer, ExecutionOptions opts,
            in UInt256 effectiveGasPrice, out UInt256 premiumPerGas, out UInt256 senderReservedGasPayment, out UInt256 blobBaseFee)
        {
            premiumPerGas = senderReservedGasPayment = blobBaseFee = UInt256.Zero;
            return TransactionResult.Ok;
        }

        protected override void PayFees(Transaction tx, BlockHeader header, IReleaseSpec spec, ITxTracer tracer,
            in TransactionSubstate substate, ulong spentGas, in UInt256 premiumPerGas, in UInt256 effectiveGasPrice,
            in UInt256 blobBaseFee, int statusCode)
        { }
    }
}

/// <summary>
/// Feeds a run's opcodes and calls to its <see cref="ProxyDispatch"/> and, on the calling chain, turns each reverted frame that made
/// cross-chain calls into a revert region: the other chain's changes since the frame began are undone, and the frame's messages
/// are bracketed by <c>Snapshot</c> and <c>Revert</c>.
/// </summary>
internal sealed class GroupTracer(ProxyDispatch dispatch, SimulatedChain? other, List<StreamMessage>? messages) : CallOutputTracer, IInstructionTracingFilter
{
    private readonly Stack<(int Messages, Snapshot Other)> _frames = new();

    public override bool IsTracingActions => true;
    public override bool IsTracingInstructions => true;
    public UInt256 InstructionMask => ProxyDispatch.InstructionMask;

    public override void StartOperation(int pc, Instruction opcode, ulong gas, in ExecutionEnvironment env) => dispatch.StartOperation(opcode);

    public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input, ExecutionType callType,
        bool isPrecompileCall = false)
    {
        dispatch.Report(from, to, value, input, callType, false);
        if (other is not null) _frames.Push((messages!.Count, other.State.TakeSnapshot()));
    }

    public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address? to, ReadOnlyMemory<byte> input,
        ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false) =>
        dispatch.Report(from, to, value, input, callType, true);

    public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => End(true);
    public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode) => End(true);
    public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) => End(false);
    public override void ReportActionError(EvmExceptionType evmExceptionType) => End(false);

    private void End(bool success)
    {
        if (other is null) return;
        if (!_frames.TryPop(out (int Messages, Snapshot Other) frame)) throw new CrossChainPoisonException("the transaction has an unmatched call frame");
        if (success || messages!.Count == frame.Messages) return;
        other.State.Restore(frame.Other);
        messages.Insert(frame.Messages, new StreamMessage.Snapshot());
        messages.Add(new StreamMessage.Revert());
    }
}
