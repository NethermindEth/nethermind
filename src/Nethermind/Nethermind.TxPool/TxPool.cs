// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Features.AttributeFilters;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network.Contract.Messages;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.TxPool.Collections;
using Nethermind.TxPool.Comparison;
using Nethermind.TxPool.Filters;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using static Nethermind.TxPool.Collections.TxDistinctSortedPool;
using ITimer = Nethermind.Core.Timers.ITimer;

[assembly: InternalsVisibleTo("Nethermind.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]
[assembly: InternalsVisibleTo("Nethermind.Network")]
[assembly: InternalsVisibleTo("Nethermind.Network.Test")]
[assembly: InternalsVisibleTo("DynamicProxyGenAssembly2")]

namespace Nethermind.TxPool
{
    /// <summary>
    /// Stores all pending transactions. These will be used by block producer if this node is a miner / validator
    /// or simply for broadcasting and tracing in other cases.
    /// </summary>
    public partial class TxPool : ITxPool, IAsyncDisposable, IRecyclableTxPool
    {
        private const int RevalidationAbandonmentWarningThreshold = 3;
        private const int MarkerPublicationDeferralWarningThreshold = 3;

        private readonly RetryCache<PooledTransactionRequestMessage, ValueHash256> _retryCache;

        private readonly IIncomingTxFilter[] _preHashFilters;
        private readonly IIncomingTxFilter? _firstPreHashPluginFilter;
        private readonly IIncomingTxFilter[] _hashFilters;
        private readonly IIncomingTxFilter[] _postHashFilters;
        private readonly IIncomingTxFilter[] _samplingHashFilters;
        private readonly IIncomingTxFilter[] _samplingPostHashFilters;

        private readonly HashCache _hashCache;
        private readonly Lazy<ClockCache<ValueHash256, ValueHash256>> _frameHashByFullHash;
        private readonly TxBroadcaster _broadcaster;

        private readonly TxDistinctSortedPool _transactions;
        private readonly BlobTxDistinctSortedPool _blobTransactions;

        private readonly IChainHeadSpecProvider _specProvider;
        private readonly IAccountStateProvider _accounts;
        private readonly AccountCache _accountCache;
        private readonly IEthereumEcdsa _ecdsa;
        private readonly IBlobTxStorage _blobTxStorage;
        private readonly IChainHeadInfoProvider _headInfo;
        private readonly ITxPoolConfig _txPoolConfig;
        private readonly ITxValidator _specChangeTxValidator;
        private readonly string? _specChangeValidationFingerprint;
        private readonly ISpecChangeValidationStorage? _specChangeValidationStorage;
        private readonly bool _blobReorgsSupportEnabled;
        private readonly bool _acceptTxWhenNotSynced;
        private readonly IProcessedBlobTxStorage? _processedBlobTxStorage;
        private readonly IncludedBlobLocations? _includedBlobLocations;
        // Head loop only: the new head's blob txs, mapped to the copy a reorg re-add read back from the processed rows.
        private readonly Dictionary<ValueHash256, MempoolTransaction?> _reorganisedBlobTxs = [];
        private readonly IStateHeaderProvider? _stateHeaderProvider;
        private bool _specChangeMarkerUnpublished;
        private readonly DelegationCache _pendingDelegations;
        private readonly PayerExposureCache _payerExposure = new();
        private readonly PendingPaymasterCache _pendingPaymasters = new();
        private readonly PendingCodeDependencyCache _codeDependencies = new();
        private readonly SenderWidthCache _senderWidth;
        private readonly SenderWidthCache _paymasterWidth;
        private readonly SenderAdmissionGates _senderAdmissionGates = new();
        private readonly ConcurrentDictionary<AddressAsKey, ValueHash256> _senderBaselines = new();
        private readonly ConcurrentDictionary<AddressAsKey, ValueHash256> _paymasterBaselines = new();
        private readonly FrameTxDependencyIndex _frameDependencies = new();
        /// <summary>The spec of the last head whose frame transaction revalidation finished.</summary>
        private IReleaseSpec? _frameVerdictSpec;
        private readonly HashSet<ValueHash256> _frameTxsToRevalidate = [];
        // Consecutive heads each deferred transaction has been carried across. Written only under the head write
        // lock, and swapped rather than copied at each head, so one that stops being re-deferred drops out itself.
        private Dictionary<ValueHash256, int> _frameTxsDeferredToNextHead = [];
        private Dictionary<ValueHash256, int> _frameTxDeferralsCarried = [];
        private readonly int _frameRevalidationDeferralBudget;
        private readonly ConcurrentDictionary<ValueHash256, (long Head, int Heads)> _frameEvictionAttempts = new();
        // Above one is the predicate for "the retry ledger can hold an entry", read by insert, removal and
        // eviction alike, so it is snapshot here rather than dispatched through the config interface.
        private readonly int _frameEvictionRetryBudget;

        /// <summary>Stands for a staged retry ledger entry no production failure has spent yet; head generations start at zero.</summary>
        private const long NoHeadSpent = -1;

        // Candidate filter for the shed pass, calibrated on a 12s slot; on a faster chain it simply admits
        // more transactions to the deadline order, which is the order the spec asks for anyway.
        private const ulong ExpiryShedHorizonSeconds = 24;
        private readonly IFrameTxPrefixSimulator? _frameTxPrefixSimulator;
        private readonly HashSet<Hash256> _forkInvalidatedHashes = [];
        private IReleaseSpec? _forkInvalidatedSpec;

        private readonly ILogger _logger;

        private readonly Channel<HeadChange> _headBlocksChannel = Channel.CreateUnbounded<HeadChange>(new UnboundedChannelOptions() { SingleReader = true, SingleWriter = true });
        private readonly Channel<bool> _revalidationChannel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        private readonly ReaderWriterLockSlim _newHeadLock = new(LockRecursionPolicy.SupportsRecursion);
        private readonly Lock _forkStateLock = new();
        private readonly LatestRevalidationRequest _latestRevalidationRequest = new();
        // Publish the spec and its epoch through one reference so readers cannot combine different observations.
        private HeadSpecObservation? _headSpecObservation;
        private long _headGeneration;
        private readonly PeerValidationShares? _peerValidationShares;

        internal PeerValidationShares? PeerValidationShares => _peerValidationShares;
        private long _forkStateVersion;
        private ParentNonces? _productionParentNonces;
        private int _consecutiveRevalidationAbandonments;
        private int _consecutiveMarkerPublicationDeferrals;

        private readonly UpdateGroupDelegate _updateBucket;
        private readonly UpdateGroupDelegate _updateBucketAdded;
        private readonly Task _headProcessing;
        private readonly Task _revalidationProcessing;
        private readonly CancellationTokenSource _cts;

        public event EventHandler<Block>? TxPoolHeadChanged;

        /// <summary>
        /// Indexes transactions
        /// </summary>
        private ulong _txIndex;

        private readonly ITimer? _timer;
        private ulong _lastBlockNumber = ulong.MaxValue;
        private Hash256? _lastBlockHash;
        // Headers of blocks the head moved back past, waiting to have their transactions re-added. Head loop only.
        private readonly List<BlockHeader> _rewoundHeaders = [];
        // Transactions the current bucket update drops, in bucket order, so one sender's drops are adjacent. Under _newHeadLock.
        private readonly List<Transaction> _bucketUpdateDrops = [];

        /// <summary>
        /// The release specification every transaction currently in the pool has been validated against, or
        /// <see langword="null"/> when nothing is known, either because the pool has never been walked or
        /// because it took in a transaction judged by different rules.
        /// </summary>
        /// <remarks>
        /// A specification is published after both pools have been walked, when both pools are empty, or when
        /// persistent storage has a matching validation marker. <see cref="AddCore"/> runs under the head read
        /// lock and may only clear the field. <see cref="_forkStateVersion"/> brackets both operations so block
        /// production can detect a concurrent state change without waiting for head processing.
        /// </remarks>
        private IReleaseSpec? _validatedSpec;
        // EIP-7851: whether bucket updates drop the ECDSA-authenticated transactions of senders that disabled ECDSA.
        // Set under the head write lock before each bucket pass.
        private bool _evictEcdsaDisabledSenders;

        private bool _isDisposed;
        private long _pendingTransactionsAdded = 0;

        // Lets the per-head expiry pass skip the pool walk entirely when nothing can expire. Maintained by the
        // Inserted/Removed handlers under Interlocked, so readers need only Volatile.Read for visibility.
        private int _expiringFrameTxCount;
        private readonly RecentRootDependencyIndex _recentRootDependencies = new();

#if DEBUG
        // Bumped before the bookkeeping either side of a mutation moves, so a half-applied mutation cannot read as drift.
        private int _poolMutations;
#endif

        internal Func<ProofVersion, IBlobProofsManager> ProofsManager { get; init; } = IBlobProofsManager.For;

        /// <summary>
        /// This class stores all known pending transactions that can be used for block production
        /// (by miners or validators) or simply informing other nodes about known pending transactions (broadcasting).
        /// </summary>
        /// <param name="ecdsa">Used to recover sender addresses from transaction signatures.</param>
        /// <param name="blobTxStorage"></param>
        /// <param name="chainHeadInfoProvider"></param>
        /// <param name="txPoolConfig"></param>
        /// <param name="validator"></param>
        /// <param name="specChangeTxValidator">Validates transactions against the new fork rules, including light blob transactions.</param>
        /// <param name="logManager"></param>
        /// <param name="comparer"></param>
        /// <param name="frameTxWidthLedger">The MATCHA width ledger shared with the finalization source.</param>
        /// <param name="transactionsGossipPolicy"></param>
        /// <param name="incomingTxFilters"></param>
        /// <param name="thereIsPriorityContract"></param>
        /// <param name="frameTxPrefixSimulator">Optional EIP-8141 opaque-prefix simulator; unwired on chains without frame transactions.</param>
        /// <param name="stateHeaderProvider">Optional source of the finalized block number, used to prune the locations of included blobs; without it they are bounded by reorg depth alone.</param>
        public TxPool(IEthereumEcdsa ecdsa,
            IBlobTxStorage blobTxStorage,
            IChainHeadInfoProvider chainHeadInfoProvider,
            ITxPoolConfig txPoolConfig,
            ITxValidator validator,
            [KeyFilter(ITxValidator.SpecChangeTxValidatorKey)] ITxValidator specChangeTxValidator,
            ILogManager? logManager,
            IComparer<MempoolTransaction> comparer,
            FrameTxWidthLedger frameTxWidthLedger,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            IIncomingTxFilter[]? incomingTxFilters = null,
            bool thereIsPriorityContract = false,
            IFrameTxPrefixSimulator? frameTxPrefixSimulator = null,
            IStateHeaderProvider? stateHeaderProvider = null)
            : this(TimeProvider.System, ecdsa, blobTxStorage, chainHeadInfoProvider, txPoolConfig, validator,
                specChangeTxValidator, logManager, comparer, frameTxWidthLedger, transactionsGossipPolicy,
                incomingTxFilters, thereIsPriorityContract, frameTxPrefixSimulator, stateHeaderProvider)
        {
        }

        internal TxPool(TimeProvider retryTimeProvider, IEthereumEcdsa ecdsa,
            IBlobTxStorage blobTxStorage,
            IChainHeadInfoProvider chainHeadInfoProvider,
            ITxPoolConfig txPoolConfig,
            ITxValidator validator,
            [KeyFilter(ITxValidator.SpecChangeTxValidatorKey)] ITxValidator specChangeTxValidator,
            ILogManager? logManager,
            IComparer<MempoolTransaction> comparer,
            FrameTxWidthLedger frameTxWidthLedger,
            ITxGossipPolicy? transactionsGossipPolicy = null,
            IIncomingTxFilter[]? incomingTxFilters = null,
            bool thereIsPriorityContract = false,
            IFrameTxPrefixSimulator? frameTxPrefixSimulator = null,
            IStateHeaderProvider? stateHeaderProvider = null)
        {
            _logger = logManager?.GetClassLogger<TxPool>() ?? throw new ArgumentNullException(nameof(logManager));
            _senderWidth = frameTxWidthLedger.SenderWidth;
            _paymasterWidth = frameTxWidthLedger.PaymasterWidth;
            _ecdsa = ecdsa ?? throw new ArgumentNullException(nameof(ecdsa));
            _blobTxStorage = blobTxStorage ?? throw new ArgumentNullException(nameof(blobTxStorage));
            _headInfo = chainHeadInfoProvider ?? throw new ArgumentNullException(nameof(chainHeadInfoProvider));
            _txPoolConfig = txPoolConfig;
            // A pool larger than the sender cache would evict senders recovered on ingress before their block arrives.
            EthereumEcdsaExtensions.EnsureSenderCacheCapacity(txPoolConfig.Size);
            _hashCache = new(txPoolConfig.HashCacheSize);
            _frameHashByFullHash = new(() => new(txPoolConfig.HashCacheSize));
            _peerValidationShares = txPoolConfig.FrameTxPeerSimulationFairShare && txPoolConfig.FrameTxSimulationBudgetPerHeadMs > 0
                ? new PeerValidationShares(txPoolConfig.FrameTxSimulationBudgetPerHeadMs * Stopwatch.Frequency / 1000)
                : null;
            _specChangeTxValidator = specChangeTxValidator ?? throw new ArgumentNullException(nameof(specChangeTxValidator));
            _specChangeValidationFingerprint = (specChangeTxValidator as ISpecChangeTxValidator)?.PersistenceFingerprint;
            _specChangeValidationStorage = txPoolConfig.BlobsSupport.IsPersistentStorage()
                && _specChangeValidationFingerprint is not null
                ? blobTxStorage as ISpecChangeValidationStorage
                : null;
            _acceptTxWhenNotSynced = txPoolConfig.AcceptTxWhenNotSynced;
            _blobReorgsSupportEnabled = txPoolConfig.BlobsSupport.SupportsReorgs();
            _processedBlobTxStorage = _blobReorgsSupportEnabled ? blobTxStorage as IProcessedBlobTxStorage : null;
            _includedBlobLocations = _processedBlobTxStorage is null ? null : new IncludedBlobLocations(IncludedBlobMaxBlockDistance);
            _stateHeaderProvider = stateHeaderProvider;
            _frameEvictionRetryBudget = txPoolConfig.FrameTxEvictionRetryBudget;
            _frameRevalidationDeferralBudget = txPoolConfig.FrameTxRevalidationDeferralBudget;
            _frameTxPrefixSimulator = frameTxPrefixSimulator;
            _accounts = _accountCache = new AccountCache(_headInfo.ReadOnlyStateProvider, AccountCacheCapacity(txPoolConfig));
            _specProvider = _headInfo.SpecProvider;
            _pendingDelegations = new DelegationCache(_specProvider.ChainId);
            ObserveHeadSpec(_specProvider.GetCurrentHeadSpec());
            SupportsBlobs = _txPoolConfig.BlobsSupport != BlobsSupportMode.Disabled;
            _cts = new();
            _retryCache = new RetryCache<PooledTransactionRequestMessage, ValueHash256>(
                logManager,
                retryTimeProvider,
                requestingCacheSize: MemoryAllowance.TxHashCacheSize / 10,
                token: _cts.Token,
                overflowRequestLimit: RetryCache<PooledTransactionRequestMessage, ValueHash256>.DefaultOverflowRequestLimit);

            MemoryAllowance.MemPoolSize = txPoolConfig.Size;

            // Capture closures once rather than per invocation
            _updateBucket = UpdateBucket;
            _updateBucketAdded = UpdateBucketWithAddedTransaction;

            _broadcaster = new TxBroadcaster(comparer, TimerFactory.Default, txPoolConfig, chainHeadInfoProvider, logManager, transactionsGossipPolicy);
            TxPoolHeadChanged += _broadcaster.OnNewHead;

            _transactions = new TxDistinctSortedPool(txPoolConfig.Size, comparer, logManager);
            _transactions.Inserted += OnInsertedTx;
            _transactions.Removed += OnRemovedTx;

            _blobTransactions = txPoolConfig.BlobsSupport.IsPersistentStorage()
                ? new PersistentBlobTxDistinctSortedPool(
                    blobTxStorage,
                    _txPoolConfig,
                    comparer,
                    logManager,
                    TimeProvider.System,
                    RequestCurrentSpecRevalidation)
                : new BlobTxDistinctSortedPool(txPoolConfig.BlobsSupport == BlobsSupportMode.InMemory ? _txPoolConfig.InMemoryBlobPoolSize : 0, comparer, logManager);
            // Records restored inside the pool's constructor predate the handlers below, so the count and every
            // ledger are seeded before subscribing: UpdatePool evicts during startup, and a removal must
            // release against a ledger that already covers what it removes.
            if (_blobTransactions.Count > 0)
            {
                foreach (MempoolTransaction restored in _blobTransactions.GetSnapshot())
                {
                    // EIP-8141: a sponsored record that a run with FrameTxPaymastersEnabled persisted is dropped while
                    // the flag is off, so nothing sponsored stays pending or is announced. Before any ledger is
                    // seeded and before Removed is subscribed, so there is nothing to release.
                    if (!txPoolConfig.FrameTxPaymastersEnabled && PendingPaymasterCache.KeyFor(restored.Transaction) is not null)
                    {
                        _blobTransactions.TryRemove(restored.Hash!);
                        continue;
                    }

                    // Admission marks a pooled hash as known; a recreated record skipped admission, so peers'
                    // announcements of it would be fetched again and a resubmission rejected as a replacement.
                    _hashCache.SetLongTerm(restored.Hash!);
                    if (HasExpiryDeadline(restored.Transaction)) _expiringFrameTxCount++;
                    // EIP-8141: the bound is summed over the pending set, so a record that survived the restart
                    // has to keep counting against its payer. Restored, not re-gated: the reservation was
                    // granted at admission, and refusing it now would leave a record no removal releases.
                    // The same predicate the release reads, so the two ends of a ledger entry cannot drift.
                    if (TryGetPayerReservation(restored, out Address? payer, out UInt256 reserved))
                    {
                        _payerExposure.Restore(payer, restored.Hash!, reserved);
                    }

                    // Re-taken rather than re-gated for the same reason, and through the key the release reads.
                    if (PendingPaymasterCache.KeyFor(restored.Transaction) is Address paymaster)
                    {
                        _pendingPaymasters.Reserve(paymaster);
                    }

                    // Nothing raises Inserted for a record the pool recreated, so without this a restart would
                    // exempt every blob-carrying frame transaction it restored from head revalidation.
                    try
                    {
                        IndexFrameTxDependencies(restored);
                    }
                    catch (MissingTrieNodeException)
                    {
                        // The only head-state read in this loop. Head state can be missing, as the bucket update below
                        // tolerates, and escaping here would leave the later records out of every ledger. Revalidation
                        // re-indexes the delegate.
                        IndexFrameTxDependencies(restored, resolveDelegation: false);
                    }

                    StageFrameEvictionRetries(restored.Transaction);
                }
            }

            // EIP-8141: blob-carrying frame txs live in the blob pool, so it needs the same insert/removal bookkeeping.
            _blobTransactions.Inserted += OnInsertedTx;
            _blobTransactions.Removed += OnRemovedTx;

            try
            {
                UpdateBucketsWithoutRevalidation();
            }
            catch (MissingTrieNodeException e)
            {
                // Headers can outlive their state (e.g. after FlatDb.OnRepair=Resync). Unknown state is not an empty
                // account, so the reloaded buckets and persisted blobs are left as they are; the next head retries.
                if (_logger.IsWarn) _logger.Warn($"Head state is unavailable; leaving tx pool buckets untouched until the next head. {e.Message}");
            }
            InitializeValidatedSpec();

            _headInfo.HeadChanged += OnHeadChange;
            _headInfo.BlockRemovedFromMain += OnBlockRemovedFromMain;

            List<IIncomingTxFilter> preHashPluginFilters = [];
            List<IIncomingTxFilter> postHashPluginFilters = [];
            if (incomingTxFilters is not null)
            {
                foreach (IIncomingTxFilter filter in incomingTxFilters)
                {
                    (filter.RunBeforeHash ? preHashPluginFilters : postHashPluginFilters).Add(filter);
                }
            }

            _firstPreHashPluginFilter = preHashPluginFilters.Count > 0 ? preHashPluginFilters[0] : null;

            _preHashFilters =
            [
                new NotSupportedTxFilter(txPoolConfig, _specProvider, _logger),
                ..preHashPluginFilters,
                new SizeTxFilter(txPoolConfig, _logger),
                // before GasLimitTxFilter, the first filter that prices a frame tx: a locally built one skips
                // the decoder that measures these, and head revalidation would then price a different transaction
                new FrameTxCalldataStatsFilter(),
                new GasLimitTxFilter(_headInfo, txPoolConfig, logManager),
                new PriorityFeeTooLowFilter(_headInfo, txPoolConfig, _logger),
                new FeeTooLowFilter(_headInfo, _transactions, _blobTransactions, thereIsPriorityContract, _logger)
            ];

            _hashFilters =
            [
                new NullHashTxFilter(), // needs to be first as it assigns the hash
                new AlreadyKnownTxFilter(_hashCache, _logger),
            ];

            List<IIncomingTxFilter> postHashFilters =
            [
                new MalformedTxFilter(validator, _specChangeTxValidator, ecdsa, _logger),
                new FrameTxMisplacedExpiryFrameFilter(_logger), // before ExpiredFrameTxFilter: leaves the deadline readable from the leading frame alone
                new FrameTxMisplacedRecentRootFrameFilter(_logger, txPoolConfig.BlobsSupport.IsPersistentStorage()),
                new ExpiredFrameTxFilter(chainHeadInfoProvider, _logger), // after MalformedTxFilter: reads the deadline from an already well-formed frame
                new FrameTxVerifyGasFilter(txPoolConfig, _logger), // after MalformedTxFilter: reads gas limits from an already well-formed frame list
                new FrameTxPayerlessFilter(_logger), // before FrameTxProofFilter: structural prefix verdicts need no proof work
                new FrameTxVerifyAfterPrefixFilter(_logger), // after MalformedTxFilter: matches the prefix grammar against an already recovered sender

                new TxTypeTxFilter(_transactions,
                    _blobTransactions), // has to be after MalformedTxFilter as it uses the recovered sender
                new BalanceZeroFilter(thereIsPriorityContract, _logger),
                new BalanceTooLowFilter(_transactions, _blobTransactions, _logger),
                new LowNonceFilter(_logger), // has to be after MalformedTxFilter as it uses the recovered sender
                new FutureNonceFilter(txPoolConfig),
                new GapNonceFilter(_transactions, _blobTransactions, _logger),
                new KeyedNonceFilter(chainHeadInfoProvider.ReadOnlyStateProvider, txPoolConfig, _transactions, _blobTransactions), // the three above skip keyed sets, this one owns them
                new UnderpricedReplacementFilter(_transactions, _blobTransactions), // before the filters that recover signatures
                new RecoverAuthorityFilter(ecdsa),
                new DelegatedAccountFilter(_transactions, _blobTransactions, chainHeadInfoProvider.ReadOnlyStateProvider, _pendingDelegations),
                new FrameTxSimulationBudgetFilter(frameTxPrefixSimulator, _logger), // before FrameTxProofFilter: no verifications for a transaction the spent budget will defer anyway
                new FrameTxProofFilter(_specProvider, _logger, _headInfo), // last: verifier work per claim, up to what FrameTxVerifyGasFilter allows, so let the cheap filters reject first
            ];

            // After FrameTxPayerlessFilter, so a prefix matching no admitted shape is named unrecognized rather than
            // sponsored; well before FrameTxProofFilter, so a sponsored tx costs no proof work or simulation.
            if (!txPoolConfig.FrameTxPaymastersEnabled)
            {
                postHashFilters.Insert(postHashFilters.FindIndex(static filter => filter is FrameTxPayerlessFilter) + 1, new FrameTxSponsoredFilter(_logger));
            }

            postHashFilters.AddRange(postHashPluginFilters);

            postHashFilters.Add(new DeployedCodeFilter(chainHeadInfoProvider.ReadOnlyStateProvider));
            postHashFilters.Add(new BlobProofsTxFilter());

            // EIP-8141: cap the pending frame txs one non-canonical paymaster may sponsor; it acts only on
            // sponsored txs, which get this far only with FrameTxPaymastersEnabled. After the filters that
            // prove a transaction garbage, so taking a sponsor's slot needs a valid one; before the simulation,
            // which is the per-sponsor work the cap exists to bound.
            postHashFilters.Add(new FrameTxPaymasterFilter(chainHeadInfoProvider.ReadOnlyStateProvider, _transactions, _blobTransactions, _pendingPaymasters, txPoolConfig, _paymasterWidth, _paymasterBaselines, _logger));

            // EIP-8141: resolve last, so only otherwise-admissible frame txs are resolved.
            postHashFilters.Add(new FrameTxPayerFilter(_logger));

            // EIP-8141: after FrameTxPayerFilter, so the natively-resolved fast path bypasses it.
            postHashFilters.Add(new FrameTxSimulationFilter(frameTxPrefixSimulator, _logger, _headInfo, _codeDependencies, _txPoolConfig.FrameTxMaxPendingPerDelegatingCode, _transactions, _blobTransactions));

            // EIP-8141: must follow both resolvers — it prices whichever payer they recorded, and a
            // second registration would reserve every frame tx's cost twice.
            postHashFilters.Add(new FrameTxPayerExposureFilter(chainHeadInfoProvider.ReadOnlyStateProvider, _transactions, _blobTransactions, _payerExposure, _logger));

            if (txPoolConfig.FrameTxWidthEnabled)
            {
                postHashFilters.Add(new SenderAdmissionGateFilter(_senderAdmissionGates));
                postHashFilters.Add(new KeyedNonceDisjointnessFilter(_transactions, _blobTransactions));
                postHashFilters.Add(new FrameTxWidthFilter(txPoolConfig, _headInfo, _transactions, _blobTransactions, _senderWidth, _senderBaselines, _logger));
            }

            _postHashFilters = postHashFilters.ToArray();
            // Sampling precedes submission, so keep the hash unmarked and defer proofs until the cells arrive.
            _samplingHashFilters = Array.FindAll(_hashFilters, static filter => filter is not AlreadyKnownTxFilter);
            _samplingPostHashFilters = Array.FindAll(_postHashFilters, static filter => filter is not BlobProofsTxFilter);

            int? reportMinutes = txPoolConfig.ReportMinutes;
            if (_logger.IsInfo && reportMinutes.HasValue)
            {
                _timer = TimerFactory.Default.CreateTimer(TimeSpan.FromMinutes(reportMinutes.Value));
                _timer.AutoReset = false;
                _timer.Elapsed += TimerOnElapsed;
                _timer.Start();
            }

            _revalidationProcessing = ProcessRevalidations();
            bool specValidatedForHead = ReferenceEquals(Volatile.Read(ref _validatedSpec), _specProvider.GetCurrentHeadSpec());
            if (RequiresRevalidation(specValidatedForHead))
            {
                RequestRevalidation(Volatile.Read(ref _headGeneration));
            }
            _headProcessing = ProcessNewHeads();
        }

        public MempoolTransaction[] GetPendingTransactions() => _transactions.GetSnapshot();

        public int GetPendingTransactionsCount() => _transactions.Count;

        public IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingTransactionsBySender(bool filterToReadyTx = false, UInt256 baseFee = default) =>
            DropUnreadySenders(_transactions.GetBucketSnapshot(), filterToReadyTx, baseFee);

        /// <inheritdoc/>
        public IDictionary<AddressAsKey, MempoolTransaction[]> GetPendingTransactionsBySenderWithReadyNonFrameTx(UInt256 baseFee)
        {
            // Readiness is checked after the snapshot, outside the pool-wide lock.
            Dictionary<AddressAsKey, MempoolTransaction[]> bySender = _transactions.GetBucketSnapshot();
            foreach ((AddressAsKey sender, MempoolTransaction[] bucket) in bySender)
            {
                if (bucket.Length == 0 || !HasReadyNonFrameTransaction(bucket, sender, baseFee)) bySender.Remove(sender);
            }

            return bySender;
        }

        /// <summary>Whether a sender's bucket holds a non-frame transaction ready for the next block.</summary>
        /// <remarks>Frame-only buckets avoid account reads, and no EIP-8250 keyed-nonce state is needed for a
        /// caller that discards frames. A spent ordinary entry does not block a later entry at the account nonce.
        /// <para>Skipping on <see cref="Transaction.SupportsFrames"/> also drops account-domain frame transactions
        /// that the full readiness scan can accept. The inclusion-list builder strips them on the same predicate,
        /// so retaining their sender here would only consume a reservoir slot.</para></remarks>
        private bool HasReadyNonFrameTransaction(ReadOnlySpan<MempoolTransaction> bucket, Address sender, in UInt256 baseFee)
        {
            ulong accountNonce = 0;
            bool accountNonceRead = false;
            foreach (MempoolTransaction mempoolTx in bucket)
            {
                Transaction tx = mempoolTx.Transaction;
                if (tx.SupportsFrames) continue;
                if (!accountNonceRead)
                {
                    accountNonce = _accounts.GetNonce(sender);
                    accountNonceRead = true;
                }

                if (tx.Nonce < accountNonce) continue;
                return tx.Nonce == accountNonce && tx.CanPayBaseFee(baseFee);
            }

            return false;
        }

        /// <summary>Drops from a taken bucket snapshot the senders with nothing includable in the next block.</summary>
        /// <remarks>Judged after the pool walk rather than during it, to keep the head-state reads readiness needs
        /// off the pool-wide lock; the cost moves rather than goes away, as buckets later discarded are copied first.
        /// Safe to judge late because the scan reads only what is fixed for a pooled transaction — nonce, nonce
        /// keys, fee cap — never the gas bottleneck a concurrent bucket update reprices, and because it walks the
        /// taken array rather than the live set, so a moved ordering key cannot make it skip an entry.</remarks>
        private Dictionary<AddressAsKey, MempoolTransaction[]> DropUnreadySenders(
            Dictionary<AddressAsKey, MempoolTransaction[]> bySender, bool filterToReadyTx, in UInt256 baseFee)
        {
            if (!filterToReadyTx) return bySender;

            IReleaseSpec spec = _specProvider.GetCurrentHeadSpec();
            // Dictionary.Remove does not invalidate an in-flight enumerator (.NET Core 3.0+); taking the
            // concrete type rather than the IDictionary the caller returns is what holds us to that guarantee.
            foreach ((AddressAsKey sender, MempoolTransaction[] bucket) in bySender)
            {
                if (bucket.Length == 0 || !HasReadyTransaction(bucket, _accounts.GetNonce(sender), baseFee, spec, _headInfo.ReadOnlyStateProvider)) bySender.Remove(sender);
            }

            return bySender;
        }

        /// <summary>Whether <paramref name="tx"/> carries the nonce its sender can consume in the next block.</summary>
        /// <remarks>An EIP-8250 keyed set does not use the account nonce, so readiness is per-key currency instead.</remarks>
        private static bool IsNonceReady(Transaction tx, ulong accountNonce, IReadOnlyStateProvider state) =>
            KeyedNonceManager.UsesKeyedNonce(tx)
                ? IsKeyedNonceCurrent(tx, state)
                : tx.Nonce == accountNonce;

        /// <summary>Whether a sender's bucket holds anything includable in the next block.</summary>
        /// <remarks>Scanned rather than judged on the bucket's lowest entry: an EIP-8250 keyed transaction is
        /// ordered by its own sequence, so it can sort either side of an eligible account-nonce transaction whose
        /// domain it says nothing about. Account-nonce entries do execute in nonce order, so once one at or above
        /// the account nonce is unready the rest are too and the scan skips them; only keyed entries are judged all
        /// the way down. Judging one reads a NONCE_MANAGER slot per key it selects, so the whole scan is bounded by
        /// the pool's configured size times <see cref="Eip8250Constants.MaxNonceKeys"/>; a per-sender limit spreads
        /// that same total over more buckets rather than lowering it.</remarks>
        private static bool HasReadyTransaction(ReadOnlySpan<MempoolTransaction> bucket, ulong accountNonce, in UInt256 baseFee, IReleaseSpec spec, IReadOnlyStateProvider state)
        {
            bool accountNonceBlocked = false;
            foreach (MempoolTransaction mempoolTx in bucket)
            {
                Transaction tx = mempoolTx.Transaction;
                bool keyed = KeyedNonceManager.UsesKeyedNonce(tx);
                if (!keyed && accountNonceBlocked) continue;
                if (mempoolTx.CanPayBaseFee(baseFee, spec) && IsNonceReady(tx, accountNonce, state)) return true;

                // An entry under the account nonce is stale rather than blocking: it awaits a head change the
                // pool has not processed yet, and the next entry may sit exactly at the nonce.
                accountNonceBlocked |= !keyed && tx.Nonce >= accountNonce;
            }

            return false;
        }

        /// <summary>Keeps only the senders with something includable in the next block, leaving the snapshot intact.</summary>
        /// <remarks>Copies rather than removes in place, which is why this is not <see cref="DropUnreadySenders"/> itself:
        /// a production snapshot is shared with the pool's cache and with other callers, while that one owns the
        /// dictionary it filters. The two agree only by both calling <see cref="HasReadyTransaction"/>, so a readiness
        /// rule added to one must be added to the other. Only this one trims spent entries, and only for production with
        /// the payload parent's state: the snapshot can predate the parent's block and include an already spent entry
        /// before a ready one, and the producer ends the sender's chain at the first rejected candidate.</remarks>
        private IDictionary<AddressAsKey, MempoolTransaction[]> SelectReadySenders(
            IDictionary<AddressAsKey, MempoolTransaction[]> bySender, in UInt256 baseFee, IReleaseSpec spec, ParentNonces? parent = null)
        {
            IAccountStateProvider accounts = parent ?? _accounts;
            IReadOnlyStateProvider? parentState = parent?.State;
            IReadOnlyStateProvider state = parentState ?? _headInfo.ReadOnlyStateProvider;
            Dictionary<AddressAsKey, MempoolTransaction[]> ready = [with(bySender.Count)];
            foreach ((AddressAsKey sender, MempoolTransaction[] bucket) in bySender)
            {
                if (bucket.Length == 1)
                {
                    Transaction tx = bucket[0].Transaction;
                    if (bucket[0].CanPayBaseFee(baseFee, spec) && (KeyedNonceManager.UsesKeyedNonce(tx)
                            ? IsKeyedNonceCurrent(tx, state)
                            : tx.Nonce == accounts.GetNonce(sender)))
                    {
                        ready.Add(sender, bucket);
                    }
                    continue;
                }
                if (bucket.Length == 0) continue;
                ulong accountNonce = accounts.GetNonce(sender);
                if (HasReadyTransaction(bucket, accountNonce, baseFee, spec, state))
                {
                    ready.Add(sender, parentState is null ? bucket : WithoutSpentNonces(bucket, accountNonce, parentState));
                }
            }

            return ready;
        }

        private static MempoolTransaction[] WithoutSpentNonces(MempoolTransaction[] bucket, ulong accountNonce, IReadOnlyStateProvider state)
        {
            bool IsSpent(MempoolTransaction tx) => KeyedNonceManager.UsesKeyedNonce(tx.Transaction)
                ? IsKeyedNonceBehind(tx.Transaction, state)
                : tx.Nonce < accountNonce;

            int first = 0;
            while (first < bucket.Length && IsSpent(bucket[first])) first++;

            // Keyed sequences can interleave spent entries with independently usable ones.
            for (int i = first + 1; i < bucket.Length; i++)
            {
                if (!IsSpent(bucket[i])) continue;

                using ArrayPoolListRef<MempoolTransaction> kept = new(bucket.Length - first - 1);
                kept.AddRange(bucket.AsSpan(first, i - first));
                for (int j = i + 1; j < bucket.Length; j++)
                {
                    if (!IsSpent(bucket[j])) kept.Add(bucket[j]);
                }
                return kept.ToArray();
            }

            return first == 0 ? bucket : bucket[first..];
        }

        public MempoolTransaction[] GetPendingTransactionsBySender(Address address) =>
            _transactions.GetBucketSnapshot(address);

        internal SnapshotDictionary<AddressAsKey, MempoolTransaction[]> GetStandardSnapshot() => _transactions.GetSnapshotForInfo();
        internal SnapshotDictionary<AddressAsKey, MempoolTransaction[]> GetBlobSnapshot() => _blobTransactions.GetSnapshotForInfo();
        internal MempoolTransaction[] GetSenderSnapshot(Address address) => _transactions.GetReadOnlyBucketSnapshot(address);
        internal IChainHeadInfoProvider ChainHeadInfo => _headInfo;
        internal long AccountCacheVersion => _accountCache.Version;
        internal int PooledFullHashMappingCount => _transactions.FullHashIndexCount + _blobTransactions.FullHashIndexCount;

        internal ulong GetCachedNonce(Address address)
        {
            if (_accountCache.TryGetCached(address, out AccountStruct account)) return account.Nonce;

            // A cache fill must finish before the next head evicts changed accounts.
            _newHeadLock.EnterReadLock();
            try
            {
                _accountCache.TryGetAccount(address, out account);
                return account.Nonce;
            }
            finally
            {
                _newHeadLock.ExitReadLock();
            }
        }

        // only for testing reasons
        internal MempoolTransaction[] GetOwnPendingTransactions() => _broadcaster.GetSnapshot();

        /// <summary>Every sender both pools can hold, on top of the smallest cache.</summary>
        /// <remarks>Every head update reads each pooled sender's account under the head write lock, so a cache
        /// holding fewer of them reads the rest from the state on every head. The smallest cache is kept on top for
        /// the senders of transactions that never enter a pool, whose admission fills the cache too.</remarks>
        private static int AccountCacheCapacity(ITxPoolConfig config)
        {
            long blobPoolSize = config.BlobsSupport.IsPersistentStorage() ? config.PersistentBlobStorageSize
                : config.BlobsSupport == BlobsSupportMode.InMemory ? config.InMemoryBlobPoolSize
                : 0;
            return (int)Math.Min((long)AccountCache.MinCapacity + config.Size + blobPoolSize, AccountCache.MaxCapacity);
        }

        private void OnInsertedTx(object? sender, SortedPool<ValueHash256, MempoolTransaction, AddressAsKey>.SortedPoolEventArgs args)
        {
            TrackPoolMutation();
            AddPendingDelegations(args.Value.Transaction);
            if (HasExpiryDeadline(args.Value.Transaction)) Interlocked.Increment(ref _expiringFrameTxCount);
            // A blob record drops the frames the recent roots are read from, so index the full transaction the
            // in-memory blob pool is inserting; the persistent one has cleared it, as it never admits such a transaction.
            _recentRootDependencies.Add(args.Value.Transaction is LightTransaction { PendingInsert.Transaction: { } fullTx } ? fullTx : args.Value.Transaction);
            IndexFrameTxDependencies(args.Value);
            StageFrameEvictionRetries(args.Value.Transaction);
        }

        /// <summary>Opens the eviction retry ledger entry <see cref="EvictTransaction"/> spends a pooled frame transaction's budget against (EIP-8141).</summary>
        /// <remarks>Staged on insert and dropped in <see cref="OnRemovedTx"/>, both under the owning pool's lock,
        /// so an entry cannot outlive pool membership. Opening one on demand instead would leave an orphan
        /// whenever a removal's cleanup ran between the membership observation and the entry it was to clean up.
        /// Tying the entry to membership also makes the budget per-residency rather than per-transaction: a
        /// resubmitted transaction is staged afresh, which is intended, since the failures it is granted heads
        /// for turn on chain state that re-entry may have cleared, and a spent count that outlived removal
        /// would be bounded by gossip rather than by pool capacity.
        /// Nothing is staged at the default budget of one, where no call reads the ledger.</remarks>
        private void StageFrameEvictionRetries(Transaction tx)
        {
            if (_frameEvictionRetryBudget <= 1 || !tx.SupportsFrames) return;

            if (_frameEvictionAttempts.TryAdd(tx.Hash!.ValueHash256, (NoHeadSpent, 0)))
            {
                Interlocked.Increment(ref Metrics.FrameTxEvictionRetryLedgerEntries);
            }
        }

        private void OnRemovedTx(object? sender, SortedPool<ValueHash256, MempoolTransaction, AddressAsKey>.SortedPoolRemovedEventArgs args)
        {
            TrackPoolMutation();
            Transaction removedTx = args.Value.Transaction;
            RemovePendingDelegations(removedTx);
            if (HasExpiryDeadline(removedTx))
            {
                int remaining = Interlocked.Decrement(ref _expiringFrameTxCount);
                AssertExpiringFrameTxCountNotNegative(remaining);
            }

            _recentRootDependencies.Remove(removedTx);
            ReleaseFrameTxReservations(args.Value);
            if (removedTx.SupportsFrames)
            {
                _frameDependencies.Remove(removedTx.Hash!.ValueHash256);
                _codeDependencies.Release(removedTx.Hash!.ValueHash256);
                if (_txPoolConfig.FrameTxWidthEnabled)
                {
                    _senderBaselines.TryRemove(new KeyValuePair<AddressAsKey, ValueHash256>(removedTx.SenderAddress!, removedTx.Hash!.ValueHash256));
                    if (PendingPaymasterCache.KeyFor(removedTx) is Address paymaster)
                    {
                        _paymasterBaselines.TryRemove(new KeyValuePair<AddressAsKey, ValueHash256>(paymaster, removedTx.Hash!.ValueHash256));
                    }
                }
                // The budget, not IsEmpty: this runs under the owning pool's lock, and IsEmpty takes all of the
                // dictionary's locks whenever it is empty, which is always at the default budget.
                if (_frameEvictionRetryBudget > 1 && _frameEvictionAttempts.TryRemove(removedTx.Hash!.ValueHash256, out _))
                {
                    Interlocked.Decrement(ref Metrics.FrameTxEvictionRetryLedgerEntries);
                }
            }
        }

        /// <summary>
        /// Records the chain-head accounts a pooled frame transaction's validation prefix depends on.
        /// </summary>
        /// <remarks>
        /// EIP-8141 "Direct Evaluation of Protocol-Defined Frames" names the sender, the payer and the expiry
        /// verifier as that set. The expiry verifier is deliberately left out: <see cref="Block.AccountChanges"/>
        /// is a touched set, not a write set, so every block running an expiry-bearing frame transaction names
        /// it and would collect the whole expiring population — the sweep this index exists to avoid. Its
        /// predeployed code never changes, so the entry has no true positives, and the deadline it stands for
        /// is swept by <see cref="RemoveExpiredFrameTransactions"/> instead.
        /// The prefix paymaster is indexed as well, so a head that changes its code reapplies the non-canonical
        /// paymaster cap even when no payer was resolved.
        /// Two kinds of dependency sit outside the set (EIP8141-GAP): helper contracts an opaque prefix reaches
        /// through <c>CALL*</c>, so a code change at one does not trigger revalidation; and block context it
        /// reads (<c>TIMESTAMP</c>, <c>NUMBER</c>), which no change list can describe. The exception is a helper
        /// whose code can change under EIP-8298 by delegating, an account EIP-8151 ecRecover returned, or the EIP-7702
        /// delegate of a paymaster, which admission records and this indexes; a record restored without simulation
        /// carries none.
        /// A sender's delegate and these recorded accounts matter only through their code: the prefix may read no storage
        /// but the sender's and no balance. They are indexed with the code hash the last verdict used, and a head
        /// that leaves it in place does not trigger revalidation. A sponsor without code is indexed the same way: it approves by
        /// the default code, which reads nothing of it but its balance, and that is compared with what it holds reserved.
        /// Prefixes that may spend width or observe precompile liveness still revalidate on every dependency touch.
        /// A persistent blob pool holds a frameless light record, which is indexed all the same: the set is
        /// addresses that record carries, and <see cref="RevalidateFrameTransactions"/> reloads the prefix
        /// from blob storage. Skipping it would exempt every blob-carrying frame transaction from revalidation.
        /// </remarks>
        /// <param name="resolvedPayer">A payer the sweep resolved but did not record, so it is still tracked.</param>
        /// <param name="onlyIfTracked">Set by revalidation, which re-indexes a transaction the pool already holds
        /// rather than admitting one, so an eviction that landed meanwhile is not undone.</param>
        /// <param name="resolveDelegation">False only where head state is known to be unavailable.</param>
        /// <param name="codeJudged">False when the last simulation reached no verdict, so any change of a dependency triggers the next.</param>
        private void IndexFrameTxDependencies(MempoolTransaction tx, Address? resolvedPayer = null, bool onlyIfTracked = false, bool resolveDelegation = true, bool codeJudged = true)
        {
            if (!tx.SupportsFrames) return;

            FrameTxSimulationMetadata? metadata = tx.SimulationMetadata;
            Address? payer = tx.PayerAddress ?? resolvedPayer;
            bool hasDistinctPayer = payer is not null && payer != tx.SenderAddress;
            Address? paymaster = PendingPaymasterCache.KeyFor(tx.Transaction);
            bool hasDistinctPaymaster = paymaster is not null && paymaster != tx.SenderAddress && paymaster != payer;
            bool widthMayBeCharged = _txPoolConfig.FrameTxWidthEnabled
                && (KeyedNonceManager.UsesKeyedNonce(tx.Transaction) || (paymaster is not null && metadata?.PayerIsCodelessSponsor != true));
            bool compareCode = codeJudged && !widthMayBeCharged && metadata?.ReadsPrecompileCodeHash != true;
            // A delegated sender runs the delegate's code, so that account is a dependency too; the sender's
            // own code hash only pins the designation.
            Address? delegated = metadata?.SenderDelegate?.Account ?? (resolveDelegation ? DelegationTargetOf(tx.SenderAddress!) : null);
            FrameTxCodeDependency[] codeDependencies = _codeDependencies.Get(tx.Hash!.ValueHash256);
            FrameTxDependency[] dependencies = new FrameTxDependency[1 + (hasDistinctPayer ? 1 : 0) + (hasDistinctPaymaster ? 1 : 0) + (delegated is not null ? 1 : 0) + codeDependencies.Length];
            int next = 0;
            dependencies[next++] = new(tx.SenderAddress!);
            if (hasDistinctPayer) dependencies[next++] = new(payer!, compareCode && tx.PayerAddress is not null && metadata?.PayerIsCodelessSponsor == true ? ValueKeccak.OfAnEmptyString : null);
            if (hasDistinctPaymaster) dependencies[next++] = new(paymaster!);
            if (delegated is not null) dependencies[next++] = new(delegated, compareCode ? metadata?.SenderDelegate?.CodeHash : null);
            foreach (FrameTxCodeDependency dependency in codeDependencies) dependencies[next++] = new(dependency.Account, compareCode ? dependency.CodeHash : null);

            if (onlyIfTracked) _frameDependencies.Update(tx.Hash!.ValueHash256, dependencies);
            else _frameDependencies.Set(tx.Hash!.ValueHash256, dependencies);
        }

        private static bool HasExpiryDeadline(Transaction tx) => tx.SupportsFrames && FrameTxValidation.TryGetExpiryDeadline(tx, out _);

        [Conditional("DEBUG")]
        private void TrackPoolMutation()
        {
#if DEBUG
            Interlocked.Increment(ref _poolMutations);
#endif
        }

        // A negative count arms the expiry sweep's zero-count fast path for good. Judge the decrement's own result:
        // removal holds no head lock, so re-reading the field lets a concurrent insert hide the excursion.
        [Conditional("DEBUG")]
        private static void AssertExpiringFrameTxCountNotNegative(int remaining) =>
            Debug.Assert(remaining >= 0, "Expiring frame transaction count went negative.");

        // A missed release or decrement persists for the life of the pool, locking the payer out or disarming the
        // expiry sweep. Per head rather than per operation: the walk is O(pool size) and insert and removal are hot.
        [Conditional("DEBUG")]
        private void AssertFrameTxBookkeeping()
        {
#if DEBUG
            for (int attempt = 0; attempt < 3; attempt++)
            {
                // Read before the snapshots, or the window reopens: the pool drops its snapshot cache before
                // raising Removed, so a walk that sees this bump rebuilds behind the handler that released.
                int mutations = Volatile.Read(ref _poolMutations);

                Dictionary<AddressAsKey, UInt256> pooledExposure = [];
                Dictionary<AddressAsKey, int> pooledPaymasters = [];
                int pooledExpiring = 0;
                int pooledFrameTxs = 0;
                AccumulateFrameTxBookkeeping(_transactions.GetSnapshot(), pooledExposure, pooledPaymasters, ref pooledExpiring, ref pooledFrameTxs);
                AccumulateFrameTxBookkeeping(_blobTransactions.GetSnapshot(), pooledExposure, pooledPaymasters, ref pooledExpiring, ref pooledFrameTxs);

                int recordedExpiring = Volatile.Read(ref _expiringFrameTxCount);
                // Staged for every pooled frame tx above the default budget and for none at or below it.
                int expectedRetryRecords = _frameEvictionRetryBudget > 1 ? pooledFrameTxs : 0;
                int recordedRetryRecords = _frameEvictionAttempts.Count;
                List<KeyValuePair<AddressAsKey, UInt256>> recordedExposure = [.. _payerExposure.Reservations];
                List<KeyValuePair<AddressAsKey, int>> recordedPaymasters = [.. _pendingPaymasters.Counts];

                // RemoveTransaction and EvictTransaction run outside the head lock held here, so a mutation across
                // the reading means it was torn rather than the pool inconsistent.
                if (Volatile.Read(ref _poolMutations) != mutations) continue;

                Debug.Assert(recordedExpiring == pooledExpiring,
                    $"Expiring frame transaction count is {recordedExpiring}, but {pooledExpiring} pooled transactions carry a deadline.");
                Debug.Assert(recordedExposure.Count == pooledExposure.Count,
                    $"Payer exposure ledger holds {recordedExposure.Count} payers, but {pooledExposure.Count} are pooled.");
                Debug.Assert(recordedPaymasters.Count == pooledPaymasters.Count,
                    $"Paymaster cap ledger holds {recordedPaymasters.Count} paymasters, but {pooledPaymasters.Count} are pooled.");
                Debug.Assert(recordedRetryRecords == expectedRetryRecords,
                    $"Eviction retry ledger holds {recordedRetryRecords} records, but {expectedRetryRecords} are pooled.");

                foreach (KeyValuePair<AddressAsKey, UInt256> reservation in recordedExposure)
                {
                    // Not Debug.Assert: its message argument is eager, and this one would format once per payer per head.
                    if (!pooledExposure.TryGetValue(reservation.Key, out UInt256 pooled) || pooled != reservation.Value)
                    {
                        Debug.Fail($"Payer {reservation.Key} holds {reservation.Value} reserved, but its pooled transactions total {pooled}.");
                    }
                }

                foreach (KeyValuePair<AddressAsKey, int> counted in recordedPaymasters)
                {
                    if (!pooledPaymasters.TryGetValue(counted.Key, out int pooled) || pooled != counted.Value)
                    {
                        Debug.Fail($"Paymaster {counted.Key} counts {counted.Value} pending, but {pooled} pooled transactions name it.");
                    }
                }

                return;
            }

            if (_logger.IsTrace) _logger.Trace("Frame transaction bookkeeping check skipped: every reading was torn by a concurrent pool mutation.");
#endif
        }

#if DEBUG
        // A restored record's payer and paymaster are both persisted, so it is inside this check's reach.
        private static void AccumulateFrameTxBookkeeping(
            MempoolTransaction[] snapshot, Dictionary<AddressAsKey, UInt256> exposure, Dictionary<AddressAsKey, int> paymasters, ref int expiring, ref int frameTxs)
        {
            foreach (MempoolTransaction tx in snapshot)
            {
                if (tx.SupportsFrames) frameTxs++;
                if (HasExpiryDeadline(tx.Transaction)) expiring++;

                if (PendingPaymasterCache.KeyFor(tx.Transaction) is Address paymaster)
                {
                    paymasters[paymaster] = paymasters.TryGetValue(paymaster, out int pending) ? pending + 1 : 1;
                }

                // A zero cost is never recorded by admission, so it must not be expected back either.
                if (!TryGetPayerReservation(tx, out Address? payer, out UInt256 maxCost) || maxCost.IsZero)
                {
                    continue;
                }

                exposure[payer] = exposure.TryGetValue(payer, out UInt256 running) ? running + maxCost : maxCost;
            }
        }
#endif

        /// <summary>The address an EIP-7702 designation at <paramref name="address"/> points at, or <c>null</c>.</summary>
        private Address? DelegationTargetOf(Address address)
        {
            // Also reached from the head thread by the revalidation sweep, so it takes no pool lock: gated on
            // the account carrying code at all, which keeps a codeless sender to one cached read.
            if (!_accounts.TryGetAccount(address, out AccountStruct account) || !account.HasCode) return null;

            ReadOnlySpan<byte> code = _headInfo.ReadOnlyStateProvider.GetCodeSpan(address);
            return Eip7702Constants.IsDelegatedCode(code)
                ? new Address(code[Eip7702Constants.DelegationHeaderLength..])
                : null;
        }

        private void OnHeadChange(object? sender, BlockReplacementEventArgs e)
        {
            if (_headInfo.IsSyncing)
            {
                DisposeBlockAccountChanges(e.Block);
                return;
            }

            try
            {
                long generation = Interlocked.Increment(ref _headGeneration);
                _headBlocksChannel.Writer.TryWrite(new HeadChange(e, generation));
            }
            catch (Exception exception)
            {
                if (_logger.IsError)
                    _logger.Error(
                        $"Couldn't correctly add or remove transactions from txpool after processing block {e.Block!.ToString(Block.Format.FullHashAndNumber)}.", exception);
            }
        }

        private void OnBlockRemovedFromMain(object? sender, BlockHeaderEventArgs e)
        {
            if (_headInfo.IsSyncing) return;

            // Queued with the head changes so it is handled in order with them.
            _headBlocksChannel.Writer.TryWrite(HeadChange.Removed(e.Header));
        }

        private long ObserveHeadSpec(IReleaseSpec spec)
        {
            HeadSpecObservation? observation = Volatile.Read(ref _headSpecObservation);
            while (!ReferenceEquals(observation?.Spec, spec))
            {
                HeadSpecObservation updated = new(spec, (observation?.Generation ?? 0) + 1);
                HeadSpecObservation? published = Interlocked.CompareExchange(
                    ref _headSpecObservation,
                    updated,
                    observation);

                if (ReferenceEquals(published, observation))
                {
                    return updated.Generation;
                }

                observation = published;
            }

            return observation.Generation;
        }

        private async Task ProcessNewHeads()
        {
            try
            {
                await Task.Run(ProcessNewHeadLoop);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error($"TxPool update after block queue failed.", ex);
            }
        }

        /// <summary>How many blocks' worth of blobs, at the head's maximum, to keep loaded for engine_getBlobs.</summary>
        private const int BlobWarmUpBlocks = 2;
        private Task _warmingBestBlobsTask = Task.CompletedTask;

        /// <summary>Loads the full forms of the blob transactions the next blocks are likeliest to include, off the head loop.</summary>
        private void WarmBestBlobsInBackground()
        {
            if (_blobTransactions is not PersistentBlobTxDistinctSortedPool persistent
                || persistent.Count == 0
                || !_warmingBestBlobsTask.IsCompleted
                || _cts.IsCancellationRequested) return;

            ulong maxBlobCount = _specProvider.GetCurrentHeadSpec().MaxBlobCount;
            int maxBlobs = maxBlobCount > (ulong)int.MaxValue / BlobWarmUpBlocks
                ? int.MaxValue
                : (int)(maxBlobCount * (uint)BlobWarmUpBlocks);
            _warmingBestBlobsTask = Task.Run(() =>
            {
                try
                {
                    persistent.WarmBestBlobs(maxBlobs, _cts.Token);
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    if (_logger.IsDebug) _logger.Debug($"Failed to warm the best blob transactions: {e}");
                }
            });
        }

        private async Task ProcessNewHeadLoop()
        {
            while (await _headBlocksChannel.Reader.WaitToReadAsync(_cts.Token))
            {
                while (_headBlocksChannel.Reader.TryRead(out HeadChange headChange))
                {
                    if (headChange.Args is not { } args)
                    {
                        AddRewoundHeader(headChange.RemovedHeader!);
                        continue;
                    }

                    try
                    {
                        bool bucketsUpdated;
                        bool revalidationRequired;
                        bool reorganised = args.PreviousBlock is not null || _rewoundHeaders.Count > 0;
                        bool extendsPreviousHead = !reorganised && args.Block.ParentHash == _lastBlockHash && _lastBlockNumber + 1 == args.Block.Number;
                        (BlockHeader Head, ArrayPoolList<Hash256> Hashes)? unreferenceable = CollectUnreferenceableRecentRootTransactions(extendsPreviousHead);
                        using ArrayPoolList<Hash256>? unreferenceableHashes = unreferenceable?.Hashes;
                        // Read from the database before the lock, so submissions are not held up by it.
                        using ArrayPoolList<Block>? rewound = LoadCompletedRewind(args.Block);
                        _newHeadLock.EnterWriteLock();
                        try
                        {
                            _transactions.BeginHeadUpdate();
                            ArrayPoolList<AddressAsKey>? accountChanges = args.Block.AccountChanges;
                            // A reorg or a non-sequential block reports its own changes but not what the
                            // abandoned branch reverted, so the list does not describe everything that moved.
                            bool changeListIsComplete = !reorganised && CanUseCache(args.Block, accountChanges);
                            if (!changeListIsComplete)
                            {
                                // Non-sequential block or reorganization detected, reset cache
                                _accountCache.Reset();
                            }
                            else
                            {
                                // Sequential block, just remove changed accounts from cache
                                _accountCache.RemoveAccounts(accountChanges!);
                            }

                            // Collected before the change list is disposed; consumed after included and expired
                            // transactions have left the pool.
                            IReleaseSpec headSpec = _specProvider.GetSpec(args.Block.Header);
                            CollectFrameTxsToRevalidate(changeListIsComplete && ReferenceEquals(_frameVerdictSpec, headSpec) ? accountChanges : null);
                            DisposeBlockAccountChanges(args.Block);

                            _lastBlockNumber = args.Block.Number;
                            _lastBlockHash = args.Block.Hash;

                            CollectReorganisedBlobTxs(args.Block, reorganised);
                            ReAddReorganisedTransactions(args.PreviousBlock);
                            ReAddRewoundTransactions(rewound);
                            RemoveProcessedTransactions(args.Block);
                            _reorganisedBlobTxs.Clear();
                            RemoveExpiredFrameTransactions(args.Block, headSpec);
                            EvictUnreferenceableRecentRootTransactions(unreferenceable);
                            RevalidateFrameTransactions(headSpec);
                            _frameVerdictSpec = headSpec;

                            if (!_headInfo.IsSyncing || _acceptTxWhenNotSynced || reorganised)
                            {
                                _hashCache.ClearCurrentBlockCache();
                            }

                            bucketsUpdated = ReferenceEquals(Volatile.Read(ref _validatedSpec), _specProvider.GetCurrentHeadSpec());
                            revalidationRequired = RequiresRevalidation(bucketsUpdated);
                            if (bucketsUpdated)
                            {
                                UpdateBucketsWithoutRevalidation();
                            }

                            // After the bucket update, which drops what the new head invalidated: shedding answers
                            // capacity pressure, so it must read the pressure that actually remains.
                            ShedNearlyExpiredFrameTransactions(args.Block, headSpec);
                            AssertFrameTxBookkeeping();
                        }
                        finally
                        {
                            _transactions.EndBulkUpdate();
                            _newHeadLock.ExitWriteLock();
                        }

                        if (revalidationRequired)
                        {
                            RequestRevalidation(headChange.Generation);
                        }

                        // Outside _newHeadLock: the finalized number can be a block tree lookup.
                        if (_stateHeaderProvider is not null)
                        {
                            _includedBlobLocations?.PruneFinalized(_stateHeaderProvider.FinalizedBlockNumber);
                        }

                        // Subscribers can re-enter the pool, so invoke them after releasing _newHeadLock.
                        TxPoolHeadChanged?.Invoke(this, args.Block);
                        WarmBestBlobsInBackground();
                        Metrics.TransactionCount = _transactions.Count;
                        Metrics.BlobTransactionCount = _blobTransactions.Count;
                    }
                    catch (Exception e)
                    {
                        if (_logger.IsWarn) _logger.Warn($"TxPool failed to update after block {args.Block.ToString(Block.Format.FullHashAndNumber)} with exception {e}");
                    }
                }
            }

            bool CanUseCache(Block block, [NotNullWhen(true)] ArrayPoolList<AddressAsKey>? accountChanges) => accountChanges is not null && block.ParentHash == _lastBlockHash && _lastBlockNumber + 1 == block.Number;
        }

        private void RequestRevalidation(long generation)
        {
            _latestRevalidationRequest.Update(generation);
            _revalidationChannel.Writer.TryWrite(true);
        }

        private void RequestCurrentSpecRevalidation() => RequestRevalidation(Volatile.Read(ref _headGeneration));

        private bool RequiresRevalidation(bool specValidatedForHead) =>
            !specValidatedForHead
            || Volatile.Read(ref _specChangeMarkerUnpublished);

        private async Task ProcessRevalidations()
        {
            try
            {
                await Task.Run(ProcessRevalidationLoop);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_logger.IsError) _logger.Error("Transaction pool revalidation failed.", ex);
            }
        }

        private async Task ProcessRevalidationLoop()
        {
            while (await _revalidationChannel.Reader.WaitToReadAsync(_cts.Token))
            {
                while (_revalidationChannel.Reader.TryRead(out _)) { }

                long generation = _latestRevalidationRequest.Generation;

                try
                {
                    if (!TryRevalidateCurrentSpec(generation))
                    {
                        _newHeadLock.EnterWriteLock();
                        try
                        {
                            if (!_cts.IsCancellationRequested
                                && !ReferenceEquals(Volatile.Read(ref _validatedSpec), _specProvider.GetCurrentHeadSpec()))
                            {
                                UpdateBucketsWithoutRevalidation();
                            }
                        }
                        finally
                        {
                            _newHeadLock.ExitWriteLock();
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (_logger.IsWarn) _logger.Warn($"Transaction pool failed to update after an unsuccessful revalidation with exception {ex}");
                }
            }
        }

        private void ReAddReorganisedTransactions(Block? previousBlock)
        {
            if (previousBlock is not null)
            {
                Metrics.TransactionsReorged += previousBlock.Transactions.Length;
                Transaction[] txs = previousBlock.Transactions;
                for (int i = 0; i < txs.Length; i++)
                {
                    Transaction tx = txs[i];
                    // Un-mark the hash first: a blob-carrying tx (type-3 or type-6 frame) is re-added below only
                    // from blob storage, and a dropped one must not stay AlreadyKnown or the sender cannot resend.
                    _hashCache.Delete(tx.Hash!);
                    if (tx.Type == TxType.FrameTx) _hashCache.DeleteFromCurrentBlock(FrameTxHash.GetFullHash(tx));
                    if (tx.CarriesBlobs)
                    {
                        continue;
                    }
                    SubmitTx(tx, TxHandlingOptions.None, ownsTransaction: false, peer: null, out _, reAddedFromReorg: true);
                }

                if (_blobReorgsSupportEnabled
                    && _blobTxStorage.TryGetBlobTransactionsFromBlock(previousBlock.Number, out MempoolTransaction[]? blobTxs)
                    && blobTxs is not null)
                {
                    foreach (MempoolTransaction blobTx in blobTxs)
                    {
                        if (_logger.IsTrace) _logger.Trace($"Readded tx {blobTx.Hash} from reorged block {previousBlock.Number} (hash {previousBlock.Hash}) to blob pool");
                        _hashCache.Delete(blobTx.Hash!);
                        if (_reorganisedBlobTxs.ContainsKey(blobTx.Hash!.ValueHash256))
                        {
                            _reorganisedBlobTxs[blobTx.Hash!.ValueHash256] = blobTx;
                        }
                        if (blobTx.SenderAddress is null)
                        {
                            if (!_ecdsa.TryRecoverAddress(blobTx.Transaction, out Address? senderAddress))
                            {
                                RecordUnrecoverableReorgedBlobTx(blobTx.Transaction, previousBlock);
                                continue;
                            }

                            blobTx.SenderAddress = senderAddress;
                        }
                        if (blobTx.Transaction.Type == TxType.FrameTx) _hashCache.DeleteFromCurrentBlock(FrameTxHash.GetFullHash(blobTx.Transaction));
                        SubmitTx(blobTx, TxHandlingOptions.None, ownsTransaction: false, peer: null, out _, reAddedFromReorg: true);
                    }
                    if (_logger.IsTrace) _logger.Trace($"Readded txs from reorged block {previousBlock.Number} (hash {previousBlock.Hash}) to blob pool");

                    _blobTxStorage.DeleteBlobTransactionsFromBlock(previousBlock.Number);
                }
            }
        }

        /// <summary>Loads, in ascending order, the blocks the head moved back past once <paramref name="head"/> completes
        /// the rewind; no head change reports them as its <see cref="BlockReplacementEventArgs.PreviousBlock"/>.</summary>
        /// <remarks>They are reported tip first, ahead of the head changes of the same update. Waiting for the head just
        /// below the lowest of them, the last of that update, re-adds every sender's nonces in ascending order. A head
        /// skipped while syncing leaves them for a later head; there, nonces the chain has passed are rejected again.</remarks>
        /// <returns><c>null</c> while the rewind is incomplete or there is none.</returns>
        private ArrayPoolList<Block>? LoadCompletedRewind(Block head)
        {
            if (_rewoundHeaders.Count == 0) return null;

            _rewoundHeaders.Sort(static (a, b) => a.Number.CompareTo(b.Number));
            if (head.Number + 1 < _rewoundHeaders[0].Number) return null;

            // At most Reorganization.MaxDepth bodies, as the pending headers are capped.
            ArrayPoolList<Block> blocks = [with(_rewoundHeaders.Count)];
            foreach (BlockHeader header in _rewoundHeaders)
            {
                if (TryFindRemovedBlock(header) is { } block)
                {
                    blocks.Add(block);
                }
            }

            _rewoundHeaders.Clear();
            return blocks;
        }

        private Block? TryFindRemovedBlock(BlockHeader header)
        {
            try
            {
                Block? block = _headInfo.FindRemovedBlock(header);
                if (block is null && _logger.IsDebug)
                {
                    _logger.Debug($"Removed block {header.ToString(BlockHeader.Format.FullHashAndNumber)} not found, its transactions are not re-added.");
                }

                return block;
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"Couldn't load removed block {header.ToString(BlockHeader.Format.FullHashAndNumber)}, its transactions are not re-added. {e}");
                return null;
            }
        }

        private void ReAddRewoundTransactions(ArrayPoolList<Block>? rewound)
        {
            if (rewound is null) return;

            foreach (Block block in rewound)
            {
                ReAddReorganisedTransactions(block);
            }
        }

        /// <remarks>Keeps at most <see cref="Reorganization.MaxDepth"/> headers, the lowest: their transactions hold each
        /// sender's next nonces, while those of higher blocks would only open nonce gaps. A rewind past that depth is
        /// beyond what the node keeps state for, so the pool does not try to restore it whole.</remarks>
        private void AddRewoundHeader(BlockHeader header)
        {
            _rewoundHeaders.Add(header);
            if ((ulong)_rewoundHeaders.Count <= Reorganization.MaxDepth) return;

            int highest = 0;
            for (int i = 1; i < _rewoundHeaders.Count; i++)
            {
                if (_rewoundHeaders[i].Number > _rewoundHeaders[highest].Number) highest = i;
            }

            _rewoundHeaders.RemoveAt(highest);
        }

        private void RemoveProcessedTransactions(Block block)
        {
            Transaction[] blockTransactions = block.Transactions;
            // Saved before the removal below, so a blob is in the processed rows by the time its tx leaves the pool.
            ExceptionDispatchInfo? saveFailure = SaveProcessedBlobTransactions(block);
            long discoveredForPendingTxs = 0;
            long discoveredForHashCache = 0;
            long notInMempool = 0;
            long eip1559Txs = 0;
            long eip7702Txs = 0;
            long blobTxs = 0;
            long blobs = 0;

            for (int i = 0; i < blockTransactions.Length; i++)
            {
                Transaction blockTx = blockTransactions[i];
                Hash256 txHash = blockTx.Hash ?? throw new ArgumentException("Hash was unexpectedly null!");

                if (blockTx.Supports1559)
                {
                    eip1559Txs++;
                }

                if (blockTx.SupportsAuthorizationList)
                {
                    eip7702Txs++;
                }

                if (blockTx.CarriesBlobs)
                {
                    blobTxs++;
                    blobs += (long)blockTx.GetBlobCount();
                }

                bool isKnown = IsKnown(txHash);
                if (!isKnown)
                {
                    discoveredForHashCache++;
                }

                bool isPending = RemoveIncludedTransaction(blockTx);
                if (!isPending)
                {
                    discoveredForPendingTxs++;
                    EvictSameNonceCompetitors(blockTx);
                }

                if (!isKnown && !isPending)
                {
                    notInMempool++;
                }
            }

            saveFailure?.Throw();

            long transactionsInBlock = blockTransactions.Length;
            if (transactionsInBlock != 0)
            {
                Metrics.DarkPoolRatioLevel1 = (float)discoveredForHashCache / transactionsInBlock;
                Metrics.DarkPoolRatioLevel2 = (float)discoveredForPendingTxs / transactionsInBlock;
                Metrics.Eip1559TransactionsRatio = (float)eip1559Txs / transactionsInBlock;
                Metrics.Eip7702TransactionsInBlock = eip7702Txs;
                Metrics.BlobTransactionsInBlock = blobTxs;
                Metrics.BlobsInBlock = blobs;
                Metrics.TransactionsSourcedPrivateOrderFlow += notInMempool;
                Metrics.TransactionsSourcedMemPool += transactionsInBlock - notInMempool;
            }
        }

        private bool RemoveIncludedTransaction(Transaction tx)
        {
            bool removed = RemoveTransaction(tx.Hash);
            _broadcaster.EnsureStopBroadcastUpToNonce(tx);
            return removed;
        }

        /// <summary>Evicts the pending transactions whose nonce <paramref name="blockTx"/>, included without passing
        /// through the pool, has taken.</summary>
        /// <remarks>Decided from the block alone, not from the head state, which may already be past this block: a
        /// pending transaction with an included transaction's sender and nonce, in a nonce domain the two share, can
        /// never be included on this chain, while one that only looks stale against the head state may be in a block
        /// the pool has not processed yet.</remarks>
        private void EvictSameNonceCompetitors(Transaction blockTx)
        {
            if (blockTx.SenderAddress is not { } sender) return;

            EvictSameNonceCompetitors(_transactions, sender, blockTx);
            EvictSameNonceCompetitors(_blobTransactions, sender, blockTx);
        }

        private void EvictSameNonceCompetitors(TxDistinctSortedPool pool, Address sender, Transaction blockTx)
        {
            if (!pool.TryGetBucket(sender, out MempoolTransaction[] bucket)) return;

            foreach (MempoolTransaction pooled in bucket)
            {
                if (pooled.Nonce == blockTx.Nonce
                    && CompetingTransactionEqualityComparer.OverlapsNonceDomain(blockTx, pooled.Transaction)
                    && RemoveTransaction(pooled.Hash, out MempoolTransaction? removed))
                {
                    EvictedPending?.Invoke(this, new TxEventArgs(removed.Transaction));
                    Metrics.PendingTransactionsEvicted++;
                    if (_logger.IsTrace) _logger.Trace($"Evicted transaction {removed.Hash}, its nonce was taken by included transaction {blockTx.Hash}.");
                }
            }
        }

        /// <summary>Drops pending EIP-8141 frame transactions whose expiry deadline has passed as of the new head.</summary>
        /// <remarks>The predeploy reverts only once <c>block.timestamp &gt; deadline</c>, so the comparison is strict here too.</remarks>
        // EIP8141-GAP: linear scan; a deadline-ordered index is deferred to the scalable eviction layer.
        private void RemoveExpiredFrameTransactions(Block block, IReleaseSpec spec)
        {
            if (Volatile.Read(ref _expiringFrameTxCount) == 0 || !spec.IsEip8141Enabled)
            {
                return;
            }

            ulong timestamp = block.Timestamp;
            EvictExpiredFrameTransactions(_transactions.GetSnapshot(), timestamp);
            EvictExpiredFrameTransactions(_blobTransactions.GetSnapshot(), timestamp);
        }

        private void EvictExpiredFrameTransactions(MempoolTransaction[] snapshot, ulong timestamp)
        {
            for (int i = 0; i < snapshot.Length; i++)
            {
                Transaction tx = snapshot[i].Transaction;
                if (tx.SupportsFrames
                    && FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline)
                    && timestamp > deadline)
                {
                    if (RemoveTransaction(tx.Hash))
                    {
                        // Unlike a capacity eviction, the hash is deliberately left in _hashCache: an expired
                        // frame tx can never be included, so it must not re-enter the pool.
                        EvictedPending?.Invoke(this, new TxEventArgs(tx));
                        Metrics.PendingTransactionsEvicted++;
                        if (_logger.IsTrace) _logger.Trace($"Evicted expired frame transaction {tx.Hash} (deadline {deadline} < head timestamp {timestamp}).");
                    }
                }
            }
        }

        /// <summary>EIP-8272: collects the pending transactions whose <c>recent_root_verify</c> tuples no longer verify
        /// at the canonical head's <c>current_slot</c>, its <c>slotNumber + 1</c>.</summary>
        /// <remarks>Runs before <c>_newHeadLock</c> is taken, so the storage reads of a full recheck do not hold up
        /// submissions; a transaction admitted meanwhile was validated against the same canonical head. Head events are
        /// consumed after the chain has moved, and admission validates against the canonical head, so the header and the
        /// state are taken as one snapshot of that head, not from the event's block: a transaction admitted against a
        /// newer head is never judged at an older event's slot. Every pending <c>recent_root_verify</c> transaction goes
        /// once the head is before activation or the code at <c>RECENT_ROOT_ADDRESS</c> is not <c>RECENT_ROOT_CODE</c>. A
        /// head extending the previous one only ages tuples out: its block writes the ring-buffer cells of its own slot,
        /// and a pending tuple naming that slot was admitted against the same write, while any other tuple aliasing those
        /// cells is already out of the window. Any other head rereads every recorded entry, which covers a rollback on the
        /// abandoned branch as well as a write on the new one.</remarks>
        private (BlockHeader Head, ArrayPoolList<Hash256> Hashes)? CollectUnreferenceableRecentRootTransactions(bool extendsPreviousHead)
        {
            if (_recentRootDependencies.Count == 0
                || !_headInfo.TryGetHeadState(out BlockHeader? head, out IReadOnlyStateProvider? state))
            {
                return null;
            }

            ArrayPoolList<Hash256> unreferenceable = new(0);
            if (head.SlotNumber is not ulong headSlot
                || !_specProvider.GetSpec(head).IsEip8272Enabled
                || state.GetCodeHash(Eip8272Constants.RecentRootAddress) != Eip8272Constants.RecentRootCodeHash)
            {
                _recentRootDependencies.CollectAll(unreferenceable);
            }
            else if (extendsPreviousHead)
            {
                _recentRootDependencies.CollectExpired(headSlot + 1, unreferenceable);
            }
            else
            {
                _recentRootDependencies.CollectInvalid(state, headSlot + 1, unreferenceable);
            }

            return (head, unreferenceable);
        }

        /// <summary>Evicts the transactions <see cref="CollectUnreferenceableRecentRootTransactions"/> collected.</summary>
        /// <remarks>Every failure, age included, can reverse with a reorg to an earlier slot, so the hash is released
        /// for resubmission. A hash the pool no longer holds only loses its dependency record.</remarks>
        private void EvictUnreferenceableRecentRootTransactions((BlockHeader Head, ArrayPoolList<Hash256> Hashes)? unreferenceable)
        {
            if (unreferenceable is not (BlockHeader head, ArrayPoolList<Hash256> hashes))
            {
                return;
            }

            foreach (Hash256 hash in hashes)
            {
                if (!RemoveTransaction(hash, out MempoolTransaction? pooled))
                {
                    _recentRootDependencies.Remove(hash);
                    continue;
                }

                EvictedPending?.Invoke(this, new TxEventArgs(pooled.Transaction));
                _hashCache.DeleteFromLongTerm(hash);
                Metrics.PendingTransactionsEvicted++;
                if (_logger.IsTrace) _logger.Trace($"Evicted frame transaction {hash}, its recent roots do not verify at head {head.Number}.");
            }
        }

        /// <summary>
        /// Frees one slot in each pool at capacity by shedding the frame transaction nearest its deadline,
        /// lowest effective priority fee first among equals.
        /// </summary>
        /// <remarks>
        /// EIP-8141 "Replacement and Eviction" orders eviction as invalid-against-head, then nearest expiry,
        /// then lowest effective priority fee; the first tier is <see cref="RevalidateFrameTransactions"/>.
        /// Applying the deadline order across the whole pool needs a deadline-ordered index inside the pool
        /// (EIP8141-GAP), so this removes one transaction per pool per head, and only within
        /// <see cref="ExpiryShedHorizonSeconds"/> of the deadline. Shedding a sender's current-nonce
        /// transaction leaves a nonce gap, so the next head's bucket update drops that sender's remainder.
        /// </remarks>
        private void ShedNearlyExpiredFrameTransactions(Block block, IReleaseSpec spec)
        {
            if (Volatile.Read(ref _expiringFrameTxCount) == 0 || !spec.IsEip8141Enabled)
            {
                return;
            }

            // Saturating: a head timestamp near ulong.MaxValue would otherwise trap in a checked build.
            ulong horizon = block.Timestamp > ulong.MaxValue - ExpiryShedHorizonSeconds
                ? ulong.MaxValue
                : block.Timestamp + ExpiryShedHorizonSeconds;
            ShedNearlyExpiredFrameTransactions(_transactions, horizon);
            ShedNearlyExpiredFrameTransactions(_blobTransactions, horizon);
        }

        private void ShedNearlyExpiredFrameTransactions(TxDistinctSortedPool pool, ulong horizon)
        {
            if (!pool.IsFull()) return;

            UInt256 baseFee = _headInfo.CurrentBaseFee;
            bool eip1559Enabled = _specProvider.GetCurrentHeadSpec().IsEip1559Enabled;
            MempoolTransaction[] snapshot = pool.GetSnapshot();

            // One removal clears IsFull, so only the minimum is ever needed: a linear scan, not a sort.
            Transaction? candidate = null;
            ulong bestDeadline = 0;
            UInt256 bestFee = default;
            for (int i = 0; i < snapshot.Length; i++)
            {
                Transaction tx = snapshot[i].Transaction;
                if (!tx.SupportsFrames
                    || !FrameTxValidation.TryGetExpiryDeadline(tx, out ulong deadline)
                    || deadline > horizon)
                {
                    continue;
                }

                UInt256 fee = tx.CalculateMaxPriorityFeePerGas(eip1559Enabled, baseFee);
                if (candidate is null || deadline < bestDeadline || (deadline == bestDeadline && fee < bestFee))
                {
                    (candidate, bestDeadline, bestFee) = (tx, deadline, fee);
                }
            }

            if (candidate is null || !RemoveTransaction(candidate.Hash)) return;

            EvictedPending?.Invoke(this, new TxEventArgs(candidate));
            // Capacity pressure decided this, not expiry: the transaction is still includable, and the
            // pressure reverses within a block, so the hash must stay resubmittable.
            _hashCache.DeleteFromLongTerm(candidate.Hash!);
            Metrics.PendingTransactionsEvicted++;
            Interlocked.Increment(ref Metrics.FrameTxExpiryShedEvictions);
            if (_logger.IsTrace) _logger.Trace($"Shed nearly-expired frame transaction {candidate.Hash} to relieve pool pressure.");
        }

        /// <param name="completeAccountChanges">The head's changed accounts, or <c>null</c> if the list is incomplete or the rules changed.</param>
        private void CollectFrameTxsToRevalidate(ArrayPoolList<AddressAsKey>? completeAccountChanges)
        {
            bool readFailed = false;
            _frameTxsToRevalidate.Clear();
            if (_frameDependencies.Count > 0)
            {
                if (completeAccountChanges is null) _frameDependencies.CollectAll(_frameTxsToRevalidate);
                else _frameDependencies.CollectAffected(completeAccountChanges, ReadCodeHashUnlessInsolvent, _frameTxsToRevalidate);
            }

            // Carried from the previous head: a bound this node spent judged nothing, and a one-off change
            // leaves no later change list that would name the transaction's dependencies again. Unioned last,
            // so a saturated budget spends on this head's changes before the previous head's backlog.
            (_frameTxDeferralsCarried, _frameTxsDeferredToNextHead) = (_frameTxsDeferredToNextHead, _frameTxDeferralsCarried);
            _frameTxsDeferredToNextHead.Clear();
            _frameTxsToRevalidate.UnionWith(_frameTxDeferralsCarried.Keys);

            ValueHash256? ReadCodeHashUnlessInsolvent(Address address)
            {
                if (readFailed) return null;

                AccountStruct account;
                try
                {
                    if (!_headInfo.ReadOnlyStateProvider.TryGetAccount(address, out account)) return null;
                }
                catch (Exception)
                {
                    readFailed = true;
                    return null;
                }

                return account.HasCode || _payerExposure.GetReserved(address) <= account.Balance ? account.CodeHash : null;
            }
        }

        /// <summary>Queues <paramref name="hash"/> for the next head's revalidation sweep, unless it has already
        /// been carried across <see cref="ITxPoolConfig.FrameTxRevalidationDeferralBudget"/> consecutive heads.</summary>
        /// <remarks>Bounded for a different reason on each path it serves: a simulation carried every head holds
        /// the head write lock for work a saturated per-head budget never drains, while a transaction no head
        /// ever judges holds its payer's reservation for good. One allowance per transaction covers both, so a
        /// transaction alternating between them cannot carry for twice as long as either alone. The count is
        /// read from the previous head's map alone, so a head that revalidates without re-deferring clears it;
        /// what stays bounded is the carry feeding itself, not the total.</remarks>
        private bool TryDeferToNextHead(in ValueHash256 hash)
        {
            _frameTxDeferralsCarried.TryGetValue(hash, out int spentHeads);
            if (spentHeads >= _frameRevalidationDeferralBudget) return false;

            _frameTxsDeferredToNextHead[hash] = spentHeads + 1;
            return true;
        }

        /// <summary>Reads a pooled blob-carrying frame transaction back for the head sweep, sidecar-free where it
        /// can be: only the prefix is re-resolved, and reloading the blobs would decode megabytes under this lock.</summary>
        /// <remarks>
        /// The sidecar-free read declines rather than waits when another caller holds the same read, so a
        /// still-pooled transaction can report as absent; that is transient and a carry to the next head covers it.
        /// A record whose full row never landed declines identically every head instead, and left to the carry
        /// alone it would hold its payer's reservation while no head ever reached a verdict on it — the defect the
        /// revalidation sweep exists to close. So once the carry is spent the full read decides, and a record even
        /// that cannot materialise is dropped: nothing can broadcast or include it either.
        /// Neither the decline nor the escalation is counted as a deferral: this path always reaches a verdict
        /// within the carry, and the eviction below counts the one outcome that leaves the pool. What a decline
        /// does cost is the transaction's shared carry, which the simulation site then finds spent.
        /// </remarks>
        private bool TryReadBlobFrameTransaction(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? tx)
        {
            if (_blobTransactions.TryGetValueWithoutBlobs(hash, out tx))
            {
                return true;
            }

            if (!_blobTransactions.ContainsKey(hash)) return false;

            if (TryDeferToNextHead(hash)) return false;
            if (_blobTransactions.TryGetMempoolTransaction(hash, out tx))
            {
                // Decodes the whole sidecar under the head write lock, so it is worth seeing when it happens.
                if (_logger.IsTrace) _logger.Trace($"Reloaded frame transaction {hash} with its sidecar, its sidecar-free read having declined across the carry.");
                return true;
            }

            Hash256 unreadable = hash.ToCommitment();
            if (RemoveTransaction(unreadable, out MempoolTransaction? pooled))
            {
                EvictedPending?.Invoke(this, new TxEventArgs(pooled.Transaction));
                // Resubmittable: what is missing is this node's copy of the sidecar, not the transaction's validity.
                _hashCache.DeleteFromLongTerm(unreadable);
                Interlocked.Increment(ref Metrics.FrameTxRevalidationEvictions);
                Metrics.PendingTransactionsEvicted++;
                if (_logger.IsDebug) _logger.Debug($"Evicted frame transaction {unreadable}, its blob record can no longer be read.");
            }

            return false;
        }

        /// <summary>Revalidates affected pending frame transactions against the new head.</summary>
        /// <remarks>EIP-8141 "Revalidation": revisit changed dependencies and deferred work, or all transactions when the rules change.
        /// Indeterminate simulation leaves transactions pending; removals release admission's reservations.</remarks>
        private void RevalidateFrameTransactions(IReleaseSpec spec)
        {
            if (_frameTxsToRevalidate.Count == 0 || !spec.IsEip8141Enabled)
            {
                _frameTxsToRevalidate.Clear();
                return;
            }

            IReadOnlyStateProvider state = _headInfo.ReadOnlyStateProvider;

            foreach (ValueHash256 hash in _frameTxsToRevalidate)
            {
                if (!_transactions.TryGetValue(hash, out MempoolTransaction? tx)
                    && !TryReadBlobFrameTransaction(hash, out tx))
                {
                    continue;
                }

                if (!tx.SupportsFrames || tx.Frames is null) continue;

                Interlocked.Increment(ref Metrics.FrameTxRevalidations);
                if (!TryRevalidateFrameTransaction(tx, state, spec))
                {
                    // Use the removed record, not a blob transaction's reconstructed copy.
                    if (RemoveTransaction(tx.Hash, out MempoolTransaction? pooled))
                    {
                        EvictedPending?.Invoke(this, new TxEventArgs(pooled.Transaction));
                        // Head-relative invalidity can reverse after a reorg or refund.
                        _hashCache.DeleteFromLongTerm(tx.Hash!);
                        Interlocked.Increment(ref Metrics.FrameTxRevalidationEvictions);
                        Metrics.PendingTransactionsEvicted++;
                        if (_logger.IsTrace) _logger.Trace($"Evicted frame transaction {tx.Hash}, invalid against the new head.");
                    }
                }
            }

            _frameTxsToRevalidate.Clear();
        }

        /// <summary>Whether <paramref name="tx"/> still satisfies the head's payer and paymaster rules.</summary>
        /// <remarks>Solvency and paymaster caps shed surplus in index order. Checking the cap before simulation
        /// saves work but can leave fewer survivors when a later prefix fails.
        /// Dependency updates never recreate entries: block production can evict during simulation.</remarks>
        private bool TryRevalidateFrameTransaction(MempoolTransaction tx, IReadOnlyStateProvider state, IReleaseSpec spec)
        {
            if (!_txPoolConfig.FrameTxWidthEnabled
                && PendingPaymasterCache.KeyFor(tx.Transaction) is Address paymaster
                && _pendingPaymasters.GetPendingCount(paymaster) > Eip8141Constants.MaxPendingTxsUsingNonCanonicalPaymaster
                && FrameTxPaymasterFilter.IsNonCanonicalPaymaster(paymaster, state))
            {
                return false;
            }

            bool stillValid = ResolveFrameTxAgainstHead(tx, state, spec, out Address? resolvedPayer, out bool judged);
            if (stillValid) IndexFrameTxDependencies(tx, resolvedPayer, onlyIfTracked: true, codeJudged: judged);
            return stillValid;
        }

        private bool ResolveFrameTxAgainstHead(MempoolTransaction mempoolTx, IReadOnlyStateProvider state, IReleaseSpec spec, out Address? resolvedPayer, out bool judged)
        {
            resolvedPayer = null;
            judged = true;
            Transaction tx = mempoolTx.Transaction;

            // Matches TxFilteringState: a never-seen sender must read back as code-free, not zero-hashed.
            if (!_accounts.TryGetAccount(tx.SenderAddress!, out AccountStruct senderAccount)) senderAccount = AccountStruct.TotallyEmpty;

            Address? payer;
            FrameTxPayerResolution resolution = FrameTxPayerResolver.Resolve(tx, senderAccount);
            switch (resolution.Outcome)
            {
                case FrameTxPayerOutcome.NoPayer:
                    return false;
                case FrameTxPayerOutcome.Resolved:
                    payer = resolution.Payer;
                    mempoolTx.SimulationMetadata = null;
                    break;
                default:
                    if (_frameTxPrefixSimulator is null) return true;
                    UInt256 widthCharge = _txPoolConfig.FrameTxWidthEnabled
                        && KeyedNonceManager.UsesKeyedNonce(tx)
                        && !(_senderBaselines.TryGetValue(tx.SenderAddress!, out ValueHash256 baseline) && baseline == tx.Hash!.ValueHash256)
                        ? FrameTxWidthCharge.For(tx, spec, _txPoolConfig.FrameTxWidthSafetyFactorPermille)
                        : UInt256.Zero;
                    Address? chargedPaymaster = _txPoolConfig.FrameTxWidthEnabled
                        && PendingPaymasterCache.KeyFor(tx) is Address sponsor
                        && !(_paymasterBaselines.TryGetValue(sponsor, out ValueHash256 sponsorBaseline) && sponsorBaseline == tx.Hash!.ValueHash256)
                        && FrameTxPaymasterFilter.IsNonCanonicalPaymaster(sponsor, state)
                        ? sponsor
                        : null;
                    UInt256 paymasterCharge = chargedPaymaster is null
                        ? UInt256.Zero
                        : FrameTxWidthCharge.For(tx, spec, _txPoolConfig.FrameTxWidthSafetyFactorPermille);
                    if (_senderWidth.GetWidth(tx.SenderAddress!) < widthCharge)
                    {
                        Interlocked.Increment(ref Metrics.PendingTransactionsFrameTxWidthUnmet);
                        return false;
                    }
                    if (chargedPaymaster is not null && !_paymasterWidth.TryReserve(chargedPaymaster, paymasterCharge))
                    {
                        Interlocked.Increment(ref Metrics.PendingTransactionsFrameTxPaymasterWidthUnmet);
                        return false;
                    }
                    // Protocol-verifier claims are state-independent; admission's verdict still holds.
                    FrameTxSimulationResult simulated;
                    bool senderPaid = false;
                    try
                    {
                        simulated = _frameTxPrefixSimulator.Simulate(tx, proofsPreVerified: true, token: _cts.Token);
                        senderPaid = !simulated.NodeBound && _senderWidth.TrySpend(tx.SenderAddress!, widthCharge);
                    }
                    finally
                    {
                        if (chargedPaymaster is not null) _paymasterWidth.Release(chargedPaymaster, senderPaid ? UInt256.Zero : paymasterCharge);
                    }
                    if (!senderPaid && !simulated.NodeBound)
                    {
                        Interlocked.Increment(ref Metrics.PendingTransactionsFrameTxWidthUnmet);
                        return false;
                    }
                    mempoolTx.SimulationMetadata = simulated.Metadata;
                    if (simulated.Outcome != FrameTxSimulationOutcome.Accepted)
                    {
                        judged = false;
                        // Requeue node-bound deferrals so one-off dependency changes are not forgotten.
                        // Prefix timeouts must not requeue forever.
                        if (simulated.NodeBound)
                        {
                            if (TryDeferToNextHead(tx.Hash!.ValueHash256)) Interlocked.Increment(ref Metrics.FrameTxRevalidationsDeferred);
                            else Interlocked.Increment(ref Metrics.FrameTxRevalidationDeferralsExhausted);
                        }

                        return simulated.Indeterminate;
                    }
                    payer = simulated.Payer;
                    // The prefix may now rely on different accounts whose code can change, re-judged against the cap.
                    if (!_codeDependencies.TryUpdate(tx.Hash!.ValueHash256, simulated.CodeDependencies, _txPoolConfig.FrameTxMaxPendingPerDelegatingCode, out bool added)) return false;
                    // An eviction that landed before the entry was added has already released, so release again.
                    if (added && !_transactions.ContainsKey(tx.Hash!.ValueHash256) && !_blobTransactions.ContainsKey(tx.Hash!.ValueHash256))
                    {
                        _codeDependencies.Release(tx.Hash!.ValueHash256);
                    }
                    break;
            }

            if (mempoolTx.PayerAddress == payer)
            {
                return payer is null || _payerExposure.GetReserved(payer) <= BalanceOf(state, payer);
            }

            // Evict a moved payer: concurrent removal could otherwise release the wrong reservation.
            if (mempoolTx.PayerAddress is not null) return false;

            // Unresolved admission held no reservation. Re-index without rewriting the payer (EIP8141-GAP).
            resolvedPayer = payer;
            return true;
        }

        private static UInt256 BalanceOf(IReadOnlyStateProvider state, Address address) =>
            state.TryGetAccount(address, out AccountStruct account) ? account.Balance : UInt256.Zero;

        public void AddPeer(ITxPoolPeer peer)
        {
            if (_broadcaster.AddPeer(peer))
            {
                _retryCache.OnPeerConnected();
                if (_logger.IsTrace) _logger.Trace($"Added a peer to TX pool: {peer}");

                // Announce txs to newly connected peer only if we are synced. If chain head of the peer is higher by
                // more than 16 blocks than our head, skip announcing txs as some of them are probably already processed
                // Also skip announcing if peer's head number is shown as 0 as then we don't know peer's head block yet
                if (peer.HeadNumber != 0 && peer.HeadNumber < _headInfo.HeadNumber + 16)
                {
                    MempoolTransaction[] txSnapshot = _transactions.GetSnapshot();
                    MempoolTransaction[] blobTxSnapshot = _blobTransactions.GetSnapshot();
                    _broadcaster.AnnounceOnce(peer, txSnapshot);
                    _broadcaster.AnnounceOnce(peer, blobTxSnapshot);
                    if (_logger.IsTrace) _logger.Trace($"Announced {txSnapshot.Length} txs and {blobTxSnapshot.Length} blob txs to peer {peer}");
                }
                else
                {
                    if (_logger.IsTrace) _logger.Trace($"Skipped announcing txs to peer {peer} because of syncing. Peer is on head {peer.HeadNumber}, we are at {_headInfo.HeadNumber}");
                }
            }
        }

        public void RemovePeer(PublicKey nodeId)
        {
            if (_broadcaster.RemovePeer(nodeId))
            {
                _retryCache.OnPeerDisconnected();
                if (_logger.IsTrace) _logger.Trace($"Removed a peer from TX pool: {nodeId}");
            }
        }

        public void RemovePeer(ITxPoolPeer peer)
        {
            if (_broadcaster.RemovePeer(peer))
            {
                _retryCache.OnPeerDisconnected();
                if (_logger.IsTrace) _logger.Trace($"Removed a peer from TX pool: {peer.Id}");
            }
        }

        public bool SupportsBlobs { get; }
        public long PendingTransactionsAdded => Volatile.Read(ref _pendingTransactionsAdded);

        /// This is a debug/testing method that clears the entire txpool state.
        /// Currently only used in the Taiko integration tests after chain reorgs.
        public void ResetTxPoolState()
        {
            _newHeadLock.EnterWriteLock();
            try
            {
                // Clear hash cache and account cache
                _hashCache.ClearAll();
                _accountCache.Reset();

                // Also clear all pending transactions
                // Get snapshot first to avoid modifying collection while iterating
                MempoolTransaction[] pendingTxs = _transactions.GetSnapshot();
                foreach (MempoolTransaction tx in pendingTxs)
                {
                    RemoveTransaction(tx.Hash);
                }

                // Clear blob transactions too
                MempoolTransaction[] pendingBlobTxs = _blobTransactions.GetSnapshot();
                foreach (MempoolTransaction tx in pendingBlobTxs)
                {
                    RemoveTransaction(tx.Hash);
                }

                // Update metrics after removal
                Metrics.TransactionCount = _transactions.Count;
                Metrics.BlobTransactionCount = _blobTransactions.Count;
            }
            finally
            {
                _newHeadLock.ExitWriteLock();
            }
        }

        internal RetryCache<PooledTransactionRequestMessage, ValueHash256> RetryCache => _retryCache;

        public AcceptTxResult SubmitTx(MempoolTransaction tx, TxHandlingOptions handlingOptions)
            => SubmitTx(tx, handlingOptions, ownsTransaction: false, peer: null, out _);

        AcceptTxResult IRecyclableTxPool.SubmitOwnedTx(MempoolTransaction tx, object? peer, out bool canRecycle)
        {
            // A derived pool can reimplement ITxPool and retain transactions on rejection.
            if (GetType() != typeof(TxPool))
            {
                canRecycle = false;
                return ((ITxPool)this).SubmitTx(tx, TxHandlingOptions.None);
            }
            return SubmitTx(tx, TxHandlingOptions.None, ownsTransaction: true, peer, out canRecycle);
        }

        void IRecyclableTxPool.CaptureRequestTokens(ReadOnlySpan<ValueHash256> hashes,
            IMessageHandler<PooledTransactionRequestMessage> sender, Span<RetryRequestToken<ValueHash256>> tokens)
            => _retryCache.CaptureRequestTokens(hashes, sender, tokens);

        void IRecyclableTxPool.CompleteRequest(RetryRequestConfirmation? confirmation, bool sent)
            => _retryCache.CompleteRequest(confirmation, sent);

        AcceptTxResult IRecyclableTxPool.SubmitOwnedRequestedTx(MempoolTransaction tx,
            IMessageHandler<PooledTransactionRequestMessage> sender, in RetryRequestToken<ValueHash256> token,
            out bool canRecycle)
        {
            object? progress = tx.Hash is not null && FrameTxHash.GetFullHash(tx.Transaction).ValueHash256.Equals(token.ResourceId)
                ? _retryCache.CaptureUsefulProgress(sender, token) : null;
            AcceptTxResult result = ((IRecyclableTxPool)this).SubmitOwnedTx(tx, sender, out canRecycle);
            if (result == AcceptTxResult.Accepted) _retryCache.RecordUsefulProgress(progress, token);
            return result;
        }

        bool IRecyclableTxPool.TrySubmitKnown(in ValueHash256 hash)
        {
            // Only what SubmitTx settles without reading the body: a syncing pool answers Syncing first.
            if (GetType() != typeof(TxPool)
                || (!_acceptTxWhenNotSynced && _headInfo.IsSyncing)
                || !_hashCache.Get(in hash))
            {
                return false;
            }

            Metrics.PendingTransactionsReceived++;
            Metrics.PendingTransactionsKnown++;
            Metrics.PendingTransactionsDiscarded++;
            if (!_retryCache.IsAwaitingAnnouncement(in hash)) _retryCache.Received(in hash);
            return true;
        }

        private AcceptTxResult SubmitTx(MempoolTransaction mempoolTx, TxHandlingOptions handlingOptions, bool ownsTransaction, object? peer, out bool canRecycle, bool reAddedFromReorg = false)
        {
            Transaction tx = mempoolTx.Transaction;
            ShardBlobNetworkWrapper? wrapper = mempoolTx.NetworkWrapper;
            canRecycle = ownsTransaction && handlingOptions == TxHandlingOptions.None;
            if (!canRecycle)
                PooledBlobBuffers.Disown(wrapper);
            bool startBroadcast = _txPoolConfig.PersistentBroadcastEnabled
                                  && (handlingOptions & TxHandlingOptions.PersistentBroadcast) ==
                                  TxHandlingOptions.PersistentBroadcast;

            if (!_acceptTxWhenNotSynced &&
                _headInfo.IsSyncing &&
                // If local tx allow it to be accepted even when syncing
                !startBroadcast)
            {
                wrapper?.ReturnPooledBuffers();
                return AcceptTxResult.Syncing;
            }

            // Only a frame transaction from a peer draws on a share; the head is read once, so the check and the
            // charge below land on the same one.
            PeerValidationShares? shares = peer is not null && tx.SupportsFrames ? _peerValidationShares : null;
            long headGeneration = Volatile.Read(ref _headGeneration);
            if (shares is not null && !shares.HasShare(peer!, headGeneration))
            {
                Metrics.PendingTransactionsFramePeerShareSpent++;
                wrapper?.ReturnPooledBuffers();
                return AcceptTxResult.FramePeerValidationBudgetSpent;
            }

            Metrics.PendingTransactionsReceived++;

            // assign a sequence number to transaction so we can order them by arrival times when
            // gas prices are exactly the same
            mempoolTx.PoolIndex = Interlocked.Increment(ref _txIndex);

            if (_logger.IsTrace)
            {
                TraceTx(tx, handlingOptions, startBroadcast);
            }

            AcceptTxResult accepted = AcceptTxResult.Invalid;
            bool forgetFrameFullHash = false;

            // The head spec is only readable under the lock below, so the state is declared here for the
            // paymaster release in the finally and built once the spec is in hand.
            TxFilteringState state = default;

            _newHeadLock.EnterReadLock();
            try
            {
                // Disposal sets the flag under the write lock before detaching the handlers that release a pooled
                // transaction's reservations. Answered like a syncing pool, as the sender is not at fault.
                if (_isDisposed)
                {
                    Metrics.PendingTransactionsDiscarded++;
                    wrapper?.ReturnPooledBuffers();
                    return AcceptTxResult.Syncing.WithMessage("Transaction pool is disposed.");
                }
                if (tx.Type == TxType.FrameTx && FrameTxValidation.HashingError(tx) is { } hashingError)
                {
                    Metrics.PendingTransactionsMalformed++;
                    Metrics.PendingTransactionsDiscarded++;
                    wrapper?.ReturnPooledBuffers();
                    return AcceptTxResult.Invalid.WithMessage(hashingError);
                }
                IReleaseSpec headSpec = _specProvider.GetCurrentHeadSpec();
                // Observation and insertion share the head lock so an A -> B -> A transition cannot cross a validation publish unseen.
                ObserveHeadSpec(headSpec);
                state = new(tx, _accounts, headSpec) { ReAddedFromReorg = reAddedFromReorg, NetworkWrapper = wrapper };
                long validationStarted = shares is not null ? Stopwatch.GetTimestamp() : 0;
                accepted = FilterTransactions(mempoolTx, handlingOptions, ref state, ref canRecycle);
                // The filters are the validation; insertion and eviction after them are not the peer's to pay for.
                long validationTicks = shares is not null ? Stopwatch.GetTimestamp() - validationStarted : 0;
                if (accepted)
                {
                    canRecycle = false;
                    accepted = AddCore(mempoolTx, ref state, startBroadcast);
                    if (accepted && tx.CarriesBlobs && !KeyedNonceManager.UsesKeyedNonce(tx))
                        _hashCache.DeleteNonceGap(tx.SenderAddress!, tx.Nonce);
                }
                else
                {
                    if ((accepted == AcceptTxResult.IncompleteBlobData || accepted == AcceptTxResult.BlobVerificationUnavailable) && tx.Hash is not null)
                    {
                        _hashCache.DeleteFromCurrentBlock(FrameTxHash.GetFullHash(tx));
                    }
                    else if (accepted == AcceptTxResult.NonceGap && tx.CarriesBlobs && tx.Hash is not null
                        && FrameTxHash.GetFullHash(tx) is { } hash && tx.SenderAddress is { } sender)
                    {
                        ulong predecessorNonce = tx.Nonce - 1;
                        _hashCache.SetNonceGap(sender, predecessorNonce, hash);
                        if (GapNonceFilter.IsNonceInOrder(tx.Nonce, state.SenderAccount.Nonce, _blobTransactions.GetAccountDomainBucketCount(sender)))
                        {
                            _hashCache.DeleteNonceGap(sender, predecessorNonce);
                            _hashCache.DeleteFromCurrentBlock(hash);
                        }
                    }
                    else if ((accepted == AcceptTxResult.InvalidBlobProofs || state.SidecarRejected) && tx.Hash is not null)
                    {
                        // The hash does not cover the sidecar, so another copy of the transaction may still be valid.
                        _hashCache.DeleteFromCurrentBlock(FrameTxHash.GetFullHash(tx));
                    }
                    else if (tx.Type == TxType.FrameTx && tx.Hash is not null
                        && (accepted == AcceptTxResult.Invalid && state.FrameProofsRejected
                            || accepted == AcceptTxResult.FrameSimulationFailed && tx.Frames is [{ IsProof: true }, ..]
                            || accepted == AcceptTxResult.FrameSimulationDeferred && (!state.FrameValidationYielded || !state.FrameProofsVerified) && tx.Frames is [{ IsProof: true }, ..]))
                    {
                        forgetFrameFullHash = true;
                    }

                    Metrics.PendingTransactionsDiscarded++;
                    wrapper?.ReturnPooledBuffers();
                }

                // Validation that ran and still ended in a rejection is the peer's to pay, whichever step rejected it,
                // unless this node deferred it for a bound of its own: that load is the node's, not the peer's.
                if (shares is not null && !accepted && accepted != AcceptTxResult.FrameSimulationDeferred && state.FrameValidationRan)
                {
                    shares.Charge(peer!, headGeneration, validationTicks);
                }
            }
            finally
            {
                // The cap counts ahead of the filters that follow it, so anything leaving the transaction
                // unpooled — a later rejection or a throw — hands the slot back; AddCore clears the flag
                // once the pool owns it or has released it itself.
                if (state.PaymasterReserved && PendingPaymasterCache.KeyFor(tx) is Address paymaster)
                {
                    _pendingPaymasters.Decrement(paymaster);
                }

                if (state.CodeDependenciesReserved) _codeDependencies.Release(tx.Hash!.ValueHash256);

                if (state.PayerExposureReserved)
                {
                    _payerExposure.Subtract(tx.Hash!);
                }

                if (state.PaymasterWidthReserved && PendingPaymasterCache.KeyFor(tx) is Address sponsor)
                {
                    _paymasterWidth.Release(sponsor, state.PaymasterWidthHeld);
                }

                state.SenderAdmissionGate?.Exit();
                _newHeadLock.ExitReadLock();
            }

            ValueHash256 announcedHash = tx.Hash is null ? default : FrameTxHash.GetFullHash(tx).ValueHash256;
            if (tx.Type == TxType.FrameTx && tx.Hash is not null)
            {
                if (!forgetFrameFullHash) _frameHashByFullHash.Value.Set(announcedHash, tx.Hash.ValueHash256);
                else if (_frameHashByFullHash.IsValueCreated) _frameHashByFullHash.Value.Delete(announcedHash);
            }

            if (state.FrameValidationYielded && _retryCache.TryDefer(in announcedHash))
            {
                _hashCache.DeleteFromCurrentBlock(in announcedHash);
            }
            // A yielded push stays known, so resends buy no validation, and waits for an announcement to refetch it.
            else if (!(state.FrameValidationYielded && _retryCache.TryAwaitAnnouncement(in announcedHash))
                && accepted != AcceptTxResult.Invalid
                && accepted != AcceptTxResult.InvalidBlobProofs
                && accepted != AcceptTxResult.BlobVerificationUnavailable
                && !(accepted == AcceptTxResult.AlreadyKnown && _retryCache.IsAwaitingAnnouncement(in announcedHash)))
            {
                _retryCache.Received(in announcedHash);
            }

            return accepted;

            [MethodImpl(MethodImplOptions.NoInlining)]
            void TraceTx(Transaction tx, TxHandlingOptions handlingOptions, bool startBroadcast)
            {
                bool managedNonce = (handlingOptions & TxHandlingOptions.ManagedNonce) == TxHandlingOptions.ManagedNonce;
                _logger.Trace($"Adding transaction {tx.ToString("  ")} - managed nonce: {managedNonce} | persistent broadcast {startBroadcast}");
            }
        }

        /// <inheritdoc/>
        public bool TryDeferTransactionRequest(in ValueHash256 hash, IMessageHandler<PooledTransactionRequestMessage> handler) =>
            _retryCache.TryDeferRequest(in hash, handler);

        public void NotifyUndelivered(
            in ValueHash256 hash,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler,
            long requestGeneration) =>
            _retryCache.Undelivered(in hash, requestHandler, requestGeneration);

        public void NotifyUndelivered(
            ReadOnlyMemory<ValueHash256> hashes,
            ReadOnlyMemory<long> requestGenerations,
            IMessageHandler<PooledTransactionRequestMessage> requestHandler) =>
            _retryCache.Undelivered(hashes.Span, requestGenerations.Span, requestHandler);

        public AnnounceResult NotifyAboutTx(in ValueHash256 hash, IMessageHandler<PooledTransactionRequestMessage> retryHandler)
            => NotifyAboutTxCore(in hash, retryHandler, out _);

        public AnnounceResult NotifyAboutTx(
            in ValueHash256 hash,
            IMessageHandler<PooledTransactionRequestMessage> retryHandler,
            out long requestGeneration)
            => NotifyAboutTxCore(in hash, retryHandler, out requestGeneration);

        private AnnounceResult NotifyAboutTxCore(
            in ValueHash256 hash,
            IMessageHandler<PooledTransactionRequestMessage> retryHandler,
            out long requestGeneration)
        {
            requestGeneration = 0;
            if (!_acceptTxWhenNotSynced && _headInfo.IsSyncing)
            {
                return AnnounceResult.Delayed;
            }

            if (!IsKnownByAnnouncedHash(in hash))
            {
                return _retryCache.Announced(in hash, retryHandler, out requestGeneration);
            }

            if (!_retryCache.TryClaimUnrequested(in hash, retryHandler, out requestGeneration))
            {
                return AnnounceResult.Delayed;
            }

            _hashCache.DeleteFromCurrentBlock(in hash);
            return AnnounceResult.RequestRequired;
        }

        private AcceptTxResult FilterTransactions(
            MempoolTransaction tx,
            TxHandlingOptions handlingOptions,
            ref TxFilteringState state,
            ref bool canRecycle,
            bool skipSamplingDeferredFilters = false)
        {
            IIncomingTxFilter[] filters = _preHashFilters;
            for (int i = 0; i < filters.Length; i++)
            {
                if (ReferenceEquals(filters[i], _firstPreHashPluginFilter))
                {
                    // Plugin filters can retain the transaction.
                    canRecycle = false;
                    PooledBlobBuffers.Disown(state.NetworkWrapper);
                }

                AcceptTxResult accepted = filters[i].Accept(tx, ref state, handlingOptions);

                if (!accepted)
                {
                    tx.ClearPreHash();
                    return accepted;
                }
            }

            foreach (IIncomingTxFilter filter in skipSamplingDeferredFilters ? _samplingHashFilters : _hashFilters)
            {
                AcceptTxResult accepted = filter.Accept(tx, ref state, handlingOptions);
                if (!accepted) return accepted;
            }

            // Translate only after the cheap admission checks and before validators inspect the proof version.
            // Sampling leaves proof work for the regular submission path.
            if (!skipSamplingDeferredFilters && _txPoolConfig.ProofsTranslationEnabled)
            {
                ShardBlobNetworkWrapper? translated = state.NetworkWrapper;
                AcceptTxResult translation = BlobProofsTranslator.TranslateToCurrentProofVersion(tx.Transaction, ref translated, state.HeadSpec.BlobProofVersion, ProofsManager);
                if (!translation)
                {
                    // The seen mark is keyed by the full hash for frame transactions.
                    _hashCache.DeleteFromCurrentBlock(FrameTxHash.GetFullHash(tx.Transaction));
                    return translation;
                }

                state.NetworkWrapper = translated;
            }

            // Validators and later filters can be supplied by plugins and retain the transaction.
            canRecycle = false;
            PooledBlobBuffers.Disown(state.NetworkWrapper);
            filters = skipSamplingDeferredFilters ? _samplingPostHashFilters : _postHashFilters;
            for (int i = 0; i < filters.Length; i++)
            {
                AcceptTxResult accepted = filters[i].Accept(tx, ref state, handlingOptions);

                if (!accepted) return accepted;
            }

            return AcceptTxResult.Accepted;
        }

        private LightTransaction CreateLightBlobTransaction(MempoolTransaction fullBlobTx, bool isPersistentBroadcast)
        {
            LightTransaction lightTx = new(fullBlobTx) { PendingInsert = fullBlobTx };
            // The in-memory pool keeps the full body anyway, so its light record shares the recipient and calldata
            // that producer filters and priority comparers read.
            if (!_txPoolConfig.BlobsSupport.IsPersistentStorage())
            {
                lightTx.To = fullBlobTx.To;
                lightTx.Data = fullBlobTx.Transaction.Data;
            }

            if (isPersistentBroadcast && fullBlobTx.Transaction.SupportsFrames)
            {
                // Share the pool's live priority while keeping the inputs needed to reprice local frame announcements.
                lightTx.Frames = fullBlobTx.Transaction.Frames;
                lightTx.FrameCalldataStats = fullBlobTx.Transaction.FrameCalldataStats;
            }

            return lightTx;
        }

        private AcceptTxResult AddCore(MempoolTransaction tx, ref TxFilteringState state, bool isPersistentBroadcast)
        {
            IReleaseSpec headSpec = state.HeadSpec;

            // The filters judged this transaction by headSpec. If the pool is marked as validated against a
            // different specification that mark stops covering the pool here, so drop it before the
            // transaction becomes visible to IsRevalidatedFor.
            if (Volatile.Read(ref _validatedSpec) is IReleaseSpec validatedSpec && !ReferenceEquals(validatedSpec, headSpec))
            {
                InvalidateValidatedSpec();
            }

            // EIP-8141: a successful insert hands the payer exposure and paymaster slot to the pool,
            // released on Removed. Every other exit, a throw included, must release them here or they leak.
            TxDistinctSortedPool relevantPool = (tx.CarriesBlobs ? _blobTransactions : _transactions);
            bool reservationSettled = false;
            try
            {
                bool eip1559Enabled = headSpec.IsEip1559Enabled;
                UInt256 effectiveGasPrice = tx.CalculateEffectiveGasPrice(eip1559Enabled, _headInfo.CurrentBaseFee, _headInfo.CurrentFeePerBlobGas, headSpec);

                relevantPool.TryGetBucketsWorstValue(tx.SenderAddress!, out MempoolTransaction? worstTx);
                tx.GasBottleneck = (worstTx is null || effectiveGasPrice <= worstTx.GasBottleneck)
                    ? effectiveGasPrice
                    : worstTx.GasBottleneck;

                if (tx.CarriesBlobs && tx.SupportsFrames && FrameTxValidation.TryCalculateGasBudget(tx.Transaction, headSpec, out _, out _, out ulong maxGas))
                {
                    tx.FrameMaxGas = maxGas;
                }

                // The blob pool holds the light record; the full transaction rides along for it to store.
                MempoolTransaction? fullBlobTx = tx.CarriesBlobs ? tx with { NetworkWrapper = state.NetworkWrapper } : null;
                MempoolTransaction pooledTx = fullBlobTx is null
                    ? tx
                    : fullBlobTx with { Transaction = CreateLightBlobTransaction(fullBlobTx, isPersistentBroadcast), NetworkWrapper = null };
                bool inserted = relevantPool.TryInsert(tx.Hash!, pooledTx, out MempoolTransaction? removed, out MempoolTransaction? previousTail);
                // The reservation is now the pool's, or was already released by a self-eviction Removed.
                reservationSettled = true;

                if (!inserted)
                {
                    // it means it failed on adding to the pool - it is possible when new tx has the same sender
                    // and nonce as already existent tx and is not good enough to replace it
                    // No Removed event fires for this tx, so release the reservations it took.
                    ReleaseFrameTxReservations(tx);
                    Metrics.PendingTransactionsPassedFiltersButCannotReplace++;
                    return AcceptTxResult.ReplacementNotAllowed;
                }

                if (tx.Hash == removed?.Hash)
                {
                    // it means it was added and immediately evicted - pool was full of better txs
                    // Its Removed already released the reservation, so a tx kept only by the broadcaster
                    // under-counts its payer and its paymaster; accepted, as the broadcaster has no hook to release on.
                    // A sponsored frame tx is never sent (EIP-8141), so the broadcaster alone does not make it accepted.
                    if (!isPersistentBroadcast || tx.CarriesBlobs
                        || !FrameTxSponsoredGossipPolicy.Instance.ShouldGossipTransaction(tx.Transaction)
                        || !_broadcaster.Broadcast(tx, true))
                    {
                        // we are adding only to persistent broadcast - not good enough for standard pool,
                        // but can be good enough for TxBroadcaster pool - for local txs only
                        Metrics.PendingTransactionsPassedFiltersButCannotCompeteOnFees++;
                        return AcceptTxResult.FeeTooLowToCompete;
                    }
                    else
                    {
                        return AcceptTxResult.Accepted;
                    }
                }

                relevantPool.UpdateGroup(tx.SenderAddress!, state.SenderAccount, _updateBucketAdded);
                if (state.TakesSenderBaseline)
                {
                    KeyValuePair<AddressAsKey, ValueHash256> baseline = new(tx.SenderAddress!, tx.Hash!.ValueHash256);
                    _senderBaselines[baseline.Key] = baseline.Value;
                    if (!relevantPool.ContainsKey(baseline.Value)) _senderBaselines.TryRemove(baseline);
                }
                if (state.TakesPaymasterBaseline && PendingPaymasterCache.KeyFor(tx.Transaction) is Address paymaster)
                {
                    KeyValuePair<AddressAsKey, ValueHash256> baseline = new(paymaster, tx.Hash!.ValueHash256);
                    _paymasterBaselines[baseline.Key] = baseline.Value;
                    if (!relevantPool.ContainsKey(baseline.Value)) _paymasterBaselines.TryRemove(baseline);
                }
                Interlocked.Increment(ref Metrics.PendingTransactionsAdded);
                Interlocked.Increment(ref _pendingTransactionsAdded);
                if (tx.Transaction.Supports1559) { Metrics.Pending1559TransactionsAdded++; }
                if (tx.CarriesBlobs) { Metrics.PendingBlobTransactionsAdded++; }

                if (removed is not null)
                {
                    EvictedPending?.Invoke(this, new TxEventArgs(removed.Transaction) { ChangesOnlySenderTail = !removed.CarriesBlobs });
                    // transaction which was on last position in sorted TxPool and was deleted to give
                    // a place for a newly added tx (with higher priority) is now removed from hashCache
                    // to give it opportunity to come back to TxPool in the future, when fees drops
                    _hashCache.DeleteFromLongTerm(removed.Hash!);
                    Metrics.PendingTransactionsEvicted++;
                }

                _broadcaster.Broadcast(pooledTx, isPersistentBroadcast);

                _hashCache.SetLongTerm(tx.Hash!);
                NewPending?.Invoke(this, new TxEventArgs(tx.Transaction, state.NetworkWrapper)
                {
                    ChangesOnlySenderTail = previousTail is null || (!headSpec.IsEip8250Enabled && previousTail.Nonce < tx.Nonce)
                });
                Metrics.TransactionCount = _transactions.Count;
                Metrics.BlobTransactionCount = _blobTransactions.Count;
                return AcceptTxResult.Accepted;
            }
            finally
            {
                // The insert can take the record and then throw — the persistent blob pool writes the body inside
                // it — and the reservations are then the pooled record's, released on its Removed. Membership, not
                // ownership: a duplicate admission inserting first strands this call's reservation, caught in DEBUG.
                if (!reservationSettled && !relevantPool.ContainsKey(tx.Hash!.ValueHash256))
                {
                    ReleaseFrameTxReservations(tx);
                }

                // Pooled, the entry is released on Removed; a self-evicting insert already released it there.
                if (state.CodeDependenciesReserved && !relevantPool.ContainsKey(tx.Hash!.ValueHash256))
                {
                    _codeDependencies.Release(tx.Hash!.ValueHash256);
                }

                // Settled either way by here, so the caller's own release must not run again.
                state.PaymasterReserved = false;
                state.CodeDependenciesReserved = false;
                state.PayerExposureReserved = false;
            }
        }

        private void AddPendingDelegations(Transaction tx)
        {
            if (tx.HasAuthorizationList)
            {
                foreach (AuthorizationTuple auth in tx.AuthorizationList)
                {
                    _pendingDelegations.Add(auth);
                }
            }
        }

        private void RemovePendingDelegations(Transaction transaction)
        {
            if (transaction.HasAuthorizationList)
            {
                foreach (AuthorizationTuple auth in transaction.AuthorizationList)
                {
                    _pendingDelegations.Remove(auth);
                }
            }
        }

        /// <summary>
        /// Releases the pending exposure a resolved frame-tx payer reserved at admission
        /// (<see cref="FrameTxPayerExposureFilter"/>) and the slot its paymaster took
        /// (<see cref="FrameTxPaymasterFilter"/>), once the transaction leaves the pool.
        /// </summary>
        /// <remarks>
        /// Covers eviction, replacement, inclusion and reorg removal (all funnel through the pool
        /// <c>Removed</c> event) plus the paths in <see cref="AddCore"/> that never insert.
        /// </remarks>
        private void ReleaseFrameTxReservations(MempoolTransaction tx)
        {
            // Guarded so an ordinary transaction's removal never reaches the ledger's lock.
            if (TryGetPayerReservation(tx, out _, out _))
            {
                _payerExposure.Subtract(tx.Hash!);
            }

            if (PendingPaymasterCache.KeyFor(tx.Transaction) is Address paymaster)
            {
                _pendingPaymasters.Decrement(paymaster);
            }
        }

        /// <summary>The exposure <paramref name="tx"/> holds against its payer for as long as it stays pending.</summary>
        /// <remarks>
        /// Shared with the bookkeeping check so it cannot drift from what the pool actually releases. Replays
        /// what admission recorded rather than re-pricing: a pooled blob-carrying frame transaction is a light
        /// record with no frames to price, and the pricing spec moves with the head besides.
        /// </remarks>
        private static bool TryGetPayerReservation(MempoolTransaction tx, [NotNullWhen(true)] out Address? payer, out UInt256 maxCost)
        {
            payer = tx.SupportsFrames ? tx.PayerAddress : null;
            if (payer is null || tx.PayerExposure is not { } reserved)
            {
                maxCost = UInt256.Zero;
                return false;
            }

            maxCost = reserved;
            return true;
        }

        private void UpdateBucketWithAddedTransaction(in AccountStruct account, EnhancedSortedSet<MempoolTransaction> transactions, ref MempoolTransaction? lastElement, UpdateTransactionDelegate updateTx)
        {
            if (transactions.Count != 0)
            {
                UInt256 balance = account.Balance;
                ulong currentNonce = account.Nonce;

                UpdateGasBottleneckAndMarkForEviction(transactions, currentNonce, balance, lastElement, updateTx, revalidation: null, drops: null);
            }
        }

        /// <summary>Whether every nonce key <paramref name="tx"/> selects still sits at its declared sequence in the supplied state; single-use sets must read 0.</summary>
        private static bool IsKeyedNonceCurrent(Transaction tx, IReadOnlyStateProvider state) =>
            KeyedNonceManager.IsNonceSetValid(state, tx.SenderAddress!, tx.NonceKeys!, tx.Nonce);

        /// <summary>Whether any nonce key <paramref name="tx"/> selects has advanced past its declared sequence in the head state.</summary>
        /// <remarks>A keyed sequence only ever advances, so a key already beyond the declared sequence has spent it for good on this fork.
        /// A single-use set (<see cref="Eip8250Constants.MaxNonceSeq"/>) is behind once any of its keys has been used.</remarks>
        private static bool IsKeyedNonceBehind(Transaction tx, IReadOnlyStateProvider state)
        {
            bool singleUse = tx.Nonce == Eip8250Constants.MaxNonceSeq;
            foreach (UInt256 nonceKey in tx.NonceKeys!)
            {
                ulong current = KeyedNonceManager.CurrentNonceSeq(state, tx.SenderAddress!, in nonceKey);
                if (singleUse ? current != 0 : current > tx.Nonce)
                {
                    return true;
                }
            }

            return false;
        }

        /// <param name="drops">Collects the transactions marked for eviction, when given.</param>
        /// <returns>How many transactions were dropped as invalid under <paramref name="revalidation"/>.</returns>
        private int UpdateGasBottleneckAndMarkForEviction(
            EnhancedSortedSet<MempoolTransaction> transactions,
            ulong currentNonce,
            UInt256 balance,
            MempoolTransaction? lastElement,
            UpdateTransactionDelegate updateTx,
            ForkRevalidation? revalidation,
            List<Transaction>? drops)
        {
            UInt256 previousTxBottleneck = default;
            bool hasPreviousTxBottleneck = false;
            int i = 0;
            UInt256 cumulativeCost = 0;
            IReleaseSpec headSpec = _specProvider.GetCurrentHeadSpec();
            bool isEip1559 = headSpec.IsEip1559Enabled;
            UInt256 feePerBlobGas = _headInfo.CurrentFeePerBlobGas;
            bool evictNextTxs = false;
            int invalidatedByFork = 0;

            foreach (MempoolTransaction tx in TxDistinctSortedPool.InOrder(transactions))
            {
                if (KeyedNonceManager.UsesKeyedNonce(tx.Transaction))
                {
                    if (!IsKeyedNonceCurrent(tx.Transaction, _headInfo.ReadOnlyStateProvider))
                    {
                        MarkForEviction(tx, allowLaterPoolReentrance: !IsKeyedNonceBehind(tx.Transaction, _headInfo.ReadOnlyStateProvider));
                    }
                    else
                    {
                        if (revalidation is not null)
                        {
                            ForkValidationResult keyedValidation = revalidation.Validate(tx.Transaction);
                            if (!keyedValidation.Validation)
                            {
                                invalidatedByFork++;
                                // Keyed sequences advance independently, so removing this leaves no nonce gap to cascade over.
                                MarkForEviction(tx, revalidation.RecordEviction(tx.Transaction, keyedValidation));
                                continue;
                            }
                        }

                        // Measured against the same running total as the account domain: the sender funds both
                        // out of one balance, so retention prices the two together as admission does.
                        UInt256 keyedCumulativeCost = cumulativeCost;
                        if (tx.FeeChargedToSender() && tx.CheckForNotEnoughBalance(cumulativeCost, balance, out keyedCumulativeCost))
                        {
                            MarkForEviction(tx, allowLaterPoolReentrance: true);
                        }
                        else
                        {
                            // Only what is retained stays a liability for the sender's other transactions.
                            cumulativeCost = keyedCumulativeCost;
                            UInt256 keyedBottleneck = tx.CalculateEffectiveGasPrice(isEip1559, _headInfo.CurrentBaseFee, feePerBlobGas, headSpec);
                            if (tx.GasBottleneck != keyedBottleneck)
                            {
                                updateTx(transactions, tx, keyedBottleneck, lastElement);
                            }
                        }
                    }

                    continue;
                }

                if (tx.Nonce < currentNonce)
                {
                    MarkForEviction(tx, false);
                    continue;
                }

                try
                {
                    UInt256 gasBottleneck = 0;

                    if (revalidation is not null)
                    {
                        ForkValidationResult validation = revalidation.Validate(tx.Transaction);

                        if (!validation.Validation)
                        {
                            invalidatedByFork++;
                            MarkForEviction(tx, revalidation.RecordEviction(tx.Transaction, validation), evictFollowingTransactions: true);
                            continue;
                        }
                    }

                    if (!hasPreviousTxBottleneck)
                    {
                        // The clamp is skipped for a payer-funded frame tx: seeded from a balance that never pays it,
                        // it would return zero and pin the whole bucket's ordering key through the running minimum.
                        previousTxBottleneck = tx.Transaction.CalculateAffordableGasPrice(
                            isEip1559,
                            _headInfo.CurrentBaseFee, tx.FeeChargedToSender() ? balance : UInt256.MaxValue);
                        hasPreviousTxBottleneck = true;
                    }

                    // it is not affecting non-blob txs - for them MaxFeePerBlobGas is null, so check is skipped
                    if (tx.Transaction.IsBelowBlobBaseFee(feePerBlobGas))
                    {
                        gasBottleneck = UInt256.Zero;
                    }
                    else if (tx.Nonce == currentNonce + (ulong)i)
                    {
                        UInt256 effectiveGasPrice =
                            tx.CalculateEffectiveGasPrice(isEip1559,
                                _headInfo.CurrentBaseFee, feePerBlobGas, headSpec);

                        // Short-circuits for a frame tx, so its payer-funded cost is left out of the running
                        // total the sender's other transactions are measured against.
                        if (tx.FeeChargedToSender() && tx.CheckForNotEnoughBalance(cumulativeCost, balance, out cumulativeCost))
                        {
                            // balance too low, remove tx from the pool
                            MarkForEviction(tx, false);
                        }

                        gasBottleneck = UInt256.Min(effectiveGasPrice, previousTxBottleneck);
                    }

                    if (tx.GasBottleneck != gasBottleneck)
                    {
                        updateTx(transactions, tx, gasBottleneck, lastElement);
                    }

                    previousTxBottleneck = gasBottleneck;

                    if (evictNextTxs)
                    {
                        MarkForEviction(tx, true);
                    }
                }
                finally
                {
                    i++;
                }
            }

            return invalidatedByFork;

            void MarkForEviction(MempoolTransaction tx, bool allowLaterPoolReentrance, bool evictFollowingTransactions = false)
            {
                _broadcaster.StopBroadcast(tx.Hash!);
                if (allowLaterPoolReentrance) _hashCache.DeleteFromLongTerm(tx.Hash!);
                // A tx dropped for its balance is marked again in the same iteration when it starts the blob
                // cascade or the cascade is already on, so a repeat is always the last entry.
                if (drops is not null && (drops.Count == 0 || !ReferenceEquals(drops[^1], tx.Transaction))) drops.Add(tx.Transaction);
                updateTx(transactions, tx, null, lastElement);
                // Evict all following txs to prevent nonce gaps between blob tx, but a keyed tx spends no account
                // nonce, so removing it leaves no gap for the account-domain txs sorted behind it.
                evictNextTxs |= (tx.CarriesBlobs && !KeyedNonceManager.UsesKeyedNonce(tx.Transaction)) || evictFollowingTransactions;
            }
        }

        private void UpdateBucketsWithoutRevalidation()
        {
            try
            {
                _evictEcdsaDisabledSenders = _specProvider.GetCurrentHeadSpec().IsEip7851Enabled;
                _transactions.UpdatePool(_accounts, _updateBucket);
                _blobTransactions.UpdatePool(_accounts, _updateBucket);
                SurfaceBucketUpdateDrops();
            }
            finally
            {
                _bucketUpdateDrops.Clear();
            }
        }

        /// <summary>Raises <see cref="EvictedPending"/> for each transaction the bucket update dropped that no block up
        /// to the current head includes.</summary>
        /// <remarks>The pool can lag the block tree head, so a dropped transaction may be in a block it has not processed
        /// yet. That is decided from the head state itself: the account cache can lag it too. A transaction whose
        /// nonce the head state has not passed is in no block up to the head. All drops are judged against one head
        /// snapshot, so a head that moves during the loop cannot judge some of them against another chain.</remarks>
        private void SurfaceBucketUpdateDrops()
        {
            if (_bucketUpdateDrops.Count == 0 || !_headInfo.TryGetHeadState(out _, out IReadOnlyStateProvider? state))
            {
                return;
            }

            // A sender's drops are adjacent and its transactions sit in one pool only (TxTypeTxFilter),
            // so its account nonce is read once.
            Address? nonceSender = null;
            ulong? headNonce = null;
            foreach (Transaction tx in _bucketUpdateDrops)
            {
                bool nonceSpent;
                try
                {
                    if (KeyedNonceManager.UsesKeyedNonce(tx))
                    {
                        nonceSpent = IsKeyedNonceBehind(tx, state);
                    }
                    else
                    {
                        if (nonceSender != tx.SenderAddress)
                        {
                            nonceSender = tx.SenderAddress;
                            headNonce = null;
                            headNonce = state.GetNonce(nonceSender!);
                        }

                        // An unreadable nonce was already skipped for this sender's first drop.
                        if (headNonce is not ulong nonce) continue;
                        nonceSpent = tx.Nonce < nonce;
                    }
                }
                catch (MissingTrieNodeException)
                {
                    // Unknown head state cannot rule out the tx's inclusion, and escaping here would cut the rest of
                    // the head update short after the buckets have already changed.
                    continue;
                }

                if (nonceSpent) continue;

                EvictedPending?.Invoke(this, new TxEventArgs(tx));
                Metrics.PendingTransactionsEvicted++;
            }
        }

        private void InitializeValidatedSpec()
        {
            IReleaseSpec headSpec = _specProvider.GetCurrentHeadSpec();
            string expectedMarker = GetSpecChangeValidationMarker(headSpec);
            bool isEmpty = _transactions.Count == 0 && _blobTransactions.Count == 0;
            bool markerMatches = _specChangeValidationStorage?.GetSpecChangeValidationMarker() == expectedMarker;

            if (markerMatches || isEmpty)
            {
                // Retained deletes are process-local and cannot exist during construction.
                _ = TryPublishValidatedSpec(headSpec, expectedMarker);
            }
            else
            {
                if (_specChangeValidationStorage is not null)
                {
                    Volatile.Write(ref _specChangeMarkerUnpublished, true);
                    _specChangeValidationStorage.SetSpecChangeValidationMarker(null);
                }
            }
        }

        private bool TryRevalidateCurrentSpec(long generation)
        {
            try
            {
                return TryRevalidateCurrentSpecCore(generation);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception exception)
            {
                if (_logger.IsWarn) _logger.Warn($"TxPool failed to revalidate transactions after a protocol change with exception {exception}");
                return false;
            }
        }

        private bool TryRevalidateCurrentSpecCore(long generation)
        {
            IReleaseSpec spec;
            long headSpecGeneration;
            bool isEmpty;
            bool isValidated;
            string marker;

            _newHeadLock.EnterWriteLock();
            try
            {
                if (!IsRevalidationGenerationCurrent(generation))
                {
                    return false;
                }

                spec = _specProvider.GetCurrentHeadSpec();
                headSpecGeneration = ObserveHeadSpec(spec);
                marker = GetSpecChangeValidationMarker(spec);
                bool isSpecChangeMarkerUnpublished = Volatile.Read(ref _specChangeMarkerUnpublished);
                isValidated = ReferenceEquals(Volatile.Read(ref _validatedSpec), spec);
                if (isValidated && !isSpecChangeMarkerUnpublished)
                {
                    return true;
                }

                if (!isValidated)
                {
                    ReleaseForkInvalidatedHashesFor(spec);
                    InvalidateValidatedSpec();
                }

                isEmpty = _transactions.Count == 0 && _blobTransactions.Count == 0;
            }
            finally
            {
                _newHeadLock.ExitWriteLock();
            }

            ForkRevalidation? revalidation = isEmpty || isValidated
                ? null
                : new ForkRevalidation(this, spec, generation, headSpecGeneration);
            if (revalidation is { IsComplete: false })
            {
                return false;
            }

            _newHeadLock.EnterWriteLock();
            try
            {
                if (!CanApplyRevalidationResults(spec, headSpecGeneration))
                {
                    RecordAbandonedRevalidation(spec, generation);
                    return false;
                }

                if (revalidation is not null)
                {
                    UpdateGroupDelegate updateBucket = revalidation.UpdateBucket;
                    try
                    {
                        _evictEcdsaDisabledSenders = spec.IsEip7851Enabled;
                        _transactions.UpdatePool(_accounts, updateBucket);
                        _blobTransactions.UpdatePoolForRevalidation(_accounts, updateBucket);
                        SurfaceBucketUpdateDrops();
                    }
                    finally
                    {
                        _bucketUpdateDrops.Clear();
                    }

                    if (revalidation.RemovedCount != 0)
                    {
                        if (_logger.IsInfo) _logger.Info($"Removed {revalidation.RemovedCount:N0} transactions invalid under {spec.Name} after the protocol change.");
                    }
                }

                if (!CanApplyRevalidationResults(spec, headSpecGeneration))
                {
                    InvalidateValidatedSpec();
                    RecordAbandonedRevalidation(spec, generation);
                    return true;
                }

                if (!TryPublishValidatedSpec(spec, marker))
                {
                    return false;
                }

                return true;
            }
            finally
            {
                _newHeadLock.ExitWriteLock();
            }
        }

        private bool IsRevalidationGenerationCurrent(long generation) =>
            !_cts.IsCancellationRequested && generation == Volatile.Read(ref _headGeneration);

        private bool CanApplyRevalidationResults(IReleaseSpec spec, long headSpecGeneration)
        {
            HeadSpecObservation? observation = Volatile.Read(ref _headSpecObservation);
            return !_cts.IsCancellationRequested
                && observation is not null
                && observation.Generation == headSpecGeneration
                && ReferenceEquals(observation.Spec, spec)
                && ReferenceEquals(spec, _specProvider.GetCurrentHeadSpec());
        }

        private bool CanContinueRevalidation(IReleaseSpec spec, long generation, long headSpecGeneration)
        {
            HeadSpecObservation? observation = Volatile.Read(ref _headSpecObservation);
            if (!_cts.IsCancellationRequested
                && observation is not null
                && observation.Generation == headSpecGeneration
                && ReferenceEquals(observation.Spec, spec))
            {
                return true;
            }

            RecordAbandonedRevalidation(spec, generation);
            return false;
        }

        private void RecordAbandonedRevalidation(IReleaseSpec spec, long generation)
        {
            bool isCancellationRequested = _cts.IsCancellationRequested;
            long currentGeneration = Volatile.Read(ref _headGeneration);
            string reason;
            if (isCancellationRequested)
            {
                reason = "shutdown was requested";
            }
            else
            {
                IReleaseSpec currentSpec = _specProvider.GetCurrentHeadSpec();
                reason = !ReferenceEquals(spec, currentSpec)
                    ? $"the head specification changed from {spec.Name} to {currentSpec.Name}"
                    : $"the head changed during the pass (generation {generation}, now {currentGeneration})";
            }

            if (_logger.IsDebug) _logger.Debug($"Abandoned transaction pool revalidation for {spec.Name} because {reason}.");

            if (!isCancellationRequested)
            {
                int consecutiveAbandonments = Interlocked.Increment(ref _consecutiveRevalidationAbandonments);
                if (consecutiveAbandonments == RevalidationAbandonmentWarningThreshold && _logger.IsWarn)
                {
                    _logger.Warn($"Transaction pool revalidation was abandoned for {RevalidationAbandonmentWarningThreshold} consecutive heads; block production will validate fork-sensitive transaction state until a pass completes.");
                }
            }
        }

        private void ReleaseForkInvalidatedHashesFor(IReleaseSpec spec)
        {
            if (_forkInvalidatedSpec is null || ReferenceEquals(_forkInvalidatedSpec, spec))
            {
                return;
            }

            foreach (Hash256 hash in _forkInvalidatedHashes)
            {
                _hashCache.DeleteFromLongTerm(hash);
            }

            _forkInvalidatedHashes.Clear();
            _forkInvalidatedSpec = null;
        }

        private void RememberForkInvalidatedHash(Hash256 hash, IReleaseSpec spec)
        {
            _forkInvalidatedSpec = spec;
            _forkInvalidatedHashes.Add(hash);
        }

        /// <summary>
        /// Attempts to publish the validated specification and its persistence marker.
        /// </summary>
        /// <returns><see langword="false"/> when a retained blob delete cannot yet be flushed.</returns>
        private bool TryPublishValidatedSpec(IReleaseSpec spec, string marker)
        {
            bool deletesFlushed = _blobTransactions.TryFlushPendingRevalidationDeletes();

            lock (_forkStateLock)
            {
                Interlocked.Increment(ref _forkStateVersion);
                try
                {
                    if (deletesFlushed)
                    {
                        _specChangeValidationStorage?.SetSpecChangeValidationMarker(marker);
                        Volatile.Write(ref _specChangeMarkerUnpublished, false);
                        _consecutiveMarkerPublicationDeferrals = 0;
                    }
                    else
                    {
                        Volatile.Write(ref _specChangeMarkerUnpublished, true);
                        _consecutiveMarkerPublicationDeferrals++;
                    }

                    Volatile.Write(ref _validatedSpec, spec);
                    Interlocked.Exchange(ref _consecutiveRevalidationAbandonments, 0);
                }
                finally
                {
                    Interlocked.Increment(ref _forkStateVersion);
                }
            }

            if (!deletesFlushed
                && _consecutiveMarkerPublicationDeferrals == MarkerPublicationDeferralWarningThreshold
                && _logger.IsWarn)
            {
                _logger.Warn("Transaction pool validation marker publication remains deferred while a blob persistence update completes.");
            }
            else if (!deletesFlushed && _logger.IsDebug)
            {
                _logger.Debug("Deferred transaction pool validation marker publication while a blob persistence update completes.");
            }

            return deletesFlushed;
        }

        private void InvalidateValidatedSpec()
        {
            lock (_forkStateLock)
            {
                if (Volatile.Read(ref _validatedSpec) is null)
                {
                    return;
                }

                Interlocked.Increment(ref _forkStateVersion);
                try
                {
                    Volatile.Write(ref _validatedSpec, null);
                    if (_specChangeValidationStorage is not null)
                    {
                        Volatile.Write(ref _specChangeMarkerUnpublished, true);
                        _specChangeValidationStorage.SetSpecChangeValidationMarker(null);
                    }
                }
                finally
                {
                    Interlocked.Increment(ref _forkStateVersion);
                }
            }
        }

        private string GetSpecChangeValidationMarker(IReleaseSpec spec)
        {
            SpecGasCosts gasCosts = spec.GasCosts;
            return FormattableString.Invariant($"1|{ProductInfo.Version}|{ProductInfo.Commit}|{_specChangeValidationFingerprint}|{spec.Name}")
                + FormattableString.Invariant($"|{spec.IsEip2Enabled}|{spec.IsEip155Enabled}|{spec.ValidateChainId}|{spec.IsEip2028Enabled}")
                + FormattableString.Invariant($"|{spec.IsEip2780Enabled}|{spec.IsEip2930Enabled}|{spec.MaxInitCodeSize}")
                + FormattableString.Invariant($"|{spec.IsEip1559Enabled}|{spec.IsEip3860Enabled}|{spec.IsEip4844Enabled}|{spec.IsEip7623Enabled}")
                + FormattableString.Invariant($"|{spec.IsEip7702Enabled}|{spec.IsEip7976Enabled}|{spec.IsEip7981Enabled}|{spec.IsEip8131Enabled}|{spec.IsEip8279Enabled}|{spec.IsEip8037Enabled}|{spec.IsEip8038Enabled}")
                + FormattableString.Invariant($"|{spec.IsEip8141Enabled}|{spec.IsEip8250Enabled}|{spec.IsEip7906Enabled}|{spec.IsEip8272Enabled}")
                + FormattableString.Invariant($"|{gasCosts.TxDataNonZeroMultiplier}|{gasCosts.TotalCostFloorPerToken}|{gasCosts.MaxBlobGasPerBlock}|{gasCosts.MaxBlobGasPerTx}")
                + FormattableString.Invariant($"|{spec.GetTxGasLimitCap()}|{spec.BlobProofVersion}");
        }

        /// <summary>
        /// One pass of pool revalidation against a newly activated release specification.
        /// </summary>
        /// <remarks>
        /// Validation is collected outside the head lock. Persistent blob bodies are read from storage in bounded
        /// batches, avoiding the blob-pool lock and sidecar-cache pollution on the normal path. Storage misses fall
        /// back to the persistent pool because it can own the only copy after a write failed or while it is deferred.
        /// Only the short removal pass runs under the head write lock.
        /// </remarks>
        private sealed class ForkRevalidation
        {
            private const int BlobReadBatchSize = 16;

            private readonly TxPool _pool;
            private readonly IReleaseSpec _spec;
            private readonly Dictionary<Hash256, ForkValidationResult> _invalidTransactions = [];

            public ForkRevalidation(TxPool pool, IReleaseSpec spec, long generation, long headSpecGeneration)
            {
                _pool = pool;
                _spec = spec;
                IsComplete = FindInvalidTransactions(generation, headSpecGeneration);
            }

            public bool IsComplete { get; }

            /// <summary>How many transactions the pass has dropped as invalid under the new specification.</summary>
            public int RemovedCount { get; private set; }

            public void UpdateBucket(in AccountStruct account, EnhancedSortedSet<MempoolTransaction> transactions, ref MempoolTransaction? lastElement, UpdateTransactionDelegate updateTx) =>
                RemovedCount += _pool.UpdateBucketCore(account, transactions, ref lastElement, updateTx, this);

            public ForkValidationResult Validate(Transaction transaction) =>
                _invalidTransactions.GetValueOrDefault(transaction.Hash!);

            public bool RecordEviction(Transaction transaction, in ForkValidationResult validation)
            {
                if (validation.AllowImmediateResubmission)
                {
                    return true;
                }

                if (validation.AllowAfterSpecChange)
                {
                    _pool.RememberForkInvalidatedHash(transaction.Hash!, _spec);
                }

                return false;
            }

            private bool FindInvalidTransactions(long generation, long headSpecGeneration)
            {
                MempoolTransaction[] transactions = _pool._transactions.GetSnapshot();
                for (int i = 0; i < transactions.Length; i++)
                {
                    if (!_pool.CanContinueRevalidation(_spec, generation, headSpecGeneration))
                    {
                        return false;
                    }

                    Transaction transaction = transactions[i].Transaction;
                    RecordValidation(transaction, _pool._specChangeTxValidator.IsWellFormed(transaction, _spec));
                }

                MempoolTransaction[] blobTransactions = _pool._blobTransactions.GetSnapshot();
                TxLookupKey[] keys = new TxLookupKey[BlobReadBatchSize];
                Hash256[] hashes = new Hash256[BlobReadBatchSize];
                MempoolTransaction?[] fullTransactions = new MempoolTransaction?[BlobReadBatchSize];
                int batchCount = 0;

                for (int i = 0; i < blobTransactions.Length; i++)
                {
                    if (!_pool.CanContinueRevalidation(_spec, generation, headSpecGeneration))
                    {
                        return false;
                    }

                    // Both blob pool modes hold light records.
                    LightTransaction lightTransaction = (LightTransaction)blobTransactions[i].Transaction;
                    Hash256 hash = lightTransaction.Hash!;
                    if (_pool._specChangeTxValidator is ILightTxValidator lightTxValidator)
                    {
                        ValidationResult lightValidation = lightTxValidator.IsWellFormedLight(lightTransaction, _spec);
                        if (!lightValidation)
                        {
                            RecordValidation(lightTransaction, lightValidation);
                            continue;
                        }
                    }

                    keys[batchCount] = new TxLookupKey(hash, lightTransaction.SenderAddress!, blobTransactions[i].Timestamp);
                    hashes[batchCount] = hash;
                    batchCount++;

                    if (batchCount == BlobReadBatchSize)
                    {
                        if (!ProcessBlobBatch(batchCount, generation, headSpecGeneration, keys, hashes, fullTransactions))
                        {
                            return false;
                        }

                        batchCount = 0;
                    }
                }

                return batchCount == 0 || ProcessBlobBatch(batchCount, generation, headSpecGeneration, keys, hashes, fullTransactions);
            }

            private bool ProcessBlobBatch(
                int count,
                long generation,
                long headSpecGeneration,
                TxLookupKey[] keys,
                Hash256[] hashes,
                MempoolTransaction?[] fullTransactions)
            {
                Array.Clear(fullTransactions, 0, count);
                _pool._blobTxStorage.TryGetMany(keys, count, fullTransactions);

                for (int i = 0; i < count; i++)
                {
                    if (!_pool.CanContinueRevalidation(_spec, generation, headSpecGeneration))
                    {
                        return false;
                    }

                    MempoolTransaction? fullTransaction = fullTransactions[i];
                    // A failed or deferred storage write can leave the persistent pool owning the only full body.
                    if (fullTransaction is null
                        && !_pool._blobTransactions.TryGetMempoolTransaction(hashes[i], out fullTransaction))
                    {
                        _invalidTransactions[hashes[i]] = ForkValidationResult.MissingBody;
                    }
                    else
                    {
                        ValidationResult validation = _pool._specChangeTxValidator.IsWellFormed(fullTransaction.Transaction, _spec);
                        RecordValidation(fullTransaction.Transaction, validation ? MempoolBlobTxValidator.IsProofVersionValid(fullTransaction.NetworkWrapper, _spec) : validation);
                        fullTransactions[i] = null;
                    }
                }

                return true;
            }

            private void RecordValidation(Transaction transaction, in ValidationResult validation)
            {
                if (!validation)
                {
                    bool invalidTransactionForm = validation.Error == TxErrorMessages.InvalidTransactionForm;
                    _invalidTransactions[transaction.Hash!] = new ForkValidationResult(
                        validation,
                        TxErrorMessages.IsBlobSidecarError(validation.Error),
                        !invalidTransactionForm);
                }
            }
        }

        private readonly record struct ForkValidationResult(
            ValidationResult Validation,
            bool AllowImmediateResubmission,
            bool AllowAfterSpecChange)
        {
            public static ForkValidationResult MissingBody { get; } = new(
                TxErrorMessages.InvalidTransactionForm,
                AllowImmediateResubmission: true,
                AllowAfterSpecChange: false);
        }

        private void UpdateBucket(in AccountStruct account, EnhancedSortedSet<MempoolTransaction> transactions, ref MempoolTransaction? lastElement, UpdateTransactionDelegate updateTx) =>
            UpdateBucketCore(account, transactions, ref lastElement, updateTx, revalidation: null);

        /// <returns>How many transactions were dropped as invalid under <paramref name="revalidation"/>.</returns>
        private int UpdateBucketCore(
            in AccountStruct account,
            EnhancedSortedSet<MempoolTransaction> transactions,
            ref MempoolTransaction? lastElement,
            UpdateTransactionDelegate updateTx,
            ForkRevalidation? revalidation)
        {
            if (transactions.Count == 0)
            {
                return 0;
            }

            if (_evictEcdsaDisabledSenders && account.HasCode
                && DropEcdsaAuthenticatedOfDisabledSender(in account, transactions, lastElement, updateTx, revalidation, out int invalidatedFrameTxs))
            {
                return invalidatedFrameTxs;
            }

            UInt256 balance = account.Balance;
            ulong currentNonce = account.Nonce;
            Transaction? tx = null;
            foreach (MempoolTransaction mempoolTx in transactions)
            {
                Transaction txn = mempoolTx.Transaction;
                if (KeyedNonceManager.UsesKeyedNonce(txn) ? IsKeyedNonceCurrent(txn, _headInfo.ReadOnlyStateProvider) : txn.Nonce == currentNonce)
                {
                    tx = txn;
                    break;
                }
            }

            bool shouldBeDumped = tx is null
                || balance < tx.ValueRef
                || !tx.Supports1559 &&
                (UInt256.MultiplyOverflow((UInt256)tx.GasPrice, tx.GasLimit, out UInt256 cost)
                    || UInt256.AddOverflow(cost, tx.Value, out cost)
                    || balance < cost);

            if (shouldBeDumped)
            {
                int invalidatedByFork = 0;
                foreach (MempoolTransaction mempoolTx in transactions)
                {
                    Transaction transaction = mempoolTx.Transaction;
                    bool allowLaterPoolReentrance = true;
                    if (revalidation is not null)
                    {
                        ForkValidationResult validation = revalidation.Validate(transaction);
                        if (!validation.Validation)
                        {
                            invalidatedByFork++;
                            allowLaterPoolReentrance = revalidation.RecordEviction(transaction, validation);
                        }
                    }

                    if (allowLaterPoolReentrance)
                    {
                        _hashCache.DeleteFromLongTerm(transaction.Hash!);
                    }

                    _bucketUpdateDrops.Add(transaction);
                    updateTx(transactions, mempoolTx, changedGasBottleneck: null, lastElement);
                }

                return invalidatedByFork;
            }

            return UpdateGasBottleneckAndMarkForEviction(transactions, currentNonce, balance, lastElement, updateTx, revalidation, _bucketUpdateDrops);
        }

        /// <summary>Drops the ECDSA-authenticated transactions of a sender whose code is an EIP-7851 ECDSA-disabled delegation.</summary>
        /// <remarks>
        /// EIP-7851 Validation: such transactions are invalid, and pools should evict them when a block disables the sender's
        /// ECDSA authority. EIP-8141 frame transactions are authenticated by the sender's code and stay unless a fork
        /// revalidation invalidates them; a bucket that keeps some takes its nonce and balance update with the next head,
        /// once the dropped transactions have left it.
        /// </remarks>
        /// <param name="invalidatedByFork">How many kept frame transactions the fork revalidation dropped.</param>
        /// <returns>Whether any ECDSA-authenticated transaction was dropped, in which case the bucket takes no other update now.</returns>
        private bool DropEcdsaAuthenticatedOfDisabledSender(
            in AccountStruct account,
            EnhancedSortedSet<MempoolTransaction> transactions,
            MempoolTransaction? lastElement,
            UpdateTransactionDelegate updateTx,
            ForkRevalidation? revalidation,
            out int invalidatedByFork)
        {
            invalidatedByFork = 0;
            if (!HasEcdsaAuthenticated(transactions)
                || !Eip7851Constants.IsEcdsaDisabledDelegatedCode(_headInfo.ReadOnlyStateProvider.GetCodeSpan(in account.CodeHash)))
            {
                return false;
            }

            foreach (MempoolTransaction mempoolTx in transactions)
            {
                Transaction transaction = mempoolTx.Transaction;
                bool allowLaterPoolReentrance = true;
                if (transaction.SupportsFrames)
                {
                    if (revalidation is null) continue;
                    ForkValidationResult validation = revalidation.Validate(transaction);
                    if (validation.Validation) continue;

                    invalidatedByFork++;
                    allowLaterPoolReentrance = revalidation.RecordEviction(transaction, validation);
                }

                _broadcaster.StopBroadcast(transaction.Hash!);
                if (allowLaterPoolReentrance) _hashCache.DeleteFromLongTerm(transaction.Hash!);
                _bucketUpdateDrops.Add(transaction);
                updateTx(transactions, mempoolTx, changedGasBottleneck: null, lastElement);
            }

            return true;

            static bool HasEcdsaAuthenticated(EnhancedSortedSet<MempoolTransaction> transactions)
            {
                foreach (MempoolTransaction mempoolTx in transactions)
                {
                    if (!mempoolTx.Transaction.SupportsFrames) return true;
                }

                return false;
            }
        }

        public bool RemoveTransaction(Hash256? hash) => RemoveTransaction(hash, out _);

        /// <summary>Removes <paramref name="hash"/> from whichever of the pending and blob pools holds it, and raises
        /// <see cref="RemovedPending"/>.</summary>
        /// <param name="hash">Hash of the transaction to remove.</param>
        /// <param name="removed">The record the pool held — the instance the events carry, not a re-decoded copy.</param>
        /// <returns>Whether either pool held the transaction.</returns>
        private bool RemoveTransaction(Hash256? hash, [NotNullWhen(true)] out MempoolTransaction? removed)
        {
            removed = null;
            if (hash is null)
            {
                return false;
            }

            bool hasBeenRemoved = _transactions.TryRemove(hash, out MempoolTransaction? transaction)
                                 || _blobTransactions.TryRemove(hash, out transaction);

            if (transaction is null || !hasBeenRemoved)
            {
                return false;
            }

            removed = transaction;

            RemovedPending?.Invoke(this, new TxEventArgs(transaction.Transaction));

            _broadcaster.StopBroadcast(hash);

            if (_logger.IsTrace) _logger.Trace($"Removed a transaction: {hash}");

            return true;
        }

        /// <inheritdoc/>
        /// <remarks>The long-term cache is cleared, unlike in <see cref="RemoveExpiredFrameTransactions"/>: a payment failure turns on chain state that can change.</remarks>
        public bool EvictTransaction(MempoolTransaction mempoolTx)
        {
            Transaction tx = mempoolTx.Transaction;
            if (_frameEvictionRetryBudget > 1 && tx.SupportsFrames && TrySpendEvictionRetry(tx.Hash!.ValueHash256)) return false;

            if (!RemoveTransaction(tx.Hash)) return false;

            EvictedPending?.Invoke(this, new TxEventArgs(tx));
            _hashCache.DeleteFromLongTerm(tx.Hash!);
            Metrics.PendingTransactionsEvicted++;
            return true;
        }

        /// <summary>Spends one chain head's worth of a pooled frame transaction's eviction retry budget (EIP-8141).</summary>
        /// <remarks>Only ever advances the ledger entry <see cref="StageFrameEvictionRetries"/> opened and never
        /// opens one, so a transaction a concurrent removal has taken out of the pool can neither be granted a
        /// retry nor leave behind a record whose only cleanup has already run.</remarks>
        /// <returns><see langword="true"/> if the transaction keeps its place in the pool.</returns>
        private bool TrySpendEvictionRetry(in ValueHash256 hash)
        {
            long generation = Volatile.Read(ref _headGeneration);
            while (_frameEvictionAttempts.TryGetValue(hash, out (long Head, int Heads) spent))
            {
                if (spent.Head == generation) return spent.Heads < _frameEvictionRetryBudget;

                (long Head, int Heads) advanced = (generation, spent.Heads + 1);
                if (_frameEvictionAttempts.TryUpdate(hash, advanced, spent)) return advanced.Heads < _frameEvictionRetryBudget;
            }

            return false;
        }

        public bool ContainsTx(Hash256 hash, TxType txType) => txType == TxType.Blob
            ? _blobTransactions.ContainsKey(hash)
            // EIP-8141: a type-6 frame tx may carry blobs (blob pool) or not (normal pool), so check both.
            : _transactions.ContainsKey(hash)
                || (txType == TxType.FrameTx && _blobTransactions.ContainsKey(hash))
                || _broadcaster.ContainsTx(hash);

        /// <remarks>The sum of the three stores <see cref="ContainsTx"/> reads, each of which only counts up.</remarks>
        public long GetRemovalGeneration(Address sender) =>
            _transactions.GetRemovalGeneration(sender)
            + _blobTransactions.GetRemovalGeneration(sender)
            + _broadcaster.GetRemovalGeneration(sender);

        /// <summary>Whether the pool knows the transaction a p2p announcement hash names, either by that hash or, for a frame
        /// transaction, by the signature hash its full hash maps to (EIPs#12974).</summary>
        private bool IsKnownByAnnouncedHash(in ValueHash256 hash)
        {
            if (_hashCache.Get(in hash)) return true;
            if (!TryGetPoolHashByFullHash(in hash, out ValueHash256 mapped) && !(_frameHashByFullHash.IsValueCreated && _frameHashByFullHash.Value.TryGet(hash, out mapped))) return false;
            return _hashCache.Get(in mapped);
        }

        private bool TryGetPoolHashByFullHash(in ValueHash256 fullHash, out ValueHash256 poolHash) =>
            _transactions.TryGetKeyByFullHash(in fullHash, out poolHash) || _blobTransactions.TryGetKeyByFullHash(in fullHash, out poolHash);

        public bool TryGetPendingTransactionByFullHash(in ValueHash256 fullHash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            transaction = null;
            return _transactions.TryGetValueByFullHash(in fullHash, out transaction)
                || (_blobTransactions.TryGetKeyByFullHash(in fullHash, out ValueHash256 poolHash)
                    && _blobTransactions.TryGetMempoolTransaction(poolHash, out transaction)
                    && FrameTxHash.GetFullHash(transaction.Transaction).ValueHash256 == fullHash)
                || _broadcaster.TryGetPersistentTxByFullHash(in fullHash, out transaction);
        }

        public bool TryGetPendingTransaction(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
            TryGetPendingTransactionByHash(in hash, out transaction);

        private bool TryGetPendingTransactionByHash(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction) =>
            _blobTransactions.TryGetMempoolTransaction(hash, out transaction)
            || _transactions.TryGetValue(hash, out transaction)
            || _broadcaster.TryGetPersistentTx(hash, out transaction);

        public bool TryGetPendingTransactionWithoutBlobs(in ValueHash256 hash, [NotNullWhen(true)] out MempoolTransaction? transaction)
        {
            if (_blobTransactions.TryGetValueWithoutBlobs(hash, out transaction))
            {
                transaction = BlobTransactionPayload.Elide(transaction);
                return true;
            }

            return _transactions.TryGetValue(hash, out transaction) || _broadcaster.TryGetPersistentTx(hash, out transaction);
        }

        /// <inheritdoc/>
        public PendingTransactionsView GetPendingForProduction(BlockHeader targetBlock, bool filterToReadyTx, UInt256 baseFee)
        {
            long forkStateVersion = Volatile.Read(ref _forkStateVersion);
            IDictionary<AddressAsKey, MempoolTransaction[]> blobTransactions = _blobTransactions.GetProductionSnapshot();
            IDictionary<AddressAsKey, MempoolTransaction[]> transactions;
            if (filterToReadyTx)
            {
                IReleaseSpec spec = _specProvider.GetSpec(targetBlock);
                // Blob selection reserves slots before execution, so a stale candidate can displace an includable one.
                blobTransactions = SelectReadySenders(blobTransactions, baseFee, spec);
                transactions = _transactions.GetProductionSnapshotAllowingPreUpdateMembership(out bool preUpdate);
                // The parent's block can become head before the pool starts its update, so any lock-free read
                // can return membership that predates the parent.
                if (_headInfo.GetProductionParentState(targetBlock) is { } state)
                {
                    transactions = SelectReadySenders(transactions, baseFee, spec, GetParentNonces(targetBlock.ParentHash!, state));
                }
                else if (!preUpdate)
                {
                    transactions = SelectReadySenders(transactions, baseFee, spec);
                }
                // Without parent state, keep candidates for the producer to judge against its own state.
            }
            else
            {
                transactions = _transactions.GetProductionSnapshot();
            }

            return new(transactions, blobTransactions, IsRevalidatedFor(targetBlock, forkStateVersion));
        }

        /// <summary>Gets the payload parent's nonces, shared by every production read for that parent.</summary>
        /// <remarks>The pool's account cache cannot stand in for them, even when the pool's head is the parent: it
        /// fills from whichever block is head at read time.</remarks>
        private ParentNonces GetParentNonces(Hash256 parentHash, IReadOnlyStateProvider parentState)
        {
            ParentNonces? cached = Volatile.Read(ref _productionParentNonces);
            if (cached is not null && cached.ParentHash == parentHash) return cached;

            ParentNonces nonces = new(parentHash, parentState, _txPoolConfig.Size);
            Volatile.Write(ref _productionParentNonces, nonces);
            return nonces;
        }

        /// <summary>
        /// Whether every transaction in the pool has been validated against the specification of
        /// <paramref name="targetBlock"/>.
        /// </summary>
        /// <remarks>
        /// Also requires that specification to be the current chain head one. The fork-state version must remain
        /// stable while a production snapshot is taken; otherwise the snapshot is conservatively reported as
        /// not revalidated and the producer checks its candidates itself.
        /// </remarks>
        internal bool IsRevalidatedFor(BlockHeader targetBlock) =>
            IsRevalidatedFor(targetBlock, Volatile.Read(ref _forkStateVersion));

        private bool IsRevalidatedFor(BlockHeader targetBlock, long forkStateVersion)
        {
            IReleaseSpec targetSpec = _specProvider.GetSpec(targetBlock);
            IReleaseSpec? validatedSpec = Volatile.Read(ref _validatedSpec);
            IReleaseSpec currentSpec = _specProvider.GetCurrentHeadSpec();
            long currentForkStateVersion = Volatile.Read(ref _forkStateVersion);

            return (forkStateVersion & 1) == 0
                && forkStateVersion == currentForkStateVersion
                && ReferenceEquals(targetSpec, validatedSpec)
                && ReferenceEquals(targetSpec, currentSpec);
        }

        // should own transactions (in broadcaster) be also checked here?
        // maybe it should use NonceManager, as it already has info about local txs?
        public ulong GetLatestPendingNonce(Address address)
        {
            ulong maxPendingNonce = _accounts.GetNonce(address);

            bool hasPendingTxs = _transactions.GetBucketCount(address) > 0;
            if (!hasPendingTxs && !(_blobTransactions.GetBucketCount(address) > 0))
            {
                // sender doesn't have txs in any pool, quick return
                return maxPendingNonce;
            }

            TxDistinctSortedPool relevantPool = (hasPendingTxs ? _transactions : _blobTransactions);
            // A gap-free bucket holding no keyed entry is settled by its highest nonce, so the common sender skips
            // the walk that would otherwise run under the pool-wide lock on every poll.
            if (relevantPool.TryGetContiguousPendingNonce(address, maxPendingNonce, out ulong contiguousNonce))
            {
                return contiguousNonce;
            }

            // we are not doing any updating, but lets just use a thread-safe method without any data copying like snapshot
            relevantPool.UpdateGroup(address, (_, transactions) =>
            {
                // This is under the assumption that the addressTransactions are sorted by Nonce.
                // A keyed transaction's Nonce is an EIP-8250 nonce_seq in its own domain: it consumes no account
                // nonce, so it neither advances the count nor bounds the bucket's highest account nonce.
                foreach (MempoolTransaction mempoolTx in transactions)
                {
                    Transaction transaction = mempoolTx.Transaction;
                    if (KeyedNonceManager.UsesKeyedNonce(transaction))
                    {
                        continue;
                    }

                    if (transaction.Nonce != maxPendingNonce)
                    {
                        break;
                    }

                    maxPendingNonce++;
                }

                // we won't do any actual changes
                return Array.Empty<(MempoolTransaction Tx, Action<MempoolTransaction>? Change)>();
            });

            return maxPendingNonce;
        }

        public MempoolTransaction? GetBestTx() => _transactions.GetBest();

        public IEnumerable<MempoolTransaction> GetBestTxOfEachSender() => _transactions.GetFirsts();

        public bool IsKnown(Hash256? hash) => hash is not null && IsKnown(in hash.ValueHash256);

        public bool IsKnown(in ValueHash256 hash) => IsKnownByAnnouncedHash(in hash);

        public event EventHandler<TxEventArgs>? NewPending;
        public event EventHandler<TxEventArgs>? BlobDataReady;
        public event EventHandler<TxEventArgs>? RemovedPending;
        public event EventHandler<TxEventArgs>? EvictedPending;

        public async ValueTask DisposeAsync()
        {
            _newHeadLock.EnterWriteLock();
            try
            {
                if (_isDisposed) return;
                _isDisposed = true;
            }
            finally
            {
                _newHeadLock.ExitWriteLock();
            }
            _timer?.Dispose();
            await _cts.CancelAsync();
            TxPoolHeadChanged -= _broadcaster.OnNewHead;
            _headInfo.HeadChanged -= OnHeadChange;
            _headInfo.BlockRemovedFromMain -= OnBlockRemovedFromMain;
            _headBlocksChannel.Writer.Complete();
            _revalidationChannel.Writer.Complete();
            _transactions.Inserted -= OnInsertedTx;
            _transactions.Removed -= OnRemovedTx;
            _blobTransactions.Inserted -= OnInsertedTx;
            _blobTransactions.Removed -= OnRemovedTx;
            // Removed no longer fires, so anything still reserved would be counted by a gauge no pool can decrement.
            _payerExposure.Clear();
            Interlocked.Add(ref Metrics.FrameTxEvictionRetryLedgerEntries, -_frameEvictionAttempts.Count);
            _frameEvictionAttempts.Clear();
            _senderWidth.Clear();
            _paymasterWidth.Clear();

            await _retryCache.DisposeAsync();
            await _headProcessing;
            await _revalidationProcessing;
            await _warmingBestBlobsTask;
            _broadcaster.Dispose();
            (_blobTransactions as IDisposable)?.Dispose();
            _cts.Dispose();
        }

        private void TimerOnElapsed(object? sender, EventArgs e)
        {
            WriteTxPoolReport(_logger);

            _timer!.Enabled = true;
        }

        internal void ResetAddress(Address address)
        {
            using ArrayPoolList<AddressAsKey> arrayPoolList = new(1);
            arrayPoolList.Add(address);
            _newHeadLock.EnterWriteLock();
            try
            {
                _accountCache.RemoveAccounts(arrayPoolList);
            }
            finally
            {
                _newHeadLock.ExitWriteLock();
            }
        }

        /// <summary>A new head (<paramref name="Args"/>) or a block the head moved back past (<paramref name="RemovedHeader"/>).</summary>
        private readonly record struct HeadChange(BlockReplacementEventArgs? Args, long Generation, BlockHeader? RemovedHeader = null)
        {
            public static HeadChange Removed(BlockHeader header) => new(null, 0, header);
        }

        private sealed record HeadSpecObservation(IReleaseSpec Spec, long Generation);

        /// <summary>Nonces read from the state of one block, which never changes, so they stay valid for as long as
        /// they are kept.</summary>
        /// <remarks>Keeps at most <paramref name="capacity"/> nonces, so senders that churn through the pool while
        /// blocks are built on one parent cannot grow it past the pool size; later senders are read uncached.</remarks>
        private sealed class ParentNonces(Hash256 parentHash, IReadOnlyStateProvider state, int capacity) : IAccountStateProvider
        {
            private readonly ConcurrentDictionary<AddressAsKey, ulong> _nonces = new();
            private int _reserved;

            public Hash256 ParentHash { get; } = parentHash;

            public IReadOnlyStateProvider State { get; } = state;

            public bool TryGetAccount(Address address, out AccountStruct account) => State.TryGetAccount(address, out account);

            public ulong GetNonce(Address address)
            {
                if (_nonces.TryGetValue(address, out ulong nonce)) return nonce;

                nonce = State.GetNonce(address);
                if (Volatile.Read(ref _reserved) < capacity)
                {
                    if (Interlocked.Increment(ref _reserved) > capacity || !_nonces.TryAdd(address, nonce))
                    {
                        Interlocked.Decrement(ref _reserved);
                    }
                }

                return nonce;
            }
        }

        internal sealed class AccountCache : IAccountStateProvider
        {
            private const int Shards = 16;
            internal const int MinCapacity = Shards * 1_024;
            // Bounds what a misconfigured pool size can make the cache allocate.
            internal const int MaxCapacity = 1 << 23;

            private readonly IAccountStateProvider _provider;
            private readonly ClockCache<AddressAsKey, AccountStruct>[] _caches;
            // Per shard, fills publish under the same gate as explicit invalidations; each targeted removal or clear
            // advances the counter.
            private readonly Lock[] _fillGates;
            private readonly long[] _evictions;
            private long _version;

            internal long Version => Volatile.Read(ref _version);

            internal bool TryGetCached(Address address, out AccountStruct account) =>
                _caches[GetCacheIndex(address)].TryGet(address, out account);

            /// <param name="capacity">Accounts to hold over all shards, kept within <see cref="MinCapacity"/> and <see cref="MaxCapacity"/>.</param>
            public AccountCache(IAccountStateProvider provider, int capacity = MinCapacity)
            {
                _provider = provider;
                int shardCapacity = (Math.Clamp(capacity, MinCapacity, MaxCapacity) + Shards - 1) / Shards;
                _caches = new ClockCache<AddressAsKey, AccountStruct>[Shards];
                _fillGates = new Lock[_caches.Length];
                _evictions = new long[_caches.Length];
                for (int i = 0; i < _caches.Length; i++)
                {
                    // Cache per nibble to reduce contention as TxPool is very parallel
                    _caches[i] = new ClockCache<AddressAsKey, AccountStruct>(shardCapacity);
                    _fillGates[i] = new Lock();
                }
            }

            public bool TryGetAccount(Address address, out AccountStruct account)
            {
                int index = GetCacheIndex(address);
                ClockCache<AddressAsKey, AccountStruct> cache = _caches[index];
                if (!cache.TryGet(new AddressAsKey(address), out account))
                {
                    // Sampled before the state read, so an eviction of this shard during the read is seen below.
                    long evictions = Volatile.Read(ref _evictions[index]);
                    bool exists = _provider.TryGetAccount(address, out account);
                    lock (_fillGates[index])
                    {
                        // Compared and stored under the gate, so no eviction can come between the two.
                        if (_evictions[index] == evictions)
                        {
                            cache.Set(address, exists ? account : AccountStruct.TotallyEmpty);
                        }
                    }

                    return exists;
                }
                else
                {
                    Db.Metrics.AddStateTreeCacheHits(1);
                }

                return true;
            }

            // Head updates hold the new-head write lock during this loop. Each listed address takes its shard gate
            // around the delete and the counter advance; processing the list directly avoids grouping and scheduling
            // work while that lock is held.
            public void RemoveAccounts(ArrayPoolList<AddressAsKey> addresses)
            {
                if (addresses.Count == 0) return;
                foreach (AddressAsKey address in addresses.AsSpan())
                {
                    int index = GetCacheIndex(address.Value);
                    lock (_fillGates[index])
                    {
                        _caches[index].Delete(address);
                        AdvanceEvictions(index);
                    }
                }
                Interlocked.Increment(ref _version);
            }

            private static int GetCacheIndex(Address address) => address.Bytes[^1] & 0xf;

            public void Reset()
            {
                for (int i = 0; i < _caches.Length; i++)
                {
                    lock (_fillGates[i])
                    {
                        _caches[i].Clear();
                        AdvanceEvictions(i);
                    }
                }
                Interlocked.Increment(ref _version);
            }

            // Remove, then advance, under the gate: a fill that samples the new count reads state after the removal.
            private void AdvanceEvictions(int index) => Volatile.Write(ref _evictions[index], _evictions[index] + 1);
        }

        private static void WriteTxPoolReport(in ILogger logger)
        {
            if (!logger.IsInfo)
            {
                return;
            }

            float preStateDiscards = (float)(Metrics.PendingTransactionsTooLowFee + Metrics.PendingTransactionsKnown + Metrics.PendingTransactionsGasLimitTooHigh) / Metrics.PendingTransactionsDiscarded;
            float receivedDiscarded = (float)Metrics.PendingTransactionsDiscarded / Metrics.PendingTransactionsReceived;

            // Set divisions by zero to 0
            if (float.IsNaN(preStateDiscards)) preStateDiscards = 0;
            if (float.IsNaN(receivedDiscarded)) receivedDiscarded = 0;

            logger.Info(@$"
------------------------------------------------
TxPool: {Metrics.TransactionCount:N0} txns queued
BlobPool: {Metrics.BlobTransactionCount:N0} txns queued
------------------------------------------------
Sent
* Transactions:         {Metrics.PendingTransactionsSent,24:N0}
* Hashes:               {Metrics.PendingTransactionsHashesSent,24:N0}
------------------------------------------------
Received
* Transactions:         {Metrics.PendingTransactionsReceived,24:N0}
* Hashes:               {Metrics.PendingTransactionsHashesReceived,24:N0}
------------------------------------------------
Discarded at Filter Stage:
1.  NotSupportedTxType  {Metrics.PendingTransactionsNotSupportedTxType,24:N0}
2.  Tx Too Large:       {Metrics.PendingTransactionsSizeTooLarge,24:N0}
3.  GasLimitTooHigh:    {Metrics.PendingTransactionsGasLimitTooHigh,24:N0}
4.  TooLow PriorityFee: {Metrics.PendingTransactionsTooLowPriorityFee,24:N0}
5.  TooLow FeePerBlobGa:{Metrics.PendingTransactionsTooLowFeePerBlobGas,24:N0}
6.  Too Low Fee:        {Metrics.PendingTransactionsTooLowFee,24:N0}
7.  Malformed:          {Metrics.PendingTransactionsMalformed,24:N0}
8.  Null Hash:          {Metrics.PendingTransactionsNullHash,24:N0}
9.  Duplicate:          {Metrics.PendingTransactionsKnown,24:N0}
10.  Unknown Sender:    {Metrics.PendingTransactionsUnresolvableSender,24:N0}
11. Conflicting TxType: {Metrics.PendingTransactionsConflictingTxType,24:N0}
12. NonceTooFarInFuture {Metrics.PendingTransactionsNonceTooFarInFuture,24:N0}
13. Zero Balance:       {Metrics.PendingTransactionsZeroBalance,24:N0}
14. Balance < tx.value: {Metrics.PendingTransactionsBalanceBelowValue,24:N0}
15. Balance Too Low:    {Metrics.PendingTransactionsTooLowBalance,24:N0}
16. Nonce used:         {Metrics.PendingTransactionsLowNonce,24:N0}
17. Nonces skipped:     {Metrics.PendingTransactionsNonceGap,24:N0}
18. Failed replacement  {Metrics.PendingTransactionsPassedFiltersButCannotReplace,24:N0}
19. Cannot Compete:     {Metrics.PendingTransactionsPassedFiltersButCannotCompeteOnFees,24:N0}
------------------------------------------------
Validated via State:    {Metrics.PendingTransactionsWithExpensiveFiltering,24:N0}
------------------------------------------------
Total Discarded:        {Metrics.PendingTransactionsDiscarded,24:N0}
------------------------------------------------
Discard Ratios:
* Pre-state Discards:   {preStateDiscards,24:P5}
* Received Discarded:   {receivedDiscarded,24:P5}
------------------------------------------------
Total Added:            {Metrics.PendingTransactionsAdded,24:N0}
* Eip1559 Added:        {Metrics.Pending1559TransactionsAdded,24:N0}
* Blob Added:           {Metrics.PendingBlobTransactionsAdded,24:N0}
------------------------------------------------
Total Evicted:          {Metrics.PendingTransactionsEvicted,24:N0}
------------------------------------------------
Ratios in last block:
* Eip1559 Transactions: {Metrics.Eip1559TransactionsRatio,24:P5}
* DarkPool Level1:      {Metrics.DarkPoolRatioLevel1,24:P5}
* DarkPool Level2:      {Metrics.DarkPoolRatioLevel2,24:P5}
Amounts:
* Blob txs:             {Metrics.BlobTransactionsInBlock,24:N0}
* Blobs:                {Metrics.BlobsInBlock,24:N0}
* Eip7702 txs:          {Metrics.Eip7702TransactionsInBlock,24:N0}
------------------------------------------------
Db usage:
* BlobDb writes:        {Db.Metrics.DbWrites.GetValueOrDefault("BlobTransactions"),24:N0}
* BlobDb reads:         {Db.Metrics.DbReads.GetValueOrDefault("BlobTransactions"),24:N0}
------------------------------------------------
");
        }

        // Cleanup ArrayPoolList AccountChanges as they are not used anywhere else
        private static void DisposeBlockAccountChanges(Block block) => block.DisposeAccountChanges();
    }

    /// <summary>
    /// Retains the newest requested revalidation generation independently of the lossy wake-up channel.
    /// </summary>
    /// <remarks>
    /// Producers must update the generation before signalling the channel. The consumer must drain pending
    /// signals before reading <see cref="Generation"/>, so every consumed signal is covered by the observed generation.
    /// </remarks>
    internal sealed class LatestRevalidationRequest
    {
        private long _generation;

        public long Generation => Volatile.Read(ref _generation);

        public void Update(long generation)
        {
            long current = Volatile.Read(ref _generation);
            while (generation > current)
            {
                long observed = Interlocked.CompareExchange(ref _generation, generation, current);
                if (observed == current)
                {
                    return;
                }

                current = observed;
            }
        }
    }
}
