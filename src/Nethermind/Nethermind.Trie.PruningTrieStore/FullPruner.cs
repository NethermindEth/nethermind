// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable disable warnings

using System;
using System.Diagnostics;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.FullPruning;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Events;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Db.FullPruning;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie.Pruning;

namespace Nethermind.Trie.PruningTrieStore
{
    /// <summary>
    /// Main orchestrator of Full Pruning.
    /// </summary>
    public class FullPruner : IDisposable
    {
        private readonly Func<bool> _canPrune;
        private readonly IFullPruningDb _fullPruningDb;
        private readonly INodeStorageFactory _nodeStorageFactory;
        private readonly INodeStorage _nodeStorage;
        private readonly IPruningTrigger _pruningTrigger;
        private readonly IPruningConfig _pruningConfig;
        private readonly IBlockTree _blockTree;
        private readonly IStateBoundaryWriter _stateBoundary;
        private readonly IStateBoundary _stateBoundaryReader;
        private readonly IStateReader _stateReader;
        private readonly IProcessExitSource _processExitSource;
        private readonly ILogManager _logManager;
        private readonly IChainEstimations _chainEstimations;
        private readonly IDriveInfo? _driveInfo;
        private readonly IPruningTrieStore _trieStore;
        private readonly ILogger _logger;
        private readonly TimeSpan _minimumPruningDelay;
        private DateTime _lastPruning = DateTime.MinValue;
        private long _pruningStartTimestamp;

        public FullPruner(
            IFullPruningDb fullPruningDb,
            INodeStorageFactory nodeStorageFactory,
            INodeStorage mainNodeStorage,
            IPruningTrigger pruningTrigger,
            IPruningConfig pruningConfig,
            IBlockTree blockTree,
            IStateBoundaryWriter stateBoundary,
            IStateBoundary stateBoundaryReader,
            IStateReader stateReader,
            IProcessExitSource processExitSource,
            IChainEstimations chainEstimations,
            IDriveInfo? driveInfo,
            IPruningTrieStore trieStore,
            ILogManager logManager,
            Func<bool> canPrune)
        {
            _canPrune = canPrune;
            _fullPruningDb = fullPruningDb;
            _nodeStorageFactory = nodeStorageFactory;
            _nodeStorage = mainNodeStorage;
            _pruningTrigger = pruningTrigger;
            _pruningConfig = pruningConfig;
            _blockTree = blockTree;
            _stateBoundary = stateBoundary;
            _stateBoundaryReader = stateBoundaryReader;
            _stateReader = stateReader;
            _processExitSource = processExitSource;
            _logManager = logManager;
            _chainEstimations = chainEstimations;
            _trieStore = trieStore;
            _driveInfo = driveInfo;
            _pruningTrigger.Prune += OnPrune;
            _logger = _logManager.GetClassLogger<FullPruner>();
            _minimumPruningDelay = TimeSpan.FromHours(_pruningConfig.FullPruningMinimumDelayHours);
            _fullPruningDb.PruningFinished += RecordPruningMetrics;

            if (_pruningConfig.FullPruningCompletionBehavior != FullPruningCompletionBehavior.None)
            {
                _fullPruningDb.PruningFinished += HandlePruningFinished;
            }
        }

        private void RecordPruningMetrics(object? sender, PruningEventArgs e)
        {
            if (!e.Success) return;

            Db.Metrics.FullPruningLastDurationSeconds = (long)Stopwatch.GetElapsedTime(_pruningStartTimestamp).TotalSeconds;
            Db.Metrics.IncrementFullPruningCount();
        }

        /// <summary>
        /// Is activated by pruning trigger, tries to start full pruning.
        /// </summary>
        private void OnPrune(object? sender, PruningTriggerEventArgs e)
        {
            // Lets assume pruning is in progress
            e.Status = PruningStatus.InProgress;

            if (!_canPrune())
            {
                if (_logger.IsInfo) _logger.Info("Full pruning is delayed while state synchronization is running.");
                e.Status = PruningStatus.Delayed;
            }
            else if (DateTime.UtcNow - _lastPruning < _minimumPruningDelay)
            {
                e.Status = PruningStatus.Delayed;
            }
            // If we are already pruning, we don't need to do anything
            else if (CanStartNewPruning())
            {
                if (_pruningConfig.AvailableSpaceCheckEnabled && !HaveEnoughDiskSpaceToRun())
                {
                    e.Status = PruningStatus.NotEnoughDiskSpace;
                }
                else
                {
                    e.Status = PruningStatus.Starting;

                    _ = RunFullPruning(_processExitSource.Token);
                }
            }
        }

