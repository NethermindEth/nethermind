// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NonBlocking;

namespace Nethermind.Synchronization.FastSync
{
    public class TreeSync
    {
        public const int AlreadySavedCapacity = MemorySizes.MiB;
        public const int MaxRequestSize = 384; // TODO: Consider using peer-specific limits from NodeStats

        private const StateSyncBatch EmptyBatch = null;

        /// <summary>The deepest path below a state leaf at which healing removes a node an earlier root left.</summary>
        /// <remarks>
        /// A node deeper on the path of an account needs two account hashes sharing 16 bytes, which takes about 2^64
        /// hashes to find, so checking all 64 nibbles would only cost reads.
        /// </remarks>
        private const int DeepestStateLeafPathChecked = 32;

        private static readonly AccountDecoder AccountDecoder = new();

        private readonly DetailedProgress _data;
        private readonly IPendingSyncItems _pendingItems;

        private readonly Hash256 _fastSyncProgressKey = Keccak.Zero;

        private DateTime _lastReview = DateTime.UtcNow;
        private DateTime _currentSyncStart;
        private long _currentSyncStartSecondsInSync;

        private DateTime _lastResetRoot = DateTime.UtcNow - TimeSpan.FromHours(1);
        private readonly TimeSpan _minTimeBetweenReset = TimeSpan.FromMinutes(2);

        // Serialize state/storage writes with cleanup. Plain existence checks stay outside the lock, while a
        // recheck and the mismatched-node removal take the read side so they cannot overlap a write.
        private readonly ReaderWriterLockSlim _stateDbLock = new();
        private readonly ReaderWriterLockSlim _codeDbLock = new();

        private Hash256 _rootNode = Keccak.EmptyTreeHash;
        private int _rootSaved;

        public bool IsRootSaved => _rootSaved == 1;
        public bool IsRootComplete => _rootSaved == 1 || _rootNode == Keccak.EmptyTreeHash
            || _store.NodeExists(null, TreePath.Empty, _rootNode);
        public bool CanFinalize(BlockHeader roundPivot) => IsRootComplete && _stateSyncPivot.CanFinalize(roundPivot);

        private readonly ILogger _logger;
        private readonly IDb _codeDb;
        private readonly ITreeSyncStore _store;
        private readonly IBlockTree _blockTree;
        private readonly IStateSyncPivot _stateSyncPivot;

        // SimpleDispatcher.Run drains in-flight workers before returning, and StateSyncRunner
        // only resets / cleans up outside dispatcher.Run — the drain is the sole barrier.
        private readonly ConcurrentDictionary<StateSyncBatch, object?> _ongoingRequests = new();
        private readonly Dictionary<StateSyncItem.NodeKey, HashSet<DependentItem>> _dependencies = [];
        private LruKeyCache<StateSyncItem.NodeKey> _alreadySavedNode = new(AlreadySavedCapacity, "saved nodes");
        private LruKeyCache<ValueHash256> _alreadySavedCode = new(AlreadySavedCapacity, "saved nodes");
        private ConcurrentDictionary<StateSyncItem.NodeKey, byte[]> _previouslyPendingItems = new();
        private ConcurrentDictionary<StateSyncItem.NodeKey, byte[]> _newPendingItems = new();

        private BranchProgress _branchProgress;
        private int _hintsToResetRoot;
        private ulong _blockNumber;

        public TreeSync([KeyFilter(DbNames.Code)] IDb codeDb, ITreeSyncStore store, IBlockTree blockTree, IStateSyncPivot stateSyncPivot, ISyncConfig syncConfig, ILogManager logManager)
        {
            _codeDb = codeDb ?? throw new ArgumentNullException(nameof(codeDb));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _blockTree = blockTree ?? throw new ArgumentNullException(nameof(blockTree));
            _stateSyncPivot = stateSyncPivot;

            _logger = logManager?.GetClassLogger<TreeSync>() ?? throw new ArgumentNullException(nameof(logManager));

            byte[] progress = _codeDb.Get(_fastSyncProgressKey);
            _data = new DetailedProgress(_blockTree.NetworkId, progress, syncConfig.SnapSync);
            _pendingItems = new PendingSyncItems(syncConfig.SnapSync);
            _branchProgress = new BranchProgress(0, _logger);
        }

        public async Task<StateSyncBatch?> PrepareRequest()
        {
            try
            {
                // TODO: Consider using peer-specific request limits from NodeStats instead of fixed MaxRequestSize
                List<StateSyncItem> requestItems = _pendingItems.TakeBatch(MaxRequestSize);
                LogRequestInfo(requestItems);

                long secondsInCurrentSync = (long)(DateTime.UtcNow - _currentSyncStart).TotalSeconds;

                if (requestItems.Count > 0)
                {
                    StateSyncBatch result = new(_rootNode, requestItems[0].NodeDataType, requestItems);

                    Interlocked.Add(ref _data.RequestedNodesCount, result.RequestedNodes.Count);
                    Interlocked.Exchange(ref _data.SecondsInSync, _currentSyncStartSecondsInSync + secondsInCurrentSync);

                    if (_logger.IsTrace) _logger.Trace($"After preparing a request of {requestItems.Count} from ({_pendingItems.Description}) nodes | {_dependencies.Count}");
                    if (_logger.IsTrace) _logger.Trace($"Adding pending request {result}");
                    _ongoingRequests.TryAdd(result, null);

                    Interlocked.Increment(ref Metrics.StateSyncRequests);
                    return await Task.FromResult(result);
                }

                if (requestItems.Count == 0 && secondsInCurrentSync >= Timeouts.Eth.TotalSeconds)
                {
                    // trying to reproduce past behaviour where we can recognize the transition time this way
                    Interlocked.Increment(ref _hintsToResetRoot);
                }

                return await Task.FromResult(EmptyBatch);
            }
            catch (Exception e)
            {
                _logger.Error("Error when preparing a batch", e);
                return await Task.FromResult(EmptyBatch);
            }
        }

