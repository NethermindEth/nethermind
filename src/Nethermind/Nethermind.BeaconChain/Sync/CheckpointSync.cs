// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Config;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.Sync;

/// <summary>The verified finalized checkpoint the driver bootstraps from.</summary>
public record CheckpointAnchor(ForkedBeaconState State, ForkedSignedBeaconBlock Block, Hash256 BlockRoot, Hash256 StateRoot);

/// <summary>Bootstraps the beacon chain from a finalized checkpoint state and block.</summary>
/// <remarks>
/// Downloads the finalized state from the configured beacon API (or reads it from
/// <see cref="IBeaconChainConfig.CheckpointStateFile"/>), recomputes its hash tree root, derives
/// the anchor block root from <c>state.LatestBlockHeader</c>, fetches and cross-verifies the
/// anchor block, and persists everything to the <see cref="BeaconChainStore"/>. Only Fulu and Gloas
/// states are supported, each decoded in the layout of the fork its slot belongs to.
/// </remarks>
public class CheckpointSync(
    IBeaconChainConfig config,
    BeaconChainSpec spec,
    BeaconChainStore store,
    ILogManager logManager) : IDisposable
{
    private const string OctetStreamMediaType = "application/octet-stream";
    private const string ConsensusVersionHeader = "Eth-Consensus-Version";
    private const int DefaultStateBufferSize = 64 * 1024 * 1024;
    private const int DefaultBlockBufferSize = 1024 * 1024;
    private const int DefaultMaxDownloadAttempts = 5;
    private static readonly TimeSpan DefaultRetryBaseDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultReadStallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultResponseHeadersTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Largest checkpoint body read, 1 GiB: about four times a mainnet state of hundreds of MB; an operational bound, not an SSZ limit.</summary>
    internal int MaxBodyBytes { get; init; } = 1024 * 1024 * 1024;
    /// <summary>Minimum average body rate after the grace period: 64 KiB/s. Prevents trickling within each stall timeout indefinitely; at this rate a 300 MB state takes about 80 minutes and the body limit takes about 4.6 hours.</summary>
    internal int MinThroughputBytesPerSecond { get; init; } = 64 * 1024;
    /// <summary>Time a response body may arrive below <see cref="MinThroughputBytesPerSecond"/> before the rate is enforced, for connection ramp-up.</summary>
    internal TimeSpan MinThroughputGrace { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Total time allowed for a checkpoint response body, default five hours.</summary>
    internal TimeSpan BodyDownloadTimeout { get; init; } = TimeSpan.FromHours(5);

    private readonly ILogger _logger = logManager.GetClassLogger<CheckpointSync>();
    private readonly HttpClient _httpClient = new(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = DefaultResponseHeadersTimeout,
    };

    /// <summary>Attempts a checkpoint download gets before its last failure is thrown.</summary>
    internal int MaxDownloadAttempts { get; init; } = DefaultMaxDownloadAttempts;
    /// <summary>Delay after the first failed attempt; it doubles per attempt up to <see cref="MaxRetryDelay"/>.</summary>
    internal TimeSpan RetryBaseDelay { get; init; } = DefaultRetryBaseDelay;
    /// <summary>Pool the state bytes are read into; every array rented from it is returned, including those of a dropped attempt.</summary>
    internal ArrayPool<byte> BufferPool { get; init; } = ArrayPool<byte>.Shared;
    /// <summary>Bounds each response-body read. HttpClient.Timeout stops at headers with ResponseHeadersRead, so a mid-body stall needs this independent timeout.</summary>
    internal TimeSpan ReadStallTimeout { get; init; } = DefaultReadStallTimeout;

    /// <summary>Bounds connection and response headers through HttpClient.Timeout. ResponseHeadersRead leaves the body to ReadStallTimeout.</summary>
    internal TimeSpan ResponseHeadersTimeout
    {
        get => _httpClient.Timeout;
        init => _httpClient.Timeout = value;
    }

    /// <summary>
    /// The operator-configured URL if set, otherwise the selected network's default provider.
    /// An operator override always wins, matching the bootnodes override convention.
    /// </summary>
    public string EffectiveCheckpointSyncUrl => !string.IsNullOrWhiteSpace(config.CheckpointSyncUrl)
        ? config.CheckpointSyncUrl
        : spec.CheckpointSyncUrl
            ?? throw new InvalidOperationException($"No checkpoint sync URL is configured and chain id {spec.ChainId} has no default; set BeaconChain.CheckpointSyncUrl explicitly.");

    /// <summary>The configured checkpoint sync URL reduced to scheme and host for logs, or a placeholder when none is configured or it is not an absolute URI; never throws.</summary>
    internal string CheckpointSyncUrlForLog
    {
        get
        {
            string? url = !string.IsNullOrWhiteSpace(config.CheckpointSyncUrl) ? config.CheckpointSyncUrl : spec.CheckpointSyncUrl;
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.SafeUnescaped) : "<not a valid absolute URL>";
        }
    }

    public async Task<CheckpointAnchor> RunAsync(CancellationToken cancellationToken)
    {
        Checkpoint? weakSubjectivityCheckpoint = ParseWeakSubjectivityCheckpoint(config.WeakSubjectivityCheckpoint);
        (byte[] buffer, int length) = config.CheckpointStateFile is { } stateFile
            ? await ReadStateFileAsync(stateFile, cancellationToken)
            : await RetryTransientAsync("state download", DownloadStateAsync, cancellationToken);

        try
        {
            ForkedBeaconState state = DecodeState(buffer.AsSpan(0, length));
            ThrowIfWrongNetwork(state, spec, resumed: false);
            ThrowIfInvalidSyncCommitteeKeys(state);

            Stopwatch stopwatch = Stopwatch.StartNew();
            Hash256 stateRoot = HashTreeRoot(state);
            if (_logger.IsInfo) _logger.Info($"Computed {state.Fork} checkpoint state root {stateRoot} ({ValidatorCount(state)} validators) in {stopwatch.Elapsed.TotalSeconds:F1} s");

            BeaconBlockHeader latestBlockHeader = LatestBlockHeader(state);
            if (state.Slot < latestBlockHeader.Slot)
            {
                // process_block_header (beacon-chain.md) writes the header at the state's slot, and slots only increase.
                throw new InvalidDataException($"Checkpoint state at slot {state.Slot} precedes its latest block header at slot {latestBlockHeader.Slot}.");
            }

            ulong checkpointStateSlot = state.Slot;
            Hash256 blockRoot = ComputeAnchorBlockRoot(latestBlockHeader, stateRoot);
            if (weakSubjectivityCheckpoint is not null && !ProvesCheckpoint(state, blockRoot, weakSubjectivityCheckpoint))
            {
                throw new InvalidDataException($"The anchor at slot {state.Slot} is not BeaconChain.WeakSubjectivityCheckpoint {config.WeakSubjectivityCheckpoint}: the anchor block must be the checkpoint's block at the start of epoch {weakSubjectivityCheckpoint.Epoch}. Supply the checkpoint's state with BeaconChain.CheckpointStateFile or a source serving it as finalized, or correct the checkpoint.");
            }

            Hash256 blockStateRoot = latestBlockHeader.StateRoot == Hash256.Zero ? stateRoot : latestBlockHeader.StateRoot!;
            ForkedSignedBeaconBlock block = await GetAnchorBlockAsync(state, blockRoot, blockStateRoot, cancellationToken);

            if (state.Slot > latestBlockHeader.Slot)
            {
                (byte[] postState, int postLength) = config.CheckpointStateFile is { } advancedStateFile
                    ? await ReadPostStateFileAsync(advancedStateFile, state.Slot, latestBlockHeader.Slot, cancellationToken)
                    : await RetryTransientAsync("anchor post-state download", async token =>
                    {
                        using HttpResponseMessage response = await GetOctetStreamAsync($"/eth/v2/debug/beacon/states/{blockStateRoot}", token);
                        return await ReadResponseBodyAsync(response, DefaultStateBufferSize, token);
                    }, cancellationToken);
                BufferPool.Return(buffer);
                buffer = postState;
                length = postLength;
                state = DecodeState(buffer.AsSpan(0, length));
                ThrowIfWrongNetwork(state, spec, resumed: false);
                ThrowIfInvalidSyncCommitteeKeys(state);
                stateRoot = HashTreeRoot(state);
                if (state.Slot != block.Slot || ComputeAnchorBlockRoot(LatestBlockHeader(state), stateRoot) != blockRoot)
                {
                    throw new InvalidDataException($"Anchor post-state does not match block {blockRoot} at slot {block.Slot}.");
                }
            }

            // specs/gloas/fork-choice.md get_forkchoice_store asserts anchor_block.state_root == hash_tree_root(anchor_state).
            if (stateRoot != blockStateRoot)
            {
                throw new InvalidDataException($"Anchor state at slot {state.Slot} has root {stateRoot}, but its block {blockRoot} names state root {blockStateRoot}.");
            }

            if (block.Slot != 0)
                VerifyAnchorSignature(state, block, blockRoot);

            CheckpointAnchor anchor = new(state, block, blockRoot, stateRoot);
            Persist(anchor, buffer.AsSpan(0, length), weakSubjectivityCheckpoint, checkpointStateSlot);
            if (_logger.IsInfo) _logger.Info($"Checkpoint sync complete: anchor block {blockRoot} at slot {latestBlockHeader.Slot}");
            return anchor;
        }
        finally
        {
            BufferPool.Return(buffer);
        }
    }

    private async Task<(byte[] Buffer, int Length)> DownloadStateAsync(CancellationToken cancellationToken)
    {
        if (_logger.IsInfo) _logger.Info($"Downloading finalized beacon state from {CheckpointSyncUrlForLog}");
        Stopwatch stopwatch = Stopwatch.StartNew();

        using HttpResponseMessage response = await GetOctetStreamAsync("/eth/v2/debug/beacon/states/finalized", cancellationToken);
        ThrowIfUnsupportedFork(response.Headers.TryGetValues(ConsensusVersionHeader, out IEnumerable<string>? values) ? values.FirstOrDefault() : null);

        (byte[] buffer, int length) = await ReadResponseBodyAsync(response, DefaultStateBufferSize, cancellationToken);

        if (_logger.IsInfo) _logger.Info($"Downloaded finalized beacon state: {length / (1024.0 * 1024.0):F1} MB in {stopwatch.Elapsed.TotalSeconds:F1} s");
        return (buffer, length);
    }

    private async Task<(byte[] Buffer, int Length)> ReadStateFileAsync(string stateFile, CancellationToken cancellationToken)
    {
        await using FileStream content = File.OpenRead(stateFile);
        ThrowIfBodyTooLarge(content.Length);
        return await ReadToPooledBufferAsync(content, (int)content.Length, Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private async Task<(byte[] Buffer, int Length)> ReadPostStateFileAsync(string stateFile, ulong stateSlot, ulong blockSlot, CancellationToken cancellationToken)
    {
        string postStateFile = Path.ChangeExtension(stateFile, ".post-state.ssz");
        if (!File.Exists(postStateFile))
        {
            throw new InvalidDataException($"Checkpoint state file {stateFile} holds a state at slot {stateSlot}, advanced past its block at slot {blockSlot}; the block's post-state file is missing: {postStateFile}.");
        }

        return await ReadStateFileAsync(postStateFile, cancellationToken);
    }

    internal async Task<(byte[] Buffer, int Length)> ReadResponseBodyAsync(HttpResponseMessage response, int defaultLength, CancellationToken cancellationToken)
    {
        long initialLength = response.Content.Headers.ContentLength ?? Math.Min(defaultLength, MaxBodyBytes);
        ThrowIfBodyTooLarge(initialLength);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(BodyDownloadTimeout);
        try
        {
            await using Stream content = await response.Content.ReadAsStreamAsync(deadline.Token);
            return await ReadToPooledBufferAsync(content, (int)initialLength, ReadStallTimeout, deadline.Token, MinThroughputBytesPerSecond);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"Checkpoint body exceeded the {BodyDownloadTimeout.TotalSeconds:F0} s download deadline.");
        }
    }

    private void ThrowIfBodyTooLarge(long length)
    {
        if (length > MaxBodyBytes)
        {
            throw new InvalidDataException($"Checkpoint body exceeds the {MaxBodyBytes}-byte limit.");
        }
    }

    private async Task<(byte[] Buffer, int Length)> ReadToPooledBufferAsync(Stream content, int initialLength, TimeSpan stallTimeout, CancellationToken cancellationToken, int minBytesPerSecond = 0)
    {
        using CancellationTokenSource stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        long started = Stopwatch.GetTimestamp();
        byte[] buffer = BufferPool.Rent(initialLength);
        int length = 0;
        try
        {
            while (true)
            {
                if (length == MaxBodyBytes)
                {
                    byte[] probe = new byte[1];
                    stall.CancelAfter(stallTimeout);
                    ThrowIfBodyTooLarge((long)length + await content.ReadAsync(probe, stall.Token));
                    return (buffer, length);
                }
                if (length == buffer.Length)
                {
                    byte[] grown = BufferPool.Rent((int)Math.Min((long)buffer.Length * 2, MaxBodyBytes));
                    buffer.CopyTo(grown, 0);
                    BufferPool.Return(buffer);
                    buffer = grown;
                }

                stall.CancelAfter(stallTimeout);
                int read = await content.ReadAsync(buffer.AsMemory(length, Math.Min(buffer.Length, MaxBodyBytes) - length), stall.Token);
                if (read == 0)
                {
                    return (buffer, length);
                }

                length += read;
                if (minBytesPerSecond > 0 && Stopwatch.GetElapsedTime(started) > MinThroughputGrace + TimeSpan.FromSeconds((double)length / minBytesPerSecond))
                {
                    throw new IOException($"The body arrived below {minBytesPerSecond / 1024.0:0.##} KiB/s: {length} bytes in {Stopwatch.GetElapsedTime(started).TotalSeconds:F0} s");
                }
            }
        }
        catch (Exception e)
        {
            // A dropped transfer is retried, so its buffer must not be left to the GC once per attempt.
            BufferPool.Return(buffer);
            if (e is OperationCanceledException && stall.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new IOException($"No data arrived for {stallTimeout.TotalSeconds:F0} s");
            }

            throw;
        }
    }

    /// <summary>Whether <paramref name="exception"/> is a network failure a later attempt can outlast: a dropped or timed-out transfer, or a server-side or rate-limit response.</summary>
    /// <remarks>An unsupported fork, undecodable data and the caller's own cancellation are never transient.</remarks>
    internal static bool IsTransientDownloadFailure(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        HttpRequestException { StatusCode: { } status } => status is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests,
        HttpRequestException or IOException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        _ => false,
    };

    /// <summary>The delay after <paramref name="delay"/>: twice as long, never beyond <see cref="MaxRetryDelay"/>.</summary>
    internal static TimeSpan NextRetryDelay(TimeSpan delay) => TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));

    /// <summary>The message of the innermost exception, which names the network failure a wrapping <see cref="HttpRequestException"/> only hints at.</summary>
    internal static string DescribeCause(Exception exception)
    {
        while (exception.InnerException is { } inner)
        {
            exception = inner;
        }

        return exception.Message.TrimEnd('.');
    }

    private async Task<T> RetryTransientAsync<T>(string what, Func<CancellationToken, Task<T>> attempt, CancellationToken cancellationToken)
    {
        TimeSpan delay = RetryBaseDelay;
        for (int attemptNumber = 1; ; attemptNumber++)
        {
            try
            {
                return await attempt(cancellationToken);
            }
            catch (Exception e) when (attemptNumber < MaxDownloadAttempts && IsTransientDownloadFailure(e, cancellationToken))
            {
                if (_logger.IsInfo) _logger.Info($"Checkpoint {what} failed on attempt {attemptNumber} of {MaxDownloadAttempts}: {DescribeCause(e)}; retrying in {delay.TotalSeconds:F0} s.");
                await Task.Delay(delay, cancellationToken);
                delay = NextRetryDelay(delay);
            }
        }
    }

    private ForkedBeaconState DecodeState(ReadOnlySpan<byte> sszBytes)
    {
        ForkedBeaconState state = BeaconStateCodec.DecodeForked(sszBytes, spec);
        ThrowIfUnsupportedFork(state, spec, resumed: false);
        return state;
    }

    /// <summary>
    /// Maps the state's fork version onto the spec schedule, refuses anything before Fulu, and refuses a
    /// version whose fork is not the one the state's slot selected its layout by.
    /// </summary>
    /// <param name="resumed">Whether the state is the persisted anchor, which only deleting the database replaces.</param>
    internal static void ThrowIfUnsupportedFork(ForkedBeaconState state, BeaconChainSpec spec, bool resumed)
    {
        string remedy = resumed ? "Fix the fork configuration or delete the beaconChain database to checkpoint-sync again." : "Fix the fork configuration or use a checkpoint source of this network.";
        byte[] currentVersion = state switch
        {
            ForkedBeaconState.OfFulu fulu => fulu.State.Fork!.CurrentVersion!,
            ForkedBeaconState.OfGloas gloas => gloas.State.Fork!.CurrentVersion!,
            _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
        };
        int gloasIndex = spec.GloasForkEpoch == Presets.FarFutureEpoch ? -1
            : Array.FindIndex(spec.Forks, entry => entry.Version.AsSpan().SequenceEqual(spec.GloasForkVersion));
        for (int index = 0; index < spec.Forks.Length; index++)
        {
            ForkScheduleEntry entry = spec.Forks[index];
            if (entry.Version.AsSpan().SequenceEqual(currentVersion))
            {
                if (entry.Epoch < spec.ElectraForkEpoch)
                {
                    throw new NotSupportedException($"Checkpoint state fork version {currentVersion.ToHexString(true)} predates Electra; the embedded beacon chain driver requires a Fulu or Gloas checkpoint.");
                }

                if (entry.Epoch < spec.FuluForkEpoch)
                {
                    throw new NotSupportedException("Electra checkpoint upgrade not implemented yet");
                }

                BeaconFork versionFork = index == gloasIndex ? BeaconFork.Gloas
                    : gloasIndex < 0 || index < gloasIndex ? BeaconFork.Fulu
                    : throw new NotSupportedException($"Checkpoint state fork version {currentVersion.ToHexString(true)} belongs to a fork scheduled after Gloas, which this driver does not support. {remedy}");
                if (versionFork != state.Fork)
                {
                    throw new InvalidDataException($"Checkpoint state at slot {state.Slot} carries the {versionFork} fork version {currentVersion.ToHexString(true)}, but its slot belongs to the {state.Fork} fork. {remedy}");
                }

                byte[] expectedVersion = spec.VersionForEpoch(spec.GetEpoch(state.Slot));
                if (!currentVersion.AsSpan().SequenceEqual(expectedVersion))
                {
                    throw new InvalidDataException($"Checkpoint state at slot {state.Slot} carries fork version {currentVersion.ToHexString(true)}, but its slot requires {expectedVersion.ToHexString(true)}. {remedy}");
                }

                return;
            }
        }

        throw new NotSupportedException($"Checkpoint state has unknown fork version {currentVersion.ToHexString(true)}. {remedy}");
    }

    /// <summary>Refuses an anchor state whose current or next sync committee holds a pubkey that fails BLS <c>KeyValidate</c>, or an <c>aggregate_pubkey</c> that is not the aggregate of its pubkeys.</summary>
    /// <remarks>
    /// Altair <c>eth_aggregate_pubkeys</c> asserts <c>KeyValidate</c> on every member when a committee is built, and
    /// sync-aggregate verification only decodes the keys, so a committee this node did not compute must be checked here.
    /// </remarks>
    /// <exception cref="InvalidDataException">A sync committee pubkey is malformed, the point at infinity, or outside G1, or the committee's <c>aggregate_pubkey</c> does not match.</exception>
    internal static void ThrowIfInvalidSyncCommitteeKeys(ForkedBeaconState state)
    {
        (SyncCommittee current, SyncCommittee next) = state switch
        {
            ForkedBeaconState.OfFulu fulu => (fulu.State.CurrentSyncCommittee!, fulu.State.NextSyncCommittee!),
            ForkedBeaconState.OfGloas gloas => (gloas.State.CurrentSyncCommittee!, gloas.State.NextSyncCommittee!),
            _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
        };
        ThrowIfInvalidSyncCommitteeKeys(current, "current_sync_committee", state.Slot);
        ThrowIfInvalidSyncCommitteeKeys(next, "next_sync_committee", state.Slot);
    }

    /// <summary>Refuses an anchor state that belongs to another network than <paramref name="spec"/>.</summary>
    /// <param name="resumed">Whether the state is a persisted anchor, which only deleting the database replaces.</param>
    /// <remarks>Both genesis fields are compared: a reset devnet can keep its validators root while moving its genesis time.</remarks>
    /// <exception cref="InvalidDataException">The state's <c>genesis_time</c> or <c>genesis_validators_root</c> differs from the network's.</exception>
    internal static void ThrowIfWrongNetwork(ForkedBeaconState state, BeaconChainSpec spec, bool resumed)
    {
        (ulong genesisTime, Hash256 genesisValidatorsRoot) = state switch
        {
            ForkedBeaconState.OfFulu fulu => (fulu.State.GenesisTime, fulu.State.GenesisValidatorsRoot!),
            ForkedBeaconState.OfGloas gloas => (gloas.State.GenesisTime, gloas.State.GenesisValidatorsRoot!),
            _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
        };
        if (genesisTime != spec.GenesisTime || genesisValidatorsRoot != spec.GenesisValidatorsRoot)
        {
            throw new InvalidDataException($"The anchor state at slot {state.Slot} has genesis_time {genesisTime} and genesis_validators_root {genesisValidatorsRoot}, but this network's are {spec.GenesisTime} and {spec.GenesisValidatorsRoot}; it belongs to another network. {(resumed ? "Delete the beaconChain database to checkpoint-sync this network again." : "Use a checkpoint source of this network.")}");
        }
    }

    private static void ThrowIfInvalidSyncCommitteeKeys(SyncCommittee committee, string field, ulong slot)
    {
        Bls.P1Affine publicKey = new(stackalloc long[Bls.P1Affine.Sz]);
        BlsSigner.AggregatedPublicKey aggregate = new(stackalloc long[Bls.P1.Sz]);
        BlsPublicKey[] pubkeys = committee.Pubkeys!;
        for (int i = 0; i < pubkeys.Length; i++)
        {
            if (!BlsSignatureSet.TryKeyValidate(pubkeys[i].Bytes, publicKey))
            {
                throw new InvalidDataException($"Anchor state at slot {slot} is refused: {field} pubkey {i} fails BLS KeyValidate (malformed, infinity or outside G1).");
            }

            aggregate.Aggregate(publicKey);
        }

        // Altair get_next_sync_committee: aggregate_pubkey = eth_aggregate_pubkeys(pubkeys).
        if (!aggregate.PublicKey.Compress().AsSpan().SequenceEqual(committee.AggregatePubkey.Bytes))
        {
            throw new InvalidDataException($"Anchor state at slot {slot} is refused: {field} aggregate_pubkey is not the aggregate of its pubkeys.");
        }
    }

    private static void ThrowIfUnsupportedFork(string? consensusVersion)
    {
        switch (consensusVersion?.ToLowerInvariant())
        {
            // When the header is missing, the state's slot selects its layout; the fork version inside it is checked after decoding.
            case null or "fulu" or "gloas":
                return;
            case "electra":
                throw new NotSupportedException("Electra checkpoint upgrade not implemented yet");
            default:
                throw new NotSupportedException($"Checkpoint state fork '{consensusVersion}' is not supported; the embedded beacon chain driver requires a Fulu or Gloas checkpoint.");
        }
    }

    private static Hash256 ComputeAnchorBlockRoot(BeaconBlockHeader latestBlockHeader, Hash256 stateRoot)
    {
        BeaconBlockHeader.Merkleize(new BeaconBlockHeader
        {
            Slot = latestBlockHeader.Slot,
            ProposerIndex = latestBlockHeader.ProposerIndex,
            ParentRoot = latestBlockHeader.ParentRoot,
            StateRoot = latestBlockHeader.StateRoot == Hash256.Zero ? stateRoot : latestBlockHeader.StateRoot,
            BodyRoot = latestBlockHeader.BodyRoot,
        }, out UInt256 root);
        return new Hash256(root.ToLittleEndian());
    }

    private async Task<ForkedSignedBeaconBlock> GetAnchorBlockAsync(ForkedBeaconState state, Hash256 blockRoot, Hash256 stateRoot, CancellationToken cancellationToken)
    {
        byte[] blockSsz;
        if (config.CheckpointStateFile is { } stateFile)
        {
            string blockFile = Path.ChangeExtension(stateFile, ".block.ssz");
            if (!File.Exists(blockFile))
            {
                throw new InvalidDataException($"Checkpoint anchor block file is missing: {blockFile}.");
            }

            blockSsz = await File.ReadAllBytesAsync(blockFile, cancellationToken);
        }
        else
        {
            blockSsz = await RetryTransientAsync("anchor block download", async token =>
            {
                using HttpResponseMessage response = await GetOctetStreamAsync($"/eth/v2/beacon/blocks/{blockRoot}", token);
                (byte[] buffer, int length) = await ReadResponseBodyAsync(response, DefaultBlockBufferSize, token);
                try
                {
                    return buffer.AsSpan(0, length).ToArray();
                }
                finally
                {
                    BufferPool.Return(buffer);
                }
            }, cancellationToken);
        }

        ForkedSignedBeaconBlock block = SignedBeaconBlockCodec.Decode(blockSsz, spec);
        (Hash256 actualBlockRoot, Hash256 blockStateRoot) = block switch
        {
            // specs/gloas/fork.md upgrade_to_gloas keeps latest_block_header, so a state advanced past the upgrade still names its Fulu block.
            ForkedSignedBeaconBlock.OfFulu fulu when state is ForkedBeaconState.OfFulu || state.Slot > LatestBlockHeader(state).Slot => (SszRoots.HashTreeRoot(fulu.Block.Message!), fulu.Block.Message!.StateRoot!),
            ForkedSignedBeaconBlock.OfGloas gloas when state is ForkedBeaconState.OfGloas => (SszRoots.HashTreeRoot(gloas.Block.Message!), gloas.Block.Message!.StateRoot!),
            _ => throw new InvalidDataException($"Anchor block at slot {block.Slot} does not have the {state.Fork} shape of the checkpoint state at slot {state.Slot}."),
        };
        if (actualBlockRoot != blockRoot)
        {
            throw new InvalidDataException($"Anchor block root mismatch: expected {blockRoot}, got {actualBlockRoot}.");
        }

        if (blockStateRoot != stateRoot)
        {
            throw new InvalidDataException($"Anchor block state root mismatch: expected {stateRoot}, got {blockStateRoot}.");
        }

        return block;
    }

    private void VerifyAnchorSignature(ForkedBeaconState state, ForkedSignedBeaconBlock block, Hash256 blockRoot)
    {
        ulong epoch = spec.GetEpoch(block.Slot);
        bool valid = (state, block) switch
        {
            (ForkedBeaconState.OfFulu fulu, ForkedSignedBeaconBlock.OfFulu signed) =>
                Verify(fulu.State.ReadOnlyValidators, fulu.State.GetDomain(DomainType.BeaconProposer, epoch), signed.Block.Signature),
            (ForkedBeaconState.OfGloas gloas, ForkedSignedBeaconBlock.OfGloas signed) =>
                Verify(gloas.State.ReadOnlyValidators, gloas.State.GetDomain(DomainType.BeaconProposer, epoch), signed.Block.Signature),
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException($"Anchor block {blockRoot} at slot {block.Slot} has an invalid proposer signature.");

        bool Verify(ReadOnlySpan<Validator> validators, Hash256 domain, BlsSignature signature)
        {
            Bls.P1Affine publicKey = new(stackalloc long[Bls.P1Affine.Sz]);
            return block.ProposerIndex < (ulong)validators.Length
                && BlsSignatureSet.TryKeyValidate(validators[(int)block.ProposerIndex].Pubkey.Bytes, publicKey)
                && spec.SignatureVerifier.Verify(publicKey, signature.Bytes, Domains.ComputeSigningRoot(blockRoot, domain).Bytes);
        }
    }

    private Task<HttpResponseMessage> GetOctetStreamAsync(string path, CancellationToken cancellationToken) =>
        GetOctetStreamAsync(_httpClient, $"{EffectiveCheckpointSyncUrl.TrimEnd('/')}{path}", cancellationToken);

    internal static async Task<HttpResponseMessage> GetOctetStreamAsync(HttpClient client, string url, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(OctetStreamMediaType));
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (TaskCanceledException e) when (e.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            // Without an inner exception: the logged cause is the innermost one, and here that is the aborted socket read.
            throw new IOException($"No response headers arrived for {client.Timeout.TotalSeconds:F0} s");
        }

        try
        {
            response.EnsureSuccessStatusCode();
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private void Persist(CheckpointAnchor anchor, ReadOnlySpan<byte> stateSsz, Checkpoint? weakSubjectivityCheckpoint, ulong checkpointStateSlot)
    {
        BeaconBlockHeader header = LatestBlockHeader(anchor.State);
        store.PutState(anchor.BlockRoot, stateSsz);
        store.StoreBlock(anchor.BlockRoot, anchor.Block, header.BodyRoot);

        // The anchor entry is written after the state, block and checkpoint sync record: its presence marks a fully persisted checkpoint.
        ulong blockSlot = header.Slot;
        store.PutMetadata(BeaconChainMetadataKeys.CheckpointSyncAnchor, EncodeCheckpointSyncAnchorRecord(anchor.BlockRoot, blockSlot, checkpointStateSlot));
        store.SetAnchor(anchor.BlockRoot, blockSlot);
        if (weakSubjectivityCheckpoint is not null)
        {
            // Weak Subjectivity Sync Procedure (weak-subjectivity.md): record the proof only after its anchor is persisted.
            store.PutMetadata(BeaconChainMetadataKeys.WeakSubjectivityCheckpoint, EncodeCheckpointRecord(weakSubjectivityCheckpoint));
        }
    }

    private static Hash256 HashTreeRoot(ForkedBeaconState state) => state switch
    {
        ForkedBeaconState.OfFulu fulu => SszRoots.HashTreeRoot(fulu.State),
        ForkedBeaconState.OfGloas gloas => SszRoots.HashTreeRoot(gloas.State),
        _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
    };

    /// <summary>The operator's <see cref="IBeaconChainConfig.WeakSubjectivityCheckpoint"/>, or <c>null</c> when it is unset.</summary>
    /// <exception cref="InvalidConfigurationException">The value is not a 0x-prefixed 32-byte hex root, a colon and a decimal epoch.</exception>
    internal static Checkpoint? ParseWeakSubjectivityCheckpoint(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // weak-subjectivity.md, Weak Subjectivity Sync Procedure: the input is block_root:epoch_number.
        string[] parts = value.Split(':');
        if (parts.Length != 2 || parts[0].Length != 2 + 2 * Hash256.Size || !parts[0].StartsWith("0x", StringComparison.Ordinal)
            || !IsHex(parts[0].AsSpan(2))
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out ulong epoch))
        {
            throw new InvalidConfigurationException($"BeaconChain.WeakSubjectivityCheckpoint '{value}' is not block_root:epoch_number, a 0x-prefixed 32-byte hex root and a decimal epoch.", ExitCodes.ConflictingConfigurations);
        }

        return new Checkpoint { Root = new Hash256(parts[0]), Epoch = epoch };
    }

    /// <summary>Refuses a resumed anchor unless the configured weak subjectivity checkpoint was proven for this database, the checkpoint sync anchor proves it, or <paramref name="state"/> proves it.</summary>
    /// <remarks>
    /// The persisted anchor follows finality, so it is the checkpoint only until the first finalized block after it, and an advanced
    /// checkpoint state is stored as its block's earlier post-state; the records written at checkpoint sync keep a checkpoint it proved
    /// accepted. A checkpoint proven here is recorded the same way.
    /// </remarks>
    /// <exception cref="InvalidConfigurationException">The configured checkpoint is malformed.</exception>
    /// <exception cref="InvalidDataException">Neither the records nor <paramref name="state"/> prove the configured checkpoint.</exception>
    internal void ThrowIfResumedAnchorMissesWeakSubjectivityCheckpoint(ForkedBeaconState state, Hash256 anchorRoot)
    {
        if (ParseWeakSubjectivityCheckpoint(config.WeakSubjectivityCheckpoint) is not { } checkpoint)
        {
            return;
        }

        byte[] record = EncodeCheckpointRecord(checkpoint);
        if (store.GetMetadata(BeaconChainMetadataKeys.WeakSubjectivityCheckpoint) is { } proven && proven.AsSpan().SequenceEqual(record))
        {
            return;
        }

        string? syncedReason = store.GetMetadata(BeaconChainMetadataKeys.CheckpointSyncAnchor) is { Length: CheckpointSyncAnchorRecordLength } synced
            ? WhyUnproven(new Hash256(synced.AsSpan(0, Hash256.Size)), BinaryPrimitives.ReadUInt64BigEndian(synced.AsSpan(Hash256.Size)),
                BinaryPrimitives.ReadUInt64BigEndian(synced.AsSpan(Hash256.Size + sizeof(ulong))), checkpoint)
            : "is not recorded";
        if (syncedReason is not null && WhyUnproven(anchorRoot, LatestBlockHeader(state).Slot, state.Slot, checkpoint) is { } anchorReason)
        {
            throw new InvalidDataException($"BeaconChain.WeakSubjectivityCheckpoint {config.WeakSubjectivityCheckpoint} is not proven by this database: the checkpoint sync anchor {syncedReason}, and the persisted anchor {anchorReason}. Correct the checkpoint, or delete the beaconChain database to checkpoint-sync again.");
        }

        store.PutMetadata(BeaconChainMetadataKeys.WeakSubjectivityCheckpoint, record);
    }

    /// <summary>Whether <paramref name="anchorRoot"/>, the latest block of <paramref name="state"/>, is <paramref name="checkpoint"/>'s block at the start of its epoch.</summary>
    /// <remarks>
    /// Weak Subjectivity Sync Procedure (weak-subjectivity.md): the checkpoint root must authenticate the anchor state;
    /// an older root in provider-supplied <c>block_roots</c> cannot prove ancestry.
    /// </remarks>
    internal bool ProvesCheckpoint(ForkedBeaconState state, Hash256 anchorRoot, Checkpoint checkpoint) =>
        WhyUnproven(anchorRoot, LatestBlockHeader(state).Slot, state.Slot, checkpoint) is null;

    private string? WhyUnproven(Hash256 anchorRoot, ulong blockSlot, ulong stateSlot, Checkpoint checkpoint)
    {
        if (anchorRoot != checkpoint.Root)
        {
            return $"has block {anchorRoot}, not the checkpoint block {checkpoint.Root}";
        }

        // The epoch is compared first: the epoch start slot of a checkpoint past the state's epoch can overflow.
        if (spec.GetEpoch(stateSlot) < checkpoint.Epoch)
        {
            return $"has its state at slot {stateSlot}, before epoch {checkpoint.Epoch}";
        }

        ulong epochStartSlot = checkpoint.Epoch * spec.SlotsPerEpoch;
        return blockSlot > epochStartSlot ? $"has its block at slot {blockSlot}, after the start of epoch {checkpoint.Epoch} at slot {epochStartSlot}" : null;
    }

    private static byte[] EncodeCheckpointRecord(Checkpoint checkpoint)
    {
        byte[] record = new byte[Hash256.Size + sizeof(ulong)];
        checkpoint.Root!.Bytes.CopyTo(record);
        BinaryPrimitives.WriteUInt64BigEndian(record.AsSpan(Hash256.Size), checkpoint.Epoch);
        return record;
    }

    private const int CheckpointSyncAnchorRecordLength = Hash256.Size + 2 * sizeof(ulong);

    private static byte[] EncodeCheckpointSyncAnchorRecord(Hash256 blockRoot, ulong blockSlot, ulong stateSlot)
    {
        byte[] record = new byte[CheckpointSyncAnchorRecordLength];
        blockRoot.Bytes.CopyTo(record);
        BinaryPrimitives.WriteUInt64BigEndian(record.AsSpan(Hash256.Size), blockSlot);
        BinaryPrimitives.WriteUInt64BigEndian(record.AsSpan(Hash256.Size + sizeof(ulong)), stateSlot);
        return record;
    }

    private static bool IsHex(ReadOnlySpan<char> value)
    {
        foreach (char digit in value)
        {
            if (!char.IsAsciiHexDigit(digit)) return false;
        }

        return true;
    }

    private static BeaconBlockHeader LatestBlockHeader(ForkedBeaconState state) => state switch
    {
        ForkedBeaconState.OfFulu fulu => fulu.State.LatestBlockHeader!,
        ForkedBeaconState.OfGloas gloas => gloas.State.LatestBlockHeader!,
        _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
    };

    private static int ValidatorCount(ForkedBeaconState state) => state switch
    {
        ForkedBeaconState.OfFulu fulu => fulu.State.Validators!.Length,
        ForkedBeaconState.OfGloas gloas => gloas.State.Validators!.Length,
        _ => throw new NotSupportedException($"Unhandled beacon state shape {state.GetType().Name}"),
    };

    public void Dispose() => _httpClient.Dispose();
}
