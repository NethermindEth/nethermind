// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Consensus.Processing
{
    /// <summary>
    ///
    /// </summary>
    /// <param name="ecdsa">Needed to recover an address from a signature.</param>
    /// <param name="specProvider">Spec Provider</param>
    /// <param name="logManager">Logging</param>
    public class RecoverSignatures(IEthereumEcdsa? ecdsa, ISpecProvider? specProvider, ILogManager? logManager) : IBlockPreprocessorStep, ISenderRecoveryTracker
    {
        /// <summary>
        /// Publications of progress each recovery worker makes over its share of a block: the batch between two is
        /// the share divided by this, so a small block publishes every sender and a dense one every few dozen, and
        /// the shared counter costs the same handful of writes per worker either way.
        /// </summary>
        private const int ProgressPublicationsPerWorker = 8;

        private readonly IEthereumEcdsa _ecdsa = ecdsa ?? throw new ArgumentNullException(nameof(ecdsa));
        private readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
        private readonly ILogger _logger = logManager?.GetClassLogger<RecoverSignatures>() ?? throw new ArgumentNullException(nameof(logManager));

        private Recovery? _current;

        public void RecoverData(Block block) => RecoverData(block, mayDeferToRecoveryInFlight: false);

        /// <inheritdoc/>
        public void RecoverDataForQueuedProcessing(Block block) => RecoverData(block, mayDeferToRecoveryInFlight: true);

        /// <inheritdoc/>
        public void RecoverDataForTransactionTrace(Block block)
        {
            if (block.InclusionListTransactions is not null)
            {
                RecoverData(block.InclusionListTransactions, _specProvider.GetSpec(block.Header), skipErrors: true);
            }
        }

        /// <summary>
        /// Recovers the senders and EIP-7702 authorities of the transactions of <paramref name="block"/> from
        /// <paramref name="start"/> up to, but not including, <paramref name="end"/>.
        /// </summary>
        public void RecoverData(Block block, int start, int end)
        {
            Transaction[] txs = block.Transactions;
            RecoverData(txs, AlignedEncodings(txs, block.EncodedTransactions), _specProvider.GetSpec(block.Header), skipErrors: false, start, end);
        }

        private void RecoverData(Block block, bool mayDeferToRecoveryInFlight)
        {
            IReleaseSpec releaseSpec = _specProvider.GetSpec(block.Header);

            Transaction[] txs = block.Transactions;
            if (txs.Length != 0
                && !(mayDeferToRecoveryInFlight && IsRecoveryInFlight(txs))
                && !AllSendersRecovered(txs, checkAuthorities: releaseSpec.IsAuthorizationListEnabled))
            {
                RecoverData(txs, AlignedEncodings(txs, block.EncodedTransactions), releaseSpec, skipErrors: false, 0, txs.Length);
            }

            if (block.InclusionListTransactions is not null)
            {
                RecoverData(block.InclusionListTransactions, releaseSpec, skipErrors: true);
            }
        }

        private static bool AllSendersRecovered(ReadOnlySpan<Transaction> txs, bool checkAuthorities)
        {
            foreach (Transaction tx in txs)
            {
                if (tx.SupportsFrames && !FrameTxSignatureValidator.Secp256k1SignersRecovered(tx))
                    return false;

                if (!tx.IsSigned)
                    continue;

                if (tx.SenderAddress is null)
                    return false;

                if (checkAuthorities && tx.HasAuthorizationList)
                {
                    foreach (AuthorizationTuple tuple in tx.AuthorizationList.AsSpan())
                    {
                        if (tuple.Authority is null)
                            return false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Queues recovery of senders and EIP-7702 authorities on the thread pool and returns without waiting, so
        /// that <see cref="RecoverData(Block)"/> lets the block proceed to processing meanwhile.
        /// </summary>
        /// <remarks>
        /// Recovery runs in ascending transaction order, so consumers that tolerate a not-yet-recovered sender
        /// (the transaction processor recovers inline, the prewarmer warms transactions as their senders arrive)
        /// rarely wait. A failure is logged and left to the processing path, whose own attempt rejects the block.
        /// A shared single-threaded group leaves recovery to the processing path because it has no background slot.
        /// <paramref name="blockHash"/> only suppresses a duplicate start for the same hash; a resent payload
        /// decodes its own transaction objects, and those get no background recovery at all — the pipeline
        /// recovers them on the processing thread.
        /// <para>
        /// The single slot holds the newest recovery, so the next block displaces one still running. The
        /// displaced block's pipeline step then recovers that array itself, concurrently with the work item
        /// still writing it. That is safe because both writers derive each sender from the same signature and
        /// store equal values through <c>??=</c>, so whichever store lands last is the same address.
        /// </para>
        /// </remarks>
        /// <param name="encodedTransactions">
        /// The canonical encodings of <paramref name="txs"/>, index for index, which spare re-encoding each signed
        /// payload; <see langword="null"/> encodes the transactions instead.
        /// </param>
        /// <param name="cancellationToken">Stops recovering the remaining transactions, for a block rejected before processing.</param>
        public void StartRecovery(Hash256 blockHash, Transaction[] txs, IReleaseSpec releaseSpec, byte[][]? encodedTransactions = null, CancellationToken cancellationToken = default)
        {
            ParallelUnbalancedWork.WorkerGroup? group = ParallelUnbalancedWork.GetCurrentGroup();
            if (group?.Concurrency == 1) return;
            if (txs.Length == 0 || AllSendersRecovered(txs, checkAuthorities: releaseSpec.IsAuthorizationListEnabled))
                return;

            // A resent newPayload decodes its own transaction objects, so nothing else deduplicates this.
            Recovery? current = Volatile.Read(ref _current);
            if (current is not null && !current.IsCompleted && current.BlockHash == blockHash)
                return;

            int concurrency = group?.Concurrency ?? Environment.ProcessorCount;
            Recovery recovery = new(this, blockHash, txs, AlignedEncodings(txs, encodedTransactions), releaseSpec, group, concurrency, Math.Max(1, concurrency / 2), cancellationToken);
            Volatile.Write(ref _current, recovery);
            try
            {
                if (group is not null) group.Queue(recovery);
                else ThreadPool.UnsafeQueueUserWorkItem(recovery, preferLocal: false);
            }
            catch
            {
                // A slot left pointing at a work item that never runs dedupes every later start for this hash
                // and pins the block's transactions for the process lifetime.
                Interlocked.CompareExchange(ref _current, null, recovery);
                throw;
            }
        }

        /// <summary>Whether the recovery started for <paramref name="txs"/> is still running.</summary>
        internal bool IsRecoveryInFlight(Transaction[] txs) => GetInFlight(txs) is not null;

        /// <inheritdoc/>
        /// <remarks>
        /// A <see cref="Block"/> may hold a copy of the transaction array, so only the shared transaction objects
        /// can identify the recovery. The test is a heuristic, not an identity: a payload-improvement build reuses
        /// pooled transaction objects, so a different array of the same length starting with the same transaction
        /// matches. A false positive costs <see cref="RecoverDataForQueuedProcessing"/> no more than the inline
        /// fallbacks it already relies on — <c>TransactionProcessor</c> for the senders, <c>ProcessDelegations</c>
        /// for the authorities. The prewarmer's waits then key off a foreign recovery: its completion ends them for
        /// the block, and a sender of this block that lands afterwards is not warmed. What is lost is speculative
        /// warming for the rest of that block, nothing else.
        /// </remarks>
        public ISenderRecoveryProgress? GetInFlight(Transaction[] txs)
        {
            Recovery? current = Volatile.Read(ref _current);
            return current is not null
                && !current.IsCompleted
                && current.Transactions.Length == txs.Length
                && ReferenceEquals(current.Transactions[0], txs[0])
                ? current
                : null;
        }

        /// <summary>Recovers senders and EIP-7702 authorities for transactions not yet attached to a <see cref="Block"/>.</summary>
        /// <param name="skipErrors">When set, recovery failures leave <see cref="Transaction.SenderAddress"/> null instead of throwing.</param>
        public void RecoverData(Transaction[] txs, IReleaseSpec releaseSpec, bool skipErrors = false) =>
            RecoverData(txs, null, releaseSpec, skipErrors, 0, txs.Length);

        private static byte[][]? AlignedEncodings(Transaction[] txs, byte[][]? encodedTransactions) =>
            encodedTransactions?.Length == txs.Length ? encodedTransactions : null;

        private static ReadOnlySpan<byte> EncodingAt(byte[][]? encodedTransactions, int i) =>
            encodedTransactions is null ? default : encodedTransactions[i];

        private void RecoverData(Transaction[] txs, byte[][]? encodedTransactions, IReleaseSpec releaseSpec, bool skipErrors, int start, int end)
        {
            if (start >= end)
                return;

            if (AllSendersRecovered(txs.AsSpan(start, end - start), checkAuthorities: releaseSpec.IsAuthorizationListEnabled))
                return;

            using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(Environment.ProcessorCount);
            if (end - start > 3)
            {
                ParallelUnbalancedWork.For(
                    start,
                    end,
                    (recover: this, txs, encodedTransactions, releaseSpec, skipErrors),
                    RecoverSingle);
            }
            else
            {
                for (int i = start; i < end; i++)
                {
                    if (skipErrors) TryRecover(txs[i], EncodingAt(encodedTransactions, i), releaseSpec);
                    else Recover(txs[i], EncodingAt(encodedTransactions, i), releaseSpec);
                }
            }
        }

        private static (RecoverSignatures recover, Transaction[] txs, byte[][]? encodedTransactions, IReleaseSpec releaseSpec, bool skipErrors) RecoverSingle(
            int i,
            (RecoverSignatures recover, Transaction[] txs, byte[][]? encodedTransactions, IReleaseSpec releaseSpec, bool skipErrors) state)
        {
            if (state.skipErrors) state.recover.TryRecover(state.txs[i], EncodingAt(state.encodedTransactions, i), state.releaseSpec);
            else state.recover.Recover(state.txs[i], EncodingAt(state.encodedTransactions, i), state.releaseSpec);
            return state;
        }

        // An inclusion-list tx with valid RLP but an invalid signature is left with a null SenderAddress,
        // which makes it not-appendable, rather than failing the whole block.
        private void TryRecover(Transaction tx, ReadOnlySpan<byte> encoded, IReleaseSpec releaseSpec)
        {
            try
            {
                Recover(tx, encoded, releaseSpec);
            }
            catch (Exception e) when (e is InvalidDataException or ArgumentException or CryptographicException or RlpReaderException)
            {
                if (_logger.IsTrace) _logger.Trace($"Sender recovery failed for {tx.Hash}: {e.GetType().Name}: {e.Message}");
            }
        }

        /// <remarks>
        /// Every consumer of a recovered sender rests on this store: assigning the <see cref="Address"/> to a
        /// location other threads can see is a release with respect to its own fields, so a reader that sees a
        /// non-null <see cref="Transaction.SenderAddress"/> sees the recovered bytes with it. The only race left
        /// is reading a stale null, which each consumer handles by recovering inline or warming on a later pass.
        /// </remarks>
        private void Recover(Transaction tx, ReadOnlySpan<byte> encoded, IReleaseSpec releaseSpec)
        {
            _ = tx.Hash;
            tx.SenderAddress ??= _ecdsa.RecoverAddress(tx, encoded, !releaseSpec.ValidateChainId);
            RecoverAuthorities(tx, releaseSpec);
            if (tx.SupportsFrames) FrameTxSignatureValidator.RecoverSecp256k1Signers(tx, _ecdsa);
            if (_logger.IsTrace) _logger.Trace($"Recovered {tx.SenderAddress} sender for {tx.Hash}");
        }

        private void RecoverAuthorities(Transaction tx, IReleaseSpec releaseSpec)
        {
            if (!releaseSpec.IsAuthorizationListEnabled
                || !tx.HasAuthorizationList)
            {
                return;
            }

            if (tx.AuthorizationList.Length > 3)
            {
                ParallelUnbalancedWork.For(
                    0,
                    tx.AuthorizationList.Length,
                    (list: tx.AuthorizationList, ecdsa: _ecdsa),
                    static (i, state) =>
                    {
                        AuthorizationTuple tuple = state.list[i];
                        tuple.Authority ??= state.ecdsa.RecoverAddress(tuple);
                        return state;
                    });
            }
            else
            {
                foreach (AuthorizationTuple tuple in tx.AuthorizationList.AsSpan())
                {
                    tuple.Authority ??= _ecdsa.RecoverAddress(tuple);
                }
            }
        }

        /// <summary>
        /// One block's background recovery, and the progress its consumers wait on. Each worker publishes its count
        /// in batches sized from its share of the block and the remainder when it leaves, so the shared counter is
        /// touched a few times per worker rather than once per transaction; completion is pulsed under the gate the
        /// waiters wait on.
        /// </summary>
        /// <remarks>
        /// Until warming starts nothing else competes for the cores, so the recovery starts on
        /// <paramref name="concurrency"/> workers. Once warming follows it (see <see cref="ISenderRecoveryProgress.Follow"/>), the recovery
        /// keeps <paramref name="paceTo"/> workers while it stays ahead of execution, and goes back to
        /// <paramref name="concurrency"/> workers when execution catches up (see <see cref="Pace"/>). Workers claim
        /// transactions from one ascending cursor, so a worker over the target leaves after its current transaction,
        /// and the last worker to leave completes the recovery.
        /// </remarks>
        private sealed class Recovery(RecoverSignatures owner, Hash256 blockHash, Transaction[] txs, byte[][]? encodedTransactions, IReleaseSpec releaseSpec, ParallelUnbalancedWork.WorkerGroup? group, int concurrency, int paceTo, CancellationToken cancellationToken) : IThreadPoolWorkItem, ISenderRecoveryProgress
        {
            /// <summary>
            /// How many times <c>paceTo</c> transactions the recovery may lead execution by before it gives its extra
            /// workers back; the gap to the lead that adds them keeps the target from flapping.
            /// </summary>
            private const int NarrowLeadFactor = 4;

            private readonly object _gate = new();
            private readonly int _progressBatch = Math.Max(1, txs.Length / (concurrency * ProgressPublicationsPerWorker));
            private IBlockProcessingProgress? _processing;
            private int _recovered;
            private int _nextIndex;
            private int _activeWorkers;
            private int _queuedWorkers;
            private int _targetWorkers = int.MaxValue;
            private int _completing;
            private volatile bool _completed;

            public Hash256 BlockHash => blockHash;
            public Transaction[] Transactions => txs;
            public bool IsCompleted => _completed;
            public int Recovered => Volatile.Read(ref _recovered);

            public bool WaitForCompletion(int millisecondsTimeout)
            {
                lock (_gate)
                {
                    return _completed || Monitor.Wait(_gate, millisecondsTimeout);
                }
            }

            /// <inheritdoc/>
            void ISenderRecoveryProgress.Follow(IBlockProcessingProgress processing)
            {
                Volatile.Write(ref _processing, processing);
                Volatile.Write(ref _targetWorkers, paceTo);
            }

            void IThreadPoolWorkItem.Execute()
            {
                try
                {
                    using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(concurrency);
                    // Skip errors: one malformed signature must not abort the parallel loop and leave every
                    // later sender to the processing thread. A null sender still rejects the block.
                    if (txs.Length > 3)
                    {
                        // One claim loop per worker: workers come and go with the pace, so For cannot hand out the
                        // transactions itself.
                        ParallelUnbalancedWork.For(0, concurrency, this, static (_, recovery) =>
                        {
                            recovery.Work(joined: false);
                            return recovery;
                        });
                    }
                    else
                    {
                        Work(joined: false);
                    }
                }
                catch (Exception e)
                {
                    LogFailure(e);
                }
                finally
                {
                    CompleteIfLast();
                }
            }

            private bool IsCancellationRequested => cancellationToken.IsCancellationRequested;

            private void Recover(int i) => owner.TryRecover(txs[i], EncodingAt(encodedTransactions, i), releaseSpec);

            // skipErrors absorbs the malformed signatures, so anything here is unexpected, and its only symptom is the
            // senders left behind falling back to the processing thread. Broad because an escaping exception would go
            // unhandled on the pool thread.
            private void LogFailure(Exception e)
            {
                if (owner._logger.IsError) owner._logger.Error("Early sender recovery failed.", e);
            }

            /// <summary>Claims and recovers transactions until none is left, the recovery is cancelled or the worker is over the target.</summary>
            private void Work(bool joined)
            {
                Interlocked.Increment(ref _activeWorkers);
                if (joined) Interlocked.Decrement(ref _queuedWorkers);
                int pending = 0;
                bool left = false;
                try
                {
                    while (!(left = TryLeave()) && TryRecoverNext())
                    {
                        if (++pending == _progressBatch)
                        {
                            Interlocked.Add(ref _recovered, pending);
                            pending = 0;
                        }

                        Pace();
                    }
                }
                finally
                {
                    if (pending > 0) Interlocked.Add(ref _recovered, pending);
                    // A worker leaving over the target is never the last one: the target is at least one.
                    if (!left)
                    {
                        Interlocked.Decrement(ref _activeWorkers);
                        CompleteIfLast();
                    }
                }
            }

            private void WorkAsJoined()
            {
                try
                {
                    using ParallelUnbalancedWork.WorkerScope workers = ParallelUnbalancedWork.BeginWorkerScope(concurrency);
                    if (_completed) Interlocked.Decrement(ref _queuedWorkers);
                    else Work(joined: true);
                }
                catch (Exception e)
                {
                    LogFailure(e);
                }
            }

            private bool TryLeave()
            {
                int active;
                while ((active = Volatile.Read(ref _activeWorkers)) > Volatile.Read(ref _targetWorkers))
                {
                    if (Interlocked.CompareExchange(ref _activeWorkers, active - 1, active) == active) return true;
                }

                return false;
            }

            /// <summary>
            /// Keeps the recovery at least <c>paceTo</c> transactions ahead of execution: below that lead every worker
            /// recovers, and above <see cref="NarrowLeadFactor"/> times it only <c>paceTo</c> of them do.
            /// </summary>
            private void Pace()
            {
                if (Volatile.Read(ref _processing) is not { } processing) return;

                int lead = Volatile.Read(ref _nextIndex) - Volatile.Read(ref _activeWorkers) - (processing.MainThreadTxIndex + 1);
                if (lead < paceTo) Widen();
                else if (lead > NarrowLeadFactor * paceTo) Volatile.Write(ref _targetWorkers, paceTo);
            }

            private void Widen()
            {
                Volatile.Write(ref _targetWorkers, concurrency);
                while (true)
                {
                    int queued = Volatile.Read(ref _queuedWorkers);
                    if (Volatile.Read(ref _activeWorkers) + queued >= concurrency) return;
                    if (Interlocked.CompareExchange(ref _queuedWorkers, queued + 1, queued) != queued) continue;
                    // Inside a group the joined worker waits for a free runner, so it stays within the budget
                    // warming and execution share.
                    if (group is null) ThreadPool.UnsafeQueueUserWorkItem(static recovery => recovery.WorkAsJoined(), this, preferLocal: false);
                    else group.Queue(new JoinedWorker(this));
                }
            }

            private sealed class JoinedWorker(Recovery recovery) : IThreadPoolWorkItem
            {
                public void Execute() => recovery.WorkAsJoined();
            }

            /// <summary>Recovers the next unclaimed transaction; <c>false</c> once none is left or the recovery is cancelled.</summary>
            private bool TryRecoverNext()
            {
                // Cancellation stops claiming instead of passing the token to For, which throws.
                if (IsCancellationRequested || Volatile.Read(ref _nextIndex) >= txs.Length) return false;

                int i = Interlocked.Increment(ref _nextIndex) - 1;
                if (i >= txs.Length) return false;

                Recover(i);
                return true;
            }

            /// <remarks>
            /// Once no worker is active, every claimed sender has landed and the count is exact. A worker that starts
            /// later finds the cursor spent, or the recovery cancelled, and leaves at once.
            /// </remarks>
            private void CompleteIfLast()
            {
                if (Volatile.Read(ref _activeWorkers) != 0 || Interlocked.Exchange(ref _completing, 1) != 0) return;

                lock (_gate)
                {
                    _completed = true;
                    Monitor.PulseAll(_gate);
                }

                Interlocked.CompareExchange(ref owner._current, null, this);
            }
        }
    }
}
