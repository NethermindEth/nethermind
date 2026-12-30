// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.TxPool.Test;

/// <summary>Holds one account read of a chosen address after it has read the account, so a test can change the state
/// and evict the account while that read's result is still on its way to the caller.</summary>
/// <remarks>Single use. Every wait is bounded and fails on a timeout. Disposing resumes the paused read and joins it.</remarks>
internal sealed class PausingReadOnlyStateProvider(IReadOnlyStateProvider inner) : IReadOnlyStateProvider, IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // An event, not a task: the reading thread sets it and parks right after, and a task continuation queued to the
    // thread pool at that point would sit in that thread's own queue until another worker steals it.
    private readonly ManualResetEventSlim _paused = new();
    private readonly ManualResetEventSlim _resume = new();
    private Address? _armed;
    private Task? _reader;

    /// <summary>Runs <paramref name="read"/> on a thread of its own and waits for one account read of
    /// <paramref name="address"/> to copy its result and pause. The test must ensure that the intended reader is the
    /// first matching caller.</summary>
    public Task<T> StartPausedRead<T>(Address address, Func<T> read)
    {
        if (_reader is not null) throw new InvalidOperationException("Only one read can be paused.");

        Volatile.Write(ref _armed, address);
        // The read stays parked until the test resumes it, so it must neither wait for a pool worker nor hold one.
        Task<T> reader = Task.Factory.StartNew(read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        _reader = reader;
        if (WaitHandle.WaitAny([_paused.WaitHandle, ((IAsyncResult)reader).AsyncWaitHandle], Timeout) == WaitHandle.WaitTimeout)
        {
            throw new TimeoutException($"The read of {address} did not pause within {Timeout}.");
        }

        if (!_paused.IsSet)
        {
            throw new InvalidOperationException($"The read finished without reading {address}.", reader.Exception);
        }

        return reader;
    }

    /// <summary>Resumes the paused read and returns the caller's result.</summary>
    public T ResumeAndJoin<T>(Task<T> reader)
    {
        _resume.Set();
        return reader.WaitAsync(Timeout).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _resume.Set();
        if (_reader is not null && Task.WhenAny(_reader, Task.Delay(Timeout)).GetAwaiter().GetResult() != _reader)
        {
            throw new TimeoutException($"The paused read did not finish within {Timeout} of its release.");
        }

        _resume.Dispose();
        _paused.Dispose();
    }

    public bool TryGetAccount(Address address, out AccountStruct account)
    {
        bool exists = inner.TryGetAccount(address, out account);

        // Only one caller can claim the armed read, and it signals only once its result is copied.
        Address? armed = Volatile.Read(ref _armed);
        if (armed is not null && armed == address && Interlocked.CompareExchange(ref _armed, null, armed) == armed)
        {
            _paused.Set();
            if (!_resume.Wait(Timeout))
            {
                throw new TimeoutException($"The paused read of {address} was not resumed within {Timeout}.");
            }
        }

        return exists;
    }

    public Hash256 StateRoot => inner.StateRoot;

    public ReadOnlyMemory<byte> GetCode(Address address) => inner.GetCode(address);

    public ReadOnlyMemory<byte> GetCode(in ValueHash256 codeHash) => inner.GetCode(in codeHash);

    public bool IsContract(Address address) => inner.IsContract(address);

    public bool AccountExists(Address address) => inner.AccountExists(address);

    public bool IsDeadAccount(Address address) => inner.IsDeadAccount(address);

    public void Get(in StorageCell storageCell, out UInt256 value) => inner.Get(in storageCell, out value);
}