        public SyncResponseHandlingResult HandleResponse(StateSyncBatch? batch, PeerInfo? peerInfo = null)
        {
            if (batch == EmptyBatch)
            {
                if (_logger.IsError) _logger.Error("Received empty batch as a response");
                return SyncResponseHandlingResult.InternalError;
            }

            if (_logger.IsTrace) _logger.Trace($"Removing pending request {batch}");

            try
            {
                try
                {
                    if (!_ongoingRequests.TryRemove(batch, out _))
                    {
                        if (_logger.IsDebug) _logger.Debug($"Cannot remove pending request {batch}");
                        return SyncResponseHandlingResult.OK;
                    }

                    int requestLength = batch.RequestedNodes?.Count ?? 0;
                    int responseLength = batch.Responses?.Count ?? 0;

                    void AddAgainAllItems()
                    {
                        for (int i = 0; i < requestLength; i++)
                        {
                            AddNodeToPending(batch.RequestedNodes![i], null, "missing", true);
                        }
                    }

                    if (DateTime.UtcNow - _lastReview > TimeSpan.FromSeconds(60))
                    {
                        _lastReview = DateTime.UtcNow;
                        string reviewMessage = _pendingItems.RecalculatePriorities();
                        if (_logger.IsDebug) _logger.Debug(reviewMessage);
                    }

                    long startTime = Stopwatch.GetTimestamp();

                    bool isMissingRequestData = batch.RequestedNodes is null;
                    if (isMissingRequestData)
                    {
                        Interlocked.Increment(ref _hintsToResetRoot);

                        AddAgainAllItems();
                        if (_logger.IsWarn) _logger.Warn("Batch response had invalid format");
                        Interlocked.Increment(ref _data.InvalidFormatCount);
                        return SyncResponseHandlingResult.InternalError;
                    }

                    if (peerInfo is null)
                    {
                        AddAgainAllItems();
                        if (_logger.IsTrace) _logger.Trace("Batch was not assigned to any peer.");
                        Interlocked.Increment(ref _data.NotAssignedCount);
                        return SyncResponseHandlingResult.NotAssigned;
                    }

                    if (batch.Responses is null)
                    {
                        AddAgainAllItems();
                        if (_logger.IsTrace) _logger.Trace($"Peer {peerInfo:hide} failed to satisfy request.");
                        Interlocked.Increment(ref _data.NoResponseCount);
                        return SyncResponseHandlingResult.LesserQuality;
                    }

                    if (_logger.IsTrace)
                        _logger.Trace($"Received node data - {responseLength} items in response to {requestLength}");
                    int nonEmptyResponses = 0;
                    int invalidNodes = 0;
                    for (int i = 0; i < batch.RequestedNodes!.Count; i++)
                    {
                        StateSyncItem currentStateSyncItem = batch.RequestedNodes[i];

                        /* if the peer has limit on number of requests in a batch then the response will possibly be
                           shorter than the request */
                        if (batch.Responses.Count < i + 1)
                        {
                            AddNodeToPending(currentStateSyncItem, null, "missing", true);
                            continue;
                        }

                        /* if the peer does not have details of this particular node */
                        ReadOnlySpan<byte> currentResponseSpan = batch.Responses[i];
                        if (currentResponseSpan.IsEmpty)
                        {
                            AddNodeToPending(batch.RequestedNodes[i], null, "missing", true);
                            continue;
                        }

                        /* node sent data that is not consistent with its hash - it happens surprisingly often */
                        if (!ValueKeccak.Compute(currentResponseSpan).BytesAsSpan
                                .SequenceEqual(currentStateSyncItem.Hash.Bytes))
                        {
                            AddNodeToPending(currentStateSyncItem, null, "missing", true);
                            if (_logger.IsTrace)
                                _logger.Trace(
                                    $"Peer sent invalid data (batch {requestLength}->{responseLength}) of length {batch.Responses[i].Length} of type {batch.RequestedNodes[i].NodeDataType} at level {batch.RequestedNodes[i].Level} of type {batch.RequestedNodes[i].NodeDataType} Keccak({batch.Responses[i].ToArray().ToHexString()}) != {batch.RequestedNodes[i].Hash}");
                            invalidNodes++;
                            continue;
                        }

                        byte[] currentResponseItem = currentResponseSpan.ToArray();
                        nonEmptyResponses++;
                        NodeDataType nodeDataType = currentStateSyncItem.NodeDataType;
                        if (nodeDataType == NodeDataType.Code)
                        {
                            SaveNode(currentStateSyncItem, currentResponseItem);
                            continue;
                        }

                        HandleTrieNode(currentStateSyncItem, currentResponseItem, ref invalidNodes);
                    }

                    Interlocked.Add(ref _data.ConsumedNodesCount, nonEmptyResponses);
                    StoreProgressInDb();

                    if (_logger.IsTrace)
                        _logger.Trace(
                            $"After handling response (non-empty responses {nonEmptyResponses}) of {batch.RequestedNodes.Count} from ({_pendingItems.Description}) nodes");

                    /* magic formula is ratio of our desired batch size - 1024 to Geth max batch size 384 times some missing nodes ratio */
                    bool isEmptish = (decimal)nonEmptyResponses / Math.Max(requestLength, 1) < 384m / 1024m * 0.75m;
                    if (isEmptish)
                    {
                        Interlocked.Increment(ref _hintsToResetRoot);
                        Interlocked.Increment(ref _data.EmptishCount);
                    }
                    else
                    {
                        Interlocked.Exchange(ref _hintsToResetRoot, 0);
                    }

                    /* here we are very forgiving for Geth nodes that send bad data fast */
                    bool isBadQuality = nonEmptyResponses > 64 &&
                                        (decimal)invalidNodes / Math.Max(requestLength, 1) > 0.50m;
                    if (isBadQuality) Interlocked.Increment(ref _data.BadQualityCount);

                    bool isEmpty = nonEmptyResponses == 0 && !isBadQuality;
                    if (isEmpty)
                    {
                        if (_logger.IsDebug)
                            _logger.Debug(
                                $"Peer sent no data in response to a request of length {batch.RequestedNodes.Count}");
                        return SyncResponseHandlingResult.NoProgress;
                    }

                    if (!isEmptish && !isBadQuality)
                    {
                        Interlocked.Increment(ref _data.OkCount);
                    }

                    SyncResponseHandlingResult result = isEmptish
                        ? SyncResponseHandlingResult.Emptish
                        : isBadQuality
                            ? SyncResponseHandlingResult.LesserQuality
                            : SyncResponseHandlingResult.OK;

                    _data.DisplayProgressReport(_ongoingRequests.Count, _branchProgress, _logger);

                    long elapsedTime = (long)Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;

                    if (Stopwatch.GetElapsedTime(startTime).TotalMilliseconds > 250)
                    {
                        if (_logger.IsDebug)
                            _logger.Debug(
                                $"Handle watch {elapsedTime:N0}, DB reads {_data.DbChecks - _data.LastDbReads}, ratio {(decimal)elapsedTime / Math.Max(1, _data.DbChecks - _data.LastDbReads)}");
                    }

                    _data.LastDbReads = _data.DbChecks;

                    Interlocked.Add(ref _data.HandledNodesCount, nonEmptyResponses);
                    return result;
                }
                finally
                {
                    batch.Dispose();
                }
            }
            catch (Exception e)
            {
                _logger.Error("Error when handling state sync response", e);
                return SyncResponseHandlingResult.InternalError;
            }
        }

