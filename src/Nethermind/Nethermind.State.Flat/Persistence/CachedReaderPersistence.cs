// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State.Flat.Migration;
using Nethermind.Trie;

namespace Nethermind.State.Flat.Persistence;

/// <summary>
/// A decorator for IPersistence that caches readers to reduce the overhead of creating a full rocksdb snapshot.
/// The cache is periodically cleared to allow database compaction.
/// </summary>
public class CachedReaderPersistence : IPersistence, IAsyncDisposable
{
    private readonly IPersistence _inner; // Externally owned
    private readonly ILogger _logger;
    private readonly Lock _readerCacheLock = new();
    private readonly CancellationTokenSource _cancelTokenSource;
    private readonly Task _clearTimerTask;

    private RefCountingPersistenceReader? _cachedReader;
    private int _isDisposed;

    public CachedReaderPersistence(IPersistence inner,
        IProcessExitSource processExitSource,
        ILogManager logManager)
    {
        _inner = inner;
        _logger = logManager.GetClassLogger<CachedReaderPersistence>();
        _cancelTokenSource = CancellationTokenSource.CreateLinkedTokenSource(processExitSource.Token);

        // Start the background cache clearing task
        _clearTimerTask = Task.Run(async () =>
        {
            using PeriodicTimer timer = new(TimeSpan.FromSeconds(5));

            try
            {
                while (true)
                {
                    await timer.WaitForNextTickAsync(_cancelTokenSource.Token);
                    ClearReaderCache();
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // Prime the reader cache
        using IPersistence.IPersistenceReader reader = CreateReader();
    }

    public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
    {
        // The cached reader is created flagless, so flagged requests must go to the inner persistence directly.
        if ((flags & (ReaderFlags.Sync | ReaderFlags.FullScan)) != 0)
            return _inner.CreateReader(flags);

        RefCountingPersistenceReader? cachedReader = _cachedReader;
        if (cachedReader is not null && cachedReader.TryAcquire())
        {
            return cachedReader;
        }

        using Lock.Scope _ = _readerCacheLock.EnterScope();
        return CreateReaderNoLock();
    }

    private IPersistence.IPersistenceReader CreateReaderNoLock()
    {
        while (true)
        {
            RefCountingPersistenceReader? cachedReader = _cachedReader;
            if (cachedReader is null)
            {
                _cachedReader = cachedReader = new RefCountingPersistenceReader(
                    _inner.CreateReader(),
                    _logger
                );
            }

            if (cachedReader.TryAcquire())
            {
                return cachedReader;
            }

            // Was disposed but not cleared. Not yet at least.
            Interlocked.CompareExchange(ref _cachedReader, null, cachedReader);
        }
    }

    public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) => new ClearCacheOnWriteBatchComplete(_inner.CreateWriteBatch(from, to, flags), this);

    /// <inheritdoc/>
    public IPersistence.IAtomicPersistenceBatch CreateAtomicWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None) =>
        new AtomicClearCacheWriteBatch(_inner.CreateAtomicWriteBatch(from, to, flags), this);

    public void Flush() => _inner.Flush();

    public void Clear()
    {
        // Drop the cached snapshot first so it does not pin the data being wiped, and again afterwards: a read
        // during the wipe re-caches a reader whose snapshot predates the end of the wipe (so it can still report the
        // pre-wipe CurrentState), which would otherwise be served until the next write batch or timer tick.
        ClearReaderCache();
        _inner.Clear();
        ClearReaderCache();
    }

    private void ClearReaderCache()
    {
        using Lock.Scope _ = _readerCacheLock.EnterScope();
        RefCountingPersistenceReader? cachedReader = _cachedReader;
        _cachedReader = null;
        cachedReader?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _isDisposed, 1, 0) == 1) return;

        await _cancelTokenSource.CancelAsync();
        await _clearTimerTask.ConfigureAwait(false);
        _cachedReader?.Dispose();
        _cancelTokenSource.Dispose();
    }

    private sealed class AtomicClearCacheWriteBatch(IPersistence.IAtomicPersistenceBatch inner, CachedReaderPersistence parent)
        : ClearCacheOnWriteBatchComplete(inner, parent), IPersistence.IAtomicPersistenceBatch
    {
        private bool _disposed;

        public void Commit()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            try
            {
                ((IPersistence.IAtomicPersistenceBatch)Inner).Commit();
            }
            finally
            {
                Dispose();
            }
        }

        public override void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                Inner.Dispose();
            }
            catch (Exception exception)
            {
                if (Parent._logger.IsError) Parent._logger.Error("Failed to release the cached persistence transaction.", exception);
            }
            try
            {
                Parent.ClearReaderCache();
            }
            catch (Exception exception)
            {
                if (Parent._logger.IsError) Parent._logger.Error("Failed to release the cached persistence reader.", exception);
            }
        }
    }

    private class ClearCacheOnWriteBatchComplete(IPersistence.IWriteBatch inner, CachedReaderPersistence parent)
        : IPersistence.IWriteBatch
    {
        protected IPersistence.IWriteBatch Inner => inner;
        protected CachedReaderPersistence Parent => parent;

        public void SelfDestruct(Address addr) => inner.SelfDestruct(addr);
        public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);
        public void SetSlimAccount(Address addr, scoped ReadOnlySpan<byte> slimRlp) => inner.SetSlimAccount(addr, slimRlp);
        public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) => inner.SetStorage(addr, slot, value);
        public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStateTrieNode(path, rlp);
        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp) => inner.SetStorageTrieNode(address, path, rlp);
        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp, byte slotCode) => inner.SetStorageTrieNode(address, path, rlp, slotCode);
        /// <inheritdoc/>
        public void DeleteStateTrieNode(in TreePath path) => inner.DeleteStateTrieNode(path);
        /// <inheritdoc/>
        public void DeleteStorageTrieNode(in ValueHash256 address, in TreePath path) => inner.DeleteStorageTrieNode(address, path);
        public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) => inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
        public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);
        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);
        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteStorageRange(addressHash, fromPath, toPath);
        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) => inner.SelfDestructRange(fromPath, toPath, keptAccount);
        public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => inner.DeleteStorageTrieNodeRange(addressHash, from, to);
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to, Action? beforeDelete) => inner.DeleteStorageTrieNodeRange(addressHash, from, to, beforeDelete);
        public bool IsStorageRangeEmpty(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => inner.IsStorageRangeEmpty(addressHash, from, to);
        public void SetMigrationCursor(in MigrationCursor? cursor) => inner.SetMigrationCursor(cursor);
        public void Abort() => inner.Abort();

        public virtual void Dispose()
        {
            inner.Dispose();

            // not in lock as it has its own lock
            parent.ClearReaderCache();
        }
    }
}
