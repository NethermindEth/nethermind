// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net.Quic;
using System.Text;
using Multiformats.Address;
using Nethermind.BeaconChain;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.ReqResp;
using Nethermind.BeaconChain.P2P.ReqResp.Protocols;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.LightClient.Consensus;
using Nethermind.Libp2p.Core;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Config;
using Nethermind.RocksDbBindings;
using Testably.Abstractions;
using BeaconPeerManager = Nethermind.BeaconChain.P2P.PeerManager;

namespace Nethermind.LightClient;

/// <summary>Obtains light-client SSZ messages directly from connected beacon peers.</summary>
internal sealed class BeaconPeerTransport : IAsyncDisposable
{
    private const int MaxPeerCount = 32;
    private static readonly TimeSpan PeerRequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PeerSearchInterval = TimeSpan.FromSeconds(3);
    private readonly IPResolver _ipResolver;
    private readonly BeaconP2P _p2p;
    private readonly BeaconDiscovery _discovery;
    private readonly BeaconPeerManager _peers;
    private readonly BeaconChainStatusHolder _status;
    private readonly ulong _slotsPerEpoch;
    private readonly LightClientGossip _gossip;
    private readonly Nethermind.Logging.ILogger _logger;
    private readonly PeerRequests _bootstrapRequests;
    private readonly PeerRequests _updateRequests;
    private readonly PeerRequests _optimisticRequests;
    private readonly PeerRequests _finalityRequests;
    private readonly PeerProviders _providers;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private Task? _peerLoop;
    private TaskCompletionSource? _bootstrapPeerAdmission;
    private bool _needsCommitteeSupplier = true;

    internal int PeerCount => _peers.PeerCount;
    internal Task GossipCompletion => _gossip.Completion;
    internal bool NeedsCommitteeSupplier
    {
        get => Volatile.Read(ref _needsCommitteeSupplier);
        set => Volatile.Write(ref _needsCommitteeSupplier, value);
    }

    internal BeaconPeerTransport(BeaconChainSpec spec, ILogManager logManager, IColumnsDb<BeaconChainDbColumns> db,
        INetworkStorage? peerStorage = null, int p2pPort = 9050, int discoveryPort = 9050,
        TimeProvider? time = null, int quicPort = 9051)
    {
        _logger = logManager.GetClassLogger<BeaconPeerTransport>();
        _time = time ?? TimeProvider.System;
        _providers = new(spec, _time, _logger, db.GetColumnDb(BeaconChainDbColumns.Metadata));
        _bootstrapRequests = new(time, _logger, _providers, RecycleUnavailableBootstrapAsync, concurrency: 3);
        _updateRequests = new(time, _logger, _providers, concurrency: 3);
        _optimisticRequests = new(time, _logger, _providers, concurrency: 3);
        _finalityRequests = new(time, _logger, _providers, concurrency: 3);
        _gossip = new(spec, logManager, time);
        bool quicSupported = QuicListener.IsSupported && QuicConnection.IsSupported;
        if (!quicSupported && quicPort > 0 && _logger.IsWarn)
            _logger.Warn("QUIC is unavailable on this platform; beacon P2P will use TCP. Install the platform's MsQuic runtime to enable QUIC.");
        LightClientBeaconConfig config = new()
        {
            P2PPort = p2pPort,
            Discv5Port = discoveryPort,
            QuicPort = quicSupported ? quicPort : 0,
            MinPeerCount = 4,
            TargetPeerCount = 16,
            MaxPeerCount = MaxPeerCount,
            CustodyGroupCount = 0,
        };
        BeaconChainStore store = new(db, spec);
        ITimestamper clock = Timestamper.Default;
        _slotsPerEpoch = spec.SlotsPerEpoch;
        _status = new(spec, clock)
        {
            EarliestAvailableSlotSource = () => spec.GetSlotAtTime((ulong)_time.GetUtcNow().ToUnixTimeSeconds()) + 1,
            CurrentStatus = new StatusMessageV2 { FinalizedRoot = Hash256.Zero, HeadRoot = Hash256.Zero },
        };
        _ipResolver = new IPResolver(new NetworkConfig(), logManager);
        _p2p = new BeaconP2P(config, spec, store, _status, new LocalMetadataSource(config, store, validateStoreSchema: false),
            new DataColumnSidecarPool(), new ExecutionPayloadEnvelopePool(), logManager,
            peerPool: new Lazy<IBeaconSyncPeerPool>(() => _peers!), configureGossip: _gossip.Configure, lightClientRequests: true);
        _discovery = new BeaconDiscovery(config, spec, store, _ipResolver, clock, logManager, peerStorage);
        _peers = new BeaconPeerManager(_p2p, config, _status, logManager, _discovery, clock);
        _gossip.ValidatedUpdate = (source, slot) =>
        {
            _providers.RecordGossip(source, slot);
            if (_logger.IsDebug)
            {
                bool connected = _peers.TryGetPeer(source.ToString(), out PeerRecord record) && record.State == PeerConnectionState.Connected;
                _logger.Debug($"Authenticated light-client gossip supplier {source}: attested slot {slot}, connected {connected}, direction {(connected ? record.Direction : (PeerDirection?)null)}, address {(connected ? record.LastKnownMultiaddr : null)}, agent {(connected ? record.AgentVersion : null)}");
            }
        };
        _peers.PeerAdmitted += peer =>
        {
            if (_peers.TryGetPeer(PeerProviders.Identity(peer.Id), out PeerRecord record) && record.State == PeerConnectionState.Connected)
            {
                _providers.Admit(peer, record.Direction);
                if (Volatile.Read(ref _bootstrapPeerAdmission) is { } admission && _bootstrapRequests.CanRequest<LightClientBootstrap>(peer))
                    admission.TrySetResult();
            }
            else if (_logger.IsDebug) _logger.Debug($"Admitted beacon peer {peer.Id} no longer has a connected peer-directory record");
        };
    }

    /// <summary>Advertises no data custody while preserving the full-node configuration's minimum custody requirement.</summary>
    private sealed class LightClientBeaconConfig : BeaconChainConfig, IBeaconChainConfig
    {
        public new ulong CustodyGroupCount { get; set; }
    }