        public bool IsSyncRoundFinished()
        {
            if (_stateSyncPivot.CheckForInvalidTarget() is not null) return true;

            if (_rootSaved == 1)
            {
                if (_logger.IsInfo) _logger.Info("StateNode sync: falling asleep - root saved");
                return true;
            }

            if (_rootNode == Keccak.EmptyTreeHash)
            {
                if (_logger.IsDebug) _logger.Debug("StateNode sync: falling asleep - root is empty tree");
                return true;
            }

            BlockHeader? pivotHeader = _stateSyncPivot.GetPivotHeader();
            if (pivotHeader is null || pivotHeader.StateRoot != _rootNode)
            {
                if (_logger.IsDebug) _logger.Debug("StateNode sync: falling asleep - updating state root");
                return true;
            }

            if (_hintsToResetRoot >= 32 && DateTime.UtcNow - _lastResetRoot > _minTimeBetweenReset)
            {
                if (_logger.IsDebug) _logger.Debug("StateNode sync: falling asleep - many missing responses");
                _stateSyncPivot.UpdateHeaderForcefully();
                return true;
            }

            bool rootNodeKeyExists;
            try
            {
                // it finished downloading
                rootNodeKeyExists = _store.NodeExists(null, TreePath.Empty, _rootNode);
            }
            catch (ObjectDisposedException)
            {
                return true;
            }

            if (rootNodeKeyExists)
            {
                return true;
            }

            return false;
        }

        public void FinalizeSync(BlockHeader pivotHeader, CancellationToken cancellationToken) => _store.FinalizeSync(pivotHeader, cancellationToken);

        public bool HasStagedRoot(BlockHeader pivotHeader) => _store.HasStagedRoot(pivotHeader);

        public void PublishVerifiedRoot(BlockHeader pivotHeader) => _store.PublishVerifiedRoot(pivotHeader);

        public void ReleaseVerifiedRoot() => _store.ReleaseVerifiedRoot();

        public bool VerifyState(BlockHeader pivotHeader, CancellationToken cancellationToken) =>
            _store.VerifyState(pivotHeader, cancellationToken);

        public void ResetStateRoot() => ResetStateRoot(_blockNumber, _rootNode);

        public BlockHeader? ResetStateRootToBestSuggested()
        {
            _stateSyncPivot.UpdateHeaderForcefully();

            BlockHeader headerForState = _stateSyncPivot.GetPivotHeader();

            if (headerForState is null)
            {
                if (_logger.IsDebug) _logger.Debug($"State pivot header not known.");
                return null;
            }
            if (_logger.IsInfo) _logger.Info($"Starting the node data sync from the {headerForState.ToString(BlockHeader.Format.Short)} {headerForState.StateRoot} root");

            ResetStateRoot(headerForState.Number, headerForState.StateRoot!);
            return headerForState;
        }

