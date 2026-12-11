// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;

namespace Nethermind.State.Repositories
{
    public class BatchWrite : IDisposable
    {
        private readonly object _lockObject;
        private readonly Func<IWriteBatch> _writeBatchFactory;
        private readonly Action<IReadOnlyList<ulong>> _onCommit;
        private readonly List<ulong> _writtenLevels = [];
        private bool _lockTaken;
        private int _disposed;

        /// <param name="onCommit">Runs after each write batch is committed, while the write lock is still held, with the
        /// levels written to it.</param>
        public BatchWrite(object lockObject, Func<IWriteBatch> writeBatchFactory, Action<IReadOnlyList<ulong>> onCommit)
        {
            _lockObject = lockObject;
            _writeBatchFactory = writeBatchFactory;
            _onCommit = onCommit;
            Monitor.Enter(_lockObject, ref _lockTaken);

            try
            {
                WriteBatch = _writeBatchFactory();
            }
            catch
            {
                if (_lockTaken)
                {
                    _lockTaken = false;
                    Monitor.Exit(_lockObject);
                }
                throw;
            }
        }

        /// <summary>Writes the accumulated batch and starts a fresh one, keeping the write lock held.</summary>
        /// <remarks>Splits atomicity at each flush — each segment is atomic on its own.</remarks>
        public void Flush()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            IWriteBatch old = WriteBatch;
            WriteBatch = _writeBatchFactory();
            old.Dispose();
            OnCommitted();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                WriteBatch.Dispose();
                OnCommitted();
            }
            finally
            {
                if (_lockTaken)
                {
                    _lockTaken = false;
                    Monitor.Exit(_lockObject);
                }
            }
        }

        /// <summary>Records a level written to the current write batch, to pass to the commit callback.</summary>
        public void AddWrittenLevel(ulong number) => _writtenLevels.Add(number);

        private void OnCommitted()
        {
            _onCommit(_writtenLevels);
            _writtenLevels.Clear();
        }

        public IWriteBatch WriteBatch { get; private set; }

        public bool Disposed => _disposed != 0;
    }
}
