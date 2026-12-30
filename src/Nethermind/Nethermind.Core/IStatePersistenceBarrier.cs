// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Logging;

namespace Nethermind.Core;

/// <summary>
/// Sequences the durability of deferred block data and contract code against state persistence: the
/// state-persistence path calls <see cref="FlushDeferred"/> before persisting a block, which drains every queued
/// deferred write and then fsyncs the block-data and code databases.
/// </summary>
/// <remarks>
/// Guarantees <c>state(N) durable =&gt; block-data(&lt;= N) and code(&lt;= N) durable</c>: a block's deferred writes
/// are enqueued, and its contract code is written, before its state is persisted, so draining then flushing here
/// makes them durable first. On restart a node re-executes every block whose state was not persisted, so nothing
/// durable lacks its block data or code. Runs on the caller's state-persistence background thread, off the engine
/// API path.
/// </remarks>
public interface IStatePersistenceBarrier
{
    /// <summary>Whether the barrier is active. When false, all members are no-ops.</summary>
    bool IsEnabled { get; }

    /// <summary>Registers a callback (the deferred writer) that blocks until every queued write is written.</summary>
    void RegisterDrain(Action drain);

    /// <summary>Registers a callback (one per block-data or code database) that fsyncs that database's write-ahead log.</summary>
    /// <remarks>Flush callbacks may run concurrently and must be thread-safe.</remarks>
    void RegisterFlush(Action flush);

    /// <summary>Registers a body WAL flush that must follow successful header durability.</summary>
    void RegisterBlockBodyFlush(Action flush) => RegisterFlush(flush);

    /// <summary>
    /// Runs every drain before starting parallel flushes. Returns once all deferred block data and contract code are durable.
    /// </summary>
    void FlushDeferred();
}

/// <inheritdoc cref="IStatePersistenceBarrier"/>
public sealed class StatePersistenceBarrier(ILogManager? logManager = null) : IStatePersistenceBarrier
{
    // Copy-on-write: rare startup registration rebuilds the arrays under a lock; FlushDeferred reads lock-free.
    private readonly Lock _registrationLock = new();
    private volatile Action[] _drains = [];
    private volatile Action[] _flushes = [];
    private volatile Action[] _bodyFlushes = [];
    private readonly ILogger _logger = (logManager ?? LimboLogs.Instance).GetClassLogger<StatePersistenceBarrier>();

    public bool IsEnabled => true;

    public void RegisterDrain(Action drain)
    {
        ArgumentNullException.ThrowIfNull(drain);
        lock (_registrationLock) _drains = Append(_drains, drain);
    }

    public void RegisterFlush(Action flush)
    {
        ArgumentNullException.ThrowIfNull(flush);
        lock (_registrationLock) _flushes = Append(_flushes, flush);
    }

    public void RegisterBlockBodyFlush(Action flush)
    {
        ArgumentNullException.ThrowIfNull(flush);
        lock (_registrationLock) _bodyFlushes = Append(_bodyFlushes, flush);
    }

    public void FlushDeferred()
    {
        Action[] drains = _drains;
        for (int i = 0; i < drains.Length; i++) drains[i]();

        // Bodies are fsynced only after the header fsyncs returned. This narrows the window for a durable body
        // without its header, but a body write can still reach the disk first through the OS.
        Action[] bodyFlushes = _bodyFlushes;
        FlushAll(_flushes);
        FlushAll(bodyFlushes);
    }

    private void FlushAll(Action[] flushes)
    {
        if (flushes.Length <= 1)
        {
            if (flushes.Length == 1) Flush(flushes[0]);
            return;
        }

        try
        {
            Parallel.ForEach(flushes, Flush);
        }
        catch (AggregateException e)
        {
            for (int i = 1; i < e.InnerExceptions.Count; i++)
            {
                if (_logger.IsError) _logger.Error("Additional block-data flush failed", e.InnerExceptions[i]);
            }
            ExceptionDispatchInfo.Throw(e.InnerExceptions[0]);
        }
    }

    private void Flush(Action flush)
    {
        try
        {
            flush();
        }
        catch (ObjectDisposedException e)
        {
            // On shutdown, a flush target's database can already be disposed by the time the trie store
            // is disposed. The database already flushed itself on Dispose (see DbOnTheRocks' FlushOnExit)
            if (_logger.IsDebug) _logger.Debug($"Skipped a block-data flush during shutdown: {e.Message}");
        }
    }

    private static Action[] Append(Action[] existing, Action callback)
    {
        Action[] updated = new Action[existing.Length + 1];
        Array.Copy(existing, updated, existing.Length);
        updated[^1] = callback;
        return updated;
    }
}

/// <summary>No-op barrier for backends or configurations that do not sequence block-data flushing.</summary>
public sealed class NullStatePersistenceBarrier : IStatePersistenceBarrier
{
    public static readonly NullStatePersistenceBarrier Instance = new();

    private NullStatePersistenceBarrier() { }

    public bool IsEnabled => false;

    public void RegisterDrain(Action drain) { }

    public void RegisterFlush(Action flush) { }

    public void FlushDeferred() { }
}