        private void ResetStateRoot(ulong blockNumber, Hash256 stateRoot)
        {
            _lastResetRoot = DateTime.UtcNow;
            Interlocked.Exchange(ref _hintsToResetRoot, 0);

            if (_logger.IsInfo) _logger.Info($"Setting state sync state root to {blockNumber} {stateRoot}");
            _currentSyncStart = DateTime.UtcNow;
            _currentSyncStartSecondsInSync = _data.SecondsInSync;

            _data.LastReportTime = (DateTime.UtcNow, DateTime.UtcNow);
            _data.LastSavedNodesCount = _data.SavedNodesCount;
            _data.LastRequestedNodesCount = _data.RequestedNodesCount;
            if (_rootNode != stateRoot)
            {
                _branchProgress = new BranchProgress(blockNumber, _logger);
                _blockNumber = blockNumber;
                _rootNode = stateRoot;
                lock (_dependencies)
                {
                    // Swap the pending items
                    _previouslyPendingItems.Clear();
                    (_newPendingItems, _previouslyPendingItems) = (_previouslyPendingItems, _newPendingItems);
                    _dependencies.Clear();
                }

                if (_logger.IsDebug) _logger.Debug($"Clearing node stacks ({_pendingItems.Description})");
                _pendingItems.Clear();
                Interlocked.Exchange(ref _rootSaved, 0);

                // A store keyed by path (flat) replaces a node found saved in an earlier round once a later root saves
                // another node at its path, so a node found saved before has to be looked up again at the new root.
                _alreadySavedNode = new(AlreadySavedCapacity, "saved nodes");
            }
            else
            {
                foreach ((StateSyncBatch pendingRequest, _) in _ongoingRequests)
                {
                    // re-add the pending request
                    for (int i = 0; i < pendingRequest.RequestedNodes?.Count; i++)
                    {
                        AddNodeToPending(pendingRequest.RequestedNodes[i], null, "pending request", true);
                    }

                    pendingRequest.Dispose();
                }
            }

            _ongoingRequests.Clear();

            bool hasOnlyRootNode = false;

            if (_rootNode != Keccak.EmptyTreeHash)
            {
                if (_pendingItems.Count == 1)
                {
                    // state root can only be located on state stream
                    StateSyncItem? potentialRoot = _pendingItems.PeekState();
                    if (potentialRoot?.Hash == _rootNode)
                    {
                        hasOnlyRootNode = true;
                    }
                }

                if (!hasOnlyRootNode)
                {
                    AddNodeToPending(new StateSyncItem(_rootNode, null, TreePath.Empty, NodeDataType.State), null, "initial");
                }
            }
        }

        public DetailedProgress GetDetailedProgress() => _data;

        private AddNodeResult AddNodeToPending(StateSyncItem syncItem, DependentItem? dependentItem, string reason, bool retry = false)
        {
            if (!retry)
            {
                if (syncItem.Level <= 2)
                {
                    _branchProgress.ReportSynced(syncItem, NodeProgressState.Requested);
                }

                if (syncItem.NodeDataType == NodeDataType.Code && _alreadySavedCode.Get(syncItem.Hash))
                {
                    Interlocked.Increment(ref _data.CheckWasCached);
                    if (_logger.IsTrace) _logger.Trace($"Node already in the DB - skipping {syncItem.Hash}");
                    _branchProgress.ReportSynced(syncItem, NodeProgressState.AlreadySaved);
                    return AddNodeResult.AlreadySaved;
                }

                if (syncItem.NodeDataType != NodeDataType.Code && _alreadySavedNode.Get(syncItem.Key))
                {
                    Interlocked.Increment(ref _data.CheckWasCached);
                    if (_logger.IsTrace) _logger.Trace($"Node already in the DB - skipping {syncItem.Hash}");
                    _branchProgress.ReportSynced(syncItem, NodeProgressState.AlreadySaved);
                    return AddNodeResult.AlreadySaved;
                }

                // Keep the common existence check outside the lock: queueing every lookup behind each node write made
                // healing run about one request at a time. Stores that report a possible mismatch recheck below under
                // the read lock, where cleanup is serialized with writes.
                bool keyExists;
                bool mayHaveMismatchedNode = false;
                Interlocked.Increment(ref _data.DbChecks);
                if (syncItem.NodeDataType == NodeDataType.Code)
                {
                    keyExists = _codeDb.KeyExists(syncItem.Hash);
                }
                else
                {
                    keyExists = _store.NodeExists(syncItem.Address, syncItem.Path, syncItem.Hash, out mayHaveMismatchedNode);
                }

                if (!keyExists && syncItem.NodeDataType != NodeDataType.Code && mayHaveMismatchedNode)
                {
                    // A node is saved only once its children are, so a round that moves on to a new root in between
                    // leaves the node of an earlier root over children it changed, which a store keyed by path keeps
                    // at the same path. Removing it makes a later root that has it again go down through it. Keep the
                    // protected recheck and cleanup together so a node saved after the fast-path check is retained.
                    _stateDbLock.EnterReadLock();
                    try
                    {
                        keyExists = _store.NodeExistsOrRemoveMismatchedNode(syncItem.Address, syncItem.Path, syncItem.Hash);
                    }
                    finally
                    {
                        _stateDbLock.ExitReadLock();
                    }
                }

                if (keyExists)
                {
                    if (_logger.IsTrace) _logger.Trace($"Node already in the DB - skipping {syncItem.Hash}");

                    if (syncItem.NodeDataType == NodeDataType.Code)
                    {
                        _alreadySavedCode.Set(syncItem.Hash);
                    }
                    else
                    {
                        _alreadySavedNode.Set(syncItem.Key);
                    }

                    Interlocked.Increment(ref _data.StateWasThere);
                    _branchProgress.ReportSynced(syncItem, NodeProgressState.AlreadySaved);
                    return AddNodeResult.AlreadySaved;
                }

                Interlocked.Increment(ref _data.StateWasNotThere);

                bool isAlreadyRequested;
                lock (_dependencies)
                {
                    isAlreadyRequested = _dependencies.ContainsKey(syncItem.Key);
                    if (dependentItem is not null)
                    {
                        if (_logger.IsTrace) _logger.Trace($"Adding dependency {syncItem.Hash} -> {dependentItem.SyncItem.Hash}");
                        AddDependency(syncItem.Key, dependentItem);
                    }
                }

                /* same items can have same hashes and we only need them once
                 * there is an issue when we have an item, we add it to dependencies, then we request it and the request times out
                 * and we never request it again because it was already on the dependencies list */
                if (isAlreadyRequested)
                {
                    Interlocked.Increment(ref _data.CheckWasInDependencies);
                    if (_logger.IsTrace) _logger.Trace($"Node already requested - skipping {syncItem.Hash}");
                    return AddNodeResult.AlreadyRequested;
                }
            }

            if (_previouslyPendingItems.TryRemove(syncItem.Key, out byte[] responseBytes))
            {
                if (_logger.IsTrace) _logger.Trace($"Using cache for key {syncItem.Key}");
                int invalidNodes = 0;
                HandleTrieNode(syncItem, responseBytes, ref invalidNodes);
                Debug.Assert(invalidNodes == 0);
                return AddNodeResult.AlreadyRequested;
            }

            _pendingItems.PushToSelectedStream(syncItem, _branchProgress.LastProgress);
            if (_logger.IsTrace) _logger.Trace($"Added a node {syncItem.Hash} - {reason}");
            return AddNodeResult.Added;
        }

