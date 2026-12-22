// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Nethermind.Arkiv.Native;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// State sync on an Arkiv chain: a node whose store is at genesis takes the state of one recent block from any peer
/// (<c>arkiv/1</c>), builds its store from it, and uses it only when the state root it computes is the one in that
/// block's header, which it has from the chain it follows.
/// </summary>
/// <remarks>
/// The store stays at genesis until the checked one takes its place (<see cref="ArkivChain.InstallState"/>), so a stop, a
/// lost peer or a false file at any point before that only means starting over. After it, what is left is to tell
/// Nethermind which block the node has the state of; a record in the arkiv database says whether that was done.
/// </remarks>
public sealed class ArkivStateSyncRunner(
    ArkivChain chain,
    IArkivConfig config,
    ISyncConfig syncConfig,
    ISyncModeSelector syncModeSelector,
    IFullStateFinder fullStateFinder,
    ISyncPeerPool syncPeerPool,
    IBlockTree blockTree,
    INodeStorage nodeStorage,
    ITreeSyncStore treeSyncStore,
    ILogManager logManager) : IStateSyncRunner
{
    // With MaxChunk, at most 2 MiB queued at the serving peer: under its 3 MB outbound buffer.
    private const int ChunksInFlight = 2;
    // A serving node answers with nothing while it processes a block, so an empty chunk is asked for again.
    private const int EmptyChunkAttempts = 5;
    // Slower than this the chain moves on faster than the node could follow, and a peer could hold a join up for days.
    private const long MinBytesPerSecond = 128 * 1024;
    // The store built from a state file, with its index, takes up to this many times the file's size.
    private const int StoreBytesPerFileByte = 3;
    private const int AccountBytes = Address.Size + 32 + sizeof(ulong);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(30);
    /// <summary>How long a peer that served a false file is not asked again.</summary>
    internal static readonly TimeSpan FalsePeerPause = TimeSpan.FromHours(1);

    private readonly ILogger _logger = logManager.GetClassLogger<ArkivStateSyncRunner>();
    private readonly Dictionary<PublicKey, long> _falsePeers = [];
    private long? _lastWaitingLog;

    /// <summary>The clock waits and rates are measured on.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <remarks>
    /// Nothing else fetches state for this node, so a failure of its own (its disk, its databases) does not end the run: it
    /// is logged and tried again after a pause that doubles up to <see cref="MaxPause"/>.
    /// </remarks>
    public async Task Run(CancellationToken token)
    {
        if (!config.StateSync) return;
        TimeSpan pause = Pause;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (chain.Head.Number == 0 && (syncModeSelector.Current & SyncMode.StateNodes) != 0) await FetchState(token);
                ReportInstalledState(token);
                if (fullStateFinder.FindBestFullState() > 0) return;
                LogWaiting();
                pause = Pause;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                pause = pause * 2 < MaxPause ? pause * 2 : MaxPause;
                if (_logger.IsError) _logger.Error($"Arkiv state sync failed, and is tried again in {pause.TotalSeconds:N0} s", e);
            }
            await Task.Delay(pause, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    public Task RunStateSyncRounds(CancellationToken token) => Task.CompletedTask;

    /// <summary>Asks each peer in turn for a state past the sync pivot, where Nethermind's forward sync goes on, until one is installed.</summary>
    private async Task FetchState(CancellationToken token)
    {
        ulong minNumber = blockTree.SyncPivot.BlockNumber + 1;
        foreach ((ISyncPeer connected, IArkivSyncPeer peer) in ArkivPeers())
        {
            if (_falsePeers.TryGetValue(connected.Id, out long found) && Clock.GetElapsedTime(found) < FalsePeerPause) continue;
            StateOfferMessage offer;
            try
            {
                offer = await peer.GetStateOffer(minNumber, token);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: no answer from {connected}: {e.Message}");
                continue;
            }
            if (Refusal(offer, minNumber, out BlockHeader header) is { } refusal)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: not taking the state of block {offer.Number} ({offer.Hash}) from {connected}: {refusal}");
                continue;
            }

            try
            {
                chain.PrepareIncoming();
                if (!await Download(connected, peer, header, offer.Bytes, token)) continue;
                byte[] accounts = await Import(header, token);
                Hash256 trieRoot = BuildAccountTrie(accounts);
                token.ThrowIfCancellationRequested();
                bool installed = chain.InstallState(header, trieRoot);
                if (_logger.IsInfo) _logger.Info(installed
                    ? $"Arkiv state sync: installed the state of block {header.ToString(BlockHeader.Format.Short)}, checked against its state root {header.StateRoot}, with {accounts.Length / AccountBytes} accounts. The node has no entity history before this block"
                    : $"Arkiv state sync: the state of block {header.ToString(BlockHeader.Format.Short)} is not installed: {Unwanted}");
                if (installed) return;
            }
            catch (FalseStateException e)
            {
                _falsePeers[connected.Id] = Clock.GetTimestamp();
                if (_logger.IsWarn) _logger.Warn($"Arkiv state sync: {connected} did not serve the state of block {header.ToString(BlockHeader.Format.Short)}, and is not asked again for {FalsePeerPause.TotalMinutes:N0} minutes: {e.Message}");
            }
            finally
            {
                chain.RemoveIncoming();
            }
        }
    }

    /// <summary>What a peer served is not the state it offered.</summary>
    private sealed class FalseStateException(string message, Exception? inner = null) : Exception(message, inner);

    private const string Unwanted = "its block left the chain this node follows, or the node went on from genesis by itself";

    private IEnumerable<(ISyncPeer Connected, IArkivSyncPeer Peer)> ArkivPeers()
    {
        foreach (PeerInfo peer in syncPeerPool.InitializedPeers)
        {
            if (peer.SyncPeer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out IArkivSyncPeer? arkiv)) yield return (peer.SyncPeer, arkiv);
        }
    }

    /// <summary>Why the state offered cannot be taken, or null with its block's header when it can.</summary>
    private string? Refusal(StateOfferMessage offer, ulong minNumber, out BlockHeader header)
    {
        header = null!;
        if (offer.Number < minNumber) return $"a block from {minNumber} on is needed";
        if (blockTree.FindHeader(offer.Hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded) is not { } known || known.Number != offer.Number)
            return "its header is not known yet";
        header = known;
        if (!chain.CanInstall(known)) return "the block is not on the chain this node follows";
        if (offer.Bytes <= 0 || offer.Bytes > config.MaxStateSyncBytes) return $"its file has {offer.Bytes} bytes, and Arkiv.{nameof(IArkivConfig.MaxStateSyncBytes)} is {config.MaxStateSyncBytes}";
        return chain.IncomingSpace is { } free && free / (1 + StoreBytesPerFileByte) < offer.Bytes
            ? $"its file of {offer.Bytes} bytes and the store built from it do not fit in the {free} bytes free beside the store"
            : null;
    }

    /// <summary>
    /// Writes the offered file to <see cref="ArkivChain.IncomingStateFile"/>; false when the peer stopped serving it, or
    /// serves it too slowly, or the state is no longer of use.
    /// </summary>
    /// <exception cref="FalseStateException">A chunk had another length than asked for.</exception>
    private async Task<bool> Download(ISyncPeer connected, IArkivSyncPeer peer, BlockHeader header, long bytes, CancellationToken token)
    {
        string state = $"the state of block {header.ToString(BlockHeader.Format.Short)} from {connected}";
        if (_logger.IsInfo) _logger.Info($"Arkiv state sync: fetching {state}, {Mib(bytes)} MiB");
        using SafeFileHandle file = File.OpenHandle(chain.IncomingStateFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        // Once this method ends, no request of it is left at the peer.
        using CancellationTokenSource requests = CancellationTokenSource.CreateLinkedTokenSource(token);
        List<Task<(long Offset, byte[]? Data)>> inFlight = [];
        long asked = 0, fetched = 0, fetchedBefore = 0;
        long measured = Clock.GetTimestamp();
        try
        {
            while (fetched < bytes)
            {
                for (; asked < bytes && inFlight.Count < ChunksInFlight; asked += ArkivSyncProtocol.MaxChunk)
                {
                    inFlight.Add(FetchChunk(peer, header.Hash!, asked, ChunkLength(asked), requests.Token));
                }
                Task<(long Offset, byte[]? Data)> done = await Task.WhenAny(inFlight);
                inFlight.Remove(done);
                (long offset, byte[]? data) = await done;
                if (data is null) return GiveUp("the peer stopped serving it");
                if (!chain.CanInstall(header)) return GiveUp(Unwanted);
                if (data.Length != ChunkLength(offset)) throw new FalseStateException($"the chunk at {offset} has {data.Length} bytes, not {ChunkLength(offset)}");
                RandomAccess.Write(file, data, offset);
                fetched += data.Length;

                TimeSpan elapsed = Clock.GetElapsedTime(measured);
                if (elapsed < ProgressInterval) continue;
                long perSecond = (long)((fetched - fetchedBefore) / elapsed.TotalSeconds);
                if (perSecond < MinBytesPerSecond) return GiveUp($"{perSecond / 1024} KiB/s is too slow");
                if (_logger.IsInfo) _logger.Info($"Arkiv state sync: fetched {Mib(fetched)} of {Mib(bytes)} MiB, {perSecond / 1024:N0} KiB/s");
                (measured, fetchedBefore) = (Clock.GetTimestamp(), fetched);
            }
            return true;
        }
        finally
        {
            await requests.CancelAsync();
            await Task.WhenAll((IEnumerable<Task>)inFlight).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        int ChunkLength(long offset) => (int)Math.Min(ArkivSyncProtocol.MaxChunk, bytes - offset);

        bool GiveUp(string reason)
        {
            if (_logger.IsInfo) _logger.Info($"Arkiv state sync: gave up fetching {state} after {Mib(fetched)} MiB: {reason}");
            return false;
        }
    }

    /// <summary>One chunk, or null when the peer did not answer, or answered with nothing <see cref="EmptyChunkAttempts"/> times.</summary>
    private async Task<(long Offset, byte[]? Data)> FetchChunk(IArkivSyncPeer peer, Hash256 hash, long offset, int length, CancellationToken token)
    {
        for (int attempt = 0; attempt < EmptyChunkAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(Pause / 4, token);
            try
            {
                byte[] data = await peer.GetStateChunk(hash, offset, length, token);
                if (data.Length > 0) return (offset, data);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: no chunk at {offset} from {peer}: {e.Message}");
                break;
            }
        }
        return (offset, null);
    }

    /// <summary>Builds the store from the downloaded file, on a thread of its own, as it takes minutes.</summary>
    /// <exception cref="FalseStateException">The file is not the state of <paramref name="header"/>'s block.</exception>
    private async Task<byte[]> Import(BlockHeader header, CancellationToken token)
    {
        ArkivNativeControl control = new();
        using CancellationTokenRegistration stop = token.Register(control.Stop);
        Task<byte[]> import = Task.Factory.StartNew(() => chain.ImportState(header, control), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        while (await Task.WhenAny(import, Task.Delay(ProgressInterval, CancellationToken.None)) != import)
        {
            if (_logger.IsInfo) _logger.Info($"Arkiv state sync: building the store and computing its state root, {control.Rows:N0} rows");
        }
        try
        {
            return await import;
        }
        // Whatever the native side reports: a file made to break it must not have its peer asked over and over.
        catch (ArkivNativeException e) when (!token.IsCancellationRequested)
        {
            throw new FalseStateException(e.Message, e);
        }
    }

    /// <summary>
    /// The local account trie at the installed block: the genesis trie, whose predeploys keep their code and storage, with
    /// every account's balance and nonce as the installed state holds them, written straight to the node storage.
    /// </summary>
    private Hash256 BuildAccountTrie(ReadOnlySpan<byte> accounts)
    {
        Hash256 genesisTrie = chain.TrieRootOf(chain.GenesisHash) ?? throw new InvalidOperationException("Arkiv: the genesis account trie's root is not recorded");
        StateTree tree = new(new RawScopedTrieStore(nodeStorage), logManager) { RootHash = genesisTrie };
        for (; !accounts.IsEmpty; accounts = accounts[AccountBytes..])
        {
            Address address = new(accounts[..Address.Size]);
            UInt256 balance = new(accounts.Slice(Address.Size, 32), isBigEndian: true);
            ulong nonce = BinaryPrimitives.ReadUInt64LittleEndian(accounts[(Address.Size + 32)..]);
            Account current = tree.Get(address) ?? Account.TotallyEmpty;
            tree.Set(address, current.WithChangedBalance(balance).WithChangedNonce(nonce));
        }
        tree.Commit();
        nodeStorage.Flush(onlyWal: false);
        return tree.RootHash;
    }

    /// <summary>Ends state sync at the installed block for the rest of Nethermind, once: after a stop in between, again.</summary>
    private void ReportInstalledState(CancellationToken token)
    {
        if (chain.InstalledState is not { Reported: false } installed) return;
        if (blockTree.FindHeader(installed.Hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, installed.Number) is not { } header) return;
        BlockHeader local = header.Clone();
        local.StateRoot = chain.TrieRootOf(installed.Hash);
        if (syncConfig.VerifyTrieOnStateSyncFinished && !treeSyncStore.VerifyState(local, token))
            throw new InvalidDataException($"the account trie built for block {header.ToString(BlockHeader.Format.Short)} did not pass verification");
        treeSyncStore.FinalizeSync(local);
        fullStateFinder.OnStateSynced(installed.Number);
        chain.MarkInstalledStateReported();
    }

    private void LogWaiting()
    {
        if (_lastWaitingLog is { } last && Clock.GetElapsedTime(last) < ProgressInterval) return;
        _lastWaitingLog = Clock.GetTimestamp();
        (ulong number, Hash256 hash) = chain.Head;
        if (number > 0)
        {
            if (_logger.IsError) _logger.Error($"Arkiv state sync: the store is at block {number} ({hash}), which is not on the chain this node follows or has no account trie, and it cannot go back. If this does not pass once the node knows the chain's head, stop it, remove its databases ({chain.StoreDirectory} included) and start it again");
        }
        else if (_logger.IsInfo)
        {
            int peers = 0;
            foreach ((ISyncPeer, IArkivSyncPeer) _ in ArkivPeers()) peers++;
            _logger.Info((syncModeSelector.Current & SyncMode.StateNodes) == 0
                ? $"Arkiv state sync: waiting for the headers of the chain the consensus client follows ({syncModeSelector.Current})"
                : $"Arkiv state sync: waiting for a peer that serves the state of a block past {blockTree.SyncPivot.BlockNumber}; {peers} connected peers speak arkiv/1");
        }
    }

    private static long Mib(long bytes) => bytes / (1024 * 1024);
}
