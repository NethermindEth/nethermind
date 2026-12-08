// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.TraceStore.Ots;

/// <summary>Collects transaction call membership without retaining action trees or execution buffers.</summary>
/// <remarks>Completion is speculative: validation, final block hash and canonical adoption may still be pending.
/// Taking the completed groups transfers ownership but does not certify validity or canonical coverage.</remarks>
internal sealed class PackedHistoryBlockTracer : BlockTracer
{
    internal const int MaxPositions = 2_000_000;
    internal const int MaxRecordBytes = 128 * 1024 * 1024;
    internal const int MaxTransactions = 65536;
    internal const int MaxNodes = 2_000_000;
    internal const int MaxAddresses = 2_000_000;
    private readonly int _maxPositions;
    private readonly long _memoryBudget;
    private Block? _block, _completedBlock;
    private Dictionary<Address, HashSet<int>> _groups = [];
    private MembershipTxTracer? _active;
    private int _next, _finished, _positions, _nodes;
    private long _bytes;
    private bool _failed;

    internal PackedHistoryBlockTracer(int maxPositions = MaxPositions, long memoryBudget = MaxRecordBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxPositions);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxPositions, MaxPositions);
        ArgumentOutOfRangeException.ThrowIfNegative(memoryBudget);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(memoryBudget, MaxRecordBytes);
        _maxPositions = maxPositions;
        _memoryBudget = memoryBudget;
    }

    public override void StartNewBlockTrace(Block block)
    {
        Require(block.Transactions.Length <= MaxTransactions, "Packed membership transaction bound");
        _block = block;
        _completedBlock = null;
        _groups = [];
        _active = null;
        _next = _finished = _positions = _nodes = 0;
        _bytes = 0;
        _failed = false;
        Charge(4096);
    }

    public override ITxTracer StartNewTxTrace(Transaction? tx)
    {
        Require(_block is not null && _active is null, "Packed membership transaction lifecycle");
        if (tx is null) return NullTxTracer.Instance;
        if (_next >= _block.Transactions.Length || !ReferenceEquals(tx, _block.Transactions[_next]))
        {
            Require(tx.IsSystem(), "Packed membership transaction order");
            return NullTxTracer.Instance;
        }
        return _active = new(this, tx, _next++);
    }

    public override void EndTxTrace()
    {
        if (_active is null) return;
        Require(_active.Finished, "Packed membership transaction has no receipt completion");
        _active = null;
        _finished++;
    }

    public override void EndBlockTrace()
    {
        Require(!_failed && _block is not null && _active is null && _finished == _block.Transactions.Length, "Incomplete packed membership block");
        _completedBlock = _block;
        _block = null;
    }

    internal Dictionary<Address, HashSet<int>> TakeCompleted(Block processedBlock)
    {
        Require(!_failed && _completedBlock is not null && _completedBlock.Number == processedBlock.Number
            && _completedBlock.Hash == processedBlock.Hash && _completedBlock.ParentHash == processedBlock.ParentHash
            && _completedBlock.Transactions.Length == processedBlock.Transactions.Length, "Packed membership completed block identity");
        for (int i = 0; i < processedBlock.Transactions.Length; i++)
            Require(ReferenceEquals(_completedBlock.Transactions[i], processedBlock.Transactions[i]), "Packed membership completed transaction identity");
        _completedBlock = null;
        Dictionary<Address, HashSet<int>> result = _groups;
        _groups = [];
        return result;
    }

    private void Node() => Limit(++_nodes <= MaxNodes, "Packed membership action bound");
    private void Limit(bool condition, string message)
    {
        if (!condition) _failed = true;
        Require(condition, message);
    }
    private void Charge(long bytes)
    {
        Limit(bytes <= _memoryBudget - _bytes, "Packed membership memory budget");
        _bytes += bytes;
    }
    private void Add(Address? address, int position)
    {
        if (address is null) return;
        if (!_groups.TryGetValue(address, out HashSet<int>? positions))
        {
            Limit(_groups.Count < MaxAddresses, "Packed membership address bound");
            // Conservatively account for the address, dictionary entry and small HashSet allocations.
            Charge(512);
            _groups.Add(address, positions = []);
        }
        if (positions.Contains(position)) return;
        Limit(_positions < _maxPositions, "Packed membership position bound");
        Charge(32);
        positions.Add(position);
        _positions++;
    }
    private static void Require([DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    private sealed class MembershipTxTracer : TxTracer, IFrameTxReceiptTracer
    {
        private readonly PackedHistoryBlockTracer _owner;
        private readonly Transaction _tx;
        private readonly int _position;
        private readonly Stack<bool> _included = new();
        private readonly bool[]? _dispatchedFrames;
        private bool _root, _frameEntered;
        internal bool Finished { get; private set; }
        public override bool IsTracingReceipt => true;
        public override bool IsCollectingLogs => false;
        public override bool IsTracingActions => true;

        internal MembershipTxTracer(PackedHistoryBlockTracer owner, Transaction tx, int position)
        {
            _owner = owner;
            _tx = tx;
            _position = position;
            if (tx.Type == TxType.FrameTx)
            {
                int count = tx.Frames?.Length ?? 0;
                owner.Limit(count <= MaxNodes, "Packed membership frame bound");
                owner.Charge(count + 128L);
                _dispatchedFrames = new bool[count];
            }
        }
        private void Add(Address? address) => _owner.Add(address, _position);
        private void FrameRoot()
        {
            if (_dispatchedFrames is null || _root) return;
            _root = true;
            _owner.Node();
            Add(_tx.SenderAddress);
            Add(Eip8141Constants.EntryPointAddress);
        }
        public override void ReportAction(ulong gas, UInt256 value, Address from, Address to, ReadOnlyMemory<byte> input,
            ExecutionType callType, bool isPrecompileCall = false)
        {
            FrameRoot();
            _owner.Node();
            bool top = _included.Count == 0;
            bool include = top || _included.Peek() && !(isPrecompileCall && callType != ExecutionType.TRANSACTION && value.IsZero);
            if (top) { _root = true; _frameEntered = true; }
            _owner.Limit(_included.Count < 1025, "Packed membership action depth");
            _included.Push(include);
            if (include) { Add(from); Add(to); }
        }
        public override void ReportRejectedAction(ulong gas, ulong gasLeft, UInt256 value, Address from, Address to,
            ReadOnlyMemory<byte> input, ExecutionType callType, EvmExceptionType error, bool isPrecompileCall = false)
        {
            _owner.Node();
            if (isPrecompileCall && value.IsZero || _included.TryPeek(out bool parent) && !parent) return;
            FrameRoot();
            if (_included.Count == 0) { _root = true; _frameEntered = true; }
            Add(from);
            if (!callType.IsAnyCreate() || error == EvmExceptionType.TransactionCollision) Add(to);
        }
        public override void ReportSelfDestruct(Address address, UInt256 balance, Address refundAddress)
        {
            _owner.Node();
            if (_included.TryPeek(out bool include) && !include) return;
            if (_included.Count == 0) _root = true;
            Add(address); Add(refundAddress);
        }
        public override void ReportActionEnd(ulong gas, ReadOnlyMemory<byte> output) => Pop();
        public override void ReportActionError(EvmExceptionType evmExceptionType) => Pop();
        public override void ReportActionRevert(ulong gas, ReadOnlyMemory<byte> output) => Pop();
        public override void ReportActionEnd(ulong gas, Address deploymentAddress, ReadOnlyMemory<byte> deployedCode)
        {
            Require(_included.Count != 0, "Packed membership action completion");
            if (_included.Peek()) Add(deploymentAddress);
            Pop();
        }
        private void Pop()
        {
            Require(_included.Count != 0, "Packed membership action completion");
            _included.Pop();
        }
        public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null) => Finish();
        public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null) => Finish();
        private void Finish()
        {
            Require(!Finished && _included.Count == 0, "Packed membership receipt lifecycle");
            FrameRoot();
            if (!_root)
            {
                _owner.Node();
                Add(_tx.SenderAddress);
                Add(_tx.To);
                if (!_tx.IsMessageCall && _tx.SenderAddress is { } sender) Add(ContractAddress.From(sender, _tx.Nonce));
            }
            Finished = true;
        }
        public void ReportFrameEnd(int frameIndex, EvmExceptionType? error)
        {
            if (_dispatchedFrames is null || (uint)frameIndex >= (uint)_dispatchedFrames.Length) return;
            _dispatchedFrames[frameIndex] = _frameEntered;
            _frameEntered = false;
        }
        public void ReportFrameTxReceipt(Address payer, TxFrameReceipt[] frameReceipts)
        {
            if (_dispatchedFrames is null || frameReceipts.Length == 0) return;
            Require(frameReceipts.Length == _dispatchedFrames.Length, "Packed membership frame receipt count");
            FrameRoot();
            for (int i = 0; i < frameReceipts.Length; i++)
            {
                if (_dispatchedFrames[i]) continue;
                _owner.Node();
                TxFrame frame = (_tx.Frames ?? throw new InvalidDataException("Missing packed transaction frames"))[i];
                Add(frame.Mode == FrameMode.Sender ? _tx.SenderAddress : Eip8141Constants.EntryPointAddress);
                Add(frame.Target ?? _tx.SenderAddress);
            }
        }
    }
}