        private void PossiblySaveDependentNodes(StateSyncItem.NodeKey key)
        {
            List<DependentItem> nodesToSave = [];
            lock (_dependencies)
            {
                if (_dependencies.TryGetValue(key, out HashSet<DependentItem> value))
                {
                    HashSet<DependentItem> dependentItems = value;

                    if (_logger.IsTrace)
                    {
                        string nodeNodes = dependentItems.Count == 1 ? "node" : "nodes";
                        _logger.Trace($"{dependentItems.Count} {nodeNodes} dependent on {key}");
                    }

                    foreach (DependentItem dependentItem in dependentItems)
                    {
                        if (dependentItem.ResolveDependency())
                        {
                            nodesToSave.Add(dependentItem);
                        }
                    }

                    _dependencies.Remove(key);
                }
                else
                {
                    if (_logger.IsTrace) _logger.Trace($"No nodes dependent on {key}");
                }
            }

            foreach (DependentItem dependentItem in nodesToSave)
            {
                if (dependentItem.IsAccount) Interlocked.Increment(ref _data.SavedAccounts);
                SaveNode(dependentItem.SyncItem, dependentItem.Value);
            }
        }

        private void SaveNode(StateSyncItem syncItem, byte[] data)
        {
            _newPendingItems.TryRemove(syncItem.Key, out byte[] _);
            if (syncItem.IsRoot)
            {
                if (!VerifyStorageUpdated(syncItem, data))
                {
                    // If storage that should be updated is not updated, skip saving this root node.
                    // Add it as dependent items of the missing storage which should get fetched later.
                    return;
                }
            }

            if (_logger.IsTrace) _logger.Trace($"SAVE {new string('+', syncItem.Level * 2)}{syncItem.NodeDataType.ToString().ToUpperInvariant()} {syncItem.Hash}");
            Interlocked.Increment(ref _data.SavedNodesCount);
            switch (syncItem.NodeDataType)
            {
                case NodeDataType.State:
                    {
                        Interlocked.Increment(ref _data.SavedStateCount);
                        _stateDbLock.EnterWriteLock();
                        try
                        {
                            Interlocked.Add(ref _data.DataSize, data.Length);
                            Interlocked.Increment(ref Metrics.SyncedStateTrieNodes);

                            _store.SaveNode(syncItem.Address, syncItem.Path, syncItem.Hash, data);
                        }
                        finally
                        {
                            _stateDbLock.ExitWriteLock();
                        }

                        break;
                    }
                case NodeDataType.Storage:
                    {
                        Interlocked.Increment(ref _data.SavedStorageCount);

                        _stateDbLock.EnterWriteLock();
                        try
                        {
                            Interlocked.Add(ref _data.DataSize, data.Length);
                            Interlocked.Increment(ref Metrics.SyncedStorageTrieNodes);
                            _store.SaveNode(syncItem.Address, syncItem.Path, syncItem.Hash, data);
                        }
                        finally
                        {
                            _stateDbLock.ExitWriteLock();
                        }

                        break;
                    }
                case NodeDataType.Code:
                    {
                        Interlocked.Increment(ref _data.SavedCode);
                        _codeDbLock.EnterWriteLock();
                        try
                        {
                            Interlocked.Add(ref _data.DataSize, data.Length);
                            Interlocked.Increment(ref Metrics.SyncedCodes);
                            _codeDb.Set(syncItem.Hash, data);
                        }
                        finally
                        {
                            _codeDbLock.ExitWriteLock();
                        }

                        break;
                    }
            }

            if (syncItem.IsRoot)
            {
                if (_logger.IsInfo) _logger.Info($"Saving root {syncItem.Hash} of {_branchProgress.CurrentSyncBlock}");

                _codeDb.Flush();

                Interlocked.Exchange(ref _rootSaved, 1);
            }

            _branchProgress.ReportSynced(syncItem.Level, syncItem.ParentBranchChildIndex, syncItem.BranchChildIndex, syncItem.NodeDataType, NodeProgressState.Saved);
            PossiblySaveDependentNodes(syncItem.Key);
        }

