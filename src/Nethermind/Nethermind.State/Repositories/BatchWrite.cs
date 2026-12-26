// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Extensions;

namespace Nethermind.State.Repositories
{
    public class BatchWrite : IDisposable
    {
        private readonly object _lockObject;
        private readonly Func<IWriteBatch> _writeBatchFactory;
        private readonly Action<ulong, ChainLevelInfo?> _onLevelCommitted;
        private readonly Dictionary<ulong, ChainLevelInfo?> _writtenLevels = [];
        private bool _lockTaken;
        private int _disposed;

        /// <param name="onLevelCommitted">Called once a commit lands with each level number written in it and the
        /// last level written there, <c>null</c> for a delete.</param>
        public BatchWrite(object lockObject, Func<IWriteBatch> writeBatchFactory, Action<ulong, ChainLevelInfo?> onLevelCommitted)
        {
            _lockObject = lockObject;
            _writeBatchFactory = writeBatchFactory;
            _onLevelCommitted = onLevelCommitted;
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
            ReportCommittedLevels();
        }

        public void Delete(ulong number)
        {
            WriteBatch.Delete(number);
            _writtenLevels[number] = null;
        }

        public void Put(ulong number, ChainLevelInfo level, ReadOnlySpan<byte> rlp)
        {
            WriteBatch.PutSpan(number.ToBigEndianSpanWithoutLeadingZeros(out _), rlp);
            _writtenLevels[number] = level;
        }

        private void ReportCommittedLevels()
        {
            foreach ((ulong number, ChainLevelInfo? level) in _writtenLevels) _onLevelCommitted(number, level);
            _writtenLevels.Clear();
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
                ReportCommittedLevels();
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

        public IWriteBatch WriteBatch { get; private set; }

        public bool Disposed => _disposed != 0;
    }
}
