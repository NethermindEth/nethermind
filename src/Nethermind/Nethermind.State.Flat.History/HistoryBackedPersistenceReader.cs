// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.State.Flat.Migration;
using Nethermind.State.Flat.Persistence;
using Nethermind.Trie;

namespace Nethermind.State.Flat.History;

/// <summary>
/// Pinned to one historical block. Flat history keeps no trie nodes, raw-import data, or iteration order, so those
/// members throw rather than produce a wrong proof or an empty state walk.
/// </summary>
/// <remarks>Routing is not atomic with scope registration, so the constructor re-validates availability after
/// <see cref="HistoryScopeGate.EnterScope"/>.</remarks>
internal sealed class HistoryBackedPersistenceReader : IPersistence.IPersistenceReader, IPersistence.IPrefetchingReader
{
    private readonly HistoryReader _historyReader;
    private readonly StateId _block;
    private readonly HistoryScopeGate _scopeGate;
    private readonly StorageClearsScopeCache _clearsCache = new();
    private readonly long _scopeToken;
    // Must remain mutable: readonly would run scope transitions and disposal on defensive copies.
    private HistoryReader.ReadScopeState _readScope;

    // Non-null only below the general floor, where per-address slices are all that remains.
    private readonly ScopeFloor[]? _sliceScopes;
    private readonly bool _multiScanPrefetch;

    public HistoryBackedPersistenceReader(HistoryReader historyReader, StateId block, HistoryScopeGate scopeGate, bool restrictToSlices = false, bool multiScanPrefetch = false)
    {
        _historyReader = historyReader;
        _block = block;
        _scopeGate = scopeGate;
        _scopeToken = scopeGate.EnterScope();
        try
        {
            if (restrictToSlices) _sliceScopes = historyReader.GetSliceScopesArray();
            // The read cache is shared by every reader at a block, so a restricted reader does not fill it for addresses it cannot serve.
            _multiScanPrefetch = multiScanPrefetch && !restrictToSlices;

            bool available = restrictToSlices ? historyReader.IsCoveredAndRootMatches(block) : historyReader.IsAvailable(block);
            if (!available)
            {
                throw StateUnavailable(new StateNotRetainedException(
                    $"Historical state for block {block.BlockNumber} is unavailable" +
                    (!restrictToSlices && historyReader.IsPrunedBelowFloor(block.BlockNumber) ? " (below the flat history retention floor)." : ".")));
            }
            _readScope = historyReader.CreateReadScopeState();
        }
        catch
        {
            scopeGate.ExitScope(_scopeToken);
            throw;
        }
    }

    public StateId CurrentState => _block;

    public MigrationCursor? GetMigrationCursor() => null;

    public Account? GetAccount(Address address)
    {
        if (_sliceScopes is not null) RequireRetainedBySlice(address);
        try
        {
            return _historyReader.GetAccount(_block.BlockNumber, address, _readScope.GetScope());
        }
        catch (StateUnavailableException e)
        {
            throw StateUnavailable(e);
        }
    }

    public bool TryGetSlot(Address address, in UInt256 slot, ref UInt256 outValue)
    {
        if (_sliceScopes is not null) RequireRetainedBySlice(address);
        try
        {
            if (!_historyReader.TryGetStorage(_block.BlockNumber, address, slot, out UInt256 value, _clearsCache, _readScope.GetScope())) return false;
            outValue = value;
            return true;
        }
        catch (StateUnavailableException e)
        {
            throw StateUnavailable(e);
        }
    }

    /// <inheritdoc/>
    public bool SupportsPrefetch => _multiScanPrefetch;

    /// <inheritdoc/>
    public IPersistence.PrefetchColumns PlanPrefetch(Span<Address> accountSamples, Span<StorageCell> slotSamples) =>
        _multiScanPrefetch ? IPersistence.PrefetchColumns.All : IPersistence.PrefetchColumns.None;

    /// <inheritdoc/>
    /// <remarks>Reads each column's history rows of the keys through multi-range scans into the history read cache.</remarks>
    public void Prefetch(IPersistence.PrefetchColumns columns, Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken)
    {
        if (!_multiScanPrefetch) return;
        _historyReader.Prefetch(_block.BlockNumber,
            (columns & IPersistence.PrefetchColumns.Accounts) != 0 ? accounts : default,
            (columns & IPersistence.PrefetchColumns.Slots) != 0 ? slots : default,
            _clearsCache, useAsyncIo: true, cancellationToken);
    }

    /// <summary>Fails closed for an address outside every retained slice. In-memory only.</summary>
    private void RequireRetainedBySlice(Address address)
    {
        ReadOnlySpan<byte> key = address.ToAccountPath.Bytes[..HistoryKeyLayout.ScopeKeyLength];
        for (int i = 0; i < _sliceScopes!.Length; i++)
        {
            ScopeFloor scope = _sliceScopes[i];
            if (_block.BlockNumber >= scope.Floor && scope.Key.AsSpan().SequenceEqual(key)) return;
        }

        throw StateUnavailable(new StateNotRetainedException(
            $"Historical state for block {_block.BlockNumber} is unavailable for {address} - it is below the general retention floor and not covered by any retained slice."));
    }

    /// <summary>The hash-based reader's contract; JSON-RPC answers resource-unavailable (-32002) for a <see cref="StateNotRetainedException"/> inner and resource-not-found otherwise.</summary>
    private MissingTrieNodeException StateUnavailable(StateUnavailableException inner) =>
        new($"Historical state for block {_block.BlockNumber} is unavailable", null, TreePath.Empty, _block.StateRoot.ToCommitment(), inner);

    public void Dispose()
    {
        _readScope.Dispose();
        _scopeGate.ExitScope(_scopeToken);
    }

    public bool IsPreimageMode => false;

    public bool TryLoadStateRlp<TArg>(in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => throw Unsupported();
    public bool TryLoadStorageRlp<TArg>(Hash256 address, in TreePath path, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => throw Unsupported();
    public bool TryLoadStateRlp<TArg>(in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => throw Unsupported();
    public bool TryLoadStorageRlp<TArg>(in ValueHash256 address, in TreePath path, in ValueHash256 hash, ReadFlags flags, ReadOnlySpanAction<byte, TArg> action, TArg arg) where TArg : allows ref struct => throw Unsupported();

    public byte[]? GetAccountRaw(in ValueHash256 addrHash) => throw Unsupported();

    public bool TryGetStorageRaw(in ValueHash256 addrHash, in ValueHash256 slotHash, ref UInt256 value) => throw Unsupported();

    public IPersistence.IFlatIterator CreateAccountIterator(in ValueHash256 startKey, in ValueHash256 endKey) => throw Unsupported();

    public IPersistence.IFlatIterator CreateStorageIterator(in ValueHash256 accountKey, in ValueHash256 startSlotKey, in ValueHash256 endSlotKey) => throw Unsupported();

    private static NotSupportedException Unsupported() =>
        new($"{nameof(HistoryBackedPersistenceReader)} serves account/storage reads only; trie traversal, raw-import and iteration are unavailable for historical blocks below the finalization barrier.");
}