        private bool VerifyStorageUpdated(StateSyncItem item, byte[] value)
        {
            DependentItem dependentItem = new(item, value, _stateSyncPivot.UpdatedStorages.Count);
            bool isComplete = dependentItem.Counter == 0;

            using ITreeSyncVerificationContext verificationContext = _store.CreateVerificationContext(value);

            if (_logger.IsDebug) _logger.Debug($"Checking {_stateSyncPivot.UpdatedStorages.Count} updated storages");

            foreach (Hash256 updatedAddress in _stateSyncPivot.UpdatedStorages)
            {
                Account? account = verificationContext.GetAccount(updatedAddress);

                // Account may be null if it was deleted in the final state. In both the deleted
                // and empty-storage-root cases, any flat storage entries written earlier in sync
                // must be cleared to avoid stale slots.
                if (account is null || account.StorageRoot == Keccak.EmptyTreeHash)
                {
                    if (_logger.IsDebug) _logger.Debug($"Storage {updatedAddress} is empty or account deleted, ensuring flat storage cleared");
                    _store.EnsureStorageEmpty(updatedAddress);
                    isComplete |= dependentItem.ResolveDependency();
                }
                else if (AddNodeToPending(new StateSyncItem(account.StorageRoot, updatedAddress, TreePath.Empty, NodeDataType.Storage), dependentItem, "incomplete storage") == AddNodeResult.Added)
                {
                    if (_logger.IsDebug) _logger.Debug($"Storage {updatedAddress} missing correct storage root {account.StorageRoot}");
                }
                else
                {
                    if (_logger.IsDebug) _logger.Debug($"Storage {updatedAddress} is ok");
                    isComplete |= dependentItem.ResolveDependency();
                }
            }

            if (!isComplete)
            {
                if (_logger.IsDebug) _logger.Debug($"Queued extra {dependentItem.Counter} items for storage repair..");
            }
            else
            {
                if (_logger.IsDebug) _logger.Debug($"Storage OK");
            }

            return isComplete;
        }

        public void VerifyPostSyncCleanUp()
        {
            lock (_dependencies)
            {
                if (_dependencies.Count != 0)
                {
                    if (_logger.IsError) _logger.Error($"POSSIBLE FAST SYNC CORRUPTION | Dependencies hanging after the root node saved - count: {_dependencies.Count}, first: {_dependencies.Keys.First()}");
                }

                // Cleared in place, as the dictionary is the lock target; trimmed, as clearing keeps its capacity.
                _dependencies.Clear();
                _dependencies.TrimExcess();
            }

            if (_pendingItems.Count != 0)
            {
                if (_logger.IsError) _logger.Error($"POSSIBLE FAST SYNC CORRUPTION | Nodes left after the root node saved - count: {_pendingItems.Count}");
            }

            CleanupMemory();
        }

        /// <remarks>
        /// The saved-node caches are replaced rather than cleared, as clearing keeps their capacity, which grows to tens
        /// of megabytes during a sync and would otherwise stay allocated for the life of the process.
        /// </remarks>
        private void CleanupMemory()
        {
            _ongoingRequests.Clear();
            _alreadySavedNode = new(AlreadySavedCapacity, "saved nodes");
            _alreadySavedCode = new(AlreadySavedCapacity, "saved nodes");
            if (_rootSaved == 1)
            {
                _previouslyPendingItems.Clear();
                _newPendingItems.Clear();
            }
        }

        private void StoreProgressInDb()
        {
            byte[] serializedData = _data.Serialize();
            _stateDbLock.EnterWriteLock();
            try
            {
                _codeDbLock.EnterWriteLock();
                try
                {
                    _codeDb[_fastSyncProgressKey.Bytes] = serializedData;
                }
                finally
                {
                    _codeDbLock.ExitWriteLock();
                }
            }
            finally
            {
                _stateDbLock.ExitWriteLock();
            }
        }