        private Task WaitForMainChainChange(
            Func<OnUpdateMainChainArgs, bool> handler, CancellationToken cancellationToken) =>
            Wait.ForEventCondition<OnUpdateMainChainArgs>(
                cancellationToken,
                (h) => _blockTree.OnUpdateMainChain += h,
                (h) => _blockTree.OnUpdateMainChain -= h,
                (e) => e.WereProcessed && handler(e));

        protected virtual async Task RunFullPruning(CancellationToken cancellationToken)
        {
            IPruningContext? pruningContext = null;

            try
            {
                using (_trieStore.PrepareStableState(cancellationToken))
                {
                    if (_fullPruningDb.TryStartPruning(_pruningConfig.Mode.IsMemory(), out IPruningContext fromDbPruningContext))
                    {
                        pruningContext = fromDbPruningContext;
                    }
                }
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("full pruning failed to start. ", e);
                return;
            }

            if (pruningContext is null) return;

            try
            {
                using CancellationTokenSource lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, pruningContext.Superseded);
                await RunFullPruning(pruningContext, lifetime.Token);
            }
            catch (OperationCanceledException) when (pruningContext.Superseded.IsCancellationRequested)
            {
                if (_logger.IsInfo) _logger.Info("Full pruning copy canceled by an atomic state write.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (_logger.IsInfo) _logger.Info("Full pruning canceled.");
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error("full pruning failed. ", e);
            }
            finally
            {
                pruningContext.Dispose();
            }
        }

        private async Task RunFullPruning(IPruningContext pruningContext, CancellationToken cancellationToken)
        {
            ulong blockToWaitFor = 0;
            await WaitForMainChainChange((e) =>
            {
                if (e.Headers.Count == 0) return false;

                blockToWaitFor = e.Headers[^1].Number;
                if (_logger.IsInfo)
                    _logger.Info($"Full Pruning Ready to start: waiting for state {blockToWaitFor} to be ready.");
                return true;
            }, cancellationToken);

            await WaitForMainChainChange((e) =>
            {
                if (_stateBoundaryReader.BestPersistedState >= blockToWaitFor) return true;
                if (_logger.IsInfo) _logger.Info($"Full Pruning Waiting for state: Current best saved finalized state {_stateBoundaryReader.BestPersistedState}, waiting for state {blockToWaitFor} in order to not lose any cached state.");
                return false;
            }, cancellationToken);

            ulong stateToCopy = _stateBoundaryReader.BestPersistedState.Value;
            ulong blockToPruneAfter = stateToCopy + _pruningConfig.PruningBoundary;

            await WaitForMainChainChange((e) =>
            {
                if (_blockTree.Head?.Number > blockToPruneAfter) return true;
                if (_logger.IsInfo) _logger.Info($"Full Pruning Waiting for block: {blockToPruneAfter} in order to support reorganizations.");
                return false;
            }, cancellationToken);

            BlockHeader? header = _blockTree.FindHeader(stateToCopy);
            if (header is null)
            {
                if (_logger.IsError) _logger.Info($"Header for the state is missing");
                return;
            }

            if (_logger.IsInfo) _logger.Info($"Full Pruning Ready to start: pruning garbage before state {stateToCopy} with root {header.StateRoot}");
            TryCopyTrie(pruningContext, header, stateToCopy, cancellationToken);
        }

        private bool CanStartNewPruning() => _fullPruningDb.CanStartPruning;

        private const long ChainSizeThresholdFactor = 130;

        /// <summary>
        /// Free disk space, in bytes, that full pruning requires before it starts.
        /// </summary>
        /// <returns><c>null</c> when the chain has no pruning-size estimate.</returns>
        public static long? GetRequiredFreeSpace(IChainEstimations chainEstimations) =>
            chainEstimations.PruningSize * ChainSizeThresholdFactor / 100;

        private bool HaveEnoughDiskSpaceToRun()
        {
            if (GetRequiredFreeSpace(_chainEstimations) is not long required)
            {
                if (_logger.IsInfo) _logger.Info("Full Pruning: Chain size estimation is unavailable.");
                return true;
            }

            long available = _driveInfo?.AvailableFreeSpace ?? 0;
            if (available < required)
            {
                if (_logger.IsWarn)
                    _logger.Warn(
                        $"Not enough disk space to run full pruning. Required {required / 1.GB} GB. Have {available / 1.GB} GB");
                return false;
            }
            return true;
        }

        private void HandlePruningFinished(object? sender, PruningEventArgs e)
        {
            switch (_pruningConfig.FullPruningCompletionBehavior)
            {
                case FullPruningCompletionBehavior.AlwaysShutdown:
                case FullPruningCompletionBehavior.ShutdownOnSuccess when e.Success:
                    if (_logger.IsInfo) _logger.Info($"Full Pruning completed {(e.Success ? "successfully" : "unsuccessfully")}, shutting down as requested in the configuration.");
                    _processExitSource.Exit(ExitCodes.Ok);
                    break;
            }
        }

