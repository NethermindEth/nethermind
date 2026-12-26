// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.State;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.State;

public class WorldStateScopeOperationLogger(IWorldStateScopeProvider baseScopeProvider, ILogManager logManager) : IWorldStateScopeProvider
{
    private ILogger _logger = logManager.GetClassLogger<WorldStateScopeOperationLogger>();
    private long _currentScopeId = 0;

    public bool HasRoot(BlockHeader? baseBlock) =>
        baseScopeProvider.HasRoot(baseBlock);

    public bool HasStateForTargetBlock(BlockHeader targetBlock) =>
        baseScopeProvider.HasStateForTargetBlock(targetBlock);

    public bool TryBeginScopeAtTarget(BlockHeader targetBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        if (!baseScopeProvider.TryBeginScopeAtTarget(targetBlock, metrics, out IWorldStateScopeProvider.IScope? innerScope))
        {
            scope = null;
            return false;
        }

        long scopeId = Interlocked.Increment(ref _currentScopeId);
        scope = new ScopeWrapper(innerScope, scopeId, _logger);
        return true;
    }

    public bool TryBeginScope(BlockHeader? baseBlock, LocalMetrics metrics, [NotNullWhen(true)] out IWorldStateScopeProvider.IScope? scope)
    {
        if (!baseScopeProvider.TryBeginScope(baseBlock, metrics, out IWorldStateScopeProvider.IScope? innerScope))
        {
            scope = null;
            return false;
        }

        long scopeId = Interlocked.Increment(ref _currentScopeId);
        scope = new ScopeWrapper(innerScope, scopeId, _logger);
        return true;
    }

    private class ScopeWrapper(IWorldStateScopeProvider.IScope innerScope, long scopeId, ILogger logger) : IWorldStateScopeProvider.IScope
    {
        public void HintWarmAccount(Address address) => innerScope.HintWarmAccount(address);

        public void HintWarmSlot(Address address, in UInt256 index) => innerScope.HintWarmSlot(address, in index);
        public void HintWarmSlot(Address address, in UInt256 index, bool isDelete) => innerScope.HintWarmSlot(address, in index, isDelete);

        public void Prefetch(Span<Address> accounts, Span<StorageCell> slots, CancellationToken cancellationToken) => innerScope.Prefetch(accounts, slots, cancellationToken);

        public bool SupportsPrefetch => innerScope.SupportsPrefetch;

        public void Dispose()
        {
            innerScope.Dispose();
            logger.Trace($"{scopeId}: Scope disposed");
        }

        public Hash256 RootHash => innerScope.RootHash;
        public bool StorageRootsAreAuthoritative => innerScope.StorageRootsAreAuthoritative;

        public void UpdateRootHash()
        {
            innerScope.UpdateRootHash();
            logger.Trace($"{scopeId}: Update root hash");
        }

        public Account? Get(Address address)
        {
            Account? res = innerScope.Get(address);
            logger.Trace($"{scopeId}: Get account {address}, got {res}");
            return res;
        }

        public void HintGet(Address address, Account? account) => innerScope.HintGet(address, account);

        public Task HintBal(ReadOnlyBlockAccessList bal, IWorldStateScopeProvider.IAsyncBalReaderSink? sink = null)
            => innerScope.HintBal(bal, sink);

        public void ApplyBal(ReadOnlyBlockAccessList bal, CancellationToken cancellationToken)
            => innerScope.ApplyBal(bal, cancellationToken);

        public IWorldStateScopeProvider.ICodeDb CodeDb => innerScope.CodeDb;

        public IWorldStateScopeProvider.IStorageTree CreateStorageTree(Address address) =>
            new StorageTreeWrapper(innerScope.CreateStorageTree(address), address, scopeId, logger);

        public IWorldStateScopeProvider.IWorldStateWriteBatch StartWriteBatch(int estimatedAccountNum) =>
            new WriteBatchWrapper(innerScope.StartWriteBatch(estimatedAccountNum), scopeId, logger);