        private void HandleTrieNode(StateSyncItem currentStateSyncItem, byte[] currentResponseItem, ref int invalidNodes)
        {
            NodeDataType nodeDataType = currentStateSyncItem.NodeDataType;
            TreePath path = currentStateSyncItem.Path;

            TrieNode trieNode = new(NodeType.Unknown, currentResponseItem);
            trieNode.ResolveNode(NullTrieNodeResolver.Instance, path); // TODO: will this work now?
            switch (trieNode.NodeType)
            {
                case NodeType.Unknown:
                    invalidNodes++;
                    if (_logger.IsError) _logger.Error($"Node {currentStateSyncItem.Hash} resolved to {nameof(NodeType.Unknown)}");
                    break;
                case NodeType.Branch:
                    // Note the counter is set to 16 first before decrementing at each loop. This is because it is possible
                    // than the node is downloaded during the loop which may trigger a save on this node.
                    DependentItem dependentBranch = new(currentStateSyncItem, currentResponseItem, 16);
                    bool isBranchComplete = false;

                    TreePath parentPath = currentStateSyncItem.Path;

                    for (int childIndex = 15; childIndex >= 0; childIndex--)
                    {
                        Hash256? childHash = trieNode.GetChildHash(childIndex);

                        if (childHash is not null)
                        {
                            TreePath childPath = parentPath.Append(childIndex);

                            AddNodeResult addChildResult = AddNodeToPending(
                                new StateSyncItem(childHash, currentStateSyncItem.Address, childPath, nodeDataType, currentStateSyncItem.Level + 1, CalculateRightness(trieNode.NodeType, currentStateSyncItem, childIndex))
                                {
                                    BranchChildIndex = (short)childIndex,
                                    ParentBranchChildIndex = currentStateSyncItem.BranchChildIndex
                                },
                                dependentBranch,
                                "branch child");

                            if (addChildResult != AddNodeResult.AlreadySaved)
                            {
                            }
                            else
                            {
                                _branchProgress.ReportSynced(currentStateSyncItem.Level + 1, currentStateSyncItem.BranchChildIndex, childIndex, currentStateSyncItem.NodeDataType, NodeProgressState.AlreadySaved);
                                isBranchComplete |= dependentBranch.ResolveDependency();
                            }
                        }
                        else
                        {
                            _branchProgress.ReportSynced(currentStateSyncItem.Level + 1, currentStateSyncItem.BranchChildIndex, childIndex, currentStateSyncItem.NodeDataType, NodeProgressState.Empty);
                            isBranchComplete |= dependentBranch.ResolveDependency();
                        }
                    }

                    if (isBranchComplete)
                    {
                        SaveNode(currentStateSyncItem, currentResponseItem);
                    }
                    else
                    {
                        _newPendingItems.TryAdd(currentStateSyncItem.Key, currentResponseItem);
                    }

                    break;
                case NodeType.Extension:
                    Hash256? next = trieNode.GetChild(NullTrieNodeResolver.Instance, ref path, 0)?.Keccak;
                    if (next is not null)
                    {
                        DependentItem dependentItem = new(currentStateSyncItem, currentResponseItem, 1);

                        // Add nibbles to StateSyncItem.PathNibbles
                        TreePath childPath = currentStateSyncItem.Path.Append(trieNode.Key);
                        RemoveSkippedNodes(currentStateSyncItem, childPath);

                        AddNodeResult addResult = AddNodeToPending(
                            new StateSyncItem(
                                next,
                                currentStateSyncItem.Address,
                                childPath,
                                nodeDataType,
                                currentStateSyncItem.Level + trieNode.Key!.Length,
                                CalculateRightness(trieNode.NodeType, currentStateSyncItem, 0))
                            { ParentBranchChildIndex = currentStateSyncItem.BranchChildIndex },
                            dependentItem,
                            "extension child");

                        if (addResult == AddNodeResult.AlreadySaved)
                        {
                            SaveNode(currentStateSyncItem, currentResponseItem);
                        }
                        else
                        {
                            _newPendingItems.TryAdd(currentStateSyncItem.Key, currentResponseItem);
                        }
                    }
                    else
                    {
                        /* this happens when we have a short RLP format of the node
                         * that would not be stored as Keccak but full RLP */
                        SaveNode(currentStateSyncItem, currentResponseItem);
                    }

                    break;
                case NodeType.Leaf:
                    if (nodeDataType == NodeDataType.State)
                    {
                        _pendingItems.MaxStateLevel = 64;
                        DependentItem dependentItem = new(currentStateSyncItem, currentResponseItem, 2, true);
                        bool isAccountComplete = false;
                        bool waitsForCode = false;
                        RlpReader ctx = new(trieNode.Value.AsSpan());
                        (Hash256 codeHash, Hash256 storageRoot) = AccountDecoder.DecodeHashesOnly(ref ctx);
                        if (codeHash != Keccak.OfAnEmptyString)
                        {
                            AddNodeResult addCodeResult = AddNodeToPending(new StateSyncItem(codeHash, null, TreePath.Empty, NodeDataType.Code, 0, currentStateSyncItem.Rightness), dependentItem, "code");
                            if (addCodeResult == AddNodeResult.AlreadySaved) isAccountComplete |= dependentItem.ResolveDependency();
                            else waitsForCode = true;
                        }
                        else
                        {
                            isAccountComplete |= dependentItem.ResolveDependency();
                        }

                        if (storageRoot != Keccak.EmptyTreeHash)
                        {
                            // it's a leaf with a storage, so we need to copy the current path (full 64 nibbles) to StateSyncItem.AccountPathNibbles
                            // and StateSyncItem.PathNibbles will start from null (storage root)
                            TreePath finalStorageRoot = currentStateSyncItem.Path.Append(trieNode.Key);
                            Debug.Assert(finalStorageRoot.Length == 64);

                            Hash256 address = finalStorageRoot.Path.ToCommitment();
                            RemoveSkippedNodes(currentStateSyncItem, finalStorageRoot.Truncate(DeepestStateLeafPathChecked + 1));

                            AddNodeResult addStorageNodeResult = AddNodeToPending(new StateSyncItem(storageRoot, address, TreePath.Empty, NodeDataType.Storage, 0, currentStateSyncItem.Rightness), dependentItem, "storage");
                            if (addStorageNodeResult == AddNodeResult.AlreadySaved)
                            {
                                isAccountComplete |= dependentItem.ResolveDependency();
                            }
                        }
                        else
                        {
                            TreePath finalPath = currentStateSyncItem.Path.Append(trieNode.Key);
                            // A leaf that waits for its code can be left unsaved by a round that moves on. A leaf of the
                            // account that an earlier root left deeper on its path would then stay over the storage
                            // cleared here, and a later root that has that leaf again would find it saved. So the nodes
                            // on that path go first, down to the depth checked below a leaf with storage. Once saved,
                            // this leaf removes what is left under it itself.
                            if (waitsForCode) RemoveSkippedNodes(currentStateSyncItem, finalPath.Truncate(DeepestStateLeafPathChecked + 1));
                            _store.EnsureStorageEmpty(finalPath.Path);
                            isAccountComplete |= dependentItem.ResolveDependency();
                        }

                        if (isAccountComplete)
                        {
                            Interlocked.Increment(ref _data.SavedAccounts);
                            SaveNode(currentStateSyncItem, currentResponseItem);
                        }
                        else
                        {
                            _newPendingItems.TryAdd(currentStateSyncItem.Key, currentResponseItem);
                        }
                    }
                    else
                    {
                        _pendingItems.MaxStorageLevel = 64;
                        SaveNode(currentStateSyncItem, currentResponseItem);
                    }

                    break;
                default:
                    if (_logger.IsError) _logger.Error($"Unknown value {currentStateSyncItem.NodeDataType} of {nameof(NodeDataType)} at {currentStateSyncItem.Hash}");
                    invalidNodes++;
                    break;
            }
        }