    internal void PublishVerifiedHeads(LightClientHeader finalized, LightClientHeader optimistic, Hash256 bootstrapRoot)
    {
        BeaconBlockHeader finalizedBeacon = finalized.Beacon!;
        BeaconBlockHeader head = optimistic.Beacon!;
        Hash256 finalizedRoot = SszRoots.HashTreeRoot(finalizedBeacon);
        // Finality proofs omit the epoch; a non-boundary bootstrap block alone does not prove any checkpoint root.
        ulong finalizedEpoch = finalizedBeacon.Slot / _slotsPerEpoch + (finalizedBeacon.Slot % _slotsPerEpoch == 0 ? 0UL : 1UL);
        if (finalizedEpoch == 0 || finalizedBeacon.Slot % _slotsPerEpoch != 0 && finalizedRoot == bootstrapRoot)
        {
            finalizedRoot = Hash256.Zero;
            finalizedEpoch = 0;
        }
        _status.Publish(new StatusMessageV2
        {
            FinalizedRoot = finalizedRoot,
            FinalizedEpoch = finalizedEpoch,
            HeadRoot = SszRoots.HashTreeRoot(head),
            HeadSlot = head.Slot,
        }, fullHeadRoot: null);
    }

    /// <summary>Opens durable beacon identity and ENR sequence storage owned by the caller.</summary>
    internal static ColumnsDb<BeaconChainDbColumns> OpenPeerDb(string dataDirectory, BeaconChainSpec spec, ILogManager logs)
    {
        string path = Path.GetFullPath(Path.Combine(dataDirectory, "cl", spec.ChainId.ToString(), "network"));
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            DirectoryInfo directory = Directory.CreateDirectory(path, ownerOnly);
            if (directory.LinkTarget is not null)
                throw new IOException($"Beacon networking storage '{path}' must be a directory, not a symbolic link.");
            if (File.GetUnixFileMode(path) != ownerOnly)
            {
                File.SetUnixFileMode(path, ownerOnly);
                if (File.GetUnixFileMode(path) != ownerOnly)
                    throw new IOException($"Cannot establish owner-only permissions for beacon networking storage '{path}'.");
            }
        }
        DbConfig config = new()
        {
            WriteAheadLogSync = true,
            EnableMetricsUpdater = false,
            MaxOpenFiles = 64,
            AdditionalRocksDbOptions = "write_buffer_size=262144;max_write_buffer_number=2;block_based_table_factory.block_cache=262144;target_file_size_base=262144;max_bytes_for_level_base=1048576;",
        };
        // Every column owns its explicitly configured block cache; the factory's required shared cache is unused.
        using HyperClockCacheWrapper sharedCache = new(262144);
        RocksDbFactory factory = new(new RocksDbConfigFactory(config, new PruningConfig(), new HardwareInfo(), logs, validateConfig: false),
            config, sharedCache, new RealFileSystem(), logs, path);
        ColumnsDb<BeaconChainDbColumns> db = (ColumnsDb<BeaconChainDbColumns>)factory.CreateColumnsDb<BeaconChainDbColumns>(
            new DbSettings("lightClientBeacon", path) { PersistRepairMarkerUntilAcknowledged = true, SkipMetricsTracking = true });
        if (db.WasRepairedOnOpen)
        {
            db.Dispose();
            throw new InvalidDataException("Beacon networking storage was repaired; restore it before reusing its identity and ENR sequence.");
        }
        return db;
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        await _p2p.StartAsync(cancellationToken);
        if (_logger.IsInfo) _logger.Info($"Beacon P2P identity: {_p2p.LocalPeerId}");
        await _discovery.Start(cancellationToken);
        _peerLoop = Task.WhenAll(ObservePeerLoopAsync("maintenance", _peers.Run(_stop.Token)),
            ObservePeerLoopAsync("dialing", _peers.DialDiscoveredPeersAsync(_discovery.DiscoverPeers(_stop.Token), _stop.Token)),
            ObservePeerLoopAsync("supplier search", MaintainProvidersAsync(_stop.Token)));
    }

    private async Task ObservePeerLoopAsync(string name, Task loop)
    {
        try { await loop; }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error($"Beacon {name} stopped unexpectedly.", exception);
            throw;
        }
    }

    private async Task MaintainProvidersAsync(CancellationToken cancellationToken)
    {
        using PeriodicTimer timer = new(TimeSpan.FromSeconds(15), _time);
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                (IBeaconSyncPeer? recycle, string? reconnect) = _providers.Maintain(_peers.Peers, NeedsCommitteeSupplier);
                if (recycle is not null)
                {
                    if (_logger.IsDebug) _logger.Debug($"Seeking another light-client supplier instead of beacon peer {recycle.Id}");
                    await _peers.RecyclePeerAsync(recycle, "seeking a current light-client data supplier", cancellationToken);
                }
                if (reconnect is not null)
                {
                    if (_logger.IsDebug) _logger.Debug($"Redialing remembered light-client supplier {reconnect}");
                    bool admitted = await _peers.TryAddPeerAsync(reconnect, cancellationToken, allowAboveTarget: true);
                    if (_logger.IsDebug) _logger.Debug($"Remembered light-client supplier redial {reconnect}: admitted {admitted}");
                }
                _providers.FlushHints();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                if (_logger.IsWarn) _logger.Warn($"Light-client supplier search failed: {exception.Message}");
            }
        } while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    /// <remarks>Startup invokes bootstrap before gossip and repair workers start. The usefulness check and session removal
    /// use separate locks, so this callback must remain confined to that phase.</remarks>
    private Task RecycleUnavailableBootstrapAsync(IBeaconSyncPeer peer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return _providers.CanRecycleUnavailableBootstrap(peer)
            ? _peers.RecyclePeerAsync(peer, "bootstrap data for the pinned checkpoint is unavailable", token)
            : Task.CompletedTask;
    }

    internal void StartGossip(Func<LightClientFinalityUpdate, CancellationToken, Task<bool>> finality,
        Func<LightClientOptimisticUpdate, CancellationToken, Task<bool>> optimistic, CancellationToken token) =>
        _gossip.Start(_p2p.GetTopic, finality, optimistic, token);

    internal async Task<LightClientBootstrap> BootstrapAsync(Hash256 root, Func<LightClientBootstrap, CancellationToken, Task> validate, CancellationToken token)
    {
        try
        {
            return await RequestAsync(_bootstrapRequests, (peer, peerToken) => peer.RequestLightClientBootstrapAsync(root, peerToken),
                validate, token, WatchBootstrapPeers);
        }
        finally { Volatile.Write(ref _bootstrapPeerAdmission, null); }
    }

    private (IReadOnlyList<IBeaconSyncPeer> Peers, Task Admission) WatchBootstrapPeers()
    {
        // Arm before taking the snapshot so a newly admitted peer outside it can wake the request loop.
        TaskCompletionSource admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _bootstrapPeerAdmission, admission);
        return (_peers.GetBestPeers(0, _bootstrapRequests.CanRequest<LightClientBootstrap>), admission.Task);
    }

    internal Task<LightClientUpdate> UpdateAsync(ulong period, Func<LightClientUpdate, CancellationToken, Task> validate, CancellationToken token) =>
        RequestAsync(_updateRequests, (peer, peerToken) => peer.RequestLightClientUpdateAsync(period, peerToken), validate, token);

    internal Task<LightClientFinalityUpdate?> PollFinalityAsync(Func<LightClientFinalityUpdate, CancellationToken, Task<bool>> validate, CancellationToken token) =>
        _finalityRequests.PollAsync(() => _peers.GetBestPeers(0, _finalityRequests.CanRequest<LightClientFinalityUpdate>),
            (peer, peerToken) => peer.RequestLightClientFinalityAsync(peerToken), validate, token);

    internal Task<LightClientOptimisticUpdate?> PollOptimisticAsync(Func<LightClientOptimisticUpdate, CancellationToken, Task<bool>> validate, CancellationToken token) =>
        _optimisticRequests.PollAsync(() => _peers.GetBestPeers(0, _optimisticRequests.CanRequest<LightClientOptimisticUpdate>),
            (peer, peerToken) => peer.RequestLightClientOptimisticAsync(peerToken), validate, token);

    private async Task<T> RequestAsync<T>(PeerRequests requests, Func<IBeaconSyncPeer, CancellationToken, Task<T>> request,
        Func<T, CancellationToken, Task> validate, CancellationToken token,
        Func<(IReadOnlyList<IBeaconSyncPeer> Peers, Task Admission)>? watch = null) where T : class
    {
        Func<T, CancellationToken, Task<bool>> validateAndAccept = async (response, cancellationToken) =>
        {
            await validate(response, cancellationToken);
            return true;
        };
        Func<IBeaconSyncPeer, bool> isEligible = requests.CanRequest<T>;
        long lastStatus = _time.GetTimestamp();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<IBeaconSyncPeer> peers = watch is null ? _peers.GetBestPeers(0, isEligible) : [];
            (T? response, bool sawInapplicable) = await requests.RequestAsync(peers, request, validateAndAccept, token, watch);
            if (response is not null) return response;
            if (sawInapplicable) throw new IrrelevantLightClientUpdateException();

            if (_time.GetElapsedTime(lastStatus) >= TimeSpan.FromSeconds(10))
            {
                if (_logger.IsInfo) _logger.Info($"Waiting for beacon light-client data; connected peers: {PeerCount}");
                lastStatus = _time.GetTimestamp();
            }

            Task? admission = watch is null ? null : Volatile.Read(ref _bootstrapPeerAdmission)?.Task;
            if (admission is null)
            {
                await Task.Delay(PeerSearchInterval, _time, token);
            }
            else if (!admission.IsCompleted)
            {
                using CancellationTokenSource retry = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task delay = Task.Delay(PeerSearchInterval, _time, retry.Token);
                if (await Task.WhenAny(delay, admission) != delay)
                    await retry.CancelAsync();
            }
        }
    }

    internal sealed class PeerRequests(TimeProvider? timeProvider = null, Nethermind.Logging.ILogger? logger = null,
        PeerProviders? providers = null, Func<IBeaconSyncPeer, CancellationToken, Task>? unavailable = null, int concurrency = 1)
    {
        private readonly Nethermind.Logging.ILogger _logger = logger ?? NullLogger.Instance;
        private readonly int _concurrency = Math.Clamp(concurrency, 1, 4);
        private readonly Dictionary<IBeaconSyncPeer, int> _localRejections = [with(ReferenceEqualityComparer.Instance)];
        private string? _lastAttemptedPeerId;

        internal bool CanRequest<T>(IBeaconSyncPeer peer) => providers?.CanRequest<T>(peer) ?? true;

        internal async Task<T?> PollAsync<T>(Func<IReadOnlyList<IBeaconSyncPeer>> getPeers,
            Func<IBeaconSyncPeer, CancellationToken, Task<T>> request, Func<T, CancellationToken, Task<bool>> validate,
            CancellationToken token) where T : class
        {
            token.ThrowIfCancellationRequested();
            IReadOnlyList<IBeaconSyncPeer> peers;
            while ((peers = getPeers()).Count == 0)
                await Task.Delay(TimeSpan.FromSeconds(1), timeProvider ?? TimeProvider.System, token);
            (T? response, bool sawInapplicable) = await RequestAsync(peers, request, validate, token);
            if (response is null && !sawInapplicable) throw new IOException("No beacon peer supplied an applicable light-client update.");
            return response;
        }

        internal async Task<(T? Response, bool SawInapplicable)> RequestAsync<T>(IReadOnlyList<IBeaconSyncPeer> peers,
            Func<IBeaconSyncPeer, CancellationToken, Task<T>> request, Func<T, CancellationToken, Task<bool>> validate,
            CancellationToken token, Func<(IReadOnlyList<IBeaconSyncPeer> Peers, Task Admission)>? watch = null) where T : class
        {
            int start = 0, preferred = -1, offset = 0;
            void OrderPeers()
            {
                start = 0;
                for (int i = 0; i < peers.Count; i++)
                {
                    if (peers[i].Id == _lastAttemptedPeerId) start = (i + 1) % peers.Count;
                }
                preferred = providers?.Preferred<T>(peers, start) ?? -1;
                offset = preferred >= 0 ? -1 : 0;
            }

            Task? admission = null;
            if (watch is not null) (peers, admission) = watch();
            OrderPeers();
            // A round with a changing peer set still attempts at most one pool's worth of sessions.
            int attemptLimit = watch is null ? peers.Count : MaxPeerCount;
            HashSet<IBeaconSyncPeer>? requested = watch is null ? null : new(ReferenceEqualityComparer.Instance);
            int fanOut = providers?.FanOut<T>(_concurrency) ?? _concurrency;
            bool sawInapplicable = false;
            int attempted = 0, unavailableCount = 0, failedCount = 0, inapplicableCount = 0, accepted = 0, validated = 0;
            List<Task<(IBeaconSyncPeer Peer, T? Response, Exception? Failure, bool TimedOut)>> pending = [with(fanOut)];
            List<Task>? wakeups = watch is null ? null : [with(fanOut + 1)];
            using CancellationTokenSource owner = CancellationTokenSource.CreateLinkedTokenSource(token);
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    bool completed = false;
                    foreach (Task attempt in pending) completed |= attempt.IsCompleted;
                    if (!completed && pending.Count < fanOut && attempted < attemptLimit && admission is { IsCompleted: true })
                    {
                        (peers, admission) = watch!();
                        OrderPeers();
                    }
                    while (!completed && pending.Count < fanOut && attempted < attemptLimit && offset < peers.Count)
                    {
                        int index = offset < 0 ? preferred : (start + offset) % peers.Count;
                        bool skip = offset++ >= 0 && index == preferred;
                        if (skip) continue;
                        IBeaconSyncPeer next = peers[index];
                        if (!CanRequest<T>(next) || requested?.Add(next) is false) continue;
                        attempted++;
                        _lastAttemptedPeerId = next.Id;
                        Task<(IBeaconSyncPeer, T?, Exception?, bool)> fetching = FetchAsync(next, request, owner.Token);
                        pending.Add(fetching);
                        completed = fetching.IsCompleted;
                    }
                    if (pending.Count == 0) break;
                    Task<(IBeaconSyncPeer Peer, T? Response, Exception? Failure, bool TimedOut)> finished;
                    if (admission is not null && pending.Count < fanOut && attempted < attemptLimit)
                    {
                        wakeups!.Clear();
                        wakeups.AddRange(pending);
                        wakeups.Add(admission);
                        Task ready = await Task.WhenAny(wakeups);
                        if (ready == admission) continue;
                        finished = (Task<(IBeaconSyncPeer Peer, T? Response, Exception? Failure, bool TimedOut)>)ready;
                    }
                    else finished = await Task.WhenAny(pending);
                    pending.Remove(finished);
                    (IBeaconSyncPeer peer, T? value, Exception? failure, bool timedOut) = await finished;
                    token.ThrowIfCancellationRequested();
                    if (failure is not null)
                    {
                        failedCount++;
                        if (timedOut)
                        {
                            providers?.Failed<T>(peer);
                            peer.ReportFailure(PeerFailureReason.RequestFailed, "Light-client request timed out.");
                        }
                        else if (failure is Eth2ReqRespException { ResponseCode: ReqRespFraming.ResponseCode.ResourceUnavailable } ||
                            failure is AggregateException aggregate && aggregate.Flatten().InnerExceptions is [Eth2ReqRespException { ResponseCode: ReqRespFraming.ResponseCode.ResourceUnavailable }])
                        {
                            unavailableCount++;
                            if (typeof(T) != typeof(LightClientUpdate)) providers?.Failed<T>(peer);
                            if (_logger.IsDebug) _logger.Debug($"Beacon peer {peer.Id} has no {typeof(T).Name} available");
                            if (unavailable is not null) await unavailable(peer, token);
                        }
                        else
                        {
                            providers?.Failed<T>(peer);
                            if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} request to {peer.Id} failed: {failure.GetType().Name}: {failure.Message}");
                            peer.ReportFailure(PeerFailureReason.RequestFailed, failure.Message);
                        }
                        continue;
                    }
                    T response = value!;
                    if (_logger.IsDebug)
                    {
                        (ulong? Attested, ulong? Signature) slots = response switch
                        {
                            LightClientUpdate update => (update.AttestedHeader?.Beacon?.Slot, update.SignatureSlot),
                            LightClientFinalityUpdate update => (update.AttestedHeader?.Beacon?.Slot, update.SignatureSlot),
                            LightClientOptimisticUpdate update => (update.AttestedHeader?.Beacon?.Slot, update.SignatureSlot),
                            _ => ((ulong?)null, (ulong?)null),
                        };
                        _logger.Debug($"Received {typeof(T).Name} from beacon peer {peer.Id}: attested slot {slots.Attested}, signature slot {slots.Signature}");
                    }
                    try
                    {
                        bool advanced = await validate(response, token);
                        token.ThrowIfCancellationRequested();
                        validated++;
                        _localRejections.Remove(peer);
                        providers?.RecordValidated(peer, response);
                        if (!advanced)
                        {
                            sawInapplicable = true;
                            inapplicableCount++;
                            if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} from {peer.Id} did not advance its requested head");
                            continue;
                        }
                    }
                    catch (IrrelevantLightClientUpdateException exception)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} from {peer.Id} is outside the current sync period: {exception.Message}");
                        sawInapplicable = true;
                        inapplicableCount++;
                        continue;
                    }
                    catch (LightClientFutureUpdateException exception)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} from {peer.Id} is not yet applicable: {exception.Message}");
                        sawInapplicable = true;
                        inapplicableCount++;
                        continue;
                    }
                    catch (LightClientLocalStateException exception) when (exception is not LightClientClockException)
                    {
                        if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} from {peer.Id} cannot yet be applied: {exception.Message}");
                        sawInapplicable = true;
                        inapplicableCount++;
                        if (!_localRejections.TryGetValue(peer, out int rejections) && _localRejections.Count == 32)
                            _localRejections.Clear();
                        if (rejections == 2)
                        {
                            _localRejections.Remove(peer);
                            providers?.Failed<T>(peer);
                            peer.ReportFailure(PeerFailureReason.RequestFailed, "Repeated locally inapplicable light-client updates.");
                        }
                        else _localRejections[peer] = rejections + 1;
                        continue;
                    }
                    catch (InvalidDataException exception)
                    {
                        failedCount++;
                        providers?.Failed<T>(peer);
                        if (_logger.IsDebug) _logger.Debug($"Beacon {typeof(T).Name} from {peer.Id} failed verification: {exception.Message}");
                        peer.ReportFailure(PeerFailureReason.ProtocolViolation, exception.Message);
                        continue;
                    }
                    accepted = 1;
                    return (response, false);
                }
                return (null, sawInapplicable);
            }
            finally
            {
                await owner.CancelAsync();
                await Task.WhenAll(pending);
                if (attempted > 0 && !token.IsCancellationRequested && (validated == 0 && _logger.IsInfo || _logger.IsDebug))
                {
                    string summary = $"Beacon {typeof(T).Name} round: asked {attempted}, validated {validated}, accepted {accepted}, unavailable {unavailableCount}, failed {failedCount - unavailableCount}, inapplicable {inapplicableCount}, unused {pending.Count}";
                    if (validated == 0 && _logger.IsInfo) _logger.Info(summary);
                    else if (_logger.IsDebug) _logger.Debug(summary);
                }
            }
        }

        private async Task<(IBeaconSyncPeer Peer, T? Response, Exception? Failure, bool TimedOut)> FetchAsync<T>(
            IBeaconSyncPeer peer, Func<IBeaconSyncPeer, CancellationToken, Task<T>> request, CancellationToken token) where T : class
        {
            using CancellationTokenSource timeout = new(PeerRequestTimeout, timeProvider ?? TimeProvider.System);
            using CancellationTokenSource attempt = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
            try { return (peer, await request(peer, attempt.Token), null, false); }
            catch (Exception exception) { return (peer, null, exception, timeout.IsCancellationRequested); }
        }
    }

    internal sealed class PeerProviders(BeaconChainSpec spec, TimeProvider time, Nethermind.Logging.ILogger? logger = null, IDb? metadata = null)
    {
        private const int Capacity = 32;
        private const int TargetPeers = 16;
        private const int MinFreshSuppliers = 4;
        private const ulong MaxSupplierLag = 10;
        private static readonly TimeSpan AdmissionGrace = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan HintRetention = TimeSpan.FromHours(24);
        private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(1);
        private static readonly TimeSpan RedialInterval = TimeSpan.FromSeconds(30);
        private const int MaxAddressBytes = 1024;
        private const int HintHeaderBytes = 37;
        private const int MaxHintBytes = HintHeaderBytes + Capacity * (sizeof(long) + sizeof(ushort) + MaxAddressBytes);
        private static ReadOnlySpan<byte> HintKey => "light-client-supplier-hints/v1"u8;
        private static readonly UTF8Encoding HintEncoding = new(false, true);
        private static readonly SearchValues<char> Base58Chars = SearchValues.Create("123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz");
        private readonly Nethermind.Logging.ILogger _logger = logger ?? NullLogger.Instance;
        private readonly Lock _lock = new();
        private readonly Dictionary<string, Supplier> _sessions = [with(StringComparer.Ordinal)];
        private readonly Dictionary<PeerId, Supplier> _sessionsByPeerId = [];
        private readonly Dictionary<Type, string> _protocols = new()
        {
            [typeof(LightClientBootstrap)] = new LightClientBootstrapProtocol(spec).Id,
            [typeof(LightClientUpdate)] = new LightClientUpdatesByRangeProtocol(spec).Id,
            [typeof(LightClientFinalityUpdate)] = new LightClientFinalityUpdateProtocol(spec).Id,
            [typeof(LightClientOptimisticUpdate)] = new LightClientOptimisticUpdateProtocol(spec).Id,
        };
        private readonly Dictionary<string, Remembered> _remembered = LoadHints(metadata, spec, time, logger ?? NullLogger.Instance);
        private long _hintGeneration;
        private long _savedHintGeneration;
        private long? _lastSaveAttempt;
        private bool _stopping;

        internal void Admit(IBeaconSyncPeer peer, PeerDirection direction)
        {
            string id = Identity(peer.Id);
            string? evicted = null;
            bool replaced;
            TryParsePeerId(id, out PeerId? peerId);
            lock (_lock)
            {
                if (_sessions.TryGetValue(id, out Supplier? current) && ReferenceEquals(current.Peer, peer)) return;
                replaced = current is not null;
                if (_sessions.Count == Capacity && !_sessions.ContainsKey(id))
                {
                    string? oldest = null;
                    bool oldestUseful = true;
                    long admitted = long.MaxValue;
                    foreach ((string key, Supplier existing) in _sessions)
                    {
                        bool useful = IsFresh(existing);
                        if (oldest is null || oldestUseful && !useful || oldestUseful == useful && existing.Admitted <= admitted)
                        {
                            oldest = key;
                            oldestUseful = useful;
                            admitted = existing.Admitted;
                        }
                    }
                    if (_sessions.Remove(oldest!, out Supplier? evictedSupplier) && evictedSupplier.PeerId is { } evictedPeerId)
                        _sessionsByPeerId.Remove(evictedPeerId);
                    evicted = oldest;
                }
                Supplier supplier = new(peer, id, peerId, time.GetTimestamp(), direction == PeerDirection.Outbound);
                _sessions[id] = supplier;
                if (peerId is not null) _sessionsByPeerId[peerId] = supplier;
            }
            if (_logger.IsDebug) _logger.Debug($"Tracking light-client supplier {id}: address {peer.Id}, direction {direction}, replaced session {replaced}, capacity eviction {evicted}");
        }

        internal void RecordValidated<T>(IBeaconSyncPeer peer, T response)
        {
            lock (_lock)
            {
                if (!TryCurrent(peer, out Supplier? supplier)) return;
                switch (response)
                {
                    case LightClientBootstrap:
                        supplier.CandidateAt = time.GetTimestamp();
                        break;
                    case LightClientUpdate update:
                        supplier.CandidateAt = time.GetTimestamp();
                        supplier.UpdateSlot = Math.Max(supplier.UpdateSlot ?? 0, update.AttestedHeader!.Beacon!.Slot);
                        break;
                    case LightClientOptimisticUpdate update:
                        supplier.OptimisticSlot = Math.Max(supplier.OptimisticSlot ?? 0, update.AttestedHeader!.Beacon!.Slot);
                        break;
                    case LightClientFinalityUpdate update:
                        supplier.FinalitySlot = Math.Max(supplier.FinalitySlot ?? 0, update.AttestedHeader!.Beacon!.Slot);
                        break;
                    default:
                        return;
                }
                supplier.FailedProtocols?.Remove(typeof(T));
                if (response is LightClientBootstrap or LightClientUpdate || IsFresh(supplier)) Remember(peer);
            }
        }

        internal void RecordGossip(PeerId source, ulong attestedSlot)
        {
            bool tracked = false;
            ulong? recordedSlot = null;
            string? trackedAddress = null;
            string? rememberedAddress = null;
            lock (_lock)
            {
                if (_sessionsByPeerId.TryGetValue(source, out Supplier? supplier))
                {
                    tracked = true;
                    supplier.GossipSlot = Math.Max(supplier.GossipSlot ?? 0, attestedSlot);
                    if (IsFresh(attestedSlot)) Remember(supplier.Peer);
                    recordedSlot = supplier.GossipSlot;
                    trackedAddress = supplier.Peer.Id;
                    if (_logger.IsDebug && _remembered.TryGetValue(supplier.Id, out Remembered? remembered)) rememberedAddress = remembered.Address;
                }
            }
            if (_logger.IsDebug) _logger.Debug($"Light-client gossip supplier credit {source}: attested slot {attestedSlot}, tracked {tracked}, tracked address {trackedAddress}, recorded gossip slot {recordedSlot}, remembered address {rememberedAddress}");
        }

        internal void Failed<T>(IBeaconSyncPeer peer)
        {
            lock (_lock)
            {
                if (!TryCurrent(peer, out Supplier? supplier)) return;
                (supplier.FailedProtocols ??= [])[typeof(T)] = time.GetTimestamp();
                if (typeof(T) == typeof(LightClientOptimisticUpdate)) supplier.OptimisticSlot = null;
                else if (typeof(T) == typeof(LightClientFinalityUpdate)) supplier.FinalitySlot = null;
                else if (typeof(T) == typeof(LightClientUpdate)) supplier.UpdateSlot = null;
            }
        }

        internal bool CanRecycleUnavailableBootstrap(IBeaconSyncPeer peer)
        {
            lock (_lock)
            {
                return TryCurrent(peer, out Supplier? supplier) && !IsFresh(supplier) && !IsCandidate(supplier);
            }
        }

        internal bool CanRequest<T>(IBeaconSyncPeer peer)
        {
            lock (_lock) return CanRequestCore<T>(peer);
        }

        private bool CanRequestCore<T>(IBeaconSyncPeer peer)
        {
            if (_protocols.TryGetValue(typeof(T), out string? protocol) && peer.AdvertisedProtocols is { } advertised)
            {
                bool supported = false;
                foreach (string candidate in advertised)
                {
                    if (candidate != protocol) continue;
                    supported = true;
                    break;
                }
                if (!supported) return false;
            }
            if (!_sessions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(IdentitySpan(peer.Id), out Supplier? supplier)) return true;
            return ReferenceEquals(supplier.Peer, peer) &&
                (supplier.FailedProtocols is null || !supplier.FailedProtocols.TryGetValue(typeof(T), out long failedAt) ||
                    time.GetElapsedTime(failedAt) >= RetryInterval);
        }

        internal int Preferred<T>(IReadOnlyList<IBeaconSyncPeer> peers, int start)
        {
            lock (_lock)
            {
                int preferred = -1, best = 0;
                for (int offset = 0; offset < peers.Count; offset++)
                {
                    int index = (start + offset) % peers.Count;
                    if (!TryCurrent(peers[index], out Supplier? supplier)) continue;
                    if (!CanRequestCore<T>(peers[index])) continue;
                    ulong? slot = typeof(T) == typeof(LightClientOptimisticUpdate) ? supplier.OptimisticSlot
                        : typeof(T) == typeof(LightClientFinalityUpdate) ? supplier.FinalitySlot : supplier.UpdateSlot;
                    int score = IsFresh(slot) ? 2 : IsCandidate(supplier) ? 1 : 0;
                    if (score <= best) continue;
                    best = score;
                    preferred = index;
                }
                return preferred;
            }
        }

        internal int FanOut<T>(int normal)
        {
            if (normal == 1 || typeof(T) == typeof(LightClientBootstrap)) return normal;
            lock (_lock)
            {
                foreach (Supplier supplier in _sessions.Values)
                {
                    ulong? slot = typeof(T) == typeof(LightClientOptimisticUpdate) ? supplier.OptimisticSlot
                        : typeof(T) == typeof(LightClientFinalityUpdate) ? supplier.FinalitySlot : supplier.UpdateSlot;
                    if (IsFresh(slot)) return normal;
                }
            }
            return Math.Min(normal * 2, 8);
        }

        internal (IBeaconSyncPeer? Recycle, string? Reconnect) Maintain(IReadOnlyList<PeerRecord> peers, bool needsCommitteeSupplier = false)
        {
            int connectedCount, occupiedCount, trackedCount, fresh, rememberedCount;
            List<string>? retiredSessions = null;
            IBeaconSyncPeer? recycle = null;
            string? redialAddress = null;
            lock (_lock)
            {
                long now = time.GetTimestamp();
                HashSet<string> connected = [with(StringComparer.Ordinal)];
                HashSet<string> admitted = [with(StringComparer.Ordinal)];
                foreach (PeerRecord peer in peers)
                {
                    connected.Add(peer.PeerId);
                    if (peer.State == PeerConnectionState.Connected) admitted.Add(peer.PeerId);
                }
                List<string> retired = [];
                foreach ((string id, Supplier supplier) in _sessions)
                    if (!admitted.Contains(id) && time.GetElapsedTime(supplier.Admitted, now) >= AdmissionGrace) retired.Add(id);
                foreach (string id in retired)
                    if (_sessions.Remove(id, out Supplier? removed) && removed.PeerId is { } removedPeerId) _sessionsByPeerId.Remove(removedPeerId);
                if (_logger.IsDebug && retired.Count > 0) retiredSessions = [.. retired];
                retired.Clear();
                foreach ((string id, Remembered remembered) in _remembered)
                    if (HintAge(remembered, now) > HintRetention) retired.Add(id);
                foreach (string id in retired) _remembered.Remove(id);
                if (retired.Count > 0) _hintGeneration++;

                fresh = 0;
                int optimisticSuppliers = 0, finalitySuppliers = 0, updateSuppliers = 0;
                foreach (Supplier supplier in _sessions.Values)
                {
                    if (!admitted.Contains(supplier.Id)) continue;
                    if (IsFresh(supplier)) fresh++;
                    if (IsFresh(supplier.OptimisticSlot) && supplier.FailedProtocols?.ContainsKey(typeof(LightClientOptimisticUpdate)) != true) optimisticSuppliers++;
                    if (IsFresh(supplier.FinalitySlot) && supplier.FailedProtocols?.ContainsKey(typeof(LightClientFinalityUpdate)) != true) finalitySuppliers++;
                    if (IsFresh(supplier.UpdateSlot) && supplier.FailedProtocols?.ContainsKey(typeof(LightClientUpdate)) != true) updateSuppliers++;
                }
                bool needsOptimistic = optimisticSuppliers < MinFreshSuppliers;
                bool needsFinality = finalitySuppliers < MinFreshSuppliers;
                bool needsCommittee = needsCommitteeSupplier && updateSuppliers == 0;
                if (needsOptimistic || needsFinality || needsCommittee)
                {
                    Supplier? replacement = null;
                    bool replacementUnavailable = false;
                    foreach (Supplier supplier in _sessions.Values)
                    {
                        if (!admitted.Contains(supplier.Id) || time.GetElapsedTime(supplier.Admitted, now) < AdmissionGrace) continue;
                        if (IsFresh(supplier.GossipSlot)) continue;
                        bool unavailable = needsOptimistic && supplier.FailedProtocols?.ContainsKey(typeof(LightClientOptimisticUpdate)) == true ||
                            needsFinality && supplier.FailedProtocols?.ContainsKey(typeof(LightClientFinalityUpdate)) == true ||
                            needsCommittee && supplier.FailedProtocols?.ContainsKey(typeof(LightClientUpdate)) == true;
                        bool useful = needsOptimistic && IsFresh(supplier.OptimisticSlot) || needsFinality && IsFresh(supplier.FinalitySlot) ||
                            needsCommittee && IsFresh(supplier.UpdateSlot);
                        if (useful && !unavailable) continue;
                        if (replacement is null || IsFresh(replacement) && !IsFresh(supplier) || IsFresh(replacement) == IsFresh(supplier) &&
                            (unavailable && !replacementUnavailable || unavailable == replacementUnavailable &&
                             (IsCandidate(replacement) && !IsCandidate(supplier) || IsCandidate(replacement) == IsCandidate(supplier) && supplier.Admitted < replacement.Admitted)))
                        {
                            replacement = supplier;
                            replacementUnavailable = unavailable;
                        }
                    }
                    Remembered? reconnect = null;
                    foreach ((string id, Remembered remembered) in _remembered)
                    {
                        if (connected.Contains(id) || remembered.LastDial is { } dialed && time.GetElapsedTime(dialed, now) < RedialInterval) continue;
                        if (reconnect is null || remembered.LastDial is null && reconnect.LastDial is not null ||
                            remembered.LastDial is { } last && reconnect.LastDial is { } previous && last < previous ||
                            remembered.LastDial == reconnect.LastDial && HintAge(remembered, now) < HintAge(reconnect, now))
                            reconnect = remembered;
                    }
                    if (reconnect is not null) reconnect.LastDial = now;
                    recycle = admitted.Count >= TargetPeers ? replacement?.Peer : null;
                    redialAddress = reconnect?.Address;
                }
                connectedCount = admitted.Count;
                occupiedCount = connected.Count;
                trackedCount = _sessions.Count;
                rememberedCount = _remembered.Count;
            }
            if (_logger.IsDebug)
            {
                if (retiredSessions is not null)
                    foreach (string id in retiredSessions) _logger.Debug($"Retired disconnected light-client supplier session {id}");
                _logger.Debug($"Light-client supplier maintenance: connected {connectedCount}, occupied {occupiedCount}, tracked {trackedCount}, fresh {fresh}, remembered {rememberedCount}, recycle {recycle?.Id}, reconnect {redialAddress}");
            }
            return (recycle, redialAddress);
        }

        private bool TryCurrent(IBeaconSyncPeer peer, out Supplier supplier)
        {
            if (_sessions.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(IdentitySpan(peer.Id), out Supplier? found) && ReferenceEquals(found.Peer, peer))
            {
                supplier = found;
                return true;
            }
            supplier = null!;
            return false;
        }

        private bool IsFresh(Supplier supplier) =>
            supplier.FailedProtocols?.ContainsKey(typeof(LightClientOptimisticUpdate)) != true && IsFresh(supplier.OptimisticSlot) ||
            supplier.FailedProtocols?.ContainsKey(typeof(LightClientFinalityUpdate)) != true && IsFresh(supplier.FinalitySlot) ||
            supplier.FailedProtocols?.ContainsKey(typeof(LightClientUpdate)) != true && IsFresh(supplier.UpdateSlot) || IsFresh(supplier.GossipSlot);

        private bool IsCandidate(Supplier supplier) => supplier.CandidateAt is { } candidate && time.GetElapsedTime(candidate) <= Retention;

        private bool IsFresh(ulong? slot)
        {
            ulong current = spec.GetSlotAtTime((ulong)Math.Max(0, time.GetUtcNow().ToUnixTimeSeconds()));
            return slot is { } attested && attested <= current && current - attested <= MaxSupplierLag;
        }

        private void Remember(IBeaconSyncPeer peer)
        {
            if (_stopping || !TryCurrent(peer, out Supplier? supplier) || !supplier.CanRedial || peer.Id.Length > MaxAddressBytes) return;
            string id = supplier.Id;
            long now = time.GetTimestamp();
            long utc = time.GetUtcNow().ToUnixTimeSeconds();
            _hintGeneration++;
            if (_remembered.TryGetValue(id, out Remembered? remembered))
            {
                remembered.Address = peer.Id;
                remembered.LastUseful = now;
                remembered.UsefulUtc = utc;
                remembered.InitialAge = TimeSpan.Zero;
                remembered.LastDial = null;
                return;
            }
            if (_remembered.Count == Capacity)
            {
                string? oldest = null;
                TimeSpan oldestAge = TimeSpan.MinValue;
                foreach ((string key, Remembered known) in _remembered)
                    if (HintAge(known, now) >= oldestAge) { oldest = key; oldestAge = HintAge(known, now); }
                _remembered.Remove(oldest!);
            }
            _remembered.Add(id, new(peer.Id, now, utc));
        }

        private TimeSpan HintAge(Remembered remembered, long now) => remembered.InitialAge + time.GetElapsedTime(remembered.LastUseful, now);

        internal void FlushHints(bool stopping = false)
        {
            List<(string Address, long UsefulUtc)> snapshot;
            long generation;
            lock (_lock)
            {
                if (_stopping) return;
                if (stopping) _stopping = true;
                if (metadata is null || _savedHintGeneration == _hintGeneration) return;
                long now = time.GetTimestamp();
                if (!stopping && _lastSaveAttempt is { } previous && time.GetElapsedTime(previous, now) < SaveInterval) return;
                _lastSaveAttempt = now;
                generation = _hintGeneration;
                snapshot = [with(_remembered.Count)];
                foreach (Remembered remembered in _remembered.Values)
                    if (HintAge(remembered, now) <= HintRetention) snapshot.Add((remembered.Address, remembered.UsefulUtc));
            }
            byte[] encoded = EncodeHints(snapshot, spec);
            try { metadata.Set(HintKey, encoded); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or RocksDbException)
            {
                if (_logger.IsWarn) _logger.Warn($"Saving optional light-client supplier hints failed: {exception.GetType().Name}");
                return;
            }
            lock (_lock) _savedHintGeneration = generation;
        }

        private static Dictionary<string, Remembered> LoadHints(IDb? db, BeaconChainSpec spec, TimeProvider time, Nethermind.Logging.ILogger logger)
        {
            Dictionary<string, Remembered> result = [with(StringComparer.Ordinal)];
            if (db is null) return result;
            try
            {
                using MemoryManager<byte>? saved = db.GetOwnedMemory(HintKey);
                if (saved is null) return result;
                ReadOnlySpan<byte> bytes = saved.Memory.Span;
                if (bytes.Length is < HintHeaderBytes or > MaxHintBytes || !bytes[..4].SequenceEqual("LCP1"u8) ||
                    !bytes.Slice(4, Hash256.Size).SequenceEqual(spec.GenesisValidatorsRoot.Bytes) || bytes[36] > Capacity)
                    throw new InvalidDataException("Invalid supplier hint header.");
                long utc = time.GetUtcNow().ToUnixTimeSeconds();
                long now = time.GetTimestamp();
                int offset = HintHeaderBytes;
                for (int i = 0; i < bytes[36]; i++)
                {
                    if (bytes.Length - offset < sizeof(long) + sizeof(ushort)) throw new InvalidDataException("Truncated supplier hint.");
                    long usefulUtc = BinaryPrimitives.ReadInt64BigEndian(bytes[offset..]);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[(offset + sizeof(long))..]);
                    offset += sizeof(long) + sizeof(ushort);
                    if (length is 0 or > MaxAddressBytes || bytes.Length - offset < length) throw new InvalidDataException("Invalid supplier hint address length.");
                    ReadOnlySpan<byte> address = bytes.Slice(offset, length);
                    offset += length;
                    if (usefulUtc < 0 || usefulUtc > utc || utc - usefulUtc > HintRetention.TotalSeconds ||
                        !TryCanonicalAddress(HintEncoding.GetString(address), out string canonical)) continue;
                    string id = Identity(canonical);
                    if (!result.TryGetValue(id, out Remembered? previous) || usefulUtc > previous.UsefulUtc ||
                        usefulUtc == previous.UsefulUtc && string.CompareOrdinal(canonical, previous.Address) < 0)
                        result[id] = new(canonical, now, usefulUtc, TimeSpan.FromSeconds(utc - usefulUtc));
                }
                if (offset != bytes.Length) throw new InvalidDataException("Trailing supplier hint data.");
                return result;
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or RocksDbException or DecoderFallbackException)
            {
                if (logger.IsWarn) logger.Warn($"Ignoring optional light-client supplier hints: {exception.GetType().Name}");
                return [with(StringComparer.Ordinal)];
            }
        }

        private static byte[] EncodeHints(List<(string Address, long UsefulUtc)> snapshot, BeaconChainSpec spec)
        {
            List<(byte[] Address, long UsefulUtc)> entries = [with(snapshot.Count)];
            int length = HintHeaderBytes;
            foreach ((string address, long usefulUtc) in snapshot)
            {
                if (usefulUtc < 0 || !TryCanonicalAddress(address, out string canonical)) continue;
                byte[] bytes = HintEncoding.GetBytes(canonical);
                entries.Add((bytes, usefulUtc));
                length += sizeof(long) + sizeof(ushort) + bytes.Length;
            }
            byte[] encoded = new byte[length];
            "LCP1"u8.CopyTo(encoded);
            spec.GenesisValidatorsRoot.Bytes.CopyTo(encoded.AsSpan(4));
            encoded[36] = (byte)entries.Count;
            int offset = HintHeaderBytes;
            foreach ((byte[] address, long usefulUtc) in entries)
            {
                BinaryPrimitives.WriteInt64BigEndian(encoded.AsSpan(offset), usefulUtc);
                BinaryPrimitives.WriteUInt16BigEndian(encoded.AsSpan(offset + sizeof(long)), (ushort)address.Length);
                offset += sizeof(long) + sizeof(ushort);
                address.CopyTo(encoded.AsSpan(offset));
                offset += address.Length;
            }
            return encoded;
        }

        private static bool TryCanonicalAddress(string address, out string canonical)
        {
            canonical = string.Empty;
            if (address.Length > MaxAddressBytes) return false;
            try
            {
                string[] parts = address.Split('/');
                bool tcp = parts is ["", "ip4" or "ip6" or "dns" or "dns4" or "dns6", _, "tcp", _, "p2p", _];
                bool quic = parts is ["", "ip4" or "ip6", _, "udp", _, "quic-v1", "p2p", _];
                if (!(tcp || quic) || !ushort.TryParse(parts[4], out ushort port) || port == 0) return false;
                Multiaddress decoded = Multiaddress.Decode(address);
                if (decoded.GetPeerId() is not { } id || Identity(address) != id.ToString()) return false;
                canonical = decoded.ToString();
                return HintEncoding.GetByteCount(canonical) <= MaxAddressBytes;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException) { return false; }
        }

        internal static string Identity(string address)
        {
            int index = address.LastIndexOf("/p2p/", StringComparison.Ordinal);
            return index < 0 ? address : address[(index + 5)..];
        }

        private static ReadOnlySpan<char> IdentitySpan(string address)
        {
            int index = address.LastIndexOf("/p2p/", StringComparison.Ordinal);
            return index < 0 ? address.AsSpan() : address.AsSpan(index + 5);
        }

        private static bool TryParsePeerId(string id, [NotNullWhen(true)] out PeerId? peerId)
        {
            peerId = null;
            if (id.AsSpan().ContainsAnyExcept(Base58Chars))
            {
                return false;
            }

            try
            {
                PeerId parsed = new(id);
                if (parsed.ToString() == id)
                {
                    peerId = parsed;
                    return true;
                }

                return false;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }

        private sealed class Supplier(IBeaconSyncPeer peer, string id, PeerId? peerId, long admitted, bool canRedial)
        {
            internal readonly IBeaconSyncPeer Peer = peer;
            internal readonly string Id = id;
            internal readonly PeerId? PeerId = peerId;
            internal readonly long Admitted = admitted;
            internal readonly bool CanRedial = canRedial;
            internal long? CandidateAt;
            internal Dictionary<Type, long>? FailedProtocols;
            internal ulong? UpdateSlot;
            internal ulong? OptimisticSlot;
            internal ulong? FinalitySlot;
            internal ulong? GossipSlot;
        }

        private sealed class Remembered(string address, long lastUseful, long usefulUtc, TimeSpan initialAge = default)
        {
            internal string Address = address;
            internal long LastUseful = lastUseful;
            internal long UsefulUtc = usefulUtc;
            internal TimeSpan InitialAge = initialAge;
            internal long? LastDial;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_peerLoop is not null)
        {
            try { await _peerLoop; }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                if (_logger.IsWarn) _logger.Warn($"Beacon peer loop stopped with an error: {exception.Message}");
            }
        }
        try
        {
            await _discovery.DisposeAsync();
            await _gossip.DisposeAsync();
            await _p2p.DisposeAsync();
            await _ipResolver.DisposeAsync();
        }
        finally
        {
            try { _providers.FlushHints(stopping: true); }
            finally { _stop.Dispose(); }
        }
    }
}