        private void TryCopyTrie(IPruningContext pruning, BlockHeader? baseBlock, ulong stateToCopy, CancellationToken cancellationToken)
        {
            INodeStorage.KeyScheme originalKeyScheme = _nodeStorage.Scheme;
            ICopyTreeVisitor visitor = null;

            try
            {
                _pruningStartTimestamp = Stopwatch.GetTimestamp();
                pruning.MarkStart();

                WriteFlags writeFlags = WriteFlags.DisableWAL;
                if (!_pruningConfig.FullPruningDisableLowPriorityWrites)
                {
                    writeFlags |= WriteFlags.LowPriority;
                }

                INodeStorage targetNodeStorage = _nodeStorageFactory.WrapKeyValueStore(pruning, usePreferredKeyScheme: true);

                if (originalKeyScheme == INodeStorage.KeyScheme.HalfPath && targetNodeStorage.Scheme == INodeStorage.KeyScheme.Hash)
                {
                    // Because of write on read duplication, we can't move from HalfPath to Hash scheme as some of the
                    // read key which are in HalfPath may be written to the new db. This cause a problem as Hash
                    // scheme can be started with some code not tracking path, which will be unable to read these HalfPath
                    // keys.
                    if (_logger.IsWarn) _logger.Warn($"Full pruning from from HalfPath key to Hash key is not supported. Switching to HalfPath key scheme.");
                    targetNodeStorage.Scheme = INodeStorage.KeyScheme.HalfPath;
                }

                if (originalKeyScheme == INodeStorage.KeyScheme.Hash && targetNodeStorage.Scheme == INodeStorage.KeyScheme.HalfPath)
                {
                    if (_logger.IsInfo) _logger.Info($"Converting from Hash key scheme to HalfPath key scheme");

                    if (_pruningConfig.FullPruningMemoryBudgetMb < 8000)
                    {
                        if (_logger.IsWarn) _logger.Warn($"Full pruning memory budget is less than 8 GB. Full pruning from Hash to HalfPath require more memory budget for efficient copy. Consider increasing full pruning memory budget to at least 8GB.");
                    }
                }

                VisitingOptions visitingOptions = new()
                {
                    MaxDegreeOfParallelism = _pruningConfig.FullPruningMaxDegreeOfParallelism,
                    FullScanMemoryBudget = ((long)_pruningConfig.FullPruningMemoryBudgetMb).MiB,
                };
                if (_logger.IsInfo) _logger.Info($"Full pruning started with MaxDegreeOfParallelism: {visitingOptions.MaxDegreeOfParallelism} and FullScanMemoryBudget: {visitingOptions.FullScanMemoryBudget}");

                visitor = targetNodeStorage.Scheme == INodeStorage.KeyScheme.Hash
                    ? CopyTree<NoopTreePathContextWithStorage>(baseBlock, targetNodeStorage, writeFlags, visitingOptions, cancellationToken)
                    : CopyTree<TreePathContextWithStorage>(baseBlock, targetNodeStorage, writeFlags, visitingOptions, cancellationToken);

                if (!cancellationToken.IsCancellationRequested)
                {
                    visitor.Finish();

                    // Advance the state-availability floor before swapping. The FullPruningDb
                    // mirrors this write into the cloning DB, so after Commit() the new live DB
                    // has the marker atomically with the swap — a crash in between cannot leave
                    // the new DB live without the floor.
                    _stateBoundary.OldestStateBlock = stateToCopy;

                    using (_trieStore.PrepareStableState(cancellationToken))
                    {
                        pruning.Commit();
                    }

                    _nodeStorage.Scheme = targetNodeStorage.Scheme;
                    _lastPruning = DateTime.UtcNow;
                }
            }
            catch (Exception e)
            {
                _logger.Error("Error during pruning. ", e);
                _nodeStorage.Scheme = originalKeyScheme;
                throw;
            }
            finally
            {
                visitor?.Dispose();
            }
        }

        private ICopyTreeVisitor CopyTree<TContext>(
            BlockHeader? baseBlock,
            INodeStorage targetNodeStorage,
            WriteFlags writeFlags,
            VisitingOptions visitingOptions,
            CancellationToken cancellationToken
        ) where TContext : struct, ITreePathContextWithStorage, INodeContext<TContext>
        {
            CopyTreeVisitor<TContext> copyTreeVisitor = new(targetNodeStorage, writeFlags, _logManager, cancellationToken);
            _stateReader.RunTreeVisitor(copyTreeVisitor, baseBlock, visitingOptions);
            return copyTreeVisitor;
        }

        public void Dispose()
        {
            _pruningTrigger.Prune -= OnPrune;
            _fullPruningDb.PruningFinished -= HandlePruningFinished;
            _fullPruningDb.PruningFinished -= RecordPruningMetrics;
        }
    }
}