        /// <summary>
        /// Removes the nodes stored at the paths between <paramref name="node"/> and <paramref name="next"/>, where this
        /// root has no node.
        /// </summary>
        /// <remarks>
        /// Healing goes from an extension straight to its child, and from a state leaf straight to its storage, so it never
        /// checks those paths. A node an earlier root left there would stop a later root that has it again above the
        /// child, which this round may remove or replace. This runs before the child is added, so a round that moves on in
        /// between leaves no node above a removed child.
        /// </remarks>
        private void RemoveSkippedNodes(StateSyncItem node, in TreePath next)
        {
            _stateDbLock.EnterReadLock();
            try
            {
                // No node hashes to zero, so this removes whichever node is stored.
                for (int length = node.Path.Length + 1; length < next.Length; length++)
                {
                    _store.RemoveMismatchedNode(node.Address, next.Truncate(length), ValueKeccak.Zero);
                }
            }
            finally
            {
                _stateDbLock.ExitReadLock();
            }
        }

        /// <remarks>
        /// Saturates at <see cref="uint.MaxValue"/>: a storage trie starts from the rightness of its account, so the sum
        /// can pass 32 bits, and a wrapped value would queue a far-right node as a far-left one.
        /// </remarks>
        internal static uint CalculateRightness(NodeType nodeType, StateSyncItem currentStateSyncItem, int childIndex)
        {
            // 16^(7 - level), the width of one child at this level; 1 from level 7 down
            ulong childWidth = 1UL << (4 * Math.Max(0, 7 - currentStateSyncItem.Level));
            ulong offset = nodeType switch
            {
                NodeType.Branch => childWidth * (ulong)childIndex,
                NodeType.Extension => childWidth * 16 - 1,
                _ => throw new InvalidOperationException($"Not designed for {nodeType}")
            };

            return (uint)Math.Min(currentStateSyncItem.Rightness + offset, uint.MaxValue);
        }

        /// <summary>
        /// Stores items that cannot be yet persisted. These items will be persisted as soon as all their descendants
        /// get persisted.
        /// </summary>
        /// <param name="dependency">Sync item that this item is dependent on.</param>
        private void AddDependency(StateSyncItem.NodeKey dependency, DependentItem dependentItem)
        {
            lock (_dependencies)
            {
                ref HashSet<DependentItem>? value = ref CollectionsMarshal.GetValueRefOrAddDefault(_dependencies, dependency, out bool exists);
                if (!exists)
                {
                    value = [with(DependentItemComparer.Instance)];
                }

                value.Add(dependentItem);
            }
        }

        private void LogRequestInfo(List<StateSyncItem> requestHashes)
        {
            int requestSize = requestHashes.Count;
            if (requestSize < MaxRequestSize)
            {
                if (_logger.IsDebug) _logger.Debug($"Sending limited size request {requestSize} at level {_pendingItems.MaxStateLevel}");
            }

            if (_logger.IsTrace) _logger.Trace($"Preparing a request of length {requestSize} from ({_pendingItems.Description}) nodes");
            if (_logger.IsTrace)
            {
                foreach (StateSyncItem stateSyncItem in requestHashes)
                {
                    _logger.Trace($"Requesting {stateSyncItem.Hash}");
                }
            }
        }

        private enum AddNodeResult
        {
            AlreadySaved,
            AlreadyRequested,
            Added
        }
    }
}