        public void Commit(ulong blockNumber) => innerScope.Commit(blockNumber);

        public void WriteBackCommittedState(Func<IWorldStateScopeProvider.IBlockChangeSnapshot> takeSnapshot) =>
            innerScope.WriteBackCommittedState(() => new SnapshotWrapper(takeSnapshot(), scopeId, logger));
    }

    private sealed class SnapshotWrapper(
        IWorldStateScopeProvider.IBlockChangeSnapshot innerSnapshot,
        long scopeId,
        ILogger logger) : IWorldStateScopeProvider.IBlockChangeSnapshot
    {
        public void WriteTo(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch) =>
            innerSnapshot.WriteTo(new WriteBatchWrapper(writeBatch, scopeId, logger));

        public void Dispose() => innerSnapshot.Dispose();
    }

    private class StorageTreeWrapper(IWorldStateScopeProvider.IStorageTree storageTree, Address address, long scopeId, ILogger logger) : IWorldStateScopeProvider.IStorageTree
    {
        public Hash256 RootHash => storageTree.RootHash;

        public void Get(in UInt256 index, out UInt256 value)
        {
            storageTree.Get(in index, out value);
            logger.Trace($"{scopeId}: S:{address} Get slot {index}, got {value.ToMinimalBigEndian().ToHexString()}");
        }

        public void HintSet(in UInt256 index) => storageTree.HintSet(in index);

        public void HintSet(in UInt256 index, in UInt256 value) => storageTree.HintSet(in index, in value);
    }

    private class WriteBatchWrapper : IWorldStateScopeProvider.IWorldStateWriteBatch
    {
        private readonly IWorldStateScopeProvider.IWorldStateWriteBatch _writeBatch;
        private readonly long _scopeId;
        private readonly ILogger _logger1;

        public WriteBatchWrapper(IWorldStateScopeProvider.IWorldStateWriteBatch writeBatch, long scopeId, ILogger logger)
        {
            _writeBatch = writeBatch;
            _scopeId = scopeId;
            _logger1 = logger;

            _writeBatch.OnAccountUpdated += (sender, updated) =>
            {
                logger.Trace($"{scopeId}: OnAccountUpdated callback. {updated.Address} -> {updated.Account}");
            };
        }

        public bool AcceptsStorageWrites => _writeBatch.AcceptsStorageWrites;

        public void Dispose()
        {
            _writeBatch.Dispose();
            _logger1.Trace($"{_scopeId}: Write batch disposed");
        }

        public event EventHandler<IWorldStateScopeProvider.AccountUpdated>? OnAccountUpdated
        {
            add => _writeBatch.OnAccountUpdated += value;
            remove => _writeBatch.OnAccountUpdated -= value;
        }

        public void Set(Address key, Account? account)
        {
            _writeBatch.Set(key, account);
            _logger1.Trace($"{_scopeId}: Set account {key} to {account}");
        }

        public IWorldStateScopeProvider.IStorageWriteBatch CreateStorageWriteBatch(Address key, int estimatedEntries) =>
            new StorageWriteBatchWrapper(_writeBatch.CreateStorageWriteBatch(key, estimatedEntries), key, _scopeId, _logger1);
    }

    private class StorageWriteBatchWrapper(
        IWorldStateScopeProvider.IStorageWriteBatch writeBatch,
        Address address,
        long scopeId,
        ILogger logger) : IWorldStateScopeProvider.IStorageWriteBatch
    {
        public void Dispose()
        {
            writeBatch.Dispose();
            logger.Trace($"{scopeId}: {address}, Storage write batch disposed");
        }

        public void Set(in UInt256 index, in UInt256 value)
        {
            writeBatch.Set(in index, value);
            logger.Trace($"{scopeId}: {address}, Set {index} to {value.ToMinimalBigEndian().ToHexString()}");
        }

        public void Clear()
        {
            writeBatch.Clear();
            logger.Trace($"{scopeId}: {address}, Clear");
        }
    }
}
